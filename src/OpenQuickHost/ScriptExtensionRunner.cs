using OpenQuickHost.Sync;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Collections.Concurrent;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace OpenQuickHost;

public static class ScriptExtensionRunner
{
    private const string CSharpCacheVersion = "v14-shared-ui";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CSharpBuildLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ExtensionLaunchLocks = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<ScriptExecutionResult> PreparePortableAssetsAsync(
        CommandItem command,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(command.Runtime, "csharp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(command.Runtime, "cs", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(command.Runtime, "c#", StringComparison.OrdinalIgnoreCase))
        {
            return new ScriptExecutionResult(true, string.Empty, string.Empty, 0);
        }

        var isInline = string.Equals(command.EntryMode, "inline", StringComparison.OrdinalIgnoreCase);

        if (!isInline &&
            !string.IsNullOrWhiteSpace(command.EntryPoint) &&
            command.EntryPoint.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyPath = Path.Combine(
                command.ExtensionDirectoryPath!,
                command.EntryPoint);

            return File.Exists(assemblyPath) && IsLoadableManagedAssembly(assemblyPath)
                ? new ScriptExecutionResult(true, assemblyPath, string.Empty, 0)
                : new ScriptExecutionResult(false, string.Empty, $"C# 扩展程序集无效或不存在：{assemblyPath}", -1);
        }

        var source = isInline
            ? command.InlineScriptSource
            : await ReadEntrySourceAsync(command, cancellationToken);
        if (string.IsNullOrWhiteSpace(source))
        {
            return new ScriptExecutionResult(false, string.Empty, "C# 扩展缺少源码入口。", -1);
        }

        return await EnsureCSharpBuildAsync(command, source, ShouldUseNativeWindowMode(command, source), cancellationToken);
    }

    public static bool CanExecute(CommandItem command)
    {
        if (command.Source == CommandSource.LocalExtension &&
            !ExtensionDevicePolicy.CanRun(command.ExtensionId))
            return false;
        if (string.IsNullOrWhiteSpace(command.Runtime) || string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath))
        {
            return false;
        }

        if (string.Equals(command.EntryMode, "inline", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(command.InlineScriptSource);
        }

        return !string.IsNullOrWhiteSpace(command.EntryPoint);
    }

    public static async Task<ScriptExecutionResult> ExecuteAsync(
        CommandItem command,
        string? inputText,
        string launchSource,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(command, inputText, launchSource, null, null, cancellationToken);
    }

    public static async Task<ScriptExecutionResult> ExecuteAsync(
        CommandItem command,
        string? inputText,
        string launchSource,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(command, inputText, launchSource, null, onOutputLine, cancellationToken);
    }

    public static async Task<ScriptExecutionResult> ExecuteAsync(
        CommandItem command,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(command, inputText, launchSource, state, null, cancellationToken);
    }

    public static async Task<ScriptExecutionResult> ExecuteAsync(
        CommandItem command,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken = default)
    {
        if (command.Source == CommandSource.LocalExtension && !ExtensionDevicePolicy.CanRun(command.ExtensionId))
            return new ScriptExecutionResult(false, string.Empty, "此小程序未授权在当前设备运行。", -1);
        try
        {
            await YanziServiceModuleCatalog.EnsureExtensionDependenciesAsync(
                command.ExtensionDirectoryPath, command.Permissions, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or
            System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            return new ScriptExecutionResult(false, string.Empty,
                "小程序依赖服务安装失败：" + ex.Message, -1);
        }
        if (HostRuntimeProfile.IsShell && RuntimeConnection.IsConnected)
        {
            try
            {
                var executionId = Guid.NewGuid();
                using var cancelRequest = cancellationToken.Register(() => RuntimeConnection.Queue("script.cancel", new { executionId }));
                var response = await RuntimeRpc.CallAsync("script.execute", new
                { id = command.ExtensionId, input = inputText, source = launchSource, state,
                    executionId, preview = launchSource == "extension-editor-test" ? RuntimeCommandDescriptor.FromCommand(command) : null },
                    cancellationToken, requestTimeout: TimeSpan.FromHours(12));
                var result = response.Deserialize<ScriptExecutionResult>(RuntimeRpc.Json)!;
                if (onOutputLine != null && !string.IsNullOrEmpty(result.Output))
                    foreach (var line in result.Output.Split('\n')) onOutputLine(line);
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new ScriptExecutionResult(false, string.Empty, "执行已取消。", -1, IsCancelled: true);
            }
            catch (Exception ex)
            {
                return new ScriptExecutionResult(false, string.Empty, "Runtime 执行失败：" + ex.Message, -1);
            }
        }
        if (string.IsNullOrWhiteSpace(command.ExtensionId))
        {
            return await ExecuteCoreAsync(command, inputText, launchSource, state, onOutputLine, cancellationToken);
        }

        var launchLock = ExtensionLaunchLocks.GetOrAdd(command.ExtensionId, static _ => new SemaphoreSlim(1, 1));
        await launchLock.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteCoreAsync(command, inputText, launchSource, state, onOutputLine, cancellationToken);
        }
        finally
        {
            launchLock.Release();
        }
    }

    private static async Task<ScriptExecutionResult> ExecuteCoreAsync(
        CommandItem command,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken)
    {
        var executionStopwatch = Stopwatch.StartNew();
        if (!CanExecute(command))
        {
            return new ScriptExecutionResult(false, string.Empty, "扩展没有可执行脚本入口。", -1);
        }

        var requirementResolution = await YanziCapabilityRequirementResolver
            .EnsureForCommandAsync(command, cancellationToken)
            .ConfigureAwait(false);
        if (!requirementResolution.Success)
        {
            return new ScriptExecutionResult(
                false,
                string.Empty,
                $"小程序依赖未满足：{requirementResolution.Error}",
                -1);
        }

        if (RunningExtensionRegistry.IsRunning(command.ExtensionId))
        {
            // 若该常驻扩展已在宿主中注册了窗口/服务对象，则优先唤醒/切换已有窗口展示
            string windowKey = $"{command.ExtensionId}-window";
            if (HostObjectRegistry.TryGetObject(windowKey, out var win) && win != null)
            {
                try
                {
                    // Background trigger events must not block the scheduler while awaiting remote jobs.
                    // Observe asynchronous faults without holding the extension launch lock.
                    if (!string.Equals(launchSource, "launcher", StringComparison.OrdinalIgnoreCase))
                    {
                        var triggerMethod = win.GetType().GetMethod(
                            "HandleTrigger",
                            BindingFlags.Public | BindingFlags.Instance,
                            binder: null,
                            types: [typeof(string)],
                            modifiers: null);

                        if (triggerMethod != null)
                        {
                            var invocation = triggerMethod.Invoke(win, [launchSource]);
                            if (invocation is Task triggerTask)
                            {
                                ObserveBackgroundTriggerTask(triggerTask, command.ExtensionId, launchSource);
                            }

                            HostAssets.AppendLog(
                                $"ScriptRunner routed background trigger to already running extension: id={command.ExtensionId}, source={launchSource}");
                            return new ScriptExecutionResult(
                                true,
                                "已发送后台触发事件到正在运行的小程序。",
                                string.Empty,
                                0);
                        }
                    }

                    // Long-lived background extensions may expose Run(string)
                    // so non-empty input (for example "录屏") can be routed
                    // into the existing service instance instead of spawning
                    // a second managed extension.
                    if (!string.IsNullOrWhiteSpace(inputText))
                    {
                        var runMethod = win.GetType().GetMethod(
                            "Run",
                            BindingFlags.Public | BindingFlags.Instance,
                            binder: null,
                            types: [typeof(string)],
                            modifiers: null);

                        if (runMethod != null)
                        {
                            var invocation = runMethod.Invoke(win, [inputText]);
                            if (invocation is Task task)
                            {
                                await task.ConfigureAwait(false);
                            }

                            HostAssets.AppendLog(
                                $"ScriptRunner routed input to already running extension: id={command.ExtensionId}");
                            return new ScriptExecutionResult(
                                true,
                                "已发送到正在运行的小程序。",
                                string.Empty,
                                0);
                        }
                    }

                    var toggleMethod = win.GetType().GetMethod("ToggleCalendar") ?? 
                                       win.GetType().GetMethod("Toggle") ??
                                       win.GetType().GetMethod("Activate") ??
                                       win.GetType().GetMethod("Show");
                    if (toggleMethod != null)
                    {
                        NativeMiniAppWindowObserver.Arm(command);
                        var invocation = toggleMethod.Invoke(win, null);
                        if (invocation is Task task)
                        {
                            await task.ConfigureAwait(false);
                        }

                        var uiObj = win is System.Windows.Window
                            ? win
                            : (HostObjectRegistry.TryGetObject($"{command.ExtensionId}-ui-window", out var uiWin) ? uiWin : null);
                        if (uiObj is System.Windows.Window wpfWindow)
                        {
                            _ = wpfWindow.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                            {
                                try
                                {
                                    var hwnd = new System.Windows.Interop.WindowInteropHelper(wpfWindow).Handle;
                                    if (hwnd != IntPtr.Zero)
                                    {
                                        MiniAppTaskbarIdentity.EnsureNativeHandle(hwnd, command);
                                        NativeMiniAppWindowObserver.BringToForeground(hwnd);
                                    }
                                }
                                catch { }
                            }));
                        }

                        HostAssets.AppendLog($"ScriptRunner toggled already running window: id={command.ExtensionId}");
                        return new ScriptExecutionResult(true, "已呼出正在运行的窗口。", string.Empty, 0);
                    }
                }
                catch (Exception ex)
                {
                    HostAssets.AppendLog($"ScriptRunner failed to toggle running window: id={command.ExtensionId}, error={ex.Message}");
                }
            }

            HostAssets.AppendLog($"ScriptRunner execute skipped: id={command.ExtensionId}, title={command.Title} is already running.");
            return new ScriptExecutionResult(true, "该小程序已在后台持续运行中，无需重复启动。", string.Empty, 0);
        }

        HostAssets.AppendLog(
            $"ScriptRunner execute start: id={command.ExtensionId}, title={command.Title}, runtime={command.Runtime}, uiMode={command.UiMode ?? "none"}, launchSource={launchSource}, inputLength={(inputText ?? string.Empty).Length}");

        var isInline = string.Equals(command.EntryMode, "inline", StringComparison.OrdinalIgnoreCase);
        var result = command.Runtime?.ToLowerInvariant() switch
        {
            "powershell" or "ps1" => await ExecutePowerShellEntryAsync(command, inputText, launchSource, state, isInline, onOutputLine, cancellationToken),

            "csharp" or "cs" or "c#" => await ExecuteCSharpEntryAsync(command, inputText, launchSource, state, isInline, onOutputLine, cancellationToken),

            _ => new ScriptExecutionResult(false, string.Empty, $"当前还不支持脚本运行时：{command.Runtime}", -1)
        };

        HostAssets.AppendLog(
            $"ScriptRunner execute done: id={command.ExtensionId}, title={command.Title}, success={result.Success}, exitCode={result.ExitCode}, isCancelled={result.IsCancelled}, elapsedMs={executionStopwatch.ElapsedMilliseconds}, outputLength={result.Output.Length}, errorLength={result.Error.Length}");
        return result;
    }

    private static void ObserveBackgroundTriggerTask(Task task, string extensionId, string launchSource)
    {
        _ = task.ContinueWith(
            completedTask =>
            {
                var error = completedTask.Exception?.GetBaseException();
                HostAssets.AppendLog(
                    $"ScriptRunner background trigger failed: id={extensionId}, source={launchSource}, exception={error}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task<ScriptExecutionResult> ExecutePowerShellEntryAsync(
        CommandItem command,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        bool isInline,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken)
    {
        var entryPath = isInline
            ? await MaterializeInlineScriptAsync(command, ".ps1", cancellationToken)
            : Path.Combine(command.ExtensionDirectoryPath!, command.EntryPoint!);
        if (!File.Exists(entryPath))
        {
            return new ScriptExecutionResult(false, string.Empty, $"没有找到脚本入口：{entryPath}", -1);
        }

        try
        {
            return await ExecutePowerShellAsync(command, entryPath, inputText, launchSource, state, onOutputLine, cancellationToken);
        }
        finally
        {
            if (isInline)
            {
                TryDeleteTempFile(entryPath);
            }
        }
    }

    private static async Task<ScriptExecutionResult> ExecuteCSharpEntryAsync(
        CommandItem command,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        bool isInline,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken)
    {
        if (!isInline &&
            !string.IsNullOrWhiteSpace(command.EntryPoint) &&
            command.EntryPoint.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyPath = Path.Combine(
                command.ExtensionDirectoryPath!,
                command.EntryPoint);

            return await ExecutePrecompiledCSharpAsync(
                command,
                assemblyPath,
                inputText,
                launchSource,
                state,
                cancellationToken);
        }

        var source = isInline
            ? command.InlineScriptSource
            : await ReadEntrySourceAsync(command, cancellationToken);

        return string.IsNullOrWhiteSpace(source)
            ? new ScriptExecutionResult(false, string.Empty, "C# 扩展缺少源码入口。", -1)
            : await ExecuteCSharpAsync(command, source, inputText, launchSource, state, cancellationToken);
    }

    private static async Task<ScriptExecutionResult> ExecutePrecompiledCSharpAsync(
        CommandItem command,
        string assemblyPath,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(assemblyPath) || !IsLoadableManagedAssembly(assemblyPath))
        {
            return new ScriptExecutionResult(
                false,
                string.Empty,
                $"C# 扩展程序集无效或不存在：{assemblyPath}",
                -1);
        }

        var useNativeWindowMode = ShouldUseNativeWindowMode(command, string.Empty);
        var context = CreateContext(command, inputText, launchSource, state);
        var contextPath = Path.Combine(
            Path.GetTempPath(),
            $"yanzi-{command.ExtensionId}-{Guid.NewGuid():N}.json");
        var stateUpdatePath = Path.Combine(
            Path.GetTempPath(),
            $"yanzi-{command.ExtensionId}-{Guid.NewGuid():N}-state.json");

        try
        {
            await File.WriteAllTextAsync(
                contextPath,
                JsonSerializer.Serialize(context, JsonOptions),
                Encoding.UTF8,
                cancellationToken);

            HostAssets.AppendLog(
                $"ScriptRunner precompiled csharp load: id={command.ExtensionId}, title={command.Title}, nativeWindowMode={useNativeWindowMode}, assembly={assemblyPath}");

            return await ExecuteManagedAssemblyAsync(
                command,
                assemblyPath,
                context,
                contextPath,
                stateUpdatePath,
                useNativeWindowMode,
                launchSource,
                cancellationToken);
        }
        catch (Exception ex)
        {
            return new ScriptExecutionResult(false, string.Empty, ex.ToString(), -1);
        }
        finally
        {
            TryDeleteTempFile(contextPath);
            TryDeleteTempFile(stateUpdatePath);
        }
    }

    private static async Task<string> MaterializeInlineScriptAsync(CommandItem command, string extension, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath))
        {
            throw new InvalidOperationException("内联脚本缺少扩展目录。");
        }

        if (string.IsNullOrWhiteSpace(command.InlineScriptSource))
        {
            throw new InvalidOperationException("内联脚本缺少 script.source。");
        }

        Directory.CreateDirectory(command.ExtensionDirectoryPath);
        var tempScriptPath = Path.Combine(command.ExtensionDirectoryPath, $".yanzi-inline-{Guid.NewGuid():N}{extension}");
        await File.WriteAllTextAsync(
            tempScriptPath,
            command.InlineScriptSource,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            cancellationToken);
        return tempScriptPath;
    }

    private static async Task<ScriptExecutionResult> ExecutePowerShellAsync(
        CommandItem command,
        string entryPath,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken)
    {
        var context = CreateContext(command, inputText, launchSource, state);
        var contextPath = Path.Combine(Path.GetTempPath(), $"yanzi-{command.ExtensionId}-{Guid.NewGuid():N}.json");
        var stateUpdatePath = Path.Combine(Path.GetTempPath(), $"yanzi-{command.ExtensionId}-{Guid.NewGuid():N}-state.json");
        var wrapperPath = Path.Combine(Path.GetTempPath(), $"yanzi-{command.ExtensionId}-{Guid.NewGuid():N}-wrapper.ps1");

        var workingDir = !string.IsNullOrWhiteSpace(command.WorkingDirectory) && Directory.Exists(command.WorkingDirectory)
            ? command.WorkingDirectory
            : (string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath)
                ? Environment.CurrentDirectory
                : command.ExtensionDirectoryPath);

        var isConsoleKeep = string.Equals(command.UiMode, "console-keep", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command.UiMode, "console-retain", StringComparison.OrdinalIgnoreCase);
        var isConsoleClose = string.Equals(command.UiMode, "console", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command.UiMode, "terminal", StringComparison.OrdinalIgnoreCase);
        var isConsole = isConsoleKeep || isConsoleClose;

        var args = isConsoleKeep
            ? $"-NoExit -ExecutionPolicy Bypass -File {Quote(wrapperPath)}"
            : $"-NoProfile -ExecutionPolicy Bypass -File {Quote(wrapperPath)}";

        var runAsAdmin = command.RunAsAdmin;
        var useShellExecute = isConsole || runAsAdmin;
        var shouldRedirect = !useShellExecute;

        try
        {
            await File.WriteAllTextAsync(
                contextPath,
                JsonSerializer.Serialize(context, JsonOptions),
                Encoding.UTF8,
                cancellationToken);
            await File.WriteAllTextAsync(
                wrapperPath,
                BuildPowerShellWrapperScript(entryPath, inputText ?? string.Empty, contextPath),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
                cancellationToken);

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = args,
                WorkingDirectory = workingDir,
                UseShellExecute = useShellExecute,
                RedirectStandardOutput = shouldRedirect,
                RedirectStandardError = shouldRedirect,
                CreateNoWindow = !isConsole,
                StandardOutputEncoding = shouldRedirect ? Encoding.UTF8 : null,
                StandardErrorEncoding = shouldRedirect ? Encoding.UTF8 : null
            };

            if (runAsAdmin)
            {
                startInfo.Verb = "runas";
            }

            ApplyRuntimeEnvironment(startInfo, command, inputText, contextPath, stateUpdatePath, null, launchSource);

            if (!command.WaitForExit)
            {
                var detachedProcess = Process.Start(startInfo);
                HostAssets.AppendLog($"ScriptRunner process started detached (WaitForExit=false): label=脚本, pid={detachedProcess?.Id}, file={startInfo.FileName}, workingDir={workingDir}");

                if (detachedProcess != null)
                {
                    RunningExtensionRegistry.RegisterProcess(command, detachedProcess, launchSource);
                }

                _ = Task.Run(async () =>
                {
                    await Task.Delay(30000);
                    TryDeleteTempFile(contextPath);
                    TryDeleteTempFile(stateUpdatePath);
                    TryDeleteTempFile(wrapperPath);
                });

                return new ScriptExecutionResult(true, "进程已在后台启动（无需等待结束）。", string.Empty, 0);
            }

            return await RunProcessAsync(startInfo, "脚本", stateUpdatePath, onOutputLine, cancellationToken, command, launchSource);
        }
        catch (Exception ex)
        {
            return new ScriptExecutionResult(false, string.Empty, ex.Message, -1);
        }
        finally
        {
            if (command.WaitForExit)
            {
                TryDeleteTempFile(contextPath);
                TryDeleteTempFile(stateUpdatePath);
                TryDeleteTempFile(wrapperPath);
            }
        }
    }

    private static async Task<ScriptExecutionResult> ExecuteCSharpAsync(
        CommandItem command,
        string source,
        string? inputText,
        string launchSource,
        IReadOnlyDictionary<string, string>? state,
        CancellationToken cancellationToken)
    {
        var compileStopwatch = Stopwatch.StartNew();
        var useNativeWindowMode = ShouldUseNativeWindowMode(command, source);
        var context = CreateContext(command, inputText, launchSource, state);
        var contextPath = Path.Combine(Path.GetTempPath(), $"yanzi-{command.ExtensionId}-{Guid.NewGuid():N}.json");
        var stateUpdatePath = Path.Combine(Path.GetTempPath(), $"yanzi-{command.ExtensionId}-{Guid.NewGuid():N}-state.json");

        try
        {
            await File.WriteAllTextAsync(
                contextPath,
                JsonSerializer.Serialize(context, JsonOptions),
                Encoding.UTF8,
                cancellationToken);

            var build = await EnsureCSharpBuildAsync(command, source, useNativeWindowMode, cancellationToken);
            HostAssets.AppendLog(
                $"ScriptRunner csharp build done: id={command.ExtensionId}, title={command.Title}, success={build.Success}, nativeWindowMode={useNativeWindowMode}, elapsedMs={compileStopwatch.ElapsedMilliseconds}, output={build.Output.Trim()}");
            if (!build.Success)
            {
                return build;
            }
            var assemblyPath = build.Output.Trim();
            if (File.Exists(assemblyPath))
            {
                return await ExecuteManagedAssemblyAsync(
                    command,
                    assemblyPath,
                    context,
                    contextPath,
                    stateUpdatePath,
                    useNativeWindowMode,
                    launchSource,
                    cancellationToken);
            }

            return new ScriptExecutionResult(false, string.Empty, $"没有找到已编译的 C# 扩展输出：{assemblyPath}", -1);
        }
        catch (Exception ex)
        {
            return new ScriptExecutionResult(false, string.Empty, ex.Message, -1);
        }
        finally
        {
            TryDeleteTempFile(contextPath);
            TryDeleteTempFile(stateUpdatePath);
        }
    }

    private static async Task<ScriptExecutionResult> EnsureCSharpBuildAsync(
        CommandItem command,
        string source,
        bool useNativeWindowMode,
        CancellationToken cancellationToken)
    {
        var cacheFingerprint = string.Join(
            "\n---\n",
            CSharpCacheVersion,
            YanziSharedUiCompilation.CacheIdentity,
            command.ExtensionId ?? string.Empty,
            source,
            CSharpGlobalUsingsSource,
            CSharpRuntimeSource);
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheFingerprint)))[..16].ToLowerInvariant();
        var buildRoot = CSharpExtensionCacheService.GetBuildRoot(command.ExtensionDirectoryPath!, sourceHash);
        var dllPath = Path.Combine(buildRoot, "bin", "Release", "net9.0", "YanziExtension.dll");
        var buildLock = CSharpBuildLocks.GetOrAdd(buildRoot, static _ => new SemaphoreSlim(1, 1));
        await buildLock.WaitAsync(cancellationToken);
        try
        {
            // Parsing references and Roslyn Emit can block for seconds on a cold cache.
            // Always schedule the CPU-bound build outside WPF's dispatcher.
            return await Task.Run(
                () => EnsureCSharpBuildCoreAsync(command, source, useNativeWindowMode, buildRoot, dllPath, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            buildLock.Release();
        }
    }

    private static async Task<ScriptExecutionResult> EnsureCSharpBuildCoreAsync(
        CommandItem command,
        string source,
        bool useNativeWindowMode,
        string buildRoot,
        string dllPath,
        CancellationToken cancellationToken)
    {
        if (File.Exists(dllPath))
        {
            if (IsLoadableManagedAssembly(dllPath))
            {
                CSharpExtensionCacheService.TouchBuildRoot(buildRoot);
                CSharpExtensionCacheService.QueueCleanup(buildRoot);
                return new ScriptExecutionResult(true, dllPath, string.Empty, 0);
            }

            HostAssets.AppendLog($"ScriptRunner csharp cache invalidated: id={command.ExtensionId}, path={dllPath}");
            TryDeleteTempFile(dllPath);
            TryDeleteTempFile(Path.ChangeExtension(dllPath, ".pdb"));
        }

        Directory.CreateDirectory(buildRoot);
        var outputDirectory = Path.GetDirectoryName(dllPath)!;
        Directory.CreateDirectory(outputDirectory);
        await File.WriteAllTextAsync(Path.Combine(buildRoot, "Action.cs"), source, Encoding.UTF8, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(buildRoot, "YanziGlobalUsings.cs"), CSharpGlobalUsingsSource, Encoding.UTF8, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(buildRoot, "YanziRuntime.cs"), CSharpRuntimeSource, Encoding.UTF8, cancellationToken);
        var syntaxTrees = new[]
        {
            CSharpSyntaxTree.ParseText(SourceText.From(CSharpGlobalUsingsSource, Encoding.UTF8), new CSharpParseOptions(LanguageVersion.Latest), path: "YanziGlobalUsings.cs", cancellationToken: cancellationToken),
            CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), new CSharpParseOptions(LanguageVersion.Latest), path: "Action.cs", cancellationToken: cancellationToken),
            CSharpSyntaxTree.ParseText(SourceText.From(CSharpRuntimeSource, Encoding.UTF8), new CSharpParseOptions(LanguageVersion.Latest), path: "YanziRuntime.cs", cancellationToken: cancellationToken)
        };

        var compilation = CSharpCompilation.Create(
            assemblyName: "YanziExtension",
            syntaxTrees: syntaxTrees,
            references: BuildCSharpMetadataReferences(),
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable));

        compilation = CSharpAsyncCallbackGuard.Protect(compilation, syntaxTrees[1]);

        var tempSuffix = $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var tempDllPath = Path.Combine(outputDirectory, $"YanziExtension{tempSuffix}.dll");
        var tempPdbPath = Path.Combine(outputDirectory, $"YanziExtension{tempSuffix}.pdb");
        var pdbPath = Path.Combine(outputDirectory, "YanziExtension.pdb");

        EmitResult emitResult;
        await using (var peStream = new FileStream(tempDllPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var pdbStream = new FileStream(
                         tempPdbPath,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.None))
        {
            emitResult = compilation.Emit(peStream, pdbStream: pdbStream, cancellationToken: cancellationToken);
            await peStream.FlushAsync(cancellationToken);
            await pdbStream.FlushAsync(cancellationToken);
        }

        if (emitResult.Success && File.Exists(tempDllPath))
        {
            if (!IsLoadableManagedAssembly(tempDllPath))
            {
                TryDeleteTempFile(tempDllPath);
                TryDeleteTempFile(tempPdbPath);
                return new ScriptExecutionResult(false, string.Empty, "C# 扩展编译输出无效，请重试。", -1);
            }

            try
            {
                File.Move(tempDllPath, dllPath, overwrite: true);
                File.Move(tempPdbPath, pdbPath, overwrite: true);
            }
            catch (IOException ex) when (File.Exists(dllPath) && IsLoadableManagedAssembly(dllPath))
            {
                HostAssets.AppendLog($"ScriptRunner csharp cache publish skipped because another build completed: id={command.ExtensionId}, error={ex.Message}");
                TryDeleteTempFile(tempDllPath);
                TryDeleteTempFile(tempPdbPath);
            }

            CSharpExtensionCacheService.TouchBuildRoot(buildRoot);
            CSharpExtensionCacheService.QueueCleanup(buildRoot);
            return new ScriptExecutionResult(true, dllPath, string.Empty, 0);
        }

        TryDeleteTempFile(tempDllPath);
        TryDeleteTempFile(tempPdbPath);

        var diagnostics = emitResult.Diagnostics
            .Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)
            .Select(static diagnostic => diagnostic.ToString())
            .ToArray();
        var error = diagnostics.Length == 0
            ? "C# 扩展编译失败。"
            : string.Join(Environment.NewLine, diagnostics);
            
        try
        {
            if (!string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath))
            {
                File.WriteAllText(Path.Combine(command.ExtensionDirectoryPath, "debug.log"), $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] COMPILATION ERROR:{Environment.NewLine}{error}");
            }
        }
        catch (Exception logEx)
        {
            // 编译错误日志写失败 = 扩展开发者拿不到错误信息，必须留痕
            HostAssets.AppendLog($"ScriptRunner: failed to write compile debug.log: {logEx.Message}");
        }

        if (useNativeWindowMode)
        {
            HostAssets.AppendLog("ScriptRunner native-window reference diagnostics:" + Environment.NewLine + BuildNativeWindowReferenceDebugInfo());
        }

        return new ScriptExecutionResult(false, string.Empty, error, -1);
    }

    private static bool IsLoadableManagedAssembly(string path)
    {
        try
        {
            _ = AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<MetadataReference> BuildCSharpMetadataReferences()
    {
        var references = new List<MetadataReference>(
            global::Basic.Reference.Assemblies.Net90.ReferenceInfos.All
                .Select(static info => (MetadataReference)info.Reference));

        var bundledDirectory = GetBundledNativeWindowReferenceDirectory();
        if (!string.IsNullOrWhiteSpace(bundledDirectory) && Directory.Exists(bundledDirectory))
        {
            references.AddRange(Directory.EnumerateFiles(bundledDirectory, "*.dll", SearchOption.TopDirectoryOnly)
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)));
        }

        var referenceDirectories = new[]
        {
            GetWindowsDesktopReferenceDirectory()
        }
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Cast<string>()
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

        if (referenceDirectories.Length > 0)
        {
            references.AddRange(referenceDirectories
                .SelectMany(static directory => Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))
                .ToArray());
        }

        // Trusted shared UI metadata is always available for extension compilation.
        references.Add(YanziSharedUiCompilation.BuildReference());
        var runtimeReferences = BuildNativeWindowRuntimeReferences();
        if (runtimeReferences.Count > 0)
        {
            references.AddRange(runtimeReferences);
        }

        var finalReferences = references
            // CoreLib contains these implementations too; prevent CS0433 in C# extensions.
            .Where(static reference => reference.Display is not ("System.Threading.Thread (net90)" or "System.Text.Encoding.Extensions (net90)"))
            .GroupBy(static reference =>
            {
                var display = reference.Display;
                if (string.IsNullOrWhiteSpace(display)) return Guid.NewGuid().ToString();
                return Path.GetFileName(display);
            }, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToList();

        return finalReferences.ToArray();
    }

    private static string GetBundledNativeWindowReferenceDirectory()
    {
        return Path.Combine(AppContext.BaseDirectory, "NativeWindowRefs");
    }

    private static string? GetWindowsDesktopReferenceDirectory()
    {
        return GetReferencePackDirectory("Microsoft.WindowsDesktop.App.Ref", "net9.0", "net8.0", "net6.0");
    }

    private static string? GetNetCoreReferenceDirectory()
    {
        return GetReferencePackDirectory("Microsoft.NETCore.App.Ref", "net9.0", "net8.0", "net6.0");
    }

    private static string? GetReferencePackDirectory(string packName, params string[] tfmCandidates)
    {
        var packsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "packs", packName);
        if (!Directory.Exists(packsRoot))
        {
            return null;
        }

        var candidate = Directory.EnumerateDirectories(packsRoot)
            .Select(path => new DirectoryInfo(path))
            .Where(info => Version.TryParse(info.Name, out var version) && version.Major == 9)
            .OrderByDescending(info => Version.Parse(info.Name))
            .SelectMany(info => tfmCandidates.Select(tfm => Path.Combine(info.FullName, "ref", tfm)))
            .FirstOrDefault(Directory.Exists);

        if (candidate != null)
        {
            return candidate;
        }

        return Directory.EnumerateDirectories(packsRoot)
            .Select(path => new DirectoryInfo(path))
            .OrderByDescending(info =>
            {
                return Version.TryParse(info.Name, out var parsed) ? parsed : new Version(0, 0);
            })
            .SelectMany(info => tfmCandidates.Select(tfm => Path.Combine(info.FullName, "ref", tfm)))
            .FirstOrDefault(Directory.Exists);
    }

    private static string? GetSharedRuntimeDirectory(string sharedName)
    {
        var sharedRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", sharedName);
        if (!Directory.Exists(sharedRoot))
        {
            return null;
        }

        return Directory.EnumerateDirectories(sharedRoot)
            .Select(path => new DirectoryInfo(path))
            .OrderByDescending(info =>
            {
                return Version.TryParse(info.Name, out var parsed) ? parsed : new Version(0, 0);
            })
            .Select(static info => info.FullName)
            .FirstOrDefault(Directory.Exists);
    }

    private static IReadOnlyList<MetadataReference> BuildNativeWindowRuntimeReferences()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddAssemblyPath(HashSet<string> set, Assembly? assembly)
        {
            if (assembly == null || assembly.IsDynamic)
            {
                return;
            }

            var location = assembly.Location;
            var assemblyName = assembly.GetName().Name;

            if (string.Equals(assemblyName, "YanziExtension", StringComparison.OrdinalIgnoreCase) ||
                IsGeneratedExtensionAssemblyPath(location))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(location) && File.Exists(location))
            {
                set.Add(location);
            }
        }

        static bool IsGeneratedExtensionAssemblyPath(string? location)
        {
            if (string.IsNullOrWhiteSpace(location))
            {
                return false;
            }

            var normalized = location.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            return normalized.Contains($"{Path.DirectorySeparatorChar}.yanzi-csharp-cache{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        }

        static void AddCandidatePath(HashSet<string> set, string? path)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                IsGeneratedExtensionAssemblyPath(path) ||
                !File.Exists(path) ||
                !IsLoadableManagedAssembly(path))
            {
                return;
            }

            set.Add(path);
        }

        static void AddCandidateFile(HashSet<string> set, string? directory, string fileName)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            var fullPath = Path.Combine(directory, fileName);
            AddCandidatePath(set, fullPath);
        }

        static void AddCandidateDirectoryAssemblies(HashSet<string> set, string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return;
            }

            foreach (var path in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
            {
                AddCandidatePath(set, path);
            }
        }

        static void AddTrustedPlatformAssembly(HashSet<string> set, string? tpaValue, string fileName)
        {
            if (string.IsNullOrWhiteSpace(tpaValue))
            {
                return;
            }

            var match = tpaValue
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(match) && File.Exists(match))
            {
                set.Add(match);
            }
        }

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            AddAssemblyPath(paths, assembly);
        }

        var knownAssemblies = new[]
        {
            typeof(object).Assembly,
            typeof(Task).Assembly,
            typeof(Enumerable).Assembly,
            typeof(Uri).Assembly,
            typeof(System.Windows.Window).Assembly,
            typeof(System.Windows.Controls.Button).Assembly,
            typeof(System.Windows.Media.Brush).Assembly,
            typeof(System.Windows.Markup.XmlLanguage).Assembly
        };

        foreach (var assembly in knownAssemblies)
        {
            AddAssemblyPath(paths, assembly);
        }

        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
        var coreSharedDirectory = GetSharedRuntimeDirectory("Microsoft.NETCore.App");
        var windowsDesktopSharedDirectory = GetSharedRuntimeDirectory("Microsoft.WindowsDesktop.App");
        var appDirectory = AppContext.BaseDirectory;
        var trustedPlatformAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;

        AddCandidateDirectoryAssemblies(paths, appDirectory);

        foreach (var fileName in new[]
                 {
                     "System.Private.CoreLib.dll",
                     "System.Runtime.dll",
                     "System.Console.dll",
                     "System.Collections.dll",
                     "System.ObjectModel.dll",
                     "System.Linq.dll",
                     "System.Runtime.Extensions.dll",
                     "System.Text.RegularExpressions.dll",
                     "System.Threading.dll",
                     "System.Threading.Tasks.dll",
                     "System.Drawing.Common.dll",
                     "System.Management.dll",
                     "netstandard.dll",
                     "WindowsBase.dll",
                     "PresentationCore.dll",
                     "PresentationFramework.dll",
                     "System.Xaml.dll",
                     "System.Windows.Forms.dll"
                 })
        {
            AddTrustedPlatformAssembly(paths, trustedPlatformAssemblies, fileName);
        }

        foreach (var directory in new[] { runtimeDirectory, coreSharedDirectory, windowsDesktopSharedDirectory, appDirectory }.Where(static path => !string.IsNullOrWhiteSpace(path)))
        {
            AddCandidateFile(paths, directory, "System.Private.CoreLib.dll");
            AddCandidateFile(paths, directory, "System.Runtime.dll");
            AddCandidateFile(paths, directory, "System.Console.dll");
            AddCandidateFile(paths, directory, "System.Collections.dll");
            AddCandidateFile(paths, directory, "System.ObjectModel.dll");
            AddCandidateFile(paths, directory, "System.Linq.dll");
            AddCandidateFile(paths, directory, "System.Runtime.Extensions.dll");
            AddCandidateFile(paths, directory, "System.Text.RegularExpressions.dll");
            AddCandidateFile(paths, directory, "System.Threading.dll");
            AddCandidateFile(paths, directory, "System.Threading.Tasks.dll");
            AddCandidateFile(paths, directory, "System.Drawing.Common.dll");
            AddCandidateFile(paths, directory, "System.Management.dll");
            AddCandidateFile(paths, directory, "netstandard.dll");
            AddCandidateFile(paths, directory, "WindowsBase.dll");
            AddCandidateFile(paths, directory, "PresentationCore.dll");
            AddCandidateFile(paths, directory, "PresentationFramework.dll");
            AddCandidateFile(paths, directory, "System.Xaml.dll");
            AddCandidateFile(paths, directory, "System.Windows.Forms.dll");
        }

        return paths
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
    }

    private static string BuildNativeWindowReferenceDebugInfo()
    {
        var bundledDirectory = GetBundledNativeWindowReferenceDirectory();
        var sharedCore = GetSharedRuntimeDirectory("Microsoft.NETCore.App") ?? "(missing)";
        var sharedDesktop = GetSharedRuntimeDirectory("Microsoft.WindowsDesktop.App") ?? "(missing)";
        var packCore = GetNetCoreReferenceDirectory() ?? "(missing)";
        var packDesktop = GetWindowsDesktopReferenceDirectory() ?? "(missing)";
        var tpaValue = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        var tpaFiles = new[]
        {
            "PresentationFramework.dll",
            "PresentationCore.dll",
            "WindowsBase.dll",
            "System.Xaml.dll"
        }
        .Select(fileName =>
        {
            var match = string.IsNullOrWhiteSpace(tpaValue)
                ? null
                : tpaValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase));
            return $"{fileName}={(string.IsNullOrWhiteSpace(match) ? "(missing)" : match)}";
        });

        return string.Join(
            Environment.NewLine,
            [
                $"NativeWindow refs: bundled={(Directory.Exists(bundledDirectory) ? bundledDirectory : "(missing)")}",
                $"NativeWindow refs: corePack={packCore}",
                $"NativeWindow refs: desktopPack={packDesktop}",
                $"NativeWindow refs: coreShared={sharedCore}",
                $"NativeWindow refs: desktopShared={sharedDesktop}",
                .. tpaFiles.Select(static line => $"NativeWindow refs: {line}")
            ]);
    }

    private static async Task<ScriptExecutionResult> ExecuteManagedAssemblyAsync(
        CommandItem command,
        string assemblyPath,
        ScriptExecutionContext context,
        string contextPath,
        string stateUpdatePath,
        bool useNativeWindowMode,
        string launchSource,
        CancellationToken cancellationToken)
    {
        return await ExecuteManagedAssemblyInProcessAsync(
            command,
            assemblyPath,
            context,
            contextPath,
            stateUpdatePath,
            useNativeWindowMode,
            launchSource,
            cancellationToken);
    }

    private static async Task<ScriptExecutionResult> ExecuteManagedAssemblyInProcessAsync(
        CommandItem command,
        string assemblyPath,
        ScriptExecutionContext context,
        string contextPath,
        string stateUpdatePath,
        bool useNativeWindowMode,
        string launchSource,
        CancellationToken cancellationToken)
    {
        var executionStopwatch = Stopwatch.StartNew();
        var ready = new TaskCompletionSource<ScriptExecutionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ScriptExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            // A native-window C# mini-app owns a dedicated STA. Capture only
            // windows created/activated by this execution thread so their
            // taskbar identity cannot leak to another mini-app or Yanzi itself.
            using var miniAppWindowHook = useNativeWindowMode
                ? NativeMiniAppWindowHook.Install(command)
                : null;
            try
            {
                var result = ExecuteManagedAssemblyInCurrentThread(
                    command,
                    assemblyPath,
                    context,
                    contextPath,
                    stateUpdatePath,
                    launchSource,
                    ready,
                    signalEarlyReady: useNativeWindowMode);
                completed.TrySetResult(result);
            }
            catch (Exception ex)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath))
                    {
                        File.AppendAllText(Path.Combine(command.ExtensionDirectoryPath, "debug.log"), $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] RUNTIME EXCEPTION:{Environment.NewLine}{ex}{Environment.NewLine}");
                    }
                }
                catch (Exception logEx)
                {
                    HostAssets.AppendLog($"ScriptRunner: failed to write runtime debug.log: {logEx.Message}");
                }

                var result = new ScriptExecutionResult(false, string.Empty, ex.ToString(), -1);
                ready.TrySetResult(result);
                completed.TrySetResult(result);
            }
        })
        {
            IsBackground = useNativeWindowMode,
            Name = $"Yanzi C# {command.ExtensionId}"
        };
        thread.SetApartmentState(ApartmentState.STA);
        if (useNativeWindowMode)
            NativeMiniAppWindowObserver.Arm(command);
        thread.Start();

        HostAssets.AppendLog(
            $"ScriptRunner in-process csharp started: id={command.ExtensionId}, title={command.Title}, nativeWindowMode={useNativeWindowMode}, threadId={thread.ManagedThreadId}");

        if (useNativeWindowMode)
        {
            var startupTask = await Task.WhenAny(
                ready.Task,
                completed.Task,
                Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));

            if (startupTask == completed.Task)
            {
                var completedResult = await completed.Task.ConfigureAwait(false);
                HostAssets.AppendLog(
                    $"ScriptRunner in-process csharp completed before early return: id={command.ExtensionId}, success={completedResult.Success}, elapsedMs={executionStopwatch.ElapsedMilliseconds}");
                return completedResult;
            }

            if (startupTask == ready.Task)
            {
                var readyResult = await ready.Task.ConfigureAwait(false);
                if (readyResult != null)
                {
                    return readyResult;
                }
            }

            Guid? registryId = null;
            try
            {
                Action abortAction = () =>
                {
                    try
                    {
                        string windowKey = $"{command.ExtensionId}-window";
                        if (HostObjectRegistry.TryGetObject(windowKey, out var win) && win != null)
                        {
                            var quitMethod = win.GetType().GetMethod("Quit", BindingFlags.Public | BindingFlags.Instance);
                            quitMethod?.Invoke(win, null);
                        }
                    }
                    catch (Exception ex)
                    {
                        HostAssets.AppendLog($"Error aborting managed extension {command.ExtensionId}: {ex.Message}");
                    }
                };

                RunningExtensionRegistry.RegisterManagedExtension(
                    command.ExtensionId ?? "csharp",
                    command.Title ?? "未命名扩展",
                    "csharp",
                    launchSource,
                    isAliveFunc: () => thread.IsAlive,
                    abortAction: abortAction,
                    out var instanceId);
                registryId = instanceId;
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"Failed to register managed extension in registry: {ex.Message}");
            }

            _ = ObserveInProcessNativeWindowAsync(command, completed.Task, stateUpdatePath, executionStopwatch, registryId);
            return new ScriptExecutionResult(true, "native-window-started", "原生窗口已启动。", 0);
        }

        return await completed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ScriptExecutionResult ExecuteManagedAssemblyInCurrentThread(
        CommandItem command,
        string assemblyPath,
        ScriptExecutionContext context,
        string contextPath,
        string stateUpdatePath,
        string launchSource,
        TaskCompletionSource<ScriptExecutionResult?> ready,
        bool signalEarlyReady)
    {
        if (!File.Exists(assemblyPath))
        {
            return new ScriptExecutionResult(false, string.Empty, $"没有找到扩展程序集：{assemblyPath}", 2);
        }

        var environmentSnapshot = CaptureRuntimeEnvironmentSnapshot();
        var originalDirectory = Directory.GetCurrentDirectory();
        var loadContext = new AssemblyLoadContext($"yanzi-inprocess-{Guid.NewGuid():N}", isCollectible: true);
        using var capabilitySession = new YanziExtensionCapabilitySession(command);

        loadContext.Resolving += (_, assemblyName) =>
        {
            var sharedUi = YanziSharedUiCompilation.Resolve(assemblyName);
            if (sharedUi is not null) return sharedUi;
            if (string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath) ||
                string.IsNullOrWhiteSpace(assemblyName.Name))
            {
                return null;
            }

            var candidate = Path.Combine(
                command.ExtensionDirectoryPath,
                assemblyName.Name + ".dll");

            if (!File.Exists(candidate) ||
                !IsLoadableManagedAssembly(candidate))
            {
                return null;
            }

            try
            {
                using var dependencyStream = new FileStream(
                    candidate,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                return loadContext.LoadFromStream(dependencyStream);
            }
            catch
            {
                return null;
            }
        };

        try
        {
            ApplyRuntimeEnvironment(command, contextPath, stateUpdatePath, launchSource);
            if (!string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath) && Directory.Exists(command.ExtensionDirectoryPath))
            {
                Directory.SetCurrentDirectory(command.ExtensionDirectoryPath);
            }

            Assembly assembly;
            var pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
            if (File.Exists(pdbPath))
            {
                using (var fs = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var pdbFs = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    assembly = loadContext.LoadFromStream(fs, pdbFs);
                }
            }
            else
            {
                using (var fs = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    assembly = loadContext.LoadFromStream(fs);
                }
            }

            assembly.GetType(CSharpAsyncCallbackGuard.HelperType)?.GetField("ErrorHandler")?.SetValue(null,
                (Action<Exception>)(error => HostAssets.AppendLog(
                    $"ScriptRunner async callback failed: id={command.ExtensionId}, title={command.Title}, error={error}")));

            var runtimeContext = CreateInProcessRuntimeContext(assembly, context, stateUpdatePath, capabilitySession);
            var runMethod = FindYanziActionRunMethod(assembly, runtimeContext.GetType());
            ready.TrySetResult(null);

            var invocationResult = runMethod.Invoke(null, [runtimeContext]);
            var output = ResolveInProcessInvocationOutput(invocationResult);
            var stateUpdates = TryReadStateUpdatesAsync(stateUpdatePath, CancellationToken.None).GetAwaiter().GetResult();
            return new ScriptExecutionResult(true, output.Trim(), string.Empty, 0, stateUpdates);
        }
        catch (TargetInvocationException ex)
        {
            return new ScriptExecutionResult(false, string.Empty, (ex.InnerException ?? ex).ToString(), 1);
        }
        catch (Exception ex)
        {
            return new ScriptExecutionResult(false, string.Empty, ex.ToString(), 1);
        }
        finally
        {
            if (!signalEarlyReady)
            {
                ready.TrySetResult(null);
            }

            Directory.SetCurrentDirectory(originalDirectory);
            RestoreRuntimeEnvironmentSnapshot(environmentSnapshot);
            capabilitySession.Dispose();
            if (loadContext.IsCollectible)
            {
                loadContext.Unload();
            }
        }
    }

    private static async Task ObserveInProcessNativeWindowAsync(
        CommandItem command,
        Task<ScriptExecutionResult> completionTask,
        string stateUpdatePath,
        Stopwatch executionStopwatch,
        Guid? registryId)
    {
        try
        {
            var result = await completionTask.ConfigureAwait(false);
            HostAssets.AppendLog(
                $"ScriptRunner in-process native-window completed: id={command.ExtensionId}, title={command.Title}, success={result.Success}, exitCode={result.ExitCode}, elapsedMs={executionStopwatch.ElapsedMilliseconds}, outputLength={result.Output.Length}, errorLength={result.Error.Length}");
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"ScriptRunner in-process native-window observe failed: id={command.ExtensionId}, error={ex}");
        }
        finally
        {
            TryDeleteTempFile(stateUpdatePath);

            if (!string.IsNullOrWhiteSpace(command.ExtensionId))
            {
                HostObjectRegistry.Remove(
                    $"{command.ExtensionId}-window");
            }

            if (registryId.HasValue)
            {
                RunningExtensionRegistry.Remove(
                    registryId.Value,
                    "managed thread completed");
            }
        }
    }

    private static object CreateInProcessRuntimeContext(
        Assembly assembly,
        ScriptExecutionContext context,
        string stateUpdatePath,
        YanziExtensionCapabilitySession capabilitySession)
    {
        var contextType = assembly.GetType(
            "OpenQuickHost.CSharpRuntime.YanziActionContext",
            throwOnError: true) ?? throw new InvalidOperationException("C# 运行时上下文类型缺失。");
        var runtimeContext = Activator.CreateInstance(
            contextType,
            context.ExtensionId,
            context.Title,
            context.ExtensionDirectory,
            context.ExtensionDataDirectory,
            context.InputText,
            context.LaunchSource,
            context.Now,
            context.Permissions,
            context.State,
            context.AgentApiBaseUrl,
            context.AgentApiToken) ?? throw new InvalidOperationException("C# 运行时上下文创建失败。");
        var stateUpdateProperty = contextType.GetProperty("StateUpdatePath", BindingFlags.Instance | BindingFlags.Public);
        if (stateUpdateProperty?.CanWrite == true)
        {
            stateUpdateProperty.SetValue(runtimeContext, stateUpdatePath);
        }

        var registerProperty = contextType.GetProperty("RegisterObject", BindingFlags.Instance | BindingFlags.Public);
        if (registerProperty?.CanWrite == true)
        {
            Action<string, object> proxyDelegate = HostObjectRegistry.Register;
            registerProperty.SetValue(runtimeContext, proxyDelegate);
        }

        var getRegisteredProperty = contextType.GetProperty("GetRegisteredObject", BindingFlags.Instance | BindingFlags.Public);
        if (getRegisteredProperty?.CanWrite == true)
        {
            Func<string, object?> proxyGetDelegate = id => {
                HostObjectRegistry.TryGetObject(id, out var obj);
                return obj;
            };
            getRegisteredProperty.SetValue(runtimeContext, proxyGetDelegate);
        }

        // Precompiled extensions may carry an older context contract. New APIs are optional.
        var registerCapabilityProperty = contextType.GetProperty("RegisterCapabilityJson", BindingFlags.Instance | BindingFlags.Public);
        if (registerCapabilityProperty?.CanWrite == true &&
            registerCapabilityProperty.PropertyType == typeof(Action<string, Func<string, Task<string>>>))
        {
            registerCapabilityProperty.SetValue(runtimeContext,
                (Action<string, Func<string, Task<string>>>)capabilitySession.Register);
        }
        var invokeCapabilityProperty = contextType.GetProperty("InvokeCapabilityJson", BindingFlags.Instance | BindingFlags.Public);
        if (invokeCapabilityProperty?.CanWrite == true &&
            invokeCapabilityProperty.PropertyType == typeof(Func<string, Task<string>>))
        {
            invokeCapabilityProperty.SetValue(runtimeContext,
                (Func<string, Task<string>>)capabilitySession.Invoke);
        }
        return runtimeContext;
    }

    private static MethodInfo FindYanziActionRunMethod(Assembly assembly, Type runtimeContextType)
    {
        var actionType = GetLoadableTypes(assembly)
            .FirstOrDefault(type => string.Equals(type.Name, "YanziAction", StringComparison.Ordinal));
        var runMethod = actionType?.GetMethod(
            "RunAsync",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: [runtimeContextType],
            modifiers: null);
        return runMethod ?? throw new InvalidOperationException("C# 扩展缺少 public static RunAsync(YanziActionContext context) 入口。");
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(static type => type != null).Cast<Type>();
        }
    }

    private static string ResolveInProcessInvocationOutput(object? invocationResult)
    {
        if (invocationResult is Task task)
        {
            task.GetAwaiter().GetResult();
            var resultProperty = task.GetType().GetProperty("Result", BindingFlags.Instance | BindingFlags.Public);
            return resultProperty?.GetValue(task)?.ToString() ?? string.Empty;
        }

        return invocationResult?.ToString() ?? string.Empty;
    }

    private static Dictionary<string, string?> CaptureRuntimeEnvironmentSnapshot()
    {
        return RuntimeEnvironmentKeys
            .Concat(AppEnvironmentVariableStore.GetEnvironmentNames())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static key => key,
                static key => Environment.GetEnvironmentVariable(key),
                StringComparer.OrdinalIgnoreCase);
    }

    private static void RestoreRuntimeEnvironmentSnapshot(IReadOnlyDictionary<string, string?> snapshot)
    {
        foreach (var pair in snapshot)
        {
            Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    private static async Task<string?> ReadEntrySourceAsync(CommandItem command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.EntryPoint) || string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath))
        {
            return null;
        }

        var entryPath = Path.Combine(command.ExtensionDirectoryPath, command.EntryPoint);
        return File.Exists(entryPath)
            ? await File.ReadAllTextAsync(entryPath, Encoding.UTF8, cancellationToken)
            : null;
    }

    private static async Task<ScriptExecutionResult> RunProcessAsync(
        ProcessStartInfo startInfo,
        string label,
        string? stateUpdatePath,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken,
        CommandItem? command = null,
        string launchSource = "launcher")
    {
        var processStopwatch = Stopwatch.StartNew();
        var process = new Process { StartInfo = startInfo };

        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        if (startInfo.RedirectStandardOutput)
        {
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (outputBuilder)
                    {
                        outputBuilder.AppendLine(e.Data);
                    }
                    try { onOutputLine?.Invoke(e.Data); } catch { }
                }
            };
        }

        if (startInfo.RedirectStandardError)
        {
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (errorBuilder)
                    {
                        errorBuilder.AppendLine(e.Data);
                    }
                    try { onOutputLine?.Invoke(e.Data); } catch { }
                }
            };
        }

        process.Start();

        Guid? registryInstanceId = null;
        if (command != null)
        {
            registryInstanceId = RunningExtensionRegistry.RegisterProcess(command, process, launchSource);
        }

        if (startInfo.RedirectStandardOutput)
        {
            process.BeginOutputReadLine();
        }
        if (startInfo.RedirectStandardError)
        {
            process.BeginErrorReadLine();
        }

        var argumentText = startInfo.ArgumentList.Count > 0
            ? string.Join(" ", startInfo.ArgumentList)
            : startInfo.Arguments;
        HostAssets.AppendLog(
            $"ScriptRunner process started: label={label}, file={startInfo.FileName}, args={argumentText}, pid={process.Id}, workingDir={startInfo.WorkingDirectory}");

        try
        {
            var isCancelled = false;
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                isCancelled = true;
                HostAssets.AppendLog($"ScriptRunner cancellation received: label={label}, pid={process.Id}. Killing process tree...");
                KillProcessTreeForcefully(process);
                HostAssets.AppendLog($"ScriptRunner process cancelled: label={label}, pid={process.Id}.");
            }

            if (!isCancelled)
            {
                try
                {
                    process.WaitForExit(1000);
                }
                catch
                {
                }
            }

            string output;
            lock (outputBuilder)
            {
                output = outputBuilder.ToString().Trim();
            }

            string error;
            lock (errorBuilder)
            {
                error = errorBuilder.ToString().Trim();
            }

            var stateUpdates = await TryReadStateUpdatesAsync(stateUpdatePath, CancellationToken.None);
            var exitCode = -1;
            if (!isCancelled)
            {
                try
                {
                    exitCode = process.ExitCode;
                }
                catch
                {
                    exitCode = -1;
                }
            }

            HostAssets.AppendLog(
                $"ScriptRunner process exited: label={label}, pid={process.Id}, exitCode={exitCode}, elapsedMs={processStopwatch.ElapsedMilliseconds}, outputLength={output.Length}, errorLength={error.Length}, isCancelled={isCancelled}");

            try
            {
                process.Dispose();
            }
            catch
            {
            }

            if (isCancelled)
            {
                return new ScriptExecutionResult(
                    Success: false,
                    Output: output,
                    Error: string.IsNullOrWhiteSpace(error) ? "进程已手动终止。" : error,
                    ExitCode: -1,
                    StateUpdates: stateUpdates,
                    IsCancelled: true);
            }

            var hasErrorOutput = !string.IsNullOrWhiteSpace(error);
            var result = exitCode == 0 && !hasErrorOutput
                ? new ScriptExecutionResult(true, output, error, exitCode, stateUpdates)
                : new ScriptExecutionResult(
                    false,
                    output,
                    hasErrorOutput ? error : $"{label}退出码：{exitCode}",
                    exitCode == 0 && hasErrorOutput ? -1 : exitCode,
                    stateUpdates);
            return result;
        }
        finally
        {
            if (registryInstanceId.HasValue)
            {
                RunningExtensionRegistry.Remove(registryInstanceId.Value, "process completed");
            }
        }
    }

    private static void KillProcessTreeForcefully(Process process)
    {
        try
        {
            var pid = process.Id;
            // 优先使用 Windows taskkill 彻底杀死整棵进程树（包括 node.exe, cmd.exe 等）
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = $"/F /T /PID {pid}",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var killer = Process.Start(psi);
                killer?.WaitForExit(1500);
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"KillProcessTreeForcefully taskkill failed for pid {pid}: {ex.Message}");
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            try
            {
                process.WaitForExit(500);
            }
            catch
            {
            }
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"KillProcessTreeForcefully failed: {ex.Message}");
        }
    }

    private static bool ShouldUseNativeWindowMode(CommandItem command, string source)
    {
        if (command.UsesNativeWindowUi)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        return source.Contains("new Window", StringComparison.Ordinal) ||
               source.Contains("new System.Windows.Window", StringComparison.Ordinal) ||
               source.Contains("ShowDialog()", StringComparison.Ordinal) ||
               source.Contains(".ShowDialog(", StringComparison.Ordinal) ||
               source.Contains("WindowStartupLocation", StringComparison.Ordinal) ||
               source.Contains("WindowStyle", StringComparison.Ordinal);
    }

    private static ScriptExecutionContext CreateContext(CommandItem command, string? inputText, string launchSource, IReadOnlyDictionary<string, string>? state)
    {
        if (command.Source == CommandSource.LocalExtension && !ExtensionDevicePolicy.CanRun(command.ExtensionId))
            throw new InvalidOperationException("此小程序仅允许在指定设备上运行。");
        var settings = AppSettingsStore.Load();
        var agentApiBaseUrl = settings.EnableAgentApi
            ? $"http://127.0.0.1:{settings.AgentApiPort}"
            : string.Empty;
        return new ScriptExecutionContext(
            command.ExtensionId,
            command.Title,
            command.ExtensionDirectoryPath!,
            ExtensionStorageService.GetExtensionStorageDirectoryPath(command.ExtensionId),
            inputText ?? string.Empty,
            launchSource,
            DateTimeOffset.Now,
            command.Permissions,
            new Dictionary<string, string>(state ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase),
            agentApiBaseUrl,
            settings.AgentApiToken);
    }

    private static void ApplyRuntimeEnvironment(
        CommandItem command,
        string contextPath,
        string stateUpdatePath,
        string launchSource)
    {
        var settings = AppSettingsStore.Load();
        Environment.SetEnvironmentVariable("YANZI_INPUT", string.Empty);
        Environment.SetEnvironmentVariable("YANZI_CONTEXT_PATH", contextPath);
        Environment.SetEnvironmentVariable("YANZI_STATE_UPDATES_PATH", stateUpdatePath);
        Environment.SetEnvironmentVariable("YANZI_EXTENSION_ID", command.ExtensionId);
        Environment.SetEnvironmentVariable("YANZI_EXTENSION_DIR", command.ExtensionDirectoryPath!);
        Environment.SetEnvironmentVariable("YANZI_EXTENSION_DATA_DIR", ExtensionStorageService.GetExtensionStorageDirectoryPath(command.ExtensionId));
        Environment.SetEnvironmentVariable("YANZI_LAUNCH_SOURCE", launchSource);
        Environment.SetEnvironmentVariable("YANZI_AGENT_API_BASE_URL", settings.EnableAgentApi
            ? $"http://127.0.0.1:{settings.AgentApiPort}"
            : string.Empty);
        Environment.SetEnvironmentVariable("YANZI_AGENT_API_TOKEN", settings.AgentApiToken ?? string.Empty);
        Environment.SetEnvironmentVariable("YANZI_HOST_LOG_PATH", HostAssets.HostLogPath);
        AppEnvironmentVariableStore.ApplyToEnvironment(Environment.SetEnvironmentVariable);
    }

    private static void ApplyRuntimeEnvironment(
        ProcessStartInfo startInfo,
        CommandItem command,
        string? inputText,
        string contextPath,
        string stateUpdatePath,
        string? readyPath,
        string launchSource)
    {
        var settings = AppSettingsStore.Load();
        startInfo.Environment["YANZI_INPUT"] = inputText ?? string.Empty;
        startInfo.Environment["YANZI_CONTEXT_PATH"] = contextPath;
        startInfo.Environment["YANZI_STATE_UPDATES_PATH"] = stateUpdatePath;
        if (!string.IsNullOrWhiteSpace(readyPath))
        {
            startInfo.Environment["YANZI_READY_PATH"] = readyPath;
        }
        startInfo.Environment["YANZI_EXTENSION_ID"] = command.ExtensionId;
        startInfo.Environment["YANZI_EXTENSION_DIR"] = command.ExtensionDirectoryPath!;
        startInfo.Environment["YANZI_EXTENSION_DATA_DIR"] = ExtensionStorageService.GetExtensionStorageDirectoryPath(command.ExtensionId);
        startInfo.Environment["YANZI_LAUNCH_SOURCE"] = launchSource;
        startInfo.Environment["YANZI_AGENT_API_BASE_URL"] = settings.EnableAgentApi
            ? $"http://127.0.0.1:{settings.AgentApiPort}"
            : string.Empty;
        startInfo.Environment["YANZI_AGENT_API_TOKEN"] = settings.AgentApiToken ?? string.Empty;
        startInfo.Environment["YANZI_HOST_LOG_PATH"] = HostAssets.HostLogPath;
        AppEnvironmentVariableStore.ApplyToEnvironment((name, value) => startInfo.Environment[name] = value ?? string.Empty);
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static string BuildPowerShellWrapperScript(string entryPath, string inputText, string contextPath)
    {
        var escapedEntryPath = EscapePowerShellSingleQuoted(entryPath);
        var escapedInputText = EscapePowerShellSingleQuoted(inputText);
        var escapedContextPath = EscapePowerShellSingleQuoted(contextPath);

        return
            "$utf8 = [System.Text.UTF8Encoding]::new($false)\r\n" +
            "[Console]::InputEncoding = $utf8\r\n" +
            "[Console]::OutputEncoding = $utf8\r\n" +
            "$OutputEncoding = $utf8\r\n" +
            "$yanziAssemblies = @('System.Drawing','System.Windows.Forms','System.Management','Microsoft.VisualBasic','System.ServiceProcess')\r\n" +
            "foreach ($yanziAssembly in $yanziAssemblies) { try { Add-Type -AssemblyName $yanziAssembly -ErrorAction Stop } catch { } }\r\n" +
            $"& '{escapedEntryPath}' -InputText '{escapedInputText}' -ContextPath '{escapedContextPath}'\r\n";
    }

    private static string EscapePowerShellSingleQuoted(string value)
    {
        return (value ?? string.Empty).Replace("'", "''", StringComparison.Ordinal);
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }

    private sealed record ScriptExecutionContext(
        string ExtensionId,
        string Title,
        string ExtensionDirectory,
        string ExtensionDataDirectory,
        string InputText,
        string LaunchSource,
        DateTimeOffset Now,
        IReadOnlyList<string> Permissions,
        IReadOnlyDictionary<string, string> State,
        string AgentApiBaseUrl,
        string AgentApiToken);

    private static async Task<IReadOnlyDictionary<string, string>> TryReadStateUpdatesAsync(string? stateUpdatePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(stateUpdatePath) || !File.Exists(stateUpdatePath))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var json = await File.ReadAllTextAsync(stateUpdatePath, cancellationToken);
            var payload = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonDefaults.CaseInsensitive);
            return payload != null
                ? new Dictionary<string, string>(payload, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string[] RuntimeEnvironmentKeys =
    [
        "YANZI_INPUT",
        "YANZI_CONTEXT_PATH",
        "YANZI_STATE_UPDATES_PATH",
        "YANZI_READY_PATH",
        "YANZI_EXTENSION_ID",
        "YANZI_EXTENSION_DIR",
        "YANZI_EXTENSION_DATA_DIR",
        "YANZI_LAUNCH_SOURCE",
        "YANZI_AGENT_API_BASE_URL",
        "YANZI_AGENT_API_TOKEN",
        "YANZI_HOST_LOG_PATH"
    ];

    private const string CSharpRuntimeSource =
        """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Net.Http;
        using System.Net.Http.Json;
        using System.Text;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;

        namespace OpenQuickHost.CSharpRuntime;

        public sealed record YanziActionContext(
            string ExtensionId,
            string Title,
            string ExtensionDirectory,
            string ExtensionDataDirectory,
            string InputText,
            string LaunchSource,
            DateTimeOffset Now,
            IReadOnlyList<string> Permissions,
            IReadOnlyDictionary<string, string> State,
            string AgentApiBaseUrl,
            string AgentApiToken)
        {
            private YanziStorageClient? _storage;
            private readonly Dictionary<string, string> _pendingStateUpdates = new(StringComparer.OrdinalIgnoreCase);
            private HostedViewStateProxy? _viewState;

            public YanziStorageClient Storage => _storage ??= new YanziStorageClient(this);
            public HostedViewStateProxy ViewState => _viewState ??= new HostedViewStateProxy(this);
            public string StateUpdatePath { get; set; } = Environment.GetEnvironmentVariable("YANZI_STATE_UPDATES_PATH") ?? string.Empty;
            public Action<string, object>? RegisterObject { get; set; }
            public Func<string, object?>? GetRegisteredObject { get; set; }
            public Action<string, Func<string, Task<string>>>? RegisterCapabilityJson { get; set; }
            public Func<string, Task<string>>? InvokeCapabilityJson { get; set; }
            private YanziCapabilityClient? _capabilities;
            [System.Text.Json.Serialization.JsonIgnore]
            public YanziCapabilityClient Capabilities => _capabilities ??= new YanziCapabilityClient(this);

            public sealed class YanziCapabilityClient
            {
                private readonly YanziActionContext _context;
                private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
                public YanziCapabilityClient(YanziActionContext context) => _context = context;

                public void Register(string name, Func<JsonElement, Task<object?>> handler)
                {
                    var register = _context.RegisterCapabilityJson
                        ?? throw new InvalidOperationException("当前运行时未连接能力注册接口");
                    register(name, async json =>
                    {
                        using var document = JsonDocument.Parse(json);
                        var result = await handler(document.RootElement.Clone()).ConfigureAwait(false);
                        return JsonSerializer.Serialize(result, Options);
                    });
                }

                public async Task<JsonElement> InvokeAsync(string name, object? payload = null)
                {
                    var invoke = _context.InvokeCapabilityJson
                        ?? throw new InvalidOperationException("当前运行时未连接能力调用接口");
                    var json = await invoke(JsonSerializer.Serialize(new { name, payload }, Options)).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(json);
                    var result = document.RootElement;
                    if (!result.GetProperty("success").GetBoolean())
                        throw new InvalidOperationException(result.GetProperty("error").GetString());
                    return result.GetProperty("data").Clone();
                }

                public Task<JsonElement> ListAsync() => InvokeAsync("capability.list");
                public Task<JsonElement> DescribeAsync(string name) => InvokeAsync("capability.describe", new { name });
            }

            public void Log(string message)
            {
                var logPath = Path.Combine(ExtensionDirectory, "debug.log");
                try
                {
                    File.AppendAllText(logPath, $"[{Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
                }
                catch { }
            }

            public void ShowDesktopNotification(string title, string message)
            {
                try
                {
                    var app = System.Windows.Application.Current;
                    if (app != null)
                    {
                        var method = System.Linq.Enumerable.FirstOrDefault(app.GetType().GetMethods(), m => m.Name == "ShowDesktopNotification");
                        if (method != null)
                        {
                            var parameters = method.GetParameters();
                            if (parameters.Length == 2)
                            {
                                method.Invoke(app, new object[] { title, message });
                            }
                            else if (parameters.Length >= 3)
                            {
                                var iconArg = System.Enum.ToObject(parameters[2].ParameterType, 1);
                                method.Invoke(app, new object[] { title, message, iconArg });
                            }
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"ShowDesktopNotification error: {ex.Message}");
                }
            }

            public async Task ShowNotificationAsync(string title, string message)
            {
                ShowDesktopNotification(title, message);

                if (string.IsNullOrWhiteSpace(AgentApiBaseUrl) || string.IsNullOrWhiteSpace(AgentApiToken)) return;
                try
                {
                    using var client = new System.Net.Http.HttpClient();
                    client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AgentApiToken);
                    var payload = JsonSerializer.Serialize(new { title, message });
                    var content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                    await client.PostAsync($"{AgentApiBaseUrl}/v1/app/notify", content);
                }
                catch { }
            }

            public async Task SetStateAsync(object values)
            {
                if (values == null)
                {
                    return;
                }

                foreach (var property in values.GetType().GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public))
                {
                    _pendingStateUpdates[property.Name] = property.GetValue(values)?.ToString() ?? string.Empty;
                }

                await FlushStateUpdatesAsync();
            }

            public async Task SetStateAsync(IReadOnlyDictionary<string, string> values)
            {
                if (values == null)
                {
                    return;
                }

                foreach (var pair in values)
                {
                    _pendingStateUpdates[pair.Key] = pair.Value ?? string.Empty;
                }

                await FlushStateUpdatesAsync();
            }

            public static async Task<YanziActionContext> LoadFromEnvironmentAsync()
            {
                var contextPath = Environment.GetEnvironmentVariable("YANZI_CONTEXT_PATH");
                if (string.IsNullOrWhiteSpace(contextPath) || !File.Exists(contextPath))
                {
                    throw new InvalidOperationException("YANZI_CONTEXT_PATH is missing.");
                }

                var json = await File.ReadAllTextAsync(contextPath);
                return JsonSerializer.Deserialize<YanziActionContext>(json, JsonDefaults.CaseInsensitive) ?? throw new InvalidOperationException("Failed to read Yanzi context.");
            }

            private async Task FlushStateUpdatesAsync()
            {
                var stateUpdatePath = string.IsNullOrWhiteSpace(StateUpdatePath)
                    ? Environment.GetEnvironmentVariable("YANZI_STATE_UPDATES_PATH")
                    : StateUpdatePath;
                if (string.IsNullOrWhiteSpace(stateUpdatePath))
                {
                    return;
                }

                await File.WriteAllTextAsync(stateUpdatePath, JsonSerializer.Serialize(_pendingStateUpdates));
            }

            public Task UpdateView()
            {
                return FlushStateUpdatesAsync();
            }

            public sealed class HostedViewStateProxy
            {
                private readonly YanziActionContext _context;

                public HostedViewStateProxy(YanziActionContext context)
                {
                    _context = context;
                }

                public object? this[string key]
                {
                    get
                    {
                        if (_context._pendingStateUpdates.TryGetValue(key, out var pending))
                        {
                            return pending;
                        }

                        return _context.State.TryGetValue(key, out var value) ? value : null;
                    }
                    set
                    {
                        _context._pendingStateUpdates[key] = value?.ToString() ?? string.Empty;
                    }
                }

                public bool TryGetValue(string key, out object? value)
                {
                    if (_context._pendingStateUpdates.TryGetValue(key, out var pending))
                    {
                        value = pending;
                        return true;
                    }

                    if (_context.State.TryGetValue(key, out var existing))
                    {
                        value = existing;
                        return true;
                    }

                    value = null;
                    return false;
                }
            }
        }

        public sealed class YanziStorageClient
        {
            private readonly YanziActionContext _context;

            public YanziStorageClient(YanziActionContext context)
            {
                _context = context;
            }

            public async Task<string?> ReadTextAsync(string key, string scope = "local")
            {
                var normalizedScope = NormalizeScope(scope);
                if (string.Equals(normalizedScope, "local", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(_context.AgentApiBaseUrl))
                {
                    return await ReadLocalTextAsync(key);
                }

                if (string.Equals(normalizedScope, "both", StringComparison.OrdinalIgnoreCase))
                {
                    // Let the host perform the local-first read and guarded background refresh.
                    // Writing the fetched cloud value directly here bypassed pending/conflict checks.
                    return await ReadCloudTextAsync(key, "both");
                }

                return await ReadCloudTextAsync(key, normalizedScope);
            }

            private async Task<string?> ReadCloudTextAsync(string key, string scope)
            {
                using var client = CreateClient();
                var response = await client.GetAsync($"/v1/storage/{Uri.EscapeDataString(_context.ExtensionId)}?key={Uri.EscapeDataString(key)}&scope={Uri.EscapeDataString(scope)}");
                response.EnsureSuccessStatusCode();
                var payload = await response.Content.ReadFromJsonAsync<StorageReadResponse>();
                return payload?.Content;
            }

            public async Task WriteTextAsync(string key, string content, string scope = "local")
            {
                var normalizedScope = NormalizeScope(scope);
                if (string.Equals(normalizedScope, "local", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(_context.AgentApiBaseUrl))
                {
                    await WriteLocalTextAsync(key, content);
                    return;
                }

                if (string.Equals(normalizedScope, "both", StringComparison.OrdinalIgnoreCase))
                {
                    // The host marks the key pending before it queues the cloud write, closing the
                    // refresh-vs-write race that existed when this client wrote the file first.
                    await WriteCloudTextAsync(key, content ?? string.Empty, "both");
                    return;
                }

                await WriteCloudTextAsync(key, content ?? string.Empty, "cloud");
            }

            public async Task DeleteTextAsync(string key, string scope = "local")
            {
                var normalizedScope = NormalizeScope(scope);
                if (string.Equals(normalizedScope, "local", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(_context.AgentApiBaseUrl))
                {
                    var localPath = ResolveLocalPath(key);
                    if (File.Exists(localPath)) File.Delete(localPath);
                    return;
                }

                using var client = CreateClient();
                using var response = await client.DeleteAsync(
                    $"/v1/storage/{Uri.EscapeDataString(_context.ExtensionId)}?key={Uri.EscapeDataString(key)}&scope={Uri.EscapeDataString(normalizedScope)}");
                response.EnsureSuccessStatusCode();
            }

            private async Task WriteCloudTextAsync(string key, string content, string scope)
            {
                using var client = CreateClient();
                using var response = await client.PutAsJsonAsync(
                    $"/v1/storage/{Uri.EscapeDataString(_context.ExtensionId)}",
                    new StorageWriteRequest(key, content ?? string.Empty, scope));
                response.EnsureSuccessStatusCode();
            }

            private async Task<string?> ReadLocalTextAsync(string key)
            {
                var path = ResolveLocalPath(key);
                return File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
            }

            private async Task WriteLocalTextAsync(string key, string? content)
            {
                var path = ResolveLocalPath(key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, content ?? string.Empty, Encoding.UTF8);
            }

            public async Task<T?> ReadJsonAsync<T>(string key, string scope = "local")
            {
                var text = await ReadTextAsync(key, scope);
                return string.IsNullOrWhiteSpace(text) ? default : JsonSerializer.Deserialize<T>(text, SerializerOptions);
            }

            public Task WriteJsonAsync<T>(string key, T value, string scope = "local")
            {
                var json = JsonSerializer.Serialize(value, SerializerOptions);
                return WriteTextAsync(key, json, scope);
            }

            private string ResolveLocalPath(string key)
            {
                var normalized = NormalizeKey(key);
                return Path.Combine(_context.ExtensionDataDirectory, normalized.Replace('/', Path.DirectorySeparatorChar));
            }

            private HttpClient CreateClient()
            {
                var client = new HttpClient
                {
                    BaseAddress = new Uri(_context.AgentApiBaseUrl, UriKind.Absolute),
                    Timeout = TimeSpan.FromSeconds(8)
                };

                if (!string.IsNullOrWhiteSpace(_context.AgentApiToken))
                {
                    client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _context.AgentApiToken);
                }

                return client;
            }

            private static string NormalizeScope(string? scope)
            {
                return string.Equals(scope, "cloud", StringComparison.OrdinalIgnoreCase)
                    ? "cloud"
                    : string.Equals(scope, "both", StringComparison.OrdinalIgnoreCase)
                        ? "both"
                        : "local";
            }

            private static string NormalizeKey(string key)
            {
                var normalized = (key ?? string.Empty).Replace('\\', '/').Trim('/');
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    throw new InvalidOperationException("Storage key is required.");
                }

                var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (segments.Any(static segment => segment is "." or ".."))
                {
                    throw new InvalidOperationException("Storage key cannot contain . or .. segments.");
                }

                return string.Join("/", segments);
            }

            private static readonly JsonSerializerOptions SerializerOptions = new()
            {
                PropertyNameCaseInsensitive = true,
                WriteIndented = true
            };

            private sealed record StorageReadResponse(bool Found, string? Content, string Source, string LocalPath);

            private sealed record StorageWriteRequest(string Key, string Content, string Scope);
        }
        """;

    private const string CSharpGlobalUsingsSource =
        """
        global using System;
        global using System.Collections.Generic;
        global using System.Diagnostics;
        global using System.IO;
        global using System.Linq;
        global using System.Text;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using OpenQuickHost.CSharpRuntime;
        """;
}

public sealed record ScriptExecutionResult(
    bool Success,
    string Output,
    string Error,
    int ExitCode,
    IReadOnlyDictionary<string, string>? StateUpdates = null,
    bool IsCancelled = false);

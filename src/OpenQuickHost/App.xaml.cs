using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfBrush = System.Windows.Media.SolidColorBrush;
using Microsoft.Win32;
using OpenQuickHost.Sync;
using Forms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;
using WpfStartupEventArgs = System.Windows.StartupEventArgs;
using WpfExitEventArgs = System.Windows.ExitEventArgs;

namespace OpenQuickHost;

public static class WindowDwmBehavior
{
    public static readonly DependencyProperty EnableProperty =
        DependencyProperty.RegisterAttached("Enable", typeof(bool), typeof(WindowDwmBehavior), new PropertyMetadata(false, OnEnableChanged));

    public static void SetEnable(DependencyObject d, bool value) => d.SetValue(EnableProperty, value);
    public static bool GetEnable(DependencyObject d) => (bool)d.GetValue(EnableProperty);

    private static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window && (bool)e.NewValue)
        {
            window.SourceInitialized -= Window_SourceInitialized;
            window.SourceInitialized += Window_SourceInitialized;
        }
    }

    private static void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            App.UpdateWindowDwmTheme(window, forceNonClientRepaint: false);
        }
    }
}

public partial class App : WpfApplication
{
    private static string SingleInstanceAppId => HostRuntimeProfile.AppId;

    private Forms.NotifyIcon? _notifyIcon;
    private Yanzi.UI.Wpf.YanziDropdownMenu? _trayMenu;
    private SettingsWindow? _settingsWindow;
    private RunningExtensionsWindow? _runningExtensionsWindow;
    private DispatchCenterWindow? _dispatchCenterWindow;
    private InputStateWindow? _inputStateWindow;
    private QuestWindow? _questWindow;
    private LocalAgentApiServer? _agentApiServer;
    private ExternalAccessApprovalService? _externalAccessApproval;
    public LocalAgentApiServer? AgentApiServer => _agentApiServer;
    internal void NotifyExternalAccessReady() => _externalAccessApproval?.Wake();
    private LanDiscoveryService? _lanDiscoveryService;
    private SingleInstanceService? _singleInstanceService;
    private bool _listenerServicesPaused;
    private bool _isAutoPausedByBlacklist;
    private IntPtr _foregroundHook = IntPtr.Zero;
    private WinEventDelegate? _winEventDelegate;
    private bool _isAppFullyInitialized;
    private string _lastTrayForegroundProcess = string.Empty;
    private string _lastUserActiveProcess = string.Empty;
    private string? _lastUserActiveProcessPath;
    private ImageSource? _lastUserActiveProcessIcon;

    internal bool IsVerificationHarness { get; set; }

    protected override void OnStartup(WpfStartupEventArgs e)
    {
        if (IsVerificationHarness) return;
        // 运行端到端加密 E2EE 模块启动自检
        try
        {
            Sync.SyncCryptoService.SelfTest();
            HostAssets.AppendLog("E2EE SyncCryptoService self-test passed successfully.");
        }
        catch (System.Exception ex)
        {
            HostAssets.AppendLog($"CRITICAL: E2EE SyncCryptoService self-test failed! {ex.Message}");
            System.Windows.MessageBox.Show($"加密服务启动自检失败：{ex.Message}\n请检查系统加密组件是否完整。", "安全自检失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // 0. 将工作目录切换到临时目录，防止进程被强杀后工作目录句柄锁住安装目录
        //    导致 Velopack 覆盖安装时 "Failed to remove existing application directory" 错误
        try { System.IO.Directory.SetCurrentDirectory(System.IO.Path.GetTempPath()); } catch { /* ignore */ }

        // 1. 必须最先执行，拦截 Velopack 的命令行钩子（如快捷方式生成、升级更新等）
        if (!HostRuntimeProfile.IsDevelopment && HostRuntimeProfile.IsShell) Velopack.VelopackApp.Build()
            .SetLogger(new OpenQuickHost.Sync.HostVelopackLogger())
            .OnAfterInstallFastCallback(v =>
            {
                try
                {
                    // 在安装过程中，如果检测到旧版（C:\Program Files\Yanzi），直接静默卸载清理
                    LegacyCleanupService.SilentUninstallOldVersion();

                    // 注册 yanzi:// URI 协议到 HKCU
                    var exePath = System.Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath))
                    {
                        UriProtocolRegistrationService.EnsureRegistered(exePath);
                    }

                    // 注册开机自启
                    var settings = AppSettingsStore.Load();
                    StartupRegistrationService.Apply(settings.LaunchAtStartup);
                }
                catch (System.Exception ex)
                {
                    HostAssets.AppendLog($"Velopack AfterInstall Hook error: {ex.Message}");
                }
            })
            .OnBeforeUninstallFastCallback(v =>
            {
                try
                {
                    // 清理 URI 协议注册
                    UriProtocolRegistrationService.Unregister();

                    // 清理开机自启注册
                    StartupRegistrationService.Apply(false);

                    // 停止所有关联的 Everything 进程，防止目录被占用无法删除
                    EverythingRuntimeService.KillAllYanziEverythingProcesses();

                    // 保留账号配置、小程序与传输的用户数据，便于重装或回滚。
                }
                catch (System.Exception ex)
                {
                    HostAssets.AppendLog($"Velopack BeforeUninstall Hook error: {ex.Message}");
                }
                try
                {
                    // 仅清理燕子按需安装时登记所有权的服务；与其他卸载步骤隔离。
                    YanziAgyModelBridge.Stop();
                    YanziCookieApiBridge.Stop(stopOwnedBackend: true);
                    YanziManagedDependencyLifecycle.OnYanziUninstall();
                    YanziManagedServiceInstallations.StartUninstallCleanup();
                }
                catch (System.Exception ex)
                {
                    HostAssets.AppendLog($"Owned service uninstall error: {ex.Message}");
                }
                System.Environment.Exit(0);
            })
            .OnBeforeUpdateFastCallback(v =>
            {
                try
                {
                    // 停止所有关联的 Everything 进程，防止旧目录被占用无法清理或覆盖
                    EverythingRuntimeService.KillAllYanziEverythingProcesses();
                }
                catch (System.Exception ex)
                {
                    HostAssets.AppendLog($"Velopack BeforeUpdate Hook error: {ex.Message}");
                }
            })
            .OnAfterUpdateFastCallback(v =>
            {
                try
                {
                    // 更新后重新注册 URI 协议（路径可能变化）
                    var exePath = System.Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath))
                    {
                        UriProtocolRegistrationService.EnsureRegistered(exePath);
                    }

                    // 升级时从源头自动清理历史升级回滚、临时构建与超限缓存
                    var cleanup = YanziArtifactRetentionService.SweepDataRoot(
                        HostAssets.DataRootPath, DateTime.UtcNow, delete: true, isUpgrade: true);
                    if (cleanup.DeletedCount > 0 || cleanup.Errors > 0)
                    {
                        HostAssets.AppendLog($"Velopack AfterUpdate cleanup: deleted={cleanup.DeletedCount}, freedBytes={cleanup.FreedBytes}, errors={cleanup.Errors}");
                    }
                }
                catch (System.Exception ex)
                {
                    HostAssets.AppendLog($"Velopack AfterUpdate Hook error: {ex.Message}");
                }
            })
            .Run();

        // 2. 立即执行单实例拦截，拒绝任何多开开销与初始化异常。
        // 将此逻辑提到最前，不仅大幅降低了多实例点击时的 CPU/IO 损耗，更避免了多个进程并发做环境初始化（如读写配置、加载 Everything）所产生的死锁和异常崩溃。
        WaitForPreviousInstanceIfRequested(e.Args);
        _singleInstanceService = new SingleInstanceService(SingleInstanceAppId);
        var isPrimary = _singleInstanceService.TryAcquirePrimaryInstance();
        HostAssets.AppendLog($"[Startup] TryAcquirePrimaryInstance returned: {isPrimary}");
        if (!isPrimary)
        {
            try
            {
                var protocolArgument = e.Args.FirstOrDefault(static arg =>
                    arg.StartsWith("yanzi://", StringComparison.OrdinalIgnoreCase));
                var shutdownRequested = e.Args.Any(static arg =>
                    arg.Equals("--shutdown", StringComparison.OrdinalIgnoreCase));
                var chatRequested = e.Args.Any(static arg =>
                    arg.Equals(AiChatTaskbarIdentity.RelaunchArgument, StringComparison.OrdinalIgnoreCase));
                var miniAppToken = MiniAppTaskbarIdentity.FindLaunchToken(e.Args);
                var message = shutdownRequested
                    ? "__shutdown__"
                    : chatRequested
                        ? "__ai_chat__"
                        : miniAppToken != null
                            ? MiniAppTaskbarIdentity.ToMessage(miniAppToken)
                            : string.IsNullOrWhiteSpace(protocolArgument)
                            ? "__show__"
                            : protocolArgument;

                // 普通二次启动只需快速唤起；开发重启则给优雅退出更充足的 IPC 建连时间。
                using var cts = new CancellationTokenSource(shutdownRequested ? 1500 : chatRequested || miniAppToken != null ? 2000 : 300);
                _ = _singleInstanceService.SendToPrimaryInstanceAsync(message, cts.Token).GetAwaiter().GetResult();
            }
            catch
            {
                // 忽略任何发送侧异常，以闪退为第一核心纪律
            }
            finally
            {
                // 极其彻底、闪瞬地秒杀当前冗余进程，在内存中绝不容许留下半个字节
                System.Environment.Exit(0);
            }
            return;
        }

        // 3. 只有抢占到 Mutex 的唯一主实例，才进行后续复杂的环境配置初始化
        TrySetProcessDpiAwareness();
        base.OnStartup(e);
        // Single-process startup: no shared Runtime installation, discovery or IPC attachment.
        // Retire only legacy Yanzi-managed Runtime processes after winning the primary-instance lock.
        try { LegacyRuntimeMigrationService.StopManagedProcesses(); }
        catch (Exception ex)
        {
            HostAssets.AppendLog("Single-process migration blocked: " + ex.Message);
            System.Windows.MessageBox.Show("旧版燕子后台进程未能退出。请先结束旧版 Runtime，然后重新打开燕子。", "燕子升级", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        try { OpenQuickHost.Sync.PersonalSyncService.ApplyPendingExtensionUpdates(); }
        catch (Exception ex) { HostAssets.AppendLog($"Startup pending extension updates failed: {ex.Message}"); }
        YanziBuiltinCapabilityRegistration.Register();

        // 绑定未处理异常捕获，开始进入核心初始化阶段
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        SyncConfigLoader.EnsureExampleFile();
        var settings = AppSettingsStore.Load();
        // Sync registry user environment before launching companion services or mini-apps.
        try { WindowsEnvironmentVariablePublisher.Synchronize(); }
        catch (Exception ex) { HostAssets.AppendLog($"[WindowsEnv] Startup synchronization failed: {ex.GetType().Name}"); }
        HostAssets.AppendLog($"[App.OnStartup] Loaded settings: EnableEverything={settings.EnableEverything}, UpdatedAt={settings.LauncherConfigUpdatedAtUtc}");
        ApplyTheme(settings.ThemeMode);
        EventManager.RegisterClassHandler(typeof(Window), Window.LoadedEvent, new RoutedEventHandler(Window_GlobalLoaded));
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        StartupRegistrationService.Apply(settings.LaunchAtStartup);
        if (HostRuntimeProfile.OwnsBackgroundServices && settings.EnableEverything)
        {
            HostAssets.AppendLog("[App.OnStartup] Starting Everything background service because EnableEverything is true");
            EverythingRuntimeService.EnsureStartedInBackground();
        }
        else
        {
            HostAssets.AppendLog("[App.OnStartup] Everything background service is disabled in settings");
        }

        if (HostRuntimeProfile.OwnsBackgroundServices) _ = Task.Run(() => OpenQuickHost.Sync.ExtensionRecycleBinService.PurgeExpiredItems(30));
        // Keep only bounded, known-safe Yanzi installer snapshots on installed unified hosts.
        YanziArtifactRetentionService.Start();

        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;

        try
        {
            var window = new MainWindow();
            MainWindow = window;
            TryRegisterUriProtocol();
            _notifyIcon = BuildNotifyIcon(window);
            // 确保窗口句柄创建，触发 SourceInitialized 完成热键和监听服务初始化
            var helper = new System.Windows.Interop.WindowInteropHelper(window);
            helper.EnsureHandle();

            // 无论前台还是后台启动，都必须初始化后台核心服务（WebDAV、Everything、WindowBinding、鼠标手势等）
            window.InitializeBackgroundServices();
            // UI and background services are now hosted by this one Yanzi.exe process.
            if (HostRuntimeProfile.OwnsBackgroundServices) _externalAccessApproval = new ExternalAccessApprovalService();
            window.EnsureStandbyRadialMenu();

            bool explicitlyHidden = ShouldStartHidden(e.Args) ||
                MiniAppTaskbarIdentity.FindLaunchToken(e.Args) != null;
            bool explicitlyShown = ShouldStartExplicitlyShown(e.Args);

            if (explicitlyHidden)
            {
                window.HideToTray();
            }
            else if (explicitlyShown)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    window.ShowPanel();
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }
            else
            {
                // 无显式参数时：仅首次全新安装运行的新用户展示一次面板，后续老用户与日常启动均默认静默进托盘
                if (!settings.HasShownInitialWelcomePanel)
                {
                    settings.HasShownInitialWelcomePanel = true;
                    try
                    {
                        AppSettingsStore.Save(settings);
                    }
                    catch (Exception ex)
                    {
                        HostAssets.AppendLog($"Failed to save HasShownInitialWelcomePanel: {ex.Message}");
                    }

                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        window.ShowPanel();
                    }), System.Windows.Threading.DispatcherPriority.Loaded);
                }
                else
                {
                    window.HideToTray();
                }
            }

            StartLocalAgentApi(window, settings);
            _singleInstanceService.StartServer(message => HandleSecondaryLaunchMessageAsync(window, message));
            _ = HandleLaunchArgumentsAsync(window, e.Args);
            var initialMiniAppToken = MiniAppTaskbarIdentity.FindLaunchToken(e.Args);
            if (MiniAppTaskbarIdentity.TryDecodeToken(initialMiniAppToken, out var initialMiniAppId))
            {
                _ = Dispatcher.BeginInvoke(new Action(() => window.OpenMiniAppFromTaskbar(initialMiniAppId)),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            if (e.Args.Any(static arg => arg.Equals(
                    AiChatTaskbarIdentity.RelaunchArgument, StringComparison.OrdinalIgnoreCase)))
            {
                _ = Dispatcher.BeginInvoke(new Action(window.OpenDetachedAiChatFromTaskbar),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            // Development-only preview of the REAL SettingsWindow; production is untouched.
            if (HostRuntimeProfile.IsDevelopment && e.Args.Any(static arg =>
                    arg.Equals("--settings-preview", StringComparison.OrdinalIgnoreCase)))
            {
                _ = Dispatcher.BeginInvoke(new Action(() => OpenSettingsWindow("general")),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            // Development-only real UI test for running mini-apps. Never opens
            // the production singleton or modifies its installed package.
            if (HostRuntimeProfile.IsDevelopment && e.Args.Any(static arg =>
                    arg.Equals("--running-extensions-preview", StringComparison.OrdinalIgnoreCase)))
            {
                _ = Dispatcher.BeginInvoke(
                    new Action(OpenRunningExtensionsWindow),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            // Development-only churn test for the real running-extensions window.
            // Synthetic records exist only in memory; no user mini-apps are launched.
            if (HostRuntimeProfile.IsDevelopment && e.Args.Any(static arg =>
                    arg.Equals("--running-extensions-qa", StringComparison.OrdinalIgnoreCase)))
            {
                _ = Task.Run(async () =>
                {
                    var ids = new List<Guid>();
                    try
                    {
                        await Task.Delay(1500);
                        for (var i = 0; i < 24; i++)
                        {
                            RunningExtensionRegistry.RegisterManagedExtension(
                                $"qa-running-{i:D2}", $"窗口性能测试 {i:D2}",
                                "qa", "dev-only-stress",
                                isAliveFunc: static () => true,
                                abortAction: static () => { },
                                out var id);
                            ids.Add(id);
                            await Task.Delay(25);
                        }

                        HostAssets.AppendLog($"Running extensions QA fixtures registered: count={ids.Count}");
                        await Task.Delay(2500);
                    }
                    catch (Exception ex)
                    {
                        HostAssets.AppendLog($"Running extensions QA fixture failed: {ex}");
                    }
                    finally
                    {
                        foreach (var id in ids)
                        {
                            RunningExtensionRegistry.Remove(id, "dev-only-qa-cleanup");
                            await Task.Delay(25);
                        }
                        HostAssets.AppendLog($"Running extensions QA fixtures cleaned: count={ids.Count}");
                    }
                });
            }

            // Development-only visual review of the actual Yanyu editor. Never persists preview edits.
            if (HostRuntimeProfile.IsDevelopment && e.Args.Any(static arg =>
                    arg.Equals("--yanyu-preview", StringComparison.OrdinalIgnoreCase)))
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    window.ShowPanel();
                    var exampleRule = new YanyuRuleSettings
                    {
                        TriggerText = "123",
                        TriggerSuffix = YanyuTriggerSuffix.Space,
                        Enabled = true,
                        ActionType = YanyuActionTypes.PasteText,
                        TextContent = "1234",
                        Description = "公共组件样式预览"
                    };
                    var editor = new YanyuEditorWindow(
                        "编辑燕语 · 本地预览",
                        "查看公共组件样式。预览中的保存与删除不会更改实际规则。",
                        exampleRule,
                        Array.Empty<CommandItem>(),
                        isEditMode: true)
                    {
                        Owner = window
                    };
                    if (editor.ShowDialog() == true && !editor.WasDeleted)
                        HostAssets.AppendLog($"Yanyu preview-only validation: suffix={editor.EditedRule.TriggerSuffix}; boundProcess={editor.EditedRule.BoundProcessName}");
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            // Development-only list preview for the actual 燕语 results (no fixture writes).
            if (HostRuntimeProfile.IsDevelopment && e.Args.Any(static arg =>
                    arg.Equals("--yanyu-list-preview", StringComparison.OrdinalIgnoreCase)))
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    window.ShowPanel();
                    var tab = window.SearchScopes.FirstOrDefault(static scope => scope.Key == "yanyu");
                    if (tab != null)
                        window.SelectedSearchScope = tab;
                    if (window.FindName("SearchBox") is System.Windows.Controls.TextBox search)
                    {
                        search.Text = "测试";
                        search.Focus();
                    }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            // 4. 燕子 1.0.0 VIP 维护计划启动门禁自检（在保用户或终身 VIP 0 延迟秒过；未开通或已到期则触发激活引导）
            _ = Task.Run(async () =>
            {
                await OpenQuickHost.Sync.VipGateService.EnsureVipEntitledAsync(window, isStartup: true);
            });

            // 5. 标识整个应用的所有核心初始化步骤均顺利执行完成，正式转换为运行期柔性容错模式
            _isAppFullyInitialized = true;

            // Run once per Windows user: stage the packaged extension outside the versioned app
            // directory and notify on fresh devices. Browser consent is never bypassed.
            _ = Task.Run(async () =>
            {
                try
                {
                    var bundled = BrowserHelperBootstrap.FindBundledDirectory();
                    if (bundled == null) return;
                    BrowserHelperBootstrap.EnsureStableBundle(bundled);
                    BrowserHelperBootstrap.WriteRuntimeConfiguration(settings.AgentApiPort);
                    await BrowserHelperDistribution.UpdateManagedEgoIfRunningAsync();
                    BrowserHelperDistribution.StartManagedEgoMonitor();
                    // Supervise the existing OpenCLI daemon only when installed.
                    // Never take ownership of an independent CLI/store extension.
                    OpenCliDaemonSupervisor.Start();
                    var profiles = BrowserHelperBootstrap.Inspect();
                    if (profiles.Count == 0 || profiles.Any(p => p.Installed)) return;
                    var notice = System.IO.Path.Combine(
                        BrowserHelperBootstrap.StableDirectory, ".first-start-notice");
                    if (System.IO.File.Exists(notice)
                        && DateTime.TryParse(System.IO.File.ReadAllText(notice), out var lastShown)
                        && DateTime.UtcNow - lastShown.ToUniversalTime() < TimeSpan.FromDays(1)) return;
                    System.IO.File.WriteAllText(notice, DateTime.UtcNow.ToString("O"));
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        ShowDesktopNotification("燕子浏览器助手",
                            "已为这台电脑准备浏览器助手。首次使用请在燕子 AI 对话中完成浏览器授权安装。")));
                }
                catch (Exception ex)
                {
                    HostAssets.AppendLog($"BrowserHelper bootstrap: {ex.Message}");
                }
            });

            // 预加载设置窗口并提前创建 HWND 与 DWM 深色环境，避免第一次打开时因主线程创建句柄和排版引发首屏闪白或卡顿
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_settingsWindow == null && MainWindow is MainWindow mainWindow)
                {
                    try
                    {
                        _settingsWindow = new SettingsWindow(mainWindow);
                        var helper = new System.Windows.Interop.WindowInteropHelper(_settingsWindow);
                        helper.EnsureHandle();
                        UpdateWindowDwmTheme(_settingsWindow);
                    }
                    catch (Exception ex)
                    {
                        HostAssets.AppendLog($"Settings window pre-load failed: {ex.Message}");
                    }
                }
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            StartForegroundMonitorTimer();

            // 启动 5 秒后在后台静默发起更新流程
            _ = Task.Delay(5000).ContinueWith(async _ =>
            {
                try
                {
                    await VelopackUpdateService.Instance.StartSilentUpdateCheckAndDownloadAsync();
                }
                catch (Exception ex)
                {
                    HostAssets.AppendLog($"App silent update worker error: {ex.Message}");
                }
            }, TaskScheduler.Default);

            // 启动 8 秒后在后台静默发起自动备份检测
            _ = Task.Delay(8000).ContinueWith(_ =>
            {
                try
                {
                    BackupService.RunAutoBackupIfNeeded();
                }
                catch (Exception ex)
                {
                    HostAssets.AppendLog($"App auto backup worker error: {ex.Message}");
                }
            }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"MainWindow startup crash: {ex.ToString()}");
            throw;
        }
    }

    private static bool ShouldStartHidden(string[] args)
    {
        if (HostRuntimeProfile.IsRuntime) return true;
        return args.Any(arg =>
            string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "/tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "-tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "-silent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldStartExplicitlyShown(string[] args)
    {
        return args.Any(arg =>
            string.Equals(arg, "--show", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "/show", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "-show", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--panel", StringComparison.OrdinalIgnoreCase));
    }

    private static void TrySetProcessDpiAwareness()
    {
        try
        {
            Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
            SetProcessDpiAwarenessContext(new IntPtr(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        }
        catch
        {
            // The manifest is the primary DPI declaration; this is a startup-time fallback.
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeOld = 19;
    private const int DwmwaCaptionColor = 35;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private static void Window_GlobalLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window || window is RadialMenuWindow)
        {
            return;
        }

        // 初次加载不做 NC 强刷：DWM 暗色属性已在显示前应用过，
        // 这里的 WM_NCACTIVATE 0→1 切换会让已可见窗口的标题栏肉眼可见地闪一下
        UpdateWindowDwmTheme(window, forceNonClientRepaint: false);

        // 延迟异步再次更新，防止在窗口首次呈现时，DWM 设置被操作系统的默认绘制所覆盖
        window.Dispatcher.BeginInvoke(new Action(() => UpdateWindowDwmTheme(window, forceNonClientRepaint: false)), System.Windows.Threading.DispatcherPriority.Background);
    }

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtr", CharSet = CharSet.Auto)]
    private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetClassLong", CharSet = CharSet.Auto)]
    private static extern IntPtr SetClassLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr SetClassLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        if (IntPtr.Size == 8)
            return SetClassLongPtr64(hWnd, nIndex, dwNewLong);
        else
            return SetClassLong32(hWnd, nIndex, dwNewLong);
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    private const int WM_NCACTIVATE = 0x0086;
    private const int WM_ERASEBKGND = 0x0014;
    private const int GCLP_HBRBACKGROUND = -10;
    private const int WHITE_BRUSH = 0;
    private const int BLACK_BRUSH = 4;

    internal static void UpdateWindowDwmTheme(Window window, bool forceNonClientRepaint = true)
    {
        if (window is RadialMenuWindow)
        {
            return;
        }

        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            HostAssets.AppendLog($"UpdateWindowDwmTheme: Handle is Zero for {window.GetType().Name}. Skipping.");
            return;
        }

        bool useLightTheme = false;
        if (string.Equals(_currentThemeMode, "System", StringComparison.OrdinalIgnoreCase))
        {
            useLightTheme = IsSystemLightTheme();
        }
        else if (string.Equals(_currentThemeMode, "Light", StringComparison.OrdinalIgnoreCase))
        {
            useLightTheme = true;
        }

        var useDarkMode = useLightTheme ? 0 : 1;
        HostAssets.AppendLog($"UpdateWindowDwmTheme: Applying DarkMode={useDarkMode} to {window.GetType().Name} (Handle: {handle}).");

        // 修改 WPF 窗口类的背景画刷，防止 WPF DirectX 渲染首帧前的瞬间闪烁白底或黑底
        var hBrush = GetStockObject(useDarkMode == 1 ? BLACK_BRUSH : WHITE_BRUSH);
        SetClassLong(handle, GCLP_HBRBACKGROUND, hBrush);

        if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeOld, ref useDarkMode, sizeof(int));
        }

        if (useDarkMode == 1)
        {
            // Windows 11 DWM 标题栏背景色 (RGB: 17, 17, 17)
            int captionColor = 0x00111111;
            _ = DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref captionColor, sizeof(int));
        }

        // Force the OS to redraw the non-client area immediately.
        // 仅在主题切换等场景需要；窗口初次加载/显示期间强刷会让 WM_NCACTIVATE
        // 0→1 切换在可见窗口上造成标题栏闪烁。
        if (!forceNonClientRepaint)
        {
            return;
        }

        Win32Native.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        // 额外发送 WM_NCACTIVATE 消息，强制非客户区（标题栏）立刻重绘，解决主题切换时标题栏变色不瞬间的问题
        Win32Native.SendMessage(handle, WM_NCACTIVATE, IntPtr.Zero, IntPtr.Zero);
        Win32Native.SendMessage(handle, WM_NCACTIVATE, new IntPtr(1), IntPtr.Zero);
    }

    private static void UpdateAllWindowDwmThemes()
    {
        if (Current == null) return;
        foreach (Window window in Current.Windows)
        {
            UpdateWindowDwmTheme(window);
        }

    }

    private static void TryRegisterUriProtocol()
    {
        try
        {
            var executablePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(executablePath))
            {
                UriProtocolRegistrationService.EnsureRegistered(executablePath);
            }
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Protocol registration skipped: {ex.Message}");
        }
    }

    private static async Task HandleLaunchArgumentsAsync(MainWindow window, string[] args)
    {
        var protocolArgument = args.FirstOrDefault(static arg =>
            arg.StartsWith("yanzi://", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(protocolArgument))
        {
            return;
        }

        try
        {
            window.ShowPanel();
            await window.HandleProtocolLaunchAsync(protocolArgument);
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Protocol launch failed: {ex}");
        }
    }

    private static readonly TimeSpan UiCallbackTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// 在 UI 线程执行异步工作并把结果/异常完整带回 API 请求线程。
    /// 旧实现 `Dispatcher.Invoke(async () => tcs.SetResult(...))` 的 async lambda 实为 async void：
    /// 内部一旦抛异常会被全局处理器吞掉，TCS 永不完成且无超时，API 请求永久挂起。
    /// </summary>
    private static Task<T> InvokeOnUiForResultAsync<T>(MainWindow window, Func<Task<T>> work, string operationName)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = window.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                tcs.TrySetResult(await work());
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"[AgentApi] UI callback '{operationName}' failed: {ex.Message}");
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task.WaitAsync(UiCallbackTimeout);
    }

    protected override void OnExit(WpfExitEventArgs e)
    {
        // No Runtime IPC connection is created by the official Windows application.
        DispatcherUnhandledException -= App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException -= TaskScheduler_UnobservedTaskException;
        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;

        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        try
        {
            var terminatedCount = RunningExtensionRegistry.TerminateAll();
            if (terminatedCount > 0)
            {
                HostAssets.AppendLog($"App shutdown terminated running extensions: count={terminatedCount}");
            }
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"App shutdown terminate running extensions failed: {ex.Message}");
        }

        try
        {
            EverythingRuntimeService.StopOwnedRuntime();
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"App shutdown stop Everything failed: {ex.Message}");
        }

        DisposeNotifyIcon();

        if (_agentApiServer != null)
        {
            _agentApiServer.Dispose();
            _agentApiServer = null;
        }

        if (_lanDiscoveryService != null)
        {
            _lanDiscoveryService.Dispose();
            _lanDiscoveryService = null;
        }

        if (_singleInstanceService != null)
        {
            _singleInstanceService.Dispose();
            _singleInstanceService = null;
        }

        _externalAccessApproval?.Dispose();
        // Persist the latest debounced search usage before normal process exit.
        try { SearchUsageMemory.FlushPendingSaves(); }
        catch (Exception ex) { HostAssets.AppendLog($"Search usage flush on exit failed: {ex.Message}"); }
        base.OnExit(e);
    }



    private void DisposeNotifyIcon()
    {
        var notifyIcon = _notifyIcon;
        _notifyIcon = null;
        if (notifyIcon == null)
        {
            return;
        }

        try
        {
            // Visible=false causes WinForms to issue Shell_NotifyIcon(NIM_DELETE) before the process exits.
            notifyIcon.Visible = false;
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Tray icon hide during shutdown failed: {ex.Message}");
        }

        try
        {
            notifyIcon.Dispose();
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Tray icon dispose during shutdown failed: {ex.Message}");
        }
    }

    private async Task HandleSecondaryLaunchMessageAsync(MainWindow window, string message)
    {
        await window.Dispatcher.InvokeAsync(async () =>
        {
            if (string.Equals(message, "__shutdown__", StringComparison.Ordinal))
            {
                HostAssets.AppendLog("[Shutdown] Graceful shutdown requested through single-instance pipe.");
                // Dispatch subscribed exit notifications before shutdown.
                DisposeNotifyIcon();
                await window.RequestGracefulShutdownAsync();
                return;
            }

            if (string.Equals(message, "__ai_chat__", StringComparison.Ordinal))
            {
                window.OpenDetachedAiChatFromTaskbar();
                return;
            }

            if (message.StartsWith("__miniapp__:", StringComparison.Ordinal))
            {
                if (MiniAppTaskbarIdentity.TryDecodeMessage(message, out var extensionId))
                    window.OpenMiniAppFromTaskbar(extensionId);
                else
                    HostAssets.AppendLog("[MiniAppTaskbar] Rejected invalid relaunch token.");
                return;
            }

            window.ShowPanel();
            if (!string.Equals(message, "__show__", StringComparison.Ordinal))
            {
                await window.HandleProtocolLaunchAsync(message);
            }
        }).Task.Unwrap();
    }

    private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        HostAssets.AppendLog($"DispatcherUnhandledException: {e.Exception}");

        if (!_isAppFullyInitialized)
        {
            // 如果在启动初始化阶段发生任何致命异常，我们绝对不能吞掉异常并任由其变成后台无窗口常驻僵尸进程，必须立刻退出
            try
            {
                System.Windows.MessageBox.Show(
                    $"燕子启动失败。\n\n错误原因: {e.Exception.Message}\n\n详细异常堆栈已记录至日志中，您可以通过查看以下文件进行排查：\n{HostAssets.HostLogPath}",
                    "燕子 - 启动致命错误",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
            catch
            {
                // 忽略弹出本身的二次崩溃
            }
            finally
            {
                System.Environment.Exit(1);
            }
        }
        else
        {
            // 只有当程序已经成功初始化并在运行状态时，我们才采取柔性容错机制，将异常标记为 Handled，以防程序闪退影响用户体验
            e.Handled = true;
        }
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        HostAssets.AppendLog($"AppDomainUnhandledException: {e.ExceptionObject}");
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        HostAssets.AppendLog($"UnobservedTaskException: {e.Exception}");
    }

    private void StartLocalAgentApi(MainWindow window, AppSettings settings)
    {
        if (!HostRuntimeProfile.OwnsBackgroundServices) return;
        HostAssets.AppendLog($"[App] StartLocalAgentApi invoked: EnableAgentApi={settings.EnableAgentApi}, Port={settings.AgentApiPort}, EnableLanSync={settings.EnableLanSync}");
        if (!settings.EnableAgentApi)
        {
            return;
        }

        try
        {
            var prefix = settings.EnableLanSync
                ? $"http://*:{settings.AgentApiPort}/"
                : $"http://127.0.0.1:{settings.AgentApiPort}/";
            _agentApiServer = new LocalAgentApiServer(
                prefix,
                settings.AgentApiToken,
                 (extensionId) =>
                 {
                     window.Dispatcher.Invoke(() =>
                     {
                         if (!string.IsNullOrEmpty(extensionId))
                         {
                             window.TrackRecentlyAddedExtension(extensionId);
                         }
                         window.ReloadLocalExtensionsFromExternal();
                         if (_settingsWindow != null && _settingsWindow.IsLoaded)
                         {
                             _settingsWindow.RefreshExtensionsFromExternal();
                         }
                     });
                 },
                () =>
                {
                    window.Dispatcher.Invoke(() =>
                    {
                        window.QueueBackgroundWebDavSync("api-trigger", forceImmediate: true);
                        window.SyncLocalExtensionsToCloud(forceImmediate: true);
                        window.RefreshMissingPrivateExtensionsFromCloud();
                    });
                },
                (id) =>
                {
                    return InvokeOnUiForResultAsync(window, () => window.PublishExtensionFromSettingsAsync(id), "publish-extension");
                },
                (id) =>
                {
                    return InvokeOnUiForResultAsync(window, () => window.UnpublishExtensionFromSettingsAsync(id), "unpublish-extension");
                },
                (id) =>
                {
                    return InvokeOnUiForResultAsync(window, () => window.InstallStoreExtensionAsync(id), "install-store-extension");
                },
                () =>
                {
                    return InvokeOnUiForResultAsync(window, async () =>
                    {
                        var client = window.CloudSyncClient;
                        return client == null ? null : await client.GetMeAsync();
                    }, "get-me");
                },
                (title, message) =>
                {
                    // 改为非阻塞：远程触发的提示框不应霸占 UI 线程并让其它 API 请求排队
                    window.Dispatcher.BeginInvoke(() => System.Windows.MessageBox.Show(message, title));
                    return Task.CompletedTask;
                },
                async (title, message) =>
                {
                    var sentByLan = false;
                    var mobileIp = LanDiscoveryService.LastKnownMobileIp;
                    if (mobileIp != null)
                    {
                        try
                        {
                            using var client = new System.Net.Http.HttpClient();
                            client.Timeout = TimeSpan.FromSeconds(3);
                            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", settings.AgentApiToken);
                            var payload = System.Text.Json.JsonSerializer.Serialize(new { title, message });
                            var content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                            using var response = await client.PostAsync($"http://{mobileIp}:{LanDiscoveryService.LastKnownMobileNotificationPort}/", content);
                            response.EnsureSuccessStatusCode();
                            sentByLan = true;
                            HostAssets.AppendLog($"Push to mobile delivered by LAN: ip={mobileIp}, title={title}.");
                        }
                        catch (Exception ex)
                        {
                            HostAssets.AppendLog($"Push to mobile LAN failed: ip={mobileIp}, {ex.Message}");
                        }
                    }

                    if (!sentByLan)
                    {
                        try
                        {
                            var cloudClient = window.CloudSyncClient;
                            if (cloudClient == null || !cloudClient.HasCredential)
                            {
                                HostAssets.AppendLog("Push to mobile cloud fallback skipped: cloud client has no credential.");
                                return;
                            }

                            var desktopDeviceId = DeviceIdentityStore.GetOrCreateDesktopDeviceId();
                            await cloudClient.RegisterDeviceAsync(
                                desktopDeviceId,
                                "desktop",
                                Environment.MachineName,
                                capabilities: new { receiveMobileMessages = true, pushToMobile = true });
                            var messageId = await cloudClient.SendDeviceMessageAsync(
                                desktopDeviceId,
                                "android",
                                "notify",
                                title,
                                message,
                                payload: new
                                {
                                    source = "desktop",
                                    sourceDeviceName = Environment.MachineName,
                                    createdAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                                });
                            HostAssets.AppendLog($"Push to mobile queued by cloud: messageId={messageId}, title={title}.");
                        }
                        catch (Exception ex)
                        {
                            HostAssets.AppendLog($"Push to mobile cloud fallback failed: {ex.Message}");
                        }
                    }
                },
                (message) =>
                {
                    var tcs = new TaskCompletionSource<(bool success, string output)>();
                    window.Dispatcher.Invoke(async () =>
                    {
                        try
                        {
                            var result = await window.HandleMobileDeviceMessageAsync(message);
                            tcs.SetResult((result.success, result.output));
                        }
                        catch (Exception ex)
                        {
                            tcs.SetResult((false, ex.Message));
                        }
                    });
                    return tcs.Task;
                },
                (reason, refreshYanmOverlay) =>
                {
                    window.Dispatcher.Invoke(() => window.NotifyQuickPanelSettingsChanged(reason, refreshYanmOverlay));
                });
            _agentApiServer.Start();
            HostAssets.AppendLog($"[App] StartLocalAgentApi started successfully at {prefix}");

            if (settings.EnableLanSync)
            {
                _lanDiscoveryService = new LanDiscoveryService(settings.AgentApiPort, settings.AgentApiToken);
                _lanDiscoveryService.Start();
            }
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"[App] Local Agent API failed to start: {ex}");
        }
    }

    private Forms.NotifyIcon BuildNotifyIcon(MainWindow window)
    {
        var notifyIcon = new Forms.NotifyIcon
        {
            Text = HostRuntimeProfile.DisplayName,
            Visible = true
        };

        notifyIcon.Icon = TryCreateNotifyIcon() ?? SystemIcons.Application;

        notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                window.ShowMousePanel();
            }
        };

        notifyIcon.DoubleClick += (_, _) =>
        {
            ToggleListenerServices();
            window.HideMousePanel();
        };

        // Shared popup menu with left-opening submenus for the notification area.
        notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button != Forms.MouseButtons.Right) return;
            UpdateLastUserActiveProcess(Win32Native.GetForegroundWindow());
            _lastTrayForegroundProcess = !string.IsNullOrWhiteSpace(_lastUserActiveProcess)
                ? _lastUserActiveProcess : YarnSelectService.GetForegroundProcessName();
            ShowTrayMenu(window);
        };

        return notifyIcon;
    }



    public void ShowDesktopNotification(string title, string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowDesktopNotification(title, message, icon));
            return;
        }

        if (_notifyIcon == null)
        {
            return;
        }

        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.BalloonTipIcon = icon;
            _notifyIcon.ShowBalloonTip(4000);
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"ShowDesktopNotification failed: {ex.Message}");
        }
    }

    // 托盘菜单事件处理器
    private void TrayShow_Click(object sender, RoutedEventArgs e)
    {
        (MainWindow as MainWindow)?.ShowPanel();
    }

    private void TrayAddGlobalBlacklist_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppSettingsStore.Load();
        var initialList = settings.GlobalServiceBlacklistedProcesses ?? new List<string>();

        var defaultProcess = !string.IsNullOrWhiteSpace(_lastUserActiveProcess) ? _lastUserActiveProcess : _lastTrayForegroundProcess;
        var inputWindow = new ProcessPickerWindow("全局黑名单", "请选择要加入全局服务黑名单的进程：", defaultProcess, initialList, showFullscreenSwitch: true, disableInFullscreen: settings.DisableInFullScreen);
        if (inputWindow.ShowDialog() == true)
        {
            settings.DisableInFullScreen = inputWindow.DisableInFullscreen;
            settings.GlobalServiceBlacklistedProcesses = inputWindow.Blacklist.Select(b => b.ProcessName).ToList();
            foreach (var b in inputWindow.Blacklist)
            {
                if (!string.IsNullOrWhiteSpace(b.ExecutablePath))
                {
                    settings.ProcessExecutablePaths[b.ProcessName] = b.ExecutablePath;
                }
            }
            AppSettingsStore.Save(settings);

            if (MainWindow is MainWindow mainWindow)
            {
                mainWindow.RefreshAppSettings();
            }

            CheckForegroundBlacklist();

            ShowDesktopNotification("全局黑名单", $"全局服务黑名单已更新。");
        }
    }

    private void TrayAddCurrentToBlacklist_Click(object sender, RoutedEventArgs e)
    {
        var proc = !string.IsNullOrWhiteSpace(_lastUserActiveProcess) ? _lastUserActiveProcess : _lastTrayForegroundProcess;
        if (string.IsNullOrWhiteSpace(proc) || string.Equals(proc, "desktop", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var settings = AppSettingsStore.Load();
        settings.GlobalServiceBlacklistedProcesses ??= new List<string>();
        var matchingEntries = settings.GlobalServiceBlacklistedProcesses
            .Where(p => ProcessHelper.ProcessNameMatches(proc, p))
            .ToList();

        if (matchingEntries.Count > 0)
        {
            foreach (var match in matchingEntries)
            {
                settings.GlobalServiceBlacklistedProcesses.Remove(match);
            }

            AppSettingsStore.Save(settings);

            if (MainWindow is MainWindow mainWindow)
            {
                mainWindow.RefreshAppSettings();
            }

            CheckForegroundBlacklist();

            ShowDesktopNotification("全局黑名单", $"已成功将「{proc}」从全局服务黑名单中移出。");
        }
        else
        {
            settings.GlobalServiceBlacklistedProcesses.Add(proc);

            var path = _lastUserActiveProcessPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    var procs = Process.GetProcessesByName(proc);
                    if (procs.Length > 0)
                    {
                        path = ProcessHelper.GetProcessExecutablePath(procs[0]);
                    }
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                settings.ProcessExecutablePaths[proc] = path;
            }

            AppSettingsStore.Save(settings);

            if (MainWindow is MainWindow mainWindow)
            {
                mainWindow.RefreshAppSettings();
            }

            CheckForegroundBlacklist();

            ShowDesktopNotification("全局黑名单", $"已成功将「{proc}」添加到全局服务黑名单。");
        }
    }

    private void TrayMousePanel_Click(object sender, RoutedEventArgs e)
    {
        (MainWindow as MainWindow)?.ShowMousePanel();
    }

    private void TrayQuestCenter_Click(object sender, RoutedEventArgs e)
    {
        if (_questWindow == null || !_questWindow.IsLoaded)
        {
            _questWindow = new QuestWindow();
            _questWindow.Closed += (_, _) => _questWindow = null;
        }
        _questWindow.Show();
        try
        {
            if (_questWindow.IsVisible)
            {
                _questWindow.Activate();
            }
        }
        catch
        {
            // Ignore Activate exception during early window show phase
        }
        _questWindow.ResetExplicitSelectionAndRefresh();
    }

    private void TrayToggleMousePanelService_Click(object sender, RoutedEventArgs e)
    {
        ToggleListenerServices();
    }

    private void TrayHide_Click(object sender, RoutedEventArgs e)
    {
        (MainWindow as MainWindow)?.HideToTray();
    }

    private void TrayVipActivation_Click(object sender, RoutedEventArgs e)
    {
        if (MainWindow is MainWindow mw && mw.CloudSyncClient != null)
        {
            var win = new VipActivationWindow(mw.CloudSyncClient, () =>
            {
                mw.Dispatcher.Invoke(async () => await mw.RefreshCloudStateAsync());
            });
            win.Show();
            win.Activate();
        }
    }

    private void TraySettings_Click(object sender, RoutedEventArgs e)
    {
        CurrentApp?.OpenSettingsWindow();
    }

    private void TrayRunningExtensions_Click(object sender, RoutedEventArgs e)
    {
        CurrentApp?.OpenRunningExtensionsWindow();
    }

    private void TrayInputState_Click(object sender, RoutedEventArgs e)
    {
        if (_inputStateWindow is { IsVisible: true })
        {
            _inputStateWindow.Activate();
            _inputStateWindow.RefreshState();
            return;
        }

        _inputStateWindow = new InputStateWindow();
        _inputStateWindow.Closed += (_, _) => _inputStateWindow = null;
        _inputStateWindow.Show();
    }

    private void TrayResetInputState_Click(object sender, RoutedEventArgs e)
    {
        KeyboardDoubleTapService.ResetStuckKeyboardState();
        InputHookService.ResetMouseState();
        YarnSelectService.ResetMouseState();
        _inputStateWindow?.RefreshState();
        ShowDesktopNotification(
            "输入状态已重置",
            "已清理可能卡住的键盘修饰键，以及鼠标面板、燕环、燕幕和燕选的临时鼠标状态。",
            Forms.ToolTipIcon.Info);
    }

    private void TrayExit_Click(object sender, RoutedEventArgs e)
    {
        if (MainWindow is MainWindow mw)
        {
            _ = mw.RequestGracefulShutdownAsync();
        }
    }

    private void TrayRestart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && System.IO.File.Exists(exePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--wait-pid {Environment.ProcessId}",
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex) { HostAssets.AppendLog($"TrayRestart failed: {ex.Message}"); }
        if (MainWindow is MainWindow mw) _ = mw.RequestGracefulShutdownAsync();
        else Shutdown();
    }

    private static void WaitForPreviousInstanceIfRequested(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var pid) && pid > 0 && pid != Environment.ProcessId)
            {
                try { using var proc = Process.GetProcessById(pid); proc.WaitForExit(10000); } catch { }
                break;
            }
        }
    }

    private void TrayMobileInbox_Click(object sender, RoutedEventArgs e)
    {
        (MainWindow as MainWindow)?.ShowMobileInboxWindow();
    }

    private void ToggleListenerServices()
    {
        if (MainWindow is not MainWindow mainWindow || _notifyIcon == null)
        {
            return;
        }

        _listenerServicesPaused = !_listenerServicesPaused;
        ApplyServicePauseState();
    }

    private void ApplyServicePauseState()
    {
        if (MainWindow is not MainWindow mainWindow || _notifyIcon == null)
            return;

        var shouldPause = _listenerServicesPaused || _isAutoPausedByBlacklist;

        if (shouldPause)
        {
            mainWindow.PauseListenerServices();

            if (_listenerServicesPaused)
            {
                _notifyIcon.Icon = TryCreateDisabledNotifyIcon() ?? SystemIcons.Application;
                _notifyIcon.Text = HostRuntimeProfile.DisplayName + " - 服务已暂停";
            }
            else
            {
                _notifyIcon.Icon = TryCreateDisabledNotifyIcon() ?? SystemIcons.Application;
                _notifyIcon.Text = HostRuntimeProfile.DisplayName + " - 自动暂停 (黑名单)";
            }
            HostAssets.AppendLog($"Tray: listener services paused (Manual: {_listenerServicesPaused}, Auto: {_isAutoPausedByBlacklist}).");
        }
        else
        {
            mainWindow.ResumeListenerServices();
            _notifyIcon.Icon = TryCreateNotifyIcon() ?? SystemIcons.Application;
            _notifyIcon.Text = HostRuntimeProfile.DisplayName;
            HostAssets.AppendLog("Tray: listener services resumed.");
        }
    }

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    public void CheckForegroundBlacklist()
    {
        if (_listenerServicesPaused)
            return; // User manually paused, no need to auto-pause/resume logic

        try
        {
            var currentProcess = YarnSelectService.GetForegroundProcessName();
            if (string.IsNullOrWhiteSpace(currentProcess))
                return;

            var settings = AppSettingsStore.Load();
            var blacklist = settings.GlobalServiceBlacklistedProcesses ?? new List<string>();

            bool isInBlacklist = blacklist.Any(p => ProcessHelper.ProcessNameMatches(currentProcess, p));
            if (!isInBlacklist && settings.DisableInFullScreen && ProcessHelper.IsForegroundWindowFullScreen())
            {
                isInBlacklist = true;
            }

            if (isInBlacklist && !_isAutoPausedByBlacklist)
            {
                _isAutoPausedByBlacklist = true;
                ApplyServicePauseState();
            }
            else if (!isInBlacklist && _isAutoPausedByBlacklist)
            {
                _isAutoPausedByBlacklist = false;
                ApplyServicePauseState();
            }
        }
        catch
        {
            // Ignore errors
        }
    }

    private void UpdateLastUserActiveProcess(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return;

            var sb = new System.Text.StringBuilder(256);
            if (Win32Native.GetClassName(hwnd, sb, sb.Capacity) > 0)
            {
                var className = sb.ToString();
                if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
                {
                    return;
                }
            }

            _ = Win32Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == Environment.ProcessId)
            {
                return;
            }

            var procName = ProcessHelper.GetProcessNameByPid(pid);
            if (string.IsNullOrWhiteSpace(procName)) return;

            if (string.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(procName, "SearchHost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(procName, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(procName, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(procName, "TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(procName, "desktop", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _lastUserActiveProcess = procName;

            string? exePath = null;
            try
            {
                var proc = Process.GetProcessById((int)pid);
                exePath = ProcessHelper.GetProcessExecutablePath(proc);
            }
            catch { }

            _lastUserActiveProcessPath = exePath;

            ImageSource? icon = null;
            if (!string.IsNullOrWhiteSpace(exePath) && System.IO.File.Exists(exePath))
            {
                try
                {
                    icon = NativeFileIconService.GetIcon(exePath, false);
                }
                catch { }
            }

            if (icon == null)
            {
                icon = FallbackIconResolver.GetFallbackIcon(procName);
            }

            _lastUserActiveProcessIcon = icon;
        }
        catch
        {
            // Ignore
        }
    }

    private void StartForegroundMonitorTimer()
    {
        if (!HostRuntimeProfile.OwnsBackgroundServices) return;
        // 1. 启动时立即检测一次当前前台进程
        UpdateLastUserActiveProcess(Win32Native.GetForegroundWindow());
        CheckForegroundBlacklist();

        // 2. 注册 Windows 系统级 EVENT_SYSTEM_FOREGROUND 事件钩子（实现真正的事件驱动，0ms 延迟，0 CPU 轮询损耗）
        _winEventDelegate = (hHook, eventType, hwnd, idObject, idChild, dwThread, dwTime) =>
        {
            if (eventType == EVENT_SYSTEM_FOREGROUND)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdateLastUserActiveProcess(hwnd);
                    CheckForegroundBlacklist();
                }));
            }
        };

        _foregroundHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventDelegate,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private static FrameworkElement TrayMenuIcon(string key, bool destructive = false)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = ExtensionIconLibrary.ResolveVectorIcon($"mdi:{key}"),
            Width = 16, Height = 16, Stretch = Stretch.Uniform, Opacity = 0.9
        };
        icon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            destructive ? "Yanzi.Color.Destructive" : "Yanzi.Color.MutedForeground");
        return icon;
    }

    /// <summary>Tray context menu rendered by the reusable shared UI component.</summary>
    private Yanzi.UI.Wpf.YanziDropdownMenu CreateTrayMenu()
    {
        var menu = new Yanzi.UI.Wpf.YanziDropdownMenu { SubmenuWidth = 255 };
        menu.Surface.Width = 235;
        bool light = string.Equals(_currentThemeMode, "Light", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(_currentThemeMode, "System", StringComparison.OrdinalIgnoreCase) && IsSystemLightTheme());
        menu.UseStandaloneTheme(light ? Yanzi.UI.Wpf.YanziTheme.Light : Yanzi.UI.Wpf.YanziTheme.Dark);

        if (MainWindow is not { IsVisible: true })
            menu.AddAction(Current?.TryFindResource("Term.Warehouse") as string ?? "仓库",
                () => TrayShow_Click(this, new RoutedEventArgs()), icon: TrayMenuIcon("search"));
        menu.AddAction("手机", () => TrayMobileInbox_Click(this, new RoutedEventArgs()), icon: TrayMenuIcon("mobile"));
        var backpack = menu.AddAction(Current?.TryFindResource("Term.Backpack") as string ?? "背包",
            () => TrayMousePanel_Click(this, new RoutedEventArgs()), icon: TrayMenuIcon("backpack"));
        backpack.IsEnabled = !_listenerServicesPaused;
        menu.AddSeparator();
        menu.AddSubmenu("应用黑名单", child =>
        {
            var proc = !string.IsNullOrWhiteSpace(_lastUserActiveProcess)
                ? _lastUserActiveProcess : _lastTrayForegroundProcess;
            bool invalid = string.IsNullOrWhiteSpace(proc) ||
                string.Equals(proc, "desktop", StringComparison.OrdinalIgnoreCase);
            var blacklist = AppSettingsStore.Load().GlobalServiceBlacklistedProcesses ?? new List<string>();
            bool blocked = !invalid && blacklist.Any(p => ProcessHelper.ProcessNameMatches(proc, p));
            string label = invalid ? "添加当前应用到黑名单" : blocked
                ? $"已在黑名单: {proc} (点击移出)"
                : $"添加「{proc}」到黑名单";
            FrameworkElement icon = !invalid && _lastUserActiveProcessIcon is not null
                ? new System.Windows.Controls.Image
                {
                    Source = _lastUserActiveProcessIcon, Width = 16, Height = 16, Stretch = Stretch.Uniform
                }
                : TrayMenuIcon("block-helper", destructive: true);
            var item = child.AddAction(label,
                () => TrayAddCurrentToBlacklist_Click(this, new RoutedEventArgs()), icon);
            item.IsEnabled = !invalid;
            child.AddAction("管理全局黑名单...",
                () => TrayAddGlobalBlacklist_Click(this, new RoutedEventArgs()), TrayMenuIcon("settings"));
        }, icon: TrayMenuIcon("block-helper"));
        int count = RunningExtensionRegistry.GetRunningCount();
        var running = menu.AddAction($"正在运行的小程序 ({count})",
            () => TrayRunningExtensions_Click(this, new RoutedEventArgs()), icon: TrayMenuIcon("running"));
        running.IsEnabled = count > 0;
        menu.AddAction("调度中心", OpenDispatchCenterWindow, icon: TrayMenuIcon("running"));
        menu.AddSubmenu("工具与排错", child =>
        {
            child.AddAction("重置键盘和鼠标状态",
                () => TrayResetInputState_Click(this, new RoutedEventArgs()), TrayMenuIcon("shortcut"));
            child.AddAction("查看输入状态",
                () => TrayInputState_Click(this, new RoutedEventArgs()), TrayMenuIcon("mouse-panel"));
        }, icon: TrayMenuIcon("shortcut"));
        menu.AddSubmenu("任务与赞助", child =>
        {
            child.AddAction("任务与成就",
                () => TrayQuestCenter_Click(this, new RoutedEventArgs()), TrayMenuIcon("trophy"));
            child.AddAction("赞助维护 / 激活卡密",
                () => TrayVipActivation_Click(this, new RoutedEventArgs()), TrayMenuIcon("star"));
        }, icon: TrayMenuIcon("trophy"));
        menu.AddAction("AI / 外部应用授权", ShowExternalApprovals, icon: TrayMenuIcon("shield-check"));
        menu.AddSeparator();
        menu.AddAction("设置", () => TraySettings_Click(this, new RoutedEventArgs()), icon: TrayMenuIcon("settings"));
        menu.AddAction(_listenerServicesPaused ? "恢复全部服务" : "暂停全部服务",
            () => TrayToggleMousePanelService_Click(this, new RoutedEventArgs()),
            icon: TrayMenuIcon(_listenerServicesPaused ? "play" : "pause"));
        menu.AddAction("重启", () => TrayRestart_Click(this, new RoutedEventArgs()),
            icon: TrayMenuIcon("refresh"));
        menu.AddAction("退出", () => TrayExit_Click(this, new RoutedEventArgs()),
            destructive: true, icon: TrayMenuIcon("logout", destructive: true));
        return menu;
    }

    private void ShowTrayMenu(MainWindow window)
    {
        if (_trayMenu is not null) _trayMenu.IsOpen = false;
        var menu = CreateTrayMenu();
        _trayMenu = menu;
        var pointer = Forms.Cursor.Position;
        var work = Forms.Screen.FromPoint(pointer).WorkingArea;
        var source = System.Windows.PresentationSource.FromVisual(window);
        var fromDevice = source?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
        var cursor = fromDevice.Transform(new System.Windows.Point(pointer.X, pointer.Y));
        var area = new System.Windows.Rect(
            fromDevice.Transform(new System.Windows.Point(work.Left, work.Top)),
            fromDevice.Transform(new System.Windows.Point(work.Right, work.Bottom)));
        var helper = new System.Windows.Interop.WindowInteropHelper(window);
        if (helper.Handle != IntPtr.Zero) Win32Native.SetForegroundWindow(helper.Handle);
        menu.ShowAtScreenPoint(cursor, area);
    }

    private static Icon? TryCreateNotifyIcon()
    {
        try
        {
            var resource = WpfApplication.GetResourceStream(new Uri("/Yanzi;component/yanzi.ico", UriKind.Relative));
            if (resource == null)
            {
                return null;
            }

            using var icon = new Icon(resource.Stream);
            return (Icon)icon.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static Icon? TryCreateDisabledNotifyIcon()
    {
        try
        {
            using var bitmap = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(System.Drawing.Color.Transparent);
                using var fill = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 96, 96, 96));
                using var border = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 150, 150, 150), 2);
                g.FillEllipse(fill, 4, 4, 24, 24);
                g.DrawEllipse(border, 4, 4, 24, 24);
                using var slash = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 220, 220, 220), 3);
                g.DrawLine(slash, 10, 22, 22, 10);
            }

            return Icon.FromHandle(bitmap.GetHicon());
        }
        catch
        {
            return null;
        }
    }

    public static void EnableSilentLoading(Window window)
    {
        var startupLocation = window.WindowStartupLocation;
        var originalWidth = window.Width;
        var originalHeight = window.Height;
        var originalSizeToContent = window.SizeToContent;
        var originalShowInTaskbar = window.ShowInTaskbar;
        var originalResizeMode = window.ResizeMode;
        var isFirstRender = true;

        window.ShowInTaskbar = false;
        window.ResizeMode = ResizeMode.NoResize;
        window.Background = new SolidColorBrush(WpfColor.FromRgb(17, 17, 17));

        void RevealWindow()
        {
            if (!isFirstRender)
            {
                return;
            }

            isFirstRender = false;

            try
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (handle != IntPtr.Zero)
                {
                    int disableTransitions = 1;
                    DwmSetWindowAttribute(handle, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref disableTransitions, sizeof(int));
                }

                window.SizeToContent = originalSizeToContent;
                if (!double.IsNaN(originalWidth)) window.Width = originalWidth;
                if (!double.IsNaN(originalHeight)) window.Height = originalHeight;

                if (startupLocation == WindowStartupLocation.CenterOwner && window.Owner != null)
                {
                    window.Left = window.Owner.Left + (window.Owner.Width - window.Width) / 2;
                    window.Top = window.Owner.Top + (window.Owner.Height - window.Height) / 2;
                }
                else if (startupLocation == WindowStartupLocation.CenterScreen)
                {
                    var screenWidth = SystemParameters.PrimaryScreenWidth;
                    var screenHeight = SystemParameters.PrimaryScreenHeight;
                    window.Left = (screenWidth - window.Width) / 2;
                    window.Top = (screenHeight - window.Height) / 2;
                }

                window.ShowInTaskbar = originalShowInTaskbar;
                window.ResizeMode = originalResizeMode;
                window.Opacity = 1;

                if (handle != IntPtr.Zero)
                {
                    int disableTransitions = 0;
                    DwmSetWindowAttribute(handle, 3, ref disableTransitions, sizeof(int));
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"EnableSilentLoading.RevealWindow error: {ex.Message}");
            }
        }

        window.Loaded += (_, _) => window.Dispatcher.BeginInvoke((Action)RevealWindow, DispatcherPriority.Loaded);
        window.ContentRendered += (_, _) => window.Dispatcher.BeginInvoke((Action)RevealWindow, DispatcherPriority.Render);
    }

    public new static App? Current => System.Windows.Application.Current as App;

    private static App? CurrentApp => Current as App;

    public void OpenSettingsWindow(string? sectionKey = null)
    {
        if (MainWindow is not MainWindow mainWindow)
        {
            return;
        }

        try
        {
            HostAssets.AppendLog($"Settings window open requested: section={sectionKey ?? "default"}, existing={_settingsWindow != null && _settingsWindow.IsLoaded}, visible={_settingsWindow?.IsVisible ?? false}, opacity={_settingsWindow?.Opacity.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"}.");
            if (_settingsWindow == null)
            {
                HostAssets.AppendLog("Settings window not cached, creating new instance.");
                _settingsWindow = new SettingsWindow(mainWindow);
                var helper = new System.Windows.Interop.WindowInteropHelper(_settingsWindow);
                helper.EnsureHandle();
                UpdateWindowDwmTheme(_settingsWindow);
                HostAssets.AppendLog("Settings window created.");
            }
            else if (!_settingsWindow.IsLoaded)
            {
                HostAssets.AppendLog($"Settings window exists but not loaded yet. visibility={_settingsWindow.Visibility}, opacity={_settingsWindow.Opacity}, windowState={_settingsWindow.WindowState}.");
            }

            // An owned settings window stays above a Topmost AI chat window.
            if (string.Equals(sectionKey, "ai", StringComparison.OrdinalIgnoreCase) &&
                mainWindow.IsVisible && _settingsWindow.Owner != mainWindow)
                _settingsWindow.Owner = mainWindow;

            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                HostAssets.AppendLog("Settings window was minimized, restoring to normal.");
                _settingsWindow.WindowState = WindowState.Normal;
            }

            if (!_settingsWindow.IsVisible)
            {
                HostAssets.AppendLog($"Settings window is not visible before Show(). opacity={_settingsWindow.Opacity}, visibility={_settingsWindow.Visibility}.");

                // 离屏预渲染：窗口先在屏幕外完成首帧渲染，再回到原位置。
                // 直接 Show 会让 DWM 在 WPF 呈现首帧前合成未初始化的白色表面（闪白）。
                // NavigateTo 的重活在离屏阶段同步执行，首个可见帧即为完整的目标分区界面。
                _settingsWindow.ShowOffscreen(() =>
                {
                    _settingsWindow.Activate();
                    _settingsWindow.Focus();
                });
                _settingsWindow.NavigateTo(sectionKey);
            }
            else
            {
                _settingsWindow.Opacity = 1;
                _settingsWindow.NavigateTo(sectionKey);
                _settingsWindow.Activate();
                _settingsWindow.Focus();
                HostAssets.AppendLog($"Settings window activated. opacity={_settingsWindow.Opacity}, active={_settingsWindow.IsActive}.");
            }
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Settings window open failed: {ex}");
            try
            {
                _settingsWindow = new SettingsWindow(mainWindow);
                var helper = new System.Windows.Interop.WindowInteropHelper(_settingsWindow);
                helper.EnsureHandle();
                UpdateWindowDwmTheme(_settingsWindow);

                _settingsWindow.ShowOffscreen(() =>
                {
                    _settingsWindow.Activate();
                    _settingsWindow.Focus();
                });
                _settingsWindow.NavigateTo(sectionKey);
            }
            catch (Exception ex2)
            {
                HostAssets.AppendLog($"Settings window fallback recreation failed: {ex2}");
            }
        }
    }

    public void ReloadSettingsWindowIfOpen()
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (_settingsWindow != null)
                {
                    _settingsWindow.ReloadSettingsFromDisk();
                    HostAssets.AppendLog("Settings window settings reloaded from disk due to external sync.");
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"Error reloading settings window: {ex.Message}");
            }
        });
    }

    private void OpenDispatchCenterWindow()
    {
        if (_dispatchCenterWindow == null || !_dispatchCenterWindow.IsLoaded)
        {
            _dispatchCenterWindow = new DispatchCenterWindow(() =>
                (MainWindow as MainWindow)?.DispatchNextRunsSnapshot()
                    ?? new Dictionary<string, DateTime>());
            _dispatchCenterWindow.Closed += (_, _) => _dispatchCenterWindow = null;
        }
        if (!_dispatchCenterWindow.IsVisible) _dispatchCenterWindow.Show();
        if (_dispatchCenterWindow.WindowState == WindowState.Minimized)
            _dispatchCenterWindow.WindowState = WindowState.Normal;
        _dispatchCenterWindow.Activate();
    }

    public void OpenRunningExtensionsWindow()
    {
        if (_runningExtensionsWindow == null || !_runningExtensionsWindow.IsLoaded)
        {
            _runningExtensionsWindow = new RunningExtensionsWindow();
            _runningExtensionsWindow.Closed += (_, _) => _runningExtensionsWindow = null;
        }

        if (!_runningExtensionsWindow.IsVisible)
        {
            _runningExtensionsWindow.Show();
        }

        if (_runningExtensionsWindow.WindowState == System.Windows.WindowState.Minimized)
        {
            _runningExtensionsWindow.WindowState = System.Windows.WindowState.Normal;
        }

        _runningExtensionsWindow.Activate();
        _runningExtensionsWindow.Focus();
    }

    private static string _currentThemeMode = "Dark";

    public static void ApplyTheme(string themeMode)
    {
        _currentThemeMode = themeMode;

        bool useLightTheme = false;
        if (string.Equals(themeMode, "System", StringComparison.OrdinalIgnoreCase))
        {
            useLightTheme = IsSystemLightTheme();
        }
        else if (string.Equals(themeMode, "Light", StringComparison.OrdinalIgnoreCase))
        {
            useLightTheme = true;
        }

        string themeUri = useLightTheme
            ? "/Themes/LightTheme.xaml"
            : "/Themes/DarkTheme.xaml";

        var mergedDicts = Current?.Resources?.MergedDictionaries;
        if (mergedDicts == null)
        {
            return;
        }

        var existingThemeDict = mergedDicts.FirstOrDefault(static d =>
            d.Source != null && d.Source.OriginalString.Contains("Theme.xaml"));

        if (existingThemeDict != null)
        {
            if (existingThemeDict.Source.OriginalString == themeUri)
                return;

            mergedDicts.Remove(existingThemeDict);
        }

        mergedDicts.Insert(0, new ResourceDictionary { Source = new Uri("/Yanzi;component" + themeUri, UriKind.Relative) });
        UpdateAllWindowDwmThemes();
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General)
        {
            if (string.Equals(_currentThemeMode, "System", StringComparison.OrdinalIgnoreCase))
            {
                Dispatcher.Invoke(() => ApplyTheme("System"));
            }
        }
    }
}

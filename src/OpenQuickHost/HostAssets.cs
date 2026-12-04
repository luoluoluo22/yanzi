using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace OpenQuickHost;

public static class HostAssets
{
    private const string DevWorkspacePath = @"F:\Desktop\kaifa\OpenQuickHost";
    private const long MaxLogFileBytes = 8L * 1024 * 1024;
    private const int MaxQueuedLogLines = 4096;
    private const int MaxLogFlushLines = 256;

    private static readonly ConcurrentQueue<string> PendingLogLines = new();
    private static readonly ConcurrentQueue<string> PendingCloudDiagnosticLines = new();
    private static readonly AutoResetEvent LogFlushSignal = new(false);
    private static int _logWorkerStarted;
    private static int _queuedLogLineCount;
    private static int _droppedLogLineCount;
    private static int _queuedCloudDiagnosticLineCount;
    private static int _droppedCloudDiagnosticLineCount;
    private static string? _isolatedVerificationDataRootPath;

    public static string InstallRootPath => AppDomain.CurrentDomain.BaseDirectory;

    public static string RootPath => DataRootPath;

    public static string DataRootPath =>
        _isolatedVerificationDataRootPath ?? HostRuntimeProfile.RuntimeDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            HostRuntimeProfile.DataDirectoryName);

    internal static IDisposable UseIsolatedDataRootForVerification(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw new ArgumentException("验证数据目录必须是绝对路径且为空。", nameof(path));
        }

        var previous = _isolatedVerificationDataRootPath;
        _isolatedVerificationDataRootPath = Path.GetFullPath(path);
        return new VerificationDataRootScope(() => _isolatedVerificationDataRootPath = previous);
    }

    internal static IDisposable UseExistingDataRootForVerification(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
        {
            throw new ArgumentException("现有验证数据目录必须是已存在的绝对路径。", nameof(path));
        }

        var previous = _isolatedVerificationDataRootPath;
        _isolatedVerificationDataRootPath = Path.GetFullPath(path);
        return new VerificationDataRootScope(() => _isolatedVerificationDataRootPath = previous);
    }

    private sealed class VerificationDataRootScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    public static string ExtensionsPath => ResolveDataDirectoryPath("Extensions");

    public static string CSharpCachePath => ResolveDataDirectoryPath("CSharpCache");

    public static string PendingExtensionUpdatesPath => ResolveDataDirectoryPath("PendingExtensionUpdates");

    public static string ExtensionRecycleBinPath => ResolveDataDirectoryPath("ExtensionRecycleBin");

    public static string ExtensionRecycleBinIndexPath => Path.Combine(ExtensionRecycleBinPath, "index.json");

    public static string DocsPath => ResolveDataDirectoryPath("docs");

    public static string PastedImagesPath => ResolveDataDirectoryPath("PastedImages");

    public static string PastedNotesPath => ResolveDataDirectoryPath("PastedNotes");

    public static string SkillsPath => ResolveDataDirectoryPath("skills");

    // Read-only source shipped with the currently running Yanzi build; never use the mutable legacy data copy for exports.
    public static string BundledSkillsPath => Path.Combine(InstallRootPath, "skills");

    public static string DocsReadmePath => Path.Combine(DocsPath, "README.txt");

    public static string LogsPath => ResolveDataDirectoryPath("logs");

    public static string HostLogPath => Path.Combine(LogsPath, HostRuntimeProfile.IsRuntime ? "runtime.log" : "shell.log");

    public static string DevDebugLogPath => Path.Combine(LogsPath, "dev-debug.log");

    public static string CloudSyncDiagnosticsLogPath => Path.Combine(LogsPath, "cloud-sync-diagnostics.log");

    public static string RecentCommandsPath => ResolveDataFilePath("recent-commands.txt");

    public static string MarketplacePath => ResolveDataFilePath("marketplace.txt");

    public static string MobileInboxPath => ResolveDataFilePath("mobile-inbox.jsonl");

    public static string LogoPath => Path.Combine(InstallRootPath, "logo.png");

    public static string WebDavSyncStatePath => ResolveDataFilePath("webdav-sync-state.json");

    public static string SearchMemoryPath => ResolveDataFilePath("search-memory.json");

    public static string EverythingRuntimeDataPath => ResolveDataDirectoryPath("EverythingRuntime");

    public static string EverythingRuntimeConfigPath => Path.Combine(EverythingRuntimeDataPath, "Everything-Yanzi.ini");

    public static string EverythingRuntimeDatabasePath => Path.Combine(EverythingRuntimeDataPath, "Everything-Yanzi.db");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(ExtensionsPath);
        Directory.CreateDirectory(ExtensionRecycleBinPath);
        Directory.CreateDirectory(DocsPath);
        Directory.CreateDirectory(PastedImagesPath);
        Directory.CreateDirectory(PastedNotesPath);
        Directory.CreateDirectory(LogsPath);
        Directory.CreateDirectory(SkillsPath);

        EnsureFile(
            DocsReadmePath,
            """
            燕子 (Swallow Launcher) 文档中心

            当前宿主已支持：
            - 本地扩展目录扫描
            - 云端扩展同步
            - 扩展包上传与下载

            本地扩展目录：
            Extensions
            """);
        EnsureFile(
            MarketplacePath,
            """
            燕子 插件市场占位页

            当前阶段：
            - 云端同步后端已部署
            - 扩展元数据和扩展包已可上传
            - 下一步可以把这里接成真实市场页
            """);
        EnsureFile(
            HostLogPath,
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Swallow Launcher initialized.{Environment.NewLine}");
        EnsureFile(
            RecentCommandsPath,
            "最近执行命令会追加在这里。");
    }

    public static string ResolveDataFilePath(string fileName)
    {
        Directory.CreateDirectory(DataRootPath);
        MigrateLegacyFile(fileName);
        return Path.Combine(DataRootPath, fileName);
    }

    public static string ResolveDataDirectoryPath(string directoryName)
    {
        Directory.CreateDirectory(DataRootPath);
        MigrateLegacyDirectory(directoryName);
        return Path.Combine(DataRootPath, directoryName);
    }

    public static void AppendRecent(string title)
    {
        EnsureCreated();
        SafeFile.TryAppendAllText(
            RecentCommandsPath,
            $"{Environment.NewLine}[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {title}");
    }

    /// <summary>
    /// 热路径调试日志开关：设置环境变量 YANZI_VERBOSE_LOG=1 后才输出。
    /// 轮盘每 tick 的命中/可见性日志等会以约 60 行/秒撑爆 host.log，默认必须静默。
    /// </summary>
    public static bool VerboseLogEnabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("YANZI_VERBOSE_LOG"), "1", StringComparison.OrdinalIgnoreCase);

    /// <summary>调试级日志：仅在 VerboseLogEnabled 时入队，热路径调用无 IO/队列开销（除一次属性读）。</summary>
    public static void AppendDebug(string message)
    {
        if (!VerboseLogEnabled)
        {
            return;
        }

        AppendLog(message);
    }

    public static void AppendLog(string message)
    {
        var line = $"{Environment.NewLine}[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
        if (Interlocked.Increment(ref _queuedLogLineCount) > MaxQueuedLogLines)
        {
            Interlocked.Decrement(ref _queuedLogLineCount);
            Interlocked.Increment(ref _droppedLogLineCount);
            return;
        }

        PendingLogLines.Enqueue(line);
        EnsureLogWorkerStarted();
        LogFlushSignal.Set();
    }

    public static void AppendDevLog(string message)
    {
        try
        {
            if (!Directory.Exists(DevWorkspacePath))
            {
                return;
            }

            EnsureCreated();
            RotateFileIfTooLarge(DevDebugLogPath, MaxLogFileBytes);
            SafeFile.TryAppendAllText(
                DevDebugLogPath,
                $"{Environment.NewLine}[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}");
        }
        catch
        {
            // 轮转竞争等异常静默放弃：这里抛出的异常会顶替调用方的业务异常
        }
    }

    public static void AppendCloudSyncDiagnosticLog(string message)
    {
        var line = $"{Environment.NewLine}[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
        // Keep failure signals in the main log even if the detailed queue is full.
        if (message.Contains(" failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains(" blocked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains(" conflict", StringComparison.OrdinalIgnoreCase) ||
            message.Contains(" cooldown", StringComparison.OrdinalIgnoreCase))
        {
            AppendLog($"[CloudSyncDiag] {message}");
        }

        if (Interlocked.Increment(ref _queuedCloudDiagnosticLineCount) > MaxQueuedLogLines)
        {
            Interlocked.Decrement(ref _queuedCloudDiagnosticLineCount);
            Interlocked.Increment(ref _droppedCloudDiagnosticLineCount);
            return;
        }

        PendingCloudDiagnosticLines.Enqueue(line);
        EnsureLogWorkerStarted();
        LogFlushSignal.Set();
    }

    public static IReadOnlyList<string> ReadHostLogTailLines(int maxBytes, int maxLines)
    {
        return ReadTailLines(HostLogPath, maxBytes, maxLines);
    }

    private static IReadOnlyList<string> ReadTailLines(string path, int maxBytes, int maxLines)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length <= 0)
        {
            return [];
        }

        var bytesToRead = (int)Math.Min(stream.Length, maxBytes);
        stream.Seek(-bytesToRead, SeekOrigin.End);
        using var reader = new StreamReader(stream);
        if (bytesToRead < stream.Length)
        {
            _ = reader.ReadLine();
        }

        var content = reader.ReadToEnd();
        return content
            .Split([Environment.NewLine, "\n"], StringSplitOptions.RemoveEmptyEntries)
            .TakeLast(maxLines)
            .ToArray();
    }

    private static void RotateFileIfTooLarge(string path, long maxBytes)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists || fileInfo.Length <= maxBytes)
            {
                return;
            }

            var archivePath = path + ".1";
            if (File.Exists(archivePath))
            {
                File.Delete(archivePath);
            }

            File.Move(path, archivePath);
        }
        catch
        {
            // Logging must never block normal app execution.
        }
    }

    private static void EnsureLogWorkerStarted()
    {
        if (Interlocked.Exchange(ref _logWorkerStarted, 1) == 1)
        {
            return;
        }

        _ = Task.Factory.StartNew(
            LogWorkerLoop,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static void LogWorkerLoop()
    {
        while (true)
        {
            LogFlushSignal.WaitOne(TimeSpan.FromSeconds(1));
            FlushPendingLogLines();
            FlushPendingCloudDiagnosticLines();
        }
    }

    private static void FlushPendingLogLines()
    {
        if (PendingLogLines.IsEmpty && Volatile.Read(ref _droppedLogLineCount) == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(LogsPath);
            EnsureFile(
                HostLogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Swallow Launcher initialized.{Environment.NewLine}");
            RotateFileIfTooLarge(HostLogPath, MaxLogFileBytes);

            var builder = new StringBuilder(capacity: 8192);
            var batch = PendingLogLines.Take(MaxLogFlushLines).ToArray();
            foreach (var line in batch)
            {
                builder.Append(line);
            }

            var dropped = Volatile.Read(ref _droppedLogLineCount);
            if (dropped > 0)
            {
                builder.Append($"{Environment.NewLine}[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Host log queue overflow: dropped={dropped} lines.");
            }

            if (builder.Length > 0)
            {
                File.AppendAllText(HostLogPath, builder.ToString());
            }

            for (var index = 0; index < batch.Length; index++)
            {
                if (PendingLogLines.TryDequeue(out _))
                {
                    Interlocked.Decrement(ref _queuedLogLineCount);
                }
            }
            if (dropped > 0) Interlocked.Add(ref _droppedLogLineCount, -dropped);

            if (!PendingLogLines.IsEmpty)
            {
                LogFlushSignal.Set();
            }
        }
        catch
        {
            // Logging must never block normal app execution.
        }
    }

    private static void FlushPendingCloudDiagnosticLines()
    {
        if (PendingCloudDiagnosticLines.IsEmpty && Volatile.Read(ref _droppedCloudDiagnosticLineCount) == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(LogsPath);
            RotateFileIfTooLarge(CloudSyncDiagnosticsLogPath, MaxLogFileBytes);
            var builder = new StringBuilder(capacity: 8192);
            var batch = PendingCloudDiagnosticLines.Take(MaxLogFlushLines).ToArray();
            foreach (var line in batch)
            {
                builder.Append(line);
            }

            var dropped = Volatile.Read(ref _droppedCloudDiagnosticLineCount);
            if (dropped > 0)
            {
                builder.Append($"{Environment.NewLine}[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Cloud diagnostic queue overflow: dropped={dropped} lines.");
            }

            if (builder.Length > 0)
            {
                File.AppendAllText(CloudSyncDiagnosticsLogPath, builder.ToString());
            }

            for (var index = 0; index < batch.Length; index++)
            {
                if (PendingCloudDiagnosticLines.TryDequeue(out _))
                {
                    Interlocked.Decrement(ref _queuedCloudDiagnosticLineCount);
                }
            }
            if (dropped > 0) Interlocked.Add(ref _droppedCloudDiagnosticLineCount, -dropped);

            if (!PendingCloudDiagnosticLines.IsEmpty)
            {
                LogFlushSignal.Set();
            }
        }
        catch
        {
            // Logging must never block cloud sync; unwritten records remain queued.
        }
    }

    private static void EnsureFile(string path, string content)
    {
        if (!File.Exists(path))
        {
            File.WriteAllText(path, content);
        }
    }

    private static void MigrateLegacyFile(string fileName)
    {
        if (HostRuntimeProfile.IsDevelopment || HostRuntimeProfile.RuntimeDataRoot != null) return;
        var legacyPath = Path.Combine(InstallRootPath, fileName);
        var targetPath = Path.Combine(DataRootPath, fileName);
        if (!File.Exists(legacyPath) || File.Exists(targetPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Copy(legacyPath, targetPath, overwrite: false);
        }
        catch
        {
            // Ignore migration failures and continue using the new location.
        }
    }

    private static void MigrateLegacyDirectory(string directoryName)
    {
        if (HostRuntimeProfile.IsDevelopment || HostRuntimeProfile.RuntimeDataRoot != null) return;
        var legacyPath = Path.Combine(InstallRootPath, directoryName);
        var targetPath = Path.Combine(DataRootPath, directoryName);
        if (!Directory.Exists(legacyPath) || Directory.Exists(targetPath))
        {
            return;
        }

        try
        {
            SafeFile.CopyDirectory(legacyPath, targetPath);
        }
        catch
        {
            // Ignore migration failures and continue using the new location.
        }
    }

    private static void CopyDirectory(string sourcePath, string targetPath)
    {
        Directory.CreateDirectory(targetPath);

        foreach (var directoryPath in Directory.GetDirectories(sourcePath, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourcePath, directoryPath);
            Directory.CreateDirectory(Path.Combine(targetPath, relativePath));
        }

        foreach (var filePath in Directory.GetFiles(sourcePath, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourcePath, filePath);
            var destinationPath = Path.Combine(targetPath, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(filePath, destinationPath, overwrite: false);
        }
    }
}

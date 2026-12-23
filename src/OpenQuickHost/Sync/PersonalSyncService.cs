using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenQuickHost.Sync;

public enum PersonalConfigSyncMode
{
    Bidirectional,
    UploadOnlyBackup,
    Disabled
}

public sealed partial class PersonalSyncService
{
    private const string RemoteIndexPath = "index.json";
    private static readonly SemaphoreSlim OperationLock = new(1, 1);
    private readonly IPersonalSyncBackend _backend;

    public PersonalSyncService(AppSettings settings, bool requireEnabled = true)
    {
        _backend = PersonalSyncBackendFactory.Create(settings, requireEnabled)
            ?? throw new InvalidOperationException("个人同步未完整配置。");
    }

    internal PersonalSyncService(IPersonalSyncBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public string SyncRootDisplay => _backend.DisplayRoot;

    public async Task ProbeAsync(CancellationToken cancellationToken = default)
    {
        await RunExclusiveAsync(
            "probe",
            async () =>
            {
                await ProbeCoreAsync(cancellationToken);
                return true;
            },
            cancellationToken);
    }

    public async Task<string?> TryReadExtensionDataTextAsync(string extensionId, string key, CancellationToken cancellationToken = default)
    {
        var result = await TryReadExtensionDataAsync(extensionId, key, cancellationToken);
        return result.Content;
    }

    public async Task<ExtensionDataReadResult> TryReadExtensionDataAsync(
        string extensionId,
        string key,
        CancellationToken cancellationToken = default)
    {
        if (!ExtensionDevicePolicy.ShouldSyncData(extensionId, key))
            return new ExtensionDataReadResult(null, null, false);
        var objectBytes = await _backend.TryReadBytesAsync(
            ExtensionDataObjectStore.BuildObjectPath(extensionId, key),
            cancellationToken);
        var value = ExtensionDataObjectStore.Deserialize(objectBytes, extensionId, key);
        if (value != null)
        {
            return new ExtensionDataReadResult(value.Deleted ? null : value.Content, value, false);
        }

        var legacyBytes = await _backend.TryReadBytesAsync(BuildExtensionDataPath(extensionId, key), cancellationToken);
        var legacyContent = legacyBytes == null ? null : Encoding.UTF8.GetString(legacyBytes);
        return new ExtensionDataReadResult(
            legacyContent,
            legacyContent == null ? null : ExtensionDataObjectStore.CreateLegacy(extensionId, key, legacyContent),
            legacyBytes != null);
    }

    public async Task<ExtensionDataWriteResult> WriteExtensionDataTextAsync(
        string extensionId, string key, string content, CancellationToken cancellationToken = default) =>
        await RunExclusiveAsync("write-extension-data",
            () => WriteExtensionDataCoreAsync(extensionId, key, content, deleted: false, expectedRevision: null, cancellationToken), cancellationToken);

    public async Task<ExtensionDataWriteResult> WriteExtensionDataWithCasAsync(
        string extensionId, string key, string content, long expectedRevision, CancellationToken cancellationToken = default) =>
        await RunExclusiveAsync("write-extension-data",
            () => WriteExtensionDataCoreAsync(extensionId, key, content, deleted: false, expectedRevision: expectedRevision, cancellationToken), cancellationToken);

    public async Task<ExtensionDataWriteResult> DeleteExtensionDataAsync(
        string extensionId,
        string key,
        CancellationToken cancellationToken = default)
    {
        return await RunExclusiveAsync(
            "delete-extension-data",
            () => WriteExtensionDataCoreAsync(extensionId, key, string.Empty, deleted: true, expectedRevision: null, cancellationToken),
            cancellationToken);
    }

    private async Task<ExtensionDataWriteResult> WriteExtensionDataCoreAsync(
        string extensionId,
        string key,
        string content,
        bool deleted,
        long? expectedRevision,
        CancellationToken cancellationToken)
    {
        if (!ExtensionDevicePolicy.ShouldSyncData(extensionId, key))
            throw new InvalidOperationException("设备独立数据不能写入个人云端。");
        var currentBytes = await _backend.TryReadBytesAsync(
            ExtensionDataObjectStore.BuildObjectPath(extensionId, key),
            cancellationToken);
        var observed = ExtensionDataObjectStore.Deserialize(currentBytes, extensionId, key);
        if (observed == null)
        {
            var legacyBytes = await _backend.TryReadBytesAsync(BuildExtensionDataPath(extensionId, key), cancellationToken);
            if (legacyBytes != null)
            {
                observed = ExtensionDataObjectStore.CreateLegacy(extensionId, key, Encoding.UTF8.GetString(legacyBytes));
            }
        }

        var normalizedContent = deleted ? string.Empty : content ?? string.Empty;
        var localHash = ExtensionDataObjectStore.ComputeContentHash(normalizedContent);
        if (observed != null &&
            observed.SchemaVersion >= ExtensionDataObjectStore.CurrentSchemaVersion &&
            observed.Deleted == deleted &&
            (deleted || localHash.Equals(observed.ContentHash, StringComparison.OrdinalIgnoreCase)))
        {
            if (deleted)
            {
                await _backend.DeleteFileAsync(BuildExtensionDataPath(extensionId, key), cancellationToken);
            }
            else
            {
                await _backend.WriteBytesAsync(
                    BuildExtensionDataPath(extensionId, key),
                    Encoding.UTF8.GetBytes(normalizedContent),
                    "text/plain; charset=utf-8",
                    cancellationToken);
            }
            await PublishExtensionDataKeysAsync(extensionId, [key], cancellationToken);
            return new ExtensionDataWriteResult(observed, true);
        }

        if (expectedRevision.HasValue && (observed?.Revision ?? 0) != expectedRevision.Value)
            throw new CloudSyncRevisionConflictException(AccountExtensionDataStore.BuildObjectId(extensionId, key), "Personal sync revision conflict.", expectedRevision.Value, observed?.Revision ?? 0);
        var localState = ExtensionDataSyncStateStore.Get(extensionId, key);
        if (!expectedRevision.HasValue && observed != null && ExtensionDataObjectStore.HasConcurrentChange(observed, localState, localHash, deleted))
        {
            ExtensionDataSyncStateStore.PreserveConflict(extensionId, key, normalizedContent, observed, deleted);
            throw new InvalidOperationException(
                $"扩展私有数据远端 rev {observed.Revision} 高于本机基线 rev {localState?.LastRemoteRevision ?? 0}，本地版本已保留为冲突副本。");
        }

        var proposed = deleted
            ? ExtensionDataObjectStore.CreateTombstone(extensionId, key, observed)
            : ExtensionDataObjectStore.CreateNext(extensionId, key, normalizedContent, observed);
        var serialized = ExtensionDataObjectStore.Serialize(proposed);
        if (observed?.SchemaVersion == 0)
        {
            await _backend.WriteBytesAsync(
                ExtensionDataObjectStore.BuildHistoryPath(observed),
                ExtensionDataObjectStore.Serialize(observed),
                "application/json; charset=utf-8",
                cancellationToken);
        }

        await _backend.WriteBytesAsync(
            ExtensionDataObjectStore.BuildHistoryPath(proposed),
            serialized,
            "application/json; charset=utf-8",
            cancellationToken);
        try
        {
            await _backend.WriteBytesAsync(
                ExtensionDataObjectStore.BuildObjectPath(extensionId, key),
                serialized,
                "application/json; charset=utf-8",
                cancellationToken);
        }
        catch (Exception ex)
        {
            var winner = await TryReadExtensionDataObjectAsync(extensionId, key, cancellationToken);
            if (winner != null && !winner.VersionId.Equals(proposed.VersionId, StringComparison.OrdinalIgnoreCase))
            {
                ExtensionDataSyncStateStore.PreserveConflict(extensionId, key, proposed.Content, winner, deleted);
                throw new InvalidOperationException("扩展私有数据发生并发写入，本地版本已保留为冲突副本。", ex);
            }
            throw;
        }

        var confirmed = await TryReadExtensionDataObjectAsync(extensionId, key, cancellationToken);
        if (confirmed == null || !confirmed.VersionId.Equals(proposed.VersionId, StringComparison.OrdinalIgnoreCase))
        {
            if (confirmed != null)
            {
                ExtensionDataSyncStateStore.PreserveConflict(extensionId, key, proposed.Content, confirmed, deleted);
            }
            throw new InvalidOperationException("扩展私有数据写入后校验失败，本地版本已保留，未静默覆盖远端。");
        }

        if (deleted)
        {
            await _backend.DeleteFileAsync(BuildExtensionDataPath(extensionId, key), cancellationToken);
        }
        else
        {
            // Keep the old raw path for older clients. New clients always read the versioned object first.
            await _backend.WriteBytesAsync(
                BuildExtensionDataPath(extensionId, key),
                Encoding.UTF8.GetBytes(normalizedContent),
                "text/plain; charset=utf-8",
                cancellationToken);
        }
        await PublishExtensionDataKeysAsync(extensionId, [key], cancellationToken);
        return new ExtensionDataWriteResult(confirmed, true);
    }

    private async Task<ExtensionDataObject?> TryReadExtensionDataObjectAsync(
        string extensionId,
        string key,
        CancellationToken cancellationToken)
    {
        var bytes = await _backend.TryReadBytesAsync(
            ExtensionDataObjectStore.BuildObjectPath(extensionId, key),
            cancellationToken);
        return ExtensionDataObjectStore.Deserialize(bytes, extensionId, key);
    }

    public async Task<WebDavSyncResult> SyncExtensionsAsync(
        PersonalConfigSyncMode configSyncMode = PersonalConfigSyncMode.Bidirectional,
        CancellationToken cancellationToken = default)
    {
        return await RunExclusiveAsync(
            "sync-extensions",
            () => SyncExtensionsCoreAsync(configSyncMode, cancellationToken),
            cancellationToken);
    }

    public async Task<WebDavYanmStateSyncResult> SyncYanmStateAsync(CancellationToken cancellationToken = default)
    {
        return await RunExclusiveAsync(
            "sync-yanm-state",
            () => SyncYanmStateCoreAsync(cancellationToken),
            cancellationToken);
    }

    public async Task<WebDavYanmStateSyncResult> BackupYanmStateAsync(CancellationToken cancellationToken = default)
    {
        return await RunExclusiveAsync(
            "backup-yanm-state",
            async () =>
            {
                await ProbeCoreAsync(cancellationToken);
                var settings = AppSettingsStore.Load();
                settings.Yanm ??= new YanmSettings();
                settings.Yanm.ComponentState ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var updatedAtUtc = DateTime.UtcNow;
                var uploaded = await UploadYanmStateAsync(CloneByJson(settings.Yanm), updatedAtUtc, cancellationToken);
                if (uploaded)
                {
                    SaveYanmStateUpdatedAtUtc(updatedAtUtc);
                }
                var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(
                    new WebDavYanmStateSnapshot { UpdatedAtUtc = updatedAtUtc.ToString("O"), Yanm = settings.Yanm },
                    JsonOptions));
                return new WebDavYanmStateSyncResult(uploaded, false, SyncRootDisplay, updatedAtUtc, bytes);
            },
            cancellationToken);
    }

    public async Task ClearCloudAsync(CancellationToken cancellationToken = default)
    {
        await RunExclusiveAsync(
            "clear-cloud",
            () => ClearCloudCoreAsync(cancellationToken),
            cancellationToken);
    }

    public async Task<IReadOnlyList<LauncherConfigRestorePointInfo>> GetLauncherConfigRestorePointsAsync(
        CancellationToken cancellationToken = default)
    {
        return await RunExclusiveAsync(
            "read-launcher-restore-points",
            async () =>
            {
                var bytes = await _backend.TryReadBytesAsync(LauncherConfigObjectStore.HistoryIndexPath, cancellationToken);
                var index = LauncherConfigObjectStore.DeserializeHistoryIndex(bytes);
                return (IReadOnlyList<LauncherConfigRestorePointInfo>)index.RestorePoints
                    .Where(static item => !string.IsNullOrWhiteSpace(item.RestorePointId) &&
                                          !string.IsNullOrWhiteSpace(item.Path))
                    .OrderByDescending(static item => item.Revision)
                    .Take(LauncherConfigObjectStore.MaxRestorePointCount)
                    .ToArray();
            },
            cancellationToken);
    }

    public async Task<CloudQuickPanelConfigSnapshot> LoadLauncherConfigRestorePointAsync(
        string restorePointId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(restorePointId))
        {
            throw new ArgumentException("恢复点 ID 不能为空。", nameof(restorePointId));
        }

        return await RunExclusiveAsync(
            "load-launcher-restore-point",
            async () =>
            {
                var indexBytes = await _backend.TryReadBytesAsync(LauncherConfigObjectStore.HistoryIndexPath, cancellationToken);
                var index = LauncherConfigObjectStore.DeserializeHistoryIndex(indexBytes);
                var info = index.RestorePoints.FirstOrDefault(item =>
                    item.RestorePointId.Equals(restorePointId.Trim(), StringComparison.Ordinal));
                if (info == null)
                {
                    throw new InvalidOperationException("个人仓库中找不到该配置恢复点。");
                }
                var normalizedPath = info.Path.Replace('\\', '/').Trim('/');
                if (!normalizedPath.StartsWith(LauncherConfigObjectStore.HistoryPointDirectoryPath + "/", StringComparison.Ordinal) ||
                    normalizedPath.Contains("../", StringComparison.Ordinal) ||
                    normalizedPath.Contains("/..", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("恢复点索引包含不安全路径。");
                }

                var pointBytes = await _backend.TryReadBytesAsync(normalizedPath, cancellationToken)
                                 ?? throw new FileNotFoundException("恢复点文件已不存在。", normalizedPath);
                var actualSha256 = Convert.ToHexString(SHA256.HashData(pointBytes)).ToLowerInvariant();
                if (!string.Equals(actualSha256, info.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("恢复点 SHA-256 校验失败，已拒绝应用可能损坏的配置。");
                }
                var point = LauncherConfigObjectStore.DeserializeRestorePoint(pointBytes)
                            ?? throw new InvalidDataException("恢复点 JSON 无法解析。");
                if (!string.Equals(point.RestorePointId, info.RestorePointId, StringComparison.Ordinal) ||
                    point.Objects.Count == 0)
                {
                    throw new InvalidDataException("恢复点内容与索引不一致。");
                }

                var snapshot = LauncherConfigObjectStore.Compose(
                    null,
                    point.Objects.Where(static item => !item.Deleted),
                    out var updatedAtUtc,
                    preferObjectsOverBase: true)
                    ?? throw new InvalidDataException("恢复点没有可应用的配置对象。");
                snapshot.UpdatedAtUtc = updatedAtUtc == DateTime.MinValue
                    ? point.CreatedAtUtc
                    : updatedAtUtc.ToString("O");
                return snapshot;
            },
            cancellationToken);
    }

    private async Task ProbeCoreAsync(CancellationToken cancellationToken)
    {
        CloudSyncDiagnostics.Log("PersonalSyncService", "Probe started", ("root", SyncRootDisplay));
        await _backend.ProbeAsync(cancellationToken);
        CloudSyncDiagnostics.Log("PersonalSyncService", "Probe completed", ("root", SyncRootDisplay));
    }

    private async Task<WebDavSyncResult> SyncExtensionsCoreAsync(
        PersonalConfigSyncMode configSyncMode,
        CancellationToken cancellationToken)
    {
        CloudSyncDiagnostics.Log("PersonalSyncService", "Extension sync started", ("root", SyncRootDisplay));
        await ProbeCoreAsync(cancellationToken);

        var remoteIndex = await LoadRemoteIndexAsync(cancellationToken);
        var localState = LoadLocalIndex();
        var snapshot = BuildLocalSnapshot(localState);
        var remoteMap = remoteIndex.Items.ToDictionary(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase);
        var localMap = snapshot.Items.ToDictionary(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase);
        var mergedMap = new Dictionary<string, WebDavSyncEntry>(StringComparer.OrdinalIgnoreCase);
        var uploaded = 0;
        var pulled = 0;
        var remoteIndexChanged = false;
        var packagesUploadOnly = configSyncMode == PersonalConfigSyncMode.UploadOnlyBackup;

        foreach (var extensionId in remoteMap.Keys.Union(localMap.Keys, StringComparer.OrdinalIgnoreCase))
        {
            localMap.TryGetValue(extensionId, out var localEntry);
            remoteMap.TryGetValue(extensionId, out var remoteEntry);

            if (localEntry == null)
            {
                if (remoteEntry == null)
                {
                    continue;
                }

                if (packagesUploadOnly)
                {
                    // 登录账号时扩展包由账号私有库负责拉取；个人仓库只保留备份，
                    // 不能把仓库中的旧包或已删除包反向装回本机。
                    mergedMap[extensionId] = remoteEntry;
                    continue;
                }

                var appliedNew = false;
                try
                {
                    if (await ApplyRemoteEntryAsync(remoteEntry, cancellationToken))
                    {
                        pulled++;
                        appliedNew = true;
                    }
                }
                catch (FileNotFoundException ex)
                {
                    throw new InvalidDataException("远端扩展包暂不可用，已停止同步并保留索引，请稍后重试。", ex);
                }

                if (appliedNew) mergedMap[extensionId] = remoteEntry;
                continue;
            }

            if (remoteEntry == null)
            {
                if (!localEntry.Deleted)
                {
                    await UploadPackageIfNeededAsync(localEntry, snapshot.PackageBytesByExtensionId, cancellationToken);
                    uploaded++;
                }

                mergedMap[extensionId] = localEntry;
                remoteIndexChanged = true;
                continue;
            }

            if (packagesUploadOnly)
            {
                // Account library remains authoritative for same-version edits and deletions.
                // Restore only an already-installed extension with a strictly newer backup,
                // never resurrect missing/deleted extensions or same-version local hot edits.
                if (ShouldRecoverNewerAccountBackup(localEntry, remoteEntry))
                {
                    BackupExtensionBeforePersonalRecovery(extensionId, localEntry.PackageHash);
                    if (await ApplyRemoteEntryAsync(remoteEntry, cancellationToken))
                    {
                        CleanupPersonalRecoveryBackupsAfterSuccess(extensionId);
                        pulled++;
                        CloudSyncDiagnostics.Log("PersonalSyncService",
                            "Recovered newer extension from verified personal backup",
                            ("extensionId", extensionId),
                            ("fromVersion", localEntry.Version),
                            ("toVersion", remoteEntry.Version));
                        mergedMap[extensionId] = remoteEntry;
                    }
                    else
                    {
                        mergedMap[extensionId] = remoteEntry;
                    }
                    continue;
                }

                if (ShouldPublishAccountBackup(localEntry, remoteEntry,
                        DeviceIdentityStore.GetOrCreateDesktopDeviceId()) &&
                    snapshot.PackageBytesByExtensionId.ContainsKey(extensionId))
                {
                    await UploadPackageIfNeededAsync(localEntry, snapshot.PackageBytesByExtensionId, cancellationToken);
                    mergedMap[extensionId] = localEntry;
                    uploaded++;
                    remoteIndexChanged = true;
                }
                else
                {
                    mergedMap[extensionId] = remoteEntry;
                }
                continue;
            }

            if (!packagesUploadOnly && HasConcurrentExtensionChanges(localEntry, remoteEntry))
            {
                snapshot.PackageBytesByExtensionId.TryGetValue(extensionId, out var localPackageBytes);
                ExtensionSyncConflictStore.Preserve(localEntry, remoteEntry, localPackageBytes);
                try
                {
                    if (await ApplyRemoteEntryAsync(remoteEntry, cancellationToken))
                    {
                        pulled++;
                        mergedMap[extensionId] = remoteEntry;
                    }
                    else
                    {
                        mergedMap[extensionId] = localEntry;
                    }
                    HostAssets.AppendLog(
                        $"Personal sync extension conflict preserved: id={extensionId}, localRevision={localEntry.Revision}, remoteRevision={remoteEntry.Revision}");
                    continue;
                }
                catch (FileNotFoundException ex)
                {
                    // A transient 404 is not evidence of an intentional deletion.
                    throw new InvalidDataException("远端扩展包暂不可用，已停止同步并保留索引，请稍后重试。", ex);
                }
            }

            var winner = ChooseExtensionEntry(localEntry, remoteEntry, configSyncMode);
            var loser = ReferenceEquals(winner, localEntry) ? remoteEntry : localEntry;

            if (ReferenceEquals(winner, localEntry))
            {
                if (!winner.Deleted &&
                    !string.Equals(remoteEntry.PackageHash, winner.PackageHash, StringComparison.OrdinalIgnoreCase))
                {
                    await UploadPackageIfNeededAsync(winner, snapshot.PackageBytesByExtensionId, cancellationToken);
                    uploaded++;
                }
                else if (!winner.Deleted &&
                         snapshot.PackageBytesByExtensionId.TryGetValue(extensionId, out var verifyBytes) &&
                         verifyBytes.Length > 5 * 1024 * 1024 &&
                         string.Equals(ComputeSha256(verifyBytes), winner.PackageHash, StringComparison.OrdinalIgnoreCase))
                {
                    // An apparently uploaded large package may have been truncated by Gitee.
                    var observed = await _backend.TryReadBytesAsync(winner.PackagePath, cancellationToken);
                    if (observed == null ||
                        !string.Equals(ComputeSha256(observed), winner.PackageHash, StringComparison.OrdinalIgnoreCase))
                    {
                        await UploadPackageIfNeededAsync(winner, snapshot.PackageBytesByExtensionId, cancellationToken);
                        uploaded++;
                    }
                }
                else if (winner.Deleted != loser.Deleted ||
                         !string.Equals(winner.UpdatedAtUtc, loser.UpdatedAtUtc, StringComparison.Ordinal))
                {
                    remoteIndexChanged = true;
                }
            }
            else
            {
                var appliedWinner = ExtensionContentEquivalent(localEntry, winner);
                try
                {
                    if (!appliedWinner && await ApplyRemoteEntryAsync(winner, cancellationToken))
                    {
                        pulled++;
                        appliedWinner = true;
                    }
                }
                catch (FileNotFoundException ex)
                {
                    throw new InvalidDataException("远端扩展包暂不可用，已停止同步并保留索引，请稍后重试。", ex);
                }
                if (!appliedWinner)
                {
                    mergedMap[extensionId] = localEntry;
                    continue;
                }
            }

            if (!EntriesEquivalent(winner, remoteEntry))
            {
                remoteIndexChanged = true;
            }

            mergedMap[extensionId] = winner;
        }

        var mergedIndex = new WebDavSyncIndex
        {
            Revision = mergedMap.Values.Select(static item => item.Revision).DefaultIfEmpty().Max(),
            UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            UpdatedByDeviceId = DeviceIdentityStore.GetOrCreateDesktopDeviceId(),
            UpdatedByDeviceName = DeviceIdentityStore.GetDesktopDisplayName(),
            Items = mergedMap.Values
                .OrderBy(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        var purgedPackagesCleaned = await CleanupPurgedRemotePackagesAsync(mergedIndex, cancellationToken);
        if (remoteIndexChanged || purgedPackagesCleaned || !IndexesEquivalent(remoteIndex, mergedIndex))
        {
            await SaveRemoteIndexAsync(mergedIndex, cancellationToken);
        }

        var localIndex = ClearLocalPendingFlags(mergedIndex);
        var localIndexMap = localIndex.Items.ToDictionary(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase);
        foreach (var command in LocalExtensionCatalog.LoadCommands())
        {
            if (!localIndexMap.TryGetValue(command.ExtensionId, out var entry) || entry.Deleted)
                continue;
            entry.LocalContentHash = ComputeSha256(ExtensionPackageService.BuildPackage(command, command.DeclaredVersion));
        }
        SaveLocalIndex(localIndex);
        var preferRemoteConfigOnConflict = pulled > 0 && uploaded == 0;
        var (configUploaded, configPulled) = configSyncMode switch
        {
            PersonalConfigSyncMode.UploadOnlyBackup =>
                (await BackupLauncherConfigAsync(cancellationToken), false),
            PersonalConfigSyncMode.Disabled => (false, false),
            _ => await SyncLauncherConfigAsync(preferRemoteConfigOnConflict, cancellationToken)
        };
        CloudSyncDiagnostics.Log(
            "PersonalSyncService",
            "Extension sync completed",
            ("uploaded", uploaded),
            ("pulled", pulled),
            ("configUploaded", configUploaded),
            ("configPulled", configPulled),
            ("configSyncMode", configSyncMode),
            ("preferRemoteConfigOnConflict", preferRemoteConfigOnConflict),
            ("root", SyncRootDisplay));
        return new WebDavSyncResult(uploaded, pulled, SyncRootDisplay, configUploaded, configPulled);
    }

    private async Task<WebDavYanmStateSyncResult> SyncYanmStateCoreAsync(CancellationToken cancellationToken)
    {
        CloudSyncDiagnostics.Log("PersonalSyncService", "Yanm state sync started", ("root", SyncRootDisplay));
        await ProbeCoreAsync(cancellationToken);

        var localSettings = AppSettingsStore.Load();
        localSettings.Yanm ??= new YanmSettings();
        localSettings.Yanm.ComponentState ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var localYanm = CloneByJson(localSettings.Yanm);
        var localUpdatedAtUtc = GetLocalYanmUpdatedAtUtc(localSettings);
        var remoteBytes = await _backend.TryReadBytesAsync("state/yanm-state.json", cancellationToken);
        var remote = remoteBytes is { Length: > 0 }
            ? JsonSerializer.Deserialize<WebDavYanmStateSnapshot>(Encoding.UTF8.GetString(remoteBytes), JsonOptions)
            : null;

        if (remote?.Yanm == null)
        {
            var legacyRemote = await TryLoadLegacyRemoteYanmStateAsync(cancellationToken);
            if (legacyRemote?.Yanm != null)
            {
                var legacyUpdatedAtUtc = TryParseUtc(legacyRemote.UpdatedAtUtc) ?? DateTime.MinValue;
                if (legacyUpdatedAtUtc > localUpdatedAtUtc.AddSeconds(1) || !HasYanmComponentState(localYanm))
                {
                    ApplyYanmStateSnapshot(legacyRemote.Yanm, legacyUpdatedAtUtc);
                    await UploadYanmStateAsync(legacyRemote.Yanm, legacyUpdatedAtUtc, cancellationToken);
                    return new WebDavYanmStateSyncResult(false, true, SyncRootDisplay, legacyUpdatedAtUtc, remoteBytes?.Length ?? 0);
                }
            }

            var uploadedAtUtc = DateTime.UtcNow;
            await UploadYanmStateAsync(localYanm, uploadedAtUtc, cancellationToken);
            SaveYanmStateUpdatedAtUtc(uploadedAtUtc);
            var uploadedBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new WebDavYanmStateSnapshot { UpdatedAtUtc = uploadedAtUtc.ToString("O"), Yanm = localYanm }, JsonOptions));
            return new WebDavYanmStateSyncResult(true, false, SyncRootDisplay, uploadedAtUtc, uploadedBytes);
        }

        var remoteUpdatedAtUtc = TryParseUtc(remote.UpdatedAtUtc) ?? DateTime.MinValue;
        var equivalent = AreJsonPayloadsEqual(localYanm, remote.Yanm);
        var payloadBytes = remoteBytes?.Length ?? Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(remote, JsonOptions));
        HostAssets.AppendLog(
            $"Personal sync Yanm state compare: equivalent={equivalent}, localUpdated={localUpdatedAtUtc:O}, remoteUpdated={remoteUpdatedAtUtc:O}, local={DescribeYanmForSync(localYanm)}, remote={DescribeYanmForSync(remote.Yanm)}");
        if (equivalent)
        {
            if (localUpdatedAtUtc == DateTime.MinValue && remoteUpdatedAtUtc > DateTime.MinValue)
            {
                SaveYanmStateUpdatedAtUtc(remoteUpdatedAtUtc);
            }

            return new WebDavYanmStateSyncResult(false, false, SyncRootDisplay, remoteUpdatedAtUtc, payloadBytes);
        }

        if (ShouldPreferRemoteYanmState(localUpdatedAtUtc, remoteUpdatedAtUtc, localYanm, remote.Yanm))
        {
            ApplyYanmStateSnapshot(remote.Yanm, remoteUpdatedAtUtc);
            return new WebDavYanmStateSyncResult(false, true, SyncRootDisplay, remoteUpdatedAtUtc, payloadBytes);
        }

        if (!HasYanmComponentState(localYanm) && HasYanmComponentState(remote.Yanm))
        {
            HostAssets.AppendLog(
                $"Personal sync Yanm state pulled to protect remote component data: localUpdated={localUpdatedAtUtc:O}, remoteUpdated={remoteUpdatedAtUtc:O}, local={DescribeYanmForSync(localYanm)}, remote={DescribeYanmForSync(remote.Yanm)}");
            ApplyYanmStateSnapshot(remote.Yanm, remoteUpdatedAtUtc);
            return new WebDavYanmStateSyncResult(false, true, SyncRootDisplay, remoteUpdatedAtUtc, payloadBytes);
        }

        var updatedAtUtc = DateTime.UtcNow;
        HostAssets.AppendLog(
            $"Personal sync Yanm state upload selected: local wins, localUpdated={localUpdatedAtUtc:O}, remoteUpdated={remoteUpdatedAtUtc:O}, local={DescribeYanmForSync(localYanm)}, remote={DescribeYanmForSync(remote.Yanm)}");
        await UploadYanmStateAsync(localYanm, updatedAtUtc, cancellationToken);
        SaveYanmStateUpdatedAtUtc(updatedAtUtc);
        var uploadBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new WebDavYanmStateSnapshot { UpdatedAtUtc = updatedAtUtc.ToString("O"), Yanm = localYanm }, JsonOptions));
        return new WebDavYanmStateSyncResult(true, false, SyncRootDisplay, updatedAtUtc, uploadBytes);
    }

    private async Task<bool> ClearCloudCoreAsync(CancellationToken cancellationToken)
    {
        await ProbeCoreAsync(cancellationToken);
        var purgeTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            RemoteIndexPath,
            "state/launcher-config.json",
            "state/yanm-state.json",
            LauncherConfigObjectStore.ManifestPath,
            LauncherConfigObjectStore.HistoryIndexPath,
            $"{LauncherConfigObjectStore.DirectoryPath}/yanm-layout.json"
        };

        var remoteIndex = await LoadRemoteIndexAsync(cancellationToken);
        foreach (var entry in remoteIndex.Items)
        {
            if (!string.IsNullOrWhiteSpace(entry.PackagePath))
            {
                purgeTargets.Add(entry.PackagePath);
            }
        }

        try
        {
            var historyBytes = await _backend.TryReadBytesAsync(LauncherConfigObjectStore.HistoryIndexPath, cancellationToken);
            var history = LauncherConfigObjectStore.DeserializeHistoryIndex(historyBytes);
            foreach (var restorePoint in history.RestorePoints)
            {
                if (!string.IsNullOrWhiteSpace(restorePoint.Path))
                {
                    purgeTargets.Add(restorePoint.Path);
                }
                if (!string.IsNullOrWhiteSpace(restorePoint.ChangeSetPath))
                {
                    purgeTargets.Add(restorePoint.ChangeSetPath);
                }
            }
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Personal sync clear restore history deferred: {ex.Message}");
        }

        foreach (var path in purgeTargets.OrderByDescending(static item => item.Length))
        {
            await _backend.DeleteFileAsync(path, cancellationToken);
        }

        if (File.Exists(HostAssets.WebDavSyncStatePath))
        {
            File.Delete(HostAssets.WebDavSyncStatePath);
        }

        return true;
    }

    private async Task<T> RunExclusiveAsync<T>(string operation, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        try
        {
            CloudSyncDiagnostics.Log("PersonalSyncService", "Operation waiting", ("operation", operation), ("root", SyncRootDisplay));
        }
        catch { }

        await OperationLock.WaitAsync(cancellationToken);

        try
        {
            try
            {
                CloudSyncDiagnostics.Log("PersonalSyncService", "Operation acquired", ("operation", operation), ("root", SyncRootDisplay));
            }
            catch { }

            return await action();
        }
        finally
        {
            OperationLock.Release();
            try
            {
                CloudSyncDiagnostics.Log("PersonalSyncService", "Operation released", ("operation", operation), ("root", SyncRootDisplay));
            }
            catch { }
        }
    }

    private async Task<(bool uploaded, bool pulled)> SyncLauncherConfigAsync(bool preferRemoteOnConflict, CancellationToken cancellationToken)
    {
        var localSettings = AppSettingsStore.Load();
        var localConfig = CloudQuickPanelConfigSnapshot.FromSettings(localSettings);
        var explicitLocalUpdatedAtUtc = TryParseUtc(localSettings.LauncherConfigUpdatedAtUtc);
        var legacyLocalUpdatedAtUtc = explicitLocalUpdatedAtUtc == null && HasMeaningfulLauncherConfig(localConfig) && File.Exists(AppSettingsStore.SettingsPath)
            ? File.GetLastWriteTimeUtc(AppSettingsStore.SettingsPath)
            : (DateTime?)null;
        var localUpdatedAtUtc = explicitLocalUpdatedAtUtc ?? legacyLocalUpdatedAtUtc ?? DateTime.MinValue;
        var remoteBytes = await _backend.TryReadBytesAsync("state/launcher-config.json", cancellationToken);
        var remote = remoteBytes is { Length: > 0 }
            ? JsonSerializer.Deserialize<WebDavLauncherConfigSnapshot>(Encoding.UTF8.GetString(remoteBytes), JsonOptions)
            : null;
        // A single pass determines presence and reads the objects. Previously
        // HasLauncherConfigObjectsAsync read the first present object, then
        // TryLoadLauncherConfigObjectsAsync fetched that object again.
        var (objectSnapshot, hasRemoteObjects) =
            await TryLoadLauncherConfigObjectsAsync(remote?.Config, cancellationToken);
        if (hasRemoteObjects)
            remote = objectSnapshot ?? remote;
        if (remote?.Config != null)
        {
            // 独立 yanm-state 是燕幕的唯一写入权威；旧主快照字段仅供迁移读取。
            remote.Config.Yanm = null;
        }

        if (remote?.Config == null)
        {
            if (CloudQuickPanelConfigSnapshot.IsInitialDefaultSnapshot(localConfig))
            {
                HostAssets.AppendLog("Personal sync launcher config upload skipped: local snapshot has no user content and remote is missing.");
                return (false, false);
            }

            var uploadedAtUtc = DateTime.UtcNow;
            if (!await UploadLauncherConfigAsync(localConfig, uploadedAtUtc, cancellationToken))
            {
                return (false, false);
            }

            SaveLauncherConfigUpdatedAtUtc(uploadedAtUtc);
            return (true, false);
        }

        var remoteUpdatedAtUtc = TryParseUtc(remote.UpdatedAtUtc) ?? DateTime.MinValue;

        // 排除 UpdatedAtUtc 时间戳在配置完全等价性检测中的虚假干扰
        var localTime = localConfig.UpdatedAtUtc;
        var remoteTime = remote.Config.UpdatedAtUtc;
        localConfig.UpdatedAtUtc = null;
        remote.Config.UpdatedAtUtc = null;
        var localMetadata = CaptureMetadata(localConfig);
        var remoteMetadata = CaptureMetadata(remote.Config);
        ClearMetadataForComparison(localConfig);
        ClearMetadataForComparison(remote.Config);

        var equivalent = AreJsonPayloadsEqual(localConfig, remote.Config);

        // 还原时间戳以保证后续时间戳判断逻辑正确
        localConfig.UpdatedAtUtc = localTime;
        remote.Config.UpdatedAtUtc = remoteTime;
        RestoreMetadata(localConfig, localMetadata);
        RestoreMetadata(remote.Config, remoteMetadata);

        if (equivalent)
        {
            if (!hasRemoteObjects && remote?.Config != null)
            {
                var backfillUpdatedAtUtc = remoteUpdatedAtUtc == DateTime.MinValue ? DateTime.UtcNow : remoteUpdatedAtUtc;
                if (!await UploadLauncherConfigAsync(localConfig, backfillUpdatedAtUtc, cancellationToken))
                {
                    return (false, false);
                }

                SaveLauncherConfigUpdatedAtUtc(backfillUpdatedAtUtc);
                HostAssets.AppendLog("Personal sync launcher config objects backfilled from legacy snapshot.");
                return (true, false);
            }

            // 如果内容完全等价，但本地时间戳与云端存在偏差，则直接将本地时间戳同步为云端时间戳，以防以后再次触发多余的重复判断
            if (remote != null && localSettings.LauncherConfigUpdatedAtUtc != remote.UpdatedAtUtc)
            {
                SaveLauncherConfigUpdatedAtUtc(remoteUpdatedAtUtc);
            }

            return (false, false);
        }

        if (preferRemoteOnConflict && HasMeaningfulLauncherConfig(remote.Config))
        {
            HostAssets.AppendLog(
                $"Personal sync launcher config preferred remote after package pull: localUpdated={localUpdatedAtUtc:O}, remoteUpdated={remoteUpdatedAtUtc:O}, remoteSource={remote.Config.SourceDeviceName ?? remote.Config.SourceDeviceId ?? "unknown"}");
            ApplyLauncherConfigSnapshot(remote.Config, remoteUpdatedAtUtc);
            return (false, true);
        }

        if (explicitLocalUpdatedAtUtc == null && legacyLocalUpdatedAtUtc == null)
        {
            if (HasMeaningfulLauncherConfig(remote.Config))
            {
                ApplyLauncherConfigSnapshot(remote.Config, remoteUpdatedAtUtc);
                return (false, true);
            }

            return (false, false);
        }

        if (ShouldPreferRemoteLauncherConfig(localUpdatedAtUtc, remoteUpdatedAtUtc, localConfig, remote.Config))
        {
            ApplyLauncherConfigSnapshot(remote.Config, remoteUpdatedAtUtc);
            return (false, true);
        }

        var updatedAtUtc = DateTime.UtcNow;
        if (!await UploadLauncherConfigAsync(localConfig, updatedAtUtc, cancellationToken))
        {
            return (false, false);
        }

        SaveLauncherConfigUpdatedAtUtc(updatedAtUtc);
        return (true, false);
    }

    private async Task<bool> BackupLauncherConfigAsync(CancellationToken cancellationToken)
    {
        var localConfig = CloudQuickPanelConfigSnapshot.FromSettings(AppSettingsStore.Load());
        if (CloudQuickPanelConfigSnapshot.IsInitialDefaultSnapshot(localConfig))
        {
            HostAssets.AppendLog("Personal sync launcher backup skipped: account-authoritative local snapshot has no user content.");
            return false;
        }

        var uploaded = await UploadLauncherConfigAsync(localConfig, DateTime.UtcNow, cancellationToken);
        HostAssets.AppendLog(uploaded
            ? "Personal sync launcher backup mirrored from account-authoritative local config."
            : "Personal sync launcher backup already matches account-authoritative local config.");
        return uploaded;
    }

    private async Task<WebDavYanmStateSnapshot?> TryLoadLegacyRemoteYanmStateAsync(CancellationToken cancellationToken)
    {
        var remoteBytes = await _backend.TryReadBytesAsync("state/launcher-config.json", cancellationToken);
        var remote = remoteBytes is { Length: > 0 }
            ? JsonSerializer.Deserialize<WebDavLauncherConfigSnapshot>(Encoding.UTF8.GetString(remoteBytes), JsonOptions)
            : null;
        var (objectSnapshot, _) = await TryLoadLauncherConfigObjectsAsync(remote?.Config, cancellationToken);
        remote = objectSnapshot ?? remote;
        return remote?.Config?.Yanm == null
            ? null
            : new WebDavYanmStateSnapshot
            {
                UpdatedAtUtc = remote.UpdatedAtUtc,
                Yanm = remote.Config.Yanm
            };
    }

    private async Task<bool> UploadLauncherConfigAsync(CloudQuickPanelConfigSnapshot config, DateTime updatedAtUtc, CancellationToken cancellationToken)
    {
        config.UpdatedAtUtc = updatedAtUtc.ToString("O");
        config.SourceDeviceId = DeviceIdentityStore.GetOrCreateDesktopDeviceId();
        config.SourceDeviceName = DeviceIdentityStore.GetDesktopDisplayName();
        config.HasUserContent = CloudQuickPanelConfigSnapshot.HasMeaningfulUserContent(config);
        config.IsInitialDefaultConfig = !config.HasUserContent;
        var snapshot = new WebDavLauncherConfigSnapshot
        {
            UpdatedAtUtc = updatedAtUtc.ToString("O"),
            Config = config
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot, JsonOptions));
        var writes = LauncherConfigObjectStore.PrepareWrites(config, updatedAtUtc);
        var changedWrites = new List<LauncherConfigObjectWrite>();
        var effectiveWrites = new List<LauncherConfigObjectWrite>();
        foreach (var write in writes)
        {
            var remoteBytes = await _backend.TryReadBytesAsync(write.Path, cancellationToken);
            var remoteEnvelope = LauncherConfigObjectStore.Deserialize(remoteBytes);
            if (LauncherConfigObjectStore.HasEquivalentPayload(write.Envelope, remoteEnvelope))
            {
                effectiveWrites.Add(LauncherConfigObjectStore.CreateWrite(remoteEnvelope!));
                continue;
            }

            changedWrites.Add(write);
            effectiveWrites.Add(write);
        }

        if (changedWrites.Count == 0)
        {
            HostAssets.AppendLog("Personal sync launcher config upload skipped: all object payloads are unchanged.");
            return false;
        }

        foreach (var write in changedWrites)
        {
            HostAssets.AppendLog($"Personal sync write started: path={write.Path}, bytes={write.Bytes.Length}, contentType=application/json");
            await _backend.WriteBytesAsync(write.Path, write.Bytes, "application/json", cancellationToken);
        }

        var manifestBytes = LauncherConfigObjectStore.SerializeManifest(
            LauncherConfigObjectStore.CreateManifest(effectiveWrites, updatedAtUtc));
        HostAssets.AppendLog($"Personal sync write started: path={LauncherConfigObjectStore.ManifestPath}, bytes={manifestBytes.Length}, contentType=application/json");
        await _backend.WriteBytesAsync(LauncherConfigObjectStore.ManifestPath, manifestBytes, "application/json", cancellationToken);

        var changeBytes = LauncherConfigObjectStore.SerializeChangeSet(
            LauncherConfigObjectStore.CreateChangeSet(changedWrites, updatedAtUtc, "launcher-config-sync"));
        var changePath = LauncherConfigObjectStore.GetChangePath(updatedAtUtc);
        HostAssets.AppendLog($"Personal sync write started: path={changePath}, bytes={changeBytes.Length}, contentType=application/json");
        await _backend.WriteBytesAsync(changePath, changeBytes, "application/json", cancellationToken);

        await WriteLauncherRestorePointAsync(effectiveWrites, changedWrites, updatedAtUtc, changePath, cancellationToken);

        HostAssets.AppendLog($"Personal sync write started: path=state/launcher-config.json, bytes={bytes.Length}, contentType=application/json");
        await _backend.WriteBytesAsync("state/launcher-config.json", bytes, "application/json", cancellationToken);
        HostAssets.AppendLog($"Personal sync launcher config uploaded: changedObjects={changedWrites.Count}, totalObjects={effectiveWrites.Count}");
        return true;
    }

    private async Task WriteLauncherRestorePointAsync(
        IReadOnlyList<LauncherConfigObjectWrite> effectiveWrites,
        IReadOnlyList<LauncherConfigObjectWrite> changedWrites,
        DateTime updatedAtUtc,
        string changeSetPath,
        CancellationToken cancellationToken)
    {
        var point = LauncherConfigObjectStore.CreateRestorePoint(
            effectiveWrites,
            changedWrites,
            updatedAtUtc,
            "launcher-config-sync");
        var pointBytes = LauncherConfigObjectStore.SerializeRestorePoint(point);
        var pointPath = LauncherConfigObjectStore.GetRestorePointPath(point);
        var sha256 = Convert.ToHexString(SHA256.HashData(pointBytes)).ToLowerInvariant();
        await _backend.WriteBytesAsync(pointPath, pointBytes, "application/json", cancellationToken);

        var indexBytes = await _backend.TryReadBytesAsync(LauncherConfigObjectStore.HistoryIndexPath, cancellationToken);
        LauncherConfigHistoryIndex index;
        try
        {
            index = LauncherConfigObjectStore.DeserializeHistoryIndex(indexBytes);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("云端备份目录损坏，已停止更新目录以保留历史备份。", ex);
        }
        index.RestorePoints.RemoveAll(item => item.RestorePointId.Equals(point.RestorePointId, StringComparison.Ordinal));
        index.RestorePoints.Add(new LauncherConfigRestorePointInfo
        {
            RestorePointId = point.RestorePointId,
            Revision = point.Revision,
            CreatedAtUtc = point.CreatedAtUtc,
            SourceDeviceId = point.SourceDeviceId,
            SourceDeviceName = point.SourceDeviceName,
            Reason = point.Reason,
            Path = pointPath,
            ChangeSetPath = changeSetPath,
            Sha256 = sha256,
            SizeBytes = pointBytes.Length,
            ObjectCount = point.Objects.Count,
            ChangedObjectIds = point.ChangedObjectIds.ToList()
        });
        index.RestorePoints = index.RestorePoints
            .OrderByDescending(static item => item.Revision)
            .ToList();
        var pruned = index.RestorePoints.Skip(LauncherConfigObjectStore.MaxRestorePointCount).ToArray();
        index.RestorePoints = index.RestorePoints.Take(LauncherConfigObjectStore.MaxRestorePointCount).ToList();
        index.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
        await _backend.WriteBytesAsync(
            LauncherConfigObjectStore.HistoryIndexPath,
            LauncherConfigObjectStore.SerializeHistoryIndex(index),
            "application/json",
            cancellationToken);

        foreach (var stale in pruned)
        {
            try
            {
                await _backend.DeleteFileAsync(stale.Path, cancellationToken);
                if (!string.IsNullOrWhiteSpace(stale.ChangeSetPath))
                {
                    await _backend.DeleteFileAsync(stale.ChangeSetPath, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"Personal sync restore point prune deferred: path={stale.Path}, error={ex.Message}");
            }
        }
        HostAssets.AppendLog(
            $"Personal sync restore point written: id={point.RestorePointId}, objects={point.Objects.Count}, changed={point.ChangedObjectIds.Count}, bytes={pointBytes.Length}");
    }

    private async Task<(WebDavLauncherConfigSnapshot? Snapshot, bool HasRemoteObjects)>
        TryLoadLauncherConfigObjectsAsync(
            CloudQuickPanelConfigSnapshot? baseSnapshot,
            CancellationToken cancellationToken)
    {
        var objects = new List<LauncherConfigObjectEnvelope>();
        var hasRemoteObjects = false;
        foreach (var definition in LauncherConfigObjectStore.Definitions)
        {
            var bytes = await _backend.TryReadBytesAsync(
                LauncherConfigObjectStore.GetPath(definition.ObjectId), cancellationToken);
            // Preserve the old presence check: even an invalid/non-deserializable
            // remote object is evidence that the cloud object store exists.
            hasRemoteObjects |= bytes is { Length: > 0 };
            var obj = LauncherConfigObjectStore.Deserialize(bytes);
            if (obj != null && obj.ObjectId.Equals(definition.ObjectId, StringComparison.OrdinalIgnoreCase))
                objects.Add(obj);
        }

        var snapshot = LauncherConfigObjectStore.Compose(baseSnapshot, objects, out var updatedAtUtc);
        var result = snapshot == null
            ? null
            : new WebDavLauncherConfigSnapshot
            {
                SchemaVersion = 2,
                UpdatedAtUtc = updatedAtUtc == DateTime.MinValue
                    ? snapshot.UpdatedAtUtc ?? string.Empty
                    : updatedAtUtc.ToString("O"),
                Config = snapshot
            };
        return (result, hasRemoteObjects);
    }

    private async Task<bool> UploadYanmStateAsync(YanmSettings yanm, DateTime updatedAtUtc, CancellationToken cancellationToken)
    {
        var remoteBytes = await _backend.TryReadBytesAsync("state/yanm-state.json", cancellationToken);
        if (remoteBytes is { Length: > 0 })
        {
            try
            {
                var remote = JsonSerializer.Deserialize<WebDavYanmStateSnapshot>(Encoding.UTF8.GetString(remoteBytes), JsonOptions);
                if (remote?.Yanm != null && AreJsonPayloadsEqual(yanm, remote.Yanm))
                {
                    HostAssets.AppendLog($"Personal sync Yanm state upload skipped: remote content is unchanged except metadata, local={DescribeYanmForSync(yanm)}, remoteUpdated={remote.UpdatedAtUtc}");
                    return false;
                }
            }
            catch (JsonException ex)
            {
                HostAssets.AppendLog($"Personal sync Yanm state unchanged check skipped: remote JSON parse failed: {ex.Message}");
            }
        }

        var snapshot = new WebDavYanmStateSnapshot
        {
            UpdatedAtUtc = updatedAtUtc.ToString("O"),
            Yanm = CloneByJson(yanm)
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot, JsonOptions));
        HostAssets.AppendLog($"Personal sync write started: path=state/yanm-state.json, bytes={bytes.Length}, contentType=application/json, yanm={DescribeYanmForSync(yanm)}");
        await _backend.WriteBytesAsync("state/yanm-state.json", bytes, "application/json", cancellationToken);
        return true;
    }

    private static void ApplyLauncherConfigSnapshot(CloudQuickPanelConfigSnapshot snapshot, DateTime updatedAtUtc)
    {
        var settings = AppSettingsStore.Load();
        var incoming = snapshot.ToAppSettings();
        settings.ThemeMode = incoming.ThemeMode;
        if (snapshot.AutoCloseToastEnabled != null) settings.AutoCloseToastEnabled = incoming.AutoCloseToastEnabled;
        if (snapshot.EnableAutoUpdate != null) settings.EnableAutoUpdate = incoming.EnableAutoUpdate;
        if (snapshot.EnableBrowserHelper != null) settings.EnableBrowserHelper = incoming.EnableBrowserHelper;
        if (snapshot.PreferManualExtensionEditor != null) settings.PreferManualExtensionEditor = incoming.PreferManualExtensionEditor;
        if (snapshot.EnableEverything != null)
        {
            HostAssets.AppendLog($"[PersonalSync] ApplyLauncherConfigSnapshot applying EnableEverything: {settings.EnableEverything} -> {incoming.EnableEverything}");
            settings.EnableEverything = incoming.EnableEverything;
        }
        settings.LauncherHotkey = incoming.LauncherHotkey;
        if (snapshot.AppShortcutBindings != null)
        {
            settings.AppShortcutBindings = new Dictionary<string, string>(
                incoming.AppShortcutBindings,
                StringComparer.OrdinalIgnoreCase);
        }
        settings.LaunchAtStartup = incoming.LaunchAtStartup;
        settings.RefreshCloudOnStartup = incoming.RefreshCloudOnStartup;
        settings.CloseToTray = incoming.CloseToTray;
        settings.QuickPanelTrigger = incoming.QuickPanelTrigger;
        settings.QuickPanelSlots = incoming.QuickPanelSlots;
        settings.QuickPanelGlobalGroups = incoming.QuickPanelGlobalGroups;
        settings.QuickPanelContextGroups = incoming.QuickPanelContextGroups;
        settings.SelectedQuickPanelGlobalGroupId = incoming.SelectedQuickPanelGlobalGroupId;
        settings.SelectedQuickPanelContextGroupId = incoming.SelectedQuickPanelContextGroupId;
        settings.GlobalFavoriteExtensionIds = incoming.GlobalFavoriteExtensionIds;
        settings.ContextFavoriteExtensionIds = incoming.ContextFavoriteExtensionIds;
        settings.DisabledExtensionIds = incoming.DisabledExtensionIds;
        settings.PinnedSearchScopeCommandIds = incoming.PinnedSearchScopeCommandIds;
        settings.QuickPanelMouseTriggers = incoming.QuickPanelMouseTriggers;
        if (snapshot.MouseGestureAppBindings != null) settings.MouseGestureAppBindings = incoming.MouseGestureAppBindings;
        if (snapshot.SearchScopeConfigs != null) settings.SearchScopeConfigs = incoming.SearchScopeConfigs;
        if (snapshot.EnvironmentVariables != null)
        {
            settings.EnvironmentVariables = AppEnvironmentVariableStore.PrepareSyncedMetadata(incoming.EnvironmentVariables);
        }
        settings.MouseGestureTriggerMode = MouseGestureTriggerModes.Normalize(incoming.MouseGestureTriggerMode);
        settings.WindowSnapAssistMouseTriggerMode = MouseTriggerModes.Normalize(incoming.WindowSnapAssistMouseTriggerMode);
        settings.EnableWindowSnapAssist = incoming.EnableWindowSnapAssist;
        settings.WindowSnapAssistHotkey = incoming.WindowSnapAssistHotkey;
        settings.WindowSnapAssistCustomLayouts = incoming.WindowSnapAssistCustomLayouts;
        settings.WindowBindings = incoming.WindowBindings;
        settings.EnableAgentApi = incoming.EnableAgentApi;
        settings.AgentApiPort = incoming.AgentApiPort;
        if (snapshot.YarnSelect != null)
        {
            settings.YarnSelect = incoming.YarnSelect;
        }

        if (snapshot.RadialMenu != null)
        {
            settings.RadialMenu = incoming.RadialMenu;
        }

        if (snapshot.YanyuRules != null)
        {
            settings.YanyuRules = incoming.YanyuRules;
        }

        if (HasAiConfigPayload(snapshot))
        {
            AiCredentialStore.PreserveLocalSecrets(settings, incoming);
            settings.AiBaseUrl = incoming.AiBaseUrl;
            settings.AiApiKey = incoming.AiApiKey;
            settings.AiModel = incoming.AiModel;
            settings.AiSystemPrompt = incoming.AiSystemPrompt;
            settings.AiServiceProviders = incoming.AiServiceProviders;
            settings.ActiveServiceProviderId = incoming.ActiveServiceProviderId;
        }

        settings.LauncherConfigUpdatedAtUtc = updatedAtUtc.ToString("O");
        AppSettingsStore.Save(settings);
    }

    private static void ApplyYanmStateSnapshot(YanmSettings yanm, DateTime updatedAtUtc)
    {
        var settings = AppSettingsStore.Load();
        settings.Yanm = CloneByJson(yanm);
        settings.YanmStateUpdatedAtUtc = updatedAtUtc.ToString("O");
        AppSettingsStore.Save(settings);
    }

    private static void SaveYanmStateUpdatedAtUtc(DateTime updatedAtUtc)
    {
        var settings = AppSettingsStore.Load();
        settings.YanmStateUpdatedAtUtc = updatedAtUtc.ToString("O");
        AppSettingsStore.Save(settings);
    }

    private static void SaveLauncherConfigUpdatedAtUtc(DateTime updatedAtUtc)
    {
        var settings = AppSettingsStore.Load();
        settings.LauncherConfigUpdatedAtUtc = updatedAtUtc.ToString("O");
        AppSettingsStore.Save(settings);
    }

    private static DateTime GetLocalYanmUpdatedAtUtc(AppSettings settings)
    {
        return TryParseUtc(settings.YanmStateUpdatedAtUtc) ?? DateTime.MinValue;
    }

    private static DateTime? TryParseUtc(string? value)
    {
        return DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static T CloneByJson<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, JsonOptions);
        return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? value;
    }

    private static bool AreJsonPayloadsEqual<T>(T left, T right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null) return false;

        if (left is YanmSettings leftYanm && right is YanmSettings rightYanm)
        {
            return AreYanmSettingsEqual(leftYanm, rightYanm);
        }

        return string.Equals(JsonSerializer.Serialize(left, JsonOptions), JsonSerializer.Serialize(right, JsonOptions), StringComparison.Ordinal);
    }

    private static bool AreYanmSettingsEqual(YanmSettings left, YanmSettings right)
    {
        if (left.Enabled != right.Enabled) return false;
        if (left.ActivationKey != right.ActivationKey) return false;
        if (left.CustomShortcut != right.CustomShortcut) return false;
        if (left.TriggerWinHold != right.TriggerWinHold) return false;
        if (left.TriggerWinDoubleTap != right.TriggerWinDoubleTap) return false;
        if (left.TriggerRightButtonDrag != right.TriggerRightButtonDrag) return false;
        if (left.TriggerMiddleButtonDrag != right.TriggerMiddleButtonDrag) return false;
        if (left.TriggerRightButtonLongPress != right.TriggerRightButtonLongPress) return false;
        if (left.TriggerMiddleButtonLongPress != right.TriggerMiddleButtonLongPress) return false;
        if (left.TriggerMiddleButtonDown != right.TriggerMiddleButtonDown) return false;
        if (left.TriggerX1ButtonDown != right.TriggerX1ButtonDown) return false;
        if (left.TriggerX2ButtonDown != right.TriggerX2ButtonDown) return false;
        if (left.TriggerHorizontalWheel != right.TriggerHorizontalWheel) return false;
        if (left.TriggerCtrlLeftClick != right.TriggerCtrlLeftClick) return false;
        if (left.TriggerCtrlLeftDrag != right.TriggerCtrlLeftDrag) return false;
        if (left.TriggerCtrlRightClick != right.TriggerCtrlRightClick) return false;
        if (left.TriggerCtrlMiddleClick != right.TriggerCtrlMiddleClick) return false;
        if (left.MouseTriggerMode != right.MouseTriggerMode) return false;
        if (left.DragThresholdPixels != right.DragThresholdPixels) return false;
        if (left.HoldDelayMilliseconds != right.HoldDelayMilliseconds) return false;
        if (left.GridSizePixels != right.GridSizePixels) return false;
        if (Math.Abs(left.OverlayOpacity - right.OverlayOpacity) > 0.001) return false;
        if (left.HasInitializedDefaultComponents != right.HasInitializedDefaultComponents) return false;
        if (left.DefaultComponentVersion != right.DefaultComponentVersion) return false;

        // Lists
        if (!AreListsEqual(left.WhitelistedProcesses, right.WhitelistedProcesses)) return false;
        if (!AreListsEqual(left.BlacklistedProcesses, right.BlacklistedProcesses)) return false;

        // Components
        if (!AreComponentsListsEqual(left.Components, right.Components)) return false;

        // ComponentState dictionary
        if (!AreDictionariesEqual(left.ComponentState, right.ComponentState)) return false;

        return true;
    }

    private static bool AreListsEqual(List<string>? left, List<string>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if ((left == null || left.Count == 0) && (right == null || right.Count == 0)) return true;
        if (left == null || right == null) return false;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i]) return false;
        }
        return true;
    }

    private static bool AreComponentsListsEqual(List<YanmComponentSettings>? left, List<YanmComponentSettings>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if ((left == null || left.Count == 0) && (right == null || right.Count == 0)) return true;
        if (left == null || right == null) return false;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            var leftJson = JsonSerializer.Serialize(left[i], JsonOptions);
            var rightJson = JsonSerializer.Serialize(right[i], JsonOptions);
            if (leftJson != rightJson) return false;
        }
        return true;
    }

    private static bool AreDictionariesEqual(Dictionary<string, string>? left, Dictionary<string, string>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if ((left == null || left.Count == 0) && (right == null || right.Count == 0)) return true;
        if (left == null || right == null) return false;
        if (left.Count != right.Count) return false;
        foreach (var kvp in left)
        {
            if (!right.TryGetValue(kvp.Key, out var val) || val != kvp.Value)
            {
                return false;
            }
        }
        return true;
    }

    private static string DescribeYanmForSync(YanmSettings? yanm)
    {
        if (yanm == null)
        {
            return "null";
        }

        var json = JsonSerializer.Serialize(yanm, JsonOptions);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).Substring(0, 12).ToLowerInvariant();
        return $"hash={hash}, enabled={yanm.Enabled}, activation={yanm.ActivationKey}, components={yanm.Components?.Count ?? 0}, stateKeys={yanm.ComponentState?.Count ?? 0}, defaultVersion={yanm.DefaultComponentVersion}";
    }


    private static bool HasMeaningfulLauncherConfig(CloudQuickPanelConfigSnapshot config)
    {
        return CloudQuickPanelConfigSnapshot.HasMeaningfulUserContent(config);
    }

    private static bool IsLikelyFreshLocalLauncherConfig(CloudQuickPanelConfigSnapshot config)
    {
        return CloudQuickPanelConfigSnapshot.IsInitialDefaultSnapshot(config);
    }

    private static bool ShouldPreferRemoteLauncherConfig(
        DateTime localUpdatedAtUtc,
        DateTime remoteUpdatedAtUtc,
        CloudQuickPanelConfigSnapshot localConfig,
        CloudQuickPanelConfigSnapshot remoteConfig)
    {
        if (remoteUpdatedAtUtc == DateTime.MinValue)
        {
            return false;
        }

        if (localUpdatedAtUtc == DateTime.MinValue)
        {
            return true;
        }

        var timeDelta = remoteUpdatedAtUtc - localUpdatedAtUtc;
        if (timeDelta > TimeSpan.FromSeconds(5))
        {
            return true;
        }

        if (timeDelta < TimeSpan.FromSeconds(-5))
        {
            return false;
        }

        if (IsLikelyFreshLocalLauncherConfig(localConfig))
        {
            return HasMeaningfulLauncherConfig(remoteConfig);
        }

        return false;
    }

    private static bool ShouldPreferRemoteYanmState(
        DateTime localUpdatedAtUtc,
        DateTime remoteUpdatedAtUtc,
        YanmSettings localYanm,
        YanmSettings remoteYanm)
    {
        if (remoteUpdatedAtUtc == DateTime.MinValue)
        {
            return false;
        }

        if (localUpdatedAtUtc == DateTime.MinValue)
        {
            return true;
        }

        var timeDelta = remoteUpdatedAtUtc - localUpdatedAtUtc;
        if (timeDelta > TimeSpan.FromSeconds(5))
        {
            return true;
        }

        if (timeDelta < TimeSpan.FromSeconds(-5))
        {
            return false;
        }

        return !HasYanmComponentState(localYanm) && HasYanmComponentState(remoteYanm);
    }

    private static bool HasAiConfigPayload(CloudQuickPanelConfigSnapshot snapshot)
    {
        return !string.IsNullOrWhiteSpace(snapshot.AiBaseUrl) ||
               !string.IsNullOrWhiteSpace(snapshot.AiApiKey) ||
               !string.IsNullOrWhiteSpace(snapshot.AiModel) ||
               !string.IsNullOrWhiteSpace(snapshot.AiSystemPrompt) ||
               !string.IsNullOrWhiteSpace(snapshot.ActiveServiceProviderId) ||
               snapshot.AiServiceProviders.Count > 0;
    }

    private static bool HasYanmComponentState(YanmSettings? yanm)
    {
        return yanm?.ComponentState?.Count > 0;
    }

    private static SnapshotMetadata CaptureMetadata(CloudQuickPanelConfigSnapshot config) =>
        new(config.SchemaVersion, config.SourceDeviceId, config.SourceDeviceName, config.IsInitialDefaultConfig, config.HasUserContent);

    private static void ClearMetadataForComparison(CloudQuickPanelConfigSnapshot config)
    {
        config.SchemaVersion = 0;
        config.SourceDeviceId = null;
        config.SourceDeviceName = null;
        config.IsInitialDefaultConfig = false;
        config.HasUserContent = false;
    }

    private static void RestoreMetadata(CloudQuickPanelConfigSnapshot config, SnapshotMetadata metadata)
    {
        config.SchemaVersion = metadata.SchemaVersion;
        config.SourceDeviceId = metadata.SourceDeviceId;
        config.SourceDeviceName = metadata.SourceDeviceName;
        config.IsInitialDefaultConfig = metadata.IsInitialDefaultConfig;
        config.HasUserContent = metadata.HasUserContent;
    }

    private sealed record SnapshotMetadata(
        int SchemaVersion,
        string? SourceDeviceId,
        string? SourceDeviceName,
        bool IsInitialDefaultConfig,
        bool HasUserContent);

    private static WebDavSyncIndex LoadLocalIndex()
    {
        try
        {
            if (!File.Exists(HostAssets.WebDavSyncStatePath))
            {
                return new WebDavSyncIndex();
            }

            var json = File.ReadAllText(HostAssets.WebDavSyncStatePath);
            return JsonSerializer.Deserialize<WebDavSyncIndex>(json, JsonOptions) ?? new WebDavSyncIndex();
        }
        catch
        {
            return new WebDavSyncIndex();
        }
    }

    private static void SaveLocalIndex(WebDavSyncIndex index)
    {
        File.WriteAllText(HostAssets.WebDavSyncStatePath, JsonSerializer.Serialize(index, JsonOptions));
    }

    private LocalSnapshot BuildLocalSnapshot(WebDavSyncIndex localState)
    {
        var stateMap = localState.Items.ToDictionary(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase);
        var items = new List<WebDavSyncEntry>();
        var packageBytesByExtensionId = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var command in LocalExtensionCatalog.LoadAllCommands())
        {
            if (!ExtensionDevicePolicy.ShouldSyncPackage(command.ExtensionId)) continue;
            if (string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath) || !Directory.Exists(command.ExtensionDirectoryPath))
            {
                continue;
            }

            var declaredVersion = command.DeclaredVersion;
            var packageBytes = ExtensionPackageService.BuildPackage(command, declaredVersion);
            var localContentHash = ComputeSha256(packageBytes);
            existingIds.Add(command.ExtensionId);
            stateMap.TryGetValue(command.ExtensionId, out var previous);
            var contentUnchanged = previous != null && !previous.Deleted &&
                string.Equals(string.IsNullOrWhiteSpace(previous.LocalContentHash) ? previous.PackageHash : previous.LocalContentHash,
                    localContentHash, StringComparison.OrdinalIgnoreCase);
            if (!contentUnchanged && previous != null && !previous.Deleted &&
                string.Equals(previous.Version, declaredVersion, StringComparison.OrdinalIgnoreCase) &&
                TryAutoBumpManifestPatchVersion(command.ExtensionDirectoryPath, declaredVersion, out var bumpedVersion))
            {
                HostAssets.AppendLog($"Personal sync auto-bumped extension version: id={command.ExtensionId} {declaredVersion} -> {bumpedVersion}");
                declaredVersion = bumpedVersion;
                packageBytes = ExtensionPackageService.BuildPackage(command, declaredVersion);
                localContentHash = ComputeSha256(packageBytes);
            }
            var packageHash = contentUnchanged ? previous!.PackageHash : localContentHash;
            var updatedAtUtc = previous == null
                ? GetDirectoryLastWriteUtc(command.ExtensionDirectoryPath).ToString("O")
                : contentUnchanged
                    ? previous.UpdatedAtUtc
                    : DateTimeOffset.UtcNow.ToString("O");
            var contentChanged = previous == null || previous.Revision <= 0 || !contentUnchanged ||
                                 !string.Equals(previous.Title, command.Title, StringComparison.Ordinal) ||
                                 !string.Equals(previous.Category, command.Category ?? "扩展", StringComparison.Ordinal) ||
                                 !string.Equals(previous.Version, declaredVersion, StringComparison.OrdinalIgnoreCase);
            var packagePath = contentUnchanged && previous != null ? previous.PackagePath : BuildRemotePackagePath(command.ExtensionId, packageHash);
            var entry = new WebDavSyncEntry
            {
                ExtensionId = command.ExtensionId,
                Title = command.Title,
                Category = command.Category ?? "扩展",
                Version = declaredVersion,
                PackageHash = packageHash,
                LocalContentHash = localContentHash,
                PackagePath = packagePath,
                UpdatedAtUtc = updatedAtUtc,
                Revision = contentChanged ? ExtensionSyncRevision.Next(previous?.Revision ?? 0) : previous!.Revision,
                UpdatedByDeviceId = contentChanged
                    ? DeviceIdentityStore.GetOrCreateDesktopDeviceId()
                    : previous!.UpdatedByDeviceId,
                UpdatedByDeviceName = contentChanged
                    ? DeviceIdentityStore.GetDesktopDisplayName()
                    : previous!.UpdatedByDeviceName,
                BaseRevision = contentChanged && previous != null
                    ? (previous.BaseRevision > 0 ? previous.BaseRevision : previous.Revision)
                    : previous?.BaseRevision ?? 0,
                BasePackageHash = contentChanged && previous != null
                    ? (previous.BaseRevision > 0 ? previous.BasePackageHash : previous.PackageHash)
                    : previous?.BasePackageHash ?? string.Empty,
                BaseDeleted = contentChanged && previous != null
                    ? (previous.BaseRevision > 0 ? previous.BaseDeleted : previous.Deleted)
                    : previous?.BaseDeleted ?? false,
                BasePurged = contentChanged && previous != null
                    ? (previous.BaseRevision > 0 ? previous.BasePurged : previous.Purged)
                    : previous?.BasePurged ?? false,
                Deleted = false
            };
            items.Add(entry);
            packageBytesByExtensionId[command.ExtensionId] = packageBytes;
        }

        foreach (var stateEntry in stateMap.Values)
        {
            if (existingIds.Contains(stateEntry.ExtensionId))
            {
                continue;
            }

            if (!stateEntry.LocalDeletionPending)
            {
                continue;
            }

            items.Add(new WebDavSyncEntry
            {
                ExtensionId = stateEntry.ExtensionId,
                Title = stateEntry.Title,
                Category = stateEntry.Category,
                Version = stateEntry.Version,
                PackageHash = stateEntry.PackageHash,
                LocalContentHash = stateEntry.LocalContentHash,
                PackagePath = stateEntry.PackagePath,
                UpdatedAtUtc = stateEntry.Deleted ? stateEntry.UpdatedAtUtc : DateTimeOffset.UtcNow.ToString("O"),
                Revision = stateEntry.Revision > 0
                    ? stateEntry.Revision
                    : ExtensionSyncRevision.Next(localState.Revision),
                UpdatedByDeviceId = string.IsNullOrWhiteSpace(stateEntry.UpdatedByDeviceId)
                    ? DeviceIdentityStore.GetOrCreateDesktopDeviceId()
                    : stateEntry.UpdatedByDeviceId,
                UpdatedByDeviceName = string.IsNullOrWhiteSpace(stateEntry.UpdatedByDeviceName)
                    ? DeviceIdentityStore.GetDesktopDisplayName()
                    : stateEntry.UpdatedByDeviceName,
                BaseRevision = stateEntry.BaseRevision,
                BasePackageHash = stateEntry.BasePackageHash,
                BaseDeleted = stateEntry.BaseDeleted,
                BasePurged = stateEntry.BasePurged,
                Deleted = true,
                Purged = stateEntry.Purged,
                LocalDeletionPending = stateEntry.LocalDeletionPending
            });
        }

        return new LocalSnapshot(items, packageBytesByExtensionId);
    }

    private async Task<WebDavSyncIndex> LoadRemoteIndexAsync(CancellationToken cancellationToken)
    {
        var bytes = await _backend.TryReadBytesAsync(RemoteIndexPath, cancellationToken);
        return SyncPackageSafety.ReadIndex(bytes);
    }

    private Task SaveRemoteIndexAsync(WebDavSyncIndex index, CancellationToken cancellationToken)
    {
        var remoteIndex = new WebDavSyncIndex
        {
            SchemaVersion = 2,
            Revision = index.Revision,
            UpdatedAtUtc = index.UpdatedAtUtc,
            UpdatedByDeviceId = index.UpdatedByDeviceId,
            UpdatedByDeviceName = index.UpdatedByDeviceName,
            Items = index.Items.Select(item => new WebDavSyncEntry
            {
                ExtensionId = item.ExtensionId,
                Title = item.Title,
                Category = item.Category,
                Version = item.Version,
                PackageHash = item.PackageHash,
                PackagePath = item.PackagePath,
                UpdatedAtUtc = item.UpdatedAtUtc,
                Revision = item.Revision,
                UpdatedByDeviceId = item.UpdatedByDeviceId,
                UpdatedByDeviceName = item.UpdatedByDeviceName,
                Deleted = item.Deleted,
                Purged = item.Purged
            }).ToList()
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(remoteIndex, JsonOptions));
        HostAssets.AppendLog($"Personal sync write started: path={RemoteIndexPath}, bytes={bytes.Length}, items={remoteIndex.Items.Count}, contentType=application/json");
        return _backend.WriteBytesAsync(RemoteIndexPath, bytes, "application/json", cancellationToken);
    }

    private async Task<bool> CleanupPurgedRemotePackagesAsync(WebDavSyncIndex index, CancellationToken cancellationToken)
    {
        var cleaned = false;
        foreach (var item in index.Items.Where(entry => entry.Purged && !string.IsNullOrWhiteSpace(entry.PackagePath)))
        {
            await _backend.DeleteFileAsync(item.PackagePath, cancellationToken);
            item.PackagePath = string.Empty;
            cleaned = true;
        }

        return cleaned;
    }

    private async Task UploadPackageIfNeededAsync(WebDavSyncEntry entry, IReadOnlyDictionary<string, byte[]> packageBytesByExtensionId, CancellationToken cancellationToken)
    {
        if (!packageBytesByExtensionId.TryGetValue(entry.ExtensionId, out var bytes))
        {
            return;
        }

        HostAssets.AppendLog($"Personal sync package upload started: id={entry.ExtensionId}, path={entry.PackagePath}, bytes={bytes.Length}, hash={entry.PackageHash}");
        await _backend.WriteBytesAsync(entry.PackagePath, bytes, "application/zip", cancellationToken);
        byte[]? remoteBytes = null;
        for (int i = 0; i < 5; i++)
        {
            remoteBytes = await _backend.TryReadBytesAsync(entry.PackagePath, cancellationToken);
            if (remoteBytes != null)
            {
                break;
            }
            if (i < 4)
            {
                await Task.Delay(1000, cancellationToken);
            }
        }
        if (remoteBytes == null)
        {
            throw new FileNotFoundException($"上传校验失败：{entry.PackagePath}");
        }
        var remoteHash = ComputeSha256(remoteBytes);
        if (!TryValidateZipArchive(remoteBytes, out var zipError) ||
            !string.Equals(remoteHash, entry.PackageHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"上传校验失败：{entry.PackagePath}，expectedHash={entry.PackageHash}，remoteHash={remoteHash}，zipError={zipError}");
        }

        HostAssets.AppendLog($"Personal sync package upload verified: id={entry.ExtensionId}, path={entry.PackagePath}, bytes={remoteBytes.Length}, hash={remoteHash}");
    }

    private async Task<bool> ApplyRemoteEntryAsync(WebDavSyncEntry entry, CancellationToken cancellationToken)
    {
        var localDirectory = SyncPackageSafety.ResolveExtensionDirectory(HostAssets.ExtensionsPath, entry.ExtensionId);
        // Locally private packages must not be replaced or removed by remote sync.
        if (File.Exists(Path.Combine(localDirectory, "manifest.json")) &&
            !ExtensionDevicePolicy.ShouldSyncPackage(entry.ExtensionId)) return false;
        if (entry.Purged)
        {
            var changed = false;
            if (Directory.Exists(localDirectory))
            {
                ExtensionGitSafety.GuardDeletion(localDirectory, "删除/清除");
                Directory.Delete(localDirectory, recursive: true);
                changed = true;
            }

            if (ExtensionRecycleBinService.PurgeAllByExtensionId(entry.ExtensionId) > 0)
            {
                changed = true;
            }

            return changed;
        }

        if (entry.Deleted)
        {
            if (Directory.Exists(localDirectory))
            {
                ExtensionGitSafety.GuardDeletion(localDirectory, "删除/清除");
                Directory.Delete(localDirectory, recursive: true);
                return true;
            }

            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.PackagePath))
        {
            return false;
        }

        var packageBytes = await _backend.TryReadBytesAsync(entry.PackagePath, cancellationToken)
            ?? throw new FileNotFoundException($"远端扩展包不存在：{entry.PackagePath}");
        try { SyncPackageSafety.VerifyHash(packageBytes, entry.PackageHash); }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"远端扩展包损坏：id={entry.ExtensionId}, path={entry.PackagePath}, expected={entry.PackageHash}, actual={ComputeSha256(packageBytes)}, bytes={packageBytes.Length}", ex);
        }
        if (!TryValidateZipArchive(packageBytes, out var packageError))
        {
            throw new InvalidDataException($"远端扩展包无效：{entry.PackagePath}，detail={packageError}");
        }

        // An account-wide index can list packages targeted to another computer.
        // Verify the embedded policy before touching this machine's installation.
        using (var zipStream = new MemoryStream(packageBytes, writable: false))
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
        {
            var manifestEntry = zip.GetEntry("manifest.json");
            if (manifestEntry == null) throw new InvalidDataException("扩展包缺少 manifest.json。");
            using var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8);
            var manifestText = await reader.ReadToEndAsync(cancellationToken);
            if (!ExtensionDevicePolicy.CanSyncInstall(manifestText)) return false;
        }
        try
        {
            await ReplaceDirectoryFromPackageAsync(Path.Combine(HostAssets.ExtensionsPath, entry.ExtensionId), packageBytes, cancellationToken);
            if (RunningExtensionRegistry.IsRunning(entry.ExtensionId))
            {
                HostAssets.AppendLog($"Personal sync hot-stopping running extension after update: id={entry.ExtensionId}");
                await RunningExtensionRegistry.TerminateByExtensionIdAndWaitAsync(entry.ExtensionId, 4000, cancellationToken);
                HostAssets.AppendLog($"Personal sync hot-updated extension without host restart: id={entry.ExtensionId} v{entry.Version}");
                ExtensionHotUpdated?.Invoke(entry.ExtensionId);
            }
            return true;
        }
        catch (Exception ex) when (IsExtensionDirectoryLockException(ex))
        {
            var targetDir = Path.Combine(HostAssets.ExtensionsPath, entry.ExtensionId);
            var stoppedAny = false;
            if (RunningExtensionRegistry.IsRunning(entry.ExtensionId))
            {
                HostAssets.AppendLog($"Personal sync hot-stopping running extension for update: id={entry.ExtensionId}");
                await RunningExtensionRegistry.TerminateByExtensionIdAndWaitAsync(entry.ExtensionId, 4000, cancellationToken);
                stoppedAny = true;
            }
            if (await TerminateProcessesReferencingDirectoryAsync(targetDir, entry.ExtensionId, cancellationToken) > 0)
            {
                stoppedAny = true;
            }
            if (stoppedAny)
            {
                try
                {
                    await ReplaceDirectoryFromPackageAsync(targetDir, packageBytes, cancellationToken);
                    HostAssets.AppendLog($"Personal sync hot-updated extension without host restart: id={entry.ExtensionId} v{entry.Version}");
                    ExtensionHotUpdated?.Invoke(entry.ExtensionId);
                    return true;
                }
                catch (Exception retryEx) when (IsExtensionDirectoryLockException(retryEx))
                {
                }
            }
            StagePendingExtensionUpdate(entry, packageBytes);
            HostAssets.AppendLog($"Personal sync extension update deferred until files are released: id={entry.ExtensionId}, reason={ex.GetType().Name}");
            return false;
        }
    }

    private static bool IsExtensionDirectoryLockException(Exception ex)
        => ex is UnauthorizedAccessException ||
           (ex is IOException ioEx &&
            (ioEx.HResult == unchecked((int)0x80070020) ||
             ioEx.HResult == unchecked((int)0x80070021) ||
             ioEx.HResult == unchecked((int)0x80070005)));

    private static async Task<int> TerminateProcessesReferencingDirectoryAsync(
        string targetDirectory,
        string extensionId,
        CancellationToken cancellationToken)
    {
        var normalizedDir = Path.GetFullPath(targetDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var killed = 0;
        var currentPid = Environment.ProcessId;
        var matchingPids = await Task.Run(() =>
        {
            var pids = new List<int>();
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE CommandLine IS NOT NULL");
                using var results = searcher.Get();
                foreach (var obj in results)
                {
                    var cmd = obj["CommandLine"] as string;
                    if (string.IsNullOrWhiteSpace(cmd)) continue;
                    if (cmd.IndexOf(normalizedDir, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var pidObj = obj["ProcessId"];
                    if (pidObj != null && int.TryParse(pidObj.ToString(), out var pid) && pid > 0 && pid != currentPid)
                        pids.Add(pid);
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"Personal sync process scan failed for {extensionId}: {ex.Message}");
            }
            return pids;
        }, cancellationToken);

        foreach (var pid in matchingPids)
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                HostAssets.AppendLog($"Personal sync stopping extension child process: id={extensionId}, pid={pid}, name={proc.ProcessName}");
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
                killed++;
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"Personal sync failed stopping child process pid={pid} for {extensionId}: {ex.Message}");
            }
        }
        return killed;
    }

    internal static event Action<string>? ExtensionHotUpdated;

    private static Task ReplaceDirectoryFromPackageAsync(string targetDirectory, byte[] packageBytes, CancellationToken cancellationToken)
        => SyncPackageSafety.ReplaceDirectoryAsync(targetDirectory, packageBytes, cancellationToken);

    private static void StagePendingExtensionUpdate(WebDavSyncEntry entry, byte[] packageBytes)
    {
        try
        {
            var dir = HostAssets.PendingExtensionUpdatesPath;
            Directory.CreateDirectory(dir);
            var safeId = entry.ExtensionId.Trim();
            if (string.IsNullOrWhiteSpace(safeId)) return;
            File.WriteAllBytes(Path.Combine(dir, safeId + ".zip"), packageBytes);
            File.WriteAllText(Path.Combine(dir, safeId + ".json"), JsonSerializer.Serialize(entry, JsonOptions), Encoding.UTF8);
        }
        catch (Exception ex) { HostAssets.AppendLog($"Stage pending update failed: {entry.ExtensionId}, {ex.Message}"); }
    }

    internal static int ApplyPendingExtensionUpdates()
    {
        var dir = HostAssets.PendingExtensionUpdatesPath;
        if (!Directory.Exists(dir)) return 0;
        var applied = 0; WebDavSyncIndex? stateIndex = null; var stateChanged = false;
        foreach (var metaPath in Directory.EnumerateFiles(dir, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(metaPath);
            var zipPath = Path.Combine(dir, id + ".zip");
            if (!File.Exists(zipPath)) { try { File.Delete(metaPath); } catch { } continue; }
            try
            {
                var entry = JsonSerializer.Deserialize<WebDavSyncEntry>(File.ReadAllText(metaPath, Encoding.UTF8), JsonOptions);
                if (entry == null || string.IsNullOrWhiteSpace(entry.ExtensionId)) continue;
                var bytes = File.ReadAllBytes(zipPath);
                SyncPackageSafety.VerifyHash(bytes, entry.PackageHash);
                var targetDir = SyncPackageSafety.ResolveExtensionDirectory(HostAssets.ExtensionsPath, entry.ExtensionId);
                for (var attempt = 1; ; attempt++) { try { SyncPackageSafety.ReplaceDirectoryAsync(targetDir, bytes, CancellationToken.None).GetAwaiter().GetResult(); break; } catch (IOException) when (attempt < 3) { Thread.Sleep(250); } }
                try { File.Delete(zipPath); File.Delete(metaPath); } catch { }
                applied++;
                HostAssets.AppendLog($"Applied deferred update at startup: {entry.ExtensionId} v{entry.Version}");
                stateIndex ??= LoadLocalIndex();
                var idx = stateIndex.Items.FindIndex(x => string.Equals(x.ExtensionId, entry.ExtensionId, StringComparison.OrdinalIgnoreCase));
                var updated = new WebDavSyncEntry {
                    ExtensionId = entry.ExtensionId, Title = entry.Title, Category = entry.Category, Version = entry.Version,
                    PackageHash = entry.PackageHash, LocalContentHash = entry.PackageHash, PackagePath = entry.PackagePath,
                    UpdatedAtUtc = entry.UpdatedAtUtc, Revision = entry.Revision, UpdatedByDeviceId = entry.UpdatedByDeviceId,
                    UpdatedByDeviceName = entry.UpdatedByDeviceName, Deleted = entry.Deleted, Purged = entry.Purged,
                    LocalDeletionPending = false, BaseRevision = entry.Revision, BasePackageHash = entry.PackageHash,
                    BaseDeleted = entry.Deleted, BasePurged = entry.Purged
                };
                if (idx >= 0) stateIndex.Items[idx] = updated; else stateIndex.Items.Add(updated);
                stateChanged = true;
            }
            catch (Exception ex) { HostAssets.AppendLog($"Deferred update retry skipped: {id}, {ex.Message}"); }
        }
        if (stateChanged && stateIndex != null) SaveLocalIndex(stateIndex);
        return applied;
    }

    private static WebDavSyncIndex ClearLocalPendingFlags(WebDavSyncIndex index)
    {
        return new WebDavSyncIndex
        {
            SchemaVersion = index.SchemaVersion,
            Revision = index.Revision,
            UpdatedAtUtc = index.UpdatedAtUtc,
            UpdatedByDeviceId = index.UpdatedByDeviceId,
            UpdatedByDeviceName = index.UpdatedByDeviceName,
            Items = index.Items.Select(item => new WebDavSyncEntry
            {
                ExtensionId = item.ExtensionId,
                Title = item.Title,
                Category = item.Category,
                Version = item.Version,
                PackageHash = item.PackageHash,
                LocalContentHash = item.LocalContentHash,
                PackagePath = item.PackagePath,
                UpdatedAtUtc = item.UpdatedAtUtc,
                Revision = item.Revision,
                UpdatedByDeviceId = item.UpdatedByDeviceId,
                UpdatedByDeviceName = item.UpdatedByDeviceName,
                Deleted = item.Deleted,
                Purged = item.Purged,
                LocalDeletionPending = false,
                BaseRevision = item.Revision,
                BasePackageHash = item.PackageHash,
                BaseDeleted = item.Deleted,
                BasePurged = item.Purged
            }).ToList()
        };
    }

    private static int CompareEntries(WebDavSyncEntry left, WebDavSyncEntry right)
    {
        return ExtensionSyncRevision.Compare(left, right);
    }

    internal static bool ShouldRecoverNewerAccountBackup(WebDavSyncEntry local, WebDavSyncEntry remote)
    {
        if (local.Deleted || local.Purged || local.LocalDeletionPending ||
            remote.Deleted || remote.Purged || string.IsNullOrWhiteSpace(remote.PackagePath) ||
            string.Equals(local.PackageHash, remote.PackageHash, StringComparison.OrdinalIgnoreCase))
            return false;

        return Version.TryParse((local.Version ?? "").Trim().TrimStart('v', 'V'), out var localVersion) &&
               Version.TryParse((remote.Version ?? "").Trim().TrimStart('v', 'V'), out var remoteVersion) &&
               remoteVersion > localVersion;
    }

    private static void BackupExtensionBeforePersonalRecovery(string extensionId, string? sourcePackageHash)
    {
        var source = SyncPackageSafety.ResolveExtensionDirectory(HostAssets.ExtensionsPath, extensionId);
        if (!Directory.Exists(source)) return;
        var parent = Path.Combine(HostAssets.DataRootPath, "Backups", "personal-extension-recovery");
        Directory.CreateDirectory(parent);
        var prefix = extensionId + "-";
        var existing = Directory.EnumerateDirectories(parent, prefix + "*")
            .OrderByDescending(Directory.GetLastWriteTimeUtc).ToArray();
        if (!string.IsNullOrWhiteSpace(sourcePackageHash) && existing.Any(dir =>
                File.Exists(Path.Combine(dir, ".backup-complete")) &&
                string.Equals(File.ReadAllText(Path.Combine(dir, ".backup-complete")),
                    sourcePackageHash, StringComparison.OrdinalIgnoreCase)))
            return;

        var root = Path.Combine(parent,
            prefix + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(root, Path.GetRelativePath(source, path));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(path, destination);
            }
            File.WriteAllText(Path.Combine(root, ".backup-complete"), sourcePackageHash ?? "");
        }
        catch
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            throw;
        }
        HostAssets.AppendLog($"Personal extension recovery backup preserved: id={extensionId}, path={root}");
        foreach (var stale in Directory.EnumerateDirectories(parent, prefix + "*")
                     .OrderByDescending(Directory.GetLastWriteTimeUtc).Skip(3))
        {
            try { Directory.Delete(stale, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void CleanupPersonalRecoveryBackupsAfterSuccess(string extensionId)
    {
        var parent = Path.Combine(HostAssets.DataRootPath, "Backups", "personal-extension-recovery");
        if (!Directory.Exists(parent)) return;
        foreach (var path in Directory.EnumerateDirectories(parent, extensionId + "-*"))
        {
            try { Directory.Delete(path, recursive: true); }
            catch (IOException ex) { HostAssets.AppendLog($"Recovery backup cleanup deferred: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { HostAssets.AppendLog($"Recovery backup cleanup denied: {ex.Message}"); }
        }
    }

    internal static bool ShouldPublishAccountBackup(
        WebDavSyncEntry local, WebDavSyncEntry remote, string deviceId)
    {
        // A deletion in the backup repository must not be silently resurrected by an
        // unrelated device. Explicit publishing remains available through the account library.
        if (local.Deleted || local.Purged || remote.Deleted || remote.Purged ||
            string.Equals(local.PackageHash, remote.PackageHash, StringComparison.OrdinalIgnoreCase))
            return false;

        static bool ParseVersion(string? text, out Version value)
        {
            value = new Version(0, 0);
            return Version.TryParse((text ?? string.Empty).TrimStart('v', 'V'), out value!);
        }

        if (ParseVersion(local.Version, out var currentVersion) &&
            ParseVersion(remote.Version, out var previousVersion) &&
            currentVersion.CompareTo(previousVersion) > 0)
            return true;

        // Same-version hot edits may update a backup only when this exact device owns
        // the remote version and has changed relative to its verified local baseline.
        return !string.IsNullOrWhiteSpace(deviceId) &&
               string.Equals(local.UpdatedByDeviceId, deviceId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(remote.UpdatedByDeviceId, deviceId, StringComparison.OrdinalIgnoreCase) &&
               local.BaseRevision >= remote.Revision && local.Revision > remote.Revision;
    }

    internal static WebDavSyncEntry ChooseExtensionEntry(
        WebDavSyncEntry localEntry,
        WebDavSyncEntry remoteEntry,
        PersonalConfigSyncMode mode)
    {
        return mode == PersonalConfigSyncMode.UploadOnlyBackup || CompareEntries(localEntry, remoteEntry) >= 0
            ? localEntry
            : remoteEntry;
    }

    internal static bool HasConcurrentExtensionChanges(WebDavSyncEntry local, WebDavSyncEntry remote)
    {
        if (ExtensionContentEquivalent(local, remote)) return false;
        if (local.BaseRevision <= 0)
        {
            // 两端首次相遇且内容不同，没有共同基线可证明任一方可安全覆盖。
            return true;
        }

        var localChanged = local.Revision > local.BaseRevision &&
                           (!string.Equals(local.PackageHash, local.BasePackageHash, StringComparison.OrdinalIgnoreCase) ||
                            local.Deleted != local.BaseDeleted ||
                            local.Purged != local.BasePurged);
        var remoteChanged = remote.Revision > local.BaseRevision;
        return localChanged && remoteChanged;
    }

    private static bool ExtensionContentEquivalent(WebDavSyncEntry left, WebDavSyncEntry right) =>
        string.Equals(left.PackageHash, right.PackageHash, StringComparison.OrdinalIgnoreCase) &&
        left.Deleted == right.Deleted &&
        left.Purged == right.Purged;

    private static bool EntriesEquivalent(WebDavSyncEntry left, WebDavSyncEntry right)
    {
        return left.ExtensionId.Equals(right.ExtensionId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.Title, right.Title, StringComparison.Ordinal) &&
               string.Equals(left.Category, right.Category, StringComparison.Ordinal) &&
               left.Version.Equals(right.Version, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.PackageHash, right.PackageHash, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.PackagePath, right.PackagePath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.UpdatedAtUtc, right.UpdatedAtUtc, StringComparison.Ordinal) &&
               left.Revision == right.Revision &&
               string.Equals(left.UpdatedByDeviceId, right.UpdatedByDeviceId, StringComparison.OrdinalIgnoreCase) &&
               left.Deleted == right.Deleted &&
               left.Purged == right.Purged;
    }

    private static bool IndexesEquivalent(WebDavSyncIndex left, WebDavSyncIndex right)
    {
        if (left.Items.Count != right.Items.Count)
        {
            return false;
        }

        var rightMap = right.Items.ToDictionary(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase);
        foreach (var leftItem in left.Items)
        {
            if (!rightMap.TryGetValue(leftItem.ExtensionId, out var rightItem) ||
                !EntriesEquivalent(leftItem, rightItem))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryAutoBumpManifestPatchVersion(string extensionDirectoryPath, string currentVersion, out string nextVersion)
    {
        nextVersion = string.Empty;
        if (!TryIncrementPatchVersion(currentVersion, out var bumped)) return false;
        var manifestPath = Path.Combine(extensionDirectoryPath, "manifest.json");
        if (!File.Exists(manifestPath)) return false;
        try
        {
            var raw = File.ReadAllText(manifestPath, Encoding.UTF8);
            var node = System.Text.Json.Nodes.JsonNode.Parse(raw) as System.Text.Json.Nodes.JsonObject;
            if (node == null || !node.ContainsKey("version")) return false;
            node["version"] = bumped;
            File.WriteAllText(manifestPath, node.ToJsonString(JsonDefaults.Indented), new UTF8Encoding(false));
            nextVersion = bumped;
            return true;
        }
        catch { return false; }
    }

    internal static bool TryIncrementPatchVersion(string? versionText, out string nextVersion)
    {
        nextVersion = string.Empty;
        var raw = (versionText ?? string.Empty).Trim();
        if (raw.Length == 0) return false;
        var prefix = raw.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? raw.Substring(0, 1) : string.Empty;
        var clean = prefix.Length > 0 ? raw.Substring(1) : raw;
        var parts = clean.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;
        if (!int.TryParse(parts[^1], out var last) || last < 0) return false;
        if (parts.Length == 2) nextVersion = $"{prefix}{parts[0]}.{parts[1]}.1";
        else { parts[^1] = (last + 1).ToString(); nextVersion = prefix + string.Join('.', parts); }
        return true;
    }
    private static DateTimeOffset ParseTimestamp(string value)
    {
        return DateTimeOffset.TryParse(value, out var timestamp)
            ? timestamp
            : DateTimeOffset.MinValue;
    }

    private static string BuildRemotePackagePath(string extensionId, string packageHash) => $"packages/{extensionId}/{packageHash}.zip";

    private static string BuildExtensionDataPath(string extensionId, string key) => $"appdata/{NormalizeRelativePath(extensionId)}/{NormalizeRelativePath(key)}";

    private static string NormalizeRelativePath(string value)
    {
        var normalized = (value ?? string.Empty).Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException("同步路径不能为空。");
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Any(static segment => segment is "." or ".."))
        {
            throw new InvalidOperationException("同步路径不能包含 . 或 ..。");
        }

        return string.Join("/", segments);
    }

    private static string ComputeSha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool TryValidateZipArchive(byte[] bytes, out string error)
    {
        error = string.Empty;
        if (bytes.Length < 4)
        {
            error = "文件太短。";
            return false;
        }

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            _ = archive.Entries.Count;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static DateTimeOffset GetDirectoryLastWriteUtc(string path)
    {
        return Directory.Exists(path)
            ? new DateTimeOffset(Directory.GetLastWriteTimeUtc(path))
            : DateTimeOffset.UtcNow;
    }

    private sealed record LocalSnapshot(IReadOnlyList<WebDavSyncEntry> Items, IReadOnlyDictionary<string, byte[]> PackageBytesByExtensionId);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
}
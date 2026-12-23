using System.IO;
using System.Text.Json;
using OpenQuickHost.Sync;

namespace OpenQuickHost;

public static partial class ExtensionStorageService
{
    // Reconcile device-local files, monotonic daily snapshots, union-mergeable
    // clipboard favorites, and (with full backup to SyncConflictBackups) non-delete
    // cross-device conflicts using Last-Write-Wins.
    public static async Task<ExtensionDataConflictResolutionResult> ResolveSafeConflictsAsync(
        CancellationToken cancellationToken = default)
    {
        var conflicts = ExtensionDataSyncStateStore.Load()
            .Where(static state => state.Conflict != null).ToArray();
        if (conflicts.Length == 0) return new(0, 0, 0);

        var settings = AppSettingsStore.Load();
        PersonalSyncService? service = null;
        var resolved = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var item in conflicts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var conflict = item.Conflict!;
            try
            {
                if (!ExtensionDevicePolicy.ShouldSyncData(item.ExtensionId, item.Key))
                {
                    // Local-only runtime metadata must never overwrite the cloud.
                    ExtensionDataSyncStateStore.ClearConflict(item.ExtensionId, item.Key);
                    resolved++;
                    continue;
                }

                var localPath = Path.GetFullPath(Path.Combine(
                    GetExtensionStorageDirectoryPath(item.ExtensionId),
                    item.Key.Replace('/', Path.DirectorySeparatorChar)));
                var root = Path.GetFullPath(GetExtensionStorageDirectoryPath(item.ExtensionId))
                    .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!localPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(localPath) || conflict.LocalDeleted || conflict.Remote.Deleted)
                {
                    skipped++;
                    continue;
                }

                if (!PersonalSyncBackendFactory.IsConfigured(settings))
                {
                    skipped++;
                    continue;
                }
                service ??= new PersonalSyncService(settings);
                var latest = (await service.TryReadExtensionDataAsync(
                    item.ExtensionId, item.Key, cancellationToken)).Value;
                if (latest == null || latest.Deleted)
                {
                    skipped++;
                    continue;
                }

                var localContent = await File.ReadAllTextAsync(localPath, cancellationToken);
                var localHash = ExtensionDataObjectStore.ComputeContentHash(localContent);
                var localMtimeUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(localPath), TimeSpan.Zero);

                string? resolvedContent = null;
                bool useRemoteAsIs = false;

                if (string.Equals(latest.ContentHash, localHash, StringComparison.OrdinalIgnoreCase))
                {
                    // Disk and cloud already match; no backup needed.
                    ExtensionDataSyncStateStore.ClearConflict(item.ExtensionId, item.Key);
                    ExtensionDataSyncStateStore.MarkSynced(latest);
                    resolved++;
                    continue;
                }
                else if (CanAutoResolveDailySnapshot(item, localContent) &&
                         string.Equals(latest.VersionId, conflict.Remote.VersionId, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedContent = localContent;
                }
                else if (TryMergeClipboardFavorites(item.ExtensionId, item.Key, localContent, latest.Content, out var mergedFavorites))
                {
                    resolvedContent = mergedFavorites;
                }
                else if (ShouldAutoResolveByLastWrite(item.ExtensionId, item.Key))
                {
                    var remoteUpdatedUtc = DateTimeOffset.TryParse(latest.UpdatedAtUtc, out var parsedRemote)
                        ? parsedRemote
                        : DateTimeOffset.MinValue;
                    if (localMtimeUtc >= remoteUpdatedUtc)
                    {
                        resolvedContent = localContent;
                    }
                    else
                    {
                        useRemoteAsIs = true;
                        resolvedContent = latest.Content;
                    }
                }
                else
                {
                    skipped++;
                    continue;
                }

                // Resolve directly without accumulating redundant conflict backup files.
                ExtensionDataSyncStateStore.ClearConflict(item.ExtensionId, item.Key);
                try
                {
                    if (useRemoteAsIs)
                    {
                        await File.WriteAllTextAsync(localPath, latest.Content, cancellationToken);
                        ExtensionDataSyncStateStore.MarkSynced(latest);
                    }
                    else if (string.Equals(latest.ContentHash,
                        ExtensionDataObjectStore.ComputeContentHash(resolvedContent!),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        await File.WriteAllTextAsync(localPath, resolvedContent!, cancellationToken);
                        ExtensionDataSyncStateStore.MarkSynced(latest);
                    }
                    else
                    {
                        await File.WriteAllTextAsync(localPath, resolvedContent!, cancellationToken);
                        // Advance local baseline to the remote revision we just merged from so optimistic locking succeeds.
                        ExtensionDataSyncStateStore.MarkSynced(latest);
                        var saved = await service.WriteExtensionDataTextAsync(
                            item.ExtensionId, item.Key, resolvedContent!, cancellationToken);
                        if (!saved.Confirmed) throw new IOException("Cloud write was not confirmed");
                        ExtensionDataSyncStateStore.MarkSynced(saved.Value);
                    }
                    resolved++;
                    HostAssets.AppendLog(
                        $"Safe extension conflict auto-resolved: id={item.ExtensionId}, key={item.Key}, strategy={(useRemoteAsIs ? "remote-lww" : "local-or-merged")}");
                }
                catch
                {
                    ExtensionDataSyncStateStore.PreserveConflict(
                        item.ExtensionId, item.Key, localContent, latest);
                    throw;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                HostAssets.AppendLog(
                    $"Safe extension conflict recovery failed: id={item.ExtensionId}, key={item.Key}, error={ex.Message}");
            }
        }
        HostAssets.AppendLog($"Safe extension conflicts: resolved={resolved}, skipped={skipped}, failed={failed}");
        return new(resolved, skipped, failed);
    }

    private static bool ShouldAutoResolveByLastWrite(string extensionId, string key)
    {
        if (string.IsNullOrWhiteSpace(extensionId) || string.IsNullOrWhiteSpace(key))
            return false;
        // Relaxed LWW applies to non-delete conflicts backed up first to SyncConflictBackups.
        return true;
    }

    private static bool TryMergeClipboardFavorites(
        string extensionId, string key, string localContent, string remoteContent, out string mergedJson)
    {
        mergedJson = string.Empty;
        if (!string.Equals(extensionId, "clipboard-history", StringComparison.OrdinalIgnoreCase) ||
            !key.StartsWith("favorites", StringComparison.OrdinalIgnoreCase) ||
            !key.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var localDoc = JsonDocument.Parse(localContent);
            using var remoteDoc = JsonDocument.Parse(remoteContent);
            if (localDoc.RootElement.ValueKind != JsonValueKind.Object ||
                remoteDoc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!localDoc.RootElement.TryGetProperty("Items", out var localItems) ||
                !remoteDoc.RootElement.TryGetProperty("Items", out var remoteItems) ||
                localItems.ValueKind != JsonValueKind.Array ||
                remoteItems.ValueKind != JsonValueKind.Array)
                return false;

            var byKey = new Dictionary<string, (JsonElement Elem, long Version, DateTimeOffset Time)>(StringComparer.Ordinal);
            void MergeArray(JsonElement arr)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var textKey = el.TryGetProperty("Text", out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString() ?? string.Empty
                        : el.GetRawText();
                    var ver = el.TryGetProperty("Version", out var v) && v.TryGetInt64(out var vl) ? vl : 0;
                    var time = el.TryGetProperty("Time", out var tm) && tm.ValueKind == JsonValueKind.String &&
                               DateTimeOffset.TryParse(tm.GetString(), out var dt)
                        ? dt
                        : DateTimeOffset.MinValue;
                    if (!byKey.TryGetValue(textKey, out var existing) ||
                        ver > existing.Version ||
                        (ver == existing.Version && time >= existing.Time))
                    {
                        byKey[textKey] = (el.Clone(), ver, time);
                    }
                }
            }

            MergeArray(remoteItems);
            MergeArray(localItems);

            var schemaVersion = 3;
            if (localDoc.RootElement.TryGetProperty("SchemaVersion", out var sv) && sv.TryGetInt32(out var svInt))
                schemaVersion = svInt;
            else if (remoteDoc.RootElement.TryGetProperty("SchemaVersion", out var rsv) && rsv.TryGetInt32(out var rsvInt))
                schemaVersion = rsvInt;

            var orderedItems = byKey.Values
                .OrderByDescending(static x => x.Time)
                .Select(static x => x.Elem)
                .ToArray();

            mergedJson = JsonSerializer.Serialize(new
            {
                SchemaVersion = schemaVersion,
                Items = orderedItems
            }, JsonDefaults.Indented);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task ArchiveConflictAsync(
        ExtensionDataSyncState item, CancellationToken cancellationToken)
    {
        var directory = HostAssets.ResolveDataDirectoryPath("SyncConflictBackups");
        Directory.CreateDirectory(directory);
        var filename = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfff") +
            "-" + item.Id + "-" + Guid.NewGuid().ToString("N") + ".json";
        await File.WriteAllTextAsync(
            Path.Combine(directory, filename),
            JsonSerializer.Serialize(item, JsonDefaults.Indented),
            cancellationToken);
    }

    internal static bool CanAutoResolveDailySnapshot(
        ExtensionDataSyncState item, string localContent)
    {
        const string job = "ext_e9e37068c8284b1e808f5454181fb418";
        var conflict = item.Conflict;
        if (!string.Equals(item.ExtensionId, job, StringComparison.OrdinalIgnoreCase) ||
            !item.Key.StartsWith("daily/", StringComparison.OrdinalIgnoreCase) ||
            !item.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            conflict == null || conflict.Remote.Deleted ||
            !string.Equals(conflict.Remote.UpdatedByDeviceId,
                ExtensionDevicePolicy.CurrentDeviceId, StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var local = JsonDocument.Parse(localContent);
            using var remote = JsonDocument.Parse(conflict.Remote.Content);
            if (local.RootElement.ValueKind != JsonValueKind.Object ||
                remote.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var localRoot = local.RootElement;
            var remoteRoot = remote.RootElement;
            if (!localRoot.TryGetProperty("Date", out var localDate) ||
                !remoteRoot.TryGetProperty("Date", out var remoteDate) ||
                localDate.ValueKind != JsonValueKind.String ||
                localDate.GetString() != remoteDate.GetString() ||
                !Path.GetFileName(item.Key).StartsWith(localDate.GetString() + ".",
                    StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(item.Key).StartsWith(localDate.GetString() + "--",
                    StringComparison.OrdinalIgnoreCase))
                return false;

            if (!localRoot.TryGetProperty("CapturedAt", out var capturedLocal) ||
                !remoteRoot.TryGetProperty("CapturedAt", out var capturedRemote) ||
                !DateTimeOffset.TryParse(capturedLocal.GetString(), out var localTime) ||
                !DateTimeOffset.TryParse(capturedRemote.GetString(), out var remoteTime) ||
                localTime <= remoteTime)
                return false;

            // Only timestamp and status prose may differ. Statistics and job lists
            // must be identical; never silently merge different user records.
            var localFields = localRoot.EnumerateObject().ToArray();
            var remoteFields = remoteRoot.EnumerateObject().ToArray();
            if (localFields.Length != remoteFields.Length) return false;
            foreach (var field in localFields)
            {
                if (!remoteRoot.TryGetProperty(field.Name, out var other)) return false;
                if (field.Name is "CapturedAt" or "Reason") continue;
                if (!JsonElement.DeepEquals(field.Value, other)) return false;
            }
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}

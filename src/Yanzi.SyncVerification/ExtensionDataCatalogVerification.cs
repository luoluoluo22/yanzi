using OpenQuickHost;
using OpenQuickHost.Sync;

internal static class ExtensionDataCatalogVerification
{
    public static async Task RunAsync()
    {
        var backend = new MemoryBackend();
        var desktop = new PersonalSyncService(backend);
        var notes = "yanzi-notes";
        var first = await desktop.WriteExtensionDataTextAsync(notes, "notes/article/one.md", "first");
        if (!first.Confirmed) throw new Exception("Object upload not confirmed");
        var laptop = new PersonalSyncService(backend);
        if (!(await laptop.GetExtensionDataKeysAsync(notes)).Contains("notes/article/one.md"))
            throw new Exception("Fresh-device catalog cannot discover previously written text");

        await desktop.PublishExtensionDataKeysAsync(notes, ["notes/article/two.md"]);
        var keys = await laptop.GetExtensionDataKeysAsync(notes);
        if (keys.Count != 2 || !keys.Contains("notes/article/one.md"))
            throw new Exception("Catalog merge lost a previously indexed key");

        var original = new byte[] { 137, 80, 78, 71, 1, 2 };
        if (!await desktop.PublishExtensionBinaryAssetIfAbsentAsync(notes, "notes/assets/a.png", original))
            throw new Exception("First binary publish failed");
        if (await laptop.PublishExtensionBinaryAssetIfAbsentAsync(notes, "notes/assets/a.png", [9, 9]))
            throw new Exception("Divergent binary was silently overwritten");
        if (!(await laptop.TryReadExtensionBinaryAssetAsync(notes, "notes/assets/a.png"))!.SequenceEqual(original))
            throw new Exception("Divergent binary altered original cloud bytes");
        var encodedDataUri = System.Text.Encoding.UTF8.GetBytes("data:image/png;base64,QQ==");
        var withBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(encodedDataUri).ToArray();
        if (!PersonalSyncService.BinaryAssetContentMatches(encodedDataUri, withBom))
            throw new Exception("BOM-only difference in text-encoded image was misclassified");
        if (PersonalSyncService.BinaryAssetContentMatches(encodedDataUri, System.Text.Encoding.UTF8.GetBytes("data:image/png;base64,Qg==")))
            throw new Exception("Image content divergence was ignored");
        if (!ExtensionStorageService.IsPortableDataForExtension("inspiration-board", "boards/我的灵感.yzboard") ||
            ExtensionStorageService.IsPortableDataForExtension("inspiration-board", "workspace-config.json"))
            throw new Exception("Board synchronization scope is incorrect");

        if (ExtensionStorageService.IsPortableExtensionFile("notes/sync-backups/backup.md"))
            throw new Exception("Internal backup was classified as syncable");
        if (!ExtensionStorageService.IsPortableExtensionFile("notes/assets/a.png"))
            throw new Exception("Binary note attachment is missing from restore coverage");
        if (!ExtensionStorageService.IsPortableDataForExtension("yanzi-album", "作品/example.jpg") ||
            !ExtensionStorageService.IsPortableDataForExtension("yanzi-album", "桌面钉图/pinned.png") ||
            ExtensionStorageService.IsPortableDataForExtension("yanzi-album", "private/session.json"))
            throw new Exception("Album personal assets must be portable without leaking device state");
        // VPN credential/cache/runtime files must never enter generic extension-data recovery.
        if (ExtensionStorageService.IsPortableDataForExtension("vpn-manager", "vpn-runtime/active-config.yaml") ||
            ExtensionStorageService.IsPortableDataForExtension("vpn-manager", "vpn/settings.json") ||
            ExtensionStorageService.IsPortableDataForExtension("vpn-manager", "proxy-lease.json"))
            throw new Exception("VPN runtime or account state escaped the explicit synced-metadata boundary");
        if (ExtensionDevicePolicy.ShouldSyncData("github-repo-sync", "repo-state.json") ||
            ExtensionDevicePolicy.ShouldSyncData("github-repo-sync", "bandizip-meta.json") ||
            ExtensionDevicePolicy.ShouldSyncData("github-repo-sync", "cleanup-state.json") ||
            !ExtensionDevicePolicy.ShouldSyncData("github-repo-sync", "bandizip-settings.reg"))
            throw new Exception("Device runtime metadata escaped the per-key sync boundary");
        if (!ExtensionStorageService.IsPortableDataForExtension("taskbar-calendar", "calendar_reminders.json") ||
            ExtensionStorageService.IsPortableDataForExtension("taskbar-calendar", "calendar_cache.json") ||
            ExtensionStorageService.IsPortableDataForExtension("taskbar-calendar", "calendar_reminders.json.tmp"))
            throw new Exception("Calendar recovery must include primary reminders, not device-local state");
        const string job = "ext_e9e37068c8284b1e808f5454181fb418";
        if (!ExtensionStorageService.IsPortableDataForExtension(job, "resume.json") ||
            !ExtensionStorageService.IsPortableDataForExtension(job, "daily/2026-10-10.json") ||
            !ExtensionStorageService.IsPortableDataForExtension(job, "zhaopin-resume-history/20261006.json") ||
            ExtensionStorageService.IsPortableDataForExtension(job, "message-state.json") ||
            ExtensionStorageService.IsPortableDataForExtension(job, "zhaopin-resume-raw.json") ||
            ExtensionStorageService.IsPortableDataForExtension("chatgpt-bridge", "api-token.txt") ||
            ExtensionStorageService.IsPortableDataForExtension("chatgpt-agent-bridge", "state.json") ||
            ExtensionStorageService.IsPortableDataForExtension("yanzi-notes", "api-token.txt") ||
            ExtensionStorageService.IsPortableDataForExtension("mirror", "mirror_records.json") ||
            ExtensionStorageService.IsPortableDataForExtension("taskbar-calendar", "calendar_reminders.json.sync.json"))
            throw new Exception("Job agent portable scope includes device state or misses user data");
        if (!GiteePersonalSyncBackend.IsRetryableGiteeReadStatus(System.Net.HttpStatusCode.BadGateway) ||
            !GiteePersonalSyncBackend.IsRetryableGiteeReadStatus(System.Net.HttpStatusCode.TooManyRequests) ||
            GiteePersonalSyncBackend.IsRetryableGiteeReadStatus(System.Net.HttpStatusCode.Unauthorized) ||
            GiteePersonalSyncBackend.IsRetryableGiteeReadStatus(System.Net.HttpStatusCode.NotFound))
            throw new Exception("Gitee read retry classification is unsafe");
        var dailyOld = "{\"Date\":\"2026-10-31\",\"CapturedAt\":\"2026-10-31T15:36:00+08:00\",\"Reason\":\"old\",\"TotalJobs\":1500}";
        var dailyNew = "{\"Date\":\"2026-10-31\",\"CapturedAt\":\"2026-10-31T15:56:00+08:00\",\"Reason\":\"refreshed\",\"TotalJobs\":1500}";
        var dailyRemote = new ExtensionDataObject
        {
            ExtensionId = job,
            Key = "daily/2026-10-31--chinami-3if988e.json",
            Content = dailyOld,
            UpdatedByDeviceId = ExtensionDevicePolicy.CurrentDeviceId
        };
        var dailyItem = new ExtensionDataSyncState
        {
            ExtensionId = job,
            Key = dailyRemote.Key,
            Conflict = new ExtensionDataConflict { Remote = dailyRemote }
        };
        if (!ExtensionStorageService.CanAutoResolveDailySnapshot(dailyItem, dailyNew) ||
            ExtensionStorageService.CanAutoResolveDailySnapshot(
                dailyItem, dailyNew.Replace("1500", "1501")) ||
            ExtensionStorageService.CanAutoResolveDailySnapshot(dailyItem, dailyOld))
            throw new Exception("Daily snapshot merge must require newer time and identical metrics");
        dailyRemote.UpdatedByDeviceId = "some-other-device";
        if (ExtensionStorageService.CanAutoResolveDailySnapshot(dailyItem, dailyNew))
            throw new Exception("Daily snapshot merge crossed device ownership boundary");
        if (!ExtensionStorageService.IsPortableDataForExtension("any-new-miniapp", "sync/prefs.json") ||
            ExtensionStorageService.IsPortableDataForExtension("any-new-miniapp", "secrets.json") ||
            ExtensionStorageService.IsPortableDataForExtension("any-new-miniapp", "sync/temp.tmp") ||
            !ExtensionStorageService.IsPortableDataForExtension("clipboard-history", "favorites-v3.json"))
            throw new Exception("Universal portable sync spec check failed");
        var customDir = Path.Combine(HostAssets.ExtensionsPath, "custom-sync-app");
        Directory.CreateDirectory(customDir);
        File.WriteAllText(Path.Combine(customDir, "manifest.json"), "{\"id\":\"custom-sync-app\",\"syncData\":[\"data/*.json\",\"state.json\"]}");
        if (!ExtensionStorageService.IsPortableDataForExtension("custom-sync-app", "state.json") ||
            !ExtensionStorageService.IsPortableDataForExtension("custom-sync-app", "data/items.json") ||
            ExtensionStorageService.IsPortableDataForExtension("custom-sync-app", "other.json"))
            throw new Exception("Manifest syncData glob check failed");
        var casService = new PersonalSyncService(new MemoryBackend()); var cas1 = await casService.WriteExtensionDataWithCasAsync("custom-sync-app", "state.json", "{\"v\":1}", 0);
        var casConflict = false;
        try { await casService.WriteExtensionDataWithCasAsync("custom-sync-app", "state.json", "{\"v\":2}", 0); }
        catch (CloudSyncRevisionConflictException) { casConflict = true; }
        if (!casConflict || cas1.Value.Revision <= 0)
            throw new Exception("PersonalSync CAS conflict check failed");
        Console.WriteLine("Extension data catalog verification passed: discovery, merging, assets, scoped personal data, backup exclusion");
    }

    private sealed class MemoryBackend : IPersonalSyncBackend
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        public string DisplayRoot => "memory";
        public Task ProbeAsync(CancellationToken _) => Task.CompletedTask;
        public Task<byte[]?> TryReadBytesAsync(string path, CancellationToken _) =>
            Task.FromResult(_files.TryGetValue(path, out var value) ? value.ToArray() : null);
        public Task WriteBytesAsync(string path, byte[] data, string contentType, CancellationToken _)
        {
            _files[path] = data.ToArray();
            return Task.CompletedTask;
        }
        public Task DeleteFileAsync(string path, CancellationToken _)
        {
            _files.Remove(path);
            return Task.CompletedTask;
        }
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace OpenQuickHost;

public static class AppPaths
{
    public static string DataRoot => HostAssets.DataRootPath;
    public static string InstallRoot => HostAssets.InstallRootPath;
    public static string SettingsFile => HostAssets.ResolveDataFilePath("appsettings.local.json");
    public static string WebDavSyncStateFile => HostAssets.WebDavSyncStatePath;
    public static string ExtensionDataSyncStateFile => HostAssets.ResolveDataFilePath("extension-data-sync-state.json");
    public static string PromptBackupsDirectory => HostAssets.ResolveDataDirectoryPath("PromptBackups");
    public static string DataFile(string relativePath) => HostAssets.ResolveDataFilePath(relativePath);
    public static string DataDirectory(string relativePath) => HostAssets.ResolveDataDirectoryPath(relativePath);
    public static string SyncStateDirectory(string? root = null) =>
        Path.Combine(string.IsNullOrWhiteSpace(root) ? DataRoot : root, "SyncState");
    public static string CloudObjectSyncStateFile(string root, string userId) =>
        Path.Combine(SyncStateDirectory(root), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId))).ToLowerInvariant() + ".json");
    public static string LegacyCloudObjectSyncStateFile(string root) =>
        Path.Combine(string.IsNullOrWhiteSpace(root) ? DataRoot : root, "cloud-object-sync-state.json");
}
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenQuickHost.Sync;

// Versioned object records remain authoritative; this file only lists discoverable keys.
public sealed partial class PersonalSyncService
{
    private static string ExtensionKeyIndexPath(string extensionId)
    {
        var id = ExtensionDataObjectStore.NormalizeExtensionId(extensionId).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).ToLowerInvariant();
        return $"state/extension-data/key-index/{hash}.json";
    }

    internal static string ResolveExtensionKeyIndexPath(string extensionId) => ExtensionKeyIndexPath(extensionId);
    internal static string ResolveExtensionObjectPath(string extensionId, string key) =>
        ExtensionDataObjectStore.BuildObjectPath(extensionId, key);
    internal static string ResolveLegacyExtensionDataPath(string extensionId, string key) =>
        BuildExtensionDataPath(extensionId, key);

    private static string? GetCachedGiteeCommitSha(AppSettings settings)
    {
        if (PersonalSyncBackendFactory.Create(settings, requireEnabled: true) is not GiteePersonalSyncBackend gitee)
            return null;
        return GiteeTreeBaselineStore.Load(gitee.GetCacheScopeKey())?.CommitSha;
    }

    internal static bool IsRemoteGiteeCommitNewer(AppSettings settings, string? remoteCommitSha)
    {
        if (string.IsNullOrWhiteSpace(remoteCommitSha)) return true;
        var cached = GetCachedGiteeCommitSha(settings);
        return string.IsNullOrWhiteSpace(cached) ||
               !string.Equals(cached, remoteCommitSha, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<string?> TryGetRemoteGiteeCommitShaAsync(CancellationToken cancellationToken)
    {
        if (_backend is not GiteePersonalSyncBackend gitee) return null;
        var head = await gitee.TryGetBranchHeadAsync(cancellationToken);
        return head?.CommitSha;
    }

    internal async Task<GiteeRemoteTreeSession?> TryOpenRemoteTreeSessionAsync(CancellationToken cancellationToken)
    {
        if (_backend is not GiteePersonalSyncBackend gitee) return null;
        var scopeKey = gitee.GetCacheScopeKey();
        var baseline = GiteeTreeBaselineStore.Load(scopeKey);
        var head = await gitee.TryGetBranchHeadAsync(cancellationToken);
        if (head == null) return null;
        if (baseline != null &&
            !string.IsNullOrWhiteSpace(baseline.CommitSha) &&
            string.Equals(baseline.CommitSha, head.CommitSha, StringComparison.OrdinalIgnoreCase) &&
            baseline.Blobs.Count > 0)
        {
            CloudSyncDiagnostics.Log("GiteeBackend", "Tree baseline unchanged; skipping git tree fetch",
                ("commitSha", head.CommitSha), ("blobs", baseline.Blobs.Count));
            return new GiteeRemoteTreeSession(
                scopeKey, head.CommitSha, head.TreeSha,
                new Dictionary<string, string>(baseline.Blobs, StringComparer.Ordinal),
                new Dictionary<string, string>(baseline.Blobs, StringComparer.Ordinal),
                baseline.KeyIndex,
                commitChanged: false);
        }
        var tree = await gitee.TryGetRecursiveTreeAsync(head.TreeSha, cancellationToken);
        if (tree == null || tree.Truncated) return null;
        return new GiteeRemoteTreeSession(
            scopeKey, head.CommitSha, head.TreeSha,
            baseline?.Blobs ?? new Dictionary<string, string>(StringComparer.Ordinal),
            tree.Blobs,
            baseline?.KeyIndex ?? new Dictionary<string, GiteeCachedKeyIndex>(StringComparer.OrdinalIgnoreCase),
            commitChanged: true);
    }

    public async Task<IReadOnlyList<string>> GetExtensionDataKeysAsync(
        string extensionId, CancellationToken cancellationToken = default)
    {
        if (!ExtensionDevicePolicy.ShouldSyncData(extensionId)) return [];
        var bytes = await _backend.TryReadBytesAsync(ExtensionKeyIndexPath(extensionId), cancellationToken);
        if (bytes == null || bytes.Length == 0) return [];
        var keys = JsonSerializer.Deserialize<List<string>>(bytes) ?? [];
        return keys.Where(static key => !string.IsNullOrWhiteSpace(key))
            .Select(ExtensionDataObjectStore.NormalizeKey)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static key => key, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task PublishExtensionDataKeysAsync(
        string extensionId, IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        await PublishExtensionDataKeysWithResultAsync(extensionId, keys, cancellationToken);
    }

    internal async Task<IReadOnlyList<string>> PublishExtensionDataKeysWithResultAsync(
        string extensionId, IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        if (!ExtensionDevicePolicy.ShouldSyncData(extensionId))
            throw new InvalidOperationException("设备独立数据禁止上传云端。");
        var oldKeys = await GetExtensionDataKeysAsync(extensionId, cancellationToken);
        var merged = oldKeys.Concat(keys.Select(ExtensionDataObjectStore.NormalizeKey))
            .Distinct(StringComparer.Ordinal).OrderBy(static key => key, StringComparer.Ordinal).ToArray();
        if (merged.SequenceEqual(oldKeys)) return merged;
        var path = ExtensionKeyIndexPath(extensionId);
        await _backend.WriteBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(merged),
            "application/json; charset=utf-8", cancellationToken);
        var verified = await GetExtensionDataKeysAsync(extensionId, cancellationToken);
        if (!merged.All(verified.Contains))
            throw new IOException($"Extension data catalog confirmation failed for {extensionId}");
        return verified;
    }

    public Task<bool> PublishExtensionBinaryAssetIfAbsentAsync(
        string extensionId, string key, byte[] data, CancellationToken cancellationToken = default) =>
        PublishExtensionBinaryAssetCoreAsync(extensionId, key, data, publishIndex: true, cancellationToken);

    // The bulk recovery path has already published and confirmed the complete
    // key index for its local files. Do not reread it once for every image.
    // Other callers always use the public path that publishes the key itself.
    internal Task<bool> PublishPreIndexedExtensionBinaryAssetAsync(
        string extensionId, string key, byte[] data, CancellationToken cancellationToken = default) =>
        PublishExtensionBinaryAssetCoreAsync(extensionId, key, data, publishIndex: false, cancellationToken);

    private async Task<bool> PublishExtensionBinaryAssetCoreAsync(
        string extensionId, string key, byte[] data, bool publishIndex, CancellationToken cancellationToken)
    {
        if (!ExtensionDevicePolicy.ShouldSyncData(extensionId))
            throw new InvalidOperationException("设备独立数据禁止上传云端。");
        var path = BuildExtensionDataPath(extensionId, key);
        var existing = await _backend.TryReadBytesAsync(path, cancellationToken);
        if (existing != null)
        {
            if (!BinaryAssetContentMatches(existing, data))
                return false; // never overwrite a divergent remote binary asset
        }
        else await _backend.WriteBytesAsync(path, data, "application/octet-stream", cancellationToken);
        if (publishIndex)
            await PublishExtensionDataKeysAsync(extensionId, [key], cancellationToken);
        return true;
    }

    // Some image editors store "data:image/..." as UTF-8 text with a BOM.
    // File.ReadAllTextAsync removes that BOM when the same asset is uploaded as text.
    // Ignore only that byte-order mark, never differences in actual image content.
    internal static bool BinaryAssetContentMatches(byte[] left, byte[] right) =>
        SHA256.HashData(PortableBytes(left)).SequenceEqual(SHA256.HashData(PortableBytes(right)));

    private static ReadOnlySpan<byte> PortableBytes(byte[] bytes) =>
        bytes.Length >= 8 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF &&
        bytes.AsSpan(3, 5).SequenceEqual("data:"u8)
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    public Task<byte[]?> TryReadExtensionBinaryAssetAsync(
        string extensionId, string key, CancellationToken cancellationToken = default) =>
        _backend.TryReadBytesAsync(BuildExtensionDataPath(extensionId, key), cancellationToken);
}
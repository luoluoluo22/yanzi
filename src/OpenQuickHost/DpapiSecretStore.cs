using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenQuickHost;

public static class DpapiSecretStore
{
    public static byte[] ProtectBytes(byte[] plainBytes) =>
        ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);

    public static byte[] UnprotectBytes(byte[] protectedBytes) =>
        ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);

    public static void SaveProtectedBytesAtomic(string path, byte[] plainBytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        SafeFile.AtomicWriteBytes(path, ProtectBytes(plainBytes));
    }

    public static T? TryLoadProtectedJson<T>(string path, JsonSerializerOptions? options = null) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            var plain = UnprotectBytes(File.ReadAllBytes(path));
            return JsonSerializer.Deserialize<T>(plain, options ?? JsonDefaults.CamelCaseCompact);
        }
        catch { return null; }
    }

    public static void SaveProtectedJsonAtomic<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, options ?? JsonDefaults.CamelCaseCompact);
        SaveProtectedBytesAtomic(path, plain);
    }
}
using System.IO;
using System.Text.Json;

namespace OpenQuickHost;

public static class JsonFileStore
{
    public static T LoadOrDefault<T>(string path, Func<T> fallbackFactory, JsonSerializerOptions? options = null)
    {
        try
        {
            if (!File.Exists(path)) return fallbackFactory();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, options ?? JsonDefaults.CamelCaseIndented) ?? fallbackFactory();
        }
        catch { return fallbackFactory(); }
    }

    public static T? TryLoad<T>(string path, JsonSerializerOptions? options = null, Action<Exception>? onError = null) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), options ?? JsonDefaults.CamelCaseIndented);
        }
        catch (Exception ex) { onError?.Invoke(ex); return null; }
    }

    public static void SaveAtomic<T>(string path, T value, JsonSerializerOptions? options = null, string? backupFilePath = null) =>
        SaveRawAtomic(path, JsonSerializer.Serialize(value, options ?? JsonDefaults.CamelCaseIndented), backupFilePath);

    public static void SaveRawAtomic(string path, string json, string? backupFilePath = null)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            if (File.Exists(path))
            {
                try { File.Replace(tempPath, path, backupFilePath); }
                catch (IOException) { File.Move(tempPath, path, overwrite: true); }
            }
            else File.Move(tempPath, path, overwrite: true);
        }
        finally { if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { } }
    }
}
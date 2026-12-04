using System.IO;
using System.Text.Json.Serialization;

namespace OpenQuickHost.Sync;

public static class SecureCredentialStore
{
    public static string CredentialPath => HostAssets.ResolveDataFilePath("synccredentials.dat");

    public static SavedCredential? Load() =>
        DpapiSecretStore.TryLoadProtectedJson<SavedCredential>(CredentialPath);

    public static void Save(SavedCredential credential) =>
        DpapiSecretStore.SaveProtectedJsonAtomic(CredentialPath, credential);

    public static void Clear()
    {
        if (File.Exists(CredentialPath)) File.Delete(CredentialPath);
    }
}

public sealed class SavedCredential
{
    public string Email { get; init; } = string.Empty;

    [JsonPropertyName("username")]
    public string LegacyUsername { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

    public string LoginEmail => !string.IsNullOrWhiteSpace(Email) ? Email : LegacyUsername;
}
namespace OpenQuickHost.Sync;

public static class PersonalSyncSecretStore
{
    public static string SecretPath => HostAssets.ResolveDataFilePath("personalsync-secrets.dat");

    public static PersonalSyncSecretBag Load() =>
        DpapiSecretStore.TryLoadProtectedJson<PersonalSyncSecretBag>(SecretPath) ?? new PersonalSyncSecretBag();

    public static void Save(PersonalSyncSecretBag secrets) =>
        DpapiSecretStore.SaveProtectedJsonAtomic(SecretPath, secrets ?? new PersonalSyncSecretBag());
}
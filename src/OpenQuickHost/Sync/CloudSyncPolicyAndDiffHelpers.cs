using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenQuickHost.Sync;

internal static class CloudSyncPolicyAndDiffHelpers
{    internal static DateTime? TryParseCloudTimestamp(string? value)
    {
        return DateTime.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    internal static bool ShouldSyncLocalWebDavConfigToCloud()
    {
        var settings = AppSettingsStore.Load();
        var sync = settings.PersonalSync ?? new PersonalSyncSettings();
        var secrets = PersonalSyncSecretStore.Load();
        return sync.Enabled ||
               HasWebDavConfigValues(sync.WebDav.Url, sync.WebDav.PathPrefix, sync.WebDav.Username, secrets.WebDavPassword) ||
               !string.IsNullOrWhiteSpace(sync.GitHub.Username) ||
               !string.Equals(sync.GitHub.Repo, "yanzi-sync", StringComparison.Ordinal) ||
               !string.Equals(sync.GitHub.Branch, "main", StringComparison.OrdinalIgnoreCase) ||
               !string.IsNullOrWhiteSpace(sync.GitHub.PathPrefix) ||
               !string.IsNullOrWhiteSpace(sync.Gitee.Username) ||
               !string.Equals(sync.Gitee.Repo, "yanzi-sync", StringComparison.Ordinal) ||
               !string.Equals(sync.Gitee.Branch, "master", StringComparison.OrdinalIgnoreCase) ||
               !string.IsNullOrWhiteSpace(sync.Gitee.PathPrefix) ||
               !string.IsNullOrWhiteSpace(sync.GitLab.ProjectPath) ||
               !string.Equals(sync.GitLab.BaseUrl, "https://gitlab.com", StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(sync.GitLab.Branch, "main", StringComparison.OrdinalIgnoreCase) ||
               !string.IsNullOrWhiteSpace(sync.GitLab.PathPrefix) ||
               !string.Equals(sync.Gitea.BaseUrl, "https://gitea.com", StringComparison.OrdinalIgnoreCase) ||
               !string.IsNullOrWhiteSpace(sync.Gitea.Username) ||
               !string.Equals(sync.Gitea.Repo, "yanzi-sync", StringComparison.Ordinal) ||
               !string.Equals(sync.Gitea.Branch, "main", StringComparison.OrdinalIgnoreCase) ||
               !string.IsNullOrWhiteSpace(sync.Gitea.PathPrefix) ||
               !string.IsNullOrWhiteSpace(sync.S3.AccessKeyId) ||
               !string.IsNullOrWhiteSpace(sync.S3.Region) ||
               !string.IsNullOrWhiteSpace(sync.S3.Bucket) ||
               !string.IsNullOrWhiteSpace(sync.S3.Endpoint) ||
               !string.IsNullOrWhiteSpace(sync.S3.PathPrefix) ||
               !string.IsNullOrWhiteSpace(secrets.GitHubToken) ||
               !string.IsNullOrWhiteSpace(secrets.GiteeToken) ||
               !string.IsNullOrWhiteSpace(secrets.GitLabToken) ||
               !string.IsNullOrWhiteSpace(secrets.GiteaToken) ||
               !string.IsNullOrWhiteSpace(secrets.S3SecretAccessKey);
    }

    internal static bool ShouldSyncLocalQuickPanelConfigToCloud()
    {
        return CloudQuickPanelConfigSnapshot.HasMeaningfulUserContent(
            CloudQuickPanelConfigSnapshot.FromSettings(AppSettingsStore.Load()));
    }

    internal static bool HasAiConfigPayload(CloudQuickPanelConfigSnapshot snapshot)
    {
        return snapshot.AiBaseUrl != null ||
               snapshot.AiApiKey != null ||
               snapshot.AiModel != null ||
               snapshot.AiSystemPrompt != null ||
               snapshot.ActiveServiceProviderId != null ||
               snapshot.AiServiceProviders.Count > 0;
    }

    internal static bool HasMissingExtendedConfigPayload(CloudQuickPanelConfigSnapshot snapshot)
    {
        return snapshot.AutoCloseToastEnabled == null ||
               snapshot.EnableAutoUpdate == null ||
               snapshot.AutoBackupFrequency == null ||
               snapshot.EnableBrowserHelper == null ||
               snapshot.PreferManualExtensionEditor == null ||
               snapshot.EnableEverything == null ||
               snapshot.MouseGestureAppBindings == null ||
               snapshot.SearchScopeConfigs == null ||
               snapshot.EnvironmentVariables == null;
    }

    internal static bool HasAiSettings(AppSettings settings)
    {
        return !string.IsNullOrWhiteSpace(settings.AiBaseUrl) ||
               !string.IsNullOrWhiteSpace(settings.AiApiKey) ||
               !string.IsNullOrWhiteSpace(settings.AiModel) ||
               (!string.IsNullOrWhiteSpace(settings.AiSystemPrompt) &&
                !string.Equals(settings.AiSystemPrompt, AppSettingsStore.DefaultAiSystemPrompt, StringComparison.Ordinal)) ||
               !string.IsNullOrWhiteSpace(settings.ActiveServiceProviderId) ||
               settings.AiServiceProviders.Count > 0;
    }

    internal static bool IsLikelyFreshLocalLauncherConfig(AppSettings settings)
    {
        var snapshot = CloudQuickPanelConfigSnapshot.FromSettings(settings);
        return CloudQuickPanelConfigSnapshot.IsInitialDefaultSnapshot(snapshot) ||
               !HasNonAiUserContent(snapshot);
    }

    internal static bool HasMeaningfulCloudLauncherConfig(CloudQuickPanelConfigSnapshot snapshot)
    {
        return CloudQuickPanelConfigSnapshot.HasMeaningfulUserContent(snapshot);
    }

    internal static bool HasNonAiUserContent(CloudQuickPanelConfigSnapshot? snapshot)
    {
        if (snapshot == null)
        {
            return false;
        }

        return snapshot.QuickPanelSlots.Any(static slot => !string.IsNullOrWhiteSpace(slot)) ||
               HasQuickPanelGroupsUserContent(snapshot.QuickPanelGlobalGroups) ||
               HasQuickPanelGroupsUserContent(snapshot.QuickPanelContextGroups) ||
               snapshot.GlobalFavoriteExtensionIds.Count > 0 ||
               snapshot.ContextFavoriteExtensionIds.Count > 0 ||
               snapshot.DisabledExtensionIds.Count > 0 ||
               snapshot.PinnedSearchScopeCommandIds.Count > 0 ||
               snapshot.WindowSnapAssistCustomLayouts.Count > 0 ||
               HasWindowBindingsUserContent(snapshot.WindowBindings) ||
               (snapshot.YanyuRules?.Count ?? 0) > 0 ||
               HasRadialMenuUserContent(snapshot.RadialMenu) ||
               HasYanmLayoutUserContent(snapshot.Yanm) ||
               HasQuickPanelMouseTriggersContent(snapshot.QuickPanelMouseTriggers) ||
               !string.Equals(snapshot.LauncherHotkey, "Alt+Space", StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(snapshot.QuickPanelTrigger, "MiddleButtonLongPress", StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(MouseGestureTriggerModes.Normalize(snapshot.MouseGestureTriggerMode), MouseGestureTriggerModes.None, StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(MouseTriggerModes.Normalize(snapshot.WindowSnapAssistMouseTriggerMode), MouseTriggerModes.None, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasQuickPanelMouseTriggersContent(QuickPanelMouseTriggerSettings? triggers)
    {
        if (triggers == null) return false;
        return triggers.MiddleButtonDown ||
               triggers.X1ButtonDown ||
               triggers.X2ButtonDown ||
               triggers.CtrlLeftClick ||
               triggers.CtrlLeftDrag ||
               triggers.CtrlRightClick ||
               triggers.CtrlMiddleClick ||
               triggers.MiddleButtonLongPress ||
               triggers.RightButtonLongPress ||
               triggers.RightButtonDrag ||
               triggers.MiddleButtonDrag ||
               triggers.HorizontalWheel;
    }

    internal static bool HasQuickPanelGroupsUserContent(IEnumerable<QuickPanelGroupSettings> groups)
    {
        return groups.Any(static group =>
            group.Slots.Any(static slot => !string.IsNullOrWhiteSpace(slot)) ||
            group.SlotItems.Any(static item => item != null));
    }

    internal static bool HasWindowBindingsUserContent(WindowBindingSettings? settings)
    {
        return settings?.Rules?.Count > 0;
    }

    internal static bool HasRadialMenuUserContent(RadialMenuSettings? settings)
    {
        return settings != null &&
               (settings.Pages.Any(static page =>
                    page.Slots.Any(static slot => !string.IsNullOrWhiteSpace(slot)) ||
                    page.ChildPageIds.Any(static childPageId => !string.IsNullOrWhiteSpace(childPageId))) ||
                settings.Slots.Any(static slot => !string.IsNullOrWhiteSpace(slot)));
    }

    internal static bool HasYanmLayoutUserContent(YanmSettings? settings)
    {
        return settings?.ComponentState?.Count > 0 ||
               settings?.HasInitializedDefaultComponents == false && settings?.Components?.Count > 0;
    }

    internal static bool HasYanmComponentState(YanmSettings? settings)
    {
        return settings?.ComponentState?.Count > 0;
    }

    internal static bool MergeMissingAiSettings(AppSettings target, AppSettings incoming, CloudQuickPanelConfigSnapshot snapshot)
    {
        if (!HasAiConfigPayload(snapshot))
        {
            return false;
        }

        var changed = false;
        if (string.IsNullOrWhiteSpace(target.AiBaseUrl) && !string.IsNullOrWhiteSpace(incoming.AiBaseUrl))
        {
            target.AiBaseUrl = incoming.AiBaseUrl;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(target.AiApiKey) && !string.IsNullOrWhiteSpace(incoming.AiApiKey))
        {
            target.AiApiKey = incoming.AiApiKey;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(target.AiModel) && !string.IsNullOrWhiteSpace(incoming.AiModel))
        {
            target.AiModel = incoming.AiModel;
            changed = true;
        }

        if (target.AiServiceProviders.Count == 0 && incoming.AiServiceProviders.Count > 0)
        {
            target.AiServiceProviders = incoming.AiServiceProviders;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(target.ActiveServiceProviderId) && !string.IsNullOrWhiteSpace(incoming.ActiveServiceProviderId))
        {
            target.ActiveServiceProviderId = incoming.ActiveServiceProviderId;
            changed = true;
        }

        return changed;
    }

    internal static bool AreAiSettingsEqual(AppSettings left, AppSettings right)
    {
        return string.Equals(left.AiBaseUrl, right.AiBaseUrl, StringComparison.Ordinal) &&
               string.Equals(left.AiApiKey, right.AiApiKey, StringComparison.Ordinal) &&
               string.Equals(left.AiModel, right.AiModel, StringComparison.Ordinal) &&
               string.Equals(left.AiSystemPrompt, right.AiSystemPrompt, StringComparison.Ordinal) &&
               string.Equals(left.ActiveServiceProviderId, right.ActiveServiceProviderId, StringComparison.Ordinal) &&
               AreJsonPayloadsEqual(left.AiServiceProviders, right.AiServiceProviders);
    }

    internal static bool AreJsonPayloadsEqual<T>(T left, T right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null) return false;

        if (left is YanmSettings leftYanm && right is YanmSettings rightYanm)
        {
            return AreYanmSettingsEqual(leftYanm, rightYanm);
        }

        return string.Equals(JsonSerializer.Serialize(left), JsonSerializer.Serialize(right), StringComparison.Ordinal);
    }

    internal static bool AreYanmSettingsEqual(YanmSettings left, YanmSettings right)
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
        if (!AreYanmListsEqual(left.WhitelistedProcesses, right.WhitelistedProcesses)) return false;
        if (!AreYanmListsEqual(left.BlacklistedProcesses, right.BlacklistedProcesses)) return false;

        // Components
        if (!AreYanmComponentsListsEqual(left.Components, right.Components)) return false;

        // ComponentState dictionary
        if (!AreYanmDictionariesEqual(left.ComponentState, right.ComponentState)) return false;

        return true;
    }

    internal static bool AreYanmListsEqual(List<string>? left, List<string>? right)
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

    internal static bool AreYanmComponentsListsEqual(List<YanmComponentSettings>? left, List<YanmComponentSettings>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if ((left == null || left.Count == 0) && (right == null || right.Count == 0)) return true;
        if (left == null || right == null) return false;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            var leftJson = JsonSerializer.Serialize(left[i]);
            var rightJson = JsonSerializer.Serialize(right[i]);
            if (leftJson != rightJson) return false;
        }
        return true;
    }

    internal static bool AreYanmDictionariesEqual(Dictionary<string, string>? left, Dictionary<string, string>? right)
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

    internal static string DescribeYanmForSync(YanmSettings? yanm)
    {
        if (yanm == null)
        {
            return "null";
        }

        var json = JsonSerializer.Serialize(yanm);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).Substring(0, 12).ToLowerInvariant();
        return $"hash={hash}, enabled={yanm.Enabled}, activation={yanm.ActivationKey}, components={yanm.Components?.Count ?? 0}, stateKeys={yanm.ComponentState?.Count ?? 0}, defaultVersion={yanm.DefaultComponentVersion}";
    }

    internal static string GetSyncCallerHint()
    {
        try
        {
            var frames = new StackTrace(skipFrames: 2, fNeedFileInfo: false).GetFrames();
            if (frames == null)
            {
                return "unknown";
            }

            return string.Join(" <- ", frames
                .Take(5)
                .Select(static frame =>
                {
                    var method = frame.GetMethod();
                    var typeName = method?.DeclaringType?.Name ?? "?";
                    return $"{typeName}.{method?.Name ?? "?"}";
                }));
        }
        catch
        {
            return "unknown";
        }
    }


    internal static bool AreStringListsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        return left.Count == right.Count &&
               !left.Where((item, index) => !string.Equals(item, right[index], StringComparison.Ordinal)).Any();
    }

    internal static bool AreNullableStringListsEqual(IReadOnlyList<string?> left, IReadOnlyList<string?> right)
    {
        return left.Count == right.Count &&
               !left.Where((item, index) => !string.Equals(item, right[index], StringComparison.Ordinal)).Any();
    }

    internal static bool AreQuickPanelGroupsEqual(IReadOnlyList<QuickPanelGroupSettings> left, IReadOnlyList<QuickPanelGroupSettings> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            var l = left[index];
            var r = right[index];
            if (!string.Equals(l.Id, r.Id, StringComparison.Ordinal) ||
                !string.Equals(l.Name, r.Name, StringComparison.Ordinal) ||
                !string.Equals(l.ContextProcessName, r.ContextProcessName, StringComparison.Ordinal) ||
                !string.Equals(l.ContextDisplayName, r.ContextDisplayName, StringComparison.Ordinal) ||
                !AreNullableStringListsEqual(l.Slots, r.Slots) ||
                !AreQuickPanelSlotItemsEqual(l.SlotItems, r.SlotItems))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool AreQuickPanelSlotItemsEqual(IReadOnlyList<QuickPanelSlotItem?> left, IReadOnlyList<QuickPanelSlotItem?> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            var l = left[index];
            var r = right[index];
            if (l == null || r == null)
            {
                if (l != r)
                {
                    return false;
                }

                continue;
            }

            if (!string.Equals(l.ItemType, r.ItemType, StringComparison.Ordinal) ||
                !string.Equals(l.ExtensionId, r.ExtensionId, StringComparison.Ordinal) ||
                !string.Equals(l.FolderName, r.FolderName, StringComparison.Ordinal) ||
                !AreStringListsEqual(l.FolderExtensionIds, r.FolderExtensionIds) ||
                !AreQuickPanelSlotItemsEqual(l.FolderSlotItems, r.FolderSlotItems))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool AreQuickPanelMouseTriggersEqual(QuickPanelMouseTriggerSettings left, QuickPanelMouseTriggerSettings right)
    {
        return left.MiddleButtonDown == right.MiddleButtonDown &&
               left.X1ButtonDown == right.X1ButtonDown &&
               left.X2ButtonDown == right.X2ButtonDown &&
               left.CtrlLeftClick == right.CtrlLeftClick &&
               left.CtrlLeftDrag == right.CtrlLeftDrag &&
               left.CtrlRightClick == right.CtrlRightClick &&
               left.MiddleButtonLongPress == right.MiddleButtonLongPress &&
               left.RightButtonLongPress == right.RightButtonLongPress &&
               left.RightButtonDrag == right.RightButtonDrag &&
               left.MiddleButtonDrag == right.MiddleButtonDrag &&
               left.HorizontalWheel == right.HorizontalWheel &&
               left.ExecuteOnButtonRelease == right.ExecuteOnButtonRelease &&
               left.LongPressMilliseconds == right.LongPressMilliseconds &&
               left.DragThresholdPixels == right.DragThresholdPixels;
    }


    internal static bool HasWebDavConfigValues(string? serverUrl, string? rootPath, string? username, string? password)
    {
        return !string.IsNullOrWhiteSpace(serverUrl) ||
               !string.IsNullOrWhiteSpace(rootPath) ||
               !string.IsNullOrWhiteSpace(username) ||
               !string.IsNullOrWhiteSpace(password);
    }

    internal static bool ArePersonalSyncSettingsEqual(PersonalSyncSettings? left, PersonalSyncSettings? right)
    {
        var leftJson = JsonSerializer.Serialize(left ?? new PersonalSyncSettings());
        var rightJson = JsonSerializer.Serialize(right ?? new PersonalSyncSettings());
        return string.Equals(leftJson, rightJson, StringComparison.Ordinal);
    }

    internal static bool ArePersonalSyncSecretsEqual(PersonalSyncSecretBag? left, PersonalSyncSecretBag? right)
    {
        var leftJson = JsonSerializer.Serialize(left ?? new PersonalSyncSecretBag());
        var rightJson = JsonSerializer.Serialize(right ?? new PersonalSyncSecretBag());
        return string.Equals(leftJson, rightJson, StringComparison.Ordinal);
    }

    internal static bool HasMeaningfulPersonalSyncConfig(PersonalSyncSettings? settings, PersonalSyncSecretBag? secrets)
    {
        settings ??= new PersonalSyncSettings();
        secrets ??= new PersonalSyncSecretBag();
        return settings.Enabled ||
               !string.IsNullOrWhiteSpace(secrets.GitHubToken) ||
               !string.IsNullOrWhiteSpace(secrets.GiteeToken) ||
               !string.IsNullOrWhiteSpace(secrets.GitLabToken) ||
               !string.IsNullOrWhiteSpace(secrets.GiteaToken) ||
               !string.IsNullOrWhiteSpace(secrets.S3SecretAccessKey) ||
               !string.IsNullOrWhiteSpace(secrets.WebDavPassword) ||
               !string.IsNullOrWhiteSpace(settings.GitHub.Username) ||
               !string.Equals(settings.GitHub.Repo, "yanzi-sync", StringComparison.Ordinal) ||
               !string.IsNullOrWhiteSpace(settings.GitHub.PathPrefix) ||
               !string.IsNullOrWhiteSpace(settings.Gitee.Username) ||
               !string.Equals(settings.Gitee.Repo, "yanzi-sync", StringComparison.Ordinal) ||
               !string.IsNullOrWhiteSpace(settings.Gitee.PathPrefix) ||
               !string.IsNullOrWhiteSpace(settings.GitLab.ProjectPath) ||
               !string.IsNullOrWhiteSpace(settings.GitLab.PathPrefix) ||
               !string.IsNullOrWhiteSpace(settings.Gitea.Username) ||
               !string.Equals(settings.Gitea.Repo, "yanzi-sync", StringComparison.Ordinal) ||
               !string.IsNullOrWhiteSpace(settings.Gitea.PathPrefix) ||
               !string.IsNullOrWhiteSpace(settings.S3.AccessKeyId) ||
               !string.IsNullOrWhiteSpace(settings.S3.Region) ||
               !string.IsNullOrWhiteSpace(settings.S3.Bucket) ||
               !string.IsNullOrWhiteSpace(settings.S3.Endpoint) ||
               !string.IsNullOrWhiteSpace(settings.S3.PathPrefix) ||
               !string.IsNullOrWhiteSpace(settings.WebDav.Username);
    }

    internal static void PreserveMissingPersonalSyncValues(
        PersonalSyncSettings localSettings,
        PersonalSyncSettings incomingSettings,
        PersonalSyncSecretBag localSecrets,
        PersonalSyncSecretBag incomingSecrets)
    {
        if (!incomingSettings.Enabled && localSettings.Enabled && !HasMeaningfulPersonalSyncConfig(incomingSettings, incomingSecrets))
        {
            incomingSettings.Enabled = true;
        }

        incomingSettings.GitHub.Username = KeepIncomingOrLocal(incomingSettings.GitHub.Username, localSettings.GitHub.Username);
        incomingSettings.GitHub.Repo = KeepIncomingOrLocal(incomingSettings.GitHub.Repo, localSettings.GitHub.Repo);
        incomingSettings.GitHub.Branch = KeepIncomingOrLocal(incomingSettings.GitHub.Branch, localSettings.GitHub.Branch);
        incomingSettings.GitHub.PathPrefix = KeepIncomingOrLocal(incomingSettings.GitHub.PathPrefix, localSettings.GitHub.PathPrefix);
        incomingSettings.Gitee.Username = KeepIncomingOrLocal(incomingSettings.Gitee.Username, localSettings.Gitee.Username);
        incomingSettings.Gitee.Repo = KeepIncomingOrLocal(incomingSettings.Gitee.Repo, localSettings.Gitee.Repo);
        incomingSettings.Gitee.Branch = KeepIncomingOrLocal(incomingSettings.Gitee.Branch, localSettings.Gitee.Branch);
        incomingSettings.Gitee.PathPrefix = KeepIncomingOrLocal(incomingSettings.Gitee.PathPrefix, localSettings.Gitee.PathPrefix);
        incomingSettings.GitLab.BaseUrl = KeepIncomingOrLocal(incomingSettings.GitLab.BaseUrl, localSettings.GitLab.BaseUrl);
        incomingSettings.GitLab.ProjectPath = KeepIncomingOrLocal(incomingSettings.GitLab.ProjectPath, localSettings.GitLab.ProjectPath);
        incomingSettings.GitLab.Branch = KeepIncomingOrLocal(incomingSettings.GitLab.Branch, localSettings.GitLab.Branch);
        incomingSettings.GitLab.PathPrefix = KeepIncomingOrLocal(incomingSettings.GitLab.PathPrefix, localSettings.GitLab.PathPrefix);
        incomingSettings.Gitea.BaseUrl = KeepIncomingOrLocal(incomingSettings.Gitea.BaseUrl, localSettings.Gitea.BaseUrl);
        incomingSettings.Gitea.Username = KeepIncomingOrLocal(incomingSettings.Gitea.Username, localSettings.Gitea.Username);
        incomingSettings.Gitea.Repo = KeepIncomingOrLocal(incomingSettings.Gitea.Repo, localSettings.Gitea.Repo);
        incomingSettings.Gitea.Branch = KeepIncomingOrLocal(incomingSettings.Gitea.Branch, localSettings.Gitea.Branch);
        incomingSettings.Gitea.PathPrefix = KeepIncomingOrLocal(incomingSettings.Gitea.PathPrefix, localSettings.Gitea.PathPrefix);
        incomingSettings.S3.AccessKeyId = KeepIncomingOrLocal(incomingSettings.S3.AccessKeyId, localSettings.S3.AccessKeyId);
        incomingSettings.S3.Region = KeepIncomingOrLocal(incomingSettings.S3.Region, localSettings.S3.Region);
        incomingSettings.S3.Bucket = KeepIncomingOrLocal(incomingSettings.S3.Bucket, localSettings.S3.Bucket);
        incomingSettings.S3.Endpoint = KeepIncomingOrLocal(incomingSettings.S3.Endpoint, localSettings.S3.Endpoint);
        incomingSettings.S3.PathPrefix = KeepIncomingOrLocal(incomingSettings.S3.PathPrefix, localSettings.S3.PathPrefix);
        incomingSettings.WebDav.Url = KeepIncomingOrLocal(incomingSettings.WebDav.Url, localSettings.WebDav.Url);
        incomingSettings.WebDav.Username = KeepIncomingOrLocal(incomingSettings.WebDav.Username, localSettings.WebDav.Username);
        incomingSettings.WebDav.PathPrefix = KeepIncomingOrLocal(incomingSettings.WebDav.PathPrefix, localSettings.WebDav.PathPrefix);
        incomingSecrets.GitHubToken = KeepIncomingOrLocal(incomingSecrets.GitHubToken, localSecrets.GitHubToken);
        incomingSecrets.GiteeToken = KeepIncomingOrLocal(incomingSecrets.GiteeToken, localSecrets.GiteeToken);
        incomingSecrets.GitLabToken = KeepIncomingOrLocal(incomingSecrets.GitLabToken, localSecrets.GitLabToken);
        incomingSecrets.GiteaToken = KeepIncomingOrLocal(incomingSecrets.GiteaToken, localSecrets.GiteaToken);
        incomingSecrets.S3SecretAccessKey = KeepIncomingOrLocal(incomingSecrets.S3SecretAccessKey, localSecrets.S3SecretAccessKey);
        incomingSecrets.WebDavPassword = KeepIncomingOrLocal(incomingSecrets.WebDavPassword, localSecrets.WebDavPassword);
    }

    internal static string KeepIncomingOrLocal(string? incoming, string? local) =>
        string.IsNullOrWhiteSpace(incoming) && !string.IsNullOrWhiteSpace(local)
            ? local.Trim()
            : incoming?.Trim() ?? string.Empty;

    internal static PersonalSyncSettings ClonePersonalSyncSettings(PersonalSyncSettings source)
    {
        try
        {
            var json = JsonSerializer.Serialize(source);
            return JsonSerializer.Deserialize<PersonalSyncSettings>(json) ?? new PersonalSyncSettings();
        }
        catch
        {
            return new PersonalSyncSettings();
        }
    }

    internal static PersonalSyncSecretBag ClonePersonalSyncSecretBag(PersonalSyncSecretBag source)
    {
        try
        {
            var json = JsonSerializer.Serialize(source);
            return JsonSerializer.Deserialize<PersonalSyncSecretBag>(json) ?? new PersonalSyncSecretBag();
        }
        catch
        {
            return new PersonalSyncSecretBag();
        }
    }

    internal static int NormalizePersonalSyncAutoSyncDelay(int value)
    {
        return value is 0 or 2 or 3 or 5 or 10 or 20 or 30 or 60 or 120
            ? value
            : 10;
    }

}

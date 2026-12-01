using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using OpenQuickHost.Sync;
using Microsoft.Win32;

namespace OpenQuickHost;

public partial class MainWindow
{
    private const uint InputKeyboard = 1;
    private const uint KeyeventfExtendedkey = 0x0001;
    private const uint KeyeventfKeyup = 0x0002;
    private const uint MapvkVkToVsc = 0;

    private const ushort VkLControl = 0xA2;
    private const ushort VkRControl = 0xA3;
    private const ushort VkLMenu = 0xA4;    // Left Alt
    private const ushort VkRMenu = 0xA5;    // Right Alt
    private const ushort VkLShift = 0xA0;
    private const ushort VkRShift = 0xA1;
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;

    private static readonly IntPtr SimulatedInputMarker = new(0x59414E5B);
    private static readonly SemaphoreSlim CSharpPrebuildGate = new(1, 1);

    internal void OpenMiniAppFromTaskbar(string extensionId)
    {
        // Never execute arbitrary commands supplied by a shortcut. Only locally
        // installed mini-apps registered in the current launcher are eligible.
        if (string.IsNullOrWhiteSpace(extensionId) ||
            !_localExtensionIndex.TryGetValue(extensionId, out var command) ||
            (command.App is null &&
             !string.Equals(command.UiMode, "native-window", StringComparison.OrdinalIgnoreCase)))
        {
            HostAssets.AppendLog("[MiniAppTaskbar] Missing local mini-app: " + extensionId);
            LastRunMessage = "此小程序尚未安装或已移除。";
            ShowPanel();
            return;
        }
        try
        {
            MarkExtensionAsSeen(command);
            HideToTray();
            ExecuteCommandExternally(command, explicitInput: null, launchSource: "taskbar");
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog("[MiniAppTaskbar] Relaunch failed: " + extensionId + " " + ex);
            LastRunMessage = "打开小程序失败：" + ex.Message;
            ShowPanel();
        }
    }

    private void UpsertLocalExtensionCommand(CommandItem command)
    {
        Interlocked.Increment(ref _catalogFileGeneration);
        if (!_isReplacingLocalExtensions) _searchSortTimestampCache.Invalidate();
        _allCommands.RemoveAll(x =>
            x.Source == CommandSource.LocalExtension &&
            x.ExtensionId.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase));
        var insertIndex = GetPreferredLocalExtensionInsertIndex(command.ExtensionId);
        if (insertIndex >= 0 && insertIndex <= _allCommands.Count)
        {
            _allCommands.Insert(insertIndex, command);
        }
        else
        {
            _allCommands.Add(command);
        }

        _localExtensionIndex[command.ExtensionId] = command;
        ApplyNewExtensionState(command);
        if (!string.IsNullOrWhiteSpace(command.IconReference))
        {
            ExtensionIconLibrary.InvalidateImageCache(command.IconReference, command.ExtensionDirectoryPath);
        }

        if (_isReplacingLocalExtensions) return;
        RefreshExtensionSurfaces();
        SyncLocalExtensionsToCloud();
    }

    private void RefreshExtensionSurfaces()
    {
        RefreshExtensionHotkeys();
        ExtensionIconLibrary.InvalidateAssociatedIconCache();
        RadialMenuWindow.InvalidateProcessIconCache();
        _radialMenu?.LoadRadialMenuPages();
        if (_standbyRadialMenu != null)
        {
            try { _standbyRadialMenu.Close(); } catch { }
            _standbyRadialMenu = null;
            EnsureStandbyRadialMenu();
        }
        _quickPanel?.LoadSlots();

    }

    private void RemoveLocalExtensionCommand(string extensionId)
    {
        _allCommands.RemoveAll(x =>
            x.Source == CommandSource.LocalExtension &&
            x.ExtensionId.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        _localExtensionIndex.Remove(extensionId);
        RemoveExtensionUiTracking(extensionId);
        RefreshExtensionHotkeys();
        _radialMenu?.LoadRadialMenuPages();
        if (_standbyRadialMenu != null)
        {
            try { _standbyRadialMenu.Close(); } catch { }
            _standbyRadialMenu = null;
            EnsureStandbyRadialMenu();
        }

        SyncLocalExtensionsToCloud();
    }

    public CommandItem PersistJsonExtensionFromDialog(string json, bool isEditMode)
    {
        HostAssets.AppendLog($"PersistJsonExtensionFromDialog: start, editMode={isEditMode}.");
        var command = LocalExtensionCatalog.SaveJsonExtension(json, forceNewSystemId: !isEditMode);
        QueueCSharpPrebuild(command, isEditMode ? "extension-edit" : "extension-add");

        if (!isEditMode)
        {
            TrackRecentlyAddedExtension(command.ExtensionId);
        }

        UpsertLocalExtensionCommand(command);
        StartMouseGestureService();
        ApplyFilter(SearchBox.Text);
        SelectedCommand = _allCommands.FirstOrDefault(x => x.ExtensionId.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase));
        CommandList.SelectedItem = SelectedCommand;
        LastRunMessage = isEditMode
            ? $"已更新本地 JSON {BrandTerms.Current.MiniApp}：{command.Title}"
            : $"已添加本地 JSON {BrandTerms.Current.MiniApp}：{command.Title}";
        HostAssets.AppendLog($"PersistJsonExtensionFromDialog: success, extensionId={command.ExtensionId}.");
        return command;
    }

    public void ReloadLocalExtensionsFromExternal()
    {
        LocalExtensionCatalog.EnsureSampleExtension();
        ReplaceLocalExtensions(LocalExtensionCatalog.LoadEntries(), "已通过外部 Agent API 刷新本地小程序。");
    }

    private void ReloadLocalExtensionsFromWebDav()
    {
        ReplaceLocalExtensions(LocalExtensionCatalog.LoadEntries(), statusText: null);
    }

    public void ReloadLocalExtensionsFromEntries(IReadOnlyList<LocalExtensionCatalogEntry> entries, string? statusText = null)
    {
        ReplaceLocalExtensions(entries, statusText);
    }

    public void ApplyLocalExtensionsIfChanged(IReadOnlyList<LocalExtensionCatalogEntry> entries, string signature)
    {
        if (string.Equals(signature, _localExtensionCatalogSignature, StringComparison.Ordinal))
        {
            return;
        }

        if (_localExtensionCatalogSignature == null && LocalExtensionCommandsMatch(entries))
        {
            _localExtensionCatalogSignature = signature;
            return;
        }

        _localExtensionCatalogSignature = signature;
        ReplaceLocalExtensions(entries, null);
    }

    private bool LocalExtensionCommandsMatch(IReadOnlyList<LocalExtensionCatalogEntry> entries)
    {
        var loaded = _allCommands
            .Where(command => command.Source == CommandSource.LocalExtension)
            .Select(command => (command.ExtensionId, command.DeclaredVersion ?? string.Empty, command.Title ?? string.Empty))
            .OrderBy(command => command.ExtensionId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var incoming = entries
            .Select(entry => (entry.Manifest.Id ?? string.Empty, entry.Manifest.Version ?? string.Empty, entry.Manifest.Name ?? string.Empty))
            .OrderBy(entry => entry.Item1, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (loaded.Count != incoming.Count)
        {
            return false;
        }

        for (var index = 0; index < loaded.Count; index++)
        {
            if (!string.Equals(loaded[index].ExtensionId, incoming[index].Item1, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(loaded[index].Item2, incoming[index].Item2, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(loaded[index].Item3, incoming[index].Item3, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public void ReloadLocalExtensionsFromCommands(IReadOnlyList<CommandItem> commands, string? statusText = null)
    {
        ReplaceLocalExtensions(commands, statusText);
    }

    private int GetPreferredLocalExtensionInsertIndex(string extensionId)
    {
        var trackedIds = _appSettings.RecentlyAddedExtensionIds ?? [];
        if (!trackedIds.Contains(extensionId, StringComparer.OrdinalIgnoreCase))
        {
            return -1;
        }

        var orderedTrackedIds = trackedIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();

        var localCommands = _allCommands
            .Where(x => x.Source == CommandSource.LocalExtension)
            .ToList();

        var precedingTrackedCount = orderedTrackedIds
            .TakeWhile(id => !id.Equals(extensionId, StringComparison.OrdinalIgnoreCase))
            .Count(id => localCommands.Any(command => command.ExtensionId.Equals(id, StringComparison.OrdinalIgnoreCase)));

        if (precedingTrackedCount <= 0)
        {
            return 0;
        }

        var localInsertIndex = Math.Min(precedingTrackedCount, localCommands.Count);
        var localAtIndex = localCommands.ElementAtOrDefault(localInsertIndex);
        return localAtIndex == null ? _allCommands.Count : _allCommands.IndexOf(localAtIndex);
    }

    private static DateTime GetLocalExtensionModificationUtc(CommandItem command)
    {
        if (command.Source != CommandSource.LocalExtension ||
            string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath)) return DateTime.MinValue;
        try
        {
            var root = Path.GetFullPath(command.ExtensionDirectoryPath).TrimEnd(Path.DirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            var manifest = Path.Combine(root, "manifest.json");
            var latest = File.Exists(manifest) ? File.GetLastWriteTimeUtc(manifest) : DateTime.MinValue;
            if (!string.IsNullOrWhiteSpace(command.EntryPoint))
            {
                var entry = Path.GetFullPath(Path.Combine(root, command.EntryPoint));
                if (entry.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(entry))
                {
                    var updated = File.GetLastWriteTimeUtc(entry);
                    if (updated > latest) latest = updated;
                }
            }
            return latest;
        }
        catch (IOException) { return DateTime.MinValue; }
        catch (UnauthorizedAccessException) { return DateTime.MinValue; }
        catch (ArgumentException) { return DateTime.MinValue; }
        catch (NotSupportedException) { return DateTime.MinValue; }
    }

    private int GetLocalExtensionDisplayOrder(CommandItem command)
    {
        if (command.Source != CommandSource.LocalExtension)
        {
            return int.MaxValue;
        }

        var index = (_appSettings.RecentlyAddedExtensionIds ?? []).FindIndex(id =>
            id.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? int.MaxValue : index;
    }

    public void TrackRecentlyAddedExtension(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            return;
        }

        var settings = AppSettingsStore.Load();
        settings.RecentlyAddedExtensionIds ??= [];
        settings.UnreadNewExtensionIds ??= [];
        settings.KnownExtensionIds ??= [];
        if (!settings.KnownExtensionIds.Contains(extensionId, StringComparer.OrdinalIgnoreCase))
        {
            settings.KnownExtensionIds.Add(extensionId);
        }
        settings.RecentlyAddedExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        settings.UnreadNewExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        settings.RecentlyAddedExtensionIds.Insert(0, extensionId);
        if (!_localExtensionIndex.TryGetValue(extensionId, out var current) ||
            !ExtensionSeenVersions.IncludesVersion(settings.SeenExtensionVersions, extensionId, current.DeclaredVersion))
            settings.UnreadNewExtensionIds.Insert(0, extensionId);
        if (settings.RecentlyAddedExtensionIds.Count > 50)
        {
            settings.RecentlyAddedExtensionIds = settings.RecentlyAddedExtensionIds.Take(50).ToList();
        }

        if (settings.UnreadNewExtensionIds.Count > 50)
        {
            settings.UnreadNewExtensionIds = settings.UnreadNewExtensionIds.Take(50).ToList();
        }

        AppSettingsStore.Save(settings);
        _appSettings = settings;
        _windowBoundExtensionsService?.Reload(_appSettings.WindowBindings);
    }

    private void RemoveExtensionUiTracking(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            return;
        }

        var settings = AppSettingsStore.Load();
        var changed = false;
        settings.RecentlyAddedExtensionIds ??= [];
        settings.UnreadNewExtensionIds ??= [];
        settings.KnownExtensionIds ??= [];
        changed |= settings.RecentlyAddedExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase)) > 0;
        changed |= settings.UnreadNewExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase)) > 0;
        changed |= settings.KnownExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase)) > 0;
        if (!changed)
        {
            return;
        }

        AppSettingsStore.Save(settings);
        _appSettings = settings;
        _windowBoundExtensionsService?.Reload(_appSettings.WindowBindings);
    }

    public void SyncNewlyDiscoveredLocalExtensions(IEnumerable<CommandItem> commands)
    {
        var localCommands = commands
            .Where(static x => x.Source == CommandSource.LocalExtension && !string.IsNullOrWhiteSpace(x.ExtensionId))
            .ToList();
        if (localCommands.Count == 0) return;

        var settings = AppSettingsStore.Load();
        settings.KnownExtensionIds ??= [];
        settings.RecentlyAddedExtensionIds ??= [];
        settings.UnreadNewExtensionIds ??= [];
        settings.KnownExtensionVersions ??= new(StringComparer.OrdinalIgnoreCase);
        settings.SeenExtensionVersions ??= new(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(settings.KnownExtensionIds, StringComparer.OrdinalIgnoreCase);
        var initialInventory = known.Count == 0;
        var changed = false;

        foreach (var command in localCommands)
        {
            var id = command.ExtensionId;
            var version = command.DeclaredVersion ?? "0.1.0";
            var newInstallation = known.Add(id);
            var hasPreviousVersion = settings.KnownExtensionVersions.TryGetValue(id, out var previousVersion);
            var upgraded = hasPreviousVersion && ExtensionSeenVersions.Compare(version, previousVersion) > 0;

            if (newInstallation)
            {
                settings.KnownExtensionIds.Add(id);
                changed = true;
            }
            if (!hasPreviousVersion || upgraded)
            {
                settings.KnownExtensionVersions[id] = version;
                changed = true;
            }

            if (upgraded || (newInstallation && !initialInventory))
            {
                settings.RecentlyAddedExtensionIds.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
                settings.RecentlyAddedExtensionIds.Insert(0, id);
                settings.UnreadNewExtensionIds.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (!ExtensionSeenVersions.IncludesVersion(settings.SeenExtensionVersions, id, version))
                    settings.UnreadNewExtensionIds.Insert(0, id);
                changed = true;
            }
            // A read receipt synced from another computer always wins over a stale local badge.
            if (ExtensionSeenVersions.IncludesVersion(settings.SeenExtensionVersions, id, version))
                changed |= settings.UnreadNewExtensionIds.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase)) > 0;
        }

        if (!changed) return;
        settings.RecentlyAddedExtensionIds = settings.RecentlyAddedExtensionIds.Take(50).ToList();
        settings.UnreadNewExtensionIds = settings.UnreadNewExtensionIds.Take(50).ToList();
        AppSettingsStore.Save(settings);
        _appSettings = settings;
        _windowBoundExtensionsService?.Reload(_appSettings.WindowBindings);
    }

    private void ApplyNewExtensionState(CommandItem command)
    {
        command.SetHasNewBadge(
            command.Source == CommandSource.LocalExtension &&
            (_appSettings.UnreadNewExtensionIds ?? []).Contains(command.ExtensionId, StringComparer.OrdinalIgnoreCase) &&
            !ExtensionSeenVersions.IncludesVersion(_appSettings.SeenExtensionVersions,
                command.ExtensionId, command.DeclaredVersion));
    }

    private void RefreshExtensionReadBadges()
    {
        foreach (var command in _allCommands.Where(static x => x.Source == CommandSource.LocalExtension))
            ApplyNewExtensionState(command);
    }

    private void MarkExtensionAsSeen(CommandItem? command)
    {
        if (command == null || command.Source != CommandSource.LocalExtension) return;
        var settings = AppSettingsStore.Load();
        settings.UnreadNewExtensionIds ??= [];
        settings.SeenExtensionVersions ??= new(StringComparer.OrdinalIgnoreCase);
        var version = command.DeclaredVersion ?? "0.1.0";
        var newerReceipt = !ExtensionSeenVersions.IncludesVersion(
            settings.SeenExtensionVersions, command.ExtensionId, version);
        var removed = settings.UnreadNewExtensionIds.RemoveAll(
            id => id.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase)) > 0;
        if (newerReceipt)
        {
            settings.SeenExtensionVersions[command.ExtensionId] = version;
            settings.LauncherConfigUpdatedAtUtc = DateTime.UtcNow.ToString("O");
        }
        if (newerReceipt || removed)
        {
            AppSettingsStore.Save(settings);
            _appSettings = settings;
            _windowBoundExtensionsService?.Reload(_appSettings.WindowBindings);
            if (newerReceipt)
            {
                QueueCloudQuickPanelConfigSync("extension-seen");
                QueueBackgroundWebDavSync("extension-seen");
            }
        }
        command.SetHasNewBadge(false);
    }

    private CommandItem? ShowJsonExtensionEditorAsync(string initialJson, bool isEditMode)
    {
        return ShowJsonExtensionEditorForOwner(initialJson, isEditMode, this);
    }

    private CommandItem? ShowJsonExtensionEditorForOwner(string initialJson, bool isEditMode, Window? owner)
    {
        var currentJson = initialJson;
        if (owner != null)
        {
            owner.Topmost = false;
        }

        while (true)
        {
            var dialog = new AddJsonExtensionWindow(currentJson, isEditMode)
            {
                Owner = owner,
                Topmost = false,
                ShowInTaskbar = true
            };
            dialog.ShowDialog();
            HostAssets.AppendLog($"ShowJsonExtensionEditorForOwner: dialog closed, accepted={dialog.WasAccepted}, persistedDirectly={dialog.PersistedCommand != null}.");
            if (!dialog.WasAccepted)
            {
                return null;
            }

            if (dialog.PersistedCommand != null)
            {
                return dialog.PersistedCommand;
            }

            try
            {
                HostAssets.AppendLog("ShowJsonExtensionEditorForOwner: persisting after dialog return.");
                var command = LocalExtensionCatalog.SaveJsonExtension(dialog.JsonContent, forceNewSystemId: !isEditMode);
                QueueCSharpPrebuild(command, isEditMode ? "extension-edit-fallback" : "extension-add-fallback");
                UpsertLocalExtensionCommand(command);
                StartMouseGestureService();
                ApplyFilter(SearchBox.Text);
                SelectedCommand = _allCommands.FirstOrDefault(x => x.ExtensionId.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase));
                CommandList.SelectedItem = SelectedCommand;
                return command;
            }
            catch (Exception ex)
            {
                currentJson = dialog.JsonContent;
                var retryDialog = new AddJsonExtensionWindow(currentJson, isEditMode)
                {
                    Owner = owner,
                    Topmost = false,
                    ShowInTaskbar = true
                };
                retryDialog.ShowError(ex.Message);
                retryDialog.ShowDialog();
                if (!retryDialog.WasAccepted)
                {
                    return null;
                }

                currentJson = retryDialog.JsonContent;
            }
        }
    }

    private static bool IsCSharpRuntime(CommandItem command)
    {
        return string.Equals(command.Runtime, "csharp", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command.Runtime, "cs", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command.Runtime, "c#", StringComparison.OrdinalIgnoreCase);
    }

    public static void QueueCSharpPrebuild(CommandItem command, string reason)
    {
        if (!IsCSharpRuntime(command))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            HostAssets.AppendLog(
                $"CSharp prebuild queued: id={command.ExtensionId}, title={command.Title}, reason={reason}");
            SetCSharpPrebuildState(command, true);
            await CSharpPrebuildGate.WaitAsync().ConfigureAwait(false);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var result = await ScriptExtensionRunner.PreparePortableAssetsAsync(command).ConfigureAwait(false);
                HostAssets.AppendLog(
                    $"CSharp prebuild completed: id={command.ExtensionId}, title={command.Title}, reason={reason}, success={result.Success}, elapsedMs={stopwatch.ElapsedMilliseconds}, exitCode={result.ExitCode}, error={result.Error}");
                
                if (result.Success)
                {
                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    if (dispatcher != null)
                    {
                        _ = dispatcher.InvokeAsync(async () =>
                        {
                            var mainWin = System.Windows.Application.Current?.MainWindow as MainWindow;
                            if (mainWin != null)
                            {
                                try
                                {
                                    HostAssets.AppendLog($"CSharp prebuild auto-running extension after success: id={command.ExtensionId}");
                                    await mainWin.ExecuteCommandAsync(command, "prebuild-auto-run");
                                }
                                catch (Exception ex)
                                {
                                    HostAssets.AppendLog($"Failed to auto-run extension after build: {ex.Message}");
                                }
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog(
                    $"CSharp prebuild failed: id={command.ExtensionId}, title={command.Title}, reason={reason}, elapsedMs={stopwatch.ElapsedMilliseconds}, error={ex}");
            }
            finally
            {
                CSharpPrebuildGate.Release();
                SetCSharpPrebuildState(command, false);
            }
        });
    }

    private static void SetCSharpPrebuildState(CommandItem command, bool isPrebuilding)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            command.SetCSharpPrebuildState(isPrebuilding);
            return;
        }

        _ = dispatcher.BeginInvoke(() => command.SetCSharpPrebuildState(isPrebuilding));
    }

    private static string CreateWebSearchTemplateJson()
    {
        var id = $"web-search-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
        var manifest = new LocalExtensionManifest
        {
            Id = id,
            Name = "自定义网页搜索",
            Version = "1.0.0",
            Category = "网页搜索",
            Description = "输入关键词后打开指定网站的搜索结果。",
            Keywords = ["网页", "搜索", "自定义"],
            QueryPrefixes = ["搜索", "web"],
            QueryTargetTemplate = "https://www.example.com/search?q={query}",
            Icon = "mdi:magnify"
        };

        return JsonSerializer.Serialize(manifest, JsonDefaults.CamelCaseIndented);
    }

    private CommandItem ResolveRunnableCommand(CommandItem command)
    {
        // Wheel/quick-panel slots may retain an older CommandItem after a manifest
        // changes. Always resolve local extensions against the current catalog at
        // execution time; a host restart must not be required to run new code.
        if (command.Source == CommandSource.LocalExtension &&
            !string.IsNullOrWhiteSpace(command.ExtensionId))
        {
            return LocalExtensionCatalog.LoadCommands().FirstOrDefault(item =>
                item.ExtensionId.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase))
                ?? command;
        }

        if (command.Source == CommandSource.Cloud)
        {
            return _localExtensionIndex.TryGetValue(command.ExtensionId, out var localExtension)
                ? ResolveRunnableCommand(localExtension)
                : command;
        }

        return command;
    }

    public CommandItem? OpenAddExtensionForSlot(Window? owner = null)
    {
        return ShowJsonExtensionEditorForOwner(string.Empty, false, owner ?? this);
    }

    public CommandItem? OpenAddExtensionWithInitialJson(string initialJson, Window? owner = null)
    {
        return ShowJsonExtensionEditorForOwner(initialJson, false, owner ?? this);
    }

    public CommandItem CreateQuickOpenExtensionFromPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("路径为空，无法创建小程序。");
        }

        var fullPath = Path.GetFullPath(path);
        var isDirectory = Directory.Exists(fullPath);
        var isFile = File.Exists(fullPath);
        if (!isDirectory && !isFile)
        {
            throw new FileNotFoundException("目标文件或目录不存在。", fullPath);
        }

        var fileName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = fullPath;
        }

        var displayName = isDirectory ? fileName : Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = fileName;
        }

        var extensionId = $"quick-open-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        var iconPath = isDirectory ? "mdi:folder" : fullPath;
        var manifest = new LocalExtensionManifest
        {
            Id = extensionId,
            Name = displayName,
            Version = "1.0.0",
            Category = isDirectory ? "目录" : "文件",
            Description = isDirectory ? $"打开目录：{fullPath}" : $"打开文件：{fullPath}",
            Keywords = new[]
            {
                displayName,
                fileName,
                Path.GetFileNameWithoutExtension(fileName),
                Path.GetExtension(fullPath),
                fullPath,
                isDirectory ? "目录" : "文件",
                "拖拽导入"
            }.Where(static value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            OpenTarget = fullPath,
            Icon = iconPath
        };

        HostAssets.AppendLog($"[IconLog] CreateQuickOpenExtensionFromPath: inputPath='{path}', fullPath='{fullPath}', displayName='{displayName}', iconPath='{iconPath}'.");

        var json = JsonSerializer.Serialize(manifest, JsonDefaults.CamelCaseIndented);

        var command = PersistJsonExtensionFromDialog(json, isEditMode: false);
        QueueBackgroundWebDavSync("extension-drag-import");
        return command;
    }

    public void MarkExtensionAsNewFromQuickPanel(CommandItem? command)
    {
        if (command == null || command.Source != CommandSource.LocalExtension)
        {
            return;
        }

        TrackRecentlyAddedExtension(command.ExtensionId);
        if (_localExtensionIndex.TryGetValue(command.ExtensionId, out var existing))
        {
            ApplyNewExtensionState(existing);
        }

        ApplyNewExtensionState(command);
        ApplyFilter(SearchBox.Text);
    }

    private bool _launcherShowInProgress;
    private long _launcherShowGraceUntilTick;

    public void ShowPanel()
    {
        if (HostRuntimeProfile.IsRuntime) { SharedRuntimeHost.Current?.RequestShell("launcher.show"); return; }
        var activeHwnd = Win32Native.GetForegroundWindow();
        if (activeHwnd != IntPtr.Zero && !WindowSensorHelper.IsCurrentProcessWindow(activeHwnd))
        {
            _previousForegroundWindow = activeHwnd;
        }

        // The first Show after process start builds the window and the scope-tab
        // popup. That activation blip used to fire Deactivated and hide the
        // warehouse before it was visible, so the first double-Ctrl looked ignored.
        _launcherShowInProgress = true;
        try
        {
            HasBeenShown = true;
            ShowInTaskbar = true;
            if (!IsVisible)
            {
                Show();
                UpdateLayout();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            ResumeSearchAfterShow();
            RefreshWindowDpiIfNeeded(_dpiRefreshRequested);

            // Warehouse is a regular foreground window, not an always-on-top overlay.
            // File pickers and other applications must be allowed above it.
            Topmost = false;
            BringMainWindowToFront();
            SetSearchScopePopupOpen(true);
        }
        finally
        {
            _launcherShowInProgress = false;
            _launcherShowGraceUntilTick = Environment.TickCount64 + 600;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            // Recover activation lost to the scope popup during this show.
            // Once the grace ends, leave focus with file pickers and other apps.
            if (!IsActive && IsLauncherShowGraceActive() && !OwnedWindows.OfType<Window>().Any(static window => window.IsVisible))
                BringMainWindowToFront();
            if (!IsActive) return;
            SearchBox.SelectAll();
            RepositionSearchScopePopup();
        }, DispatcherPriority.ApplicationIdle);
    }

    private bool IsLauncherShowGraceActive() =>
        _launcherShowInProgress || Environment.TickCount64 < _launcherShowGraceUntilTick;

    public void ShowMousePanel()
    {
        if (HostRuntimeProfile.IsRuntime) { SharedRuntimeHost.Current?.RequestShell("mouse.show"); return; }
        _quickPanel?.ShowAtMouse();
    }

    public void HideMousePanel()
    {
        if (HostRuntimeProfile.IsRuntime) { SharedRuntimeHost.Current?.RequestShell("mouse.hide"); return; }
        _quickPanel?.Hide();
    }

    public void BringMainWindowToFront()
    {
        // A launcher shortcut requests a one-time foreground activation, not "always on top".
        // Keep the warehouse in the normal Z-order band so dialogs can subsequently cover it.
        Topmost = false;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            Win32Native.SetWindowPos(handle, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE);
            Win32Native.SetWindowPos(handle, Win32Native.HWND_TOP, 0, 0, 0, 0,
                Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE);
        }

        Activate();
        if (handle != IntPtr.Zero && Win32Native.GetForegroundWindow() != handle)
        {
            // Windows sometimes rejects activation from a low-level keyboard-hook callback.
            // Join the foreground input queue only as a fallback; never leave Topmost enabled.
            var recovered = WindowSensorHelper.ForceSetForegroundWindow(handle);
            if (!recovered || Win32Native.GetForegroundWindow() != handle)
            {
                HostAssets.AppendLog($"Launcher foreground denied: hwnd=0x{handle.ToInt64():X}, foreground=0x{Win32Native.GetForegroundWindow().ToInt64():X}, recovered={recovered}.");
            }
        }

        if (handle == IntPtr.Zero || Win32Native.GetForegroundWindow() == handle)
        {
            Focus();
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }
    }

    private void OnExtensionHotUpdated(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId)) return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                ReloadLocalExtensionsFromExternal();
                var cmd = _allCommands.FirstOrDefault(x => string.Equals(x.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase));
                if (cmd != null && cmd.Startup?.Mode == "on_app_launch" && !RunningExtensionRegistry.IsRunning(extensionId))
                {
                    await ExecuteCommandAsync(cmd, launchSource: "hot-update-relaunch");
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"Hot-update relaunch skipped: id={extensionId}, error={ex.Message}");
            }
        }, DispatcherPriority.Background);
    }

    private void StartStartupExtensions()
    {
        if (!HostRuntimeProfile.OwnsBackgroundServices) return;
        OpenQuickHost.Sync.PersonalSyncService.ExtensionHotUpdated -= OnExtensionHotUpdated;
        OpenQuickHost.Sync.PersonalSyncService.ExtensionHotUpdated += OnExtensionHotUpdated;
        _ = Task.Run(async () =>
        {
            // 给软件一点初始化时间
            await Task.Delay(3000);

            // Scheduler 属于宿主级后台能力，不依赖小程序启动完成。
            await Dispatcher.InvokeAsync(StartExtensionScheduler, DispatcherPriority.Background);

            // Snapshot on the UI thread; cloud refresh can change the command list concurrently.
            var startupCommands = await Dispatcher.InvokeAsync(() => _allCommands
                .Where(x => x.Startup?.Mode == "on_app_launch")
                .ToList(), DispatcherPriority.Background);
            var startupClock = System.Diagnostics.Stopwatch.StartNew();
            var prefetchGate = new SemaphoreSlim(3);
            var prefetchTasks = startupCommands.Select(command => PrefetchStartupExtensionAsync(command, prefetchGate)).ToArray();
            _ = Task.WhenAll(prefetchTasks).ContinueWith(
                task =>
                {
                    var error = task.Exception?.GetBaseException().Message;
                    HostAssets.AppendLog(string.IsNullOrWhiteSpace(error)
                        ? $"Startup extension prefetch finished: count={startupCommands.Count} elapsedMs={startupClock.ElapsedMilliseconds}"
                        : $"Startup extension prefetch finished: count={startupCommands.Count} elapsedMs={startupClock.ElapsedMilliseconds} error={error}");
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            async Task StartStartupCommandAsync(CommandItem command)
            {
                if (RunningExtensionRegistry.IsRunning(command.ExtensionId))
                {
                    HostAssets.AppendLog($"Startup extension already running, skipping: {command.Title} ({command.ExtensionId})");
                    return;
                }

                // Await the nested Task: otherwise startup work overlaps on the UI thread.
                // Background priority keeps input and rendering responsive.
                var launch = Dispatcher.InvokeAsync((Func<Task>)(async () =>
                {
                    try
                    {
                        HostAssets.AppendLog($"Starting startup extension: {command.Title} ({command.ExtensionId})");
                        await ExecuteCommandAsync(command, launchSource: "app-startup");
                    }
                    catch (Exception ex)
                    {
                        HostAssets.AppendLog($"Failed to start extension {command.Title}: {ex.Message}");
                    }
                }), DispatcherPriority.Background);
                await launch.Task.Unwrap();

                // Reduce fixed delay without allowing overlapping launches.
                await Task.Delay(150);
            }

            // 同时配置了 on_app_launch 与 idle 的小程序必须先以 app-startup 身份常驻，
            // 再开启 Idle Trigger；否则机器在 Runtime 重启前已经闲置足够久时，
            // Idle Trigger 会抢先把它以 launchSource=idle 启动。
            var idleStartupCommands = startupCommands
                .Where(x => x.Startup?.Idle?.Enabled == true)
                .ToList();
            try
            {
                foreach (var command in idleStartupCommands)
                {
                    await StartStartupCommandAsync(command);
                }
            }
            finally
            {
                // Even if a startup extension fails, the idle dispatcher must survive Runtime startup.
                await Dispatcher.InvokeAsync(StartExtensionIdleTriggerService, DispatcherPriority.Background);
            }

            foreach (var command in startupCommands.Except(idleStartupCommands))
            {
                await StartStartupCommandAsync(command);
            }

            HostAssets.AppendLog($"Startup extensions finished: count={startupCommands.Count} elapsedMs={startupClock.ElapsedMilliseconds}");

            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RecoverInterruptedDispatchesAsync(); }
                catch (Exception ex) { HostAssets.AppendLog($"Dispatch recovery failed: {ex.Message}"); }
            }), DispatcherPriority.Background);

        });
    }

    private static async Task PrefetchStartupExtensionAsync(CommandItem command, SemaphoreSlim gate)
    {
        await gate.WaitAsync();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var prepared = await ScriptExtensionRunner.PreparePortableAssetsAsync(command);
            HostAssets.AppendLog($"Startup extension prefetch: title={command.Title}, id={command.ExtensionId}, success={prepared.Success}, elapsedMs={clock.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Startup extension prefetch failed: title={command.Title}, id={command.ExtensionId}, error={ex.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    private ExtensionSchedulerService? _extensionScheduler;
    private ExtensionIdleTriggerService? _extensionIdleTriggerService;

    private void StartExtensionScheduler()
    {
        _extensionScheduler ??= new ExtensionSchedulerService(this);
        _extensionScheduler.Start();
    }

    private void StartExtensionIdleTriggerService()
    {
        _extensionIdleTriggerService ??= new ExtensionIdleTriggerService(this);
        _extensionIdleTriggerService.Start();
    }

    /// <summary>
    /// 供 ExtensionSchedulerService 调用，执行定时触发的扩展
    /// </summary>
    public async Task<bool> ExecuteScheduledExtensionAsync(CommandItem command)
    {
        return await DispatchManagedExtensionAsync(command, "host.schedule", "scheduler");
    }

    /// <summary>
    /// 供 ExtensionIdleTriggerService 调用，执行闲置触发的小程序。
    /// </summary>
    public async Task ExecuteIdleTriggeredExtensionAsync(CommandItem command)
    {
        await DispatchManagedExtensionAsync(command, "host.idle", "idle");
    }

    /// <summary>
    /// 通知调度服务某个扩展的 Schedule 已变更
    /// </summary>
    public void NotifyScheduleChanged(string extensionId, string? schedule)
    {
        _extensionScheduler?.RefreshExtension(extensionId, schedule);
    }

    public void EnsureStandbyRadialMenu()
    {
        HostAssets.AppendLog($"[StandbyPool] EnsureStandbyRadialMenu called: AllowClose={AllowClose}, hasStandby={_standbyRadialMenu != null}, isPrewarming={_isPrewarmingRadial}");
        if (AllowClose || _standbyRadialMenu != null || _isPrewarmingRadial)
        {
            return;
        }

        _isPrewarmingRadial = true;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (!AllowClose && _standbyRadialMenu == null)
                {
                    HostAssets.AppendLog("[StandbyPool] EnsureStandbyRadialMenu started prewarming...");
                    var radial = new RadialMenuWindow(this);
                    radial.PrewarmDeep();
                    _standbyRadialMenu = radial;
                    HostAssets.AppendLog("[StandbyPool] Standby RadialMenu prewarmed and ready.");
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"[StandbyPool] Failed to prewarm standby RadialMenu: {ex.Message}");
            }
            finally
            {
                _isPrewarmingRadial = false;
            }
        }), DispatcherPriority.Background);
    }

    public void ShowRadialMenu(System.Drawing.Point? anchorPoint = null)
    {
        Dispatcher.VerifyAccess();
        if (_radialMenu != null)
        {
            if (_radialMenu.IsPinned)
            {
                _radialMenu.Activate();
                return;
            }

            // 复用停靠实例：Hide 只是把窗口停靠屏外（HWND/D3D 交换链/视觉树全保留），
            // 直接复活即可，二次呼出零重建成本——这正是"首次丝滑、再次卡顿"的根源修复
            HostAssets.AppendLog("[StandbyPool] ShowRadialMenu reusing docked instance.");
            _radialMenu.ShowAtMouse(anchorPoint);
            return;
        }

        RadialMenuWindow radial;
        bool fromStandby = false;
        if (_standbyRadialMenu != null)
        {
            radial = _standbyRadialMenu;
            _standbyRadialMenu = null;
            fromStandby = true;
        }
        else
        {
            radial = new RadialMenuWindow(this);
        }

        HostAssets.AppendLog($"[StandbyPool] ShowRadialMenu using instance (fromStandby={fromStandby}).");

        _radialMenu = radial;
        radial.Closed += (_, _) =>
        {
            if (ReferenceEquals(_radialMenu, radial))
            {
                _radialMenu = null;
            }
            // 实例被真正销毁（应用退出等）时才需要补池
            ScheduleStandbyRadialMenu();
        };
        radial.ShowAtMouse(anchorPoint);

        // 呼出实例被取走后延迟预热：预热闭包（实例化整棵 XAML 树 + 屏外首帧上屏）
        // 动辄上百毫秒，绝不能与呼出后头几百毫秒的鼠标交互抢同一线程
        ScheduleStandbyRadialMenu();
    }

    /// <summary>
    /// 延迟调度备用轮盘预热（默认 3 秒后，轮盘仍可见时顺延）。
    /// 每次调用都会重置计时器，保证预热只在用户交互低谷期发生。
    /// </summary>
    private void ScheduleStandbyRadialMenu()
    {
        lock (_standbyPrewarmGate)
        {
            _standbyPrewarmTimer?.Dispose();
            _standbyPrewarmTimer = new System.Threading.Timer(_ =>
            {
                try
                {
                    var dispatcher = Dispatcher;
                    if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    {
                        return;
                    }

                    // 主实例常驻复用（停靠屏外）时无需再补池；仅实例被真正销毁后需要
                    if (_radialMenu != null)
                    {
                        return;
                    }

                    dispatcher.BeginInvoke(new Action(EnsureStandbyRadialMenu), DispatcherPriority.Background);
                }
                catch
                {
                    // 预热失败不影响主流程
                }
            }, null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
        }
    }

    public void StartMousePanelService()
    {
        if (_listenerServicesPaused)
        {
            return;
        }

        InputHookService.Start(
            () => _quickPanel?.ShowAtMouse(),
            () => _quickPanel?.ExecuteHoveredSlotFromHoldRelease(),
            pt => ShowRadialMenu(pt),
            () => _radialMenu?.ExecuteSelectedFromHoldRelease(),
            () => _yanmOverlay?.ShowTemporary(),
            () => _yanmOverlay?.HideTemporary(),
            () => _windowSnapAssistService.BeginMouseDragSelectionAtMouse(),
            () => _windowSnapAssistService.UpdateMouseDragSelectionAtMouse(),
            () => _windowSnapAssistService.CompleteMouseDragSelectionAtMouse());
    }

    public void StopMousePanelService()
    {
        InputHookService.Stop();
    }

    public bool IsMousePanelServiceRunning => InputHookService.IsRunning;

    public void SetWindowSnapAssistEnabled(bool enabled)
    {
        if (enabled)
        {
            _windowSnapAssistService.Start();
            RefreshWindowSnapAssistHotkeyRegistration();
        }
        else
        {
            _windowSnapAssistService.Stop();
            UnregisterWindowSnapAssistHotkey();
        }
    }

    public void TriggerWindowSnapAssist()
    {
        _windowSnapAssistService.TriggerAtForegroundWindow();
    }

    public IReadOnlyList<RadialMenuRuntimeItem> GetRadialMenuItems(string? pageId = null, string? activeProcessName = null)
    {
        var allCommands = GetAllCommands();
        // 热路径必须走缓存：Load() 每次同步磁盘读 + 全量 JSON 反序列化，
        // 呼出时经 BuildItems 走到这里会直接卡 UI 线程
        var settings = AppSettingsStore.LoadCached();
        var radial = settings.RadialMenu ?? new RadialMenuSettings();
        
        RadialMenuPageSettings? targetPage = null;
        if (!string.IsNullOrEmpty(pageId))
        {
            targetPage = radial.Pages.FirstOrDefault(item => item.Id.Equals(pageId, StringComparison.OrdinalIgnoreCase));
        }

        if (targetPage == null)
        {
            if (!string.IsNullOrWhiteSpace(activeProcessName))
            {
                var normalizedProcess = activeProcessName.Trim().ToLowerInvariant().Replace(".exe", "");
                targetPage = radial.Pages.FirstOrDefault(item =>
                    !string.IsNullOrEmpty(item.ContextProcessName) &&
                    item.ContextProcessName.Equals(normalizedProcess, StringComparison.OrdinalIgnoreCase));
            }

            targetPage ??= radial.Pages.FirstOrDefault(item => item.Id.Equals(radial.SelectedPageId, StringComparison.OrdinalIgnoreCase))
                ?? radial.Pages.FirstOrDefault(item => string.IsNullOrEmpty(item.ContextProcessName))
                ?? radial.Pages.FirstOrDefault();
        }

        var result = new List<RadialMenuRuntimeItem>();
        bool isAppPage = targetPage != null && !string.IsNullOrEmpty(targetPage.ContextProcessName);
        RadialMenuPageSettings? globalPage = isAppPage
            ? radial.Pages.FirstOrDefault(item => string.IsNullOrEmpty(item.ContextProcessName))
            : null;

        for (var index = 0; index < RadialMenuSettings.TotalSlotCount; index++)
        {
            string? extensionId = null;
            string? displayTitle = null;
            string? childPageId = null;
            bool isShadow = false;

            if (targetPage != null)
            {
                extensionId = targetPage.Slots.ElementAtOrDefault(index);
                displayTitle = targetPage.SlotTitles.ElementAtOrDefault(index);
                childPageId = targetPage.ChildPageIds.ElementAtOrDefault(index);
            }

            // 如果当前在应用专属轮盘下，且该槽位未配置专属内容且未显式屏蔽（"__disabled__" / "__empty__"）
            if (isAppPage &&
                string.IsNullOrWhiteSpace(extensionId) &&
                string.IsNullOrWhiteSpace(childPageId) &&
                globalPage != null)
            {
                var globalExtId = globalPage.Slots.ElementAtOrDefault(index);
                var globalChildId = globalPage.ChildPageIds.ElementAtOrDefault(index);
                if (!string.IsNullOrWhiteSpace(globalExtId) || !string.IsNullOrWhiteSpace(globalChildId))
                {
                    extensionId = globalExtId;
                    displayTitle = globalPage.SlotTitles.ElementAtOrDefault(index);
                    childPageId = globalChildId;
                    isShadow = true;
                }
            }
            else if (string.Equals(extensionId, "__disabled__", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(extensionId, "__empty__", StringComparison.OrdinalIgnoreCase))
            {
                // 显式屏蔽该槽位，不继承全局
                extensionId = null;
                displayTitle = null;
                childPageId = null;
                isShadow = false;
            }

            var command = string.IsNullOrWhiteSpace(extensionId)
                ? null
                : ResolveRadialCommand(extensionId, allCommands, displayTitle);
            
            result.Add(new RadialMenuRuntimeItem(command, childPageId ?? string.Empty, isShadow));
        }

        return result;
    }

    public static CommandItem CreateFileShortcutCommand(string path, string? extensionId = null, string? displayTitle = null)
    {
        var fullPath = Path.GetFullPath(path);
        var isFolder = Directory.Exists(fullPath);
        var exists = isFolder || File.Exists(fullPath);
        var title = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(title))
        {
            title = fullPath;
        }

        var effectiveTitle = !string.IsNullOrWhiteSpace(displayTitle) ? displayTitle.Trim() : title;
        var effExtensionId = !string.IsNullOrWhiteSpace(extensionId) ? extensionId : $"{ExtensionIdPrefixes.SearchResult}{fullPath}";

        return new CommandItem(
            glyph: isFolder ? "夹" : "文",
            title: effectiveTitle,
            subtitle: exists ? Path.GetDirectoryName(fullPath) ?? fullPath : "文件不存在",
            category: isFolder ? "文件夹" : "文件",
            accentHex: isFolder ? "#FF3B82F6" : "#FF4B5563",
            openTarget: fullPath,
            keywords: [fullPath, effectiveTitle],
            source: CommandSource.File,
            extensionId: effExtensionId,
            resultKind: isFolder ? ResultItemKind.Folder : ResultItemKind.File,
            resultProviderTitle: "文件",
            iconSourceOverride: NativeFileIconService.GetIcon(fullPath, isFolder));
    }

    public const string QuickNotePrefix = "quicknote:";

    public static bool IsQuickNoteCommand(CommandItem? command)
    {
        if (command == null) return false;
        return command.ExtensionId.StartsWith(QuickNotePrefix, StringComparison.OrdinalIgnoreCase) ||
               (string.Equals(command.Category, "便签", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(command.OpenTarget) && File.Exists(command.OpenTarget));
    }

    public static CommandItem CreateQuickNoteCommand(string path, string? extensionId = null, string? displayTitle = null)
    {
        var fullPath = Path.GetFullPath(path);
        string text = string.Empty;
        if (File.Exists(fullPath))
        {
            try
            {
                text = File.ReadAllText(fullPath, System.Text.Encoding.UTF8);
            }
            catch
            {
                // Ignore
            }
        }

        var effectiveTitle = displayTitle;
        if (string.IsNullOrWhiteSpace(effectiveTitle))
        {
            var firstLine = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (firstLine.Length > 0 && !string.IsNullOrWhiteSpace(firstLine[0]))
            {
                effectiveTitle = firstLine[0].Trim();
                if (effectiveTitle.Length > 16) effectiveTitle = effectiveTitle[..16] + "...";
            }
            else
            {
                effectiveTitle = "便签 " + DateTime.Now.ToString("MM-dd HH:mm");
            }
        }

        var effExtensionId = !string.IsNullOrWhiteSpace(extensionId) ? extensionId : $"{QuickNotePrefix}{fullPath}";
        return new CommandItem(
            glyph: "文",
            title: effectiveTitle,
            subtitle: "点击打开便签编辑窗口",
            category: "便签",
            accentHex: "#FF10B981",
            openTarget: fullPath,
            keywords: [effectiveTitle, "便签", "文本", "note"],
            source: CommandSource.Local,
            extensionId: effExtensionId,
            iconReference: "mdi:note-text");
    }

    public static void OpenQuickNoteEditor(CommandItem command, Window? owner = null, Action<string, string>? onSaved = null)
    {
        var targetFile = command.OpenTarget;
        if (string.IsNullOrWhiteSpace(targetFile) && command.ExtensionId.StartsWith(QuickNotePrefix, StringComparison.OrdinalIgnoreCase))
        {
            targetFile = command.ExtensionId[QuickNotePrefix.Length..];
        }

        if (string.IsNullOrWhiteSpace(targetFile))
        {
            return;
        }

        PastedTextEditorWindow.Open(targetFile, command.Title, owner, onSaved);
    }

    public CommandItem? ResolveSlotCommand(string? extensionId, IReadOnlyList<CommandItem>? allCommands = null, string? displayTitle = null)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            return null;
        }

        allCommands ??= GetAllCommands();
        var command = allCommands.FirstOrDefault(cmd => cmd.ExtensionId.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (command != null)
        {
            return command;
        }

        const string simulatedKeyPrefix = ExtensionIdPrefixes.SimulatedKey;
        if (extensionId.StartsWith(simulatedKeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var shortcut = extensionId[simulatedKeyPrefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(shortcut))
            {
                return null;
            }

            var effectiveTitle = string.IsNullOrWhiteSpace(displayTitle) ? shortcut : displayTitle.Trim();
            return new CommandItem(
                glyph: "键",
                title: effectiveTitle,
                subtitle: "向前台程序发送这个按键",
                category: "模拟按键",
                accentHex: "#FF2563EB",
                openTarget: null,
                keywords: [shortcut, "模拟按键", "快捷键"],
                source: CommandSource.Local,
                extensionId: extensionId,
                iconReference: "mdi:shortcut");
        }

        if (extensionId.StartsWith(QuickNotePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var path = extensionId[QuickNotePrefix.Length..];
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            return CreateQuickNoteCommand(path, extensionId, displayTitle);
        }

        const string filePrefix = ExtensionIdPrefixes.SearchResult;
        if (extensionId.StartsWith(filePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var path = extensionId[filePrefix.Length..];
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            return CreateFileShortcutCommand(path, extensionId, displayTitle);
        }

        if (File.Exists(extensionId) || Directory.Exists(extensionId))
        {
            if (File.Exists(extensionId) && extensionId.StartsWith(HostAssets.PastedNotesPath, StringComparison.OrdinalIgnoreCase))
            {
                return CreateQuickNoteCommand(extensionId, $"{QuickNotePrefix}{Path.GetFullPath(extensionId)}", displayTitle);
            }
            return CreateFileShortcutCommand(extensionId, $"{ExtensionIdPrefixes.SearchResult}{Path.GetFullPath(extensionId)}", displayTitle);
        }

        return null;
    }

    private CommandItem? ResolveRadialCommand(string extensionId, IReadOnlyList<CommandItem> allCommands, string? displayTitle = null)
    {
        return ResolveSlotCommand(extensionId, allCommands, displayTitle);
    }

    private async Task<bool> TryExecuteSimulatedKeystrokeAsync(CommandItem runnable)
    {
        const string simulatedKeyPrefix = ExtensionIdPrefixes.SimulatedKey;
        if (!runnable.ExtensionId.StartsWith(simulatedKeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var shortcut = runnable.ExtensionId[simulatedKeyPrefix.Length..].Trim();
        if (!TryParseSimulatedShortcut(shortcut, out var modifierKeys, out var key))
        {
            HostAssets.AppendLog($"Simulated keystroke parse failed: {shortcut}");
            LastRunMessage = $"模拟按键无效：{shortcut}";
            return true;
        }

        try
        {
            // 模拟按键必须发给“用户此刻的目标窗口”：
            // 1. 若启动器搜索主窗口当前可见，先收起并等待窗口切换完成，避免组合键打进启动器自身搜索框
            if (IsVisible)
            {
                HideToTray();
                await Task.Delay(150);
            }
            else
            {
                // 2. 若从燕环轮盘、快捷面板或手势隐藏后触发，给予目标前台窗口（如 Blender、VSCode 等）
                // 充足的焦点切换与事件循环就绪缓冲，防止在 WM_ACTIVATE / WM_SETFOCUS 过渡期丢失修饰键
                await Task.Delay(80);
            }

            var (sent, inputCount, lastError) = await SendSimulatedKeystrokeAsync(modifierKeys, key);
            HostAssets.AppendLog($"Simulated keystroke SendInput: shortcut={shortcut}, sent={sent}/{inputCount}, inputSize={Marshal.SizeOf<INPUT>()}, lastError={lastError}.");
            if (sent != inputCount)
            {
                throw new Win32Exception(lastError == 0 ? Marshal.GetLastWin32Error() : lastError, "SendInput 未完整发送按键。");
            }

            RecordCommandUsage(runnable);
            HostAssets.AppendRecent(runnable.Title);
            HostAssets.AppendLog($"Executed simulated keystroke: {shortcut}");
            LastRunMessage = $"已模拟按键：{shortcut}";
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Simulated keystroke failed: {shortcut} -> {ex.Message}");
            LastRunMessage = $"模拟按键失败：{shortcut}，{ex.Message}";
        }

        return true;
    }

    private static bool TryParseSimulatedShortcut(string shortcut, out List<ushort> modifierKeys, out Key key)
    {
        modifierKeys = new List<ushort>(4);
        key = Key.None;
        if (string.IsNullOrWhiteSpace(shortcut) || IsDoubleTapShortcut(shortcut))
        {
            return false;
        }

        var segments = shortcut
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            var lower = segment.ToLowerInvariant();

            ushort modVk = lower switch
            {
                "ctrl" or "control" or "lctrl" or "leftctrl" => VkLControl,
                "rctrl" or "rightctrl" => VkRControl,
                "alt" or "menu" or "lalt" or "leftalt" => VkLMenu,
                "ralt" or "rightalt" => VkRMenu,
                "shift" or "lshift" or "leftshift" => VkLShift,
                "rshift" or "rightshift" => VkRShift,
                "win" or "windows" or "lwin" or "leftwin" => VkLWin,
                "rwin" or "rightwin" => VkRWin,
                _ => 0
            };

            if (modVk != 0)
            {
                if (!modifierKeys.Contains(modVk))
                {
                    modifierKeys.Add(modVk);
                }
                continue;
            }

            if (key != Key.None)
            {
                // 已经指定过一个主按键，不支持多个普通主按键组合
                return false;
            }

            try
            {
                key = lower switch
                {
                    "space" => Key.Space,
                    "enter" or "return" => Key.Enter,
                    "tab" => Key.Tab,
                    "esc" or "escape" => Key.Escape,
                    "backspace" or "back" => Key.Back,
                    "delete" or "del" => Key.Delete,
                    "insert" or "ins" => Key.Insert,
                    "home" => Key.Home,
                    "end" => Key.End,
                    "pagedown" or "pgdn" => Key.Next,
                    "pageup" or "pgup" => Key.Prior,
                    "capslock" => Key.Capital,
                    "up" => Key.Up,
                    "down" => Key.Down,
                    "left" => Key.Left,
                    "right" => Key.Right,
                    "printscreen" or "prtsc" or "snapshot" => Key.PrintScreen,
                    "scrolllock" => Key.Scroll,
                    "pause" => Key.Pause,
                    "~" => Key.OemTilde,
                    "-" => Key.OemMinus,
                    "=" => Key.OemPlus,
                    "[" => Key.OemOpenBrackets,
                    "]" => Key.Oem6,
                    "\\" => Key.Oem5,
                    ";" => Key.Oem1,
                    "'" => Key.Oem7,
                    "," => Key.OemComma,
                    "." => Key.OemPeriod,
                    "/" => Key.OemQuestion,
                    _ => (Key)new KeyConverter().ConvertFromInvariantString(segment)!
                };
            }
            catch
            {
                return false;
            }
        }

        return modifierKeys.Count > 0 || key != Key.None;
    }

    private static async Task<(uint Sent, int TotalInputs, int LastError)> SendSimulatedKeystrokeAsync(IReadOnlyList<ushort> modKeys, Key key)
    {
        uint totalSent = 0;
        var totalInputs = 0;
        var lastError = 0;

        void SendBatch(params INPUT[] batch)
        {
            if (batch.Length == 0)
            {
                return;
            }

            totalInputs += batch.Length;
            var sent = SendInput((uint)batch.Length, batch, Marshal.SizeOf<INPUT>());
            if (sent < batch.Length)
            {
                lastError = Marshal.GetLastWin32Error();
            }
            totalSent += sent;
        }

        if (key != Key.None)
        {
            var mainVk = (ushort)KeyInterop.VirtualKeyFromKey(key);

            // 1. 如果有修饰键，先按顺序按下所有修饰键
            if (modKeys.Count > 0)
            {
                var modDown = modKeys.Select(vk => CreateKeyInput(vk, keyUp: false)).ToArray();
                SendBatch(modDown);
                // 给前台目标程序（如 Blender、Photoshop、VSCode 等）消息循环充分的时间更新修饰键状态缓存
                await Task.Delay(30);
            }

            // 2. 按下主按键
            SendBatch(CreateKeyInput(mainVk, keyUp: false));

            // 3. 保持主按键处于按压状态（行程驻留），确保事件循环能够检测到主键按下时的修饰键状态
            await Task.Delay(30);

            // 4. 释放主按键
            SendBatch(CreateKeyInput(mainVk, keyUp: true));

            // 5. 如果有修饰键，逆序释放所有修饰键
            if (modKeys.Count > 0)
            {
                await Task.Delay(20);
                var modUp = modKeys.Reverse().Select(vk => CreateKeyInput(vk, keyUp: true)).ToArray();
                SendBatch(modUp);
            }
        }
        else
        {
            // 纯修饰键模拟（如单独模拟 Win 或 Shift）
            if (modKeys.Count > 0)
            {
                var modDown = modKeys.Select(vk => CreateKeyInput(vk, keyUp: false)).ToArray();
                SendBatch(modDown);
                await Task.Delay(35);
                var modUp = modKeys.Reverse().Select(vk => CreateKeyInput(vk, keyUp: true)).ToArray();
                SendBatch(modUp);
            }
        }

        return (totalSent, totalInputs, lastError);
    }

    private static INPUT CreateKeyInput(ushort virtualKey, bool keyUp)
    {
        var scanCode = (ushort)MapVirtualKey(virtualKey, MapvkVkToVsc);
        var flags = keyUp ? KeyeventfKeyup : 0u;

        if (IsExtendedKey(virtualKey))
        {
            flags |= KeyeventfExtendedkey;
        }

        return new INPUT
        {
            type = InputKeyboard,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = virtualKey,
                    wScan = scanCode,
                    dwFlags = flags,
                    dwExtraInfo = InputHookService.SyntheticInputMarker
                }
            }
        };
    }

    private static bool IsExtendedKey(ushort vk)
    {
        return vk switch
        {
            VkRControl or VkRMenu => true,
            VkLWin or VkRWin => true,
            0x21 or 0x22 => true, // VK_PRIOR (PageUp), VK_NEXT (PageDown)
            0x23 or 0x24 => true, // VK_END, VK_HOME
            0x25 or 0x26 or 0x27 or 0x28 => true, // VK_LEFT, VK_UP, VK_RIGHT, VK_DOWN
            0x2D or 0x2E => true, // VK_INSERT, VK_DELETE
            0x5D => true,         // VK_APPS
            0x6F => true,         // VK_DIVIDE
            0x2C => true,         // VK_SNAPSHOT (PrintScreen)
            0x90 => true,         // VK_NUMLOCK
            _ => false
        };
    }

    public IReadOnlyList<RadialMenuPageSettings> GetRadialMenuPages() =>
        AppSettingsStore.Load().RadialMenu?.Pages ?? [];

    public IReadOnlyList<CommandItem> GetRadialMenuCommandCandidates(string? keyword)
    {
        keyword = (keyword ?? string.Empty).Trim();
        var candidates = GetAllCommands()
            .Where(static command => command.Source is CommandSource.LocalExtension or CommandSource.WebSearch or CommandSource.Application or CommandSource.Local)
            .Where(command =>
                string.IsNullOrWhiteSpace(keyword) ||
                command.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                command.ExtensionId.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                command.Subtitle.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                command.Category.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(command.OpenTarget) && command.OpenTarget.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(GetLocalExtensionModificationUtc)
            .ThenBy(GetLocalExtensionDisplayOrder)
            .ThenBy(static command => command.Title, StringComparer.OrdinalIgnoreCase)
            .Take(string.IsNullOrWhiteSpace(keyword) ? 60 : 40)
            .ToList();

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var fileResults = EverythingSearchService.Search(keyword, 20);
            if (fileResults.Success)
            {
                foreach (var result in fileResults.Results)
                {
                    var command = BuildRadialFileCommand(result);
                    if (candidates.Any(existing => existing.ExtensionId.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    candidates.Add(command);
                }
            }
        }

        return candidates;
    }

    private static CommandItem BuildRadialFileCommand(EverythingSearchResult result)
    {
        var subtitle = string.IsNullOrWhiteSpace(result.SizeText)
            ? result.DirectoryPath
            : $"{result.DirectoryPath}   ·   {result.SizeText}";
        return new CommandItem(
            glyph: result.IsFolder ? "夹" : "文",
            title: result.Name,
            subtitle: subtitle,
            category: result.IsFolder ? "文件夹" : "文件",
            accentHex: result.IsFolder ? "#FF3B82F6" : "#FF4B5563",
            openTarget: result.FullPath,
            keywords: [result.FullPath, result.DirectoryPath, result.Name],
            source: CommandSource.File,
            extensionId: $"{ExtensionIdPrefixes.SearchResult}{result.FullPath}",
            resultKind: result.IsFolder ? ResultItemKind.Folder : ResultItemKind.File,
            resultProviderTitle: "Everything 文件",
            iconSourceOverride: NativeFileIconService.GetIcon(result.FullPath, result.IsFolder));
    }

    public bool AreListenerServicesPaused => _listenerServicesPaused;

    private int _yarnSelectPrewarmQueued;

    private void QueueYarnSelectConfiguredPrewarm()
    {
        if (!YarnSelectService.IsRunning || Interlocked.Exchange(ref _yarnSelectPrewarmQueued, 1) != 0)
        {
            return;
        }

        // Only compile configured C# mini-apps. Do not launch them or touch the clipboard.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                var settings = AppSettingsStore.Load().YarnSelect;
                if (settings?.Enabled != true)
                {
                    return;
                }

                var extensionIds = (settings.Rules ?? [])
                    .Where(static rule => rule.Enabled &&
                        string.Equals(rule.ActionType, YarnSelectActionTypes.RunExtension, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(rule.ExtensionId))
                    .Select(static rule => rule.ExtensionId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(4)
                    .ToArray();
                if (extensionIds.Length == 0)
                {
                    return;
                }

                var commands = await Dispatcher.InvokeAsync(() => _allCommands
                    .Where(command => extensionIds.Contains(command.ExtensionId, StringComparer.OrdinalIgnoreCase))
                    .Select(ResolveRunnableCommand)
                    .Where(IsCSharpRuntime)
                    .ToArray());

                foreach (var command in commands)
                {
                    var stopwatch = Stopwatch.StartNew();
                    var result = await ScriptExtensionRunner.PreparePortableAssetsAsync(command).ConfigureAwait(false);
                    HostAssets.AppendLog($"YarnSelect prewarm: id={command.ExtensionId}, success={result.Success}, elapsedMs={stopwatch.ElapsedMilliseconds}, error={result.Error}");
                }
            }
            catch (Exception ex)
            {
                HostAssets.AppendLog($"YarnSelect prewarm failed: {ex.Message}");
            }
        });
    }

    private void HandleYarnSelectAction(YarnSelectActionRequest request)
    {
        var text = (request.Text ?? string.Empty).Trim();
        if (string.Equals(request.ActionType, YarnSelectActionTypes.Search, StringComparison.OrdinalIgnoreCase))
        {
            ShowPanel();
            SelectedSearchScope = SearchScopes.FirstOrDefault(static scope => scope.Key == SearchScopeAll) ?? SelectedSearchScope;
            SearchBox.Text = text;
            SearchBox.CaretIndex = SearchBox.Text.Length;
            SearchBox.Focus();
            LastRunMessage = string.IsNullOrWhiteSpace(text) ? "燕选搜索：空输入" : $"燕选搜索：{text}";
            return;
        }

        if (string.Equals(request.ActionType, YarnSelectActionTypes.Run, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                LastRunMessage = "燕选运行：空输入，已忽略。";
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = text,
                    UseShellExecute = true
                });
                LastRunMessage = $"燕选运行：{text}";
            }
            catch (Exception ex)
            {
                LastRunMessage = $"燕选运行失败：{FormatExceptionMessage(ex)}";
                HostAssets.AppendLog($"YarnSelect run failed: target={text}, error={ex.Message}");
            }
            return;
        }

        if (string.Equals(request.ActionType, YarnSelectActionTypes.RunExtension, StringComparison.OrdinalIgnoreCase))
        {
            var command = _allCommands.FirstOrDefault(item =>
                item.ExtensionId.Equals(request.ExtensionId ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            if (command == null)
            {
                LastRunMessage = $"燕选运行小程序失败：没有找到扩展 {request.ExtensionId}";
                return;
            }

            LastRunMessage = $"燕选正在启动小程序：{command.Title}";
            _ = ExecuteCommandAsync(ResolveRunnableCommand(command), text, "yarnselect");
        }
    }

    public void PauseListenerServices()
    {
        // Listeners are owned in-process by Yanzi.exe.
        _listenerServicesPaused = true;
        StopMousePanelService();
        KeyboardDoubleTapService.Stop();
        YanyuTriggerService.Stop();
        YarnSelectService.Stop();
        MouseGestureService.Stop();
        _windowBoundExtensionsService.Stop();
        _windowSnapAssistService.Stop();
        UnregisterLauncherHotkey();
        UnregisterYanmHotkey();
        UnregisterWindowSnapAssistHotkey();
        UnregisterExtensionHotkeys();
        SyncStatus = "已暂停快捷键、小程序快捷键、燕选和鼠标面板监听。";
    }

    public void ResumeListenerServices()
    {
        // Listeners are owned in-process by Yanzi.exe.
        _listenerServicesPaused = false;
        InputHookService.ReloadSettings();
        StartMousePanelService();
        StartKeyboardTriggerService();
        YanyuTriggerService.Start(HandleYanyuRuleTriggered);
        YarnSelectService.Start(HandleYarnSelectAction);
        QueueYarnSelectConfiguredPrewarm();
        StartMouseGestureService();
        RefreshYanyuRules();
        _windowBoundExtensionsService.Start(_appSettings.WindowBindings);
        _windowSnapAssistService.Start();
        RefreshLauncherHotkeyRegistration();
        RefreshYanmHotkeyRegistration();
        RefreshRadialHotkeyRegistration();
        RefreshWindowSnapAssistHotkeyRegistration();
        RefreshExtensionHotkeys();
        SyncStatus = "已恢复快捷键、小程序快捷键、燕选和鼠标面板监听。";
    }

    /// <summary>启动全局鼠标手势服务并扫描所有扩展中的 MouseGesture 注册到服务里。</summary>
    public void StartMouseGestureService()
    {
        if (!MouseGestureService.IsRunning)
        {
            MouseGestureService.Start((level, msg) => HostAssets.AppendLog(msg));
        }
        var count = MouseGestureService.ReloadFromCatalog(HandleMouseGestureExecute);
        HostAssets.AppendLog($"MouseGesture: catalog reloaded, registrations={count}.");
    }

    /// <summary>扩展保存后调用，重新扫描注册表。</summary>
    public void ReloadMouseGestureRegistrations()
    {
        if (!MouseGestureService.IsRunning) return;
        var count = MouseGestureService.ReloadFromCatalog(HandleMouseGestureExecute);
        HostAssets.AppendLog($"MouseGesture: registrations refreshed -> {count}.");
    }

    private void HandleMouseGestureExecute(RegisteredGesture gesture)
    {
        // 钩子线程上回调，UI 线程执行扩展
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (gesture.ExtensionId != null && gesture.ExtensionId.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
            {
                var appPath = gesture.ExtensionId.Substring(4);
                LaunchOrActivateApp(appPath, gesture.ExtensionName);
                LastRunMessage = $"鼠标手势 {gesture.Sequence} 触发应用：{gesture.ExtensionName}";
                return;
            }

            var command = _allCommands.FirstOrDefault(c =>
                string.Equals(c.ExtensionId, gesture.ExtensionId, StringComparison.OrdinalIgnoreCase));
            if (command == null)
            {
                HostAssets.AppendLog($"MouseGesture: extension not found in commands, id={gesture.ExtensionId}.");
                LastRunMessage = $"鼠标手势：未找到扩展 {gesture.ExtensionName}";
                return;
            }
            ExecuteCommandExternally(command, explicitInput: null, launchSource: "mouse-gesture");
            LastRunMessage = $"鼠标手势 {gesture.Sequence} 触发：{command.Title}";
        }));
    }



    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "IsIconic")]
    private static extern bool AppIsIconic(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool AppShowWindow(IntPtr hWnd, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool AppSetForegroundWindow(IntPtr hWnd);

    private static void LaunchOrActivateApp(string appPath, string appName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(appPath) || !System.IO.File.Exists(appPath))
            {
                return;
            }

            var fileName = System.IO.Path.GetFileNameWithoutExtension(appPath);
            var processes = System.Diagnostics.Process.GetProcessesByName(fileName);
            var runningProc = processes.FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero);
            if (runningProc != null)
            {
                var hWnd = runningProc.MainWindowHandle;
                if (AppIsIconic(hWnd))
                {
                    AppShowWindow(hWnd, 9);
                }
                AppSetForegroundWindow(hWnd);
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = appPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"Failed to launch app gesture: {appPath}, err={ex.Message}");
        }
    }

    private void PinAutoHideButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        OnPropertyChanged(nameof(PinButtonBrush));
        OnPropertyChanged(nameof(PinButtonTooltip));
        LastRunMessage = _isPinned ? "已固定窗口，失去焦点不会自动关闭。" : "已取消固定，失去焦点将自动关闭。";
    }

    public void HideToTray()
    {
        if (OwnedWindows.OfType<Window>().Any(static w => w.IsVisible))
        {
            return;
        }

        SuspendSearchForHide();

        if (IsRadialPickerMode)
        {
            SetSearchScopePopupOpen(false);
            if (CapsGuidePopup != null) CapsGuidePopup.IsOpen = false;
            CloseFooterQuickMenu();
            Hide();
            return;
        }

        ShowInTaskbar = false;
        SetSearchScopePopupOpen(false);
        if (CapsGuidePopup != null) CapsGuidePopup.IsOpen = false;
        CloseFooterQuickMenu();
        Hide();
    }

    public void TogglePanelVisibility()
    {
        if (HostRuntimeProfile.IsRuntime) { SharedRuntimeHost.Current?.RequestShell("launcher.toggle"); return; }
        if (!IsVisible)
        {
            ShowPanel();
        }
        else if (IsActive && Win32Native.GetForegroundWindow() == new WindowInteropHelper(this).Handle)
        {
            HideToTray();
        }
        else
        {
            // If the warehouse is visible but covered, the hotkey must recover it.
            ShowPanel();
        }
    }

    private bool _isHookAdded;

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _source = (HwndSource?)PresentationSource.FromVisual(this);
        if (_source == null)
        {
            var helper = new WindowInteropHelper(this);
            if (helper.Handle != IntPtr.Zero)
            {
                _source = HwndSource.FromHwnd(helper.Handle);
            }
        }
        if (_source == null)
        {
            return;
        }

        _lastKnownWindowDpi = GetCurrentWindowDpi();
        if (!_isHookAdded)
        {
            _source.AddHook(WndProc);
            _isHookAdded = true;
        }
        if (!_listenerServicesPaused)
        {
            StartKeyboardTriggerService();
            YanyuTriggerService.Start(HandleYanyuRuleTriggered);
            YarnSelectService.Start(HandleYarnSelectAction);
            QueueYarnSelectConfiguredPrewarm();
            StartMouseGestureService();
            RefreshYanyuRules();
            RefreshLauncherHotkeyRegistration();
            RefreshYanmHotkeyRegistration();
            RefreshRadialHotkeyRegistration();
            RefreshWindowSnapAssistHotkeyRegistration();
            RefreshExtensionHotkeys();
            EnsureStandbyRadialMenu();
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (AllowClose && !_hostExitPrepared)
        {
            e.Cancel = true;
            if (!_hostExitPreparing)
                _ = Dispatcher.BeginInvoke(new Action(async () => await RequestGracefulShutdownAsync()));
            return;
        }
        if (AllowClose)
        {
            _extensionScheduler?.Stop();
            _extensionIdleTriggerService?.Stop();
            _searchDebounceTimer.Stop();
            _searchPipelineManager.Dispose();
            NetworkChange.NetworkAvailabilityChanged -= NetworkChange_NetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= NetworkChange_NetworkAddressChanged;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
            _cloudReconnectTimer.Stop();
            lock (_standbyPrewarmGate)
            {
                _standbyPrewarmTimer?.Dispose();
                _standbyPrewarmTimer = null;
            }

            if (_source != null)
            {
                UnregisterExtensionHotkeys();
                UnregisterLauncherHotkey();
                UnregisterYanmHotkey();
                UnregisterRadialHotkey();
                UnregisterWindowSnapAssistHotkey();
                InputHookService.Stop();
                KeyboardDoubleTapService.Stop();
                YanyuTriggerService.Stop();
                YarnSelectService.Stop();
                MouseGestureService.Stop();
                _windowBoundExtensionsService.Stop();
                _windowSnapAssistService.Stop();
                _mobileMessageBridgeCts?.Cancel();
                _desktopPresenceHeartbeatTimer.Stop();
                _mobileMessagePollTimer.Stop();
                _source.RemoveHook(WndProc);
            }

            try { _standbyRadialMenu?.Close(); } catch { }
            _standbyRadialMenu = null;
            try { _radialMenu?.Close(); } catch { }
            _radialMenu = null;

            return;
        }

        if (!AppSettingsStore.Load().CloseToTray)
        {
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(new Action(async () => await RequestGracefulShutdownAsync()));
            return;
        }

        e.Cancel = true;
        HideToTray();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            SetSearchScopePopupOpen(false);
            HideToTray();
        }
        else if (IsActive)
        {
            SetSearchScopePopupOpen(true);
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (IsLauncherShowGraceActive())
            return;

        // SearchScopePopup is a separate HWND. Losing focus to a native mini-app
        // must not detach the visible warehouse's tabs from its window.
        var foregroundWindow = Win32Native.GetForegroundWindow();
        var focusMovedWithinYanzi = foregroundWindow != IntPtr.Zero &&
            foregroundWindow != new WindowInteropHelper(this).Handle &&
            WindowSensorHelper.IsCurrentProcessWindow(foregroundWindow);
        // The tabs are a separate native Popup HWND. Keep them for focus transfers
        // inside Yanzi (clipboard, file picker), but do not let them float over
        // unrelated applications when the regular warehouse loses focus.
        // Preserve tabs on a pinned warehouse; their native HWND is no longer topmost.
        SetSearchScopePopupOpen(focusMovedWithinYanzi || _isPinned || IsAiChatMode);
        if (CapsGuidePopup != null)
        {
            CapsGuidePopup.IsOpen = false;
        }

        // AI chat remains visible while the clipboard popup takes focus.
        if (_isPinned || IsAiChatMode || !IsVisible || IsRadialPickerMode)
        {
            return;
        }

        if (IsAutoHideSuppressed())
        {
            return;
        }

        // Native-window mini-apps are not necessarily WPF OwnedWindows.
        // Preserve both the warehouse and its tabs on internal focus transfers.
        if (focusMovedWithinYanzi)
        {
            return;
        }

        if (OwnedWindows.OfType<Window>().Any(static window => window.IsVisible))
        {
            return;
        }

        if (_quickPanel?.IsVisible == true)
        {
            return;
        }

        if (_footerQuickMenu?.IsOpen == true || _activeAiChatMenu?.IsOpen == true || CommandList.ContextMenu?.IsOpen == true)
        {
            return;
        }

        HideToTray();
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        SetSearchScopePopupOpen(true);
        UpdateCapsGuidePopupPosition();
    }

    private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SetSearchScopePopupOpen(IsVisible && IsActive);
        if (!IsVisible)
        {
            if (CapsGuidePopup != null) CapsGuidePopup.IsOpen = false;
            CloseFooterQuickMenu();
        }
    }

    private void MainWindow_PositionChanged(object? sender, EventArgs e)
    {
        RepositionSearchScopePopup();
    }

    private void SetSearchScopePopupOpen(bool isOpen)
    {
        if (!IsInitialized)
        {
            return;
        }

        var shouldOpen = isOpen && IsVisible && WindowState != WindowState.Minimized;
        SearchScopePopup.IsOpen = shouldOpen;
        if (shouldOpen)
        {
            RepositionSearchScopePopup();
            // PopupRoot can be created after IsOpen, so normalize it at Loaded as well.
            Dispatcher.BeginInvoke(() =>
            {
                if (SearchScopePopup?.IsOpen == true) NormalizeSearchScopePopupZOrder();
            }, DispatcherPriority.Loaded);
        }
    }

    private void NormalizeSearchScopePopupZOrder()
    {
        if (SearchScopePopup?.IsOpen != true || SearchScopePopup.Child is null) return;
        var popupHandle = (PresentationSource.FromVisual(SearchScopePopup.Child) as HwndSource)?.Handle ?? IntPtr.Zero;
        if (popupHandle == IntPtr.Zero || popupHandle == new WindowInteropHelper(this).Handle) return;

        // PopupRoot defaults to a separate topmost HWND; keep it in the owner's normal band.
        Win32Native.SetWindowPos(popupHandle, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0,
            Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE);
    }

    private void RepositionSearchScopePopup()
    {
        if (!IsInitialized || SearchScopePopup?.IsOpen != true)
        {
            return;
        }

        // WPF Popup uses its own native window and can keep an old screen position
        // after DPI changes, DragMove, or hide/show. Nudging the offset forces a
        // placement recomputation without closing the popup.
        var offset = SearchScopePopup.HorizontalOffset;
        SearchScopePopup.HorizontalOffset = offset + 0.1;
        SearchScopePopup.HorizontalOffset = offset;
        NormalizeSearchScopePopupZOrder();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == HotKeyId)
        {
            TogglePanelVisibility();
            handled = true;
        }
        else if (msg == WmHotKey && wParam.ToInt32() == YanmHotKeyId)
        {
            _yanmOverlay?.ToggleFromShortcut();
            handled = true;
        }
        else if (msg == WmHotKey && wParam.ToInt32() == RadialHotKeyId)
        {
            if (IsRadialAllowedForForegroundProcess())
            {
                ShowRadialMenu();
            }

            handled = true;
        }
        else if (msg == WmHotKey && wParam.ToInt32() == WindowSnapAssistHotKeyId)
        {
            var settings = AppSettingsStore.Load();
            if (TryParseHotkey(settings.WindowSnapAssistHotkey, out var modifiers, out var key))
            {
                _windowSnapAssistService.BeginShortcutSelectionAtMouse(
                    modifiers,
                    KeyInterop.VirtualKeyFromKey(key));
            }
            else
            {
                TriggerWindowSnapAssist();
            }

            handled = true;
        }
        else if (msg == WmHotKey && _registeredExtensionHotkeys.TryGetValue(wParam.ToInt32(), out var command))
        {
            ExecuteCommandFromGlobalHotkey(command);
            handled = true;
        }
        else if (msg == WmDpiChanged)
        {
            HandleWindowDpiChanged(wParam, lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
    {
        _dpiRefreshRequested = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible)
            {
                RefreshWindowDpiIfNeeded(force: true);
            }
        }, DispatcherPriority.ApplicationIdle);
    }

    private void RefreshWindowDpiIfNeeded(bool force = false)
    {
        if (_source == null)
        {
            return;
        }

        var currentDpi = GetCurrentWindowDpi();
        if (currentDpi == 0)
        {
            return;
        }

        if (!force && currentDpi == _lastKnownWindowDpi)
        {
            return;
        }

        ApplyWindowDpiScale(currentDpi, suggestedRect: null);
    }

    private void HandleWindowDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        var newDpi = (uint)(wParam.ToInt32() & 0xFFFF);
        if (newDpi == 0)
        {
            newDpi = GetCurrentWindowDpi();
        }

        NativeRect? suggestedRect = null;
        if (lParam != IntPtr.Zero)
        {
            suggestedRect = Marshal.PtrToStructure<NativeRect>(lParam);
        }

        ApplyWindowDpiScale(newDpi, suggestedRect);
    }

    private void ApplyWindowDpiScale(uint newDpi, NativeRect? suggestedRect)
    {
        var previousDpi = _lastKnownWindowDpi == 0 ? newDpi : _lastKnownWindowDpi;
        _lastKnownWindowDpi = newDpi;
        _dpiRefreshRequested = false;

        if (suggestedRect is { } rect)
        {
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                var transform = source.CompositionTarget.TransformFromDevice;
                var topLeft = transform.Transform(new System.Windows.Point(rect.Left, rect.Top));
                var bottomRight = transform.Transform(new System.Windows.Point(rect.Right, rect.Bottom));
                Left = topLeft.X;
                Top = topLeft.Y;
                Width = Math.Max(MinWidth, bottomRight.X - topLeft.X);
                Height = Math.Max(MinHeight, bottomRight.Y - topLeft.Y);
            }
        }
        else if (previousDpi != 0 && previousDpi != newDpi)
        {
            var scaleRatio = previousDpi / (double)newDpi;
            Width = Math.Max(MinWidth, Width * scaleRatio);
            Height = Math.Max(MinHeight, Height * scaleRatio);
        }

        InvalidateMeasure();
        InvalidateArrange();
        InvalidateVisual();
        UpdateLayout();
        CommandList.Items.Refresh();
    }

    private uint GetCurrentWindowDpi()
    {
        var handle = new WindowInteropHelper(this).Handle;
        return ScreenHelper.GetDpiForWindow(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private void ExecuteCommandFromGlobalHotkey(CommandItem command)
    {
        var runnable = ResolveRunnableCommand(command);
        if (runnable.HasHostedView || string.Equals(runnable.HotkeyBehavior, "show-view", StringComparison.OrdinalIgnoreCase))
        {
            ShowPanel();
        }

        _ = ExecuteCommandAsync(runnable, string.Empty, "hotkey");
    }

    private void HandleKeyboardDoubleTap(string keyName)
    {
        var configuredShortcut = AppSettingsStore.Load().LauncherHotkey;
        var expectedShortcut = keyName switch
        {
            "Control" => "DoubleCtrl",
            "Alt" => "DoubleAlt",
            _ => string.Empty
        };

        if (!string.Equals(configuredShortcut, expectedShortcut, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        HostAssets.AppendLog($"Launcher keyboard double tap invoked: {keyName}.");
        TogglePanelVisibility();
    }

    private void StartKeyboardTriggerService()
    {
        KeyboardDoubleTapService.Start(
            HandleKeyboardDoubleTap,
            ShowYanmOverlayHold,
            HideYanmOverlayHold,
            ToggleYanmOverlayPinned);
    }

    private void ShowYanmOverlayHold()
    {
        var settings = _appSettings.Yanm ?? new YanmSettings();
        if (!settings.Enabled || !settings.TriggerWinHold)
        {
            return;
        }

        _yanmOverlay?.ShowTemporary();
    }

    private void HideYanmOverlayHold()
    {
        _yanmOverlay?.HideTemporary();
    }

    private void ToggleYanmOverlayPinned()
    {
        var settings = _appSettings.Yanm ?? new YanmSettings();
        if (!settings.Enabled || !settings.TriggerWinDoubleTap)
        {
            return;
        }

        _yanmOverlay?.TogglePinned();
    }

    private void RefreshExtensionHotkeys()
    {
        if (!HostRuntimeProfile.GlobalListenersEnabled) return;
        if (_source == null)
        {
            return;
        }

        UnregisterExtensionHotkeys();
        _nextExtensionHotkeyId = 0x5400;

        var extensionCommands = _localExtensionIndex.Values
                     .Where(command => IsExtensionEnabled(command.ExtensionId))
                     .Where(static x => !string.IsNullOrWhiteSpace(x.GlobalShortcut));

        var otherCommands = _allCommands
                     .Where(static x => x.Source != CommandSource.LocalExtension && !string.IsNullOrWhiteSpace(x.GlobalShortcut));

        var allHotkeys = extensionCommands
                     .Concat(otherCommands)
                     .DistinctBy(static x => x.ExtensionId)
                     .OrderBy(static x => x.Title, StringComparer.OrdinalIgnoreCase);

        foreach (var command in allHotkeys)
        {
            if (!TryParseHotkey(command.GlobalShortcut!, out var modifiers, out var key))
            {
                HostAssets.AppendLog($"Invalid global shortcut skipped: {command.Title} -> {command.GlobalShortcut}");
                continue;
            }

            if (key == Key.None || (modifiers == 0 && !HotkeyHelper.IsFunctionOrSpecialKey(key)))
            {
                HostAssets.AppendLog($"Unsupported extension shortcut skipped: {command.Title} -> {command.GlobalShortcut}");
                continue;
            }

            if (command.SupportsQueryArgument && !command.HasHostedView)
            {
                HostAssets.AppendLog($"Query shortcut skipped without hosted view: {command.Title} -> {command.GlobalShortcut}");
                continue;
            }

            var id = _nextExtensionHotkeyId++;
            var success = RegisterHotKey(
                _source.Handle,
                id,
                modifiers | ModNoRepeat,
                (uint)KeyInterop.VirtualKeyFromKey(key));
            if (!success)
            {
                HostAssets.AppendLog($"Failed to register global shortcut: {command.Title} -> {command.GlobalShortcut}");
                continue;
            }

            _registeredExtensionHotkeys[id] = command;
        }
    }

    private void UnregisterExtensionHotkeys()
    {
        if (_source == null)
        {
            _registeredExtensionHotkeys.Clear();
            return;
        }

        foreach (var hotkey in _registeredExtensionHotkeys.Keys.ToArray())
        {
            UnregisterHotKey(_source.Handle, hotkey);
        }

        _registeredExtensionHotkeys.Clear();
    }

    private static bool TryParseHotkey(string shortcut, out uint modifiers, out Key key)
    {
        modifiers = 0;
        key = Key.None;
        if (string.IsNullOrWhiteSpace(shortcut))
        {
            return false;
        }

        if (IsDoubleTapShortcut(shortcut))
        {
            return true;
        }

        var segments = shortcut
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        if (segments.Length == 1)
        {
            try
            {
                var singleKey = segments[0].ToLowerInvariant() switch
                {
                    "space" => Key.Space,
                    "enter" => Key.Enter,
                    "tab" => Key.Tab,
                    "esc" or "escape" => Key.Escape,
                    _ => (Key)new KeyConverter().ConvertFromInvariantString(segments[0])!
                };

                if (HotkeyHelper.IsFunctionOrSpecialKey(singleKey))
                {
                    key = singleKey;
                    modifiers = 0;
                    return true;
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            var isLast = index == segments.Length - 1;
            if (!isLast)
            {
                switch (segment.ToLowerInvariant())
                {
                    case "ctrl":
                    case "control":
                        modifiers |= ModControl;
                        continue;
                    case "alt":
                        modifiers |= ModAlt;
                        continue;
                    case "shift":
                        modifiers |= ModShift;
                        continue;
                    case "win":
                    case "windows":
                        modifiers |= ModWin;
                        continue;
                    default:
                        return false;
                }
            }

            try
            {
                key = segment.ToLowerInvariant() switch
                {
                    "space" => Key.Space,
                    "enter" => Key.Enter,
                    "tab" => Key.Tab,
                    "esc" or "escape" => Key.Escape,
                    _ => (Key)new KeyConverter().ConvertFromInvariantString(segment)!
                };
            }
            catch
            {
                return false;
            }
        }

        return modifiers != 0 && key != Key.None;
    }

    private static bool IsDoubleTapShortcut(string shortcut)
    {
        return string.Equals(shortcut, "DoubleCtrl", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortcut, "DoubleAlt", StringComparison.OrdinalIgnoreCase);
    }

    private bool RefreshLauncherHotkeyRegistration()
    {
        if (!HostRuntimeProfile.GlobalListenersEnabled) return true;
        if (_source == null)
        {
            return false;
        }

        UnregisterLauncherHotkey();
        var shortcut = AppSettingsStore.Load().LauncherHotkey;
        KeyboardDoubleTapService.ApplyConfiguredShortcut(shortcut);
        if (string.IsNullOrWhiteSpace(shortcut))
        {
            HostAssets.AppendLog("Launcher hotkey cleared.");
            return true;
        }

        if (IsDoubleTapShortcut(shortcut))
        {
            HostAssets.AppendLog($"Launcher hotkey registered as double tap: {shortcut}");
            return true;
        }

        if (!TryParseHotkey(shortcut, out var modifiers, out var key))
        {
            HostAssets.AppendLog($"Invalid launcher hotkey skipped: {shortcut}");
            return false;
        }

        var success = RegisterHotKey(
            _source.Handle,
            HotKeyId,
            modifiers | ModNoRepeat,
            (uint)KeyInterop.VirtualKeyFromKey(key));
        if (!success)
        {
            HostAssets.AppendLog($"Failed to register launcher hotkey: {shortcut}");
        }

        return success;
    }

    private bool RefreshYanmHotkeyRegistration()
    {
        if (!HostRuntimeProfile.GlobalListenersEnabled) return true;
        if (_source == null)
        {
            return false;
        }

        UnregisterYanmHotkey();
        var yanm = AppSettingsStore.Load().Yanm ?? new YanmSettings();
        if (!yanm.Enabled || !string.Equals(YanmActivationKeys.Normalize(yanm.ActivationKey), YanmActivationKeys.Custom, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!TryParseHotkey(yanm.CustomShortcut, out var modifiers, out var key))
        {
            HostAssets.AppendLog($"Invalid yanm hotkey skipped: {yanm.CustomShortcut}");
            return false;
        }

        var success = RegisterHotKey(
            _source.Handle,
            YanmHotKeyId,
            modifiers | ModNoRepeat,
            (uint)KeyInterop.VirtualKeyFromKey(key));
        if (!success)
        {
            HostAssets.AppendLog($"Failed to register yanm hotkey: {yanm.CustomShortcut}");
        }

        return success;
    }

    private bool RefreshRadialHotkeyRegistration()
    {
        if (!HostRuntimeProfile.GlobalListenersEnabled) return true;
        if (_source == null)
        {
            return false;
        }

        UnregisterRadialHotkey();
        var radial = AppSettingsStore.Load().RadialMenu ?? new RadialMenuSettings();
        if (!radial.Enabled || !string.Equals(RadialActivationKeys.Normalize(radial.ActivationKey), RadialActivationKeys.Custom, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!TryParseHotkey(radial.CustomShortcut, out var modifiers, out var key))
        {
            HostAssets.AppendLog($"Invalid radial hotkey skipped: {radial.CustomShortcut}");
            return false;
        }

        var success = RegisterHotKey(
            _source.Handle,
            RadialHotKeyId,
            modifiers | ModNoRepeat,
            (uint)KeyInterop.VirtualKeyFromKey(key));
        if (!success)
        {
            HostAssets.AppendLog($"Failed to register radial hotkey: {radial.CustomShortcut}");
        }

        return success;
    }

    private bool RefreshWindowSnapAssistHotkeyRegistration()
    {
        if (!HostRuntimeProfile.GlobalListenersEnabled) return true;
        if (_source == null)
        {
            return false;
        }

        UnregisterWindowSnapAssistHotkey();
        var settings = AppSettingsStore.Load();
        if (!settings.EnableWindowSnapAssist || string.IsNullOrWhiteSpace(settings.WindowSnapAssistHotkey))
        {
            return true;
        }

        if (!TryParseHotkey(settings.WindowSnapAssistHotkey, out var modifiers, out var key) ||
            IsDoubleTapShortcut(settings.WindowSnapAssistHotkey))
        {
            HostAssets.AppendLog($"Invalid window snap assist hotkey skipped: {settings.WindowSnapAssistHotkey}");
            return false;
        }

        var success = RegisterHotKey(
            _source.Handle,
            WindowSnapAssistHotKeyId,
            modifiers | ModNoRepeat,
            (uint)KeyInterop.VirtualKeyFromKey(key));
        if (!success)
        {
            HostAssets.AppendLog($"Failed to register window snap assist hotkey: {settings.WindowSnapAssistHotkey}");
        }

        return success;
    }

    private static bool IsRadialAllowedForForegroundProcess()
    {
        var radial = AppSettingsStore.Load().RadialMenu ?? new RadialMenuSettings();
        var processName = GetForegroundProcessName();
        var allowed = ProcessHelper.IsProcessAllowed(processName, radial.WhitelistedProcesses, radial.BlacklistedProcesses);
        if (!allowed)
        {
            HostAssets.AppendLog($"Radial hotkey blocked by process filter, process={processName}.");
        }

        return allowed;
    }

    private static string GetForegroundProcessName()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return string.Empty;
            }

            var className = new System.Text.StringBuilder(256);
            if (GetClassName(hwnd, className, className.Capacity) > 0)
            {
                var classStr = className.ToString();
                if (string.Equals(classStr, "Progman", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(classStr, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(classStr, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(classStr, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
                {
                    return "desktop";
                }
            }

            _ = GetWindowThreadProcessId(hwnd, out var processId);
            return ProcessHelper.GetProcessNameByPid(processId);
        }
        catch
        {
            return string.Empty;
        }
    }

    private void UnregisterLauncherHotkey()
    {
        if (_source == null)
        {
            return;
        }

        UnregisterHotKey(_source.Handle, HotKeyId);
    }

    private void UnregisterYanmHotkey()
    {
        if (_source == null)
        {
            return;
        }

        UnregisterHotKey(_source.Handle, YanmHotKeyId);
    }

    private void UnregisterRadialHotkey()
    {
        if (_source == null)
        {
            return;
        }

        UnregisterHotKey(_source.Handle, RadialHotKeyId);
    }

    private void UnregisterWindowSnapAssistHotkey()
    {
        if (_source == null)
        {
            return;
        }

        UnregisterHotKey(_source.Handle, WindowSnapAssistHotKeyId);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT mi;

        [FieldOffset(0)]
        public KEYBDINPUT ki;

        [FieldOffset(0)]
        public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    public IReadOnlyList<CommandItem> GetLocalExtensionsForSettings()
    {
        return _localExtensionIndex.Values
            .OrderByDescending(GetLocalExtensionModificationUtc)
            .ThenBy(GetLocalExtensionDisplayOrder)
            .ThenBy(static x => x.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<CommandItem> GetExtensionsForSettings()
    {
        return _localExtensionIndex.Values
            .OrderByDescending(GetLocalExtensionModificationUtc)
            .ThenBy(GetLocalExtensionDisplayOrder)
            .ThenBy(static x => x.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static x => x.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool IsExtensionEnabled(string extensionId) =>
        !_appSettings.DisabledExtensionIds.Contains(extensionId, StringComparer.OrdinalIgnoreCase);

    public bool TryResolveExtensionCommand(string extensionId, out CommandItem command)
    {
        var resolved = _allCommands.FirstOrDefault(item =>
            item.Source is CommandSource.LocalExtension or CommandSource.Cloud &&
            item.ExtensionId.Equals(extensionId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
            !item.IsProviderResult);
        if (resolved == null)
        {
            command = null!;
            return false;
        }

        if (!IsExtensionEnabled(resolved.ExtensionId))
        {
            command = null!;
            return false;
        }

        command = resolved;
        return true;
    }

    public void ExecuteExtensionFromWindowBinding(string extensionId)
    {
        if (_listenerServicesPaused)
        {
            return;
        }

        if (!TryResolveExtensionCommand(extensionId, out var command))
        {
            return;
        }

        MarkExtensionAsSeen(command);
        _ = ExecuteCommandAsync(ResolveRunnableCommand(command), explicitInput: null, launchSource: "window-binding");
        LastRunMessage = $"窗口绑定触发：{command.Title}";
    }

    public void SetExtensionEnabled(string extensionId, bool enabled)
    {
        var settings = AppSettingsStore.Load();
        settings.DisabledExtensionIds ??= [];
        settings.DisabledExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (!enabled)
        {
            settings.DisabledExtensionIds.Add(extensionId);
        }

        AppSettingsStore.Save(settings);
        _appSettings = settings;
        _windowBoundExtensionsService.Reload(_appSettings.WindowBindings);
        RefreshExtensionHotkeys();
        ApplyFilter(SearchBox.Text);
    }

    private void ReplaceLocalExtensions(IReadOnlyList<LocalExtensionCatalogEntry> entries, string? statusText)
    {
        ReplaceLocalExtensions(entries.Select(LocalExtensionCatalog.CreateCommand).ToList(), statusText);
    }

    private void ReplaceLocalExtensions(IReadOnlyList<CommandItem> commands, string? statusText)
    {
        _searchSortTimestampCache.Invalidate();
        SyncNewlyDiscoveredLocalExtensions(commands);

        // Refresh all cached launcher, wheel and quick-panel command entries in
        // one UI-thread pass. A live extension instance remains running; only
        // subsequent launches use the new manifest/source.
        _isReplacingLocalExtensions = true;
        try
        {
            _allCommands.RemoveAll(x => x.Source == CommandSource.LocalExtension);
            _localExtensionIndex.Clear();
            foreach (var command in commands.OrderByDescending(GetLocalExtensionModificationUtc)
            .ThenBy(GetLocalExtensionDisplayOrder).ThenBy(static x => x.Title, StringComparer.OrdinalIgnoreCase))
            {
                UpsertLocalExtensionCommand(command);
            }
        }
        finally
        {
            _isReplacingLocalExtensions = false;
        }

        RefreshExtensionSurfaces();
        StartMouseGestureService();
        ApplyFilter(SearchBox.Text);
        if (!string.IsNullOrWhiteSpace(statusText))
        {
            SyncStatus = statusText;
        }
        SyncLocalExtensionsToCloud();
        OnAiSettingsChanged();
        foreach (var window in System.Windows.Application.Current.Windows.OfType<SettingsWindow>())
            window.RefreshAiConfigFromExternal();
        _yanmOverlay?.ReloadSettings();
    }

    public IReadOnlyList<CommandItem> GetQuickPanelRecommendedCommands(ForegroundAppContext? context, IEnumerable<string> excludeExtensionIds, int maxCount = 8)
    {
        if (context == null || string.IsNullOrWhiteSpace(context.ProcessName))
        {
            return [];
        }

        var exclude = new HashSet<string>(excludeExtensionIds, StringComparer.OrdinalIgnoreCase);
        var aliases = BuildContextAliases(context.ProcessName, context.WindowTitle);

        return _allCommands
            .Where(static command => !IsInternalCommand(command))
            .Where(command => IsExtensionEnabled(command.ExtensionId))
            .Where(command => !exclude.Contains(command.ExtensionId))
            .Select(command => new
            {
                Command = command,
                Score = ScoreQuickPanelRecommendation(command, aliases, context.WindowTitle)
            })
            .Where(static item => item.Score > 0)
            .OrderByDescending(static item => item.Score)
            .ThenBy(item => item.Command.Title, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, maxCount))
            .Select(static item => item.Command)
            .ToList();
    }

    public Task<(bool ok, string message)> EditExtensionFromSettingsAsync(string extensionId, Window? owner = null)
    {
        try
        {
            if (!_localExtensionIndex.TryGetValue(extensionId, out var editable))
            {
                return Task.FromResult((false, "没有找到对应小程序。"));
            }

            var manifestJson = LocalExtensionCatalog.LoadManifestJson(editable.ExtensionId);
            var updated = ShowJsonExtensionEditorForOwner(manifestJson, isEditMode: true, owner);
            if (updated == null)
            {
                return Task.FromResult((false, string.Empty));
            }

            ReplaceEditedExtensionReferences(extensionId, updated.ExtensionId);
            LastRunMessage = $"已更新本地 JSON {BrandTerms.Current.MiniApp}：{updated.Title}";
            QueueBackgroundWebDavSync("extension-edit-settings");
            return Task.FromResult((true, $"已更新{BrandTerms.Current.MiniApp}：{updated.Title}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"编辑失败：{FormatExceptionMessage(ex)}"));
        }
    }

    public Task<(bool ok, string message)> EditExtensionFromQuickPanelAsync(string extensionId, Window? owner = null)
    {
        return EditExtensionFromSettingsAsync(extensionId, owner);
    }

    private void ReplaceEditedExtensionReferences(string oldExtensionId, string newExtensionId)
    {
        if (string.IsNullOrWhiteSpace(oldExtensionId) ||
            string.IsNullOrWhiteSpace(newExtensionId) ||
            string.Equals(oldExtensionId, newExtensionId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var settings = AppSettingsStore.Load();
        var changed = false;

        changed |= ReplaceExtensionId(settings.FavoriteExtensionIds, oldExtensionId, newExtensionId);
        changed |= ReplaceExtensionId(settings.GlobalFavoriteExtensionIds, oldExtensionId, newExtensionId);
        changed |= ReplaceExtensionId(settings.ContextFavoriteExtensionIds, oldExtensionId, newExtensionId);
        changed |= ReplaceExtensionId(settings.DisabledExtensionIds, oldExtensionId, newExtensionId);
        changed |= ReplaceExtensionId(settings.PinnedSearchScopeCommandIds, oldExtensionId, newExtensionId);
        changed |= ReplaceExtensionId(settings.RecentlyAddedExtensionIds, oldExtensionId, newExtensionId);
        changed |= ReplaceExtensionId(settings.UnreadNewExtensionIds, oldExtensionId, newExtensionId);
        changed |= ReplaceNullableExtensionId(settings.QuickPanelSlots, oldExtensionId, newExtensionId);

        foreach (var group in settings.QuickPanelGlobalGroups.Concat(settings.QuickPanelContextGroups))
        {
            changed |= ReplaceNullableExtensionId(group.Slots, oldExtensionId, newExtensionId);
            group.SlotItems ??= [];
            for (var index = 0; index < group.SlotItems.Count; index++)
            {
                var item = group.SlotItems[index];
                if (ReplaceExtensionInQuickPanelSlotItem(item, oldExtensionId, newExtensionId))
                {
                    changed = true;
                }
            }

            group.Slots = group.SlotItems
                .Take(12)
                .Select(static item => item != null && !item.IsFolder ? item.ExtensionId : null)
                .ToList();
        }

        if (settings.RadialMenu != null)
        {
            changed |= ReplaceNullableExtensionId(settings.RadialMenu.Slots, oldExtensionId, newExtensionId);
            foreach (var page in settings.RadialMenu.Pages)
            {
                changed |= ReplaceNullableExtensionId(page.Slots, oldExtensionId, newExtensionId);
            }
        }

        if (!changed)
        {
            return;
        }

        AppSettingsStore.Save(settings);
        _appSettings = settings;
        _windowBoundExtensionsService.Reload(_appSettings.WindowBindings);
        _quickPanel?.ReloadSlots();
        NotifyQuickPanelSettingsChanged("extension-edit-id-replace");
        HostAssets.AppendLog($"Extension edit references replaced: oldId={oldExtensionId}, newId={newExtensionId}.");
    }

    private static bool ReplaceExtensionId(List<string> values, string oldExtensionId, string newExtensionId)
    {
        var changed = false;
        for (var index = 0; index < values.Count; index++)
        {
            if (!values[index].Equals(oldExtensionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            values[index] = newExtensionId;
            changed = true;
        }

        return changed;
    }

    private static bool ReplaceNullableExtensionId(List<string?> values, string oldExtensionId, string newExtensionId)
    {
        var changed = false;
        for (var index = 0; index < values.Count; index++)
        {
            if (!string.Equals(values[index], oldExtensionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            values[index] = newExtensionId;
            changed = true;
        }

        return changed;
    }

    private static bool ReplaceExtensionInQuickPanelSlotItem(QuickPanelSlotItem? item, string oldExtensionId, string newExtensionId)
    {
        if (item == null)
        {
            return false;
        }

        if (!item.IsFolder)
        {
            if (!string.Equals(item.ExtensionId, oldExtensionId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            item.ExtensionId = newExtensionId;
            return true;
        }

        var changed = ReplaceExtensionId(item.FolderExtensionIds, oldExtensionId, newExtensionId);
        item.FolderSlotItems ??= [];
        foreach (var child in item.FolderSlotItems)
        {
            changed |= ReplaceExtensionInQuickPanelSlotItem(child, oldExtensionId, newExtensionId);
        }

        item.FolderExtensionIds = item.FolderSlotItems
            .Where(static slot => slot != null && !slot.IsFolder && !string.IsNullOrWhiteSpace(slot.ExtensionId))
            .Select(static slot => slot!.ExtensionId!)
            .ToList();

        return changed;
    }

    public Task<(bool ok, string message)> DeleteExtensionFromSettingsAsync(string extensionId, Window? owner = null)
    {
        try
        {
            if (!_localExtensionIndex.TryGetValue(extensionId, out var deletable))
            {
                return Task.FromResult((false, "没有找到对应小程序。"));
            }

            var confirm = System.Windows.MessageBox.Show(
                owner ?? this,
                $"确认删除“{deletable.Title}”吗？",
                "删除小程序",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                return Task.FromResult((false, string.Empty));
            }

            WebDavSyncService.MarkExtensionDeletedLocally(deletable.ExtensionId, deletable.DeclaredVersion);
            ExtensionRecycleBinService.MoveToRecycleBin(deletable.ExtensionId, deletable.ExtensionDirectoryPath);
            RemoveExtensionFromQuickPanelSettings(deletable.ExtensionId);
            RemoveLocalExtensionCommand(deletable.ExtensionId);
            ApplyFilter(SearchBox.Text);
            SelectedCommand = FilteredCommands.FirstOrDefault();
            CommandList.SelectedItem = SelectedCommand;

            LastRunMessage = $"已将{BrandTerms.Current.MiniApp}移入回收站：{deletable.Title}";
            SyncStatus = $"已将{BrandTerms.Current.MiniApp}移入回收站：{deletable.Title}";
            QueuePrivateExtensionRemovalFromAccount(deletable.ExtensionId);
            QueueBackgroundWebDavSync("extension-delete-settings");
            return Task.FromResult((true, $"已将{BrandTerms.Current.MiniApp}移入回收站：{deletable.Title}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"删除失败：{FormatExceptionMessage(ex)}"));
        }
    }

    public Task<(bool ok, string message)> DeleteExtensionFromSettingsSilentlyAsync(string extensionId)
    {
        try
        {
            if (!_localExtensionIndex.TryGetValue(extensionId, out var deletable))
            {
                return Task.FromResult((false, "没有找到对应小程序。"));
            }

            WebDavSyncService.MarkExtensionDeletedLocally(deletable.ExtensionId, deletable.DeclaredVersion);
            ExtensionRecycleBinService.MoveToRecycleBin(deletable.ExtensionId, deletable.ExtensionDirectoryPath);
            RemoveExtensionFromQuickPanelSettings(deletable.ExtensionId);
            RemoveLocalExtensionCommand(deletable.ExtensionId);
            QueuePrivateExtensionRemovalFromAccount(deletable.ExtensionId);
            return Task.FromResult((true, $"已将{BrandTerms.Current.MiniApp}移入回收站：{deletable.Title}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"删除失败：{FormatExceptionMessage(ex)}"));
        }
    }

    public void NotifyExtensionsBatchDeleted()
    {
        ApplyFilter(SearchBox.Text);
        SelectedCommand = FilteredCommands.FirstOrDefault();
        CommandList.SelectedItem = SelectedCommand;
        QueueBackgroundWebDavSync("extension-batch-delete-settings");
    }

    public Task<(bool ok, string message)> DeleteExtensionFromQuickPanelAsync(string extensionId, Window? owner = null)
    {
        return DeleteExtensionFromSettingsAsync(extensionId, owner);
    }

    private void RemoveExtensionFromQuickPanelSettings(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            return;
        }

        var settings = AppSettingsStore.Load();
        var changed = false;

        settings.GlobalFavoriteExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        settings.ContextFavoriteExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        settings.DisabledExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        settings.PinnedSearchScopeCommandIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));

        foreach (var group in settings.QuickPanelGlobalGroups.Concat(settings.QuickPanelContextGroups))
        {
            group.SlotItems ??= [];
            while (group.SlotItems.Count < 12)
            {
                group.SlotItems.Add(null);
            }

            for (var index = 0; index < group.SlotItems.Count; index++)
            {
                var item = group.SlotItems[index];
                if (!RemoveExtensionFromQuickPanelSlotItem(ref item, extensionId))
                {
                    continue;
                }

                group.SlotItems[index] = item;
                changed = true;
            }

            group.Slots = group.SlotItems
                .Take(12)
                .Select(static item => item != null && !item.IsFolder ? item.ExtensionId : null)
                .ToList();
        }

        if (!changed)
        {
            return;
        }

        AppSettingsStore.Save(settings);
        _appSettings = settings;
        _windowBoundExtensionsService.Reload(_appSettings.WindowBindings);
        _quickPanel?.ReloadSlots();
        NotifyQuickPanelSettingsChanged("extension-delete-cleanup");
    }

    private static bool RemoveExtensionFromQuickPanelSlotItem(ref QuickPanelSlotItem? item, string extensionId)
    {
        if (item == null)
        {
            return false;
        }

        if (!item.IsFolder)
        {
            if (!string.Equals(item.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            item = null;
            return true;
        }

        var changed = item.FolderExtensionIds.RemoveAll(id => id.Equals(extensionId, StringComparison.OrdinalIgnoreCase)) > 0;
        item.FolderSlotItems ??= [];
        for (var index = 0; index < item.FolderSlotItems.Count; index++)
        {
            var child = item.FolderSlotItems[index];
            if (RemoveExtensionFromQuickPanelSlotItem(ref child, extensionId))
            {
                item.FolderSlotItems[index] = child;
                changed = true;
            }
        }

        item.FolderExtensionIds = item.FolderSlotItems
            .Where(static slot => slot != null && !slot.IsFolder && !string.IsNullOrWhiteSpace(slot.ExtensionId))
            .Select(static slot => slot!.ExtensionId!)
            .ToList();
        if (!item.FolderSlotItems.Any(static slot => slot != null))
        {
            item = null;
        }

        return changed;
    }

    public IReadOnlyList<RecycledExtensionEntry> GetRecycleBinEntriesForSettings()
    {
        return ExtensionRecycleBinService.LoadEntries();
    }

    public Task<(bool ok, string message)> RestoreExtensionFromRecycleBinAsync(string itemId)
    {
        try
        {
            var restored = ExtensionRecycleBinService.RestoreFromRecycleBin(itemId);
            var command = LocalExtensionCatalog.LoadCommands()
                .FirstOrDefault(item => item.ExtensionId.Equals(restored.ExtensionId, StringComparison.OrdinalIgnoreCase));
            if (command == null)
            {
                throw new InvalidOperationException($"恢复后的{BrandTerms.Current.MiniApp}清单无效。");
            }

            WebDavSyncService.MarkExtensionRestoredLocally(command.ExtensionId, command.DeclaredVersion);
            UpsertLocalExtensionCommand(command);
            ApplyFilter(SearchBox.Text);
            SelectedCommand = _allCommands.FirstOrDefault(item =>
                item.ExtensionId.Equals(command.ExtensionId, StringComparison.OrdinalIgnoreCase));
            CommandList.SelectedItem = SelectedCommand;
            LastRunMessage = $"已从回收站恢复{BrandTerms.Current.MiniApp}：{command.Title}";
            SyncStatus = $"已恢复{BrandTerms.Current.MiniApp}：{command.Title}";
            QueuePrivateExtensionUpsertToAccount(command.ExtensionId, allowRestore: true);
            QueueBackgroundWebDavSync("extension-restore-settings");
            return Task.FromResult((true, $"已恢复{BrandTerms.Current.MiniApp}：{command.Title}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"恢复失败：{FormatExceptionMessage(ex)}"));
        }
    }

    public Task<(bool ok, string message)> PurgeExtensionFromRecycleBinAsync(string itemId)
    {
        try
        {
            var deleted = ExtensionRecycleBinService.DeletePermanently(itemId);
            WebDavSyncService.MarkExtensionPurgedLocally(deleted.ExtensionId, deleted.Version);
            RemoveLocalExtensionCommand(deleted.ExtensionId);
            ApplyFilter(SearchBox.Text);
            SelectedCommand = FilteredCommands.FirstOrDefault();
            CommandList.SelectedItem = SelectedCommand;
            LastRunMessage = $"已彻底删除小程序：{deleted.Title}";
            SyncStatus = $"已彻底删除小程序：{deleted.Title}";
            QueuePrivateExtensionRemovalFromAccount(deleted.ExtensionId);
            QueueBackgroundWebDavSync("extension-purge-settings");
            return Task.FromResult((true, $"已彻底删除小程序：{deleted.Title}，会同步到其他设备。"));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"彻底删除失败：{FormatExceptionMessage(ex)}"));
        }
    }

    private static Dictionary<string, string> ParseProtocolQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        var segments = query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            var pair = segment.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0]);
            var value = pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty;
            if (!string.IsNullOrWhiteSpace(key))
            {
                result[key] = value;
            }
        }

        return result;
    }

    private static string? GetProtocolValue(IReadOnlyDictionary<string, string> parameters, string key)
    {
        return parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

    public bool TryOpenExtensionDirectory(string extensionId, out string message)
    {
        message = string.Empty;
        if (!_localExtensionIndex.TryGetValue(extensionId, out var command) ||
            string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath) ||
            !Directory.Exists(command.ExtensionDirectoryPath))
        {
            message = "小程序目录不存在。";
            return false;
        }

        var directoryPath = command.ExtensionDirectoryPath!;
        Process.Start(new ProcessStartInfo
        {
            FileName = directoryPath,
            UseShellExecute = true
        });
        return true;
    }

    public bool TryCopyExtensionDirectoryPath(string extensionId, out string message)
    {
        message = string.Empty;
        if (!_localExtensionIndex.TryGetValue(extensionId, out var command) ||
            string.IsNullOrWhiteSpace(command.ExtensionDirectoryPath) ||
            !Directory.Exists(command.ExtensionDirectoryPath))
        {
            message = "小程序目录不存在。";
            return false;
        }

        try
        {
            ClipboardService.SetText(command.ExtensionDirectoryPath!);
            message = $"已复制路径：{command.ExtensionDirectoryPath}";
            return true;
        }
        catch (Exception ex)
        {
            message = $"复制路径失败：{FormatExceptionMessage(ex)}";
            return false;
        }
    }

    public Task<(bool ok, string message)> UpdateExtensionShortcutFromSettingsAsync(string extensionId, string? shortcut)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(shortcut) &&
                (!TryParseHotkey(shortcut, out _, out _) || IsDoubleTapShortcut(shortcut)))
            {
                return Task.FromResult((false, "快捷键格式无效。示例：Ctrl+Alt+T"));
            }

            var updated = LocalExtensionCatalog.SetGlobalShortcut(extensionId, shortcut);
            UpsertLocalExtensionCommand(updated);
            ApplyFilter(SearchBox.Text);
            QueuePrivateExtensionUpsertToAccount(updated.ExtensionId);
            QueueBackgroundWebDavSync("extension-shortcut-settings");

            var message = string.IsNullOrWhiteSpace(updated.GlobalShortcut)
                ? $"已清除快捷键：{updated.Title}"
                : $"已设置快捷键：{updated.Title} -> {updated.GlobalShortcut}";
            return Task.FromResult((true, message));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"设置快捷键失败：{FormatExceptionMessage(ex)}"));
        }
    }

    public Task<(bool ok, string message, CommandItem? updated)> UpdateExtensionStartupFromSettingsAsync(string extensionId, string? mode, string? schedule)
    {
        try
        {
            var updated = LocalExtensionCatalog.SetStartup(extensionId, mode, schedule);
            UpsertLocalExtensionCommand(updated);
            ApplyFilter(SearchBox.Text);
            QueueBackgroundWebDavSync("extension-startup-settings");

            // 通知调度服务更新
            NotifyScheduleChanged(extensionId, updated.Startup?.Schedule);

            var message = updated.Startup == null
                ? $"已关闭自动运行：{updated.Title}"
                : $"已更新自动运行：{updated.Title}";
            return Task.FromResult<(bool ok, string message, CommandItem? updated)>((true, message, updated));
        }
        catch (Exception ex)
        {
            return Task.FromResult<(bool ok, string message, CommandItem? updated)>((false, $"更新自动运行失败：{FormatExceptionMessage(ex)}", null));
        }
    }

    public Task<(bool ok, string message, CommandItem? updated)> UpdateExtensionMouseGestureFromSettingsAsync(
        string extensionId,
        LocalExtensionMouseGestureManifest? mouseGesture)
    {
        try
        {
            var updated = LocalExtensionCatalog.SetMouseGesture(extensionId, mouseGesture);
            UpsertLocalExtensionCommand(updated);
            ApplyFilter(SearchBox.Text);
            ReloadMouseGestureRegistrations();
            QueueBackgroundWebDavSync("extension-mouse-gesture-settings");

            var message = mouseGesture == null || string.IsNullOrWhiteSpace(mouseGesture.Sequence)
                ? $"已清除鼠标手势：{updated.Title}"
                : $"已绑定鼠标手势：{updated.Title} -> {mouseGesture.Sign ?? mouseGesture.Sequence}";
            return Task.FromResult<(bool ok, string message, CommandItem? updated)>((true, message, updated));
        }
        catch (Exception ex)
        {
            return Task.FromResult<(bool ok, string message, CommandItem? updated)>((false, $"更新鼠标手势失败：{FormatExceptionMessage(ex)}", null));
        }
    }

    private void OpenCommandActionsMenu(CommandActionsMenuOrigin origin = CommandActionsMenuOrigin.ResultsList)
    {
        _commandActionsMenuOrigin = origin;
        if (origin == CommandActionsMenuOrigin.ResultsList)
        {
            CommandList.Focus();
        }

        var selectedItem = CommandList.ItemContainerGenerator.ContainerFromItem(SelectedCommand) as FrameworkElement;
        var selectedCommand = SelectedCommand;
        if (selectedCommand?.Source == CommandSource.Capability)
        {
            OpenCapabilityContextMenu(selectedCommand, keyboardInvoked: true);
            return;
        }

        if (selectedCommand?.IsFileSystemResult == true)
        {
            ShowFileResultContextMenu(selectedItem, keyboardInvoked: true);
            return;
        }

        if (selectedCommand?.IsProviderResult == true)
        {
            ShowGenericResultContextMenu(selectedItem, keyboardInvoked: true);
            return;
        }

        if (!UpdateCommandContextMenuState() || CommandList.ContextMenu == null || !CommandList.ContextMenu.HasItems)
        {
            return;
        }

        if (selectedItem != null)
        {
            CommandList.ContextMenu.PlacementTarget = selectedItem;
            CommandList.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
        }
        else
        {
            CommandList.ContextMenu.PlacementTarget = CommandList;
            CommandList.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Center;
        }
        
        CommandList.ContextMenu.IsOpen = true;
    }

    public void OpenSettingsWindow(string? sectionKey = null)
    {
        if (System.Windows.Application.Current is App app)
        {
            app.OpenSettingsWindow(sectionKey);
            return;
        }

        var settingsWindow = new SettingsWindow(this);
        if (sectionKey != null) settingsWindow.NavigateTo(sectionKey);
        settingsWindow.Show();
    }

    private async Task CreateDesktopShortcutAsync()
    {
        var sourceCommand = SelectedCommand != null && !IsInternalCommand(SelectedCommand)
            ? SelectedCommand
            : _lastActionableCommand;
        if (sourceCommand == null)
        {
            SyncStatus = "没有可创建快捷方式的命令。";
            return;
        }

        var command = ResolveRunnableCommand(sourceCommand);
        if (string.IsNullOrWhiteSpace(command.OpenTarget) || IsInternalCommand(command))
        {
            SyncStatus = "当前命令不支持创建桌面快捷方式。";
            return;
        }

        try
        {
            var path = DesktopShortcutService.CreateShortcut(command.Title, command.OpenTarget);
            LastRunMessage = $"已创建桌面快捷方式：{path}";
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            SyncStatus = $"创建快捷方式失败：{FormatExceptionMessage(ex)}";
        }
    }

    private Task RenameSelectedExtensionAsync()
    {
        var sourceCommand = SelectedCommand != null && !IsInternalCommand(SelectedCommand)
            ? SelectedCommand
            : _lastActionableCommand;
        if (sourceCommand == null)
        {
            SyncStatus = $"没有可重命名的{BrandTerms.Current.MiniApp}。";
            return Task.CompletedTask;
        }

        var extension = ResolveRunnableCommand(sourceCommand);
        if (extension.Source != CommandSource.LocalExtension)
        {
            SyncStatus = $"当前选中项不是本地{BrandTerms.Current.MiniApp}，不能直接重命名。";
            return Task.CompletedTask;
        }

        var dialog = new SimpleTextInputWindow($"重命名{BrandTerms.Current.MiniApp}", $"输入新的{BrandTerms.Current.MiniApp}名称。", extension.Title)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true)
        {
            return Task.CompletedTask;
        }

        try
        {
            var renamed = LocalExtensionCatalog.RenameExtension(extension.ExtensionId, dialog.ValueText);
            UpsertLocalExtensionCommand(renamed);
            ApplyFilter(SearchBox.Text);
            SelectedCommand = _allCommands.FirstOrDefault(x => x.ExtensionId.Equals(renamed.ExtensionId, StringComparison.OrdinalIgnoreCase));
            CommandList.SelectedItem = SelectedCommand;
            LastRunMessage = $"已重命名{BrandTerms.Current.MiniApp}：{renamed.Title}";
            QueueBackgroundWebDavSync("extension-rename");
        }
        catch (Exception ex)
        {
            SyncStatus = $"重命名失败：{FormatExceptionMessage(ex)}";
        }

        return Task.CompletedTask;
    }

    private void AddToQuickPanelMenuItem_Click(object sender, RoutedEventArgs e)
    {
        AddCurrentCommandToQuickPanel();
    }

}

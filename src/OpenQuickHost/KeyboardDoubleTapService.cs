using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace OpenQuickHost;

public static class KeyboardDoubleTapService
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkShift = 0x10;
    private const int VkLControl = 0xA2;
    private const int VkRControl = 0xA3;
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;
    private const int VkLShift = 0xA0;
    private const int VkRShift = 0xA1;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const int VkCapsLock = 0x14;
    private const uint LlkhfInjected = 0x00000010;
    // Remapped keys have a marker, but remote-control software sends unmarked
    // injected modifiers. Only Ctrl/Alt is admitted for double-tap recognition.
    public const uint MappedModifierInputTag = 0x594B4D50; // 'YKMP'

    private const uint LlkhfExtended = 0x00000001;

    internal static int NormalizeModifierVk(int vk, uint flags, uint scanCode) => vk switch
    {
        VkControl => (flags & LlkhfExtended) != 0 ? VkRControl : VkLControl,
        VkMenu => (flags & LlkhfExtended) != 0 ? VkRMenu : VkLMenu,
        VkShift => scanCode == 0x36 ? VkRShift : VkLShift,
        _ => vk
    };

    internal static bool ShouldProcessDoubleTapKey(uint flags, nint extraInfo, int vkCode)
    {
        if ((flags & LlkhfInjected) == 0) return true;
        return vkCode is VkLControl or VkRControl or VkLMenu or VkRMenu;
    }

    private static void TrackIgnoredInjectedKey(int vkCode, int message)
    {
        bool down = message is WmKeyDown or WmSysKeyDown;
        bool up = message is WmKeyUp or WmSysKeyUp;
        if (!down && !up) return;
        // Do not accidentally count remote Ctrl+C or Ctrl+Shift as double Ctrl.
        switch (vkCode)
        {
            case VkLShift: _leftShiftDown = down; break;
            case VkRShift: _rightShiftDown = down; break;
            case VkLWin: _leftWinDown = down; break;
            case VkRWin: _rightWinDown = down; break;
        }
        if (down)
        {
            _sequenceDirty = true;
            _lastTapKind = ModifierTapKind.None;
            _lastTapTimestamp = 0;
            return;
        }

        // A startup-injected key (or a remote chord that already ended) must not
        // leave the sequence dirty, or the next clean double-Ctrl is discarded.
        if (!IsAnyModifierDown())
            ReleaseStaleSequenceDirty();
    }

    private static void ReleaseStaleSequenceDirty()
    {
        if (_sequenceDirty && _lastTapKind == ModifierTapKind.None)
            _sequenceDirty = false;
    }


    private static readonly LowLevelKeyboardProc Proc = HookCallback;
    private static IntPtr _hookId = IntPtr.Zero;
    private static Action<string>? _onDoubleTap;
    private static Action? _onWinHold;
    private static Action? _onWinRelease;
    private static Action? _onWinDoubleTap;
    private static ModifierTapKind _lastTapKind = ModifierTapKind.None;
    private static long _lastTapTimestamp;
    private static long _lastWinTapTimestamp;
    private static long _yanmTriggerDownTimestamp;
    private static bool _sequenceDirty;
    private static bool _leftCtrlDown;
    private static bool _rightCtrlDown;
    private static bool _leftAltDown;
    private static bool _rightAltDown;
    private static bool _leftShiftDown;
    private static bool _rightShiftDown;
    private static bool _leftWinDown;
    private static bool _rightWinDown;
    private static bool _doubleCtrlEnabled = true;
    private static bool _doubleAltEnabled = true;
    private static bool _suppressCurrentAltTap;
    private static bool _suppressCurrentCtrlTap;
    // The second Ctrl press fires immediately; its release must not start a new tap sequence.
    private static int _triggeredCtrlVk;
    private static bool _winOverlayActive;
    private static bool _winOverlayEnabled = true;
    private static bool _winHoldEnabled = true;
    private static bool _winDoubleTapEnabled = true;
    private static bool _hasReleasedWinForYanmHold;
    private static string _yanmActivationKey = YanmActivationKeys.Win;
    private static bool _capsLockDown;
    private static bool _capsLockUsedForLauncher;
    private static long _capsLockDownTimestamp;

    private static void SendSyntheticCapsLockToggle()
    {
        const uint keyEventKeyUp = 0x0002;
        keybd_event((byte)VkCapsLock, 0x45, 0, UIntPtr.Zero);
        keybd_event((byte)VkCapsLock, 0x45, keyEventKeyUp, UIntPtr.Zero);
    }

    private static bool IsLauncherWindowActive()
    {
        var mainWindow = MainWindow.Instance;
        if (mainWindow == null) return false;
        try
        {
            return mainWindow.Dispatcher.Invoke(() => mainWindow.IsVisible && mainWindow.IsActive && mainWindow.WindowState != WindowState.Minimized);
        }
        catch
        {
            return false;
        }
    }

    private static void DispatchLauncherCapsAction(MainWindow.LauncherCapsAction action, string key)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            MainWindow.Instance?.HandleCapsNavigation(action);
            MainWindow.Instance?.FlashGuideKey(key);
        });
    }

    private static void DispatchCapsGuideState(bool isCapsDown, string? activeKey)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            MainWindow.Instance?.SetCapsGuideState(isCapsDown, activeKey);
        });
    }

    public static bool IsRunning => _hookId != IntPtr.Zero;
    public static bool IsYanmTriggerHeld => _winOverlayActive;

    public static string GetKeyboardStateSummary()
    {
        var pressed = new List<string>();
        if (_leftCtrlDown) pressed.Add("左Ctrl");
        if (_rightCtrlDown) pressed.Add("右Ctrl");
        if (_leftAltDown) pressed.Add("左Alt");
        if (_rightAltDown) pressed.Add("右Alt");
        if (_leftShiftDown) pressed.Add("左Shift");
        if (_rightShiftDown) pressed.Add("右Shift");
        if (_leftWinDown) pressed.Add("左Win");
        if (_rightWinDown) pressed.Add("右Win");
        if (_winOverlayActive) pressed.Add("燕幕触发键");
        return $"键盘钩子={(IsRunning ? "运行" : "停止")}，按下={pressed.Count switch { 0 => "无", _ => string.Join("、", pressed) }}";
    }

    public static void Start(
        Action<string> onDoubleTap,
        Action? onWinHold = null,
        Action? onWinRelease = null,
        Action? onWinDoubleTap = null)
    {
        if (!HostRuntimeProfile.GlobalListenersEnabled) return;
        if (IsRunning)
        {
            HostAssets.AppendLog("Keyboard double tap: start skipped because hook is already running.");
            return;
        }

        _onDoubleTap = onDoubleTap;
        _onWinHold = onWinHold;
        _onWinRelease = onWinRelease;
        _onWinDoubleTap = onWinDoubleTap;
        _sequenceDirty = false;
        _lastTapKind = ModifierTapKind.None;
        _lastTapTimestamp = 0;
        _lastWinTapTimestamp = 0;
        ApplyConfiguredShortcut(AppSettingsStore.Load().LauncherHotkey);
        ApplyYanmSettings(AppSettingsStore.Load().Yanm);
        PrepareHookCallback();
        _hookId = SetHook(Proc);
        if (_hookId == IntPtr.Zero)
        {
            HostAssets.AppendLog($"Keyboard double tap: failed to install hook, lastError={Marshal.GetLastWin32Error()}.");
            return;
        }

        HostAssets.AppendLog($"Keyboard double tap: started. hook=0x{_hookId.ToInt64():X}, triggers=DoubleCtrl,DoubleAlt.");
    }

    public static void ApplyConfiguredShortcut(string? shortcut)
    {
        _doubleCtrlEnabled = string.Equals(shortcut, "DoubleCtrl", StringComparison.OrdinalIgnoreCase);
        _doubleAltEnabled = string.Equals(shortcut, "DoubleAlt", StringComparison.OrdinalIgnoreCase);
        _suppressCurrentAltTap = false;
        _suppressCurrentCtrlTap = false;
        _triggeredCtrlVk = 0;
    }

    public static void Stop()
    {
        if (!IsRunning)
        {
            return;
        }

        var unhooked = UnhookWindowsHookEx(_hookId);
        HostAssets.AppendLog($"Keyboard double tap: stopped. unhooked={unhooked}.");
        _hookId = IntPtr.Zero;
        _onDoubleTap = null;
        _onWinHold = null;
        _onWinRelease = null;
        _onWinDoubleTap = null;
        _lastTapKind = ModifierTapKind.None;
        _sequenceDirty = false;
        ResetKeyState();
    }

    public static void ApplyYanmSettings(YanmSettings? settings)
    {
        settings ??= new YanmSettings();
        var normalizedKey = YanmActivationKeys.Normalize(settings.ActivationKey);
        var supportsWinKeyboardTriggers = normalizedKey is YanmActivationKeys.Win or YanmActivationKeys.CapsLock or YanmActivationKeys.RightCtrl;
        _winOverlayEnabled = settings.Enabled && supportsWinKeyboardTriggers && (settings.TriggerWinHold || settings.TriggerWinDoubleTap);
        _winHoldEnabled = settings.Enabled && supportsWinKeyboardTriggers && settings.TriggerWinHold;
        _winDoubleTapEnabled = settings.Enabled && supportsWinKeyboardTriggers && settings.TriggerWinDoubleTap;
        _yanmActivationKey = YanmActivationKeys.Normalize(settings.ActivationKey);
        if (!_winOverlayEnabled)
        {
            _winOverlayActive = false;
        }
    }

    public static void ResetStuckKeyboardState()
    {
        ResetKeyState();
        _lastTapKind = ModifierTapKind.None;
        _lastTapTimestamp = 0;
        _lastWinTapTimestamp = 0;
        _sequenceDirty = false;

        ReleaseVirtualKey(VkLControl);
        ReleaseVirtualKey(VkRControl);
        ReleaseVirtualKey(VkLMenu);
        ReleaseVirtualKey(VkRMenu);
        ReleaseVirtualKey(VkLShift);
        ReleaseVirtualKey(VkRShift);
        ReleaseVirtualKey(VkLWin);
        ReleaseVirtualKey(VkRWin);
        ReleaseVirtualKey(VkCapsLock);
        CancelForegroundAltMenuMode();
        HostAssets.AppendLog("Keyboard state reset requested from tray: modifiers released and internal state cleared.");
    }

    private static void PrepareHookCallback()
    {
        var flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var name in new[]
        {
            nameof(HookCallback),
            nameof(HookCallbackCore),
            nameof(HandleKeyDown),
            nameof(HandleKeyUp),
            nameof(HandleControlKeyDown),
            nameof(ShouldSuppressCurrentCtrlTap),
            nameof(ShouldSuppressCurrentAltTap)
        })
        {
            var method = typeof(KeyboardDoubleTapService).GetMethod(name, flags);
            if (method != null)
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
    }

    private static IntPtr SetHook(LowLevelKeyboardProc proc)
    {
        using var currentProcess = Process.GetCurrentProcess();
        using var currentModule = currentProcess.MainModule!;
        var moduleHandle = GetModuleHandle(currentModule.ModuleName);
        var hook = SetWindowsHookEx(WhKeyboardLl, proc, moduleHandle, 0);
        if (hook != IntPtr.Zero)
        {
            return hook;
        }

        HostAssets.AppendLog($"Keyboard double tap: SetWindowsHookEx failed with module handle, module={currentModule.ModuleName}, lastError={Marshal.GetLastWin32Error()}; retrying with hMod=0.");
        return SetWindowsHookEx(WhKeyboardLl, proc, IntPtr.Zero, 0);
    }

    // 钩子回调由 user32 反向调用：异常逃出回调边界会直接进程 fail-fast，外层兜底后放行事件。
    private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            return HookCallbackCore(nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            HostAssets.AppendLog($"[KeyboardDoubleTap] HookCallback exception: {ex.Message}");
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }
    }

    private static IntPtr HookCallbackCore(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = wParam.ToInt32();
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var vkCode = NormalizeModifierVk((int)info.vkCode, info.flags, info.scanCode);
            if (!ShouldProcessDoubleTapKey(info.flags, info.dwExtraInfo, vkCode))
            {
                if ((info.flags & LlkhfInjected) != 0)
                    TrackIgnoredInjectedKey(vkCode, message);
                return CallNextHookEx(_hookId, nCode, wParam, lParam);
            }
            var suppress = false;

            if (message is WmKeyDown or WmSysKeyDown)
            {
                suppress = HandleKeyDown(vkCode);
            }
            else if (message is WmKeyUp or WmSysKeyUp)
            {
                suppress = HandleKeyUp(vkCode);
            }

            if (suppress)
            {
                return 1;
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private static bool HandleKeyDown(int vkCode)
    {
        if (vkCode == VkCapsLock)
        {
            _capsLockDown = true;
            _capsLockUsedForLauncher = false;
            _capsLockDownTimestamp = Environment.TickCount64;
            if (IsLauncherWindowActive())
            {
                DispatchCapsGuideState(isCapsDown: true, activeKey: null);
                return true; // 拦截 CapsLock 按下，避免在搜索框内直接触发系统大写锁定
            }
            return IsYanmTriggerKey(YanmActivationKeys.CapsLock) ? HandleYanmTriggerDown(YanmActivationKeys.CapsLock) : false;
        }

        // 当按住 CapsLock 且启动器窗口处于前台激活时，拦截 WSAD / 空格 / Enter 等
        if (_capsLockDown && IsLauncherWindowActive())
        {
            switch (vkCode)
            {
                case 0x57: // 'W' - 向上
                case 0x45: // 'E'
                case 0x4B: // 'K'
                    _capsLockUsedForLauncher = true;
                    DispatchLauncherCapsAction(MainWindow.LauncherCapsAction.MoveUp, "W");
                    return true;

                case 0x53: // 'S' - 向下
                case 0x4A: // 'J'
                    _capsLockUsedForLauncher = true;
                    DispatchLauncherCapsAction(MainWindow.LauncherCapsAction.MoveDown, "S");
                    return true;

                case 0x41: // 'A' - 左 (返回输入框)
                case 0x48: // 'H'
                    _capsLockUsedForLauncher = true;
                    DispatchLauncherCapsAction(MainWindow.LauncherCapsAction.ReturnToSearch, "A");
                    return true;

                case 0x44: // 'D' - 右 (操作菜单)
                case 0x4C: // 'L'
                case 0x46: // 'F'
                    _capsLockUsedForLauncher = true;
                    DispatchLauncherCapsAction(MainWindow.LauncherCapsAction.OpenMenu, "D");
                    return true;

                case 0x20: // Space - 空格直接运行！
                    _capsLockUsedForLauncher = true;
                    DispatchLauncherCapsAction(MainWindow.LauncherCapsAction.Execute, "Space");
                    return true;

                case 0x0D: // Enter
                    _capsLockUsedForLauncher = true;
                    DispatchLauncherCapsAction(MainWindow.LauncherCapsAction.Execute, "Space");
                    return true;
            }
        }

        switch (vkCode)
        {
            case VkLControl:
            case VkRControl:
                return HandleControlKeyDown(vkCode);
            case VkLMenu:
                if (HasOtherModifiersPressed(ModifierTapKind.Alt))
                {
                    _sequenceDirty = true;
                    _lastTapKind = ModifierTapKind.None;
                    _lastTapTimestamp = 0;
                }
                else
                {
                    ReleaseStaleSequenceDirty();
                }
                if (ShouldSuppressCurrentAltTap())
                {
                    _leftAltDown = true;
                    _suppressCurrentAltTap = true;
                    return true;
                }

                _leftAltDown = true;
                return false;
            case VkRMenu:
                if (HasOtherModifiersPressed(ModifierTapKind.Alt))
                {
                    _sequenceDirty = true;
                    _lastTapKind = ModifierTapKind.None;
                    _lastTapTimestamp = 0;
                }
                else
                {
                    ReleaseStaleSequenceDirty();
                }
                if (ShouldSuppressCurrentAltTap())
                {
                    _rightAltDown = true;
                    _suppressCurrentAltTap = true;
                    return true;
                }

                _rightAltDown = true;
                return false;
            case VkLShift:
                _leftShiftDown = true;
                return false;
            case VkRShift:
                _rightShiftDown = true;
                return false;
            case VkLWin:
                _leftWinDown = true;
                return IsYanmTriggerKey(YanmActivationKeys.Win) ? HandleYanmTriggerDown(YanmActivationKeys.Win) : false;
            case VkRWin:
                _rightWinDown = true;
                return IsYanmTriggerKey(YanmActivationKeys.Win) ? HandleYanmTriggerDown(YanmActivationKeys.Win) : false;
        }

        // 右Ctrl 按住触发燕幕时，后续按下普通键说明是在使用 Ctrl 组合键；
        // 立即收起临时信息层，不吞掉任何组合键输入。
        if (_winOverlayActive && IsYanmTriggerKey(YanmActivationKeys.RightCtrl))
        {
            CancelRightCtrlYanmHoldForChord();
        }

        if (ShouldReleaseWinForYanmPassthrough())
        {
            ReleaseWinForYanmHold("key-passthrough");
        }

        if (IsAnyModifierDown())
        {
            _sequenceDirty = true;
        }
        _lastTapKind = ModifierTapKind.None;
        _lastTapTimestamp = 0;
        return false;
    }

    private static bool HandleControlKeyDown(int vkCode)
    {
        var isLeft = vkCode == VkLControl;
        // Ignore keyboard auto-repeat while held; do not treat two key-down events as two taps.
        if (isLeft ? _leftCtrlDown : _rightCtrlDown)
        {
            return _triggeredCtrlVk == vkCode;
        }

        if (HasOtherModifiersPressed(ModifierTapKind.Control))
        {
            _sequenceDirty = true;
            _lastTapKind = ModifierTapKind.None;
            _lastTapTimestamp = 0;
        }
        else
        {
            ReleaseStaleSequenceDirty();
        }

        // The first tap has already been completed on key-up. Recognize the second
        // distinct physical press immediately, without waiting for its key-up.
        var isSecondTap = !_leftCtrlDown && !_rightCtrlDown && ShouldSuppressCurrentCtrlTap();
        if (isLeft)
        {
            _leftCtrlDown = true;
        }
        else
        {
            _rightCtrlDown = true;
            // 右Ctrl 作为燕幕触发键时按住显示；不吞掉按键，保证 Ctrl 组合键照常送达。
            if (IsYanmTriggerKey(YanmActivationKeys.RightCtrl))
            {
                HandleYanmTriggerDown(YanmActivationKeys.RightCtrl);
            }
        }

        if (!isSecondTap)
        {
            return false;
        }

        _triggeredCtrlVk = vkCode;
        _suppressCurrentCtrlTap = true;
        _lastTapKind = ModifierTapKind.None;
        _lastTapTimestamp = 0;
        HostAssets.AppendLog("Keyboard double tap: triggered Control on second key down.");
        // Open after this key message finishes. Input priority can show the
        // warehouse while Ctrl is still down, and Windows then drops activation.
        UiDispatcher.Post(
            () => _onDoubleTap?.Invoke(ModifierTapKind.Control.ToString()),
            DispatcherPriority.Background);
        return true;
    }

    private static bool HandleKeyUp(int vkCode)
    {
        if (vkCode == VkCapsLock)
        {
            _capsLockDown = false;
            var isLauncherActive = IsLauncherWindowActive();
            var duration = Environment.TickCount64 - _capsLockDownTimestamp;

            if (isLauncherActive)
            {
                DispatchCapsGuideState(isCapsDown: false, activeKey: null);
                // 如果是短按（< 350ms）且未在按住期间使用任何 WSAD 组合键，则判定为切换大小写
                if (!_capsLockUsedForLauncher && duration < 350)
                {
                    SendSyntheticCapsLockToggle();
                }
                return true;
            }
            return IsYanmTriggerKey(YanmActivationKeys.CapsLock) ? HandleYanmTriggerUp(YanmActivationKeys.CapsLock) : false;
        }

        ModifierTapKind releasedKind;
        switch (vkCode)
        {
            case VkLControl:
                _leftCtrlDown = false;
                releasedKind = ModifierTapKind.Control;
                break;
            case VkRControl:
                _rightCtrlDown = false;
                releasedKind = ModifierTapKind.Control;
                if (IsYanmTriggerKey(YanmActivationKeys.RightCtrl))
                {
                    HandleYanmTriggerUp(YanmActivationKeys.RightCtrl);
                }
                break;
            case VkLMenu:
                _leftAltDown = false;
                releasedKind = ModifierTapKind.Alt;
                break;
            case VkRMenu:
                _rightAltDown = false;
                releasedKind = ModifierTapKind.Alt;
                break;
            case VkLShift:
                _leftShiftDown = false;
                return false;
            case VkRShift:
                _rightShiftDown = false;
                return false;
            case VkLWin:
                _leftWinDown = false;
                return IsYanmTriggerKey(YanmActivationKeys.Win) ? HandleYanmTriggerUp(YanmActivationKeys.Win) : false;
            case VkRWin:
                _rightWinDown = false;
                return IsYanmTriggerKey(YanmActivationKeys.Win) ? HandleYanmTriggerUp(YanmActivationKeys.Win) : false;
            default:
                if (IsAnyModifierDown())
                {
                    _sequenceDirty = true;
                }
                return false;
        }

        // The second Ctrl key-down has already opened the launcher. Consume its
        // matching release and do not record it as the first tap of another pair.
        if (releasedKind == ModifierTapKind.Control && _triggeredCtrlVk == vkCode)
        {
            _triggeredCtrlVk = 0;
            _lastTapKind = ModifierTapKind.None;
            _lastTapTimestamp = 0;
            _sequenceDirty = false;
            _suppressCurrentCtrlTap = false;
            return true;
        }

        if (HasOtherModifiersPressed(releasedKind))
        {
            _sequenceDirty = true;
            _suppressCurrentAltTap = false;
            _suppressCurrentCtrlTap = false;
            return false;
        }

        var now = Environment.TickCount64;
        // A Ctrl used in a chord (for example Ctrl+C) must not become the first
        // tap of a new double-Ctrl gesture.
        if (releasedKind == ModifierTapKind.Control && _sequenceDirty)
        {
            _lastTapKind = ModifierTapKind.None;
            _lastTapTimestamp = 0;
            _sequenceDirty = false;
            _suppressCurrentCtrlTap = false;
            return false;
        }

        // Double Alt retains its existing release-based behavior; Ctrl fires on press.
        if (releasedKind == ModifierTapKind.Alt &&
            !_sequenceDirty &&
            _lastTapKind == releasedKind &&
            now - _lastTapTimestamp <= 350)
        {
            var shouldSuppress = (releasedKind == ModifierTapKind.Alt && _doubleAltEnabled && _suppressCurrentAltTap) ||
                                 (releasedKind == ModifierTapKind.Control && _doubleCtrlEnabled && _suppressCurrentCtrlTap);
            _lastTapKind = ModifierTapKind.None;
            _lastTapTimestamp = 0;
            _suppressCurrentAltTap = false;
            _suppressCurrentCtrlTap = false;
            HostAssets.AppendLog($"Keyboard double tap: triggered {releasedKind}.");
            if (releasedKind == ModifierTapKind.Alt && shouldSuppress)
            {
                CancelForegroundAltMenuMode();
            }

            // 面板切换经统一派发，避免完整 UI 布局内联在 WH_KEYBOARD_LL 回调里执行
            UiDispatcher.Post(
                () => _onDoubleTap?.Invoke(releasedKind.ToString()),
                DispatcherPriority.Background);
            return shouldSuppress;
        }

        _lastTapKind = releasedKind;
        _lastTapTimestamp = now;
        _sequenceDirty = false;
        if (releasedKind != ModifierTapKind.Alt)
        {
            _suppressCurrentAltTap = false;
        }
        if (releasedKind != ModifierTapKind.Control)
        {
            _suppressCurrentCtrlTap = false;
        }

        return (releasedKind == ModifierTapKind.Alt && _doubleAltEnabled && _suppressCurrentAltTap) ||
               (releasedKind == ModifierTapKind.Control && _doubleCtrlEnabled && _suppressCurrentCtrlTap);
    }

    private static bool IsYanmTriggerKey(string key)
    {
        return string.Equals(_yanmActivationKey, key, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HandleYanmTriggerDown(string key)
    {
        if (!_winOverlayEnabled || HasBlockingModifiersForYanm(key) || !IsYanmAllowedForForegroundProcess())
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (_winOverlayActive && !IsPhysicalYanmTriggerDown(key) && _yanmTriggerDownTimestamp > 0 && now - _yanmTriggerDownTimestamp > 30000)
        {
            HostAssets.AppendLog($"Keyboard {key} hold: stale active state detected, resetting Yanm trigger state.");
            _winOverlayActive = false;
            _hasReleasedWinForYanmHold = false;
            _yanmTriggerDownTimestamp = 0;
        }

        if (!_winOverlayActive)
        {
            _winOverlayActive = true;
            _hasReleasedWinForYanmHold = false;
            _yanmTriggerDownTimestamp = now;
            if (_winHoldEnabled)
            {
                HostAssets.AppendLog($"Keyboard {key} hold: triggered Yanm overlay.");
                InvokeOnUiInputPriority(() => _onWinHold?.Invoke(), $"{key}-hold");
                if (string.Equals(key, YanmActivationKeys.Win, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseWinForYanmHold("hold-trigger");
                }
            }
        }

        return true;
    }

    private static bool IsPhysicalYanmTriggerDown(string key)
    {
        if (string.Equals(key, YanmActivationKeys.Win, StringComparison.OrdinalIgnoreCase))
        {
            return _leftWinDown || _rightWinDown;
        }

        if (string.Equals(key, YanmActivationKeys.RightCtrl, StringComparison.OrdinalIgnoreCase))
        {
            return _rightCtrlDown || GetAsyncKeyState(VkRControl) < 0;
        }

        return GetAsyncKeyState(VkCapsLock) < 0;
    }

    private static void CancelRightCtrlYanmHoldForChord()
    {
        _winOverlayActive = false;
        _hasReleasedWinForYanmHold = false;
        _yanmTriggerDownTimestamp = 0;
        InvokeOnUiInputPriority(() => _onWinRelease?.Invoke(), "rightctrl-chord-cancel");
    }

    private static bool HandleYanmTriggerUp(string key)
    {
        if (!_winOverlayActive)
        {
            return false;
        }

        _winOverlayActive = false;
        _hasReleasedWinForYanmHold = false;
        _yanmTriggerDownTimestamp = 0;
        var now = Environment.TickCount64;
        var isDoubleTap = _winDoubleTapEnabled && now - _lastWinTapTimestamp <= 350;
        _lastWinTapTimestamp = now;
        InvokeOnUiInputPriority(() =>
        {
            if (isDoubleTap)
            {
                HostAssets.AppendLog($"Keyboard {key} double tap: toggled Yanm pin.");
                _onWinDoubleTap?.Invoke();
            }
            else
            {
                if (_winHoldEnabled)
                {
                    _onWinRelease?.Invoke();
                }
            }
        }, isDoubleTap ? $"{key}-double-tap" : $"{key}-release");

        return true;
    }

    private static bool HasBlockingModifiersForYanm(string key)
    {
        if (string.Equals(key, YanmActivationKeys.Win, StringComparison.OrdinalIgnoreCase))
        {
            return HasNonWinModifiersPressed();
        }

        if (string.Equals(key, YanmActivationKeys.RightCtrl, StringComparison.OrdinalIgnoreCase))
        {
            return _leftCtrlDown || _leftAltDown || _rightAltDown || _leftShiftDown || _rightShiftDown || _leftWinDown || _rightWinDown;
        }

        return _leftCtrlDown || _rightCtrlDown || _leftAltDown || _rightAltDown || _leftShiftDown || _rightShiftDown || _leftWinDown || _rightWinDown;
    }

    private static bool IsYanmAllowedForForegroundProcess()
    {
        var settings = AppSettingsStore.LoadCached().Yanm ?? new YanmSettings();
        var processName = GetForegroundProcessName();
        var allowed = ProcessHelper.IsProcessAllowed(processName, settings.WhitelistedProcesses, settings.BlacklistedProcesses);
        if (!allowed)
        {
            HostAssets.AppendLog($"Keyboard Yanm trigger blocked by process filter, process={processName}.");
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

    private static bool IsAnyModifierDown()
    {
        return _leftCtrlDown || _rightCtrlDown || _leftAltDown || _rightAltDown || _leftShiftDown || _rightShiftDown || _leftWinDown || _rightWinDown || _capsLockDown;
    }

    private static bool HasNonWinModifiersPressed()
    {
        return _leftCtrlDown || _rightCtrlDown || _leftAltDown || _rightAltDown || _leftShiftDown || _rightShiftDown;
    }

    private static bool HasOtherModifiersPressed(ModifierTapKind releasedKind)
    {
        return releasedKind switch
        {
            ModifierTapKind.Control => _leftCtrlDown || _rightCtrlDown || _leftAltDown || _rightAltDown || _leftShiftDown || _rightShiftDown || _leftWinDown || _rightWinDown,
            ModifierTapKind.Alt => _leftCtrlDown || _rightCtrlDown || _leftShiftDown || _rightShiftDown || _leftWinDown || _rightWinDown,
            _ => true
        };
    }

    private static void ResetKeyState()
    {
        _leftCtrlDown = false;
        _rightCtrlDown = false;
        _leftAltDown = false;
        _rightAltDown = false;
        _leftShiftDown = false;
        _rightShiftDown = false;
        _leftWinDown = false;
        _rightWinDown = false;
        _suppressCurrentAltTap = false;
        _suppressCurrentCtrlTap = false;
        _triggeredCtrlVk = 0;
        _winOverlayActive = false;
        _yanmTriggerDownTimestamp = 0;
        _hasReleasedWinForYanmHold = false;
    }

    private static bool ShouldReleaseWinForYanmPassthrough()
    {
        return _winOverlayActive &&
               IsYanmTriggerKey(YanmActivationKeys.Win) &&
               (_leftWinDown || _rightWinDown);
    }

    private static void ReleaseWinForYanmHold(string reason)
    {
        if (_hasReleasedWinForYanmHold)
        {
            return;
        }

        if (_leftWinDown)
        {
            ReleaseVirtualKey(VkLWin);
        }

        if (_rightWinDown)
        {
            ReleaseVirtualKey(VkRWin);
        }

        _hasReleasedWinForYanmHold = true;
        HostAssets.AppendLog($"Keyboard Win hold: released logical Win state for Yanm input passthrough, reason={reason}.");
    }

    private static void InvokeOnUiInputPriority(Action action, string reason)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            return;
        }

        var queuedAt = Stopwatch.GetTimestamp();
        dispatcher.BeginInvoke(new Action(() =>
        {
            var delayMs = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
            HostAssets.AppendLog($"Keyboard Yanm UI callback running: reason={reason}, queueDelayMs={delayMs:0.0}.");
            action();
        }), DispatcherPriority.Input);
    }

    private static bool ShouldSuppressCurrentAltTap()
    {
        if (!_doubleAltEnabled || _sequenceDirty)
        {
            return false;
        }

        var now = Environment.TickCount64;
        return _lastTapKind == ModifierTapKind.Alt &&
               now - _lastTapTimestamp <= 350 &&
               !_leftCtrlDown &&
               !_rightCtrlDown &&
               !_leftShiftDown &&
               !_rightShiftDown &&
               !_leftWinDown &&
               !_rightWinDown;
    }

    private static bool ShouldSuppressCurrentCtrlTap()
    {
        if (!_doubleCtrlEnabled || _sequenceDirty)
        {
            return false;
        }

        var now = Environment.TickCount64;
        return _lastTapKind == ModifierTapKind.Control &&
               now - _lastTapTimestamp <= 350 &&
               !_leftAltDown &&
               !_rightAltDown &&
               !_leftShiftDown &&
               !_rightShiftDown &&
               !_leftWinDown &&
               !_rightWinDown;
    }

    private static void CancelForegroundAltMenuMode()
    {
        const uint keyEventKeyUp = 0x0002;
        // 标记为合成输入：OS 正常收到 Esc 以关闭 Alt 菜单模式，但 InputHookService 的钩子
        // 不再把它误判为用户 Esc 去触发 OnGlobalEscapePressed（那会取消进行中的长按/手势/轮盘）。
        var marker = (UIntPtr)InputHookService.SyntheticInputMarker;
        keybd_event((byte)VkEscape, 0, 0, marker);
        keybd_event((byte)VkEscape, 0, keyEventKeyUp, marker);
    }

    private static void ReleaseVirtualKey(int vkCode)
    {
        const uint keyEventKeyUp = 0x0002;
        keybd_event((byte)vkCode, 0, keyEventKeyUp, UIntPtr.Zero);
    }

    private enum ModifierTapKind
    {
        None,
        Control,
        Alt
    }

    private const int VkEscape = 0x1B;

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
}
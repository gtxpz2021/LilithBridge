using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace LilithBridge;

/// <summary>
/// Windows keyboard polling and surgical Enter-key interception for the transparent
/// desktop window. Prevents Enter from bleeding into background windows when focus
/// or pointer interaction belongs to Lilith, while never stealing keys when the user
/// is working in another application.
/// </summary>
internal static class NativeInput
{
    private static readonly Dictionary<KeyCode, bool> LastDown = new();
    private static readonly LowLevelKeyboardProc KeyboardHookCallback = OnLowLevelKeyboard;
    private static readonly object HookGate = new();
    private static IntPtr _keyboardHookHandle;
    private static bool _hookAttempted;
    private static int _claimEnterActive;
    private static IntPtr _noActivateOwner;
    private static bool OwnsEnterNow() => !HasSystemBypassModifier() && OwnsEnterWindow();
    private static bool OwnsEnterWindow()
    {
        var window = GetForegroundWindowHandle();
        if (window == IntPtr.Zero) return false;
        GetWindowThreadProcessId(window, out uint owner);
        return owner == (uint)PortCompat.ProcessId || window == Volatile.Read(ref _noActivateOwner);
    }
    private static long _claimHeartbeatTicks;
    private static int _swallowedEnterHeld;
    private static long _swallowedEnterAtTicks;
    // A complete down/up pair can arrive between Unity updates. Only a press
    // already claimed for opening chat may survive to the next frame.
    private static int _openingAllowed;
    private static long _openingTapAt;
    internal static bool TakeOpeningTap(long now)
    {
        long at = Interlocked.Exchange(ref _openingTapAt, 0);
        return at > 0 && now >= at && now - at <= Stopwatch.Frequency / 4;
    }

    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int VkReturn = 0x0D;
    private const int VkMenu = 0x12;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachFlag);

    /// <summary>
    /// Returns true only on the first frame a key transitions from up to down.
    /// </summary>
    public static bool IsPressed(KeyCode key)
    {
        bool down = IsKeyDown(key);
        bool wasDown = LastDown.TryGetValue(key, out bool previous) && previous;
        LastDown[key] = down;
        return down && !wasDown;
    }

    public static bool IsKeyDown(KeyCode key)
    {
        if (PortCompat.IsWindows)
        {
            if (key is KeyCode.Return or KeyCode.KeypadEnter)
                return OwnsEnterNow() && (IsSwallowedEnterDown() || (GetAsyncKeyState(VkReturn) & 0x8000) != 0);
            if (TryGetVirtualKey(key, out int virtualKey))
            {
                // Win32 state is authoritative even when the transparent desktop
                // window is receiving keyboard input without owning the focus.
                if ((GetAsyncKeyState(virtualKey) & 0x8000) != 0)
                    return true;
            }
        }
        try
        {
            return Input.GetKey(key);
        }
        catch
        {
            return false;
        }
    }

    // Main Return and keypad Enter share VK_RETURN. A queued Unity key state
    // can outlive the Win32 key-up after focus changes or a slow submit frame.
    // Never combine those two timelines to manufacture a second down edge.
    internal static EnterSource ReadEnterSource(bool focused)
    {
        bool tap = TakeOpeningTap(Stopwatch.GetTimestamp());
        if (!focused) return EnterSource.Unowned;
        if (!PortCompat.IsWindows)
            return IsKeyDown(KeyCode.Return) || IsKeyDown(KeyCode.KeypadEnter) ? EnterSource.Unity : EnterSource.Up;
        if (!OwnsEnterWindow()) return EnterSource.Unowned;
        bool held = IsSwallowedEnterDown();
        bool polled = (GetAsyncKeyState(VkReturn) & 0x8000) != 0;
        return WindowsEnter(tap, held, polled, (tap || held || polled) && HasSystemBypassModifier());
    }

    internal static EnterSource WindowsEnter(bool openingTap, bool held, bool polled, bool modified)
    {
        if (!openingTap && !held && !polled) return EnterSource.Up;
        if (modified) return EnterSource.Modified;
        if (openingTap) return EnterSource.OpeningTap;
        return held ? EnterSource.Intercepted : EnterSource.Win32;
    }

    internal static bool IsSwallowedEnterDown()
    {
        if (Volatile.Read(ref _swallowedEnterHeld) == 0)
            return false;
        long heldAt = Interlocked.Read(ref _swallowedEnterAtTicks);
        if (Stopwatch.GetTimestamp() - heldAt <= Stopwatch.Frequency * 2)
            return true;
        Interlocked.Exchange(ref _swallowedEnterHeld, 0);
        return false;
    }

    /// <summary>
    /// Updates the frame-accurate heartbeat for low-level Enter consumption.
    /// If Unity ever pauses or stops ticking for >250ms, the hook automatically
    /// passes every key through untouched.
    /// </summary>
    public static void UpdateEnterInterception(bool shouldConsumeEnter, IntPtr noActivateOwner = default,
        bool opening = false)
    {
        bool allowTap = shouldConsumeEnter && opening;
        Volatile.Write(ref _openingAllowed, allowTap ? 1 : 0);
        if (!allowTap || Volatile.Read(ref _noActivateOwner) != noActivateOwner)
            Interlocked.Exchange(ref _openingTapAt, 0);
        Volatile.Write(ref _noActivateOwner, shouldConsumeEnter ? noActivateOwner : IntPtr.Zero);
        if (!shouldConsumeEnter) Interlocked.Exchange(ref _swallowedEnterHeld, 0);
        if (!PortCompat.IsWindows)
            return;
        if (shouldConsumeEnter && !_hookAttempted)
            EnsureKeyboardHookInstalled();
        Interlocked.Exchange(ref _claimHeartbeatTicks, Stopwatch.GetTimestamp());
        Volatile.Write(ref _claimEnterActive, shouldConsumeEnter ? 1 : 0);
    }

    public static void UninstallKeyboardHook()
    {
        Volatile.Write(ref _claimEnterActive, 0);
        Volatile.Write(ref _openingAllowed, 0);
        Interlocked.Exchange(ref _openingTapAt, 0);
        Interlocked.Exchange(ref _swallowedEnterHeld, 0);
        if (!PortCompat.IsWindows)
            return;
        lock (HookGate)
        {
            if (_keyboardHookHandle != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_keyboardHookHandle); } catch { }
                _keyboardHookHandle = IntPtr.Zero;
            }
            _hookAttempted = false;
        }
    }

    private static void EnsureKeyboardHookInstalled()
    {
        lock (HookGate)
        {
            if (_hookAttempted) return;
            _hookAttempted = true;
            try
            {
                IntPtr moduleHandle = GetModuleHandleW(null);
                _keyboardHookHandle = SetWindowsHookExW(WhKeyboardLl, KeyboardHookCallback, moduleHandle, 0);
            }
            catch
            {
                _keyboardHookHandle = IntPtr.Zero;
            }
        }
    }

    private static IntPtr OnLowLevelKeyboard(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            int vkCode = Marshal.ReadInt32(lParam);
            if (vkCode == VkReturn)
            {
                int msg = wParam.ToInt32();
                if (msg is WmKeyUp or WmSysKeyUp)
                {
                    if (Interlocked.Exchange(ref _swallowedEnterHeld, 0) == 1 && OwnsEnterNow())
                        return (IntPtr)1;
                }
                else if (msg is WmKeyDown or WmSysKeyDown)
                {
                    if (Volatile.Read(ref _claimEnterActive) == 1)
                    {
                        long ageTicks = Stopwatch.GetTimestamp() - Interlocked.Read(ref _claimHeartbeatTicks);
                        if (ageTicks >= 0 && ageTicks <= Stopwatch.Frequency / 4 && OwnsEnterNow())
                        {
                            long now = Stopwatch.GetTimestamp();
                            Interlocked.Exchange(ref _swallowedEnterAtTicks, now);
                            if (Interlocked.Exchange(ref _swallowedEnterHeld, 1) == 0 && Volatile.Read(ref _openingAllowed) == 1)
                                Interlocked.Exchange(ref _openingTapAt, now);
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }
        return CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private static bool HasSystemBypassModifier() =>
        (GetAsyncKeyState(0x10) & 0x8000) != 0
        || (GetAsyncKeyState(0x11) & 0x8000) != 0
        || (GetAsyncKeyState(VkMenu) & 0x8000) != 0
        || (GetAsyncKeyState(VkLWin) & 0x8000) != 0
        || (GetAsyncKeyState(VkRWin) & 0x8000) != 0;

    public static string DescribeFocus()
    {
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
                return "foreground=none";
            GetWindowThreadProcessId(foreground, out uint processId);
            return $"foreground={processId};self={System.Diagnostics.Process.GetCurrentProcess().Id}";
        }
        catch
        {
            return "foreground=unknown";
        }
    }

    public static bool IsEscapePressed()
    {
        return IsPressed(KeyCode.Escape);
    }

    public static IntPtr GetForegroundWindowHandle()
    {
        if (!PortCompat.IsWindows)
            return IntPtr.Zero;
        try { return GetForegroundWindow(); }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// In transparent WS_EX_NOACTIVATE desktop-pet mode, Unity's Application.isFocused
    /// remains sticky true even when another OS window owns the foreground. When Win32
    /// reports an active external foreground HWND, trust Win32 over sticky Unity focus.
    /// </summary>
    public static bool HasEffectiveUnityFocus(bool unityFocused)
    {
        if (!unityFocused)
            return false;
        if (!PortCompat.IsWindows)
            return true;
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
                return unityFocused;
            GetWindowThreadProcessId(foreground, out uint processId);
            return processId == (uint)PortCompat.ProcessId;
        }
        catch
        {
            return unityFocused;
        }
    }

    public static bool IsGameForeground()
    {
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
                return false;
            GetWindowThreadProcessId(foreground, out uint processId);
            return processId == (uint)PortCompat.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Used only when the user has already chosen to open the in-game input
    /// box. Prefers TransparentWindowNew.Hwnd directly and avoids SW_RESTORE on
    /// non-minimized frameless overlay windows.
    /// </summary>
    public static bool BringGameToForeground()
    {
        if (!PortCompat.IsWindows)
            return false;
        try
        {
            IntPtr window = IntPtr.Zero;
            try { window = TransparentWindowNew.Hwnd; } catch { }
            if (window == IntPtr.Zero)
                window = Process.GetCurrentProcess().MainWindowHandle;
            if (window == IntPtr.Zero)
                return false;

            if (IsIconic(window))
                ShowWindow(window, 9);
            if (SetForegroundWindow(window))
            {
                SetFocus(window);
                return IsGameForeground();
            }

            IntPtr foreground = GetForegroundWindow();
            uint foregroundThread = foreground == IntPtr.Zero
                ? 0u
                : GetWindowThreadProcessId(foreground, out _);
            uint currentThread = GetCurrentThreadId();
            bool attached = foregroundThread != 0
                && foregroundThread != currentThread
                && AttachThreadInput(currentThread, foregroundThread, true);
            try
            {
                BringWindowToTop(window);
                SetForegroundWindow(window);
                SetFocus(window);
            }
            finally
            {
                if (attached)
                    AttachThreadInput(currentThread, foregroundThread, false);
            }
            return IsGameForeground();
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetVirtualKey(KeyCode key, out int virtualKey)
    {
        virtualKey = 0;
        int code = (int)key;
        if (code >= (int)KeyCode.Alpha0 && code <= (int)KeyCode.Alpha9)
            virtualKey = 0x30 + code - (int)KeyCode.Alpha0;
        else if (code >= (int)KeyCode.A && code <= (int)KeyCode.Z)
            virtualKey = 0x41 + code - (int)KeyCode.A;
        else if (code >= (int)KeyCode.Keypad0 && code <= (int)KeyCode.Keypad9)
            virtualKey = 0x60 + code - (int)KeyCode.Keypad0;
        else if (code >= (int)KeyCode.F1 && code <= (int)KeyCode.F15)
            virtualKey = 0x70 + code - (int)KeyCode.F1;
        else
        {
            virtualKey = key switch
            {
                KeyCode.Mouse0 => 0x01,
                KeyCode.Mouse1 => 0x02,
                KeyCode.Mouse2 => 0x04,
                KeyCode.Backspace => 0x08,
                KeyCode.Return or KeyCode.KeypadEnter => 0x0D,
                KeyCode.Escape => 0x1B,
                KeyCode.Space => 0x20,
                KeyCode.LeftArrow => 0x25,
                KeyCode.UpArrow => 0x26,
                KeyCode.RightArrow => 0x27,
                KeyCode.DownArrow => 0x28,
                KeyCode.Delete => 0x2E,
                KeyCode.LeftShift => 0xA0,
                KeyCode.RightShift => 0xA1,
                KeyCode.LeftControl => 0xA2,
                KeyCode.RightControl => 0xA3,
                KeyCode.LeftAlt => 0xA4,
                KeyCode.RightAlt => 0xA5,
                KeyCode.Semicolon => 0xBA,
                KeyCode.Equals => 0xBB,
                KeyCode.Comma => 0xBC,
                KeyCode.Minus => 0xBD,
                KeyCode.Period => 0xBE,
                KeyCode.Slash => 0xBF,
                KeyCode.BackQuote => 0xC0,
                KeyCode.LeftBracket => 0xDB,
                KeyCode.Backslash => 0xDC,
                KeyCode.RightBracket => 0xDD,
                KeyCode.Quote => 0xDE,
                _ => 0
            };
        }
        return virtualKey != 0;
    }
}

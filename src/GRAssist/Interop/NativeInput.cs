using System;
using System.Runtime.InteropServices;

namespace GRAssist;

/// <summary>
/// v0.6.1 — synthesised input, shared by the auto trigger (left button) and the MouseInput aim method
/// (relative mouse motion). SendInput is used first and mouse_event is the fallback; both go through the
/// game's own input path, so nothing is bypassed (ammo/reload/cooldown/recoil all behave normally).
/// </summary>
internal static class NativeInput
{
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
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    /// <summary>v0.7.6 (item 3): a keyboard event (the INPUT union is shared with the mouse variant).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUTK
    {
        public uint type;
        public INPUTUNION u;
    }

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SendInput")]
    private static extern uint SendInputK(uint nInputs, INPUTK[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    // v0.33.0 (review: one failure disabled SendInput for the whole session): SendInput legitimately returns 0 while
    // the input desktop is not ours (UAC prompt, lock screen, a higher-integrity window in front - UIPI). The
    // fallback (mouse_event/keybd_event) cannot report failures at all, so it must stay the exception: after a
    // failure SendInput is retried again SendInputRetryMs later.
    private const long SendInputRetryMs = 10_000;
    private static long _sendInputRetryAt;

    private static bool SendInputBroken
    {
        get => Environment.TickCount64 < _sendInputRetryAt;
        set => _sendInputRetryAt = value ? Environment.TickCount64 + SendInputRetryMs : 0;
    }

    // ---- v0.32.0 (review #1 / #9) ------------------------------------------------------------------------
    /// <summary>
    /// Every event we synthesise carries this value in <c>dwExtraInfo</c> ('GRAS'). The native WndProc reads it
    /// back with <c>GetMessageExtraInfo()</c> to tell OUR left-button messages from the player's physical ones
    /// (<see cref="ImGuiBackend.PhysicalLeftDown"/>), which is what lets the auto trigger hand the button over
    /// instead of cancelling a press the player is holding. Must match GR_INPUT_TAG in graassist_imgui.cpp.
    /// </summary>
    internal const long InputTag = 0x47524153;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    private static readonly uint _pid = (uint)Environment.ProcessId;
    private static int _refused;
    private static long _refusedNextLog;

    /// <summary>
    /// v0.32.0 (review #1): true only while a window of THIS process is the foreground window. SendInput goes to
    /// the foreground window, so every "press" / "move" is refused otherwise; RELEASES are never refused (a key or
    /// button we pressed must always be able to come back up, wherever the focus went).
    /// </summary>
    public static bool GameIsForeground()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            GetWindowThreadProcessId(h, out uint pid);
            return pid == _pid;
        }
        catch { return false; }
    }

    private static bool RefuseIfBackground(string what)
    {
        if (GameIsForeground()) return false;
        _refused++;
        long now = Environment.TickCount64;
        if (now >= _refusedNextLog)
        {
            _refusedNextLog = now + 5000;
            Plugin.Heartbeat("INPUT_REFUSED", what + " (the game window is not the foreground window) n=" + _refused);
        }
        return true;
    }

    // v0.24.0 (连跳): the synthetic KEYBOARD state, tracked exactly like the v0.14.0 left-button state - so a
    // caller can ask "is OUR key still down?" without trusting its own bookkeeping, and so a feature can refuse
    // to sample its own bind while the key it synthesises is held (the synthesised Space otherwise reads back
    // as "the player is holding Space", which is the self-feedback that would latch a toggle forever).
    private static readonly bool[] _keyDown = new bool[256];
    private static readonly float[] _keyDownAt = new float[256];

    /// <summary>v0.24.0: true while WE believe the synthetic key <paramref name="vk"/> is held down.</summary>
    public static bool IsSyntheticKeyDown(ushort vk)
    {
        try { return vk < _keyDown.Length && _keyDown[vk]; } catch { return false; }
    }

    /// <summary>
    /// v0.24.0 — a held KEY (down/up separated; <see cref="KeyTap"/> is the one-shot variant). SendInput is used
    /// first and keybd_event is the fallback, so both routes go through the game's own input path. The synthetic
    /// state is only updated when the event was actually queued, so a failed send can never make the caller
    /// believe a key is down. Returns false if both input routes failed.
    /// </summary>
    public static bool KeyHold(ushort vk, bool down)
    {
        try
        {
            if (down && RefuseIfBackground("key-down vk=0x" + vk.ToString("X2"))) return false;
            bool ok = false;
            if (!SendInputBroken)
            {
                var arr = new INPUTK[1];
                arr[0].type = INPUT_KEYBOARD;
                arr[0].u.ki.wVk = vk;
                arr[0].u.ki.dwExtraInfo = (IntPtr)InputTag;
                if (!down) arr[0].u.ki.dwFlags = KEYEVENTF_KEYUP;
                uint n = SendInputK(1, arr, Marshal.SizeOf<INPUTK>());
                if (n == 1) ok = true;
                else
                {
                    SendInputBroken = true;
                    Plugin.Heartbeat("INPUT", $"SendInput(key hold) returned {n}; falling back to keybd_event for 10 s");
                }
            }
            if (!ok)
            {
                keybd_event((byte)vk, 0, down ? 0u : KEYEVENTF_KEYUP, (UIntPtr)InputTag);
                ok = true;
            }
            if (ok && vk < _keyDown.Length)
            {
                if (down && !_keyDown[vk])
                {
                    try { _keyDownAt[vk] = UnityEngine.Time.realtimeSinceStartup; } catch { _keyDownAt[vk] = 0f; }
                }
                _keyDown[vk] = down;
            }
            return ok;
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("INPUT", "KeyHold threw " + e.GetType().Name + ": " + e.Message);
            return false;
        }
    }

    // v0.14.0 (C): the injected left-button state, so a stuck hold is detectable independently of the
    // AutoFireFeature's own `_firing` belief (e.g. if a release send failed and left the OS button down).
    private static bool _leftDown;
    private static float _leftDownSince;
    private static float _leftUpAt = -99f;

    // Do not feed a simulated trigger press back into a Mouse0 bind. This also
    // covers the one or two frames before Unity observes an asynchronous release.
    public static bool LeftSynthetic
    {
        get
        {
            if (_leftDown) return true;
            try { return UnityEngine.Time.realtimeSinceStartup - _leftUpAt < RightSettleS; }
            catch { return false; }
        }
    }

    /// <summary>v0.14.0 (C): true while we believe the synthetic left button is held down.</summary>
    public static bool LeftIsDown => _leftDown;

    /// <summary>v0.14.0 (C): how long the synthetic left button has been held (ms; 0 when up).</summary>
    public static float LeftHeldMs
    {
        get { try { return _leftDown ? (UnityEngine.Time.realtimeSinceStartup - _leftDownSince) * 1000f : 0f; } catch { return 0f; } }
    }

    /// <summary>Holds or releases the left mouse button. Returns false if both input routes failed.</summary>
    public static bool LeftButton(bool down)
    {
        if (down && RefuseIfBackground("left-down")) return false;
        uint flag = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
        bool ok;
        if (!SendInputBroken && Send(flag, 0, 0)) ok = true;
        else { try { mouse_event(flag, 0, 0, 0, (UIntPtr)InputTag); ok = true; } catch { ok = false; } }
        if (ok)
        {
            try
            {
                if (down && !_leftDown) _leftDownSince = UnityEngine.Time.realtimeSinceStartup;
                if (!down) _leftUpAt = UnityEngine.Time.realtimeSinceStartup;
            }
            catch { }
            _leftDown = down;
        }
        return ok;
    }

    // v0.37.5 (獒乌 精英双持, docs/evidence/dual-wield-evidence.md): the injected RIGHT button, tracked like the left one.
    // While dual wielding the game's 武器技能 key (default: the right button) fires the other gun, so the trigger holds
    // both. `_rightUpAt` keeps the "our right button" window open briefly after the release: SendInput is asynchronous,
    // Unity can still report the button down for a frame or two, and Binds must not read that as the player's Mouse1.
    private const float RightSettleS = 0.15f;
    private static bool _rightDown;
    private static float _rightDownSince;
    private static float _rightUpAt = -99f;

    /// <summary>v0.37.5: true while we believe the synthetic right button is held down.</summary>
    public static bool RightIsDown => _rightDown;

    /// <summary>v0.37.5: how long the synthetic right button has been held (ms; 0 when up).</summary>
    public static float RightHeldMs
    {
        get { try { return _rightDown ? (UnityEngine.Time.realtimeSinceStartup - _rightDownSince) * 1000f : 0f; } catch { return 0f; } }
    }

    /// <summary>v0.37.5: our right button is down, or came up less than <see cref="RightSettleS"/> ago - Unity's
    /// right-button state is then (possibly) ours, not the player's.</summary>
    public static bool RightSynthetic
    {
        get
        {
            if (_rightDown) return true;
            try { return UnityEngine.Time.realtimeSinceStartup - _rightUpAt < RightSettleS; } catch { return false; }
        }
    }

    /// <summary>v0.37.5: holds or releases the right mouse button. Returns false if both input routes failed.</summary>
    public static bool RightButton(bool down)
    {
        if (down && RefuseIfBackground("right-down")) return false;
        uint flag = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
        bool ok;
        if (!SendInputBroken && Send(flag, 0, 0)) ok = true;
        else { try { mouse_event(flag, 0, 0, 0, (UIntPtr)InputTag); ok = true; } catch { ok = false; } }
        if (ok)
        {
            try
            {
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (down && !_rightDown) _rightDownSince = now;
                if (!down) _rightUpAt = now;
            }
            catch { }
            _rightDown = down;
        }
        return ok;
    }

    /// <summary>v0.37.5: the right-button twin of <see cref="HandOverLeft"/> - the player physically holds it, so no
    /// RIGHTUP is sent; only our bookkeeping drops the button.</summary>
    public static void HandOverRight()
    {
        _rightDown = false;
        try { _rightUpAt = UnityEngine.Time.realtimeSinceStartup; } catch { }
    }

    /// <summary>Relative mouse motion in pixels (the game's own mouse-look path turns the view).</summary>
    public static bool MouseMove(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return true;
        if (RefuseIfBackground("mouse-move")) return false;   // v0.32.0 (review #1)
        if (!SendInputBroken && Send(MOUSEEVENTF_MOVE, dx, dy)) return true;
        try { mouse_event(MOUSEEVENTF_MOVE, (uint)dx, (uint)dy, 0, (UIntPtr)InputTag); return true; } catch { return false; }
    }

    /// <summary>
    /// v0.32.0 (review #9): the player is physically holding the left button, so OUR hold is handed over
    /// instead of released: no LEFTUP is sent (it would cancel the player's own press - the OS keeps ONE state bit
    /// per button), and our bookkeeping drops the button so the AUTOFIRE_STUCK watchdog does not force it up
    /// later. The player's physical release brings the button up as usual.
    /// </summary>
    public static void HandOverLeft()
    {
        _leftDown = false;
        try { _leftUpAt = UnityEngine.Time.realtimeSinceStartup; } catch { }
    }

    /// <summary>
    /// v0.7.6 (item 3): one key tap through the game's own input path - the bounded pause-recovery nudge.
    /// Down and up are queued in a single SendInput call, so no sleep/hitch is needed.
    /// </summary>
    public static bool KeyTap(ushort vk)
    {
        try
        {
            if (RefuseIfBackground("key-tap vk=0x" + vk.ToString("X2"))) return false;   // v0.32.0 (review #1)
            var arr = new INPUTK[2];
            arr[0].type = INPUT_KEYBOARD;
            arr[0].u.ki.wVk = vk;
            arr[0].u.ki.dwExtraInfo = (IntPtr)InputTag;
            arr[1].type = INPUT_KEYBOARD;
            arr[1].u.ki.wVk = vk;
            arr[1].u.ki.dwFlags = KEYEVENTF_KEYUP;
            arr[1].u.ki.dwExtraInfo = (IntPtr)InputTag;
            if (!SendInputBroken)
            {
                uint n = SendInputK(2, arr, Marshal.SizeOf<INPUTK>());
                if (n == 2) return true;
                SendInputBroken = true;
                Plugin.Heartbeat("INPUT", $"SendInput(key) returned {n}; falling back to keybd_event for 10 s");
            }
            keybd_event((byte)vk, 0, 0, (UIntPtr)InputTag);
            keybd_event((byte)vk, 0, KEYEVENTF_KEYUP, (UIntPtr)InputTag);
            return true;
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("INPUT", "KeyTap threw " + e.GetType().Name + ": " + e.Message);
            return false;
        }
    }

    private static bool Send(uint flag, int dx, int dy)
    {
        try
        {
            var arr = new INPUT[1];
            arr[0].type = INPUT_MOUSE;
            arr[0].mi.dx = dx;
            arr[0].mi.dy = dy;
            arr[0].mi.dwFlags = flag;
            arr[0].mi.dwExtraInfo = (IntPtr)InputTag;   // v0.32.0 (review #9): read back by the native WndProc
            uint n = SendInput(1, arr, Marshal.SizeOf<INPUT>());
            if (n == 1) return true;
            SendInputBroken = true;
            Plugin.Heartbeat("INPUT", $"SendInput returned {n}; falling back to mouse_event for 10 s");
            return false;
        }
        catch (Exception e)
        {
            SendInputBroken = true;
            Plugin.Heartbeat("INPUT", "SendInput threw " + e.GetType().Name + "; falling back to mouse_event for 10 s");
            return false;
        }
    }
}

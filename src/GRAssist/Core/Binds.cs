using System;
using System.Collections.Generic;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.6.0 — bind parsing, trigger latching and in-menu key capture, shared by the aim feature, the auto trigger,
/// bhop and recycle.
///
/// A bind is a token: any <c>UnityEngine.KeyCode</c> name ("LeftAlt", "F", "Home"), or "Mouse0".."Mouse6"
/// (0 = left, 1 = right, 2 = middle, 3/4 = side), plus the legacy aliases Alt / RightMouse / RightMouse+Mouse4 /
/// Always so old configs keep working. The panel captures a token by pressing a key instead of typing one.
///
/// v0.33.0 (perf): a token is parsed ONCE into a <see cref="Parsed"/> (cached by string), so the per-frame
/// <see cref="Down"/>/<see cref="DownEdge"/> calls no longer lower-case, strip and Enum.TryParse every frame.
/// </summary>
internal static class Binds
{
    private enum Kind { None, Always, Key, Mouse, RightOrX1 }

    private readonly struct Parsed
    {
        public readonly Kind Kind;
        public readonly KeyCode Key;
        public readonly int Mouse;
        public Parsed(Kind kind, KeyCode key = KeyCode.None, int mouse = -1) { Kind = kind; Key = key; Mouse = mouse; }
    }

    // Main thread only (ticks). Bounded by the handful of distinct tokens a config can hold.
    private static readonly Dictionary<string, Parsed> _cache = new(StringComparer.Ordinal);

    private static Parsed Parse(string token)
    {
        token ??= "";
        if (_cache.TryGetValue(token, out var p)) return p;
        p = ParseUncached(token);
        if (_cache.Count > 64) _cache.Clear();
        _cache[token] = p;
        return p;
    }

    private static Parsed ParseUncached(string token)
    {
        string n = Norm(token);
        switch (n)
        {
            case "": return new Parsed(Kind.None);
            case "always": return new Parsed(Kind.Always);
            case "rightmouse": return new Parsed(Kind.Mouse, mouse: 1);
            case "rightmouse+mouse4": return new Parsed(Kind.RightOrX1);   // legacy alias: right OR X1 side
            // The legacy alias "Alt" is NOT a UnityEngine.KeyCode name (only LeftAlt/RightAlt are).
            case "alt": case "leftalt": return new Parsed(Kind.Key, KeyCode.LeftAlt);
            case "rightalt": return new Parsed(Kind.Key, KeyCode.RightAlt);
        }
        if (n.StartsWith("mouse", StringComparison.Ordinal) && int.TryParse(n.Substring(5), out var mi) && mi >= 0 && mi <= 6)
            return new Parsed(Kind.Mouse, mouse: mi);
        if (Enum.TryParse(token.Trim(), true, out KeyCode kc) && kc != KeyCode.None && Enum.IsDefined(typeof(KeyCode), kc))
            return new Parsed(Kind.Key, kc);
        return new Parsed(Kind.None);
    }

    // Every KeyCode once (Enum.GetValues allocates a fresh array per call; capture polls it every frame).
    private static KeyCode[] _allKeys;

    /// <summary>
    /// Token of the key/mouse button pressed this frame (for the panel's capture mode), else null.
    /// v0.7.1: mouse buttons 3..6 are polled explicitly, and <paramref name="imguiMask"/> (ImGui's own
    /// button state, bit i = button i) is a SECONDARY source for the case where the click never reaches Unity.
    /// </summary>
    internal static string Capture(int imguiMask, out string source)
    {
        source = "unity";
        try
        {
            for (int i = 0; i <= 6; i++)
                if (Input.GetMouseButtonDown(i)) return "Mouse" + i;
            for (int i = 0; i <= 6; i++)
                if ((imguiMask & (1 << i)) != 0) { source = "imgui"; return "Mouse" + i; }
            if (!Input.anyKeyDown) return null;   // v0.33.0: skip the full scan on the (usual) idle frame
            _allKeys ??= (KeyCode[])Enum.GetValues(typeof(KeyCode));
            foreach (var k in _allKeys)
            {
                if (k == KeyCode.None) continue;
                if (Input.GetKeyDown(k)) return k.ToString();
            }
        }
        catch { }
        return null;
    }

    internal static string Norm(string token) => (token ?? "").Trim().ToLowerInvariant().Replace(" ", "");

    /// <summary>v0.33.0: is this token a mouse button (Mouse0..Mouse6 or a mouse alias)?</summary>
    internal static bool IsMouseToken(string token)
    {
        var p = Parse(token);
        return p.Kind == Kind.Mouse || p.Kind == Kind.RightOrX1 ||
               (p.Kind == Kind.Key && p.Key >= KeyCode.Mouse0 && p.Key <= KeyCode.Mouse6);
    }

    /// <summary>True while the bound input is held.</summary>
    internal static bool Down(string token)
    {
        try
        {
            var p = Parse(token);
            switch (p.Kind)
            {
                case Kind.Always: return true;
                case Kind.Mouse: return MouseHeld(p.Mouse);
                case Kind.RightOrX1: return MouseHeld(1) || Input.GetMouseButton(3);
                case Kind.Key: return Input.GetKey(p.Key);
                default: return false;
            }
        }
        catch { return false; }
    }

    /// <summary>True on the frame the bound input goes down (used by the Toggle mode).</summary>
    internal static bool DownEdge(string token)
    {
        try
        {
            var p = Parse(token);
            switch (p.Kind)
            {
                case Kind.Mouse: return MouseEdge(p.Mouse);
                case Kind.RightOrX1: return MouseEdge(1) || Input.GetMouseButtonDown(3);
                case Kind.Key: return Input.GetKeyDown(p.Key);
                default: return false;   // Always has no edge (see Trigger)
            }
        }
        catch { return false; }
    }

    // ---- v0.37.5 (獒乌 精英双持, docs/evidence/dual-wield-evidence.md §1.5) ------------------------------------------
    // While dual wielding the auto trigger also holds the RIGHT button. Unity merges our button with the player's, so a
    // Mouse1 bind (the aim bind, the trigger's own bind, a Toggle latch) would read our press as the player's: the pull
    // would start by itself and a Toggle would flip. While the right button is (or just was) ours, Mouse1 follows the
    // PLAYER's button from the native WndProc classifier instead; otherwise Unity, exactly as before.
    private static int _physFrame = -1;
    private static bool _physNow, _physPrev, _leftNow, _leftPrev;

    /// <summary>v0.37.5: sample the player's physical right button once per frame (the edge needs the previous frame).
    /// Called by the trigger every tick and lazily by the reads below.</summary>
    internal static void SamplePhysicalButtons()
    {
        int f = Time.frameCount;
        if (f == _physFrame) return;
        _physFrame = f;
        _physPrev = _physNow;
        _leftPrev = _leftNow;
        _leftNow = ImGuiBackend.PhysicalLeftDown() == 1;
        _physNow = ImGuiBackend.PhysicalRightDown() == 1;
    }

    private static bool MouseHeld(int button)
    {
        if (button == 0 && NativeInput.LeftSynthetic)
        {
            SamplePhysicalButtons();
            return _leftNow;
        }
        if (button != 1 || !NativeInput.RightSynthetic) return Input.GetMouseButton(button);
        SamplePhysicalButtons();
        return _physNow;
    }

    private static bool MouseEdge(int button)
    {
        if (button == 0 && NativeInput.LeftSynthetic)
        {
            SamplePhysicalButtons();
            return _leftNow && !_leftPrev;
        }
        if (button != 1 || !NativeInput.RightSynthetic) return Input.GetMouseButtonDown(button);
        SamplePhysicalButtons();
        return _physNow && !_physPrev;
    }

    /// <summary>
    /// Hold = active while the bind is held; Toggle = each press flips a latch (按住/切换). The latch is
    /// reset when the mode is Hold so switching modes can never leave it stuck on.
    /// v0.33.0: "Always" is always active in BOTH modes - it has no press edge, so in Toggle mode it used to
    /// never latch, i.e. Toggle + Always silently meant "never".
    /// </summary>
    internal static bool Trigger(string token, string mode, ref bool latch)
    {
        var kind = Parse(token).Kind;
        if (kind == Kind.None || kind == Kind.Always) { latch = false; return kind == Kind.Always; }
        bool toggle = string.Equals(mode?.Trim(), "Toggle", StringComparison.OrdinalIgnoreCase);
        if (!toggle) { latch = false; return Down(token); }
        if (DownEdge(token)) latch = !latch;
        return latch;
    }

    /// <summary>Canonical, human-readable name of a bind token (also used for the logs).</summary>
    internal static string Label(string token)
    {
        switch (Norm(token))
        {
            case "": return "(none)";
            case "always": return "Always";
            case "rightmouse": return "RightMouse(Mouse1)";
            case "mouse0": return "Mouse0(Left)";
            case "mouse1": return "Mouse1(Right)";
            case "mouse2": return "Mouse2(Middle)";
            case "mouse3": return "Mouse3(X1 side)";
            case "mouse4": return "Mouse4(X2 side)";
            case "mouse5": return "Mouse5";
            case "mouse6": return "Mouse6";
            case "rightmouse+mouse4": return "RightMouse+Mouse4";
            case "leftalt": case "alt": return "Alt(LeftAlt)";
            case "rightalt": return "RightAlt";
        }
        return token;
    }
}

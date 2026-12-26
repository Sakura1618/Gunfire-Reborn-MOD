using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GRAssist;

// Plugin input/UI glue: the menu toggle, the ImGui main-thread tick, the focus/pause/shop guard, bind capture,
// the config hot-reload and the debug status lines. Part of the Plugin partial class (see Core/Plugin.cs).
public partial class Plugin
{
    /// <summary>
    /// T2(a) v0.4.2 — the menu toggle is read in the tick (<see cref="TickPostfix"/> dedupes it to exactly one call
    /// per frame); <c>Input.GetKeyDown</c> is frame-scoped, so reading it anywhere that runs several times per
    /// frame flips the flag an even number of times.
    /// </summary>
    private static void MenuTick()
    {
        if (_capture != null || !SafeFocused() || (ShopVisible && !_menuOpen)) return;
        if (Settings.MenuKeyCode != KeyCode.None && Input.GetKeyDown(Settings.MenuKeyCode)) ToggleMenu("primary");
        else if (Settings.MenuFallbackCode != KeyCode.None && Input.GetKeyDown(Settings.MenuFallbackCode)) ToggleMenu("fallback");
    }

    private static void ToggleMenu(string which)
    {
        _menuOpen = !_menuOpen;
        if (!_menuOpen) CancelCapture("menu-closed");
        Heartbeat("MENU_TOGGLE", $"{(_menuOpen ? "open" : "close")} via {which} key frame={Time.frameCount} scene={SafeScene()} shopBlock={ShopOpen} shopVisible={ShopVisible}");
        // v0.7.0: one line per open/close that also names which renderer owns the panel.
        Heartbeat("GUI_IMGUI", $"{(_menuOpen ? "open" : "close")} backend={(ImGuiBackend.Active ? "imgui" : "imgui-inactive(no-ui)")}" +
                               $"key={which} frame={Time.frameCount} {ImGuiBackend.StatusText}");
    }

    /// <summary>Called from the ImGui window's own close button (render thread) — route it to the tick.</summary>
    internal static void RequestMenuClose() => _menuCloseRequested = true;

    private static volatile bool _menuCloseRequested;

    /// <summary>
    /// v0.7.0: main-thread half of the ImGui backend — refresh the native counters, apply the menu's queued
    /// setting writes, publish this frame's ESP primitives, and refresh the status snapshot the panel shows
    /// (the render thread must never call a game API).
    /// </summary>
    private static void ImGuiTick()
    {
        using var timing = CombatPerf.Measure(CombatPerf.Area.UiTick);
        try
        {
            ImGuiBackend.Tick();
            if (ImGuiBackend.Active && !_imguiActiveLogged)
            {
                _imguiActiveLogged = true;
                Heartbeat("IMGUI_ACTIVE", ImGuiBackend.StatusText);
            }
            if (_menuCloseRequested && _menuOpen)
            {
                _menuCloseRequested = false;
                ToggleMenu("window-close");
            }
            _menuCloseRequested = false;

            ImGuiUi.ApplyPending();
            if (ImGuiBackend.Active) WorldTick();

            // v0.7.0 cursor policy — exactly one cursor at all times.
            // Default (GUI/HideGameCursor=false): we never draw ImGui's cursor, so the game's real cursor is the
            // only one. With it ON we hide the game cursor *only* while the panel is open AND the game window is
            // focused (never while the user is working in another window), and then ImGui draws the cursor.
            bool wantHide = false;
            try
            {
                wantHide = Settings.Enabled.Value && Settings.HideGameCursor.Value && _menuOpen &&
                    !_shopVisible && ImGuiBackend.Active && Application.isFocused;
            }
            catch { }
            if (wantHide != HideCursorActive)
            {
                HideCursorActive = wantHide;
                try
                {
                    Cursor.visible = !wantHide;
                    _cursorHiddenByUs = wantHide;
                    Heartbeat("GUI_CURSOR", $"imguiCursor={wantHide} gameCursorVisible={!wantHide} focused={SafeFocused()}");
                }
                catch (Exception ce)
                {
                    HeartbeatThrottled("GUI_CURSOR_ERR", ce.GetType().Name + ": " + ce.Message, 5.0);
                }
            }

            double now = Time.realtimeSinceStartup;
            if (now - _lastStatusRefresh >= 0.25)
            {
                _lastStatusRefresh = now;
                // v0.35.0: the HUD's four values only (the panel's live-status rows are gone, and with them the
                // reflection-heavy 调试 block that was rebuilt here 4x a second while the panel was open).
                AimActiveSnapshot = Aim.Engaged;      // v0.34.0: the PULL (selection also runs for the trigger / silent / tracking)
                AimTargetSnapshot = Aim.TargetId;
                AimDistSnapshot = Aim.TargetDist;      // v0.18.0: for the status HUD
                AutoFireFiringSnapshot = AutoFire.Firing;
            }
        }
        catch (Exception e)
        {
            HeartbeatThrottled("IMGUI_TICK_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    // ---- v0.6.0 in-menu key capture ----------------------------------------------------------

    private static int _captureFrame = -1;
    internal static bool CapturedInput => _capture != null || _captureFrame == Time.frameCount;
    private static volatile string _capture;

    // ---- v0.7.4 (item D): focus / pause guard ------------------------------------------------

    private static bool _lastFocused = true;
    private static float _lastTs = 1f;
    private static float _frozenSince = -1f;
    private static float _frozenNextLog;
    private static float _lastRecover = -99f;
    private static bool _recoverSkipLogged;
    private static float _lastFocusLossAt = -1f;   // v0.33.0: realtime of the last focus loss (-1 = none yet)
    private const float AltTabWindow = 3f;         // v0.33.0: a pause that began this soon after a focus loss is "alt-tab"
    private static bool _pauseProbeLogged;
    internal static bool PauseVisible { get; private set; }
    private static bool _pauseKnown;
    private static string _pauseFormPath;
    private static string _passthroughOwner;
    // v0.14.1 (A): the shop/merchant panel state (a shop panel needs its own mouse clicks and must never get an
    // injected ESC from the pause recovery).
    private static volatile bool _shopOpen;
    private static volatile bool _shopVisible;
    private static string _shopName = "";
    private static bool _shopSkipLogged;

    /// <summary>Synthetic-input block: a shop is shown or its registry could not be read.</summary>
    internal static bool ShopOpen => _shopOpen;
    internal static string ShopName => _shopName ?? "";   // v0.48.0: the visible shop form's UIName (ScrollAdvisor: only the Warshop's goods)
    /// <summary>Confirmed shop visibility, published to the render thread without calling Unity there.</summary>
    internal static bool ShopVisible => _shopVisible;

    /// <summary>
    /// v0.7.4/v0.7.6 (item D) — the freeze-after-alt-tab guard. Facts from the live logs: through the freeze the
    /// frame loop kept running at ~170 fps (no hang; Present and OnGUI were alive) while the WORLD did not
    /// advance, i.e. the game sat in its own paused state (it pauses itself 11 ms after losing focus). Our job
    /// is to make sure nothing of OURS keeps it there, and to nudge it back:
    ///  * release the synthetic left button the moment the game loses focus or pauses — a held synthetic button
    ///    must never survive a focus change;
    ///  * force the native mouse passthrough ON while paused/unfocused, so the click that resumes the game can
    ///    never be swallowed by the ImGui WndProc hook (only an open panel on a FOCUSED, running game may);
    ///  * v0.7.6: tell the native hook to swallow NOTHING at all while paused/unfocused;
    ///  * cancel a bind capture on focus loss / pause (it would otherwise hold the passthrough and eat clicks);
    ///  * log the whole state EVERY 2 s while frozen, plus a bounded ESC-tap recovery.
    /// </summary>
    private static void FocusTick()
    {
        bool focused = SafeFocused();
        float ts = 1f;
        try { ts = Time.timeScale; } catch { }
        bool paused = ts <= 0f;
        RefreshPausePanel();

        // v0.7.6: one-time probe - proves that the game's own pause state (PCPauseManager) resolves through the
        // IL2CPP accessors, which both the FROZEN snapshot and the ESC-tap guard depend on.
        if (!_pauseProbeLogged)
        {
            _pauseProbeLogged = true;
            Heartbeat("PAUSE_PROBE", $"pausedPanel={PauseVisible} known={_pauseKnown} source=esc-form askingForPause={PauseAsking()} " +
                $"recoverPaused={Settings.RecoverPaused.Value} ts={ts:F2} focused={focused}");
        }

        if (focused != _lastFocused)
        {
            _lastFocused = focused;
            Heartbeat("FOCUS", $"focused={focused} ts={ts:F2} menu={_menuOpen} capture={_capture ?? "none"} " +
                               $"autofire={AutoFire.Firing} cursor={HideCursorActive}");
            if (!focused)
            {
                _lastFocusLossAt = Time.realtimeSinceStartup;   // v0.33.0: the ESC recovery only answers an alt-tab pause
                AutoFire.ForceRelease("focus-lost");
                Bhop.ForceRelease("focus-lost");   // v0.24.0: a held synthetic Space must never survive a focus change
                try { Recycle.ForceRelease("focus-lost"); } catch { }   // v0.25.0: never leave the recycle key down
                CancelCapture("focus-lost");
            }
        }
        if (paused && _lastTs > 0f)
        {
            Heartbeat("PAUSE", $"ts={ts:F2} focused={focused} menu={_menuOpen} capture={_capture ?? "none"} autofire={AutoFire.Firing}");
            AutoFire.ForceRelease("paused");
            Bhop.ForceRelease("paused");           // v0.24.0: same rule for the jump key
            try { Recycle.ForceRelease("paused"); } catch { }   // v0.25.0: same rule for the recycle key
            CancelCapture("paused");
        }
        _lastTs = ts;

        // v0.14.1 (A): a shop/merchant panel needs its own clicks; detect it before the passthrough decision.
        ShopTick();
        bool shop = _shopOpen;

        // v0.7.6 (item D4): while paused or unfocused the native WndProc must swallow NOTHING - the click that
        // resumes the game is exactly what we must not eat. v0.14.1 (A): nor while a shop panel is open.
        ImGuiBackend.SetPaused(paused || !focused || shop);

        // Passthrough policy: the game must receive the mouse whenever it cannot act on our synthetic input or
        // needs the click that resumes it; only a bind capture (or an open panel on a focused, running game with
        // no shop up) may swallow. A shop panel ALWAYS wins - our overlay must never eat its clicks.
        string want = shop ? "shop-open"
                    : !focused ? "unfocused"
                    : paused ? "paused"
                    : (_capture != null ? "capture" : null);
        if (want != _passthroughOwner)
        {
            _passthroughOwner = want;
            ImGuiBackend.SetMousePassthrough(want != null);
            Heartbeat("MOUSE_PASSTHROUGH", $"{(want != null ? "ON" : "OFF")} reason={(want ?? "imgui-owns-mouse")} " +
                $"focused={focused} ts={ts:F2} msgs={MouseStats()}");
        }

        FrozenTick(focused, ts, paused, shop, Time.realtimeSinceStartup);
    }

    /// <summary>
    /// v0.7.6 (item 1) — the freeze watchdog. It fires EVERY 2 s while Time.timeScale stays 0; the v0.7.4
    /// version fired once per episode, which is why a 22 s freeze produced a single line at the 2 s mark and
    /// then nothing. The snapshot is deliberately wide, so it must settle the cause by itself: the game's own
    /// pause state (visible ESC form / AskingForPause), our state (menu/capture/passthrough/
    /// autofire/aim/cursor), the input state (mouse buttons, position, cursor lock/visibility), the native
    /// mouse-message accounting (forwarded vs swallowed) and the frame/level context.
    /// </summary>
    private static void FrozenTick(bool focused, float ts, bool paused, bool shop, float now)
    {
        if (!paused) { _frozenSince = -1f; _frozenNextLog = 0f; _recoverSkipLogged = false; _shopSkipLogged = false; return; }
        if (_frozenSince < 0f) { _frozenSince = now; _frozenNextLog = now + 2f; }
        // v0.14.1 (A): while a shop panel holds the world frozen this is NOT a stuck freeze - report it, but at a
        // much lower rate so the log is not spammed for the whole shopping trip.
        float interval = shop ? 10f : 2f;
        if (now < _frozenNextLog) return;
        _frozenNextLog = now + interval;

        bool panel = PauseVisible;
        Heartbeat("FROZEN", $"ts0 for {now - _frozenSince:F1}s ts={ts:F2} reason={(shop ? "shop-open" : "paused")} " +
            $"focused={focused} frame={Time.frameCount} " +
            $"scene={SafeScene()} inLevel={_inLevel} menu={_menuOpen} capture={_capture ?? "none"} " +
            $"passthrough={_passthroughOwner ?? "off"} autofire={(AutoFire.Firing ? "held" : "idle")} " +
            $"aim={(Aim.Active ? "active" : "idle")} cursorHidden={HideCursorActive} pausedPanel={panel} " +
            $"askingForPause={PauseAsking()} lmb={SafeMouseDown(0)} rmb={SafeMouseDown(1)} pos={MousePos()} " +
            $"cursorLock={CursorLock()} cursorVisible={CursorVisible()} msgs={MouseStats()}");

        // v0.7.6 (item 3): the bounded recovery - only when the player is looking at the game (focused), we are
        // not the reason (our panel closed, no capture) and the game is not deliberately showing its own pause
        // panel; exactly one ESC tap, never more than once per 5 s. ESC is the game's own pause toggle, i.e. the
        // same action the player would take.
        // v0.14.1 (A): NEVER tap ESC while a shop/merchant panel is up - ESC would toggle the game's pause menu
        // on top of the shop instead of closing it (the reported freeze).
        if (!Settings.Enabled.Value || !Settings.RecoverPaused.Value) return;
        if (!focused || _menuOpen || _capture != null) return;
        if (shop)
        {
            if (!_shopSkipLogged)
            {
                _shopSkipLogged = true;
                Heartbeat("PAUSE_RECOVER", $"skip reason=shop-open panel='{_shopName}' (a shop panel is up; not tapping ESC)");
            }
            return;
        }
        if (panel || !_pauseKnown || PauseAsking() != "0")
        {
            if (!_recoverSkipLogged)
            {
                _recoverSkipLogged = true;
                Heartbeat("PAUSE_RECOVER", "skip reason=pause-active-or-unconfirmed (no ESC)");
            }
            return;
        }
        // v0.33.0 (review: RecoverPaused too broad): the recovery exists for ONE situation - the game paused itself
        // when it lost focus (alt-tab) and did not resume. Any other timeScale==0 state (scroll/talent pickers,
        // reward and map panels, story pauses - only shops are recognised by name) belongs to the game, and an ESC
        // there closes or opens the wrong panel. Only tap when a focus loss happened during this frozen episode or
        // up to AltTabWindow seconds before it began.
        bool afterAltTab = _lastFocusLossAt >= 0f && Math.Abs(_lastFocusLossAt - _frozenSince) <= AltTabWindow;
        if (!afterAltTab)
        {
            if (!_recoverSkipLogged)
            {
                _recoverSkipLogged = true;
                Heartbeat("PAUSE_RECOVER", "skip reason=not-after-focus-loss (a game-owned pause; not tapping ESC)");
            }
            return;
        }
        if (now - _lastRecover < 5f) return;
        _lastRecover = now;
        _lastFocusLossAt = -1f; // At most one recovery attempt per focus loss.
        bool ok = NativeInput.KeyTap(0x1B);   // VK_ESCAPE
        Heartbeat("PAUSE_RECOVER", $"esc-tap reason=ts0-not-resuming pausedPanel={panel} ok={ok} " +
            $"focused={focused} menu={_menuOpen} frozen={now - _frozenSince:F1}s ts={ts:F2}");
    }

    /// <summary>
    /// v0.33.2: use the enabled-form registry keyed by UIName, not the loaded-form cache keyed by UIPath or the
    /// stale CurUIName string. Read-only current-build evidence: docs/evidence/shop-registry-evidence.md.
    /// </summary>
    private static string _lastShopVisibility;
    private static string _lastShopStateName;
    private static string _lastShopQuery;
    private static int _shopStateLogs;

    private static void ShopTick()
    {
        bool open = false, visible = false;
        string name = "", state = "closed", query = "ok";
        try
        {
            // Use the registry maintained by BaseUIForm.OnEnable/OnDisable, keyed by UIName, not UIPath.
            // Read fresh each frame; never retain a Unity object across scene changes.
            var manager = UI.CUIManagerInstance.Instance;
            var panels = manager != null ? manager.DictAllUITransform : null;
            if (panels == null)
            {
                open = true;
                state = "unknown";
                query = manager == null ? "manager-missing" : "registry-missing";
            }
            else
            {
                foreach (var entry in panels)
                {
                    if (!IsShopPanel(entry.Key)) continue;
                    var panel = entry.Value;
                    if (panel == null || !panel.gameObject.activeInHierarchy) continue;
                    name = entry.Key;
                    open = visible = true;
                    state = "shown";
                    break;
                }
            }
        }
        catch (Exception e)
        {
            // Uncertainty blocks synthetic input but is not proof of a visible shop. Keep the user's
            // diagnostic menu accessible rather than requiring ESC -> Settings to change a stale name.
            open = true;
            visible = false;
            state = "unknown";
            query = "query-error:" + e.GetType().Name;
        }

        bool changed = open != _shopOpen;
        _shopVisible = visible;
        _shopOpen = open;
        if (visible) _shopName = name;
        if (state != _lastShopVisibility || name != _lastShopStateName || query != _lastShopQuery)
        {
            _lastShopVisibility = state;
            _lastShopStateName = name;
            _lastShopQuery = query;
            if (_shopStateLogs < 40 && ShouldLog("SHOP_STATE", 1.0))
            {
                _shopStateLogs++;
                Heartbeat("SHOP_STATE", $"panel='{name}' visible={state} shop={open} menuSuppressed={visible} query={query} src=enabled-registry");
            }
        }
        if (changed)
            Heartbeat(open ? "SHOP_OPEN" : "SHOP_CLOSE",
                $"panel='{(visible ? name : _shopName)}' src=CUIManager.enabled-registry visible={state} query={query}");
    }

    /// <summary>v0.14.1 (A): does this UI panel name belong to a shop/merchant panel?</summary>
    private static bool IsShopPanel(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.IndexOf("shop", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("peddler", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("trade", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>v0.7.6: the native mouse-message accounting (forwarded vs swallowed + the last message).</summary>
    private static string MouseStats()
    {
        int f = ImGuiBackend.MouseForwarded(), s = ImGuiBackend.MouseSwallowed(), last = ImGuiBackend.LastMouseMsg();
        return $"forward={f} swallow={s} last={(last == 0 ? "none" : MsgName(last))}";
    }

    private static string MsgName(int msg)
    {
        switch (msg)
        {
            case 0x0200: return "WM_MOUSEMOVE";
            case 0x0201: return "WM_LBUTTONDOWN";
            case 0x0202: return "WM_LBUTTONUP";
            case 0x0204: return "WM_RBUTTONDOWN";
            case 0x0205: return "WM_RBUTTONUP";
            case 0x0207: return "WM_MBUTTONDOWN";
            case 0x0208: return "WM_MBUTTONUP";
            case 0x020A: return "WM_MOUSEWHEEL";
            case 0x020B: return "WM_XBUTTONDOWN";
            case 0x020C: return "WM_XBUTTONUP";
            case 0x02A3: return "WM_MOUSEHWHEEL";
            default: return "0x" + msg.ToString("X4");
        }
    }

    private static bool SafeMouseDown(int button) { try { return Input.GetMouseButton(button); } catch { return false; } }
    private static string MousePos() { try { var p = Input.mousePosition; return $"({p.x:F0},{p.y:F0})"; } catch { return "?"; } }
    private static string CursorLock() { try { return Cursor.lockState.ToString(); } catch { return "?"; } }
    private static string CursorVisible() { try { return Cursor.visible ? "true" : "false"; } catch { return "?"; } }

    // The game initializes IsShowPausePanel to true. It decides whether to open ESC on
    // the next pause. Only the actual form can prove that ESC is currently visible.
    // See combat-0521-evidence.md. Read once per Drive, never per pellet.
    private static void RefreshPausePanel()
    {
        PauseVisible = false;
        _pauseKnown = false;
        try
        {
            var manager = UI.CUIManagerInstance.Instance;
            if (manager == null) return;
            if (string.IsNullOrEmpty(_pauseFormPath)) _pauseFormPath = global::UIFormName.PCESCSETTING_PANEL;
            if (string.IsNullOrEmpty(_pauseFormPath)) return;
            var ui = manager.GetBaseUIFormByPath(_pauseFormPath);
            PauseVisible = ui != null && ui.gameObject.activeInHierarchy;
            _pauseKnown = true;
        }
        catch (Exception ex)
        {
            // While the UI is being rebuilt the simulation clock and the enabled-form
            // registry still guard input. Never attempt pause recovery on an unknown form.
            if (ShouldLog("PAUSE_UI", 15)) Heartbeat("PAUSE_UI", "unknown " + ex.GetType().Name);
        }
    }

    private static string PauseAsking()
    {
        try { return GameApi.I(GameApi.GetStatic("PCPauseManager", "AskingForPause")).ToString(); }
        catch { return "?"; }
    }

    /// <summary>v0.7.4 (item D3): drop a bind capture from the tick (focus loss, pause) and log why.</summary>
    private static void CancelCapture(string reason)
    {
        if (_capture == null) return;
        Heartbeat("CAPTURE", $"off reason={reason} (was '{_capture}')");
        _capture = null;
        ImGuiBackend.SetMousePassthrough(false);   // FocusTick() re-asserts the policy on the next line
    }

    internal static void StartCapture(string which)
    {
        if (!_menuOpen || !SafeFocused() || ShopOpen || Time.timeScale <= 0f) return;
        _capture = which;
        // v0.7.1: let mouse messages through to Unity while capturing, otherwise the native WndProc swallows
        // them (ImGui owns the mouse while the panel is open) and a side-button click can never be seen.
        ImGuiBackend.SetMousePassthrough(true);
        Heartbeat("BIND_CAPTURE", $"{which}: press any key or mouse button (Esc cancels); native mouse passthrough ON");
    }

    /// <summary>
    /// Reads the capture input in the tick (never in OnGUI): the next key/mouse press becomes the bind.
    /// Escape cancels. The resolved token is written to the config and logged with its source.
    /// </summary>
    private static void CaptureTick()
    {
        if (_capture == null) return;
        _captureFrame = Time.frameCount;
        if (!_menuOpen || !SafeFocused() || ShopOpen || Time.timeScale <= 0f) { CancelCapture("unavailable"); return; }
        try
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _capture = null;
                ImGuiBackend.SetMousePassthrough(false);
                Heartbeat("BIND_CAPTURE", "cancelled (passthrough OFF)");
                return;
            }
            var token = Binds.Capture(ImGuiBackend.MouseDownMask(), out var source);
            if (token == null) return;
            string which = _capture;
            bool keyboardOnly = which == "menu" || which == "menufb" || which == "recycle" || which == "auto" || which == "flight";
            // v0.33.0 (review: menu key could become Mouse0): the menu keys and the recycle key are KEYBOARD keys
            // (Settings parses them as UnityEngine.KeyCode) - a mouse button there would toggle the panel / fire the
            // recycle on every click. A mouse press is ignored and the capture keeps waiting for a key.
            if (keyboardOnly && Binds.IsMouseToken(token))
            {
                HeartbeatThrottled("BIND_CAPTURE", $"{which}: mouse button '{token}' ignored (keyboard keys only; Esc cancels)", 1.0);
                return;
            }
            if (which == "aim") Settings.AimBind.Value = token;
            else if (which == "autofire") Settings.AutoFireBind.Value = token;
            else if (which == "bhop") Settings.BhopBind.Value = token;          // v0.24.0: 连跳绑定
            else if (which == "recycle") Settings.RecycleKey.Value = token;     // v0.25.0: 回收按键
            else if (which == "auto") Settings.AutoCombatKey.Value = token;
            else if (which == "flight") Settings.FlightKey.Value = token;
            else if (which == "menu") Settings.MenuKey.Value = token;
            else if (which == "menufb") Settings.MenuKeyFallback.Value = token;
            else Heartbeat("BIND_CAPTURE", $"{which}: unknown capture target, nothing written");
            _capture = null;
            ImGuiBackend.SetMousePassthrough(false);
            Heartbeat("BIND_CAPTURE", $"{which} -> {Binds.Label(token)} (token='{token}', source={source}) passthrough OFF");
        }
        catch (Exception e)
        {
            _capture = null;
            ImGuiBackend.SetMousePassthrough(false);
            Heartbeat("BIND_CAPTURE_ERR", e.GetType().Name + ": " + e.Message);
        }
    }

    private static DateTime _lastConfigReloadUtc;

    /// <summary>T4: pick up external edits of the config file, checked at most once per second; log every changed
    /// key. v0.33.0: the file is re-parsed only when its write time or length changed (it used to be re-read and
    /// re-parsed every second unconditionally).</summary>
    private static void ConfigTick()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastConfigReloadUtc).TotalSeconds < 1.0) return;
        _lastConfigReloadUtc = now;
        try
        {
            if (!Settings.FileChanged()) return;
            var changed = Settings.Reload();
            if (changed.Count > 0) Heartbeat("CONFIG_RELOAD", string.Join(", ", changed));
        }
        catch (Exception e)
        {
            HeartbeatThrottled("CONFIG_RELOAD_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    internal static string SafeScene() { try { return SceneManager.GetActiveScene().name; } catch { return "?"; } }
    private static int SafeSceneHandle() { try { return SceneManager.GetActiveScene().handle; } catch { return 0; } }
    internal static bool SafeFocused() { try { return Application.isFocused; } catch { return false; } }
}

using System;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.6.0/v0.6.1 — the auto trigger. While armed (Hold: the bind held; Toggle: latched) and the shared aim solution
/// says a shot would land, it holds the LEFT MOUSE BUTTON down.
///
/// v0.34.0 — rebuilt on the shared <see cref="AimSolution"/> (docs/evidence/silent-tracking-evidence.md §6,
/// GRMod/reference/docs/README.md §5-§6). What changed and why:
/// <list type="bullet">
/// <item><b>Its own target.</b> The trigger's arm state is polled first (<see cref="PollArm"/>) and makes the aim
/// engine SELECT even when the aim bind is not held - up to v0.33.x the trigger only worked while the pull was
/// engaged (it read <c>aim.Active</c>, which was the aim bind).</item>
/// <item><b>The error of the actual shot.</b> The angle/pixel gates measure the crosshair against
/// <see cref="AimSolution.AimFrom"/> from the camera - the live anchor plus the intercept lead when Aim/PredictLead is
/// on - i.e. exactly the point the pull steers to and the bullet must reach. They used to measure the RAW point with
/// the tick's angle while the pull aimed at a lead point: on a moving target the two could never agree.</item>
/// <item><b>Settle bound to identity.</b> The continuous on-target timer belongs to (LevelEpoch, target id,
/// solution generation, weapon sid); any change restarts it, so a target switch / aim-part switch / weapon switch can
/// never inherit a "settled" state from the previous one (reference README §5, row 3).</item>
/// <item><b>联动开火 (AutoFire/LinkFire).</b> When 静默自瞄 would redirect the shot (<see cref="SilentAim.Covers"/>) or
/// 子弹追踪 would carry it (<see cref="BulletTracking.Covers"/>) - the SAME predicates the shot hooks apply - the
/// crosshair gates and the settle delay are skipped: the shot lands wherever the crosshair is.</item>
/// <item><b>Fresh or nothing.</b> A solution older than <see cref="AimSolution.Ttl"/> (or from another level) is no
/// target; the panel / shop being open releases like a pause does.</item>
/// </list>
/// Everything that keeps a synthesised click safe is unchanged: the watchdog runs first, every release path
/// (trigger off / not in level / pause / focus loss / death / level change / no target / blocked / error) still
/// releases, the button is re-asserted every 0.5 s, and a physically held left button is handed over instead of being
/// cancelled. v0.35.0: the max-hold cap (AutoFire/MaxHoldMs, AutoFire/RageMaxHoldMs) is GONE - the user's decision:
/// with the release paths above nothing can keep the button down, and the cap only ever cut a live fight
/// (docs/evidence/absorb-weakspot-shield-evidence.md §5). 自动战斗 (Eff.Auto) arms the trigger without its bind.
///
/// Input route: synthesised input (SendInput, mouse_event fallback) — `dump.cs` has no public "press fire" entry on
/// `HeroAttackCtrl`, so the game's own ammo / reload / cooldown logic applies. `HeroAttackCtrl.IsFire` is logged as
/// proof that the click arrived.
///
/// v0.36.5 — a weapon switch (1/2, wheel) while the button is held. The game starts a weapon's fire only on a
/// button-DOWN edge (<c>WeaponShotBaseLogic.OnFire</c> → <c>PCStartFire</c>); the new weapon never gets one from a
/// button that stays down, so it fired nothing until a release (docs/evidence/weapon-switch-bosscg-fast-evidence.md
/// Part A). The trigger now lets go when <c>HeroEquipWeapon.CurWeaponSid</c> changes under a hold, presses again
/// <see cref="SwitchGapS"/> later, and repeats that (bounded) if <c>IsFire</c> has not come back.
///
/// v0.37.5 — 獒乌「精英双持」 (docs/evidence/dual-wield-evidence.md). While dual wielding the game fires one gun per key:
/// 开火 and 武器技能 (the right button by default) each fire one of the two guns, whichever 双持开火模式 (默认 / 反转) is
/// set. With <c>AutoFire/DualWield</c> (自动战斗: always) the trigger therefore ALSO holds the right button while it fires
/// and <see cref="DualWield.Active"/> is true, so both guns fire. The right button follows the left one exactly: pressed
/// with it (or the frame the dual wield starts), re-asserted with it, released by every release path - and released the
/// frame the dual wield ends, because outside it the right button opens the sight. A right button the PLAYER holds
/// (native classifier, untagged WM_RBUTTON*) already fires the off-hand gun: it is never synthesised over and is handed
/// over instead of cancelled; without the classifier (old native DLL) the right button is never synthesised.
/// </summary>
internal sealed class AutoFireFeature
{
    private const float SwitchGapS = 0.12f;      // up -> down gap: both edges must land in different frames
    private const float SwitchVerifyS = 0.35f;   // after the re-press HeroAttackCtrl.IsFire must be true by then
    private const int SwitchPresses = 3;         // presses per switch (the first + 2 retries if one is swallowed)
    private const float SwitchWindowS = 3f;      // a switch still unresolved after this long is forgotten

    private readonly AimFeature _aim;
    private bool _latched;
    private bool _armed;
    private int _armFrame = -1;
    private bool _firing;
    private float _lastPress;
    // v0.7.4 (item C): the settle timer. `_onTargetSince` is the time the FIRE-TIME gate started holding; any
    // off-target / blocked / released frame resets it, so the trigger cannot fire mid-travel.
    // v0.34.0: it belongs to `_settleKey`; a different key restarts it.
    private float _onTargetSince = -1f;
    private (int epoch, int target, int gen, int sid, int item) _settleKey = (-1, -1, -1, int.MinValue, 0);
    private float _lastWaitLog;
    private float _lastBlockLog;
    // v0.14.0 (C): the scene epoch the last hold belonged to (a hold never survives a level change).
    private int _lastEpoch = -1;
    private string _via = "-";
    // v0.36.5: the weapon the button went down with, and the switch being handled (_switchAt < 0: none).
    private int _heldSid = -1, _heldItem;
    private int _armEpoch = -1;
    private string _armBind;
    private float _rearmAt;                      // no new press before this (after a switch release)
    private float _switchAt = -1f;
    private int _switchFrom = -1, _switchTo = -1, _switchTries;
    private float _verifyAt = -1f;               // > 0: check IsFire at this time
    // v0.37.5: the right button held for the off-hand gun, and the last reason it was not (one line per change).
    private bool _dualHeld;
    private string _dualSkip;

    public AutoFireFeature(AimFeature aim) { _aim = aim; }

    public bool Firing => _firing;

    /// <summary>v0.34.1: the last press route (crosshair / silent / track / rage, "-" before the first press).</summary>
    public string Via => _via;

    /// <summary>v0.34.0: the trigger is armed this frame (enabled + bind held / latched; v0.35.0: or 自动战斗).</summary>
    public bool Armed => _armed;

    /// <summary>
    /// v0.34.0 — read the arm state ONCE per frame. It runs before <see cref="AimFeature.Tick"/> (the aim engine
    /// selects for an armed trigger) and again from <see cref="Tick"/> (no-op the second time): a Toggle bind's
    /// key-down edge must never be consumed twice in one frame.
    /// </summary>
    public void PollArm()
    {
        try
        {
            int f = Time.frameCount;
            if (f == _armFrame) return;
            _armFrame = f;
            if (Settings.Enabled.Value && Plugin.InLevel) Binds.SamplePhysicalButtons();
            string key = Settings.AutoFireBind.Value;
            bool enabled = Settings.Enabled.Value && Settings.AutoFireEnable.Value;
            if (_armEpoch != Plugin.LevelEpoch || !enabled || _armBind != key)
            {
                _latched = false;
                _armEpoch = Plugin.LevelEpoch;
                _armBind = key;
            }
            if (!Settings.Enabled.Value || !Plugin.InLevel || Plugin.MenuOpen || Plugin.ShopOpen ||
                Plugin.CapturedInput || !Plugin.SafeFocused() || Time.timeScale <= 0f)
            {
                _latched = _armed = false;
                return;
            }
            bool bind = enabled && !Eff.Auto && Binds.Trigger(key, Settings.AutoFireTriggerMode.Value, ref _latched);
            if (Eff.Auto) _latched = false;
            _armed = bind || Eff.Auto;
        }
        catch { _armed = _latched = false; }
    }

    /// <summary>v0.7.5 (item 2): the live settle state for the panel - "ready" or "settle x/150ms".
    /// v0.24.0: in rage mode the target delay is `AutoFire/RageSettleMs` (default 0, so "ready" at once).
    /// v0.34.0: a linked shot (静默 / 追踪) needs no settle. v0.34.1: the route is its own field (<see cref="Via"/>).</summary>
    public string SettleText()
    {
        try
        {
            float need = SettleMsFor(IsRage(), _via);
            if (need <= 0f) return "ready (no delay)";
            if (_onTargetSince < 0f) return $"waiting {need:F0}ms";
            float held = (Time.realtimeSinceStartup - _onTargetSince) * 1000f;
            return held >= need ? "ready" : $"settle {held:F0}/{need:F0}ms";
        }
        catch { return "?"; }
    }

    /// <summary>v0.7.4 (item D1): release the synthetic button and clear the settle timer from outside the
    /// tick (focus loss, pause, capture start) - a held synthetic button must never survive a focus change.</summary>
    public void ForceRelease(string reason)
    {
        _armed = _latched = false;
        _switchAt = _verifyAt = -1f;
        _rearmAt = 0f;
        _onTargetSince = -1f;
        Release(reason);
    }

    public void Tick()
    {
        try
        {
            Watchdog();   // v0.14.0 (C): fail-safe FIRST, so no early return can skip it
            if (Settings.Enabled.Value && Plugin.InLevel) DualWield.Tick();              // v0.37.5: DUAL_WIELD on/off as it happens
            PollArm();    // no-op when Drive already polled this frame

            if (!_armed) { Reset(); Release("trigger off"); return; }
            if (!Plugin.InLevel) { Reset(); Release("not in level"); return; }
            if (Time.timeScale <= 0f) { Reset(); Release("paused"); return; }
            if (!Plugin.SafeFocused()) { Reset(); Release("focus-lost"); return; }
            if (Extra.HeroDead || !global::HeroCtrlMgr.HeroLive()) { ForceRelease("hero dead"); return; }
            if (global::HeroCameraName.HeroCameraManager.InCG) { ForceRelease("cutscene"); return; }
            // v0.34.0: the same "the player is using the mouse for something else" guards as the pull.
            if (Plugin.MenuOpen) { Reset(); Release("menu-open"); return; }
            if (Plugin.ShopOpen) { Reset(); Release("shop-open"); return; }
            if (Eff.FireNeedAimBind && !Binds.Down(Settings.AimBind.Value)) { Reset(); Release("aim bind not held"); return; }

            float now = Time.realtimeSinceStartup;
            int item = BulletSpeed.CurrentWeaponId();
            if (SwitchCheck(now, item)) return;   // v0.36.5: a weapon switch under the hold released; re-press below
            var sol = _aim.Solution;
            if (sol == null || !sol.Fresh(now)) { Reset(); Release("no target"); return; }

            // v0.34.0: the settle timer belongs to ONE (level, target, generation, weapon).
            var key = (sol.Epoch, sol.TargetId, sol.Generation, sol.WeaponKey, item);
            if (key != _settleKey) { _settleKey = key; _onTargetSince = -1f; }

            // v0.24.0: MaxRange stays in EVERY mode (v0.35.0: 自动战斗 uses the selection range, Eff.FireRange).
            if (!float.IsFinite(sol.Distance) || !float.IsFinite(Eff.FireRange) || sol.Distance > Eff.FireRange) { _onTargetSince = -1f; if (_firing) Release($"range={sol.Distance:F1}m"); return; }

            // v0.7.4 (item B) / v0.32.0 (review #8): the COVER gate is the trigger's own strict, fail-closed ray for
            // the chosen target (PullEngine.Acquire), published in the solution. A blocked frame resets the settle.
            // v0.35.0: a shield of the target (or of anyone) in front of the aim point is a block too
            // (losBlockedBy=shield:<collider>), so no shot is wasted on it.
            if (Eff.FireVisible && !sol.LosClear)
            {
                _onTargetSince = -1f;
                Release("blocked");
                if (now - _lastBlockLog >= 1f)
                {
                    _lastBlockLog = now;
                    Plugin.Heartbeat("AUTOFIRE_BLOCKED", $"losBlockedBy={sol.LosBlock ?? "?"} target={sol.TargetId} gen={sol.Generation}");
                }
                return;
            }

            if (!ShotError(sol, now, out var camPos, out var camFwd, out var aim, out float ang, out float px, out var lead))
            {
                _onTargetSince = -1f;
                Release("no-camera");
                return;
            }

            bool rage = IsRage();   // v0.24.0: the rage branch skips both accuracy gates
            string via = null;
            if (rage) via = "rage";
            else if (Eff.LinkFire)
            {
                if (SilentAim.Covers(sol, camPos, camFwd, aim, now, out _)) via = "silent";
                else if (BulletTracking.Covers(sol, camPos, camFwd, aim, now, out _)) via = "track";
            }

            if (via == null)
            {
                // Acquire gate (the wide one): is the trigger interested at all?
                float radius = UiScale.S(Settings.AutoFirePixelRadius.Value);
                bool onTarget = ang <= Settings.AutoFireAngle.Value || px <= radius;
                if (!onTarget) { _onTargetSince = -1f; if (_firing) Release($"off-target angle={ang:F2}deg px={px:F0}(limit {radius:F0})"); return; }
                // v0.7.4 (item C): the FIRE-TIME gate, tighter, and it must hold CONTINUOUSLY for SettleMs - this is
                // what stops a single-shot weapon from firing while the pull is still travelling to the target.
                float fireAng = Mathf.Max(0.05f, Settings.AutoFireFireMaxAngle.Value);
                float firePx = UiScale.S(Settings.AutoFireFirePixelRadius.Value);
                if (!(ang <= fireAng || px <= firePx))
                {
                    _onTargetSince = -1f;
                    if (_firing) Release($"waiting angle={ang:F2}deg px={px:F0}(limit {fireAng:F2}deg/{firePx:F0}px)");
                    return;
                }
                via = "crosshair";
            }

            if (_onTargetSince < 0f) _onTargetSince = now;
            float held = (now - _onTargetSince) * 1000f;
            float need = SettleMsFor(rage, via);
            if (!float.IsFinite(need) || held < need)
            {
                if (now - _lastWaitLog >= 1f)
                {
                    _lastWaitLog = now;
                    Plugin.Heartbeat("AUTOFIRE_WAIT", $"settle={held:F0}/{need:F0}ms angle={ang:F2}deg px={px:F0} " +
                        $"target={sol.TargetId} gen={sol.Generation} via={via}");
                }
                Release("settling");
                return;
            }

            if (!_firing && now < _rearmAt) return;   // v0.36.5: keep the switch release's up edge in its own frame
            Fire(sol, via, ang, px, held, lead, item);
        }
        catch (Exception e)
        {
            ForceRelease("error");
            Plugin.HeartbeatThrottled("AUTOFIRE_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    private void Reset() { _onTargetSince = -1f; }

    /// <summary>
    /// v0.36.5 — the weapon switch under a hold (class summary). True when this tick released the button: either the
    /// current weapon is not the one the button went down with, or the re-press after a switch has not brought
    /// <c>HeroAttackCtrl.IsFire</c> back within <see cref="SwitchVerifyS"/> (at most <see cref="SwitchPresses"/>
    /// presses per switch). The new press goes through every normal gate, no sooner than <see cref="SwitchGapS"/> later.
    /// </summary>
    private bool SwitchCheck(float now, int item)
    {
        if (_switchAt >= 0f && now - _switchAt > SwitchWindowS) EndSwitch(now, "expired");
        if (!_firing) return false;

        int sid = CurrentSid();
        bool swapped = item > 0 && _heldItem > 0 && item != _heldItem;
        if (_heldItem <= 0 && item > 0) _heldItem = item;
        if (swapped || (sid > 0 && _heldSid > 0 && sid != _heldSid))
        {
            _switchFrom = _heldSid;
            _switchTo = sid;
            _switchAt = now;
            _switchTries = 0;
            _rearmAt = now + SwitchGapS;
            _onTargetSince = -1f;
            Plugin.Heartbeat("AUTOFIRE_SWITCH", $"release sid={_switchFrom}->{sid} item={_heldItem}->{item} gameIsFire={GameIsFire()} " +
                $"(a held button is no fire edge for the new weapon; re-press in {SwitchGapS * 1000f:F0}ms)");
            Release("weapon-switch");
            return true;
        }

        if (_verifyAt > 0f && now >= _verifyAt)
        {
            _verifyAt = -1f;
            int fire = IsFireNow();
            if (fire != 0) { EndSwitch(now, fire > 0 ? "resumed" : "unknown"); return false; }
            if (_switchTries >= SwitchPresses) { EndSwitch(now, "not-resumed"); return false; }
            _rearmAt = now + SwitchGapS;
            Release("weapon-switch-retry");
            return true;
        }
        return false;
    }

    /// <summary>v0.36.5: the switch is resolved (or given up); one line, then it is forgotten.</summary>
    private void EndSwitch(float now, string outcome)
    {
        if (_switchAt < 0f) return;
        Plugin.Heartbeat("AUTOFIRE_SWITCH", $"done outcome={outcome} sid={_switchFrom}->{_switchTo} tries={_switchTries} " +
            $"afterMs={(now - _switchAt) * 1000f:F0}");
        _switchAt = -1f;
        _verifyAt = -1f;
    }

    /// <summary>v0.36.5: <c>HeroEquipWeapon.CurWeaponSid</c> (static int, api-27663057:1418; the key BulletSpeed uses),
    /// -1 when unreadable.</summary>
    private static int CurrentSid()
    {
        try { return global::HeroEquipWeapon.CurWeaponSid; } catch { return -1; }
    }

    /// <summary>v0.36.5: <c>HeroAttackCtrl.IsFire</c> (RVA 0xD66C30: an attack skill is firing now) as 1 / 0,
    /// -1 when unreadable.</summary>
    private static int IsFireNow()
    {
        try { return global::HeroAttackCtrl.IsFire ? 1 : 0; } catch { return -1; }
    }

    /// <summary>
    /// v0.34.0 — the error the shot would have NOW: the crosshair (main camera forward, the shot camera of
    /// GetSceneCenterPosition in first person) against <see cref="AimSolution.AimFrom"/> from the camera, as an angle
    /// and as a screen-pixel distance on the camera that renders the view (TPS: TpsCameraCom). A point behind the
    /// camera is 9999 px.
    /// </summary>
    private static bool ShotError(AimSolution sol, float now, out Vector3 camPos, out Vector3 camFwd, out Vector3 aim,
                                  out float ang, out float px, out AimSolution.Lead lead)
    {
        camPos = default; camFwd = Vector3.forward; aim = default; ang = 180f; px = 9999f; lead = default;
        var t = PullEngine.CameraTransform();
        if (t == null) return false;
        camPos = t.position;
        camFwd = t.forward;
        aim = sol.AimFrom(camPos, now, 0f, out lead);
        Vector3 to = aim - camPos;
        if (!Ballistics.Finite(to) || !Ballistics.Finite(camFwd) || to.sqrMagnitude <= 1e-6f) return false;
        ang = Vector3.Angle(camFwd, to);
        if (!float.IsFinite(ang)) return false;
        try
        {
            var cam = PullEngine.ProjectionCamera();
            if (cam != null)
            {
                var vp = cam.WorldToViewportPoint(aim);
                if (vp.z > 0f)
                {
                    float dx = vp.x - 0.5f, dy = vp.y - 0.5f;
                    px = Mathf.Sqrt(dx * dx + dy * dy) * Screen.height;
                }
            }
        }
        catch { px = 9999f; }
        return true;
    }

    /// <summary>
    /// v0.14.0 (C) — the fail-safe watchdog. Runs at the top of every tick, before any gate, so an early
    /// return can never skip it:
    ///  * a synthetic button still down while nothing is firing (the guards released us because there is no
    ///    target / no level / pause / focus loss) is forced up and logged
    ///    <c>AUTOFIRE_STUCK released after N ms</c>;
    ///  * a hold never survives a scene (level) change.
    /// v0.35.0: the max-hold release (AutoFire/MaxHoldMs, rage: AutoFire/RageMaxHoldMs) is removed (user decision);
    /// the two checks above are identical in every mode.
    /// </summary>
    private void Watchdog()
    {
        try
        {
            if (Plugin.LevelEpoch != _lastEpoch)
            {
                _lastEpoch = Plugin.LevelEpoch;
                _switchAt = _verifyAt = -1f;
                _rearmAt = 0f;
                _onTargetSince = -1f;
                if (_firing) Release("level-change");
            }

            if (!_firing)
            {
                // Our state says "up": if the injected button is somehow still down, force it up and prove it.
                if (NativeInput.LeftIsDown)
                {
                    float held = NativeInput.LeftHeldMs;
                    NativeInput.LeftButton(false);
                    Plugin.Heartbeat("AUTOFIRE_STUCK",
                        $"released after {held:F0} ms (our state said up; the injected left button was still down)");
                }
            }
            // v0.37.5: the same for the off-hand right button.
            if (!_dualHeld && NativeInput.RightIsDown)
            {
                float held = NativeInput.RightHeldMs;
                NativeInput.RightButton(false);
                Plugin.Heartbeat("AUTOFIRE_STUCK",
                    $"released after {held:F0} ms (our state said up; the injected right button was still down)");
            }
        }
        catch { }
    }

    /// <summary>v0.24.0: `AutoFire/RageMode` - the rage trigger (no acquire/fire accuracy gates).</summary>
    private static bool IsRage()
    {
        try { return Settings.AutoFireRageMode.Value; }
        catch { return false; }
    }

    /// <summary>v0.24.0: the settle delay (ms) - rage uses `AutoFire/RageSettleMs` (default 0), otherwise the
    /// existing `AutoFire/SettleMs`. v0.34.0: a shot carried by 静默自瞄 / 子弹追踪 needs no settle (it is not
    /// waiting for the pull). Callers own the error handling (Tick/SettleText already catch).</summary>
    private static float SettleMsFor(bool rage, string via)
    {
        if (rage) return Mathf.Max(0f, Settings.AutoFireRageSettleMs.Value);
        if (via == "silent" || via == "track") return 0f;
        return Mathf.Max(0f, Settings.AutoFireSettleMs.Value);
    }

    private void Fire(AimSolution sol, string via, float angle, float px, float settledMs, AimSolution.Lead lead, int item)
    {
        bool fresh = !_firing;
        _via = via;
        // Re-assert the button every 0.5 s so a consumed click cannot leave us "firing" without the game seeing it.
        if (_firing && Time.realtimeSinceStartup - _lastPress < 0.5f) { DualSync(false); return; }   // v0.37.5: every firing tick
        _lastPress = Time.realtimeSinceStartup;
        bool ok = NativeInput.LeftButton(true);
        if (!ok)
        {
            Reset();
            Release("error");
            _rearmAt = _lastPress + SwitchGapS;
            if (Plugin.ShouldLog("AUTOFIRE_REFUSED", 2)) Plugin.Heartbeat("AUTOFIRE_REFUSED", "left press failed");
            return;
        }
        _firing = true;
        if (fresh) _heldItem = item;
        DualSync(true);   // v0.37.5: the off-hand gun's button goes down / is re-asserted with the left one
        if (fresh || _heldSid <= 0) _heldSid = CurrentSid();   // v0.36.5: the weapon this down edge belongs to
        if (fresh && _switchAt >= 0f)
        {
            _switchTries++;
            _verifyAt = _lastPress + SwitchVerifyS;
            Plugin.Heartbeat("AUTOFIRE_SWITCH", $"re-press n={_switchTries} sid={_heldSid} " +
                $"afterMs={(_lastPress - _switchAt) * 1000f:F0} (IsFire checked in {SwitchVerifyS * 1000f:F0}ms)");
        }
        string rageTag = via == "rage" ? " rage=1" : "";   // v0.24.0: only the rage branch tags the press line
        Plugin.Heartbeat(fresh ? "AUTOFIRE" : "AUTOFIRE_HOLD",
            $"{(fresh ? "press" : "re-assert")}{rageTag} via={via} target={sol.TargetId} gen={sol.Generation} part={sol.Part} " +
            $"angle={angle:F2}deg px={px:F0} settled={settledMs:F0}ms lead={lead.Route ?? "-"} t={lead.T * 1000f:F0}ms " +
            $"weaponSid={sol.WeaponKey} gameIsFire={GameIsFire()} input={(ok ? "ok" : "FAILED")}");
    }

    /// <summary>
    /// v0.37.5 — keep the off-hand right button in step with the dual wield while the trigger fires (class summary).
    /// Called on every firing tick; <paramref name="reassert"/> is true on the left button's own (re-)press, which is
    /// when a held right button is re-asserted too. Pressed only while dual wielding with the switch on and the player
    /// NOT holding the right button; let go the moment any of that stops being true.
    /// </summary>
    private void DualSync(bool reassert)
    {
        try
        {
            string skip = null;
            bool dual = DualWield.Active;
            if (!dual) skip = "not-dual";
            else if (!Eff.DualFire) skip = "off";
            else
            {
                int phys = ImGuiBackend.PhysicalRightDown();
                if (phys < 0) skip = "no-native";         // fail closed: cannot tell our button from the player's
                else if (phys > 0) skip = "physical";     // the player's own press already fires the off-hand gun
            }
            if (skip != null)
            {
                if (_dualHeld) ReleaseRight(dual ? skip : "dual-ended", true);
                if (dual && skip != _dualSkip)
                {
                    _dualSkip = skip;
                    Plugin.Heartbeat("AUTOFIRE_DUAL", $"skip reason={skip} dep={DualWield.DeputyId}");
                }
                return;
            }
            _dualSkip = null;
            if (_dualHeld && !reassert) return;
            bool fresh = !_dualHeld;
            bool ok = NativeInput.RightButton(true);
            if (ok) _dualHeld = true;
            if (fresh)
                Plugin.Heartbeat("AUTOFIRE_DUAL", $"press dep={DualWield.DeputyId} curSid={CurrentSid()} " +
                    $"gameIsFire={GameIsFire()} input={(ok ? "ok" : "FAILED")}");
        }
        catch (Exception e)
        {
            ReleaseRight("error", false);
            Plugin.HeartbeatThrottled("AUTOFIRE_ERR", "dual: " + e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>v0.37.5: let go of the off-hand right button - handed over (no RIGHTUP) when the player physically holds
    /// it and <paramref name="canHandOver"/>, exactly like the left button.</summary>
    private void ReleaseRight(string reason, bool canHandOver)
    {
        if (!_dualHeld) return;
        _dualHeld = false;
        if (canHandOver && ImGuiBackend.PhysicalRightDown() == 1 && Plugin.SafeFocused())
        {
            NativeInput.HandOverRight();
            Plugin.Heartbeat("AUTOFIRE_DUAL", $"release reason={reason} handover=physical (player holds RMB; no RIGHTUP sent)");
            return;
        }
        bool ok = NativeInput.RightButton(false);
        Plugin.Heartbeat("AUTOFIRE_DUAL", $"release reason={reason} input={(ok ? "ok" : "FAILED")}");
    }

    private void Release(string reason)
    {
        // v0.32.0 (review #9): if the PLAYER is physically holding the left button, our LEFTUP would cancel their
        // own press (the OS keeps one state bit per button). Hand the button over instead: no LEFTUP, our
        // bookkeeping drops it, and the player's physical release brings it up. Unknown (-1, old native DLL) and
        // "not held" keep the v0.31.0 behaviour. Never on focus loss / pause: the button must come up then.
        bool canHandOver = reason != "focus-lost" && reason != "paused" && reason != "level-change" &&
                           reason != "hero dead" && reason != "error";
        ReleaseRight(reason, canHandOver);   // v0.37.5: the off-hand button never outlives the hold
        if (!_firing) return;
        _firing = false;
        _dualSkip = null;  // v0.37.5: the next hold reports its own skip reason
        _verifyAt = -1f;   // v0.36.5: a pending IsFire check belongs to the hold that just ended
        if (canHandOver && ImGuiBackend.PhysicalLeftDown() == 1 && Plugin.SafeFocused())
        {
            NativeInput.HandOverLeft();
            Plugin.Heartbeat("AUTOFIRE", $"release reason={reason} handover=physical (player holds LMB; no LEFTUP sent)");
            return;
        }
        bool ok = NativeInput.LeftButton(false);
        Plugin.Heartbeat("AUTOFIRE", $"release reason={reason} input={(ok ? "ok" : "FAILED")}");
    }

    /// <summary>`HeroAttackCtrl.IsFire` (public static property) — proof the synthesised click reached the game.</summary>
    private static string GameIsFire()
    {
        int f = IsFireNow();
        return f < 0 ? "?" : f > 0 ? "true" : "false";
    }
}

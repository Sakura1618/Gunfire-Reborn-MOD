using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GRAssist;

// RULE (v0.18.1, every Harmony patch on a game/IL2CPP method - see HookGuard.cs and dgw2_crash.log of
// 2026-10-12): bind by name + EXACT parameter types (never by parameter count) and call HookGuard.Reject()
// before Patch(). The IL2CPP Harmony backend detours the method's NATIVE address and marshals the raw
// arguments into managed objects from the PATCHED method's own parameter list, so patching a folded (ICF
// shared) address feeds the trampoline another method's argument layout; a non-null garbage "object pointer"
// there is a hard AccessViolation, not a managed exception. A null object argument is safe
// (Il2CppObjectPool.Get<T> returns null for IntPtr.Zero), a wrong one is fatal. Declaring a hook parameter as
// IntPtr does NOT help: the marshalling is generated from the patched method, not from the hook.

/// <summary>
/// v0.9.0 - the four S-level features from docs/evidence/feasibility.md: section 1 enemy outline, section 3 custom
/// FOV, section 5 no recoil, section 6 no spread.
///
/// All four default OFF and are opt-in from the panel. Each is reverted on disable, on leaving the level and
/// on the local hero's death, and NONE of them writes the game's settings store (SETTING_KEY_CAMERA_FOV=301
/// stays untouched). Boot safety is unchanged: nothing here runs at load, every entry point is reached
/// through the tick / late hook (both already gated by Plugin.GameReady()), and every body is try/catch'd
/// with rate-limited logs.
/// </summary>
internal static class Extra
{
    // ------------------------------------------------------------------ 1. custom FOV (feasibility 3)
    private static float _origFov = -1f;     // the game's own FOV, captured before our first write
    private static float _lastWrite = -1f;   // what we wrote last frame (to detect the game's own zoom)
    private static bool _adsLogged;

    /// <summary>
    /// Called from the LATE hook - after the game has applied its own FOV/camera update - which is the same
    /// single-writer discipline the pull uses for the rotation. CameraManager.SetMainCameraComFOV
    /// (api-27663057:300) is the game's own "apply an FOV" helper, so the value sticks where a raw
    /// camera.fieldOfView write would be overwritten every frame.
    /// We NEVER write the game's setting (SETTING_KEY_CAMERA_FOV = 301): this is a per-frame call and the
    /// game's own value is restored the moment the feature is disabled or the level changes.
    /// NOTE for the pull: the MouseInput step is converted to pixels with maxPx = cap*dt*Screen.height/fov,
    /// and PullEngine reads cam.fieldOfView - i.e. exactly the EFFECTIVE (overridden) FOV - so the pixel
    /// math stays consistent with the wider/narrower view.
    /// </summary>
    public static void LateApply(string hook)
    {
        try
        {
            if (!Settings.Enabled.Value || !Settings.FovEnable.Value || !Plugin.InLevel || Dead())
            {
                string why = !Settings.Enabled.Value ? "master-off"
                    : !Settings.FovEnable.Value ? "off"
                    : !Plugin.InLevel ? "not-in-level" : "dead";
                if (Settings.FovEnable.Value) Gate("fov", why);
                RevertFov(why);
                return;
            }
            Ungate("fov");
            var cam = CameraManager.MainCameraCom;
            if (cam == null) return;
            float before = cam.fieldOfView;
            if (_origFov < 0f) _origFov = before;

            // The game's own zoom (ADS / sniper scope) must win: if the game moved the FOV away from our last
            // write, do not fight it this frame - otherwise scoped aiming breaks (feasibility 3, risk note).
            if (_lastWrite > 0f && Math.Abs(before - _lastWrite) > 5f)
            {
                if (!_adsLogged)
                {
                    _adsLogged = true;
                    Plugin.Heartbeat("FOV_MODE", "ads=1 gameFov=" + before.ToString("F1") + " ourLast=" +
                        _lastWrite.ToString("F1") + " (the game's zoom wins)");
                }
                return;
            }
            _adsLogged = false;

            float want = Mathf.Clamp(Settings.FovValue.Value, 60f, 140f);
            // v0.33.0 (perf): this runs from each of the three late hooks; once the camera already holds the wanted
            // value this frame, the remaining calls are no-ops instead of three SetMainCameraComFOV calls per frame.
            if (Math.Abs(before - want) < 0.01f) { _lastWrite = before; return; }
            CameraManager.SetMainCameraComFOV(want);
            float after = cam.fieldOfView;
            _lastWrite = after;
            if (Plugin.ShouldLog("FOV_SET", 0.5))
                Plugin.Heartbeat("FOV_SET",
                "want=" + want.ToString("F1") + " wrote=" + want.ToString("F1") + " cameraFov=" + after.ToString("F1") +
                " before=" + before.ToString("F1") + " after=" + after.ToString("F1") +
                " win=" + (Math.Abs(after - want) < 0.5f ? "ours" : "game") + " hook=" + hook);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("FOV_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
    }

    private static void RevertFov(string reason)
    {
        if (_origFov < 0f || _lastWrite < 0f) return;
        try
        {
            CameraManager.SetMainCameraComFOV(_origFov);
            Plugin.Heartbeat("FOV_SET", "reverted to " + _origFov.ToString("F1") + " reason=" + reason);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("FOV_ERR", "revert: " + e.Message, 5.0); }
        _origFov = -1f; _lastWrite = -1f; _adsLogged = false;
    }

    // ------------------------------------------------------------------ 2. no recoil (feasibility 5)
    private static bool _recoilPatched;          // route A bound?
    private static bool _recoilRouteLogged;
    private static float _origRecoilX = float.NaN, _origRecoilY = float.NaN;
    private static bool _recoilZeroed;
    private static int _recoilEpoch = -1;        // v0.14.2 (B): the scene epoch the captured originals belong to

    /// <summary>
    /// ONE toggle (<c>Aim/NoRecoil</c>) drives BOTH paths since v0.21.2:
    /// Route A = a Harmony PREFIX on CameraCtrl.Recoil() (api-27663057:259) that returns false while the toggle
    /// is on: the original never runs, so no recoil state is produced and the revert is simply returning
    /// true again (or un-patching). Route B (best-effort, always on alongside the prefix) writes
    /// RecoilSpeed_X/Y = 0 (api-27663057:240) and restores the captured originals on disable/death/level change.
    /// The prefix remains the reliable path; the write only ever touches a value that DIFFERS.
    /// </summary>
    /// <summary>
    /// v0.14.0 (B): hit counters - is CameraCtrl.Recoil() on the live path?
    /// v0.14.3: CONFIRMED against the decompilation (decompiled-logic.md §3): `CameraCtrl.Recoil` is
    /// <c>void Recoil()</c> with NO parameters, is NOT inlined (Ghidra RVA 0x1E0A390, unique), and has exactly
    /// ONE caller (`CameraCtrl.Update` CALL @ RVA 0x1E0B413). The managed signature therefore matches this
    /// no-arg prefix, and the live log proves it binds and runs (RECOIL_OFF hits rose to 73,871 in the
    /// 02:21-02:50 session). NOTE: `Update` only reaches `Recoil()` while a recoil delta is pending, so
    /// hits=0 at a start scene / with no firing is EXPECTED, not a binding failure.
    /// </summary>
    private static int _recoilHits, _recoilSkips;

    private static bool RecoilPrefix()
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("recoil"); return true; }   // v0.36.1: pass-through during our direct game call
        try
        {
            bool on = Settings.Enabled.Value && Eff.NoRecoil;
            if (!on) { _recoilSkips++; return true; }   // the original runs (the feature is off)
            if (Dead())
            {
                _recoilSkips++;
                if (Plugin.ShouldLog("RECOIL_OFF", 5.0))
                    Plugin.Heartbeat("RECOIL_OFF", "skip reason=dead (the hero is dead; recoil is left alone)");
                return true;
            }
            Ungate("recoil");
            _recoilHits++;
            if (Plugin.ShouldLog("RECOIL_OFF", 5.0))
                Plugin.Heartbeat("RECOIL_OFF",
                $"hits={_recoilHits} skipped={_recoilSkips} (prefix on CameraCtrl.Recoil returned false)");
            return false;                               // skip the original -> no recoil
        }
        catch { return true; }
    }

    public static void PatchRecoil()
    {
        try
        {
            var t = GameApi.T("CameraCtrl");
            // CameraCtrl.Recoil() - 0 parameters, RVA 0x1E0A390 (unique), 1 caller (CameraCtrl.Update).
            var m = HookGuard.Resolve(t, "Recoil", "");
            if (m == null || HookGuard.Reject(m, "CameraCtrl.Recoil/0", "RECOIL_OFF") != null)
                _recoilPatched = false;
            else if (!HookGuard.Claim(m, "gra.assist.norecoil"))
            {
                _recoilPatched = false;
                Plugin.Heartbeat("RECOIL_OFF", "patch skipped: already patched by " + (HookGuard.OwnerOf(m) ?? "?"));
            }
            else
            {
                var harmony = new Harmony("gra.assist.norecoil");
                var pre = new HarmonyMethod(typeof(Extra).GetMethod(nameof(RecoilPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(m, prefix: pre);
                _recoilPatched = true;
            }
        }
        catch (Exception e)
        {
            _recoilPatched = false;
            Plugin.Heartbeat("RECOIL_OFF", "patch failed: " + e.GetType().Name + ": " + e.Message);
        }
        if (!_recoilRouteLogged)
        {
            _recoilRouteLogged = true;
            Plugin.Heartbeat("RECOIL_OFF", _recoilPatched
                ? "route=prefix CameraCtrl.Recoil (skipped entirely while on; revert = prefix returns true)"
                : "route=fallback RecoilSpeed_X/Y=0 (the prefix could not bind; originals restored on disable)");
        }
    }

    /// <summary>
    /// v0.14.0 (B) / v0.14.2 (B) — the DIRECT state write, now driven by the SAME <c>Aim/NoRecoil</c> toggle as
    /// the prefix (v0.21.2 merged the former separate write toggle into it). It is best-effort and only ever
    /// writes a value that DIFFERS: reading is free, writing is not, and a needless write every frame is exactly
    /// the kind of thing that can interact badly with the game's own camera code. The captured originals belong
    /// to ONE CameraCtrl instance and are dropped on a scene change; they are restored when the feature is
    /// disabled, the level changes or the hero dies.
    /// </summary>
    private static void TickRecoilState()
    {
        var t = GameApi.T("CameraCtrl");
        if (t == null) return;
        object inst = null;
        try { inst = GameApi.GetStatic("CameraCtrl", "instance"); } catch { }
        if (inst == null) return;

        // A scene change recreates the game's camera objects: there is nothing to restore on the old one.
        if (Plugin.LevelEpoch != _recoilEpoch)
        {
            _recoilEpoch = Plugin.LevelEpoch;
            _origRecoilX = float.NaN; _origRecoilY = float.NaN;
            _recoilZeroed = false;
        }

        bool on = Settings.Enabled.Value && Eff.NoRecoil && !Dead();
        if (on)
        {
            float x = ToFloat(GameApi.GetInst(inst, "RecoilSpeed_X"));
            float y = ToFloat(GameApi.GetInst(inst, "RecoilSpeed_Y"));
            bool wrote = false;
            if (x != 0f) { if (float.IsNaN(_origRecoilX)) _origRecoilX = x; GameApi.Set(t, "RecoilSpeed_X", 0f, inst); wrote = true; }
            if (y != 0f) { if (float.IsNaN(_origRecoilY)) _origRecoilY = y; GameApi.Set(t, "RecoilSpeed_Y", 0f, inst); wrote = true; }
            _recoilZeroed = true;
            if (wrote)
                if (Plugin.ShouldLog("RECOIL_OFF", 5.0))
                    Plugin.Heartbeat("RECOIL_OFF",
                    "state write speedX=0 speedY=0 (was " + x.ToString("F3") + "/" + y.ToString("F3") + ") prefix=" +
                    (_recoilPatched ? "bound" : "off") + " hits=" + _recoilHits);
        }
        else if (_recoilZeroed)
        {
            // v0.14.2 (B): restore only what we still know (a scene change drops the captured originals).
            if (!float.IsNaN(_origRecoilX)) GameApi.Set(t, "RecoilSpeed_X", _origRecoilX, inst);
            if (!float.IsNaN(_origRecoilY)) GameApi.Set(t, "RecoilSpeed_Y", _origRecoilY, inst);
            _recoilZeroed = false;
            Plugin.Heartbeat("RECOIL_OFF", "state restored speedX=" + _origRecoilX.ToString("F2") +
                " speedY=" + _origRecoilY.ToString("F2"));
            _origRecoilX = float.NaN; _origRecoilY = float.NaN;
        }
    }

    // ------------------------------------------------------------------ 3. no spread (feasibility 6)
    private static int _spreadPatched;
    private static bool _spreadRouteLogged;

    /// <summary>
    /// Harmony POSTFIX on CArgBase.GetSpreadAccuracy / CServerArg.GetSpreadAccuracy (api-27663057:3764 /
    /// 1232536) forcing the result to 0f. Both mirrored copies are patched because which one is on the live
    /// path cannot be proven from the dump; the log names the value we replaced (throttled) so a session can
    /// prove it fires. No game state is mutated.
    /// </summary>
    private static int _spreadHits;

    /// <summary>v0.14.2 (A): "off" / "prefix(hits=N)" / "prefix+write" for the stall snapshot.</summary>
    internal static string RecoilState
    {
        get
        {
            try
            {
                if (!Settings.Enabled.Value || !Eff.NoRecoil) return "off";
                string route = _recoilPatched ? "prefix" : "nostate";
                if (_recoilZeroed) route = _recoilPatched ? "prefix+write" : "write";
                return route + "(hits=" + _recoilHits + ")";
            }
            catch { return "?"; }
        }
    }

    /// <summary>v0.14.2 (A): "off" / "post(hits=N)+dir(hits=M)" for the stall snapshot.</summary>
    internal static string SpreadState
    {
        get
        {
            try
            {
                if (!Settings.Enabled.Value || !Eff.NoSpread) return "off";
                return "post(hits=" + _spreadHits + ")+dir(hits=" + _spreadDirHits + ")";
            }
            catch { return "?"; }
        }
    }

    // v0.32.0 (review #6): both hooks now take the original's `skill` argument (CArgBase.GetSpreadAccuracy(CSkillBase
    // skill) api-27663057:3764; CArgBase.VectorShiftForAttDir(CSkillBase skill, Vector3 vector, Vector3 shift)
    // api-27663057:3797 - Harmony binds hook parameters BY NAME) and only act on the LOCAL player's casts
    // (NoSpreadGate.IsLocal). Up to v0.31.0 they zeroed the spread of every caller of these shared CArgBase helpers.
    private static int _spreadNotLocal;

    private static bool SpreadLocal(object skill)
    {
        if (NoSpreadGate.IsLocal(skill, out var why)) return true;
        _spreadNotLocal++;
        if (Plugin.ShouldLog("SPREAD_ZERO", 5.0))
            Plugin.Heartbeat("SPREAD_ZERO", "skip reason=" + why + " n=" + _spreadNotLocal +
            " (not the local player's cast; game value kept)");
        return false;
    }

    private static void SpreadPostfix(object skill, ref float __result)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("spread"); return; }   // v0.36.1: pass-through during our direct game call
        using var timing = CombatPerf.Measure(CombatPerf.Area.Spread);
        try
        {
            if (!Settings.Enabled.Value || !Eff.NoSpread) return;
            if (Dead())
            {
                if (Plugin.ShouldLog("SPREAD_ZERO", 5.0))
                    Plugin.Heartbeat("SPREAD_ZERO", "skip reason=dead (the hero is dead)");
                return;
            }
            if (!SpreadLocal(skill)) return;
            Ungate("spread");
            float was = __result;
            __result = 0f;
            _spreadHits++;
            if (Plugin.ShouldLog("SPREAD_ZERO", 2.0))
                Plugin.Heartbeat("SPREAD_ZERO", $"hits={_spreadHits} was={was:F4} -> 0 (GetSpreadAccuracy)");
        }
        catch { }
    }

    // ------------------------------------------------------------------ 3b. no spread, direction shift (v0.14.0 B)
    // The live spread is NOT GetSpreadAccuracy (the v0.13.x postfix proves it: `was=0.0000 -> 0`, i.e. the
    // method already returns 0). The fired direction is finally shifted by CArgBase/CServerArg
    // .VectorShiftForAttDir(CSkillBase skill, Vector3 vector, Vector3 shift) (api-27663057:3797 / 1232721), so
    // this prefix returns `vector` unchanged - no shift, i.e. no spread. Revert = return true again.
    private static int _spreadDirHits;
    private static float _spreadDirMax;

    private static bool SpreadDirPrefix(object skill, Vector3 vector, Vector3 shift, ref Vector3 __result)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("spread-dir"); return true; }   // v0.36.1: pass-through during our direct game call
        using var timing = CombatPerf.Measure(CombatPerf.Area.Spread);
        try
        {
            if (!Settings.Enabled.Value || !Eff.NoSpread) return true;
            if (Dead()) return true;
            if (!SpreadLocal(skill)) return true;   // v0.32.0 (review #6): someone else's cast -> the original runs
            Ungate("spread");
            float mag = shift.magnitude;
            if (mag > _spreadDirMax) _spreadDirMax = mag;
            __result = vector;                 // ignore the spread shift entirely
            _spreadDirHits++;
            if (Plugin.ShouldLog("SPREAD_ZERO", 2.0))
                Plugin.Heartbeat("SPREAD_ZERO",
                $"dir hits={_spreadDirHits} shift={mag:F4} maxShift={_spreadDirMax:F4} -> 0 (VectorShiftForAttDir)");
            return false;
        }
        catch { return true; }
    }

    public static void PatchSpread()
    {
        int ok = 0, dirOk = 0;
        try
        {
            var harmony = new Harmony("gra.assist.nospread");
            var post = new HarmonyMethod(typeof(Extra).GetMethod(nameof(SpreadPostfix),
                BindingFlags.Static | BindingFlags.NonPublic));
            var pre = new HarmonyMethod(typeof(Extra).GetMethod(nameof(SpreadDirPrefix),
                BindingFlags.Static | BindingFlags.NonPublic));
            try
            {
                var t = GameApi.T("CArgBase");
                // CArgBase.GetSpreadAccuracy(CSkillBase skill), RVA 0x12EDB80 (unique).
                // v0.18.1: CServerArg.GetSpreadAccuracy (RVA 0x12EF560) is NOT patched any more - that address is
                // a `return 0` stub FOLDED with 52 other methods (53 names share it, script.json), so the
                // patch detoured all of them and the first folded sibling the game called arrived with a
                // different argument layout -> garbage object pointer -> AccessViolation (dgw2_crash.log,
                // 2026-10-12). Nothing is lost: the stub already returns 0 (the v0.14.3 session logged
                // `SPREAD_ZERO hits=137 was=0.0000 -> 0 (GetSpreadAccuracy)`).
                var m = HookGuard.Resolve(t, "GetSpreadAccuracy", "CSkillBase");
                if (m != null && HookGuard.Reject(m, "CArgBase.GetSpreadAccuracy/1", "SPREAD_ZERO") == null &&
                    HookGuard.Claim(m, "gra.assist.nospread"))
                {
                    harmony.Patch(m, postfix: post);
                    ok++;
                }
                // v0.14.3: ONLY CArgBase.VectorShiftForAttDir (RVA 0x12F4890, unique, 150 direct references) is
                // patched. CServerArg.VectorShiftForAttDir (RVA 0x12D95A0) is a `return Vector3.zero`
                // stub whose address is FOLDED with 108 other methods (109 names share it,
                // decompiled-logic.md §2.3), so a patch there would affect all 109 - the same crash class.
                var md = HookGuard.Resolve(t, "VectorShiftForAttDir", "CSkillBase,Vector3,Vector3");
                if (md != null && HookGuard.Reject(md, "CArgBase.VectorShiftForAttDir/3", "SPREAD_ZERO") == null &&
                    HookGuard.Claim(md, "gra.assist.nospread"))
                {
                    harmony.Patch(md, prefix: pre);
                    dirOk++;
                }
            }
            catch (Exception e) { Plugin.HeartbeatThrottled("SPREAD_ZERO_ERR", "CArgBase: " + e.Message, 5.0); }
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("SPREAD_ZERO_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
        _spreadPatched = ok;
        if (!_spreadRouteLogged)
        {
            _spreadRouteLogged = true;
            Plugin.Heartbeat("SPREAD_ZERO", "patched " + ok + "/1 CArgBase.GetSpreadAccuracy (RVA 0x12EDB80) -> forced 0f; " +
                "direction " + dirOk + "/1 CArgBase.VectorShiftForAttDir (RVA 0x12F4890) -> vector unchanged; " +
                "CServerArg.GetSpreadAccuracy (RVA 0x12EF560, 53-method folded stub) and " +
                "CServerArg.VectorShiftForAttDir (RVA 0x12D95A0, 109-method folded stub) NOT patched (v0.18.1)");
        }
    }

    // ------------------------------------------------------------------ 4. enemy outline (feasibility 1)
    private static readonly Dictionary<int, OCMat> _outlined = new();
    private static int _outlineNextSweep;
    private static int _outlineOn, _outlineOff;
    // v0.20.1: deadline for the (expensive) OUTLINE_STATE read-back line - one line per 5 s across all entities,
    // and the string is only built when the deadline has passed (see OutlineOne).
    private static long _outlineStateNext;
    // v0.19.1: the scene epoch (Plugin.LevelEpoch) the four caches below belong to. A change means the scene
    // that owns those OCMat/MaterialCtrl/Material proxies was unloaded - the objects are gone, so the caches are
    // dropped WITHOUT invoking anything on them (DropOutlineCaches).
    private static int _outlineEpoch = -1;
    // v0.19.1: entity ids whose cached proxy was found dead in the revert path (logged once each).
    private static readonly HashSet<int> _outlineGoneLogged = new();

    // v0.18.0: the ORIGINAL "_OutlineWidth" of every material we thicken, read ONCE per MaterialCtrl instance
    // id (mc.GetMatList() -> Material.GetFloat("_OutlineWidth")) and restored on revert - the same read-once
    // discipline the colour revert uses for the game's own outLines cache. Without it, RevertOutLineEffect
    // would restore only the COLOUR and leave our thick width on the material.
    private sealed class OutlineWidths
    {
        public object[] Mats;
        public float[] Orig;      // NaN = the read failed -> never restore that material
        public object Ctrl;       // v0.19.1: the owning MaterialCtrl, so the revert can re-read GetMatList()
    }
    private static readonly Dictionary<int, OutlineWidths> _outlineWidths = new();   // MaterialCtrl instance id -> originals
    private static readonly Dictionary<int, int> _outlineWidthOf = new();            // entity id -> MaterialCtrl instance id

    // v0.19.0: 隔墙可见 - the game's OWN see-through outline (a separate "HideOutLine" shader pass). _xrayIds
    // holds the entities we actually switched it ON for, so the revert touches exactly what we enabled and never
    // a state the game itself owns; _xrayMissing reports a renamed/missing member ONCE instead of throwing.
    // v0.21.1: ONE route (the game's own plain 透视 route), so there is no per-entity route to remember.
    private static readonly HashSet<int> _xrayIds = new();
    private static readonly HashSet<string> _xrayMissing = new();
    private static bool _xraySkipLogged;

    /// <summary>
    /// Per-enemy ShowOutLineEffect(colour) on NewPlayerObject.MatCom (an OCMat - api-27663057:2104 -> 948229;
    /// note the method lives on OCMat, not on its MatCtrl field), reverted with RevertOutLineEffect()
    /// (api-27663057:2576). The game may revert the material itself, so the sweep re-asserts on a throttle
    /// (~4 Hz) and only for the CURRENT set; an enemy that leaves range / leaves the view, dies, or a
    /// disabled feature or level change reverts immediately. Only enemies are touched - never another
    /// entity's material.
    /// </summary>
    // ---- v0.12.1 activation logging: a feature that is enabled must never be silently inert again ----
    private static bool _activeLogged;
    private static long _nextStateLog;
    private static readonly HashSet<string> _skipLogged = new();

    private static bool AnyEnabled()
    {
        try
        {
            return Settings.FovEnable.Value || Settings.OutlineEnable.Value || Settings.SkeletonEnable.Value ||
                   Eff.NoRecoil || Eff.NoSpread || Settings.TpsEnable.Value;
        }
        catch { return false; }
    }

    /// <summary>v0.12.1: log (once per feature, throttled by the set) that an ENABLED feature is not running,
    /// and why. This is the line that was missing when every v0.9.0+ feature was inert.</summary>
    internal static void Gate(string feature, string reason)
    {
        try
        {
            if (!_skipLogged.Add(feature)) return;
            Plugin.Heartbeat("EXTRA_SKIP", "feature=" + feature + " reason=" + reason + " (enabled but not running)");
        }
        catch { }
    }

    internal static void Ungate(string feature)
    {
        try { _skipLogged.Remove(feature); } catch { }
    }

    public static void Tick()
    {
        try
        {
            // v0.25.0: install the ADS-snap detour on the first tick (idempotent - a Load-time call from
            // Plugin.cs would only make it earlier) and put back any save whose postfix never ran, so the
            // game's own snap fields can never be left at 0 by us. Both run before the master-off early return:
            // the patch must exist regardless of the toggles.
            PatchAdsSnap();
            AdsSnapRecover();
            // v0.19.1: the level-change drop runs FIRST - before the master-off revert below and before
            // TickOutline's gates - because a scene unload destroys the objects the outline caches point at and
            // NO invoke may run on them any more (see DropOutlineCaches).
            if (_outlineEpoch != Plugin.LevelEpoch)
            {
                _outlineEpoch = Plugin.LevelEpoch;
                DropOutlineCaches("level-change");
            }
            if (!Settings.Enabled.Value)
            {
                RevertOutline("master-off"); RevertFov("master-off");
                // v0.20.0: this early return used to skip TickTps entirely, so turning the MASTER switch off
                // while third person was active left the camera in third person (the v0.13.0 note claims the
                // revert runs on master-off - it never did). TickTps sees Settings.Enabled == false and takes
                // the master-off exit path.
                TickTps();
                if (AnyEnabled()) Gate("all", "master-off");
                return;
            }
            if (!_tpsProbed) { _tpsProbed = true; ResolveTpsApi(); }   // v0.11.0: prove the route once, feature or not
            if (!_activeLogged && AnyEnabled()) { _activeLogged = true; LogActive(); }
            TickRecoilState();
            TickOutline();
            TickTps();
            TickState();
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("EXTRA_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
    }

    /// <summary>v0.12.1: one line on the first frame where any of the features is enabled.</summary>
    private static void LogActive()
    {
        bool fov = false, recoil = false, spread = false, outline = false, skeleton = false, tps = false;
        try
        {
            fov = Settings.FovEnable.Value; recoil = Eff.NoRecoil; spread = Eff.NoSpread;
            outline = Settings.OutlineEnable.Value; skeleton = Settings.SkeletonEnable.Value; tps = Settings.TpsEnable.Value;
        }
        catch { }
        bool inLevel = false;
        try { inLevel = Plugin.InLevel; } catch { }
        Plugin.Heartbeat("EXTRA_ACTIVE", "fov=" + fov + " recoil=" + recoil + " spread=" + spread + " outline=" + outline +
            " skeleton=" + skeleton + " tps=" + tps + " inLevel=" + inLevel + " dead=" + Dead() + " heroSrc=" + _heroSrc +
            " recoilRoute=" + (_recoilPatched ? "prefix" : "fallback") + " spreadPatched=" + _spreadPatched);
    }

    /// <summary>v0.12.1: a cheap throttled heartbeat so the next session shows the features are alive.</summary>
    private static void TickState()
    {
        try
        {
            if (!AnyEnabled()) return;
            long now = Environment.TickCount64;
            if (now < _nextStateLog) return;
            _nextStateLog = now + 5000;
            // v0.12.1: report the shared gates for EVERY enabled feature, so a blocked one is never silent.
            bool inLevel = false, dead = false;
            try { inLevel = Plugin.InLevel; } catch { }
            try { dead = Dead(); } catch { }
            string why = !inLevel ? "not-in-level" : (dead ? "dead" : null);
            if (why != null)
            {
                if (Settings.FovEnable.Value) Gate("fov", why);
                if (Settings.SkeletonEnable.Value) Gate("skeleton", why);
                if (Settings.TpsEnable.Value) Gate("tps", why);
            }
            Plugin.Heartbeat("EXTRA_TICK", "features=" + (_outlined.Count > 0 ? "outline+" : "") +
                " fov=" + (Settings.FovEnable.Value ? "on" : "off") +
                " outline=" + (Settings.OutlineEnable.Value ? _outlined.Count.ToString() : "off") +
                " skeleton=" + (Settings.SkeletonEnable.Value ? (EspFeature.SkeletonOn ? "on" : "off") : "off") +
                " recoil=" + (Eff.NoRecoil ? (_recoilPatched ? "prefix" : "fallback") : "off") +
                " spread=" + (Eff.NoSpread ? "on" : "off") +
                " tps=" + (Settings.TpsEnable.Value ? (TpsActive ? "active" : "requested") : "off") +
                " dead=" + Dead() + " inLevel=" + Plugin.InLevel + " skips=" + _skipLogged.Count);
        }
        catch { }
    }

    /// <summary>
    /// v0.19.1: drop the outline caches WITHOUT invoking anything on the objects they hold. Called when
    /// <see cref="Plugin.LevelEpoch"/> changed, i.e. the scene that owned those OCMat/MaterialCtrl/Material
    /// proxies was unloaded: the objects are gone, so the invoke-based revert (RestoreWidth / RevertXray /
    /// RevertOutLineEffect) must NOT run - a native call on a destroyed Unity object or material is an
    /// UNCATCHABLE process failure (the crash-audit's class #1). The invoke-based revert stays for the IN-LEVEL
    /// cases (feature off / out of range / hero dead), where the objects still exist and the game's own state
    /// has to be restored.
    /// NOTE: <see cref="Plugin.LevelEpoch"/> counts scene NAME changes, so re-entering the SAME level scene name
    /// does not bump it; that path is covered by the per-proxy <see cref="Alive"/> checks in the revert path.
    /// </summary>
    private static void DropOutlineCaches(string reason)
    {
        int n = _outlined.Count;
        bool had = n > 0 || _outlineWidths.Count > 0 || _outlineWidthOf.Count > 0 || _xrayIds.Count > 0;
        _outlined.Clear();
        _outlineWidths.Clear();
        _outlineWidthOf.Clear();
        _xrayIds.Clear();
        if (had)
            Plugin.Heartbeat("OUTLINE", "revert reason=" + reason + " skipped=" + n + " (objects gone)");
    }

    private static void TickOutline()
    {
        if (!Settings.OutlineEnable.Value) { Gate("outline", "off"); RevertOutline("off"); return; }
        if (!Plugin.InLevel) { Gate("outline", "not-in-level"); RevertOutline("not-in-level"); return; }
        if (Dead()) { Gate("outline", "dead"); RevertOutline("dead"); return; }
        Ungate("outline");
        var cam = CameraManager.MainCameraCom;
        if (cam == null) return;

        if (Time.frameCount < _outlineNextSweep) return;
        _outlineNextSweep = Time.frameCount + 15;   // ~4 Hz at 60 fps

        float range = Mathf.Clamp(Settings.OutlineRange.Value, 1f, 300f);
        bool visibleOnly = Settings.OutlineVisibleOnly.Value;
        Color col = Settings.Hex(Settings.ColOutline, new Color(1f, 0.23f, 0.19f));
        var keep = new HashSet<int>();
        int missing = 0, reassert = 0;
        Vector3 camPos = cam.transform.position;

        var monsters = NewPlayerManager.GetMonsters();
        if (monsters != null)
            for (int i = 0; i < monsters.Count; i++)
                OutlineOne(monsters[i], cam, camPos, range, visibleOnly, col, keep, ref missing, ref reassert);

        var dict = NewPlayerManager.PlayerDict;
        if (dict != null)
            foreach (var kv in dict)
                OutlineOne(kv.Value, cam, camPos, range, visibleOnly, col, keep, ref missing, ref reassert);

        // revert everything we set that is no longer in the current set
        if (_outlined.Count > 0)
        {
            List<int> drop = null;
            foreach (var kv in _outlined) if (!keep.Contains(kv.Key)) (drop ??= new List<int>()).Add(kv.Key);
            if (drop != null)
                foreach (var id in drop)
                {
                    RestoreWidth(id);                              // v0.18.0: the game's own _OutlineWidth first
                    RevertXray(id, _outlined[id]);                 // v0.19.0: then the see-through state (if we set it)
                    RevertOutLineEffect(_outlined[id]);            // v0.19.1: liveness-checked (was `?.RevertOutLineEffect()`)
                    _outlined.Remove(id);
                    _outlineOff++;
                }
        }

        // v0.19.0: 隔墙可见 was switched OFF while the enemies stay outlined - the see-through state lives on the
        // MATERIAL, and those enemies stay in the keep-set, so the per-entry revert above would never run for them.
        if (!Settings.OutlineThroughWalls.Value && _xrayIds.Count > 0)
        {
            int before = _xrayIds.Count, done = 0;
            foreach (var kv in _outlined) if (RevertXray(kv.Key, kv.Value)) done++;
            if (_xrayIds.Count > 0) _xrayIds.Clear();   // any leftover id is no longer in _outlined
            Plugin.Heartbeat("OUTLINE", "xray off reverted=" + done + "/" + before +
                " (隔墙可见 switched off; the see-through state was restored)");
        }

        Plugin.HeartbeatThrottled("OUTLINE",
            "on=" + _outlined.Count + " off=" + _outlineOff + " reassert=" + reassert + " missing=" + missing +
            " range=" + range.ToString("F0") + "m visibleOnly=" + (visibleOnly ? "1" : "0") +
            " width=" + OutlineWidthApplied.ToString("F3") +
            " color=" + col.r.ToString("F2") + "," + col.g.ToString("F2") + "," + col.b.ToString("F2") +
            " xray=" + (Settings.OutlineThroughWalls.Value ? "on" : "off"), 5.0);
    }

    private static void OutlineOne(NewPlayerObject o, Camera cam, Vector3 camPos, float range, bool visibleOnly,
        Color col, HashSet<int> keep, ref int missing, ref int reassert)
    {
        if (o == null) return;
        try
        {
            if (EspTables.Classify((int)o.FightType) != EspCategory.Enemy) return;
        }
        catch { return; }
        int id = 0;
        try { id = o.ObjectID; } catch { }
        if (id == 0) return;

        Vector3 pos;
        try { pos = o.gameTrans.position; } catch { return; }
        if (Vector3.Distance(camPos, pos) > range) return;
        if (visibleOnly && !OnScreen(cam, pos)) return;

        var matCom = MatComOf(o);
        if (matCom == null) { missing++; return; }
        // v0.18.0/v0.20.1: the applied width. v0.20.1 uses the panel's own range (OutlineWidthMin/Max) so the
        // width written to the material is exactly the one the panel slider shows (v0.20.0 clamped to
        // 0.001-0.5 here while the slider stopped at 0.10).
        float width = OutlineWidthApplied;
        // v0.19.0: 隔墙可见 - the see-through (X-ray) switch for this enemy. v0.21.1: there is no separate
        // wall-strength value any more - MaterialCtrl.OutLineInfluence (0xE0) is left at the game's own value
        // (MaterialCtrl..ctor writes 20.0f) and never written by us, so the through-wall contour uses exactly the
        // colour/width written below and the same visibility as the unobstructed outline.
        bool xray = Settings.OutlineThroughWalls.Value;
        // v0.13.2: ShowOutLineEffect ALONE did not make the outline visible (the log said on=1/reassert=2/
        // missing=0 but nothing appeared). Mirror the game's own sequence: the wrapper AND the component level -
        // MaterialCtrl.SetContourShow(true) (api-27663057:1894) + MaterialCtrl.OutLineShow(color) (api-27663057:1823).
        // Both are reached by REFLECTION because MaterialCtrl is internal in the interop assembly.
        // v0.18.0: OCMat.MatCtrl (public field at 0x40) is read as a PROPERTY (GameApi.GetInst) - Il2CppInterop
        // surfaces IL2CPP fields as properties, so the old GetField("MatCtrl") legitimately returned null
        // (docs/evidence/aim-esp-api-evidence.md 2.4). The GetComponentsInChildren route stays as the last resort.
        object mc = MatCtrlOf(matCom);
        if (mc == null)
        {
            // v0.13.3: OCMat.MatCtrl read as null (OUTLINE_STATE said matCtrl=missing), so the component-level
            // sequence never ran and ShowOutLineEffect alone did nothing visible. Find the MaterialCtrl
            // COMPONENT instead, by its (internal) interop type: Transform.GetComponentsInChildren(Type)
            // (api-27663057:5258), with the type resolved through GameApi.T (reflection over the interop assembly).
            try
            {
                var mct = GameApi.T("MaterialCtrl");
                if (mct != null)
                {
                    var arr = o.gameTrans.GetComponentsInChildren(Il2CppInterop.Runtime.Il2CppType.From(mct));
                    if (arr != null && arr.Length > 0) mc = arr[0];
                }
            }
            catch { }
        }
        // v0.19.0: (0) the influence value used to be written here, because MaterialCtrl.
        // TransparentOutLineShowByDis copies OutLineInfluence (0xE0) into "_HideInfluenceByViewDis" AT CALL TIME.
        // v0.21.1: the 隔墙强度 knob is gone, so NOTHING is written any more: the game's own value (20.0f from
        // MaterialCtrl..ctor) stays on the material, i.e. the through-wall pass reads the same value the game's
        // own 透视 route uses - no separate wall-strength scaling.
        try { matCom.ShowOutLineEffect(col); } catch { }   // (1) the existing colour write
        if (mc != null)
        {
            int ctrlId = CtrlId(mc);
            if (ctrlId != 0 && !_outlineWidths.ContainsKey(ctrlId))
            {
                var w = ReadWidths(mc);
                if (w != null) _outlineWidths[ctrlId] = w;   // read ONCE per MaterialCtrl instance id
            }
            InvokeIfPresent(mc, "SetContourShow", true);
            InvokeIfPresent(mc, "OutLineShow", col);
            // v0.18.0: (b) THICKNESS - "_OutlineWidth" over matList (a vertex offset along the normal in MODEL
            // units, so it scales with the mesh; the game's resting values are 0.004/0.02, so anything above
            // ~0.02 is visibly thicker) and (c) "_InfluenceByViewDis" = 0, which disables the distance fade -
            // the game's own OutLineRevert (RVA 0xA7E660) writes exactly 0 there, i.e. 0 means "no fade".
            // NOTE: the ESP-drawn bone-hull fallback (docs/evidence/aim-esp-api-evidence.md 2.6) is deliberately NOT
            // implemented - it is plan B and only needed if a live test shows the width has no effect.
            CallMI(mc, "SetFloat", "_OutlineWidth", width);        // (2)
            CallMI(mc, "SetFloat", "_InfluenceByViewDis", 0f);     // (3)
            if (ctrlId != 0) _outlineWidthOf[id] = ctrlId;
            // v0.19.0: (4) the game's OWN see-through outline (docs/evidence/outline-los-evidence.md 1.4). (4) is the
            // OCMat one-call switch: MaterialCtrl.TransparentOutLineShowByDis ("_HideOutlineColor" <- col,
            // "_HideInfluenceByViewDis" <- OutLineInfluence, per material) + MaterialCtrl.ShowTransParentOutLine
            // (EnableKeyword("ENABLE_HIDE_OUTLINE"), "_StencilZfail" <- GetInt("_ENABLE_HIDE_OUTLINE") == 0 ? 2
            // : 0, DisableKeyword("ENABLE_DISSOLVE"), SetShaderPassEnabled("HideOutLine", true)) +
            // DisableDynamicOccluded. The refcounted wrapper (OCMat.SetSpecialTransparentOutline) is still
            // deliberately NOT used: it only acts on the 0->1 crossing of SetHideOutlineCount, so it could
            // silently skip our writes or revert a game effect.
            //
            // v0.20.1 CORRECTION - why this is the ONLY route (and v0.21.1 keeps it the only one):
            // v0.19.0/v0.20.0 additionally called MaterialCtrl.SetTransparentOutlineSpecialProperty(true) here.
            // That member is NOT part of this route. It belongs to the refcounted OCMat.SetSpecialTransparentOutline
            // (RVA 0x80C610 - the kill-effect / skill route) and it is the ONLY writer of _OutLineRef,
            // _OutLineReadMask and _OutLineWriteMask (MaterialCtrl.SetTransparentOutlineSpecialProperty RVA
            // 0xA82B80 -> 0x80 / 0xC1 / 0x80 when true), which are the NORMAL "OutLine" pass's stencil
            // parameters, plus _HideOutLineRef and _HideOutLineComp (the hidden pass's). The game's own plain
            // see-through callers - OCSign.EnablePerspectiveEffect (RVA 0x19E72D0), FakeDeadCamera.TurnToMonster
            // (0x70B860), HeroWarSign.UITeamObject.SetOutLineEnable (0x9C2130) - call ShowTransParentOutLineByDis
            // and NOTHING else, and the matching OFF path (OCMat.HideTransParentOutLineByDis, 0x80BA30) does not
            // restore those five properties either. Writing them changed how the visible contour is
            // stencil-clipped (the reported "thicker" outline) while the hidden pass's own compare no longer
            // matched what the normal pass marks (no through-wall contour). v0.21.1: the route is FIXED to this
            // plain path - the 隔墙路线 knob and its "special" branch are gone, no stencil property is ever
            // written (nor written back), and the through-wall and unobstructed contours share one effect.
            if (xray)
            {
                // The game's own plain 透视 route: the plain call and nothing else.
                XrayCall(matCom, "ShowTransParentOutLineByDis", col, false);   // (Color, bool isPetrochemical)
                _xrayIds.Add(id);   // remember that WE switched it on, so the revert matches
                LogXrayProof(id, matCom, mc);   // v0.20.1: the once-per-session read-back proof of this route
            }
        }
        // v0.20.1: the read-back string costs ~20 interop calls + allocations, so it is built ONLY when the line
        // will really be written - the v0.19.x code built it for every entity on every ~4 Hz sweep and threw
        // almost all of it away in the tag throttle. Same cadence as the throttle it replaces: one OUTLINE_STATE
        // line per 5 s across all entities.
        if (Environment.TickCount64 >= _outlineStateNext)
        {
            _outlineStateNext = Environment.TickCount64 + 5000;
            Plugin.Heartbeat("OUTLINE_STATE", "id=" + id + " route=wrapper+component " + OutlineState(matCom) +
                " reassert=" + reassert);
        }
        keep.Add(id);
        if (_outlined.ContainsKey(id)) reassert++;
        else { _outlined[id] = matCom; _outlineOn++; }
    }

    /// <summary>v0.18.0: OCMat.MatCtrl (0x40) read as a PROPERTY, with the old GetField as the last resort.</summary>
    private static object MatCtrlOf(object matCom)
    {
        if (matCom == null) return null;
        var mc = GameApi.GetInst(matCom, "MatCtrl");
        if (mc != null) return mc;
        try
        {
            var f = matCom.GetType().GetField("MatCtrl", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return f?.GetValue(matCom);
        }
        catch { return null; }
    }

    /// <summary>v0.18.0: the MaterialCtrl's instance id (0 when unreadable).</summary>
    private static int CtrlId(object mc)
    {
        try { return Convert.ToInt32(GameApi.CallInst(mc, "GetInstanceID") ?? 0); } catch { return 0; }
    }

    /// <summary>
    /// v0.18.0: read the ORIGINAL "_OutlineWidth" of every material of one MaterialCtrl, ONCE (called only when
    /// the instance id is not cached). MaterialCtrl.GetMatList() (api-27663057:1891) returns the public
    /// List&lt;Material&gt; at 0x28 - the same list OutLineShow/SetFloat write - so the restore covers exactly
    /// what we changed. A material whose read fails is stored as NaN and never restored.
    /// </summary>
    private static OutlineWidths ReadWidths(object mc)
    {
        try
        {
            var list = GameApi.CallInst(mc, "GetMatList");
            if (list == null) return null;
            var lt = list.GetType();
            var cntP = lt.GetProperty("Count");
            var itemP = lt.GetProperty("Item");
            if (cntP == null || itemP == null) return null;
            int n = Convert.ToInt32(cntP.GetValue(list));
            if (n <= 0) return null;
            var w = new OutlineWidths { Mats = new object[n], Orig = new float[n], Ctrl = mc };
            for (int i = 0; i < n; i++)
            {
                w.Mats[i] = itemP.GetValue(list, new object[] { i });
                var v = GameApi.CallInst(w.Mats[i], "GetFloat", "_OutlineWidth");
                w.Orig[i] = v == null ? float.NaN : Convert.ToSingle(v);
            }
            return w;
        }
        catch { return null; }
    }

    /// <summary>v0.18.0: put the game's own "_OutlineWidth" back on every material of the MaterialCtrl this
    /// entity was outlined through, and forget both cache entries. Called before RevertOutLineEffect.
    /// v0.19.1: the cached Material proxies are only invoked while they are still the LIVE materials of the
    /// MaterialCtrl they were captured from - the list is re-read through the SAME MaterialCtrl.GetMatList()
    /// call <see cref="ReadWidths"/> used and a cached material must appear in it by native pointer. A
    /// destroyed MaterialCtrl makes the re-read fail (caught -> "not alive") and a material from an unloaded
    /// scene is no longer in the list, so in both cases NOTHING is invoked.</summary>
    private static void RestoreWidth(int entityId)
    {
        try
        {
            if (!_outlineWidthOf.TryGetValue(entityId, out var ctrlId)) return;
            _outlineWidthOf.Remove(entityId);
            if (ctrlId == 0 || !_outlineWidths.TryGetValue(ctrlId, out var w)) return;
            _outlineWidths.Remove(ctrlId);
            var live = LiveMats(w.Ctrl);            // v0.19.1: null = the owner is gone -> no invoke at all
            if (live == null) { LogGone(entityId, "matctrl"); return; }
            for (int i = 0; i < w.Mats.Length; i++)
            {
                if (float.IsNaN(w.Orig[i])) continue;
                if (!Alive(w.Mats[i])) continue;            // v0.19.1: collected proxy / destroyed material
                if (!InList(live, w.Mats[i])) continue;     // v0.19.1: not a live material of that owner any more
                GameApi.CallInst(w.Mats[i], "SetFloat", "_OutlineWidth", w.Orig[i]);
            }
        }
        catch { }
    }

    // ---------------------------------------------------------- v0.19.1: cached-proxy liveness (the revert path)

    /// <summary>v0.20.2: the shared guard (GameApi.Ptr) — the v0.19.1 reflection copy was replaced so the
    /// aim/skeleton caches can use the same liveness contract without a per-call GetProperty.</summary>
    private static IntPtr NativePtr(object o) => GameApi.Ptr(o);

    /// <summary>v0.20.2: the shared guard (GameApi.Alive). See the v0.19.1 contract there.</summary>
    private static bool Alive(object o) => GameApi.Alive(o);

    /// <summary>
    /// v0.19.1: the LIVE material list of the MaterialCtrl a cached <see cref="OutlineWidths"/> entry was read
    /// from, re-read through the SAME <c>MaterialCtrl.GetMatList()</c> call <see cref="ReadWidths"/> used
    /// (api-27663057:1891, the public List&lt;Material&gt; at 0x28 - the list our width writes go to). Null means
    /// "the owner is not usable any more" (the MaterialCtrl proxy is dead, the call threw, or the list is
    /// empty), in which case no cached Material may be invoked.
    /// </summary>
    private static List<object> LiveMats(object ctrl)
    {
        try
        {
            if (!Alive(ctrl)) return null;
            var list = GameApi.CallInst(ctrl, "GetMatList");
            if (list == null) return null;
            var lt = list.GetType();
            var cntP = lt.GetProperty("Count");
            var itemP = lt.GetProperty("Item");
            if (cntP == null || itemP == null) return null;
            int n = Convert.ToInt32(cntP.GetValue(list));
            if (n <= 0) return null;
            var res = new List<object>(n);
            for (int i = 0; i < n; i++) res.Add(itemP.GetValue(list, new object[] { i }));
            return res;
        }
        catch { return null; }
    }

    /// <summary>v0.19.1: is <paramref name="o"/> one of the live objects of <paramref name="list"/>, compared by
    /// native pointer? (An unreadable pointer counts as "no".)</summary>
    private static bool InList(List<object> list, object o)
    {
        var p = NativePtr(o);
        if (p == IntPtr.Zero) return false;
        for (int i = 0; i < list.Count; i++) if (NativePtr(list[i]) == p) return true;
        return false;
    }

    /// <summary>v0.19.1: one <c>OUTLINE revert skipped reason=object-gone id=&lt;id&gt;</c> line per entity whose
    /// cached proxy was found dead in the revert path (the mass case is the level-change line).</summary>
    private static void LogGone(int id, string what)
    {
        try
        {
            if (_outlineGoneLogged.Count > 256) _outlineGoneLogged.Clear();
            if (_outlineGoneLogged.Add(id))
                Plugin.Heartbeat("OUTLINE", "revert skipped reason=object-gone id=" + id + " what=" + what +
                    " (the cached proxy is not alive any more; nothing was invoked)");
        }
        catch { }
    }

    /// <summary>
    /// v0.19.1: the colour revert (<c>OCMat.RevertOutLineEffect</c>), invoked only while the cached OCMat proxy
    /// is still alive. Returns true when the call was actually made (the callers count it), so the existing
    /// revert log keeps meaning "this many objects were restored".
    /// </summary>
    private static bool RevertOutLineEffect(object matCom)
    {
        var m = matCom as OCMat;
        if (m == null || !Alive(m)) return false;   // v0.19.1: a dead proxy is never invoked
        try { m.RevertOutLineEffect(); return true; } catch { return false; }
    }

    // ------------------------------------------------------------------ v0.19.0: 隔墙可见 (the game's X-ray outline)

    /// <summary>
    /// v0.20.1: the ONE 描边宽度 range. The panel slider (ImGuiUi.cs, "ol_width") and the clamp that produces
    /// the value actually written to <c>_OutlineWidth</c> both use these, so the rendered width can never
    /// differ from the number the panel shows. v0.20.0 had three different clamps for the same key - the
    /// slider's 0.005-0.10, the apply path's 0.001-0.5 (ExtraFeatures.cs OutlineOne) and the heartbeat's
    /// 0.001-0.5 - so a hand-edited cfg could render a width the panel never displayed, and the log could
    /// report a width the material never got. The game's own resting values are 0.004 (BreakInvisible) and
    /// 0.02 (OnAppearAniEnd), i.e. 0.10 is already 5x the widest value the game itself ever writes.
    /// </summary>
    internal const float OutlineWidthMin = 0.005f;
    internal const float OutlineWidthMax = 0.10f;

    /// <summary>v0.20.1: the width actually written to <c>_OutlineWidth</c> (= what the panel slider shows).</summary>
    internal static float OutlineWidthApplied =>
        Mathf.Clamp(Settings.OutlineWidth.Value, OutlineWidthMin, OutlineWidthMax);

    /// <summary>
    /// v0.19.0: call one of the see-through methods, reporting a MISSING member once (<c>OUTLINE xray
    /// missing=&lt;method&gt;</c>) instead of throwing - a game update that renames or drops it must leave the
    /// normal outline working. Uses the same cached-MethodInfo route as <see cref="CallMI"/>.
    /// </summary>
    private static bool XrayCall(object target, string name, params object[] args)
    {
        try
        {
            if (target == null) return false;
            if (MI(target.GetType(), name, args.Length) == null)
            {
                if (_xrayMissing.Add(name))
                    Plugin.Heartbeat("OUTLINE", "xray missing=" + name + " (the see-through pass was NOT applied)");
                return false;
            }
            CallMI(target, name, args);
            return true;
        }
        catch (Exception e)
        {
            if (_xrayMissing.Add(name))
                Plugin.Heartbeat("OUTLINE", "xray missing=" + name + " (" + e.GetType().Name + ")");
            return false;
        }
    }

    /// <summary>
    /// v0.19.0/v0.20.1: undo the see-through outline for ONE entity with the game's OWN OFF route,
    /// <c>OCMat.HideTransParentOutLineByDis()</c> (which itself does TransparentOutlineRevert +
    /// HideTransParentOutLine + EnableDynamicOccluded). Called AFTER <see cref="RestoreWidth"/> and BEFORE the
    /// colour revert, and only for an entity we actually switched it on for. SKIPPED while
    /// <c>OCMat.IsPerspective</c> is set: the game owns the effect then (OCSign.EnablePerspectiveEffect), and
    /// reverting it would break the game's own view.
    /// <para>
    /// v0.21.1: the route is a single constant (the game's own plain 透视 route), so there is no per-entity
    /// route to match any more: the plain OFF call is the exact inverse of what <see cref="OutlineOne"/> applied
    /// (no stencil property was ever written). See the CORRECTION note in <see cref="OutlineOne"/>.
    /// </para>
    /// Returns true when the entity really had the see-through state applied and the OFF calls ran (the callers
    /// use it to count), false when there was nothing to revert (never switched on / proxy dead / game owns it).
    /// v0.19.1: every cached proxy is liveness-checked first (see <see cref="Alive"/>) - a dead OCMat wrapper or
    /// a destroyed MaterialCtrl is never invoked, it is logged as <c>OUTLINE revert skipped
    /// reason=object-gone</c> instead (the x-ray state of a destroyed object is gone with it).
    /// </summary>
    private static bool RevertXray(int id, object matCom)
    {
        if (!_xrayIds.Remove(id)) return false;   // never switched on for this entity
        try
        {
            if (!Alive(matCom)) { LogGone(id, "xray-ocmat"); return false; }
            var mc = MatCtrlOf(matCom);
            if (mc == null) return false;
            if (!Alive(mc)) { LogGone(id, "xray-matctrl"); return false; }
            if (GameApi.Bool(GameApi.GetInst(matCom, "IsPerspective")))
            {
                if (!_xraySkipLogged)
                {
                    _xraySkipLogged = true;
                    Plugin.Heartbeat("OUTLINE", "xray skip reason=game-perspective id=" + id +
                        " (OCMat.IsPerspective is set - the game owns the see-through state, so it is left alone)");
                }
                return false;
            }
            // The plain OFF route, exactly the game's own: OCMat.HideTransParentOutLineByDis =
            // TransparentOutlineRevert ("_HideOutlineColor" <- the game's own cached outLines[i],
            // "_HideInfluenceByViewDis" <- 0) + HideTransParentOutLine (DisableKeyword("ENABLE_HIDE_OUTLINE"),
            // "_StencilZfail" back, SetShaderPassEnabled("HideOutLine", _ENABLE_OUTLINE != 0 && _Surface == 0))
            // + EnableDynamicOccluded.
            XrayCall(matCom, "HideTransParentOutLineByDis");
            return true;
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("OUTLINE_ERR", "xray revert " + e.GetType().Name + ": " + e.Message, 5.0);
            return false;
        }
    }

    /// <summary>v0.18.0: reflection call with a cached MethodInfo (the outline sweep runs at ~4 Hz per enemy, so
    /// GetMethods() per call would be wasteful).</summary>
    private static void CallMI(object target, string name, params object[] args)
    {
        try
        {
            if (target == null) return;
            var m = MI(target.GetType(), name, args.Length);
            if (m == null) return;
            var ps = m.GetParameters();
            for (int i = 0; i < args.Length; i++)
                if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i]))
                    args[i] = Convert.ChangeType(args[i], ps[i].ParameterType);
            m.Invoke(target, args);
        }
        catch { }
    }

    private static readonly Dictionary<string, MethodInfo> _miCache = new();

    private static MethodInfo MI(Type t, string name, int argc)
    {
        var key = t.AssemblyQualifiedName + "|" + name + "|" + argc;
        if (_miCache.TryGetValue(key, out var cached)) return cached;
        MethodInfo found = null;
        try
        {
            var ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < ms.Length; i++)
                if (ms[i].Name == name && ms[i].GetParameters().Length == argc) { found = ms[i]; break; }
        }
        catch { }
        _miCache[key] = found;
        return found;
    }

    /// <summary>v0.9.0: the enemy's OCMat (NewPlayerObject.MatCom) - the object that owns ShowOutLineEffect.</summary>
    /// <summary>v0.13.2: call a method/property by name if the member exists (internal interop types).</summary>
    private static void InvokeIfPresent(object target, string name, object value)
    {
        try
        {
            var t = target.GetType();
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p != null && p.CanWrite) { p.SetValue(target, value); return; }
            var m = t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (m != null && m.GetParameters().Length == 1) GameApi.InvokeGuarded(m, target, new[] { value });
        }
        catch { }
    }

    /// <summary>v0.13.2 / v0.20.1: read the material state back so a visible (or invisible) outline can be
    /// PROVEN. EVERY read here goes through the interop PROPERTY / METHOD surface (GameApi.GetInst / CallInst):
    /// Il2CppInterop surfaces IL2CPP fields as PROPERTIES, so the v0.13.2-v0.20.0 version of this method - which
    /// used <c>Type.GetField</c> - logged <c>contourMatList=? keyword=? outLines=-1 influence=-1.00 sceneMat=?</c>
    /// for every entity (live log 2026-10-13T03:13; docs/history/features.md v0.20.1) and proved nothing at all about
    /// the material state. Member names verified in BepInEx/interop/Assembly-CSharp.dll: get_contourMatList,
    /// get_outLines, get_isSceneMat, get_OutLineInfluence/set_OutLineInfluence, get_IsPerspective, get_matList,
    /// GetMatList.
    /// Per entity (throttled to the OUTLINE_STATE line): the MaterialCtrl flags plus the FIRST material of
    /// <c>MaterialCtrl.GetMatList()</c> - the list every write of this feature goes to. See <see cref="MatProbe"/>
    /// for what each field means.</summary>
    private static string OutlineState(object matCom)
    {
        try
        {
            var mc = MatCtrlOf(matCom);
            if (mc == null) return "matCtrl=missing";
            return "matCtrl=ok " + CtrlState(matCom, mc) + " " + MatState(ProbeMats(mc, false), false) +
                " xray=" + (Settings.OutlineThroughWalls.Value ? "on" : "off");
        }
        catch (Exception e) { return "err(" + e.GetType().Name + ")"; }
    }

    /// <summary>v0.20.1: what one material of the outlined entity actually holds. Every member is one the
    /// see-through route (docs/evidence/outline-los-evidence.md 1.4) or this feature's width/colour writes touch:
    ///   HidePassIdx / OutLinePassIdx - <c>Material.FindPass("HideOutLine"/"OutLine")</c>. <b>-1 means the
    ///       material's SHADER HAS NO PASS of that name</b>, i.e. the see-through route cannot work for that
    ///       entity at all (the honest-failure case; docs/evidence/outline-los-evidence.md 1.8 plan B is the only route).
    ///   HidePassOn / OutLinePassOn - <c>Material.GetShaderPassEnabled(...)</c>, i.e. is the pass ENABLED.
    ///   HideKw - <c>Material.IsKeywordEnabled("ENABLE_HIDE_OUTLINE")</c>, the keyword the hidden pass is
    ///       compiled behind (v0.20.0 could not tell an undeclared keyword from an enabled one).
    ///   EnableHide - <c>Material.GetInt("_ENABLE_HIDE_OUTLINE")</c>, the per-material int the game's own
    ///       ShowTransParentOutLine reads to pick <c>_StencilZfail</c> (0 -> 2 Replace, else 0 Keep).
    ///   Zfail - <c>Material.GetInt("_StencilZfail")</c>, i.e. what that decision actually produced.
    ///   HideCol / HideInf - "_HideOutlineColor" / "_HideInfluenceByViewDis" (written by step 4).
    ///   OutlineCol / InfluenceByViewDis / W0 - "_OutlineColor" / "_InfluenceByViewDis" / "_OutlineWidth"
    ///       (this feature's own writes).
    /// v0.20.1 (deep only, i.e. the once-per-session OUTLINE_XRAY line): everything the HIDDEN pass could read for
    /// its expansion, so the reported "giant blob at the edge of cover" can be attributed live instead of guessed:
    /// the five stencil properties the removed "special" route rewrote (_HideOutLineComp / _OutLineRef / _HideOutLineRef /
    /// _OutLineReadMask / _OutLineWriteMask - 0x80/0xC1/0x80 etc.), plus _EnableShield and
    /// _FresnelAniRatio (the two other per-material animation scalars MaterialCtrl.UpdateModelHide/UpdateModelOutLine
    /// touch). Cause of the blob: [OPEN] - docs/history/features.md v0.20.1 section B/user steps.</summary>
    private sealed class MatProbe
    {
        public string Shader = "?";
        public int HidePassIdx = -2, OutLinePassIdx = -2;
        public string HidePassOn = "?", OutLinePassOn = "?";
        public string HideKw = "?";
        public string EnableHide = "?", Zfail = "?";
        public string HideCol = "?", HideInf = "?";
        public string OutlineCol = "?", InfluenceByViewDis = "?", W0 = "?";
        public string ContourKw = "?";
        public string HideComp = "?", OutLineRef = "?", HideOutLineRef = "?", OutLineReadMask = "?", OutLineWriteMask = "?";
        public string EnableShield = "?", FresnelAniRatio = "?";
        public int Mats;
    }

    /// <summary>v0.20.1: read the first material of MaterialCtrl.GetMatList() (the same call
    /// <see cref="ReadWidths"/> uses, so the probe covers exactly the materials this feature writes).
    /// <paramref name="deep"/> adds the two <c>Material.FindPass</c> lookups; they are kept out of the throttled
    /// per-entity line and only run once per session (<see cref="LogXrayProof"/>) so a shader that lacks the
    /// pass cannot turn into a per-entity log/tick cost. Never throws; an unreadable member stays "?".</summary>
    private static MatProbe ProbeMats(object mc, bool deep)
    {
        var p = new MatProbe();
        try
        {
            var list = GameApi.CallInst(mc, "GetMatList");
            if (list != null)
            {
                var cntP = list.GetType().GetProperty("Count");
                if (cntP != null) p.Mats = Convert.ToInt32(cntP.GetValue(list));
            }
            var itemP = list?.GetType().GetProperty("Item");
            if (itemP == null) return p;
            var mat = itemP.GetValue(list, new object[] { 0 });
            if (mat == null) return p;
            p.Shader = MatShader(mat);
            if (deep)
            {
                p.HidePassIdx = MatInt(mat, "FindPass", "HideOutLine", -2);
                p.OutLinePassIdx = MatInt(mat, "FindPass", "OutLine", -2);
                // v0.20.1: the stencil state the removed "special" route rewrote + the two other per-material
                // animation scalars (deep = the once-per-session OUTLINE_XRAY line, so no per-entity cost).
                p.HideComp = MatIntProp(mat, "_HideOutLineComp");
                p.OutLineRef = MatIntProp(mat, "_OutLineRef");
                p.HideOutLineRef = MatIntProp(mat, "_HideOutLineRef");
                p.OutLineReadMask = MatIntProp(mat, "_OutLineReadMask");
                p.OutLineWriteMask = MatIntProp(mat, "_OutLineWriteMask");
                p.EnableShield = MatIntProp(mat, "_EnableShield");
                p.FresnelAniRatio = MatFloat(mat, "_FresnelAniRatio");
            }
            p.HidePassOn = MatBool(mat, "GetShaderPassEnabled", "HideOutLine");
            p.OutLinePassOn = MatBool(mat, "GetShaderPassEnabled", "OutLine");
            p.HideKw = MatBool(mat, "IsKeywordEnabled", "ENABLE_HIDE_OUTLINE");
            p.EnableHide = MatIntProp(mat, "_ENABLE_HIDE_OUTLINE");
            p.Zfail = MatIntProp(mat, "_StencilZfail");
            p.HideCol = MatColor(mat, "_HideOutlineColor");
            p.HideInf = MatFloat(mat, "_HideInfluenceByViewDis");
            p.OutlineCol = MatColor(mat, "_OutlineColor");
            p.InfluenceByViewDis = MatFloat(mat, "_InfluenceByViewDis");
            p.W0 = MatFloat(mat, "_OutlineWidth");
            // v0.14.3: an outline is only VISIBLE while the ENABLE_CONTOUR keyword is on, and MaterialCtrl
            // .SetContourShow (RVA 0xA807A0) is what sets it - on contourMatList (0x30, the materials of
            // "Lightweight Render Pipeline/M1/CharacterOverlayContour"), NOT on matList.
            var cmat = FirstMat(GameApi.GetInst(mc, "contourMatList"));
            if (cmat != null) p.ContourKw = MatBool(cmat, "IsKeywordEnabled", "ENABLE_CONTOUR");
        }
        catch { }
        return p;
    }

    private static object FirstMat(object list)
    {
        try
        {
            var itemP = list?.GetType().GetProperty("Item");
            var cntP = list?.GetType().GetProperty("Count");
            if (itemP == null || cntP == null || Convert.ToInt32(cntP.GetValue(list)) <= 0) return null;
            return itemP.GetValue(list, new object[] { 0 });
        }
        catch { return null; }
    }

    /// <summary>v0.20.1: the MaterialCtrl-level read-back, all through interop PROPERTIES.
    /// <c>isSceneMat</c> (0xBC) is the whole-control no-op flag: MaterialCtrl.OutLineShow /
    /// TransparentOutLineShowByDis / ShowTransParentOutLine / HideTransParentOutLine / TransparentOutlineRevert
    /// all early-return while it is set (docs/evidence/outline-los-evidence.md 1.5), and MaterialCtrl.Awake (RVA
    /// 0xA7A010) sets it for any material whose shader is "Lightweight Render Pipeline/M1/Scene" - so an entity
    /// whose body materials include one can never show the outline NOR the see-through pass, whatever the config
    /// says. <c>outLineInfluence</c> is the 0xE0 field (v0.21.1: no longer written by us - it must stay at the
    /// game's own 20.0f). <c>persp</c> is OCMat.IsPerspective
    /// (0x49): while the game's own 透视 sign has it set, RevertXray leaves the state alone.</summary>
    private static string CtrlState(object matCom, object mc)
    {
        string infl = "?", scene = "?", persp = "?", contour = "?", outs = "?";
        try { var v = GameApi.GetInst(mc, "OutLineInfluence"); if (v != null) infl = Convert.ToSingle(v).ToString("F2"); } catch { }
        try { var v = GameApi.GetInst(mc, "isSceneMat"); if (v != null) scene = Convert.ToBoolean(v) ? "1" : "0"; } catch { }
        try { var v = GameApi.GetInst(matCom, "IsPerspective"); if (v != null) persp = Convert.ToBoolean(v) ? "1" : "0"; } catch { }
        contour = ListCount(GameApi.GetInst(mc, "contourMatList"));
        outs = ListCount(GameApi.GetInst(mc, "outLines"));
        return "outLineInfluence=" + infl + " sceneMat=" + scene + " persp=" + persp +
            " contourMatList=" + contour + " outLines=" + outs;
    }

    private static string ListCount(object list)
    {
        try
        {
            if (list == null) return "0";
            var c = list.GetType().GetProperty("Count");
            return c == null ? "?" : Convert.ToInt32(c.GetValue(list)).ToString();
        }
        catch { return "?"; }
    }

    /// <summary>v0.20.1: format one <see cref="MatProbe"/> as the bounded OUTLINE_STATE / OUTLINE_XRAY field set.
    /// <paramref name="deep"/> includes the two FindPass indices AND the stencil/expansion set (that half only ever
    /// runs on the once-per-session OUTLINE_XRAY line, so the throttled per-entity line stays cheap).</summary>
    private static string MatState(MatProbe p, bool deep)
    {
        return "mats=" + p.Mats + " shader=" + p.Shader +
            (deep ? " hidePassIdx=" + p.HidePassIdx + " outLinePassIdx=" + p.OutLinePassIdx : "") +
            " hidePass=" + p.HidePassOn + " outLinePass=" + p.OutLinePassOn +
            " hideKw=" + p.HideKw + " contourKw=" + p.ContourKw +
            " enableHide=" + p.EnableHide + " zfail=" + p.Zfail +
            " hideCol=" + p.HideCol + " hideInf=" + p.HideInf +
            " outlineCol=" + p.OutlineCol + " influenceByViewDis=" + p.InfluenceByViewDis + " w0=" + p.W0 +
            (deep ? " hideComp=" + p.HideComp + " outLineRef=" + p.OutLineRef + " hideOutLineRef=" + p.HideOutLineRef +
                    " outLineReadMask=" + p.OutLineReadMask + " outLineWriteMask=" + p.OutLineWriteMask +
                    " enableShield=" + p.EnableShield + " fresnelAniRatio=" + p.FresnelAniRatio : "");
    }

    private static bool _xrayProofLogged;
    private static readonly HashSet<string> _xrayNoPassLogged = new();

    /// <summary>v0.20.1: the ONE per-session line that proves what the see-through route actually did to the
    /// material, with the honest verdict, plus a bounded (<=8, one per distinct shader) line for a shader that
    /// HAS NO <c>HideOutLine</c> pass - the case where the route cannot work at all and the feature must say so
    /// instead of looking applied. Called from <see cref="OutlineOne"/> right after the route was applied
    /// (v0.21.1: that route is the single fixed plain 透视 path, recorded in <c>_xrayIds</c>). The
    /// stencil/expansion fields (hideComp/outLineRef/hideOutLineRef/outLineReadMask/outLineWriteMask/enableShield/
    /// fresnelAniRatio) are what the hidden pass could read for its expansion - the reported "giant blob at the
    /// edge of cover" is [OPEN] and this line is what decides it (docs/history/features.md v0.20.1 user steps).</summary>
    private static void LogXrayProof(int id, object matCom, object mc)
    {
        if (_xrayProofLogged) return;
        _xrayProofLogged = true;
        try
        {
            var p = ProbeMats(mc, true);
            // v0.20.1: the verdict only claims "applied" when the pass state AND the keyword were actually READ
            // (Material.GetShaderPassEnabled is not called anywhere in the game's own code, so its presence in
            // this Unity build is not proven by game usage - a "?" read-back must not be reported as success).
            bool passRead = p.HidePassOn == "1" || p.HidePassOn == "0";
            string verdict = p.HidePassIdx == -1 ? "no-HideOutLine-pass" :
                             p.HidePassIdx < 0 ? "unknown:FindPass-unreadable" :
                             p.HidePassOn == "0" ? "pass-not-enabled" :
                             p.HideKw == "0" ? "keyword-not-enabled" :
                             (passRead && p.HideKw == "1") ? "applied" :
                             "applied-unverified(pass/keyword read-back unavailable)";
            Plugin.Heartbeat("OUTLINE_XRAY", "first id=" + id + " " + CtrlState(matCom, mc) + " " +
                MatState(p, true) + " verdict=" + verdict);
            if (p.HidePassIdx == -1 && _xrayNoPassLogged.Count < 8 && _xrayNoPassLogged.Add(p.Shader))
                Plugin.Heartbeat("OUTLINE_XRAY", "unusable shader=" + p.Shader + " reason=no-HideOutLine-pass " +
                    "(Material.FindPass(\"HideOutLine\") == -1: that shader has no see-through pass, so 隔墙可见 " +
                    "CANNOT work for entities using it - the ESP-drawn hull of docs/evidence/outline-los-evidence.md 1.8 " +
                    "is the only route for them)");
        }
        catch { }
    }

    /// <summary>v0.20.1: <c>Material.FindPass(name)</c> / <c>Material.GetShaderPassEnabled(name)</c> /
    /// <c>Material.IsKeywordEnabled(name)</c> - a one-string-argument call on the Material proxy. All three are
    /// present in this build's UnityEngine (BepInEx/interop/UnityEngine.CoreModule.dll:
    /// NativeMethodInfoPtr_FindPass_Public_Int32_String, ...GetShaderPassEnabled..., ...IsKeywordEnabled...).
    /// "?" = the member or the call is unavailable, "1"/"0" = true/false.</summary>
    private static string MatBool(object mat, string method, string arg)
    {
        try
        {
            var v = GameApi.CallInst(mat, method, arg);
            return v == null ? "?" : (Convert.ToBoolean(v) ? "1" : "0");
        }
        catch { return "?"; }
    }

    private static int MatInt(object mat, string method, string arg, int dflt)
    {
        try
        {
            var v = GameApi.CallInst(mat, method, arg);
            return v == null ? dflt : Convert.ToInt32(v);
        }
        catch { return dflt; }
    }

    /// <summary>v0.20.1: <c>Material.GetInt(string)</c> (present in this build:
    /// NativeMethodInfoPtr_GetInt_Public_Int32_String) with a <c>GetFloat(string)</c> fallback, because a shader
    /// INT property is stored as a float - a null/absent member must not hide the value.</summary>
    private static string MatIntProp(object mat, string prop)
    {
        try
        {
            var v = GameApi.CallInst(mat, "GetInt", prop);
            if (v != null) return Convert.ToInt32(v).ToString();
            var f = GameApi.CallInst(mat, "GetFloat", prop);
            return f == null ? "?" : Convert.ToSingle(f).ToString("F0");
        }
        catch { return "?"; }
    }

    private static string MatFloat(object mat, string prop)
    {
        try
        {
            var v = GameApi.CallInst(mat, "GetFloat", prop);
            return v == null ? "?" : Convert.ToSingle(v).ToString("F3");
        }
        catch { return "?"; }
    }

    /// <summary>v0.20.1: <c>Material.GetColor(string)</c> formatted as <c>r,g,b</c>. NOTE the component read:
    /// Il2CppInterop emits <c>UnityEngine.Color</c> as a plain blittable STRUCT with public <c>r/g/b/a</c> FIELDS
    /// (not the property form it uses for IL2CPP class fields), so the component lookup must fall back to
    /// <c>GetField</c> - a property-only read returns "?,?" for a colour that is perfectly readable.</summary>
    private static string MatColor(object mat, string prop)
    {
        try
        {
            var c = GameApi.CallInst(mat, "GetColor", prop);
            if (c == null) return "?";
            var t = c.GetType();
            string Ch(string n)
            {
                var p = t.GetProperty(n);
                if (p != null) return Convert.ToSingle(p.GetValue(c)).ToString("F2");
                var f = t.GetField(n, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f == null ? "?" : Convert.ToSingle(f.GetValue(c)).ToString("F2");
            }
            return Ch("r") + "," + Ch("g") + "," + Ch("b");
        }
        catch { return "?"; }
    }

    /// <summary>v0.20.1: the material's shader name - the field that identifies which of the four shaders
    /// MaterialCtrl.Awake (RVA 0xA7A010) routes the material by, and therefore which pass set it has.</summary>
    private static string MatShader(object mat)
    {
        try
        {
            var sh = GameApi.GetInst(mat, "shader");
            if (sh == null) return "?";
            var n = GameApi.GetInst(sh, "name");
            return n == null ? "?" : Convert.ToString(n);
        }
        catch { return "?"; }
    }

    private static OCMat MatComOf(NewPlayerObject o)
    {
        try { return o.MatCom; } catch { return null; }
    }

    private static bool OnScreen(Camera cam, Vector3 world)
    {
        try
        {
            var vp = cam.WorldToViewportPoint(world);
            return vp.z > 0f && vp.x >= 0f && vp.x <= 1f && vp.y >= 0f && vp.y <= 1f;
        }
        catch { return false; }
    }

    /// <summary>
    /// v0.19.0/v0.19.1: the IN-LEVEL revert (feature off / not in level / hero dead / master off), i.e. the cases
    /// where the cached objects still exist. v0.19.1: every invoke goes through the liveness-checked helpers, so
    /// a proxy that died under us (a destroyed enemy, a half-unloaded scene) is skipped instead of invoked.
    /// </summary>
    private static void RevertOutline(string reason)
    {
        if (_outlined.Count == 0) return;
        int n = 0;
        foreach (var kv in _outlined)
        {
            RestoreWidth(kv.Key);   // v0.18.0: the game's own _OutlineWidth first (RevertOutLineEffect only does colour)
            RevertXray(kv.Key, kv.Value);   // v0.19.0: then the see-through state, if we switched it on for this entity
            if (RevertOutLineEffect(kv.Value)) n++;   // v0.19.1: liveness-checked colour revert (counts only real calls)
        }
        _outlined.Clear();
        _outlineWidths.Clear();
        _outlineWidthOf.Clear();
        _xrayIds.Clear();   // v0.19.0: everything we xray'd was just reverted above
        _outlineOff += n;
        Plugin.Heartbeat("OUTLINE", "revert n=" + n + " reason=" + reason +
            " (on=" + _outlineOn + " off=" + _outlineOff + ")");
    }

    // ------------------------------------------------------------------ 5. third person (feasibility 4)
    private static bool _tpsEntered, _tpsLogged;

    /// <summary>
    /// v0.11.0 (feasibility section 4): use the GAME's own third-person switch so the game keeps owning the
    /// camera - we never build a rig. Enter = HeroCameraManager.ChangeToTpsMode(TpsMode, 0f) (api-27663057:1376);
    /// leave = HeroCameraManager.ChangeToFpsMode(AnimationCurve) (api-27663057:1375) with a REAL curve - see
    /// TpsOffAttempt for the v0.20.0 exit rules (a null curve throws; the direct
    /// `CameraManager.CurCameraMode = FPS` write of v0.12.3 is gone because it wedged the game's own restore).
    /// Reverted on disable, level change and death, so the game can never be left stuck in TPS.
    ///
    /// Camera arbitration: TpsActive is true whenever the GAME is in third person (CameraManager.CurCameraMode
    /// == CameraMode.TPS, api-27663057:291) or we entered it. PullEngine checks it and writes NOTHING - the view
    /// in TPS belongs to CameraBoom/Cinemachine, so our rotation write would either be ignored or fight the
    /// boom. The follow option would need the WEAPON's fire origin (muzzle / OCPreBullet) to avoid the
    /// third-person parallax error; the muzzle is only reachable through
    /// CArgBase.CrtArgMuzzleTransform(skill, "muzzle") (api-27663057:4156) with a CSkillBase we cannot obtain
    /// from here, so the option logs AIM_TPS unsupported reason=no-origin and still writes nothing rather than
    /// producing wrong pulls.
    /// </summary>
    internal static bool TpsActive
    {
        get { try { return _tpsEntered || CameraManager.CurCameraMode == CameraMode.TPS; } catch { return _tpsEntered; } }
    }

    // HeroCameraManager is present in the interop assembly but NOT public there, so it cannot be referenced at
    // compile time; it is resolved once by reflection from the same assembly CameraManager comes from
    // (Assembly-CSharp) and invoked through MethodInfo - the documented route, with no direct type dependency.
    private static Type _tpsType;
    private static MethodInfo _tpsEnter, _tpsExit;
    private static bool _tpsResolved, _tpsUnsupportedLogged, _tpsProbed;

    // v0.20.0: the exit is verified and self-correcting, so it needs read-back handles and a second route.
    // Resolved once in ResolveTpsApi:
    //   HeroCameraManager.TarCamMode (public static field, CameraMode) - the game's TARGET camera mode.
    //     NormalCS.Enter() (RVA 0xD33910) re-applies TPS whenever TarCamMode == TPS, so an exit that leaves it
    //     set is not an exit, and a read-back that ignores it can claim success while the camera stays third
    //     person. This field is the game-side truth for "is third person still wanted".
    //   HeroCameraManager.CSObject (public static field, CameraStateBase) - the live camera state object
    //     (NormalCS); route 2 of the exit and the state read-back go through it.
    private static FieldInfo _tpsTarModeF, _tpsCsF;
    private static Type _tpsCsType;
    private static MethodInfo _tpsCsExit;
    private static FieldInfo _tpsCsCurF, _tpsCsTarF, _tpsCsChangingF;

    /// <summary>
    /// v0.20.0: the `changeTime` argument the game's own exit expects. HeroCameraManager.ChangeToFpsMode(
    /// AnimationCurve) (RVA 0xD1AE60) DEREFERENCES the curve - a null one throws NullReferenceException at
    /// [0x00000], which is what made v0.11.0-v0.19.x fall through to the harmful direct write - and turns it
    /// into the float NormalCS.ChangeToFpsMode(float) (RVA 0xD33160) takes: it reads keys[0] and passes one of
    /// its floats. A change time <= 0 selects the INSTANT branch (isChanging = false, SetFpsState(),
    /// curCamMode/tarCamMode = 0), so every field of this curve is 0: whichever keyframe field the game reads,
    /// the change time is 0 and the exit cannot be starved by the re-assert loop. (Its only two callers in the
    /// game - BoltBehavior.CBehaviorAction.CameraModeChanged RVA 0x8C6C30 and SkillBolt.CActionBase.
    /// ChangeCameraMode RVA 0x7A0C70 - both pass a real AnimationCurve, never null.)
    /// </summary>
    private static AnimationCurve TpsExitCurve()
    {
        if (_tpsExitCurve == null) _tpsExitCurve = AnimationCurve.Linear(0f, 0f, 0f, 0f);
        return _tpsExitCurve;
    }

    private static AnimationCurve _tpsExitCurve;

    private static void ResolveTpsApi()
    {
        if (_tpsResolved) return;
        _tpsResolved = true;
        try
        {
            var asm = typeof(CameraManager).Assembly;
            _tpsType = asm.GetType("HeroCameraManager", false);
            if (_tpsType == null)
            {
                // the interop may place game types in a namespace - scan by simple name instead
                try
                {
                    foreach (var t in asm.GetTypes())
                        if (t.Name == "HeroCameraManager") { _tpsType = t; break; }
                }
                catch (Exception e) { Plugin.Heartbeat("TPS", "scan failed: " + e.GetType().Name + ": " + e.Message); }
            }
            if (_tpsType == null) { Plugin.Heartbeat("TPS", "unsupported reason=no-type (HeroCameraManager not in " + asm.GetName().Name + ")"); return; }
            foreach (var m in _tpsType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                var ps = m.GetParameters();
                if (m.Name == "ChangeToTpsMode" && ps.Length == 2 && ps[1].ParameterType == typeof(float)) _tpsEnter = m;
                else if (m.Name == "ChangeToFpsMode" && ps.Length == 1) _tpsExit = m;
            }
            if (_tpsEnter == null || _tpsExit == null)
                Plugin.Heartbeat("TPS", "unsupported reason=no-method enter=" + (_tpsEnter != null) + " exit=" + (_tpsExit != null));
            else
            {
                // v0.20.0: the read-back / fallback handles (see the field block above). Both fields are public
                // statics on a type that is not public in the interop, so they are reached by reflection.
                _tpsTarModeF = _tpsType.GetField("TarCamMode");
                _tpsCsF = _tpsType.GetField("CSObject");
                ResolveTpsStateApi();
                Plugin.Heartbeat("TPS", "api ok type=HeroCameraManager enter=ChangeToTpsMode(TpsMode,float) " +
                    "exit=ChangeToFpsMode(curve) source=" + typeof(CameraManager).Assembly.GetName().Name +
                    " tarCamMode=" + (_tpsTarModeF != null) + " cs=" + (_tpsCsF != null) +
                    " csExit=" + (_tpsCsExit != null));   // v0.20.0: prove the read-back + route 2 resolved
            }
        }
        catch (Exception e) { Plugin.Heartbeat("TPS", "unsupported reason=reflect " + e.GetType().Name + ": " + e.Message); }
    }

    public static void TickTps()
    {
        try
        {
            bool want = Settings.Enabled.Value && Settings.TpsEnable.Value && Plugin.InLevel && !Dead();
            string reason = !Settings.TpsEnable.Value ? "off"
                : !Plugin.InLevel ? "not-in-level"
                : Dead() ? "dead" : "master-off";
            if (!want)
            {
                if (_tpsEntered) { TpsOff(reason, null); return; }
                // v0.12.3: keep nudging for a few seconds after we left - some game states re-enter TPS.
                if (_tpsRetryUntil > 0f)
                {
                    float now2 = Time.realtimeSinceStartup;
                    if (now2 > _tpsRetryUntil)
                    {
                        _tpsRetryUntil = -1f;
                        _tpsReenterMode = null;
                        // v0.20.0: the bounded re-assert gave up. Say so (and never claim success) instead of
                        // silently reporting the TPS we caused as "game-driven".
                        if (TpsStillTps())
                            Plugin.Heartbeat("TPS", "off failed attempts=" + _tpsAttempt + " state=" + TpsStateText() +
                                " reason=" + reason);
                        return;
                    }
                    // v0.20.0: RE-ASSERT while the game still reports third person, but never while a camera
                    // transition is in flight (re-issuing ChangeToFpsMode would restart the animation and starve
                    // it forever). TpsStillTps() counts the game's own TarCamMode, not just our request.
                    if (TpsStillTps() && !TpsChanging() && now2 >= _tpsNextRetry)
                    {
                        _tpsNextRetry = now2 + 0.5f;
                        TpsOffAttempt(reason);
                    }
                    return;
                }
                // the game put us in third person by itself (a hero skill): leave it alone, but say so once.
                if (TpsActive) Gate("tps", "game-driven");
                return;
            }
            Ungate("tps");
            if (TpsActive)
            {
                // v0.20.0: the mode dropdown must ALWAYS have an effect (the user's 关不掉 report included
                // "switching the dropdown does nothing"). Re-calling the enter with the new mode is a no-op:
                // NormalCS.ChangeToTpsMode(tpsMode, 0f) (RVA 0xD33450) sets CameraManager.CurTpsMode and then
                // SetTpsState() (RVA 0xD34070), which early-returns while CameraManager.CurCameraMode is already
                // TPS. The switch therefore has to be exit+enter: the exit runs SetFpsState() (RVA 0xD33CE0),
                // which DEACTIVATES the boom GameObject, and the enter's SetTpsState() re-activates it ->
                // CameraBoom.OnEnable -> UpdateConfig (RVA 0x1E05870), which picks the config whose
                // CameraBoomConfig.TpsMode == CameraManager.CurTpsMode. Exit first, then enter with the new mode.
                if (_tpsEntered && Settings.TpsMode.Value != _tpsAppliedMode)
                {
                    Plugin.Heartbeat("TPS", "mode change " + _tpsAppliedMode + "->" + Settings.TpsMode.Value +
                        " route=exit+enter");
                    TpsOff("mode-change", Settings.TpsMode.Value);
                }
                return;
            }
            EnterTps(Settings.TpsMode.Value);
        }
        catch (Exception e)
        {
            _tpsEntered = false;
            Plugin.HeartbeatThrottled("TPS_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>
    /// v0.20.0: enter third person (also used to re-enter after a mode switch, hence not inline in TickTps).
    /// HeroCameraManager.ChangeToTpsMode(TpsMode, 0f) (RVA 0xD1B0F0) writes HeroCameraManager.TarCamMode = TPS
    /// and then NormalCS.ChangeToTpsMode(mode, 0) - which is where CameraManager.CurTpsMode is set (RVA
    /// 0x129FEF0) before the state is built, so the mode is applied by the game, not by us.
    /// </summary>
    private static void EnterTps(string mode)
    {
        ResolveTpsApi();
        if (_tpsEnter == null)
        {
            if (!_tpsUnsupportedLogged)
            {
                _tpsUnsupportedLogged = true;
                Plugin.Heartbeat("TPS", "skip reason=no-api (the game's TPS entry point is unavailable)");
            }
            return;
        }
        GameApi.InvokeGuarded(_tpsEnter, null, new object[] { ParseTpsMode(mode), 0f });
        _tpsEntered = true;
        _tpsAppliedMode = mode;   // v0.20.0: what the dropdown currently has applied (drives the mode change)
        if (!_tpsLogged)
        {
            _tpsLogged = true;
            Plugin.Heartbeat("TPS", "on mode=" + mode + " route=HeroCameraManager.ChangeToTpsMode(float) curCamMode=" +
                CurCamMode() + " curTpsMode=" + CurTpsMode() + " tarCamMode=" + TarCamModeText());
        }
    }

    private static float _tpsRetryUntil = -1f, _tpsNextRetry;
    private static int _tpsAttempt;
    private static string _tpsAppliedMode;    // v0.20.0
    private static string _tpsReenterMode;    // v0.20.0: non-null = this exit is a mode switch, re-enter after it

    /// <summary>
    /// v0.20.0: start (or re-start) the exit. <paramref name="reenterMode"/> is non-null when the user changed
    /// the mode dropdown while third person was active - then this exit is followed by a re-enter with the new
    /// mode (see TickTps for why the switch cannot be an enter alone).
    /// </summary>
    private static void TpsOff(string reason, string reenterMode)
    {
        _tpsEntered = false;
        _tpsLogged = false;
        _tpsAttempt = 0;
        _tpsReenterMode = reenterMode;
        _tpsRetryUntil = Time.realtimeSinceStartup + 4f;   // keep nudging for a few seconds
        // v0.20.0: with no level loaded the game's camera code must not be invoked at all (see TpsOffNoLevel).
        // The reason string cannot carry that decision (it is "off" whenever the feature is switched off, even
        // out of level), so the level is checked here and in TpsOffAttempt.
        if (!Plugin.InLevel) { TpsOffNoLevel(reason); return; }
        TpsOffAttempt(reason);
    }

    /// <summary>
    /// v0.20.0: the level is gone, so the camera rig we entered third person in is being torn down with it - and
    /// no game camera method may be invoked while no level is loaded: SetFpsState() (RVA 0xD33CE0) calls into the
    /// scene's GameObjects/Behaviours (SetActive, Behaviour.enabled, SetParent, ScriptEventManager), and a
    /// native call on a destroyed Unity object is an UNCATCHABLE process failure, not a managed exception (the
    /// crash-audit's class #1, see DropOutlineCaches). This is what the game itself does on a level transition:
    /// HeroCameraManager.ClearHero (RVA 0xD1B750, from HeroCtrlMgr.ClearHero) resets the FIELDS - TarCamMode = 0,
    /// CameraManager._curCamMode = 0, CSObject.Clear() - and never calls ChangeToFpsMode. Clearing TarCamMode is
    /// the part that matters here: it is what keeps the NEXT level in first person, because NormalCS.Enter
    /// (RVA 0xD33910) re-enters third person only while TarCamMode is TPS.
    /// </summary>
    private static void TpsOffNoLevel(string reason)
    {
        ResolveTpsApi();
        _tpsEntered = false;
        _tpsLogged = false;
        _tpsReenterMode = null;
        _tpsRetryUntil = -1f;
        string err = null;
        try
        {
            if (_tpsTarModeF != null) _tpsTarModeF.SetValue(null, CameraMode.FPS);
        }
        catch (Exception e) { err = Describe(e); }
        Plugin.Heartbeat("TPS", "off route=field-reset(no-level) ok=" + (TarCamModeIsTps() ? 0 : 1) +
            " state=" + TpsStateText() + " reason=" + reason + (err != null ? " err=" + err : ""));
    }

    /// <summary>
    /// v0.20.0: leave third person FOR REAL, with verification, re-asserting while the game still reports TPS.
    /// The game's own route is FIRST and the state is read back after every attempt (the read-back is the
    /// acceptance evidence: `ok=`/`state=`). Two routes, in this documented order:
    ///   1. HeroCameraManager.ChangeToFpsMode(TpsExitCurve()) - the game's own exit (RVA 0xD1AE60; its only two
    ///      callers, RVA 0x8C6C30 and RVA 0x7A0C70, both pass a real AnimationCurve). It writes
    ///      HeroCameraManager.TarCamMode = FPS and then NormalCS.ChangeToFpsMode(0) (RVA 0xD33160) ->
    ///      SetFpsState() (RVA 0xD33CE0), which re-enables the main + weapon camera, disables the boom
    ///      GameObject, re-parents the hero camera effect root and sets CameraManager.CurCameraMode = FPS.
    ///      A NULL curve throws NullReferenceException inside the method (RVA 0xD1AE60: `if (param_1 == 0)
    ///      throw`) - the v0.11.0-v0.19.x bug.
    ///   2. NormalCS.ChangeToFpsMode(0f) on HeroCameraManager.CSObject + HeroCameraManager.TarCamMode = FPS -
    ///      the same body reached without the AnimationCurve argument (covers a throw on route 1 and a state
    ///      object whose StateName is not the "Normal" literal ChangeToFpsMode gates on).
    /// REMOVED on purpose (v0.12.3 route 2/3): `CameraManager.CurCameraMode = CameraMode.FPS` and
    /// `ClearTpsCamera()`. SetFpsState() EARLY-RETURNS while CameraManager.CurCameraMode is already FPS, so the
    /// direct write turned the game's own restore into a permanent no-op - the camera stayed third person while
    /// the read-back said FPS. That is exactly the reported 关不掉 (and why the dropdown could not recover it):
    /// NEVER write CurCameraMode directly. ClearTpsCamera() only nulls CameraManager._tpsCamera/_tpsCameraCom
    /// and leaves the state machine in TPS, so it is not an exit either.
    /// </summary>
    private static void TpsOffAttempt(string reason)
    {
        // v0.20.0: the re-assert loop can outlive the level (a scene unload in the middle of the exit window) -
        // the game's camera code is never invoked then; the field reset ends the exit instead.
        if (!Plugin.InLevel) { TpsOffNoLevel(reason); return; }
        ResolveTpsApi();
        _tpsAttempt++;
        string route;
        string err = null;
        try
        {
            if (_tpsExit == null)
            {
                route = "CSObject.ChangeToFpsMode";
                ExitViaStateObject();
            }
            else if (_tpsAttempt == 1)
            {
                route = "ChangeToFpsMode";
                GameApi.InvokeGuarded(_tpsExit, null, new object[] { TpsExitCurve() });
            }
            else
            {
                // v0.20.0: keep re-trying the game's own route, and add the state-object route on top of it.
                route = "ChangeToFpsMode+CSObject";
                try { GameApi.InvokeGuarded(_tpsExit, null, new object[] { TpsExitCurve() }); }
                catch (Exception e1) { err = Describe(e1); }
                ExitViaStateObject();
            }
        }
        catch (Exception e)
        {
            route = "attempt" + _tpsAttempt;
            err = err == null ? Describe(e) : err + " | " + Describe(e);
        }
        bool still = TpsStillTps();
        Plugin.Heartbeat("TPS", "off route=" + route + " ok=" + (still ? 0 : 1) + " state=" + TpsStateText() +
            " attempt=" + _tpsAttempt + " reason=" + reason + (err != null ? " err=" + err : ""));
        if (!still)
        {
            _tpsRetryUntil = -1f;
            string reenter = _tpsReenterMode;
            _tpsReenterMode = null;
            if (reenter != null) EnterTps(reenter);   // v0.20.0: mode switch = exit, then enter with the new mode
        }
    }

    /// <summary>v0.20.0 route 2: the two writes HeroCameraManager.ChangeToFpsMode makes, reached through the
    /// state object itself - NormalCS.ChangeToFpsMode(0f) (the float overload, no AnimationCurve) plus the
    /// game's own target-mode field.</summary>
    private static void ExitViaStateObject()
    {
        try
        {
            if (_tpsTarModeF != null) _tpsTarModeF.SetValue(null, CameraMode.FPS);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("TPS_ERR", "tarCamMode: " + Describe(e), 5.0); }
        var cs = TpsStateObject();
        if (cs == null || _tpsCsExit == null)
            throw new InvalidOperationException("no state object cs=" + (cs != null) + " exit=" + (_tpsCsExit != null));
        if (_tpsCsType != null && !_tpsCsType.IsInstanceOfType(cs))
            throw new InvalidOperationException("state object is " + cs.GetType().Name + ", not NormalCS");
        GameApi.InvokeGuarded(_tpsCsExit, cs, new object[] { 0f });
    }

    /// <summary>v0.20.0: HeroCameraName.NormalCS - the camera state object behind HeroCameraManager.CSObject.
    /// Its type is not public in the interop, so it is found by simple name in the same assembly (the existing
    /// scan pattern of this file). The private fields are the state machine's own truth and drive the read-back:
    /// curCamMode(0x34)/tarCamMode(0x38) are what NormalCS.Update animates and isChanging(0x30) says whether a
    /// transition is in flight.</summary>
    private static void ResolveTpsStateApi()
    {
        try
        {
            var asm = typeof(CameraManager).Assembly;
            _tpsCsType = asm.GetType("HeroCameraName.NormalCS", false);
            if (_tpsCsType == null)
            {
                try
                {
                    foreach (var t in asm.GetTypes())
                        if (t.Name == "NormalCS") { _tpsCsType = t; break; }
                }
                catch (Exception e) { Plugin.Heartbeat("TPS", "state scan failed: " + Describe(e)); }
            }
            if (_tpsCsType == null) return;
            _tpsCsExit = _tpsCsType.GetMethod("ChangeToFpsMode", BindingFlags.Public | BindingFlags.Instance,
                null, new[] { typeof(float) }, null);
            const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
            _tpsCsCurF = _tpsCsType.GetField("curCamMode", F);
            _tpsCsTarF = _tpsCsType.GetField("tarCamMode", F);
            _tpsCsChangingF = _tpsCsType.GetField("isChanging", F);
        }
        catch (Exception e) { Plugin.Heartbeat("TPS", "state api failed: " + Describe(e)); }
    }

    private static object TpsStateObject()
    {
        try { return _tpsCsF == null ? null : _tpsCsF.GetValue(null); } catch { return null; }
    }

    /// <summary>v0.20.0: the game's TARGET camera mode (HeroCameraManager.TarCamMode). NormalCS.Enter()
    /// re-applies third person whenever this is TPS, so a real exit has to clear it. "?" = not readable.</summary>
    private static string TarCamModeText()
    {
        try
        {
            var v = _tpsTarModeF == null ? null : _tpsTarModeF.GetValue(null);
            return v == null ? "?" : v.ToString();
        }
        catch { return "?"; }
    }

    private static bool TarCamModeIsTps()
    {
        try
        {
            var v = _tpsTarModeF == null ? null : _tpsTarModeF.GetValue(null);
            return v != null && Convert.ToInt32(v) == (int)CameraMode.TPS;
        }
        catch { return false; }
    }

    /// <summary>v0.20.0: is the game still in (or on its way into) third person? Our own flag counts (the enter
    /// was accepted), CameraManager.CurCameraMode counts, and so does the game's own TarCamMode - the flag that
    /// makes the next NormalCS.Enter() re-enter third person.</summary>
    private static bool TpsStillTps()
    {
        if (TpsActive) return true;
        return TarCamModeIsTps();
    }

    /// <summary>v0.20.0: true while the game animates a camera transition (NormalCS.isChanging). The re-assert
    /// is skipped then: re-issuing ChangeToFpsMode restarts the animation and would starve it forever.</summary>
    private static bool TpsChanging()
    {
        try
        {
            var cs = TpsStateObject();
            if (cs == null || _tpsCsChangingF == null) return false;
            return Convert.ToBoolean(_tpsCsChangingF.GetValue(cs));
        }
        catch { return false; }
    }

    /// <summary>v0.20.0: the exit's read-back. cur/tar are CameraManager.CurCameraMode and the game's
    /// HeroCameraManager.TarCamMode; cs is the state object's own curCamMode/tarCamMode and chg its isChanging
    /// (both dropped when unreadable).</summary>
    private static string TpsStateText()
    {
        string s = "cur=" + CurCamMode() + " tar=" + TarCamModeText();
        try
        {
            var cs = TpsStateObject();
            if (cs != null && _tpsCsCurF != null)
            {
                s += " cs=" + _tpsCsCurF.GetValue(cs) + "/" + (_tpsCsTarF == null ? "?" : _tpsCsTarF.GetValue(cs));
                if (_tpsCsChangingF != null)
                {
                    var c = _tpsCsChangingF.GetValue(cs);
                    s += " chg=" + (c == null ? "?" : (Convert.ToBoolean(c) ? "1" : "0"));
                }
            }
        }
        catch { }
        return s;
    }

    /// <summary>v0.20.0: one-line exception text (the inner exception is what TargetInvocationException hides).</summary>
    private static string Describe(Exception e)
    {
        return e.GetType().Name + ": " + (e.InnerException != null ? e.InnerException.Message : e.Message);
    }

    /// <summary>v0.12.3: the panel's read-only TPS truth line (Chinese only).</summary>
    internal static string TpsStatusText
    {
        get
        {
            try
            {
                bool tps = TpsActive;
                return "状态=" + (tps ? "第三人称" : "第一人称") + " 来源=" + (tps ? (_tpsEntered ? "本插件" : "游戏") : "无");
            }
            catch { return "?"; }
        }
    }

    private static string CurCamMode()
    {
        try { return CameraManager.CurCameraMode.ToString(); } catch { return "?"; }
    }

    private static string CurTpsMode()
    {
        try { return CameraManager.CurTpsMode.ToString(); } catch { return "?"; }
    }

    /// <summary>The TpsMode enum from the dump (api-27663057:4981): FREE = 0, FIXED = 1, LION_FREE = 2, WIN_GOD = 3.</summary>
    private static TpsMode ParseTpsMode(string s)
    {
        switch ((s ?? "FREE").Trim().ToUpperInvariant())
        {
            case "FIXED": return TpsMode.FIXED;
            case "LION_FREE": return TpsMode.LION_FREE;
            case "WIN_GOD": return TpsMode.WIN_GOD;
            default: return TpsMode.FREE;
        }
    }

    // ------------------------------------------------------------------ 6b. FPS path (v0.28.0)
    // The TPS hook above is inert in first person: `ThirdPersonCamera.Apply` is not called at all there, which is
    // why the v0.25.0 session logged `ADS_SNAP_PATCH bound ...` and then not a single `ADS_SNAP suppressed`.
    // The FPS "right button pulls the view" chain, all from dump.cs:
    //   CameraCtrl.Update (RVA 0x1E0B360, api-27663057:258) derives `m_AutoAimat` (api-27663057:219) from the four
    //     CameraData floats and pushes it out with ScriptEventManager.ExecEvent<bool>; it writes NO rotation.
    //     -> the receiver is AutoAimat.SetAutoAimatFlag (RVA 0x9F9150, api-27663057:119) => AutoAimat.AutoAimatFlag
    //        (api-27663057:117); AutoAimat.HasTargetFlag (RVA 0x9F8CF0, api-27663057:120) => AutoAimat.HasTarget
    //        (api-27663057:118). So `m_AutoAimat` is a PUBLISHED MIRROR, not the switch.
    //   AutoAimat.AimAtTarget(float speed = 3) (RVA 0x9F8B60, api-27663057:121) is the per-frame driver; its body
    //     could not be read cleanly in this build (the decompiler loses the argument slots and renders the
    //     il2cpp class-init prologue plus a throw path) -> the exact gating it does is [OPEN], but it does not
    //     matter for us: the only rotation in the chain is written one level below.
    //   AutoAimat.Rotation(Transform collider, float speed) (RVA 0x9F8D80, api-27663057:123) is that writer, and
    //     it writes exactly two rotations with Quaternion.Slerp(..., Time.deltaTime * speed):
    //         Transform.set_rotation(hero aim anchor)   // AimAssistCtrl.HeroObj (api-27663057:65) + 0x88
    //         Transform.set_rotation(CameraManager.MainCamera)   // api-27663057:281 - THE VIEW
    //     `speed` is the per-weapon 吸附力度 (the three tiers); `AimAssistCtrl.rotateSpeed` (api-27663057:57) is
    //     the same knob for the other-player path.
    //   Not this path: AimAssistCtrl.RotateSightToTarget(int playerID) (RVA 0xDAAA60, api-27663057:98) rotates
    //     ANOTHER player's sight toward AimAssistCtrl.AimTargetRoot (the "being aimed at" indicator) and is gated
    //     by AimAssistCtrl.aimAssist / pcsetaimAssist (api-27663057:62/61) - deliberately NOT patched.
    //   OCMonster / TATWeaknessMonsterCom.SetAutoAimatActive(bool) (api-27663057:2617 / 946908) are the TARGET side
    //     (the monster shows it is being aimed at), not the local view.
    // So the FPS suppression is one prefix on Rotation: while Aim/NoAdsSnap is on and Fire2 is held the call is
    // skipped, which removes the pull and nothing else - no flag, no weapon state, no camera mode, no return value
    // (Rotation is void). Nothing is written, so there is no state to restore and no second camera writer; the
    // TPS side keeps its save/restore pair because there we DO mutate fields.
    // ------------------------------------------------------------------ 6. weapon right-button (ADS) snap (v0.25.0)
    // EVIDENCE — docs/evidence/decompiled-logic.md §4 (`ThirdPersonCamera.Apply`, RVA 0x10B9E10, ICF-unique, 3 direct
    // callers: Awake @ 0x10BA813, Cut @ 0x10BA927, LateUpdate @ 0x10BAB3E):
    //     if (Input.GetButton("Fire2")) {                       // right mouse / ADS held
    //         this->snap = true;
    //   SNAP:
    //         if (AngleDistance(currentAngle, originalTargetAngle) < 3.0f) this->snap = false;
    //         smoothLag = this->snapSmoothLag;  maxSpeed = this->snapMaxSpeed;
    //     } else { ... angularSmoothLag / angularMaxSpeed ... }
    //     float newAngle = Mathf.SmoothDampAngle(currentAngle, targetAngle, &angleVelocity, smoothLag, maxSpeed);
    // Field names + offsets, straight from build/dump/dump.cs (class ThirdPersonCamera @ api-27663057:4950):
    //     snap           bool  @ api-27663057:4966 (0x6C, private)
    //     snapSmoothLag  float @ api-27663057:4958 (0x3C, public)
    //     snapMaxSpeed   float @ api-27663057:4959 (0x40, public)
    //     angleVelocity  float @ api-27663057:4965 (0x68, private) — deliberately NOT written (see below)
    //
    // WHY zeroing the two floats freezes the yaw without skipping anything: Unity clamps the angular change to
    // `maxSpeed * smoothTime`, so maxSpeed == 0 makes the clamped target equal to the CURRENT angle, and
    // smoothTime == 0 (Unity clamps it to 1e-4) collapses the residual velocity in that same call. Everything
    // else in Apply — target centre/head, targetHeight, distance, SetUpRotation — keeps running unchanged, and
    // ONLY the Fire2/SNAP branch reads these two fields (the else branch uses angularSmoothLag/angularMaxSpeed),
    // so the suppression is scoped to exactly the weapon's right-button pull. Apply itself is never skipped, so
    // the right button keeps every other function: weapon skill, ADS state, 吸附档位 switching.
    //
    // Revert: the prefix saves this instance's three fields and the postfix writes them back (paired through
    // Harmony `__state`, so nesting/re-entry cannot mis-pair; Harmony emits the postfix in a finally, so the
    // original throwing still restores). `snap` is restored to its PRE-CALL value on purpose: Apply re-derives
    // it from the Fire2 branch on every call, and while we suppress the SNAP branch has nothing to do, so the
    // pre-call value leaves no trace and the game's own latch is cleared normally once the button is released.
    // A save whose postfix never ran is put back by AdsSnapRecover() from the tick, so the game's own values can
    // never stay zeroed. With Aim/NoAdsSnap off the prefix returns before reading or writing ANYTHING.
    //
    // Never patched here: the folded stubs 0x12D95A0 / 0x717390 (HookGuard deny-list), and no return value is
    // touched — `Apply` is `void` and stays `void`.
    private const string AdsSnapOwnerTps = "gra.assist.adssnap";
    private const string AdsSnapOwnerFps = "gra.assist.adssnap.fps";
    private const double AdsSnapLogSeconds = 1.0;

    private static bool _adsPatchTried, _adsRouteLogged, _adsWriteLogged;
    private static bool _adsTpsBound, _adsFpsBound;
    private static string _adsTpsRva = "?", _adsFpsRva = "?", _adsTpsWhy, _adsFpsWhy;
    private static int _adsSuppressed;
    private static long _adsNextLog;

    // Harmony `__state`: the per-call save. Default (Suppressed == false) means "this call changed nothing".
    private struct AdsSnapSave
    {
        public bool Suppressed;                          // did we actually zero something?
        public bool Snap;                                // the values we replaced
        public float SmoothLag, MaxSpeed;
        public bool WroteSnap, WroteLag, WroteSpeed;     // which of them we really changed
    }

    // Safety net for a postfix that never ran (process-level failure paths): the tick restores this.
    private static object _adsOutstandingInst;
    private static AdsSnapSave _adsOutstandingSave;
    private static int _adsOutstanding;

    private static bool AdsFire2Held()
    {
        try { return Input.GetButton("Fire2"); } catch { return false; }
    }

    /// <summary>
    /// v0.25.0/v0.28.0 — install BOTH camera-mode paths, one line of evidence for the pair.
    ///   tps = prefix+postfix on <c>ThirdPersonCamera.Apply(Transform, Vector3)</c> (RVA 0x10B9E10): zero the snap
    ///         fields for the duration of the call and put them back.
    ///   fps = prefix on <c>AutoAimat.Rotation(Transform, float)</c> (RVA 0x9F8D80): the call is skipped while the
    ///         toggle is on and the right button is held (see the FPS block below for the evidence).
    /// Idempotent. Called from <see cref="Tick"/> on the first tick (after <c>Plugin.GameReady()</c>, the same
    /// deferral the FIRE_PROBE detours use) and safe to call from Load as well: the second call is a no-op.
    /// </summary>
    public static void PatchAdsSnap()
    {
        if (_adsPatchTried) return;
        _adsPatchTried = true;
        BindAdsSnapTps();
        BindAdsSnapFps();
        AdsSnapReport();
        BindAbsorb();
    }

    // ------------------------------------------------------------------ 6c. trace-gun absorb (v0.35.0)
    // EVIDENCE — docs/evidence/absorb-weakspot-shield-evidence.md §2. The two hooks above never fired once in 21 sessions
    // (`ADS_SNAP_PATCH bound …` then 0 `ADS_SNAP suppressed`): 追猎's three tiers are the TRACE-GUN ABSORB
    // (TraceGunMono / TRACE_MODE / AbsordComManager), which turns the view in exactly two places, both
    // Slerp + set_rotation on HeroCtrlMgr.Controller (pitch) and its parent (yaw):
    //   AbsordComBase.RotateToTargetDir(Vector3 targetDir, float t)   RVA 0xD9ED90 - Normal (t = speed*0.001) and
    //                                                                   Force (t = 1.0, a one-frame snap) states
    //   AbsordComManager.FastAbsordUpdate()                            RVA 0xDA0500 - only while IsFastAbsord, which
    //     AbsordComManager.SetFastAbsord(NewPlayerObject, float)       RVA 0xDA1B50 sets (and nothing else does)
    // and it slows the mouse while the crosshair crosses the target:
    //   AbsordComBase.OpenDamp(float mult)                             RVA 0xD9ECF0 - writes
    //     ETCTransformCtrl.ControllerPitchETCCtrl.m_offsetRotateMult (0x88); CheckRotateUpdate (0xF5F080) applies
    //     rotate *= (1 - mult) when mult >= 1e-6, i.e. 0 is neutral.
    // So while Aim/NoAdsSnap (or 自动战斗) is on: RotateToTargetDir and SetFastAbsord are skipped and OpenDamp's `mult`
    // is rewritten to 0 (the call still runs, so a slowdown set before the switch was turned on is cleared too).
    // FastAbsordUpdate itself is NOT skipped - that would freeze IsFastAbsord at true; one already running ends by its
    // own timer. Target finding, isOpenAbsord, the tier switch and AimDamp's timers keep running; nothing of ours is
    // written, so the switch off is the revert. None of the three RVAs is in FoldedStubs.g.cs.
    private const string AdsSnapOwnerAbsorb = "gra.assist.adssnap.absorb";
    private static int _absorbBound;
    private static string _absorbWhy = "";
    private static int _absorbRotSkips, _absorbFastSkips, _absorbDampHits;
    private static long _absorbNextLog;

    private static void BindAbsorb()
    {
        var h = new Harmony(AdsSnapOwnerAbsorb);
        BindAbsorbOne(h, "AbsordComBase", "RotateToTargetDir", "Vector3,Single", nameof(AbsorbRotatePrefix), "rot");
        BindAbsorbOne(h, "AbsordComManager", "SetFastAbsord", "NewPlayerObject,Single", nameof(AbsorbFastPrefix), "fast");
        BindAbsorbOne(h, "AbsordComBase", "OpenDamp", "Single", nameof(AbsorbDampPrefix), "damp");
        Plugin.Heartbeat("ADS_SNAP_PATCH", "absorb " + _absorbBound + "/3" + _absorbWhy +
            " | AbsordComBase.RotateToTargetDir/2 + AbsordComManager.SetFastAbsord/2 skipped, AbsordComBase.OpenDamp/1 " +
            "mult->0 while Aim/NoAdsSnap or 自动战斗 is on (evidence: absorb-weakspot-shield-evidence.md §2)");
    }

    private static void BindAbsorbOne(Harmony h, string type, string method, string sig, string prefix, string tag)
    {
        try
        {
            var t = GameApi.T(type);
            if (t == null) { _absorbWhy += " " + tag + "=no-type"; return; }
            var m = HookGuard.Resolve(t, method, sig);
            if (m == null) { _absorbWhy += " " + tag + "=no-method"; return; }
            string label = type + "." + method + "/" + (sig.Length == 0 ? 0 : sig.Split(',').Length);
            string rejected = HookGuard.Reject(m, label, "ADS_SNAP_PATCH");
            if (rejected != null) { _absorbWhy += " " + tag + "=rejected:" + rejected; return; }
            if (!HookGuard.Claim(m, AdsSnapOwnerAbsorb)) { _absorbWhy += " " + tag + "=owned:" + (HookGuard.OwnerOf(m) ?? "?"); return; }
            h.Patch(m, prefix: new HarmonyMethod(typeof(Extra).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)));
            _absorbBound++;
            _absorbWhy += " " + tag + "=" + HookGuard.RvaText(m);
        }
        catch (Exception e) { _absorbWhy += " " + tag + "=failed:" + e.GetType().Name; }
    }

    /// <summary>v0.35.0: the absorb gate - no Fire2 requirement (the absorb is latched by the tier switch, not held).</summary>
    private static bool AbsorbOff()
    {
        try { return Settings.Enabled.Value && Eff.NoAdsSnap; } catch { return false; }
    }

    /// <summary>v0.35.0: skip the Normal / Force absorb rotation (false = the original does not run).</summary>
    private static bool AbsorbRotatePrefix()
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("absorb-rot"); return true; }   // v0.36.1: pass-through during our direct game call
        if (!AbsorbOff()) return true;
        _absorbRotSkips++;
        AbsorbLog("absorb");
        return false;
    }

    /// <summary>v0.35.0: no fast absorb is started while the switch is on.</summary>
    private static bool AbsorbFastPrefix()
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("absorb-fast"); return true; }   // v0.36.1: pass-through during our direct game call
        if (!AbsorbOff()) return true;
        _absorbFastSkips++;
        AbsorbLog("fast");
        return false;
    }

    /// <summary>v0.35.0: the mouse slowdown becomes the neutral 0 (the game's own write still happens).</summary>
    private static void AbsorbDampPrefix(ref float mult)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("absorb-damp"); return; }   // v0.36.1: pass-through during our direct game call
        if (!AbsorbOff() || mult == 0f) return;
        mult = 0f;
        _absorbDampHits++;
        AbsorbLog("damp");
    }

    /// <summary>v0.35.0: <c>ADS_SNAP suppressed=1 src=absorb|fast|damp …</c>, one line per second.</summary>
    private static void AbsorbLog(string src)
    {
        long now = Environment.TickCount64;
        if (now < _absorbNextLog) return;
        _absorbNextLog = now + (long)(AdsSnapLogSeconds * 1000.0);
        Plugin.Heartbeat("ADS_SNAP", "suppressed=1 src=" + src + " rot=" + _absorbRotSkips + " fast=" + _absorbFastSkips +
            " damp=" + _absorbDampHits);
    }

    private static void BindAdsSnapTps()
    {
        try
        {
            var t = GameApi.T("ThirdPersonCamera");
            if (t == null) { _adsTpsWhy = "no-type"; return; }
            // Exact parameter types (never the parameter count): Transform dummyTarget, Vector3 dummyCenter.
            var m = HookGuard.Resolve(t, "Apply", "Transform,Vector3");
            if (m == null) { _adsTpsWhy = "no-method Apply(Transform,Vector3)"; return; }
            string rejected = HookGuard.Reject(m, "ThirdPersonCamera.Apply/2", "ADS_SNAP_PATCH");
            if (rejected != null) { _adsTpsWhy = "rejected:" + rejected; return; }
            if (!HookGuard.Claim(m, AdsSnapOwnerTps))
            {
                _adsTpsWhy = "already-owned:" + (HookGuard.OwnerOf(m) ?? "?");
                return;
            }
            new Harmony(AdsSnapOwnerTps).Patch(m,
                prefix: new HarmonyMethod(typeof(Extra).GetMethod(nameof(AdsSnapPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic)),
                postfix: new HarmonyMethod(typeof(Extra).GetMethod(nameof(AdsSnapPostfix),
                    BindingFlags.Static | BindingFlags.NonPublic)));
            _adsTpsRva = HookGuard.RvaText(m);
            _adsTpsBound = true;
        }
        catch (Exception e) { _adsTpsWhy = "patch-failed:" + e.GetType().Name + ": " + e.Message; }
    }

    private static void BindAdsSnapFps()
    {
        try
        {
            var t = GameApi.T("AutoAimat");
            if (t == null) { _adsFpsWhy = "no-type"; return; }
            // Exact parameter types: Transform collider, float speed (api-27663057:123).
            var m = HookGuard.Resolve(t, "Rotation", "Transform,Single");
            if (m == null) { _adsFpsWhy = "no-method Rotation(Transform,Single)"; return; }
            string rejected = HookGuard.Reject(m, "AutoAimat.Rotation/2", "ADS_SNAP_PATCH");
            if (rejected != null) { _adsFpsWhy = "rejected:" + rejected; return; }
            if (!HookGuard.Claim(m, AdsSnapOwnerFps))
            {
                _adsFpsWhy = "already-owned:" + (HookGuard.OwnerOf(m) ?? "?");
                return;
            }
            new Harmony(AdsSnapOwnerFps).Patch(m,
                prefix: new HarmonyMethod(typeof(Extra).GetMethod(nameof(AdsSnapFpsPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic)));
            _adsFpsRva = HookGuard.RvaText(m);
            _adsFpsBound = true;
        }
        catch (Exception e) { _adsFpsWhy = "patch-failed:" + e.GetType().Name + ": " + e.Message; }
    }

    /// <summary>v0.28.0 — the one startup line: <c>bound tps=1 fps=1 ...</c> (or the reasons per path).</summary>
    private static void AdsSnapReport()
    {
        if (_adsRouteLogged) return;
        _adsRouteLogged = true;
        string tps = _adsTpsBound ? "1 tpsRva=" + _adsTpsRva : "0 tpsReason=" + (_adsTpsWhy ?? "?");
        string fps = _adsFpsBound ? "1 fpsRva=" + _adsFpsRva : "0 fpsReason=" + (_adsFpsWhy ?? "?");
        if (!_adsTpsBound && !_adsFpsBound)
        {
            Plugin.Heartbeat("ADS_SNAP_PATCH", "unavailable tps=" + tps + " fps=" + fps +
                " (Aim/NoAdsSnap is inert; toggle=Aim/NoAdsSnap)");
            return;
        }
        Plugin.Heartbeat("ADS_SNAP_PATCH", "bound tps=" + tps + " fps=" + fps +
            " | tps=ThirdPersonCamera.Apply/2 zeroes snap/snapSmoothLag/snapMaxSpeed (api-27663057:4966/4958/4959) " +
            "while Fire2 is held and restores them in the postfix; " +
            "fps=AutoAimat.Rotation/2 (api-27663057:123) is skipped while Fire2 is held; toggle=Aim/NoAdsSnap");
    }

    /// <summary>
    /// v0.28.0 — the FPS path. <c>AutoAimat.Rotation(Transform collider, float speed)</c> (RVA 0x9F8D80,
    /// api-27663057:123) is the ONLY method in the aim-assist chain that writes a rotation, and it writes two of
    /// them: the hero's aim anchor (via <c>AimAssistCtrl.HeroObj</c> +0x88, api-27663057:65) and
    /// <c>CameraManager.MainCamera</c> (api-27663057:281) — i.e. exactly the view. Skipping the call therefore
    /// drops nothing but the pull: it touches no flag, no weapon state and no camera mode, and the shot keeps
    /// following the view the player is holding. Nothing is written, so there is nothing to restore.
    ///
    /// Why not the "zero m_AutoAimat / aimAssist and restore" variant the contract suggests: neither field is
    /// read by the rotation itself.
    ///   * <c>CameraCtrl.m_AutoAimat</c> (api-27663057:219) is a PUBLISHED MIRROR: <c>CameraCtrl.Update</c>
    ///     (RVA 0x1E0B360, api-27663057:258) derives it from the four <c>CameraData</c> floats and pushes it out
    ///     through <c>ScriptEventManager.ExecEvent&lt;bool&gt;</c>; the receiver is
    ///     <c>AutoAimat.SetAutoAimatFlag</c> (RVA 0x9F9150, api-27663057:119), which stores it in
    ///     <c>AutoAimat.AutoAimatFlag</c> (api-27663057:117). Writing the CameraCtrl field would be overwritten by
    ///     the next Update and would not stop a single rotation.
    ///   * <c>AimAssistCtrl.aimAssist</c> / <c>pcsetaimAssist</c> (api-27663057:62/61) gate
    ///     <c>AimAssistCtrl.RotateSightToTarget(int playerID)</c> (RVA 0xDAAA60, api-27663057:98) — that one
    ///     rotates ANOTHER player's sight toward <c>AimAssistCtrl.AimTargetRoot</c> (the "being aimed at"
    ///     indicator), not the local view, so it is deliberately left alone.
    /// </summary>
    private static bool AdsSnapFpsPrefix(Transform collider, float speed)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("adssnap-fps"); return true; }   // v0.36.1: pass-through during our direct game call
        try
        {
            if (!Settings.Enabled.Value || !Eff.NoAdsSnap) return true;   // the original runs
            if (!AdsFire2Held()) return true;
            if (!HookGuard.EnterHook()) return true;      // nested entry: let the outer decision stand
            try
            {
                _adsSuppressed++;
                AdsSnapLogFps(collider, speed);
            }
            finally { HookGuard.ExitHook(); }
            return false;                                 // skip the rotation -> the view cannot be pulled
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("ADS_SNAP_ERR", "fps " + e.GetType().Name + ": " + e.Message, 5.0);
            return true;                                  // fail open: the game behaves exactly as before
        }
    }

    /// <summary>v0.28.0 — <c>ADS_SNAP suppressed=1 src=fps yaw=.. target=..</c>, one line per second.</summary>
    private static void AdsSnapLogFps(Transform collider, float speed)
    {
        long now = Environment.TickCount64;
        if (now < _adsNextLog) return;
        _adsNextLog = now + (long)(AdsSnapLogSeconds * 1000.0);
        string yaw = "?";
        try
        {
            var cam = CameraManager.MainCamera;           // the transform the skipped call would have rotated
            if (cam != null) yaw = cam.eulerAngles.y.ToString("F1");
        }
        catch { }
        string target = "?";
        try
        {
            if (collider != null) target = Convert.ToString(GameApi.GetInst(collider, "name")) ?? "?";
        }
        catch { }
        Plugin.Heartbeat("ADS_SNAP", "suppressed=1 src=fps yaw=" + yaw + " target=" + target +
            " speed=" + speed.ToString("F2") + " n=" + _adsSuppressed);
    }

    /// <summary>
    /// v0.25.0 — the whole gate. Returns before touching the instance unless General/Enabled AND
    /// Aim/NoAdsSnap are on AND the right button is held, so an OFF toggle is a literal no-op.
    /// </summary>
    private static void AdsSnapPrefix(object __instance, ref AdsSnapSave __state)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("adssnap-tps"); return; }   // v0.36.1: pass-through during our direct game call
        __state = default;
        if (__instance == null) return;
        try
        {
            if (!Settings.Enabled.Value || !Eff.NoAdsSnap) return;
            if (!AdsFire2Held()) return;
            if (!HookGuard.EnterHook()) return;          // nested entry: the outer call owns the save
            try
            {
                AdsSnapSave save;
                AdsSnapSuppress(__instance, out save);
                __state = save;                          // the postfix restores exactly this
                if (save.Suppressed)
                {
                    _adsOutstandingInst = __instance;
                    _adsOutstandingSave = save;
                    _adsOutstanding = 1;
                    if (!_adsWriteLogged)
                    {
                        _adsWriteLogged = true;
                        Plugin.Heartbeat("ADS_SNAP", "write lag=" + (save.WroteLag ? "1" : "0") +
                            " spd=" + (save.WroteSpeed ? "1" : "0") + " snap=" + (save.WroteSnap ? "1" : "0") +
                            " (0 = already zero or not writable)");
                    }
                }
            }
            finally
            {
                // EnterHook guards THIS body only (it is the shared [ThreadStatic] flag of HookGuard): it is
                // released here, so the postfix must not touch it - and a nested Apply would have been refused
                // by EnterHook above and therefore never wrote anything to pair.
                HookGuard.ExitHook();
            }
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("ADS_SNAP_ERR", "prefix " + e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>v0.25.0 — restore exactly what the prefix of THIS call changed.</summary>
    private static void AdsSnapPostfix(object __instance, AdsSnapSave __state)
    {
        try
        {
            if (!__state.Suppressed) return;             // the toggle is off / no button / nothing written
            _adsOutstanding = 0;
            _adsOutstandingInst = null;
            AdsSnapRestore(__instance, __state);
            _adsSuppressed++;
            AdsSnapLog(__instance, __state);
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("ADS_SNAP_ERR", "postfix " + e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>Read the three fields and zero only those that DIFFER (no needless native writes).</summary>
    private static void AdsSnapSuppress(object inst, out AdsSnapSave save)
    {
        save = default;
        try
        {
            // v0.33.0 (perf): typed fields (ThirdPersonCamera snapSmoothLag 0x3C / snapMaxSpeed 0x40 / snap 0x6C,
            // api-27663057:4950) - this runs every LateUpdate while Fire2 is held (it was 3 reflection reads +
            // up to 3 reflection writes per frame).
            if (inst is not global::ThirdPersonCamera tpc) return;
            save.Snap = tpc.snap;
            if (save.Snap) { tpc.snap = false; save.WroteSnap = true; }
            save.SmoothLag = tpc.snapSmoothLag;
            if (save.SmoothLag != 0f) { tpc.snapSmoothLag = 0f; save.WroteLag = true; }
            save.MaxSpeed = tpc.snapMaxSpeed;
            if (save.MaxSpeed != 0f) { tpc.snapMaxSpeed = 0f; save.WroteSpeed = true; }
            save.Suppressed = save.WroteLag || save.WroteSpeed || save.WroteSnap;
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("ADS_SNAP_ERR", "suppress " + e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>Put the saved values back (only the fields we actually changed).</summary>
    private static void AdsSnapRestore(object inst, AdsSnapSave save)
    {
        if (!save.Suppressed || inst is not global::ThirdPersonCamera tpc || !GameApi.Alive(tpc)) return;
        if (save.WroteLag) tpc.snapSmoothLag = save.SmoothLag;
        if (save.WroteSpeed) tpc.snapMaxSpeed = save.MaxSpeed;
        if (save.WroteSnap) tpc.snap = save.Snap;
    }

    /// <summary>v0.25.0 — <c>ADS_SNAP suppressed=1 yaw=..</c>, throttled to one line per second.</summary>
    private static void AdsSnapLog(object inst, AdsSnapSave save)
    {
        long now = Environment.TickCount64;
        if (now < _adsNextLog) return;
        _adsNextLog = now + (long)(AdsSnapLogSeconds * 1000.0);
        string yaw = "?", target = "?";
        try
        {
            if (GameApi.GetInst(inst, "cameraTransform") is Transform camT) yaw = camT.eulerAngles.y.ToString("F1");
        }
        catch { }
        try
        {
            if (GameApi.GetInst(inst, "_target") is Transform tgt) target = tgt.eulerAngles.y.ToString("F1");
        }
        catch { }
        Plugin.Heartbeat("ADS_SNAP", "suppressed=1 src=tps yaw=" + yaw + " target=" + target +
            " n=" + _adsSuppressed + " lag=" + save.SmoothLag.ToString("F3") +
            " spd=" + save.MaxSpeed.ToString("F3") + " snap=" + (save.Snap ? "1" : "0"));
    }

    /// <summary>
    /// v0.25.0 — the safety net: a prefix that wrote but whose postfix never ran leaves the game's own snap
    /// fields at 0. Called from the tick (main thread, i.e. between frames, never inside Apply).
    /// </summary>
    private static void AdsSnapRecover()
    {
        if (_adsOutstanding <= 0) return;
        try
        {
            _adsOutstanding = 0;
            var inst = _adsOutstandingInst;
            var save = _adsOutstandingSave;
            _adsOutstandingInst = null;
            _adsOutstandingSave = default;
            AdsSnapRestore(inst, save);
            Plugin.Heartbeat("ADS_SNAP", "recover=1 (a postfix did not run; the game's snap fields were put back)");
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("ADS_SNAP_ERR", "recover " + e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    // ------------------------------------------------------------------ helpers
    private static bool _heroLogged;
    private static string _heroSrc = "?";

    /// <summary>
    /// v0.12.1: the local hero's death flag. CRITICAL FIX - v0.9.0-v0.12.0 returned TRUE when the hero could not
    /// be resolved ("unknown"), which silently disabled every feature that reverts on death (FOV, outline,
    /// skeleton, the recoil prefix, the spread postfix) while logging nothing: that was the live "all features
    /// have no effect" regression. A hero we cannot resolve is now NOT dead, and the resolution is logged once
    /// (EXTRA_HERO) so it can never be invisible again. Two accessors are tried, because
    /// NewPlayerManager.PlayerLateUpdate turned out not to be populated on the live path.
    /// </summary>
    // v0.33.0 (perf): Dead() is asked many times per frame (recoil prefix per call, spread hooks per shot, FOV per
    // late hook, skeleton, auto trigger, pickup, bhop ...) and its first source is empty on the live path, so every
    // call fell through to a reflection read. One evaluation per frame (main thread; Harmony hooks run on it too).
    private static int _deadFrame = -1;
    private static bool _deadCached;

    private static bool Dead()
    {
        int f;
        try { f = Time.frameCount; } catch { f = -2; }
        if (f >= 0 && f == _deadFrame) return _deadCached;
        bool d = DeadUncached();
        _deadFrame = f;
        _deadCached = d;
        return d;
    }

    private static Func<object> _heroObjGetter;

    private static bool DeadUncached()
    {
        try
        {
            NewPlayerObject hero = null;
            try { hero = NewPlayerManager.PlayerLateUpdate; } catch { }
            if (hero != null) _heroSrc = "PlayerLateUpdate";
            if (hero == null)
            {
                // v0.33.0 (perf): compiled static getter instead of PropertyInfo.GetValue (this IS the live source).
                _heroObjGetter ??= HeroObjGetter();
                try { hero = _heroObjGetter() as NewPlayerObject; } catch { }
                if (hero != null) _heroSrc = "HeroHandSkinCtrl.HeroObj";
            }
            if (hero == null) { HeroProbe(false, false); return false; }   // unknown != dead
            var p = hero.playerProp;
            if (p == null) { HeroProbe(true, false); return false; }
            bool dead = p.Dead != 0;
            HeroProbe(true, dead);
            return dead;
        }
        catch { return false; }
    }

    private static Func<object> HeroObjGetter()
    {
        var typed = GameApi.StaticGetter<NewPlayerObject>("HeroHandSkinCtrl", "HeroObj");
        if (typed != null) return () => typed();
        return () => GameApi.GetStatic("HeroHandSkinCtrl", "HeroObj");
    }

    private static void HeroProbe(bool ok, bool dead)
    {
        if (_heroLogged) return;
        _heroLogged = true;
        Plugin.Heartbeat("EXTRA_HERO", "hero=" + (ok ? "ok" : "none") + " dead=" + (dead ? "1" : "0") +
            " src=" + _heroSrc + " (none -> treated as alive; see v0.12.1 notes)");
    }

    /// <summary>v0.10.0: exposed for the skeleton collect (same rule: revert while the hero is dead).</summary>
    internal static bool HeroDead => Dead();

    private static float ToFloat(object o)
    {
        try { return o == null ? 0f : Convert.ToSingle(o); } catch { return 0f; }
    }
}

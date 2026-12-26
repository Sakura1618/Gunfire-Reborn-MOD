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
/// v0.34.0 — 子弹追踪 (bullet tracking), redefined and re-hooked (docs/evidence/silent-tracking-evidence.md).
///
/// **What was wrong.** v0.16.0-v0.33.x prefixed <c>RayCastCartoon.ServerUpdateRay</c>. That method is reached only
/// through <c>HitTargetShow</c>, i.e. for casts with <c>IsCtrl == false</c> (enemies, replays): in 10 archived
/// sessions it bound every time and logged ZERO applies (`TRACK skip reason=not-local`, up to n=942266). Our own
/// bullets never curved.
///
/// **The hook now.** A prefix on <c>RayCastCartoon.HitTargetCtrl(CSkillBase skill)</c> (RVA <c>0x1910E90</c>, virtual
/// slot 32, unique, the override - the base's <c>0x71ED50</c> is a shared stub and is never touched). For the local
/// player's casts <c>CCartoonBase.Update</c> calls it every frame; its body advances <c>m_checkbulletnowpos</c>
/// (0x144) by <c>m_checkbulletattdir</c> (0x150) × <c>m_speed</c> (0x10C) × dt and ray-casts that segment - the REAL
/// hit test - and calls <c>UpdateRay</c>, which advances the visual bullet along <c>m_showbulletattdir</c> (0x168).
/// The prefix runs before both reads, so re-aiming 0x150 (from the check position) and 0x168 (from the show
/// position) steers this frame's hit test AND its tracer.
///
/// **Semantics.**
/// <list type="bullet">
/// <item>each bullet is BOUND, on its first frame, to the shared <see cref="AimSolution"/>'s target if that target
/// lies within <c>Aim/TrackFovDeg</c> of the bullet's own direction and inside <c>Aim/TrackMaxRange</c>
/// (0 = Aim/MaxRange); a later bullet never inherits an earlier one's target;</item>
/// <item>guidance: every frame the bullet turns toward the bound target's live point - or, with Aim/PredictLead,
/// toward the intercept from the bullet's own position at its own speed - by at most
/// <c>Aim/TrackTurnDegPerSec</c> × dt (0 = no limit, i.e. it flies straight at the target);</item>
/// <item>a bound target that dies / disappears mid-flight: with <c>Aim/TrackRetarget</c> the bullet re-binds to the
/// current target (same FOV rule from its current heading), else it flies straight on;</item>
/// <item>steering stops after <c>m_distance</c> metres of path (the game ends a bullet on its straight-line distance,
/// which a curving bullet may never reach) or 3 s.</item>
/// </list>
/// Tracking never changes speed. The shared prefix samples the native speed for BulletSpeed R1 before
/// InstantHit can temporarily change the first step. The same detour restores it on return or exception.
/// </summary>
internal static class BulletTracking
{
    private static bool _patched;
    internal static bool Patched => _patched;
    private static int _applies, _skips, _rays, _bound, _rebinds, _released, _expired, _newShots;
    private static float _lastApplyLog, _lastSkipLog;

    private const float MaxLife = 3f;
    private const int MaxBinds = 256;

    /// <summary>One bullet's state, keyed by the cartoon's native pointer. Cartoons are reused, so a new shot on the
    /// same object is detected by its check START (CCartoonBase.m_checkStart 0xFC, written by EnableCtrl).</summary>
    private struct Bind
    {
        public Vector3 CheckStart;
        public IntPtr InstantBullet; // CBullet allocated by Enable for this shot, even on a pooled cartoon
        public float Born;
        public float Path;
        public bool Has;            // bound to a target
        public bool Done;           // steering finished for this shot (budget / released)
        public int TargetId;
        public IntPtr ObjPtr;
        public NewPlayerObject Obj;
        public ZhuLongTargets.Kind Objective;
        public AimAnchor Anchor;
        public Vector3 Point;
        public Vector3 Vel;
        public bool VelOk;
        public float SampleTime;
        public int Epoch;
    }

    private static readonly Dictionary<IntPtr, Bind> _binds = new();
    private static readonly List<IntPtr> _evict = new();
    private static int _bindEpoch = -1;

    internal static bool On
    {
        get { try { return Settings.Enabled.Value && Eff.Track; } catch { return false; } }   // v0.35.0: or 自动战斗
    }

    /// <summary>v0.34.0: a bullet is bound only to a target within this angle of its own direction (1-180).</summary>
    internal static float FovDeg
    {
        // v0.34.1: System.Math, not Mathf - the status HUD reads this on the RENDER thread (no IL2CPP calls there).
        get { return Eff.TrackFov; }   // v0.35.0: 180 under 自动战斗
    }

    /// <summary>v0.34.0: deg/s; 0 (or less) = no limit.</summary>
    internal static float TurnDegPerSec
    {
        get { try { return Math.Max(0f, Settings.TrackTurnDegPerSec.Value); } catch { return 0f; } }
    }

    private static float Range
    {
        get
        {
            try { return Settings.TrackMaxRange.Value > 0f ? Settings.TrackMaxRange.Value : Settings.AimMaxRange.Value; }
            catch { return 60f; }
        }
    }

    /// <summary>
    /// v0.34.0 — would a bullet fired NOW along <paramref name="fwd"/> be bound and carried to the target? Shared with
    /// the auto trigger's 联动开火: on, a fresh solution in range (and visible when required), inside FovDeg, and -
    /// with a turn limit - a turn the bullet can make before it arrives (needed angle ≤ limit × flight time; an
    /// unknown speed only counts with no limit).
    /// </summary>
    internal static bool Covers(AimSolution sol, Vector3 origin, Vector3 fwd, Vector3 aim, float now, out string why)
    {
        why = null;
        if (!On || !_patched) { why = "off"; return false; }
        if (ShotControl.BlockReason() is string blocked) { why = blocked; return false; }
        if (sol == null || !sol.Fresh(now)) { why = "no-target"; return false; }
        if (!ShotControl.Registered(sol)) { why = "target-changed"; return false; }
        float range = Range;
        if (!Ballistics.Finite(range) || !Ballistics.Finite(sol.Distance) || sol.Distance > range) { why = "range"; return false; }
        if (Eff.AimVisible && !sol.Visible) { why = "not-visible"; return false; }
        Vector3 to = aim - origin;
        if (!Ballistics.Finite(to) || !Ballistics.Finite(fwd) || to.sqrMagnitude < 0.0025f) { why = "degenerate"; return false; }
        float need = Vector3.Angle(fwd, to);
        if (!Ballistics.Finite(need) || !Ballistics.Finite(FovDeg) || need > FovDeg) { why = "fov"; return false; }
        float turn = TurnDegPerSec;
        if (turn <= 0f) return true;
        if (sol.Speed <= 0f) { why = "turn-limited-unknown-speed"; return false; }
        float flight = to.magnitude / sol.Speed;
        if (need > turn * flight * 0.8f) { why = "turn-limit"; return false; }
        return true;
    }

    /// <summary>v0.16.0/v0.34.0: bind the steering prefix log-free at load (metadata + patching only). Exact
    /// parameter types + HookGuard (the folded stubs must stay unpatched).</summary>
    public static void Patch()
    {
        try
        {
            var t = GameApi.T("RayCastCartoon");
            // RayCastCartoon.HitTargetCtrl(CSkillBase skill), RVA 0x1910E90 (unique, virtual slot 32; the base
            // CCartoonBase.HitTargetCtrl is the shared stub 0x71ED50 and is NOT what Resolve returns: DeclaredOnly).
            var m = HookGuard.Resolve(t, "HitTargetCtrl", "CSkillBase");
            if (m == null || HookGuard.Reject(m, "RayCastCartoon.HitTargetCtrl/1", "TRACK_PATCH") != null)
            {
                _patched = false;
            }
            else if (!HookGuard.Claim(m, "gra.assist.bullettrack"))
            {
                _patched = false;
                Plugin.Heartbeat("TRACK_PATCH", "0/1 RayCastCartoon.HitTargetCtrl/1 NOT bound - already patched by " +
                    (HookGuard.OwnerOf(m) ?? "?") + " (one detour per method)");
                return;
            }
            else
            {
                var harmony = new Harmony("gra.assist.bullettrack");
                var pre = new HarmonyMethod(typeof(BulletTracking).GetMethod(nameof(HitTargetCtrlPre),
                    BindingFlags.Static | BindingFlags.NonPublic));
                var end = new HarmonyMethod(typeof(BulletTracking).GetMethod(nameof(HitTargetCtrlEnd),
                    BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(m, prefix: pre, finalizer: end);
                _patched = true;
            }
            Plugin.Heartbeat("TRACK_PATCH", _patched
                ? "1/1 RayCastCartoon.HitTargetCtrl/1 (rva=" + HookGuard.RvaText(m) + ") -> prefix steers m_checkbulletattdir " +
                  "(0x150, the hit test) + m_showbulletattdir (0x168, the tracer), instant speed restored by finalizer"
                : "0/1 RayCastCartoon.HitTargetCtrl/1 NOT bound - 子弹追踪 / 子弹瞬击 inactive");
        }
        catch (Exception e)
        {
            _patched = false;
            Plugin.Heartbeat("TRACK_PATCH", "patch failed: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>The steering. Runs BEFORE HitTargetCtrl reads 0x150 (hit test) and UpdateRay reads 0x168 (tracer).</summary>
    private static void HitTargetCtrlPre(object skill, object __instance, ref InstantHit.SpeedChange __state)
    {
        __state = default;
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("track"); return; }   // v0.36.1: pass-through during our direct game call
        try
        {
            if (!_patched) return;
            bool on = On;
            bool instant = InstantHit.Active;
            bool predict = false;
            try { predict = Eff.Predict; } catch { }
            if (!on && !predict && !instant) return;
            using var timing = CombatPerf.Measure(CombatPerf.Area.Tracking);
            if (__instance is not global::SkillBolt.RayCastCartoon ray) return;
            if (ShotControl.BlockReason() is string blocked) { if (on) Skip(blocked); return; }
            if (!NoSpreadGate.IsLocal(skill, out _)) return;        // the ctrl path is ours; teammates are rejected

            if (_bindEpoch != Plugin.LevelEpoch) { _binds.Clear(); _bindEpoch = Plugin.LevelEpoch; }
            float now = Time.realtimeSinceStartup;
            IntPtr key = GameApi.Ptr(ray);
            if (key == IntPtr.Zero) return;

            // A NEW shot sits exactly on its check start: EnableCtrl -> CreateCheckBullet writes m_checkbulletnowpos =
            // start and CCartoonBase.m_checkStart (0xFC) = start; the first advance moves it off (evidence §2.3).
            // Cartoons are pooled, so the pointer alone cannot tell two shots apart.
            Vector3 pos = ray.m_checkbulletnowpos;
            Vector3 checkStart = ray.m_checkStart;
            bool atStart = (pos - checkStart).sqrMagnitude < 1e-8f;
            if (!atStart && !on && !predict) return;
            bool known = _binds.TryGetValue(key, out var b);
            // Prune can evict a completed instant binding while its piercing remainder is still
            // flying. In instant mode only a shot at the start may acquire a new tracking record.
            if (instant && !known && !atStart) return;
            // A pre-hit can leave the ray at its start. Never treat the next update of that same
            // CBullet as a second shot. A pooled cartoon's next Enable creates a different CBullet.
            bool freshRay = instant && pos.x == checkStart.x && pos.y == checkStart.y && pos.z == checkStart.z;
            IntPtr bullet = freshRay ? GameApi.Ptr(ray.m_bullet) : IntPtr.Zero;
            bool tried = known && bullet != IntPtr.Zero && b.InstantBullet == bullet;
            float speed = ray.m_speed;
            if (!known || (atStart && !tried))
            {
                b = new Bind { CheckStart = checkStart, Born = now };
                _newShots++;
                if (predict && BulletSpeed.Known(speed)) BulletSpeed.NoteLocalRay(skill, speed);   // R1: the live ray's own speed (v0.37.5: per weapon item)
                if (_binds.Count >= MaxBinds) Prune(now);
            }
            else if (!b.Done && now - b.Born > MaxLife) { b.Done = true; _expired++; }
            if (bullet != IntPtr.Zero && !tried)
            {
                b.InstantBullet = bullet;
                if (InstantHit.TryApply(ray, skill, bullet, pos, speed, now, ref __state))
                {
                    b.Done = true; // no lead, turn, or second bind for the remainder of this shot
                    _binds[key] = b;
                    return;
                }
            }
            if (!on || b.Done) { _binds[key] = b; return; }
            int ext = (int)ray.m_extCheck;
            if (ray.UsePreHit && ext != GO_EXT_CHECK_MULTI) { _binds[key] = b; return; }   // this frame registers the pre-hit

            Vector3 dir = ray.m_checkbulletattdir;
            if (dir.sqrMagnitude < 1e-6f) { Skip("no-dir"); _binds[key] = b; return; }
            dir.Normalize();

            var sol = Plugin.AimSolutionNow;
            if (!b.Has)
            {
                if (TryBind(ref b, sol, pos, dir, now, out var why)) { _bound++; PullEngine.NoteShot(sol); }   // v0.37.2: 琉璃屏障 tracker
                else { Skip(why); _binds[key] = b; return; }
            }
            else if (!TargetAlive(ref b, sol, now))
            {
                bool rebound = false;
                if (Settings.TrackRetarget.Value && sol != null && sol.Fresh(now) && sol.TargetId != b.TargetId)
                {
                    var nb = b;
                    nb.Has = false;
                    if (TryBind(ref nb, sol, pos, dir, now, out _)) { b = nb; rebound = true; _rebinds++; PullEngine.NoteShot(sol); }
                }
                if (!rebound) { b.Has = false; b.Done = true; _released++; _binds[key] = b; return; }
            }

            // the bound target's point now (the live solution when it is the same target, else the bind snapshot)
            Vector3 vel;
            Vector3 live = BoundPoint(ref b, sol, now, out vel, out bool velOk);
            Vector3 aim = live;
            if (predict && velOk && speed > 0f &&
                Ballistics.Intercept(live - pos, vel, speed, out float tHit) && tHit <= AimSolution.MaxFlight)
                aim = live + vel * tHit;

            float dt = Mathf.Min(Time.deltaTime, 0.05f);           // a hitch must not whip the bullet
            float turn = TurnDegPerSec;
            // m_extCheck 4 = the whole distance is checked in ONE frame (evidence §2.2): steer it fully or never.
            bool oneFrame = ext == GO_EXT_CHECK_ONEFRAME;
            float maxStep = turn <= 0f || oneFrame ? 180f : turn * dt;

            Vector3 want = aim - pos;
            if (want.sqrMagnitude < 1e-6f) { _binds[key] = b; return; }
            want.Normalize();
            float dev = Vector3.Angle(dir, want);
            Vector3 nd = dev <= maxStep ? want : Vector3.RotateTowards(dir, want, maxStep * Mathf.Deg2Rad, 0f);
            if (!Ballistics.Finite(nd)) { _binds[key] = b; return; }
            ray.m_checkbulletattdir = nd;

            // the tracer: steered from ITS position toward the same point (UpdateRay advances it along 0x168 unless
            // show_close_check makes it follow the check direction anyway)
            if (!ray.show_close_check)
            {
                Vector3 sp = ray.m_showbulletnowpos;
                Vector3 sd = ray.m_showbulletattdir;
                Vector3 sw = aim - sp;
                if (sd.sqrMagnitude > 1e-6f && sw.sqrMagnitude > 1e-6f)
                {
                    sd.Normalize(); sw.Normalize();
                    float sdev = Vector3.Angle(sd, sw);
                    Vector3 snd = sdev <= maxStep ? sw : Vector3.RotateTowards(sd, sw, maxStep * Mathf.Deg2Rad, 0f);
                    if (Ballistics.Finite(snd)) ray.m_showbulletattdir = snd;
                }
            }

            float step = oneFrame ? ray.m_distance : speed * dt;
            b.Path += step;
            float budget = ray.m_distance;
            if (oneFrame || (budget > 0f && b.Path > budget + 1f)) { b.Done = true; _expired++; }
            _binds[key] = b;

            _applies++;
            _rays++;
            if (now - _lastApplyLog >= 1f)
            {
                Plugin.Heartbeat("TRACK", "apply=" + _applies + " target=" + b.TargetId + " dev=" + dev.ToString("F1") +
                    " step=" + maxStep.ToString("F1") + "deg turn=" + (turn <= 0f ? "unlimited" : turn.ToString("F0") + "deg/s") +
                    " rays=" + _rays + " shots=" + _newShots + " bound=" + _bound + " rebind=" + _rebinds +
                    " released=" + _released + " expired=" + _expired + " speed=" + speed.ToString("F0") +
                    " ext=" + ext + " path=" + b.Path.ToString("F1") + "/" + budget.ToString("F0") + "m" +
                    " lead=" + (aim != live ? 1 : 0) + " hook=HitTargetCtrl");
                _rays = 0;
                _lastApplyLog = now;
            }
        }
        catch { }
    }

    // A void finalizer preserves the original return value and exceptions. Never gate restoration
    // on focus, settings, or HookGuard.InGameCall. Those can change inside the native invocation.
    private static void HitTargetCtrlEnd(object __instance, InstantHit.SpeedChange __state)
    {
        if (__state.Bullet != IntPtr.Zero && __instance is global::SkillBolt.RayCastCartoon ray)
            InstantHit.Restore(ray, __state);
    }

    // GO_ENUM.EXT_CHECK values seen in HitTargetCtrl's branches (evidence §2.2/§7.3): 2 = multi-ray with barriers
    // (the pre-hit is ignored there), 4 = the whole distance in one frame.
    private const int GO_EXT_CHECK_MULTI = 2;
    private const int GO_EXT_CHECK_ONEFRAME = 4;

    /// <summary>Bind <paramref name="b"/> to the solution's target when it is in range, visible (when required)
    /// and within FovDeg of the bullet's current heading.</summary>
    private static bool TryBind(ref Bind b, AimSolution sol, Vector3 pos, Vector3 dir, float now, out string why)
    {
        // constant reasons only: this runs every frame for every unbound bullet of ours (no per-frame formatting)
        why = null;
        if (sol == null || !sol.Fresh(now)) { why = "no-target"; return false; }
        if (!ShotControl.Registered(sol)) { why = "target-changed"; return false; }
        float range = Range;
        if (!Ballistics.Finite(range) || !Ballistics.Finite(sol.Distance) || sol.Distance > range) { why = "range"; return false; }
        if (Eff.AimVisible && !sol.Visible) { why = "not-visible"; return false; }
        Vector3 live = sol.Live(now);
        Vector3 to = live - pos;
        if (!Ballistics.Finite(to) || !Ballistics.Finite(dir) || to.sqrMagnitude < 1e-4f) { why = "degenerate"; return false; }
        float ang = Vector3.Angle(dir, to);
        if (!Ballistics.Finite(ang) || !Ballistics.Finite(FovDeg) || ang > FovDeg) { why = "fov"; return false; }
        b.Has = true;
        b.TargetId = sol.TargetId;
        b.ObjPtr = sol.ObjPtr;
        b.Obj = sol.Obj;
        b.Objective = sol.Objective;
        b.Anchor = sol.Anchor;
        b.Point = live;
        b.Vel = sol.Velocity;
        b.VelOk = sol.VelocityOk;
        b.SampleTime = now;
        b.Epoch = sol.Epoch;
        return true;
    }

    /// <summary>A bound target must still be registered, unchanged and alive, including between
    /// the last solution refresh and a projectile update. v0.37.6: a hidden model (IsHide - stealth /
    /// smoke) no longer unbinds it; the monster is still hittable (hidden-monster-evidence.md).</summary>
    private static bool TargetAlive(ref Bind b, AimSolution sol, float now)
    {
        if (b.Epoch != Plugin.LevelEpoch) return false;
        if (b.Objective != ZhuLongTargets.Kind.None && (!Eff.Auto || sol == null ||
            !sol.Fresh(now) || sol.TargetId != b.TargetId || sol.ObjPtr != b.ObjPtr)) return false;
        if (sol != null && sol.Fresh(now) && sol.TargetId == b.TargetId && sol.ObjPtr != b.ObjPtr) return false;
        try
        {
            if (b.ObjPtr == IntPtr.Zero || GameApi.Ptr(global::NewPlayerManager.GetPlayer(b.TargetId)) != b.ObjPtr)
                return false;
            var o = b.Obj;
            if (o == null || !GameApi.Alive(o) || GameApi.Ptr(o) != b.ObjPtr || o.ObjectID != b.TargetId) return false;
            var p = o.playerProp;
            if (p != null && p.Dead != 0) return false;
            return b.Anchor.TryEval(out _);
        }
        catch { return false; }
    }

    private static Vector3 BoundPoint(ref Bind b, AimSolution sol, float now, out Vector3 vel, out bool velOk)
    {
        if (sol != null && sol.Fresh(now) && sol.TargetId == b.TargetId && sol.ObjPtr == b.ObjPtr)
        {
            vel = sol.Velocity;
            velOk = sol.VelocityOk;
            var p = sol.Live(now);
            b.Point = p; b.Vel = vel; b.VelOk = velOk; b.SampleTime = now;
            return p;
        }
        vel = b.Vel;
        velOk = b.VelOk;
        if (b.Anchor.TryEval(out var lp)) { b.Point = lp; b.SampleTime = now; return lp; }
        float dt = Mathf.Clamp(now - b.SampleTime, 0f, 0.5f);
        return velOk ? b.Point + b.Vel * dt : b.Point;
    }

    /// <summary>Drop the entries of finished / old shots (the map is bounded; cartoons are pooled and reused).</summary>
    private static void Prune(float now)
    {
        try
        {
            _evict.Clear();
            foreach (var kv in _binds)
                if (kv.Value.Done || now - kv.Value.Born > MaxLife) _evict.Add(kv.Key);
            for (int i = 0; i < _evict.Count; i++) _binds.Remove(_evict[i]);
            if (_binds.Count >= MaxBinds) _binds.Clear();
        }
        catch { _binds.Clear(); }
    }

    // ---- v0.34.1: live counters for the 子弹 page (read on the main thread by Plugin.ImGuiTick, 4 Hz) -----------------
    internal static int Applies => _applies;
    internal static int NewShots => _newShots;
    internal static int Bound => _bound;
    internal static int Rebinds => _rebinds;
    internal static int Released => _released;
    internal static int Expired => _expired;
    internal static string LastSkip => _lastSkip ?? "-";
    private static string _lastSkip;

    private static void Skip(string reason)
    {
        try
        {
            _skips++;
            _lastSkip = reason;
            float now = Time.realtimeSinceStartup;
            if (now - _lastSkipLog < 5f) return;
            _lastSkipLog = now;
            Plugin.Heartbeat("TRACK", "skip reason=" + reason + " n=" + _skips);
        }
        catch { }
    }
}

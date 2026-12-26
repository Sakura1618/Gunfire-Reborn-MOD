using System;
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
/// v0.15.0 (Batch 4, step 3) — 静默自瞄 (silent aim).
///
/// The hook is the one the evidence doc ranked #1 and the DIR_PROBE then confirmed live:
/// <c>CArgBase.GetScreenRayEndPos(CSkillBase skill, CCartoonBase cartoon, Ray cr, float dis, bool ignore,
/// bool checkFirst)</c>, RVA <c>0x12EB3B0</c> (build 27663057), unique address (shared_by=1), exactly **3** direct callers
/// (`GetAimTargetPosition`, `GetSceneCenterPosition`, `CrtArgSightFakerAnglePos`) — and the user's own session
/// showed it firing **278** times with `cartoon=CCartoonBase` for weapons 1105/1020/1402. It returns the world
/// point the shot is aimed at, so rewriting ONLY that return value redirects the bullet **without touching the
/// camera** and **without any desync**: the same value flows into `RayCastCartoon.EnableCtrl.end` and then into
/// `m_checkbulletattdir` (the hit direction), so the visual and the hit stay together
/// (see docs/evidence/bullet-direction-evidence.md §1-§4).
///
/// Discipline (v0.34.0 redefinition — docs/evidence/silent-tracking-evidence.md):
///  * **no camera write of any kind** — this hook replaces a Vector3 return value and clears the cartoon's
///    pre-hit flag of a redirected shot;
///  * **all or nothing**: a shot whose target lies within <c>Aim/SilentAimMaxDeg</c> of the crosshair is sent
///    exactly to the target; any other shot is left untouched (no partial rotation, which only ever missed);
///  * the point is the SHARED <see cref="AimSolution"/>'s live anchor (+ the intercept when Aim/PredictLead is
///    on) — the same solution the pull, the trigger and 子弹追踪 use; selection runs whenever 静默自瞄 is on
///    (Aim/SilentNeedBind restores "only while the aim bind is held");
///  * gated on a fresh solution + Aim/MaxRange + (Aim/RequireVisibleRay) visibility + the local-caster rule;
///  * fully inert when disabled: the postfix returns immediately.
/// </summary>
internal static class SilentAim
{
    private static bool _patched;
    internal static bool Patched => _patched;
    private static bool _centerRay;          // v0.22.0: the center-ray prefix is bound on the same detour
    private static bool _checkBullet;        // v0.22.0: the CreateCheckBullet fallback is bound instead
    private static int _applies, _skips;
    private static int _spreadApplies, _spreadSkips;
    private static float _lastApplyLog, _lastSkipLog, _lastSpreadLog, _lastSpreadSkipLog;

    internal static bool On
    {
        get { try { return Settings.Enabled.Value && Eff.Silent; } catch { return false; } }   // v0.35.0: or 自动战斗
    }

    /// <summary>v0.15.0: bind the postfix log-free at load (metadata + patching only).
    /// v0.18.1: exact parameter types (never the count) + HookGuard (the folded stubs must stay unpatched).</summary>
    public static void Patch()
    {
        try
        {
            var t = GameApi.T("CArgBase");
            // CArgBase.GetScreenRayEndPos(CSkillBase, CCartoonBase, Ray, float, bool, bool), RVA 0x12EB3B0 (unique).
            var m = HookGuard.Resolve(t, "GetScreenRayEndPos", "CSkillBase,CCartoonBase,Ray,Single,Boolean,Boolean");
            if (m == null || HookGuard.Reject(m, "CArgBase.GetScreenRayEndPos/6", "SILENT_AIM_PATCH") != null)
            {
                _patched = false;
            }
            else if (!HookGuard.Claim(m, "gra.assist.silentaim"))
            {
                _patched = false;
                Plugin.Heartbeat("SILENT_AIM_PATCH", "0/1 CArgBase.GetScreenRayEndPos/6 NOT bound - already patched by " +
                    (HookGuard.OwnerOf(m) ?? "?") + " (one detour per method)");
            }
            else
            {
                var harmony = new Harmony("gra.assist.silentaim");
                var post = new HarmonyMethod(typeof(SilentAim).GetMethod(nameof(RayEndPost),
                    BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(m, postfix: post);
                _patched = true;

                // v0.22.0 (NoSpread completion): the center-ray prefix rides the SAME detour - no second
                // HookGuard.Claim and no second reverse thunk. It only rewrites the `cr` argument while
                // Aim/NoSpread is ON, so it is inert otherwise.
                try
                {
                    var pre = new HarmonyMethod(typeof(SilentAim).GetMethod(nameof(CenterRayPrefix),
                        BindingFlags.Static | BindingFlags.NonPublic));
                    harmony.Patch(m, prefix: pre);
                    _centerRay = true;
                }
                catch (Exception pe)
                {
                    _centerRay = false;
                    Plugin.Heartbeat("SPREAD_AIM_PATCH", "0/1 CArgBase.GetScreenRayEndPos/6 prefix failed: " +
                        pe.GetType().Name + ": " + pe.Message);
                }
            }
        }
        catch (Exception e)
        {
            _patched = false;
            _centerRay = false;
            Plugin.Heartbeat("SILENT_AIM_PATCH", "patch failed: " + e.GetType().Name + ": " + e.Message);
        }

        if (!_centerRay) TryBindCheckBulletFallback();

        Plugin.Heartbeat("SILENT_AIM_PATCH", _patched
            ? "1/1 CArgBase.GetScreenRayEndPos/6 (RVA 0x12EB3B0) -> postfix rewrites the returned aim point while enabled"
            : "0/1 CArgBase.GetScreenRayEndPos/6 (RVA 0x12EB3B0) NOT bound - 静默自瞄 is inert");
        Plugin.Heartbeat("SPREAD_AIM_PATCH", _centerRay
            ? "1/1 CArgBase.GetScreenRayEndPos/6 (RVA 0x12EB3B0) -> center-ray prefix (shared with gra.assist.silentaim)"
            : _checkBullet
                ? "1/1 fallback RayCastCartoon.CreateCheckBullet/2 (RVA 0x190FD10) -> center-ray prefix (owner gra.assist.nospread)"
                : "0/1 no NoSpread route bound - 无扩散 keeps the legacy GetSpreadAccuracy/VectorShiftForAttDir patches only");
    }

    /// <summary>
    /// v0.22.0: the NoSpread center ray. `cr` is the ray GetAimTargetPosition built from the random screen
    /// offset; replacing it with the exact screen-center ray (plus `skill.BaseOffPos`, the same convention all
    /// three callers use) makes the shot a single point while keeping GetScreenRayEndPos's own raycast/clipping.
    /// Gated on General/Enabled + Aim/NoSpread + the local main-weapon gate. Config gate only - nothing to revert.
    /// </summary>
    private static void CenterRayPrefix(object skill, ref Ray cr)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("center-ray"); return; }   // v0.36.1: pass-through during our direct game call
        using var timing = CombatPerf.Measure(CombatPerf.Area.CenterRay);
        try
        {
            if (!Settings.Enabled.Value || !Eff.NoSpread) return;
            if (!ShotControl.Allowed()) return;
            if (!NoSpreadGate.IsLocalMainWeapon(skill, out int wid, out int sub, out int attId, out bool ctrl, out string why))
            {
                SpreadSkip(why);
                return;
            }
            var cam = CameraManager.MainCameraCom;
            if (cam == null) { SpreadSkip("no-camera"); return; }
            // v0.33.0 (perf): typed calls (Game.UnityHelper.GetRayByScreenPos api-27663057:1087, CSkillBase.BaseOffPos 0x24).
            Ray center = global::Game.UnityHelper.GetRayByScreenPos(cam, 0f, 0f);
            if (skill is global::SkillBolt.CSkillBase sk) center.origin += sk.BaseOffPos;
            cr = center;
            _spreadApplies++;
            float now = Time.realtimeSinceStartup;
            if (now - _lastSpreadLog >= 2f)
            {
                _lastSpreadLog = now;
                Plugin.Heartbeat("SPREAD_AIM", "apply=" + _spreadApplies + " weapon=" + wid + " sub=" + sub +
                    " isCtrl=" + (ctrl ? 1 : 0) + " attID=" + attId + " -> center");
            }
        }
        catch (Exception e) { SpreadErr(e); }
    }

    /// <summary>
    /// v0.22.0 fallback (evidence §6.2): center the `end` argument of RayCastCartoon.CreateCheckBullet. Only the
    /// check ray is centered; the show/server fields may stay spread, which is why this is a fallback only.
    /// </summary>
    private static void CheckBulletPre(object __instance, ref Vector3 end)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("check-bullet"); return; }   // v0.36.1: pass-through during our direct game call
        using var timing = CombatPerf.Measure(CombatPerf.Area.CenterRay);
        try
        {
            if (!Settings.Enabled.Value || !Eff.NoSpread) return;
            if (!ShotControl.Allowed()) return;
            var skill = GameApi.GetInst(__instance, "SkillObj");
            if (!NoSpreadGate.IsLocalMainWeapon(skill, out int wid, out int sub, out int attId, out bool ctrl, out string why))
            {
                SpreadSkip(why);
                return;
            }
            var cam = CameraManager.MainCameraCom;
            if (cam == null) { SpreadSkip("no-camera"); return; }
            // v0.33.0 (perf): typed calls (Game.UnityHelper.GetRayByScreenPos api-27663057:1087, CSkillBase.BaseOffPos 0x24).
            Ray center = global::Game.UnityHelper.GetRayByScreenPos(cam, 0f, 0f);
            if (skill is global::SkillBolt.CSkillBase sk) center.origin += sk.BaseOffPos;
            end = center.origin + center.direction * Vector3.Distance(center.origin, end);
            _spreadApplies++;
            float now = Time.realtimeSinceStartup;
            if (now - _lastSpreadLog >= 2f)
            {
                _lastSpreadLog = now;
                Plugin.Heartbeat("SPREAD_AIM", "apply=" + _spreadApplies + " weapon=" + wid + " sub=" + sub +
                    " isCtrl=" + (ctrl ? 1 : 0) + " attID=" + attId + " -> center (CreateCheckBullet)");
            }
        }
        catch (Exception e) { SpreadErr(e); }
    }

    private static void TryBindCheckBulletFallback()
    {
        try
        {
            var mc = HookGuard.Resolve(GameApi.T("RayCastCartoon"), "CreateCheckBullet", "Vector3,Vector3");
            if (mc == null || HookGuard.Reject(mc, "RayCastCartoon.CreateCheckBullet/2", "SPREAD_AIM_PATCH") != null ||
                !HookGuard.Claim(mc, "gra.assist.nospread"))
            {
                _checkBullet = false;
                return;
            }
            var h = new Harmony("gra.assist.nospread.checkbullet");
            var pre = new HarmonyMethod(typeof(SilentAim).GetMethod(nameof(CheckBulletPre),
                BindingFlags.Static | BindingFlags.NonPublic));
            h.Patch(mc, prefix: pre);
            _checkBullet = true;
        }
        catch (Exception e)
        {
            _checkBullet = false;
            Plugin.Heartbeat("SPREAD_AIM_PATCH", "0/1 fallback failed: " + e.GetType().Name + ": " + e.Message);
        }
    }

    private static void SpreadSkip(string reason)
    {
        try
        {
            _spreadSkips++;
            float now = Time.realtimeSinceStartup;
            if (now - _lastSpreadSkipLog < 5f) return;
            _lastSpreadSkipLog = now;
            Plugin.Heartbeat("SPREAD_AIM", "skip reason=" + reason + " n=" + _spreadSkips);
        }
        catch { }
    }

    private static void SpreadErr(Exception e)
    {
        try { Plugin.HeartbeatThrottled("SPREAD_AIM_ERR", e.GetType().Name + ": " + e.Message, 5.0); } catch { }
    }

    // ---- v0.34.0: 静默自瞄, redefined (docs/evidence/silent-tracking-evidence.md §0.5, §2.4, §3) ------------------
    //
    // A shot is either redirected ONTO the target or left alone. The v0.15.0-v0.33.x postfix rotated the crosshair
    // ray toward the target by at most SilentAimMaxDeg and kept the crosshair hit's DISTANCE - a partial rotation
    // misses by construction, and a short crosshair hit (a wall 3 m ahead) put the end point 3 m along the new ray.
    // Now `__result` becomes the solution's point itself (live anchor, + the intercept when Aim/PredictLead is on),
    // so CreateCheckBullet's `normalize(end - start)` points at the target from wherever the cartoon's start is,
    // and the cartoon's pre-hit (set by this very method for a crosshair hit nearer than the muzzle) is cleared.
    private static int _preHitCleared, _keptSpread;
    private static readonly System.Collections.Generic.HashSet<IntPtr> _cartoonKlass = new();
    private const int CartoonTypeMax = 40;
    private const float MaxSpreadKeepDeg = 20f;

    /// <summary>v0.34.0: the angle (deg) inside which a shot is redirected (Aim/SilentAimMaxDeg, 0.1-180).</summary>
    internal static float FovDeg
    {
        // v0.34.1: System.Math, not Mathf - the status HUD reads this on the RENDER thread (no IL2CPP calls there).
        get { return Eff.SilentFov; }   // v0.35.0: 180 under 自动战斗
    }

    /// <summary>v0.34.0: is 静默自瞄 armed this tick? With Aim/SilentNeedBind it also needs the aim bind held.</summary>
    internal static bool Armed(bool aimBindHeld)
    {
        try { return On && (!Eff.SilentNeedBind || aimBindHeld); } catch { return false; }
    }

    /// <summary>
    /// v0.34.0 — the ONE eligibility rule, shared by this hook and the auto trigger's 联动开火 (so the trigger never
    /// fires on a shot this hook would not redirect): armed, a fresh solution, the target inside FovDeg of the
    /// crosshair (measured to the point the shot will actually be sent to), inside Aim/MaxRange, and visible when
    /// Aim/RequireVisibleRay is on.
    /// </summary>
    internal static bool Covers(AimSolution sol, Vector3 origin, Vector3 crosshairFwd, Vector3 aim, float now, out string why)
    {
        why = null;
        if (!_patched) { why = "unbound"; return false; }
        if (!On) { why = "off"; return false; }
        if (ShotControl.BlockReason() is string blocked) { why = blocked; return false; }
        if (!Armed(Plugin.AimBindHeld)) { why = "need-bind"; return false; }
        // constant reasons only: the trigger calls this every tick while armed (no per-frame formatting)
        if (sol == null || !sol.Fresh(now)) { why = "no-target"; return false; }
        float range = Settings.AimMaxRange.Value;
        if (!ShotControl.Registered(sol)) { why = "target-changed"; return false; }
        if (!Ballistics.Finite(range) || !Ballistics.Finite(sol.Distance) || sol.Distance > range) { why = "range"; return false; }
        if (Eff.AimVisible && !sol.Visible) { why = "not-visible"; return false; }
        Vector3 to = aim - origin;
        if (!Ballistics.Finite(to) || !Ballistics.Finite(crosshairFwd) || to.sqrMagnitude < 0.0025f) { why = "degenerate-target"; return false; }
        float dev = crosshairFwd.sqrMagnitude > 1e-8f ? Vector3.Angle(crosshairFwd, to) : 0f;
        if (!Ballistics.Finite(dev) || !Ballistics.Finite(FovDeg) || dev > FovDeg) { why = "fov"; return false; }
        return true;
    }

    /// <summary>
    /// The one write. `cr` is the ray the game is casting (the crosshair ray, or the spread ray of
    /// GetAimTargetPosition, or a fan ray of CrtArgSightFakerAnglePos; 无扩散's prefix has already centred it when
    /// on); `__result` is the world point the shot will be sent to. When the shared solution covers the shot,
    /// `__result` becomes the target's (predicted) point, with the ray's own deviation from the crosshair (the
    /// game's spread / fan angle, 0 with 无扩散) re-applied around the ray origin so a shotgun keeps its pattern ON
    /// the target. Nothing else is written except clearing the cartoon's pre-hit flag (CCartoonBase.UsePreHit
    /// 0xF8) on a redirected shot.
    /// </summary>
    private static void RayEndPost(object skill, object cartoon, Ray cr, bool checkFirst, ref Vector3 __result)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("silent"); return; }   // v0.36.1: pass-through during our direct game call
        using var timing = CombatPerf.Measure(CombatPerf.Area.Silent);
        try
        {
            if (!_patched) return;
            bool on = On;
            // The existing census also identifies unsupported families when only tracking or instant hit is on.
            // v0.37.2: the 琉璃屏障 one-shot tracker (PullEngine.GlassGate) also needs to see our shots.
            bool watch = PullEngine.GlassWatchOn;
            bool instant = InstantHit.Active;
            bool census = on || BulletTracking.On || instant;
            if (!census && !watch) return;
            if (ShotControl.BlockReason() is string blocked) { if (on) Skip(blocked); return; }
            // v0.32.0 (review #6): only OUR shots are redirected (the same local-caster rule as 子弹追踪 / 无扩散).
            if (!NoSpreadGate.IsLocal(skill, out var whyLocal)) { if (on) Skip(whyLocal); return; }
            if (census) CartoonCensus(cartoon);
            // Preserve the game's near-muzzle contact for HitTargetCtrl. Clearing it here would
            // make a blocked shot look like a fresh, unobstructed round to the instant-hit prefix.
            if (instant && InstantHit.HasContact(skill, cartoon)) return;
            if (instant && InstantHit.TryPointShot(skill, cartoon, cr, ref __result)) return;
            if (!on) { if (watch) PullEngine.NoteShotAlong(cr.origin, cr.direction); return; }
            var sol = Plugin.AimSolutionNow;
            float now = Time.realtimeSinceStartup;
            if (sol == null || !sol.Fresh(now)) { Skip("no-target"); return; }

            Vector3 origin = cr.origin;
            Vector3 rayDir = cr.direction;
            if (rayDir.sqrMagnitude < 1e-8f) { Skip("degenerate-ray"); return; }
            rayDir.Normalize();
            Vector3 fwd = CrosshairForward(rayDir);

            // v0.37.5 (獒乌 精英双持): a shot of ANOTHER weapon than the current one (the off-hand gun) leads with its own
            // bullet speed; 0 = the solution's (current weapon) speed, i.e. exactly the v0.37.4 behaviour.
            float shotSpeed = ShotSpeed(skill, out int shotItem, out string shotRoute);
            Vector3 aim = sol.AimFrom(origin, now, shotSpeed, out var lead);
            if (DualWield.Active) DualWield.NoteShot(shotItem, BulletSpeed.MainItem, lead.Speed, shotRoute);
            if (!Covers(sol, origin, fwd, aim, now, out var why)) { Skip(why); if (watch) PullEngine.NoteShotAlong(origin, rayDir); return; }

            Vector3 want = aim - origin;
            float spread = Vector3.Angle(fwd, rayDir);
            Vector3 end = aim;
            // In third person GetSceneCenterPosition may cast from TpsCameraCom while `fwd` is the main camera's, so
            // the "deviation" would be the camera difference, not the spread: send the shot to the point exactly.
            bool tps = false;
            try { tps = Extra.TpsActive; } catch { }
            if (!tps && spread > 0.01f && spread <= MaxSpreadKeepDeg)
            {
                end = origin + Quaternion.FromToRotation(fwd, rayDir) * want;
                _keptSpread++;
            }
            if (!Ballistics.Finite(end)) { Skip("nan"); return; }
            float dev = Vector3.Angle(fwd, want);
            __result = end;
            if (watch) PullEngine.NoteShot(sol);   // v0.37.2: this shot was sent to the target

            bool preHit = false;
            if (cartoon is global::SkillBolt.CCartoonBase cb)
            {
                try { if (cb.UsePreHit) { cb.UsePreHit = false; preHit = true; _preHitCleared++; } } catch { }
            }

            _applies++;
            if (now - _lastApplyLog >= 1f)
            {
                _lastApplyLog = now;
                Plugin.Heartbeat("SILENT_AIM", "apply=" + _applies + " target=" + sol.TargetId + " gen=" + sol.Generation +
                    " part=" + sol.Part + " dev=" + dev.ToString("F1") + " fov=" + FovDeg.ToString("F1") +
                    " spread=" + spread.ToString("F2") + " keptSpread=" + _keptSpread +
                    " lead=" + (lead.Route ?? "-") + " t=" + (lead.T * 1000f).ToString("F0") + "ms leadDeg=" +
                    lead.Deg.ToString("F2") + " dist=" + sol.Distance.ToString("F1") + "m preHitCleared=" +
                    (preHit ? 1 : 0) + "/" + _preHitCleared + " checkFirst=" + (checkFirst ? 1 : 0) +
                    " shot=" + (shotSpeed > 0f ? shotItem + ":" + shotRoute + ":" + shotSpeed.ToString("F0") : "main") +
                    " hook=GetScreenRayEndPos");
            }
        }
        catch { }
    }

    /// <summary>
    /// v0.37.5 — the bullet speed of THIS shot's weapon when it is not the current weapon (the off-hand gun of a dual
    /// wield: its cast carries <c>DeputyWeaponID</c>, docs/evidence/dual-wield-evidence.md D14/D15); 0 otherwise, or when
    /// that weapon's speed is unknown - <see cref="AimSolution.AimFrom"/> then uses the solution's speed as before.
    /// </summary>
    private static float ShotSpeed(object skill, out int item, out string route)
    {
        route = "sol";
        item = BulletSpeed.ItemOf(skill);
        int main = BulletSpeed.MainItem;
        if (item <= 0 || main <= 0 || item == main) return 0f;
        return BulletSpeed.ForItem(item, out route);
    }

    /// <summary>v0.34.0: the crosshair direction the ray deviates from - the main camera's forward (the shot camera
    /// of GetSceneCenterPosition / GetAimTargetPosition in first person), else the ray itself.</summary>
    private static Vector3 CrosshairForward(Vector3 rayDir)
    {
        try
        {
            var t = PullEngine.CameraTransform();
            if (t != null) return t.forward;
        }
        catch { }
        return rayDir;
    }

    /// <summary>
    /// v0.34.0 (evidence §7.2) — LOG ONLY: the IL2CPP class of every distinct cartoon that carries one of OUR shots
    /// through this hook, one line per class, at most <see cref="CartoonTypeMax"/> classes per session. Tells the
    /// next pass which bullet families 子弹追踪 (RayCastCartoon only) does not cover yet.
    /// </summary>
    private static void CartoonCensus(object cartoon)
    {
        try
        {
            if (_cartoonKlass.Count >= CartoonTypeMax) return;
            IntPtr p = GameApi.Ptr(cartoon);
            if (p == IntPtr.Zero) return;
            IntPtr k = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(p);
            if (k == IntPtr.Zero || !_cartoonKlass.Add(k)) return;
            string name = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name(k));
            _cartoonNames.Add(name ?? "?");
            Plugin.Heartbeat("SHOT_CARTOON", "type=" + (name ?? "?") + " types=" + _cartoonKlass.Count + "/" + CartoonTypeMax +
                " tracked=" + (name == "RayCastCartoon" ? 1 : 0));
        }
        catch { }
    }

    // ---- v0.34.1: live counters for the 子弹 page (read on the main thread by Plugin.ImGuiTick, 4 Hz) -----------------
    internal static int Applies => _applies;
    internal static int Skips => _skips;
    internal static string LastSkip => _lastSkip ?? "-";
    private static string _lastSkip;
    private static readonly System.Collections.Generic.List<string> _cartoonNames = new();

    /// <summary>v0.34.1: the bullet families seen so far, "RayCastCartoon(追踪) TraceCartoon(未覆盖)" (main thread).</summary>
    internal static string ShotTypes()
    {
        if (_cartoonNames.Count == 0) return "-";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _cartoonNames.Count; i++)
        {
            if (i > 0) sb.Append("  ");
            string n = _cartoonNames[i];
            sb.Append(n).Append(n == "RayCastCartoon" ? "(追踪)" : "(未覆盖)");
        }
        return sb.ToString();
    }

    private static void Skip(string reason)
    {
        try
        {
            _skips++;
            _lastSkip = reason;
            float now = Time.realtimeSinceStartup;
            if (now - _lastSkipLog < 5f) return;
            _lastSkipLog = now;
            Plugin.Heartbeat("SILENT_AIM", "skip reason=" + reason + " n=" + _skips);
        }
        catch { }
    }
}

/// <summary>
/// v0.22.0 — the NoSpread gate of docs/evidence/pistol-accuracy-evidence.md §5.3. It accepts only a skill cast by the
/// LOCAL player with a RANGED MAIN WEAPON (melee / thrower / skills / enemies / teammates are rejected):
/// <list type="bullet">
/// <item><c>CSkillBase.IsCtrl</c> (0x20) is true for the hero's own casts; otherwise <c>AttID</c> (0x68) must
/// equal <c>HeroEquipWeapon.HeroObj.ObjectID</c>;</item>
/// <item><c>IsTeamer</c> (0x22) rejects a teammate's cast;</item>
/// <item><c>Weapon</c> (0xB0) is an ITEM ID - <c>ItemManager.GetItemByID</c> (RVA 0x11B8160) resolves it, and
/// <c>ItemMainType</c> (0x20) must be a main weapon or the current Foundry, with <c>ItemSubType</c> (0x24)
/// <c>SUB_TYPE_CLOSEWEAPON = 69640</c> (fists) excluded.</item>
/// </list>
/// Pure read; every access is guarded and a failed read returns false (inert).
/// </summary>
internal static class NoSpreadGate
{
    private const int MAIN_TYPE_MAINWEAPON = 69632;
    private const int FundamentalWeapon = 98304, Foundry = 1202; // 27663057: instant-hit-0522-evidence.md
    private const int SUB_TYPE_CLOSEWEAPON = 69640;

    // v0.33.0 (perf): typed interop access (dump-25979701, unchanged in dump-26318253: SkillBolt.CSkillBase IsCtrl 0x20 / IsTeamer 0x22 /
    // AttID 0x68 / Weapon 0xB0, HeroEquipWeapon.HeroObj, Item.ItemManager.GetItemByID, ItemObject.ItemMainType 0x20 /
    // ItemSubType 0x24). These gates run per shot (and per tracked ray per frame); they used to be 5-8 reflection
    // reads each.

    public static bool IsLocalMainWeapon(object skill) =>
        IsLocalMainWeapon(skill, out _, out _, out _, out _, out _);

    /// <summary>
    /// v0.32.0 (review #6): the LOCAL-caster half of the gate only (no weapon-type test) - `IsCtrl`, else
    /// `AttID == HeroEquipWeapon.HeroObj.ObjectID`, and never a teammate's cast. Used by the legacy no-spread
    /// patches (CArgBase.GetSpreadAccuracy / VectorShiftForAttDir, 141 call sites), by 静默自瞄 and by 子弹追踪.
    /// Fail-closed: a null skill or a failed read answers false, so the caller leaves the game's own value untouched.
    /// </summary>
    public static bool IsLocal(object skill, out string why) => IsLocal(skill, out why, out _, out _);

    public static bool IsLocal(object skill, out string why, out bool ctrl, out int attId)
    {
        why = null; ctrl = false; attId = 0;
        try
        {
            if (skill is not global::SkillBolt.CSkillBase s) { why = skill == null ? "null-skill" : "not-skill"; return false; }
            ctrl = s.IsCtrl;
            attId = s.AttID;
            if (!ctrl)
            {
                var hero = global::HeroEquipWeapon.HeroObj;
                if (hero == null) { why = "not-local"; return false; }
                int heroId = hero.ObjectID;
                if (heroId == 0 || attId != heroId) { why = "not-local"; return false; }
            }
            if (s.IsTeamer) { why = "teamer"; return false; }
            return true;
        }
        catch { why = "err"; return false; }
    }

    public static bool IsLocalMainWeapon(object skill, out int wid, out int sub, out int attId, out bool ctrl,
        out string why) => TryRangedWeapon(skill, out wid, out _, out sub, out attId, out ctrl, out why);

    internal static bool TryRangedWeapon(object skill, out int wid, out int sid, out int sub, out int attId,
        out bool ctrl, out string why, int instantNode = -1)
    {
        wid = sid = sub = 0;
        if (!IsLocal(skill, out why, out ctrl, out attId)) return false;
        try
        {
            var s = (global::SkillBolt.CSkillBase)skill;
            wid = s.Weapon;
            if (wid == 0) { why = "not-mainweapon"; return false; }
            var item = global::Item.ItemManager.GetItemByID(wid);
            if (item == null) { why = "no-item"; return false; }
            int main = (int)item.ItemMainType;
            sub = (int)item.ItemSubType;
            sid = item.SID;
            if (main == FundamentalWeapon)
            {
                if (!ctrl || sid != Foundry || item.ItemID != wid || BulletSpeed.MainItem != wid)
                { why = "not-current-foundry"; return false; }
            }
            else if (main != MAIN_TYPE_MAINWEAPON) { why = "not-mainweapon"; return false; }
            if (sub == SUB_TYPE_CLOSEWEAPON)
            {
                // Only checked ranged nodes emitted by a blade. No melee swing, ammo,
                // spread or normal aim path passes an instant projectile slot.
                if (instantNode < 0 || sid is not (1601 or 1602 or 1603 or 1608) ||
                    InstantRoutes.Resolve(sid, s.SkillID, instantNode) is not (InstantPath.Physical or InstantPath.Trace))
                { why = "melee"; return false; }
            }
            return true;
        }
        catch { why = "err"; return false; }
    }
}

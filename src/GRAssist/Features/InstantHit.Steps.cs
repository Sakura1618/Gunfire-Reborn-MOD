using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Base = SkillBolt.CCartoonBase;
using ShieldRay = SkillBolt.CheckTeammateRaycastCartoon;
using Spiral = SkillBolt.SpiralRayCartoon;
using Ice = SkillBolt.RaycastTimerCartoon;
using Orb = SkillBolt.SkillSummonCartoon;
using Arc = SkillBolt.ThrowLogicCartoon;
using Dart = SkillBolt.DartLogicCartoon;

namespace GRAssist;

// These control loops have separate projectile state and collision rules. Only the
// outgoing direction and the travel for ONE native tick are shared. See instant-catalog-053-evidence.
internal static partial class InstantHit
{
    private static int _stepHooks;

    // The endpoint hook is declared with a base-class parameter. Depending on object-pool
    // history its managed wrapper can be less specific than the actual IL2CPP instance.
    internal static bool HasContact(object skill, object cartoon)
    {
        if (cartoon is not global::SkillBolt.CCartoonBase b) return false;
        if (b.UsePreHit) return true;
        switch (b)
        {
            case global::SkillBolt.TraceCartoon t: return t.UsePreHit;
            case global::SkillBolt.ThrowByPowerCartoon t: return t.UsePreHit;
            case global::SkillBolt.HoverTraceCartoon t: return t.UsePreHit;
            case global::SkillBolt.CheckTeammateRaycastCartoon t: return t.UsePreHit;
            case global::SkillBolt.SpiralRayCartoon t: return t.UsePreHit;
            case global::SkillBolt.LiquidThrowCartoon t: return t.UsePreHit || t.isWallPreHit;
            case global::SkillBolt.CastingRayCartoon t: return t.UsePreHit || t.UsePreHitPB;
            case global::SkillBolt.TraceLineCartoon t: return t.UsePreHit;
            case global::SkillBolt.TraceIntensifyLineCartoon t: return t.UsePreHit;
        }
        if (b is global::SkillBolt.RayCastCartoon || skill is not global::SkillBolt.CSkillBase s ||
            b.GetType() != typeof(global::SkillBolt.CCartoonBase)) return false;
        var path = InstantRoutes.Resolve(s.WeaponSID, s.SkillID, b.m_SID);
        return path switch
        {
            InstantPath.Trace => b.TryCast<global::SkillBolt.TraceCartoon>()?.UsePreHit ?? true,
            InstantPath.Physical => b.TryCast<global::SkillBolt.ThrowByPowerCartoon>()?.UsePreHit ?? true,
            InstantPath.Hover => b.TryCast<global::SkillBolt.HoverTraceCartoon>()?.UsePreHit ?? true,
            InstantPath.ShieldRay => b.TryCast<global::SkillBolt.CheckTeammateRaycastCartoon>()?.UsePreHit ?? true,
            InstantPath.Spiral => b.TryCast<global::SkillBolt.SpiralRayCartoon>()?.UsePreHit ?? true,
            InstantPath.Liquid => b.TryCast<global::SkillBolt.LiquidThrowCartoon>() is not { UsePreHit: false, isWallPreHit: false },
            InstantPath.Beam when s.WeaponSID == 1411 => b.TryCast<global::SkillBolt.TraceLineCartoon>()?.UsePreHit ?? true,
            InstantPath.Beam when s.WeaponSID == 1414 => b.TryCast<global::SkillBolt.TraceIntensifyLineCartoon>()?.UsePreHit ?? true,
            InstantPath.Beam => b.TryCast<global::SkillBolt.CastingRayCartoon>() is not { UsePreHit: false, UsePreHitPB: false },
            _ => false
        };
    }

    internal static void PatchSteps()
    {
        const string owner = "gra.assist.instantstep", tag = "INSTANT_STEP_PATCH";
        var harmony = new Harmony(owner);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var before = new HarmonyMethod(typeof(InstantHit).GetMethod(nameof(StepBefore), flags));
        var end = new HarmonyMethod(typeof(InstantHit).GetMethod(nameof(StepEnd), flags));
        var kinds = new[] { typeof(ShieldRay), typeof(Ice), typeof(Orb), typeof(Spiral), typeof(Arc), typeof(Dart) };
        var info = new System.Text.StringBuilder();
        foreach (var type in kinds)
        {
            string name = type.Name + ".HitTargetCtrl/1";
            try
            {
                var method = HookGuard.Resolve(type, "HitTargetCtrl", "CSkillBase");
                string why = method == null ? "missing" : HookGuard.Reject(method, name, tag);
                if (why != null || method.ReturnType != typeof(bool) || method.IsStatic ||
                    method.GetParameters()[0].Name != "skill" || !HookGuard.Claim(method, owner))
                {
                    info.Append(' ').Append(name).Append('=').Append(why ?? "signature-or-claim");
                    continue;
                }
                harmony.Patch(method, prefix: before, finalizer: end);
                _stepHooks++;
                info.Append(' ').Append(type.Name).Append('=').Append(HookGuard.RvaText(method));
            }
            catch (Exception ex) { info.Append(' ').Append(name).Append('=').Append(ex.GetType().Name); }
        }
        Plugin.Heartbeat(tag, $"{_stepHooks}/{kinds.Length}{info}");
    }

    private readonly record struct FlightStep(InstantPath Path, IntPtr Bullet, Vector3 Start, Vector3 Muzzle,
        Vector3 Direction, Vector3 Visual, float Limit, float Radius, int Pierce, int Mask, bool WriteVisual);

    private static void StepBefore(object __instance, object skill, ref SpeedChange __state)
    {
        __state = default;
        if (!Active || HookGuard.InGameCall) return;
        try
        {
            if (__instance is not Base b || b.UsePreHit || b.NeedRebound || b.Pause || b.m_ManualEnd ||
                !ShotControl.Allowed() || !NoSpreadGate.IsLocal(skill, out _) ||
                skill is not global::SkillBolt.CSkillBase cast || !cast.IsCtrl || cast.IsCloned || cast.isOver ||
                cast.Weapon <= 0 || GameApi.Ptr(b.SkillObj) != GameApi.Ptr(cast)) return;
            float speed = b.m_speed;
            if (!Positive(speed) || !ReadStep(b, cast, out var shot) || shot.Bullet == IntPtr.Zero ||
                shot.Pierce == 0 || !Ballistics.Finite(shot.Radius) || shot.Radius < 0f ||
                !Ballistics.Finite(shot.Direction) || shot.Direction.sqrMagnitude < 1e-6f ||
                (shot.WriteVisual && !Ballistics.Finite(shot.Visual))) return;
            float now = Time.realtimeSinceStartup;
            if (!PlanStep(skill, b, shot.Path, shot.Start, shot.Muzzle, speed, shot.Limit, Normal,
                          shot.Mask, now, out var plan)) return;
            // Aim the actual point tested by the native loop, including initial drop or orbit.
            if (b is Spiral spiral)
            {
                if (!PlanSpiral(spiral, in shot, speed, now, ref plan)) return;
            }
            else if (b is Arc arc)
            {
                if (!PlanFall(in shot, arc.m_lastFallSpeed, arc.m_fallAccVec, speed, now, ref plan)) return;
            }
            else if (b is Dart dart)
            {
                if (!PlanFall(in shot, dart.m_lastFallSpeed, dart.m_fallAccVec, speed, now, ref plan)) return;
            }
            try
            {
                Direct(b, plan.Check, plan.Show, shot.WriteVisual);
                if (plan.During != speed)
                {
                    __state = new SpeedChange { Bullet = shot.Bullet, Epoch = _epoch, Before = speed, During = plan.During };
                    b.m_speed = plan.During;
                }
            }
            catch
            {
                StepEnd(b, __state);
                __state = default;
                try { Direct(b, shot.Direction, shot.Visual, shot.WriteVisual); }
                catch (Exception ex) { Error(ex); }
                throw;
            }
            Applied(in plan, now, Normal, shot.Pierce, speed, StepName(shot.Path));
        }
        catch (Exception ex) { Error(ex); }
    }

    private static string StepName(InstantPath path) => path switch
    {
        InstantPath.ShieldRay => "shield-ray", InstantPath.Ice => "ice", InstantPath.Orb => "orb",
        InstantPath.Spiral => "spiral", InstantPath.Arc => "arc", InstantPath.Dart => "dart", _ => "unknown"
    };

    private static bool ReadStep(Base b, global::SkillBolt.CSkillBase skill, out FlightStep shot)
    {
        shot = default;
        const int mask = ShotControl.ProjectileMask;
        switch (b)
        {
            case ShieldRay r when !r.UsePreHit && !r.isSureToHit && !r.m_ignoreStatic &&
                SamePoint(r.m_checkbulletnowpos, r.m_checkStart):
                shot = new(InstantPath.ShieldRay, GameApi.Ptr(r.m_bullet), r.m_checkbulletnowpos,
                    r.m_showbulletnowpos, r.m_checkbulletattdir, r.m_showbulletattdir, r.m_distance,
                    r.m_radius, r.m_pierce, mask | (1 << 13), !r.show_close_check);
                return true;
            case Ice r when (int)r.m_TargetType == Enemy && !r.m_CtrlOver && !r.m_RayEnd &&
                !r.m_HasHitStatic && r.CurTimes == 0 && SamePoint(r.m_CheckBulletNowPos, r.m_checkStart):
                shot = new(InstantPath.Ice, GameApi.Ptr(r.m_bullet), r.m_CheckBulletNowPos,
                    r.m_ShowBulletNowPos, r.m_CheckBulletDir, r.m_ShowBulletDir, r.m_distance,
                    r.m_RayRadius, 1, mask, true);
                return true;
            case Orb r when !r.m_isCtrlOver && !r.m_isHitStatic && !r.m_HasSpecialInscription &&
                !r.m_HasRebound && SamePoint(r.m_checkbulletnowpos, r.m_checkStart) &&
                r.powerballID != 0 && GameApi.Alive(global::NewPlayerManager.GetPlayer(r.powerballID)):
                shot = new(InstantPath.Orb, GameApi.Ptr(r.m_bullet), r.m_checkbulletnowpos,
                    r.m_showbulletnowpos, r.m_checkbulletattdir, r.m_showbulletattdir, r.m_distance,
                    r.m_radius, r.m_pierce, mask, true);
                return true;
            case Spiral r when !r.UsePreHit && (int)r.m_targetType == Enemy &&
                SamePoint(r.m_checkbulletnowpos, r.m_checkStart):
                shot = new(InstantPath.Spiral, GameApi.Ptr(r.m_bullet), r.m_checkbulletnowpos,
                    r.m_showbulletnowpos, r.m_checkbulletattdir, r.m_showbulletattdir, r.m_distance,
                    r.m_damradius, r.m_pierce, mask, true);
                return true;
            case Arc r when !r.isCtrlOver && !r.m_ignoreShield && r.hitTimes == 0 &&
                (int)r.m_targetType == Enemy && SamePoint(r.curPos, r.m_start):
                shot = new(InstantPath.Arc, GameApi.Ptr(r.m_bullet), r.curPos, r.curPos, r.m_dir, default,
                    global::SkillBolt.CArgBase.GetWeaponAttDis(skill), r.m_radius, r.m_pierce, mask, false);
                return true;
            case Dart r when !r.isCtrlOver && !r.m_ignoreShield && !r.m_isSpecialTrail && !r.hasTarget &&
                r.hitTimes == 0 && r.boundTimes == 0 && r.m_IsFirstRebound && (int)r.m_targetType == Enemy &&
                SamePoint(r.curPos, r.m_start):
                shot = new(InstantPath.Dart, GameApi.Ptr(r.m_bullet), r.curPos, r.curPos, r.m_dir, default,
                    global::SkillBolt.CArgBase.GetWeaponAttDis(skill), r.m_radius, r.m_pierce, mask, false);
                return true;
            default: return false;
        }
    }

    private static bool PlanFall(in FlightStep shot, float fallSpeed, float acceleration, float speed,
        float now, ref ShotPlan plan)
    {
        // Native gravity remains in effect and continues accumulating for any remaining flight.
        float dt = Time.deltaTime;
        float drop = fallSpeed * dt + 0.5f * acceleration * dt * dt;
        if (!Ballistics.Finite(drop)) return false;
        return drop == 0f || OffsetStep(in shot, Vector3.up * drop, speed, now, ref plan);
    }

    private static bool PlanSpiral(Spiral ray, in FlightStep shot, float speed, float now, ref ShotPlan plan)
    {
        // This projectile sweeps child 0, not its center. Compensate for the next rotation without
        // changing the angle, radius, transforms, per-shot history or the second spiral.
        if (!GameApi.Alive(ray.m_bulleteffect) || ray.OneBulletTransDict == null || ray.OneBulletPosDict == null ||
            !ray.OneBulletTransDict.TryGetValue(0, out var child) || !GameApi.Alive(child) ||
            !ray.OneBulletPosDict.TryGetValue(0, out var previous) || !Ballistics.Finite(previous)) return false;
        var parent = child.parent;
        if (!GameApi.Alive(parent) || !child.IsChildOf(ray.m_bulleteffect)) return false;
        Vector3 span = plan.Point - previous;
        float length = span.magnitude;
        if (!Positive(length) || !WeakFirst(plan.Solution.Obj.gameTrans, previous, span / length, length,
                                            shot.Mask, out _)) return Skip("blocked-spiral", now);
        float angle = (ray.m_nowangle + ray.m_anglespeed * Time.deltaTime) % 360f * Mathf.Deg2Rad;
        float radius = ray.m_radius;
        if (!Ballistics.Finite(angle) || !Ballistics.Finite(radius) || radius < 0f) return false;
        Vector3 local = new(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, 0f);
        Vector3 offset = parent.TransformPoint(local) - ray.m_bulleteffect.position;
        return OffsetStep(in shot, offset * -1f, speed, now, ref plan);
    }

    private static bool OffsetStep(in FlightStep shot, Vector3 correction, float speed, float now, ref ShotPlan plan)
    {
        Vector3 center = plan.Point - shot.Start + correction;
        float length = center.magnitude;
        if (!Positive(length) || !Step(in plan, speed, length, shot.Limit, now, out var adjusted)) return false;
        Vector3 dir = center / length;
        if (!Ballistics.Finite(dir)) return false;
        plan = adjusted with { Check = dir, Show = dir };
        return true;
    }

    private static void Direct(Base b, Vector3 check, Vector3 show, bool visual)
    {
        switch (b)
        {
            case ShieldRay r: r.m_checkbulletattdir = check; if (visual) r.m_showbulletattdir = show; break;
            case Ice r: r.m_CheckBulletDir = check; if (visual) r.m_ShowBulletDir = show; break;
            case Orb r: r.m_checkbulletattdir = check; if (visual) r.m_showbulletattdir = show; break;
            case Spiral r: r.m_checkbulletattdir = check; if (visual) r.m_showbulletattdir = show; break;
            case Arc r: r.m_dir = check; break;
            case Dart r: r.m_dir = check; break;
        }
    }

    private static void StepEnd(object __instance, SpeedChange __state)
    {
        if (__state.Bullet == IntPtr.Zero || __state.Epoch != Plugin.LevelEpoch) return;
        try
        {
            IntPtr current = __instance switch
            {
                ShieldRay r => GameApi.Ptr(r.m_bullet), Ice r => GameApi.Ptr(r.m_bullet),
                Orb r => GameApi.Ptr(r.m_bullet), Spiral r => GameApi.Ptr(r.m_bullet),
                Arc r => GameApi.Ptr(r.m_bullet), Dart r => GameApi.Ptr(r.m_bullet), _ => IntPtr.Zero
            };
            if (current == __state.Bullet && __instance is Base b && b.m_speed == __state.During)
                b.m_speed = __state.Before;
        }
        catch (Exception ex) { Error(ex); }
    }
}

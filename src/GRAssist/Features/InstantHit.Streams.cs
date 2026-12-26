using System;
using System.Reflection;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Cast = SkillBolt.CSkillBase;
using Base = SkillBolt.CCartoonBase;
using Stream = SkillBolt.LiquidThrowCartoon;
using Needles = SkillBolt.FlySwordCartoon;
using Needle = SkillBolt.FlySwordCartoon.FlySwordBullet;
using Hover = SkillBolt.HoverTraceCartoon;

namespace GRAssist;

// Multi-part shots: wait until the game has created this tick's nodes and finished assigning
// their targets. Never change emission frequency, older liquid nodes or an incoming needle.
internal static partial class InstantHit
{
    private static bool _water, _needles, _hover, _arrows;
    [ThreadStatic] private static SegmentScope _segment;

    private struct SegmentScope
    {
        public Base Owner;
        public Cast Skill;
        public int Epoch, Index, Count;
        public List<NeedleWrite> Blades;
        public List<ArrowWrite> Arrows;
        public bool AimReady;
        public ShotPlan HoverPlan;
        public SpeedChange HoverSpeed;
        public WaterWrite Water;
    }

    private readonly record struct NeedleWrite(Needle Blade, IntPtr Entity, Vector3 OldPoint, Vector3 Point,
        float Before, float During);
    private readonly record struct WaterWrite(Stream.LiquidNode Node, Vector3 Original, Vector3 Boost,
        Vector3 Next, Vector3 NativeNext, float Dt, float NativeTravel, float Travel);

    internal static void PatchStreams()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        const string owner = "gra.assist.instantsegments", tag = "INSTANT_SEGMENT_PATCH";
        var harmony = new Harmony(owner);
        var info = new System.Text.StringBuilder();
        int bound = 0;
        bool Bind(Type type, string name, Type result, bool hasSkill, string post = null)
        {
            string key = type.Name + "." + name;
            try
            {
                var method = HookGuard.Resolve(type, name, hasSkill ? "CSkillBase" : "");
                var why = method == null ? "missing" : HookGuard.Reject(method, key, tag);
                if (why != null || method.ReturnType != result || method.IsStatic ||
                    (hasSkill && method.GetParameters()[0].Name != "skill") || !HookGuard.Claim(method, owner))
                {
                    info.Append(' ').Append(key).Append('=').Append(why ?? "signature-or-claim");
                    return false;
                }
                static HarmonyMethod Hook(string n) => new(typeof(InstantHit).GetMethod(n, flags)
                    ?? throw new MissingMethodException(n));
                if (post == null)
                    harmony.Patch(method, prefix: Hook(nameof(SegmentBegin)), finalizer: Hook(nameof(SegmentEnd)));
                else
                    harmony.Patch(method, postfix: Hook(post));
                bound++;
                info.Append(' ').Append(key).Append('=').Append(HookGuard.RvaText(method));
                return true;
            }
            catch (Exception e) { info.Append(' ').Append(key).Append('=').Append(e.GetType().Name); return false; }
        }

        _water = Bind(typeof(Stream), "HitTargetCtrl", typeof(bool), true) &&
            Bind(typeof(Stream), "UpdateLiquid", typeof(void), true, nameof(NewWaterNode));
        _needles = Bind(typeof(Needles), "UpdateRay", typeof(bool), true) &&
            Bind(typeof(Needles), "UpdateSpeed", typeof(void), false, nameof(NeedleSpeed));
        _hover = Bind(typeof(Hover), "UpdateRay", typeof(bool), true) &&
            Bind(typeof(Hover), "GetEndPos", typeof(Vector3), false, nameof(HoverPoint)) &&
            Bind(typeof(Hover), "UpdateSpeed", typeof(void), false, nameof(HoverSpeed));
        _arrows = Bind(typeof(global::SkillBolt.SplitArrowCartoon), "UpdateRay", typeof(bool), true);
        Plugin.Heartbeat(tag, $"{bound}/8{info}");
    }

    private static void SegmentBegin(object __instance, Cast skill, ref SegmentScope __state)
    {
        __state = _segment;
        _segment = default;
        try
        {
            if (!Active || HookGuard.InGameCall || __instance is not Base b || skill == null ||
                !skill.IsCtrl || skill.IsCloned || skill.IsTeamer || skill.isOver || b.Pause || b.m_ManualEnd ||
                b.NeedRebound || b.UsePreHit || GameApi.Ptr(b.SkillObj) != GameApi.Ptr(skill) ||
                !ShotControl.Allowed()) return;
            var scope = new SegmentScope { Owner = b, Skill = skill, Epoch = Plugin.LevelEpoch };
            switch (b)
            {
                case Stream s when _water && skill.SkillID == 9418 && !skill.ShootEnd && !s.hasTrigger &&
                    !s.UsePreHit && !s.isCtrlOver && !s.m_isWeaponRemoved && (int)s.m_targetType == Enemy:
                    scope.Index = s.m_lastNodeIndex;
                    scope.Count = s.m_liquidNodes?.Count ?? -1;
                    if (scope.Count < 0) return;
                    break;
                case global::SkillBolt.SplitArrowCartoon group when _arrows && skill.SkillID is 9516 or 9795:
                    _segment = scope;
                    StartArrows(group, skill);
                    return;
                case Needles n when _needles && skill.SkillID == 9290: break;
                case Hover h when _hover && skill.SkillID == 9292 && !h.UsePreHit: break;
                default: return;
            }
            _segment = scope;
        }
        catch (Exception e) { Error(e); }
    }

    private static bool Within(Base b) => _segment.Owner is not null && _segment.Epoch == Plugin.LevelEpoch &&
        GameApi.Ptr(b) == GameApi.Ptr(_segment.Owner) && GameApi.Ptr(b.SkillObj) == GameApi.Ptr(_segment.Skill) &&
        Active && !HookGuard.InGameCall && !b.Pause && !b.m_ManualEnd && !b.UsePreHit && ShotControl.Allowed();

    private static void SegmentEnd(object __instance, SegmentScope __state)
    {
        var finished = _segment;
        _segment = __state.Epoch == Plugin.LevelEpoch ? __state : default;
        if (finished.Owner is null || finished.Epoch != Plugin.LevelEpoch) return;
        try
        {
            if (__instance is not Base b || GameApi.Ptr(b) != GameApi.Ptr(finished.Owner) ||
                GameApi.Ptr(b.SkillObj) != GameApi.Ptr(finished.Skill)) return;
            if (b is global::SkillBolt.SplitArrowCartoon group && finished.Arrows != null)
                foreach (var write in finished.Arrows) RestoreArrow(group, in write);
            if (b is Stream s && finished.Water.Node is not null) RestoreWater(s, in finished);
            if (b is Needles && finished.Blades != null)
                foreach (var write in finished.Blades) RestoreNeedle(in write);
            if (b is Hover h && finished.HoverSpeed.Bullet != IntPtr.Zero &&
                GameApi.Ptr(h.m_bullet) == finished.HoverSpeed.Bullet && h.m_speed == finished.HoverSpeed.During)
                h.m_speed = finished.HoverSpeed.Before;
        }
        catch (Exception e) { Error(e); }
    }

    private static void NewWaterNode(Stream __instance, Cast skill)
    {
        try
        {
            var s = __instance;
            if (!Within(s) || _segment.Water.Node is not null || GameApi.Ptr(skill) != GameApi.Ptr(_segment.Skill) ||
                s.UsePreHit || s.isWallPreHit || s.hasTrigger || s.m_isWeaponRemoved || skill.ShootEnd ||
                s.m_lastNodeIndex != _segment.Index + 1) return;
            var list = s.m_liquidNodes;
            if (list == null || list.Count != _segment.Count + 1) return;
            var n = list[_segment.Count];
            if (n == null || n.Index != _segment.Index || n.WallPreHit || n.PreHit || n.Pierce < 0 ||
                n.FlyTime != 0f || n.MoveDistance != 0f || !GameApi.Alive(s.m_muzzleTrans)) return;
            float now = Time.realtimeSinceStartup, dt = Time.deltaTime;
            Vector3 original = n.Velocity;
            float speed = original.magnitude;
            if (!Positive(speed) || !Positive(s.m_speed) || !Positive(s.m_mass) || !Positive(s.m_liveTime) ||
                !Ballistics.Finite(s.m_gravity) || !Ballistics.Finite(s.m_coefficient) || s.m_coefficient < 0f ||
                !PlanStep(skill, s, InstantPath.Liquid, n.Position, s.m_muzzleTrans.position, speed, s.m_distance,
                          Normal, ShotControl.ProjectileMask, now, out var plan)) return;
            Vector3 boost = plan.Check * plan.During;
            Vector3 next = AfterDrag(s, boost, dt), native = AfterDrag(s, plan.Check * speed, dt);
            if (!Ballistics.Finite(next) || !Ballistics.Finite(native) || !Positive(s.m_speed * dt)) return;
            _segment.Water = new(n, original, boost, next, native, dt, s.m_speed * dt, plan.Step);
            n.Velocity = boost;
            Applied(in plan, now, Normal, n.Pierce, speed, "liquid");
        }
        catch (Exception e) { Error(e); }
    }

    // Velocity at the end of a native liquid tick includes gravity and quadratic drag.
    private static Vector3 AfterDrag(Stream stream, Vector3 v, float dt)
    {
        float drag = stream.m_coefficient * 0.5f * 1.293f * v.sqrMagnitude / stream.m_mass * dt;
        return v - v.normalized * MathF.Min(drag, v.magnitude) - Vector3.up * (stream.m_gravity * dt);
    }

    private static void RestoreWater(Stream stream, in SegmentScope scope)
    {
        var write = scope.Water;
        var n = write.Node;
        var list = stream.m_liquidNodes;
        if (list == null || list.Count == 0 || GameApi.Ptr(list[list.Count - 1]) != GameApi.Ptr(n) ||
            n.Index != scope.Index) return;
        if (n.FlyTime == 0f)
        {
            if (SamePoint(n.Velocity, write.Boost)) n.Velocity = write.Original;
            return;
        }
        if (n.FlyTime != write.Dt) return;
        // Preserve the real displacement in the range budget. Leave contact, pierce, effect and time alone.
        if (n.MoveDistance == write.NativeTravel) n.MoveDistance = write.Travel;
        float tolerance = MathF.Max(1e-8f, write.Next.sqrMagnitude * 1e-10f);
        if ((n.Velocity - write.Next).sqrMagnitude <= tolerance) n.Velocity = write.NativeNext;
    }

    // FLY_TO_AIM and FLY_NO_AIM are outgoing. Ignore later updates, hover and recall.
    private static bool Outgoing(int current, int prior, int locked) =>
        current is 1 or 2 && prior is 0 or 3 && (locked <= 0 || Plugin.AimSolutionNow?.TargetId == locked);

    private static void NeedleSpeed(Needles __instance)
    {
        try
        {
            var n = __instance;
            if (!Within(n) || _segment.Blades != null ||
                !Outgoing((int)n.curFlyState, (int)n.oldFlyState, n.trackpid)) return;
            var blades = n.bulletList;
            float dt = n.cacheNowFrameTime;
            if (blades == null || blades.Count < 1 || blades.Count > 32 || !Positive(dt)) return;
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < blades.Count; i++)
            {
                var blade = blades[i];
                if (blade == null || blade.inColider || !GameApi.Alive(blade.m_Bullet) ||
                    !Positive(blade.m_speed)) continue;
                var t = blade.m_Bullet;
                var start = t.position;
                if (!PlanCore(_segment.Skill, n.SkillObj, start, start, n.m_raycastDis, ShotControl.ProjectileMask,
                              now, n.m_SID, InstantPath.Sword, out var shot, out _) ||
                    !StepForTime(in shot, blade.m_speed, shot.Distance, n.m_raycastDis, dt, now, out var plan))
                    continue;
                var write = new NeedleWrite(blade, GameApi.Ptr(t), blade.m_End, plan.Point, blade.m_speed, plan.During);
                (_segment.Blades ??= new(blades.Count)).Add(write);
                try
                {
                    blade.m_End = plan.Point;
                    if (write.During != write.Before) blade.m_speed = write.During;
                }
                catch { RestoreNeedle(in write); throw; }
                Applied(in plan, now, Normal, -1, write.Before, "needles");
            }
        }
        catch (Exception e) { Error(e); }
    }

    private static void RestoreNeedle(in NeedleWrite w)
    {
        try
        {
            if (GameApi.Ptr(w.Blade.m_Bullet) != w.Entity) return;
            if (w.During != w.Before && w.Blade.m_speed == w.During) w.Blade.m_speed = w.Before;
            if (SamePoint(w.Blade.m_End, w.Point)) w.Blade.m_End = w.OldPoint;
        }
        catch (Exception e) { Error(e); }
    }

    private static void HoverPoint(Hover __instance, ref Vector3 __result)
    {
        try
        {
            var h = __instance;
            if (!Within(h) || h.UsePreHit || h.m_pierce == 0 || (int)h.m_targetType != Enemy ||
                !Outgoing((int)h.curFlyState, (int)h.oldFlyState, h.trackpid) || h.m_bullet == null ||
                !Positive(Time.deltaTime) || !Ballistics.Finite(__result)) return;
            var start = h.m_showbulletnowpos;
            if (!PlanCore(_segment.Skill, h.SkillObj, start, start, h.m_raycastDis, ShotControl.ProjectileMask,
                          Time.realtimeSinceStartup, h.m_SID, InstantPath.Hover, out var plan, out _)) return;
            _segment.HoverPlan = plan;
            _segment.AimReady = true;
            __result = plan.Point;
        }
        catch (Exception e) { Error(e); }
    }

    private static void HoverSpeed(Hover __instance)
    {
        try
        {
            var h = __instance;
            if (!_segment.AimReady || !Within(h)) return;
            _segment.AimReady = false;
            float speed = h.m_speed, now = Time.realtimeSinceStartup;
            var shot = _segment.HoverPlan;
            if (!Step(in shot, speed, shot.Distance, h.m_raycastDis, now, out var plan)) return;
            IntPtr bullet = GameApi.Ptr(h.m_bullet);
            if (bullet == IntPtr.Zero) return;
            if (plan.During != speed)
            {
                _segment.HoverSpeed = new SpeedChange { Bullet = bullet, Before = speed, During = plan.During, Epoch = _epoch };
                h.m_speed = plan.During;
            }
            Applied(in plan, now, Normal, h.m_pierce, speed, "hover");
        }
        catch (Exception e) { Error(e); }
    }

    // Canghao has a native instantaneous sphere check rather than a travelling projectile.
    // Its target-specific and summon branches do not request a screen point.
    internal static bool TryPointShot(object skill, object cartoon, Ray cr, ref Vector3 result)
    {
        if (skill is not Cast s || s.SkillID is not (9711 or 9712 or 9714 or 9715) ||
            cartoon is not Base b || b.Pause || b.m_ManualEnd || b.UsePreHit ||
            !GameApi.Alive(s.MuzzleTran)) return false;
        float now = Time.realtimeSinceStartup;
        if (!PlanCore(s, b.SkillObj, cr.origin, s.MuzzleTran.position, 40f, ShotControl.ProjectileMask,
                      now, b.m_SID, InstantPath.Point, out var plan, out _)) return false;
        result = plan.Point;
        Applied(in plan, now, OneDistance, -1, 0f, "point");
        return true;
    }
}

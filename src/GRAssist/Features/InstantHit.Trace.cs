using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Trace = SkillBolt.TraceCartoon;

namespace GRAssist;

// Native homing shots use TraceCartoon. UpdateRay is the
// local collision step, called after pre-hit handling and before native acceleration.
// Verified on 27663057 in docs/evidence/instant-hit-0522-evidence.md.
internal static partial class InstantHit
{
    private static bool _tracePatched;

    internal static void PatchTrace()
    {
        const string owner = "gra.assist.instanttrace", tag = "INSTANT_TRACE_PATCH";
        const string name = "TraceCartoon.UpdateRay/1";
        try
        {
            var method = HookGuard.Resolve(typeof(Trace), "UpdateRay", "CSkillBase");
            string reason = method == null ? "missing" : HookGuard.Reject(method, name, tag);
            if (reason != null || method.ReturnType != typeof(bool) || method.IsStatic ||
                !HookGuard.Claim(method, owner))
            {
                Plugin.Heartbeat(tag, "0/1 " + name + " reason=" + (reason ?? "signature-or-claim"));
                return;
            }
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var prefix = new HarmonyMethod(typeof(InstantHit).GetMethod(nameof(TraceBefore), flags));
            var finalizer = new HarmonyMethod(typeof(InstantHit).GetMethod(nameof(TraceEnd), flags));
            new Harmony(owner).Patch(method, prefix: prefix, finalizer: finalizer);
            _tracePatched = true;
            Plugin.Heartbeat(tag, "1/1 " + name + " rva=" + HookGuard.RvaText(method));
        }
        catch (Exception e) { Plugin.Heartbeat(tag, "0/1 " + name + " " + e.GetType().Name + " " + e.Message); }
    }

    private struct TraceChange
    {
        internal SpeedChange Speed;
        internal bool Straight;
        internal float LineBefore;
    }

    private static void TraceBefore(Trace __instance, object skill, ref TraceChange __state)
    {
        __state = default;
        if (!_tracePatched || !Active || HookGuard.InGameCall) return;
        try
        {
            var ray = __instance;
            if (ray == null || ray.m_movedistance != 0f || ray.hitTimes != 0) return;
            Vector3 start = ray.m_CheckBulletNowPos;
            Vector3 initial = ray.m_checkStart;
            if (start.x != initial.x || start.y != initial.y || start.z != initial.z ||
                !ShotControl.Allowed() || !NoSpreadGate.IsLocal(skill, out _)) return;
            float now = Time.realtimeSinceStartup;
            int pierce = ray.m_pierce;
            // Native ModifiedBulletForward keeps the requested direction only during
            // its straight section. Never alter lock targets, timeouts or special modes.
            float line = ray.m_linedistance;
            if ((int)ray.m_targetType != Enemy || pierce == 0 || !Ballistics.Finite(line) || line < 0f ||
                ray.UsePreHit || ((global::SkillBolt.CCartoonBase)ray).UsePreHit || ray.NeedRebound ||
                ray.IsIgnoreDefalut || ray.IsClose || ray.IsLighterClose || ray.isTraceOver ||
                ray.IsMultipleBeacon || ray.SpecialMode || ray.SpecialEndMode || ray.triggerOver)
            { Skip("trace-special", now); return; }
            IntPtr bullet = GameApi.Ptr(ray.m_bullet);
            if (bullet == IntPtr.Zero) { Skip("trace-no-bullet", now); return; }
            float speed = ray.m_speed;
            if (!PlanStep(skill, ray, InstantPath.Trace, start, ray.m_ShowBulletNowPos, speed, ray.m_distance,
                    Normal, ShotControl.ProjectileMask, now, out var plan)) return;
            // 970301 owns an arrival callback. Its game code only triggers on a native miss.
            // Never change an unrelated lock or collapse a chain onto the original target.
            if (ray.canTrigger != (plan.Skill == 9703) || (ray.TargetID > 0 && ray.TargetID != plan.Solution.TargetId) ||
                (ray.isIgnoreVictim && ray.m_iIgnoreMonsterID == plan.Solution.TargetId))
            { Skip("trace-lock", now); return; }
            Vector3 oldCheck = ray.m_CheckBulletDir, oldShow = ray.m_ShowBulletDir;
            if (!Ballistics.Finite(oldCheck) || oldCheck.sqrMagnitude < 1e-6f || !Ballistics.Finite(oldShow)) return;
            try
            {
                ray.m_CheckBulletDir = plan.Check;
                ray.m_ShowBulletDir = plan.Show;
                if (plan.During != speed || line == 0f)
                {
                    __state.Speed = new SpeedChange { Bullet = bullet, Epoch = _epoch, Before = speed, During = plan.During };
                    if (line == 0f)
                    {
                        // ModifiedBulletForward compares distance ALREADY travelled before steering.
                        // A positive value protects only this first step, not the post-hit homing logic.
                        __state.Straight = true;
                        __state.LineBefore = line;
                        ray.m_linedistance = 0.001f;
                    }
                    if (plan.During != speed) ray.m_speed = plan.During;
                }
            }
            catch
            {
                TraceEnd(ray, __state);
                __state = default;
                try { ray.m_CheckBulletDir = oldCheck; } catch (Exception e) { Error(e); }
                try { ray.m_ShowBulletDir = oldShow; } catch (Exception e) { Error(e); }
                throw;
            }
            Applied(in plan, now, Normal, pierce, speed, "trace");
        }
        catch (Exception e) { Error(e); }
    }

    private static void TraceEnd(Trace __instance, TraceChange __state)
    {
        var change = __state.Speed;
        if (change.Bullet == IntPtr.Zero || change.Epoch != Plugin.LevelEpoch) return;
        try
        {
            if (GameApi.Ptr(__instance.m_bullet) != change.Bullet) return;
            if (__state.Straight && __instance.m_linedistance == 0.001f)
                __instance.m_linedistance = __state.LineBefore;
            if (change.During != change.Before && __instance.m_speed == change.During)
                __instance.m_speed = change.Before;
        }
        catch (Exception e) { Error(e); }
    }
}

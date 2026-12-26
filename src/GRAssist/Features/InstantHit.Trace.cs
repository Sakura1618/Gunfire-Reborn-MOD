using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Trace = SkillBolt.TraceCartoon;

namespace GRAssist;

// Six-sided rifle (六方) uses TraceCartoon, not RayCastCartoon. UpdateRay is the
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

    private static void TraceBefore(Trace __instance, object skill, ref SpeedChange __state)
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
            if ((int)ray.m_targetType != Enemy || pierce != 1 || !Positive(ray.m_linedistance) ||
                ray.UsePreHit || ((global::SkillBolt.CCartoonBase)ray).UsePreHit || ray.NeedRebound ||
                ray.IsIgnoreDefalut || ray.IsClose || ray.IsLighterClose || ray.isTraceOver ||
                ray.IsMultipleBeacon || ray.SpecialMode || ray.SpecialEndMode || ray.triggerOver || ray.canTrigger)
            { Skip("trace-special", now); return; }
            IntPtr bullet = GameApi.Ptr(ray.m_bullet);
            if (bullet == IntPtr.Zero) { Skip("trace-no-bullet", now); return; }
            float speed = ray.m_speed;
            if (!Plan(skill, ray.SkillObj, start, ray.m_ShowBulletNowPos, speed, ray.m_distance,
                    Normal, true, now, out var plan)) return;
            Vector3 oldCheck = ray.m_CheckBulletDir, oldShow = ray.m_ShowBulletDir;
            if (!Ballistics.Finite(oldCheck) || oldCheck.sqrMagnitude < 1e-6f || !Ballistics.Finite(oldShow)) return;
            try
            {
                ray.m_CheckBulletDir = plan.Check;
                ray.m_ShowBulletDir = plan.Show;
                if (plan.During != speed)
                {
                    __state = new SpeedChange { Bullet = bullet, Epoch = _epoch, Before = speed, During = plan.During };
                    ray.m_speed = plan.During;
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

    private static void TraceEnd(Trace __instance, SpeedChange __state)
    {
        if (__state.Bullet == IntPtr.Zero || __state.Epoch != Plugin.LevelEpoch) return;
        try
        {
            if (GameApi.Ptr(__instance.m_bullet) == __state.Bullet && __instance.m_speed == __state.During)
                __instance.m_speed = __state.Before;
        }
        catch (Exception e) { Error(e); }
    }
}

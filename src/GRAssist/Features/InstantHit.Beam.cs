using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using BeamBase = SkillBolt.CCartoonBase;
using BeamCast = SkillBolt.CastingRayCartoon;
using BeamGlove = SkillBolt.TraceIntensifyLineCartoon;
using BeamLine = SkillBolt.TraceLineCartoon;
using BeamSkill = SkillBolt.CSkillBase;

namespace GRAssist;

// The game rebuilds these rays/curves even between damage ticks. Keep the native interval,
// hit lists, lock selection and secondary beams. See instant-beam-053-evidence.md (27663057).
internal static partial class InstantHit
{
    private const int BeamNoExt = -1; // These cartoons have no RayCastCartoon.extCheck or flight speed.
    private static bool _beamStraight, _beamLine, _beamGlove;
    private static bool _beamPatched => _beamStraight || _beamLine || _beamGlove;

    internal static void PatchBeam()
    {
        if (_beamPatched) return;
        _beamStraight = BindBeam(typeof(BeamCast), "UpdateRay", typeof(bool),
                prefix: nameof(BeamBegin), finalizer: nameof(BeamEnd)) &&
            BindBeam(typeof(global::Game.UnityHelper), "GetRayFromScreenCenter", typeof(Ray),
                postfix: nameof(BeamCenter), center: true);
        _beamLine = BindBeam(typeof(BeamLine), "GetEndPosition", typeof(Vector3), postfix: nameof(BeamEndpoint));
        _beamGlove = BindBeam(typeof(BeamGlove), "ModifiedBulletForward", typeof(void),
            prefix: nameof(BeamGloveBegin), finalizer: nameof(BeamGloveEnd));
    }

    private static bool BindBeam(Type type, string name, Type result, string prefix = null,
        string postfix = null, string finalizer = null, bool center = false)
    {
        const string owner = "gra.assist.instantbeam", tag = "INSTANT_BEAM_PATCH";
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        string label = type.Name + "." + name + "/1";
        try
        {
            var m = HookGuard.Resolve(type, name, center ? "Camera" : "CSkillBase");
            string reason = m == null ? "missing" : HookGuard.Reject(m, label, tag);
            var args = m?.GetParameters();
            if (reason != null || m.ReturnType != result || m.IsStatic != center || args.Length != 1 ||
                args[0].ParameterType != (center ? typeof(Camera) : typeof(BeamSkill)) ||
                args[0].Name != (center ? "camera" : "skill") || !HookGuard.Claim(m, owner))
            {
                Plugin.Heartbeat(tag, "0/1 " + label + " reason=" + (reason ?? "signature-or-claim"));
                return false;
            }
            static HarmonyMethod Hook(string method) => method == null ? null :
                new HarmonyMethod(typeof(InstantHit).GetMethod(method, flags) ?? throw new MissingMethodException(method));
            new Harmony(owner).Patch(m, prefix: Hook(prefix), postfix: Hook(postfix), finalizer: Hook(finalizer));
            Plugin.Heartbeat(tag, "1/1 " + label + " rva=" + HookGuard.RvaText(m));
            return true;
        }
        catch (Exception e)
        {
            Plugin.Heartbeat(tag, "0/1 " + label + " " + e.GetType().Name + " " + e.Message);
            return false;
        }
    }

    private static bool BeamReady(BeamBase beam, BeamSkill skill) =>
        !HookGuard.InGameCall && Active && skill != null && beam != null &&
        skill.IsCtrl && !skill.IsCloned && !skill.IsTeamer && !skill.isOver && !skill.ShootEnd &&
        !beam.Pause && !beam.m_ManualEnd && !beam.UsePreHit && !beam.NeedRebound && ShotControl.Allowed();

    // Only the *first* center ray inside this exact UpdateRay can participate. Clear the slot even
    // for rejected nested calls. No camera writes, no shared state between threads or shots.
    private readonly record struct BeamScope(BeamCast Beam, BeamSkill Skill, int Epoch);
    [ThreadStatic] private static BeamScope _beamScope;

    private static void BeamBegin(BeamCast __instance, BeamSkill skill, ref BeamScope __state)
    {
        __state = _beamScope;
        _beamScope = default;
        try
        {
            if (!_beamStraight || HookGuard.InGameCall || !Active || __instance == null || skill == null) return;
            _beamScope = new(__instance, skill, Plugin.LevelEpoch);
        }
        catch (Exception e) { Error(e); }
    }

    private static void BeamEnd(BeamScope __state) =>
        _beamScope = __state.Epoch == Plugin.LevelEpoch ? __state : default;

    private static void BeamCenter(Camera camera, ref Ray __result)
    {
        var scope = _beamScope;
        if (scope.Beam is null) return;
        _beamScope = default;
        try
        {
            var beam = scope.Beam;
            var skill = scope.Skill;
            if (scope.Epoch != Plugin.LevelEpoch || !BeamReady(beam, skill) ||
                beam.m_sceneObj != 0 || !beam.m_isCostBullet || (int)beam.m_targetType != Enemy ||
                beam.m_over || beam.UsePreHit || beam.UsePreHitPB || !GameApi.Alive(camera) ||
                GameApi.Ptr(camera) != GameApi.Ptr(beam.camera)) return;
            float now = Time.realtimeSinceStartup;
            var muzzle = beam.laserBulletPos;
            var direction = __result.direction;
            if (!GameApi.Alive(muzzle) || !Ballistics.Finite(direction) || !Positive(direction.sqrMagnitude) ||
                (beam.m_isNeedSphereCast && !Positive(beam.m_laserRadius)))
            { Skip("beam-geometry", now); return; }

            // The caller adds BaseOffPos to the returned origin once, after this postfix.
            Vector3 check = __result.origin + skill.BaseOffPos;
            if (!PlanCore(skill, beam.SkillObj, check, muzzle.position, beam.m_distance,
                    ShotControl.ProjectileMask, now, beam.m_SID, InstantPath.Beam, out var plan, out _)) return;
            if (plan.Sid is not (1312 or 1402 or 1410 or 1416 or 1421) ||
                beam.IsSecondarySkill != (plan.Sid == 1312))
            { Skip("beam-route", now); return; }

            int pierce = beam.m_pierce;
            Ray value = __result;
            value.direction = plan.Check;
            __result = value;
            Applied(in plan, now, BeamNoExt, pierce, 0f, "beam");
        }
        catch (Exception e) { Error(e); }
    }

    // Both native curves set their first control point from MuzzleTran each frame. Their
    // m_checkStart still refers to the previous collision pass until ScriptBezier.GetPos(0).
    private static bool BeamCurvePlan(BeamBase beam, BeamSkill skill, Transform target, int locked,
        float now, out ShotPlan plan)
    {
        plan = default;
        if (locked == 0 || Plugin.AimSolutionNow?.TargetId != locked || !GameApi.Alive(target))
            return Skip("beam-lock", now);
        var muzzle = skill.MuzzleTran;
        if (!GameApi.Alive(muzzle)) return Skip("beam-muzzle", now);
        Vector3 start = muzzle.position;
        if (!PlanCore(skill, beam.SkillObj, start, start, beam.m_distance, ShotControl.ProjectileMask,
                now, beam.m_SID, InstantPath.Beam, out plan, out _)) return false;
        var root = plan.Solution.Obj.gameTrans;
        return (plan.Solution.TargetId == locked && GameApi.Alive(root) && target.IsChildOf(root)) ||
            Skip("beam-target-changed", now);
    }

    private static void BeamEndpoint(BeamLine __instance, BeamSkill skill, ref Vector3 __result)
    {
        try
        {
            var beam = __instance;
            if (!_beamLine || !BeamReady(beam, skill) || (int)beam.m_targetType != Enemy ||
                beam.UsePreHit || !beam.NeedModified || beam.TestBeacon || beam.ShootOnNoTarget ||
                !Ballistics.Finite(__result) || !Positive(beam.raycastRadius)) return;
            float now = Time.realtimeSinceStartup;
            if (!BeamCurvePlan(beam, skill, beam.TraTrans, beam.TargetID, now, out var plan)) return;
            if (plan.Sid != 1411)
            { Skip("beam-line-route", now); return; }

            int pierce = beam.m_pierce;
            __result = plan.Point;
            Applied(in plan, now, BeamNoExt, pierce, 0f, "beam-line");
        }
        catch (Exception e) { Error(e); }
    }

    // ModifiedBulletForward inlines TarTrans.position + offpos. This is the only temporary
    // field change. The result feeds both the renderer and the original spherecast curve.
    private readonly record struct GloveOffset(IntPtr Beam, IntPtr Cast, int Epoch, int Node,
        Vector3 Before, Vector3 During);

    private static void BeamGloveBegin(BeamGlove __instance, BeamSkill skill, ref GloveOffset __state)
    {
        __state = default;
        try
        {
            var beam = __instance;
            if (!_beamGlove || !BeamReady(beam, skill) || (int)beam.m_targetType != Enemy ||
                beam.UsePreHit || !Positive(beam.m_radius)) return;
            float now = Time.realtimeSinceStartup;
            var target = beam.TarTrans;
            if (!BeamCurvePlan(beam, skill, target, beam.TargetID, now, out var plan)) return;
            int node = beam.m_SID;
            if (plan.Sid != 1414)
            { Skip("beam-glove-route", now); return; }

            IntPtr id = GameApi.Ptr(beam), cast = GameApi.Ptr(skill);
            Vector3 before = beam.offpos, during = plan.Point - target.position;
            if (id == IntPtr.Zero || cast == IntPtr.Zero || !Ballistics.Finite(during) ||
                before.x != 0f || before.y != 0f || before.z != 0f)
            { Skip("beam-offset", now); return; }
            int pierce = beam.m_pierce;
            __state = new(id, cast, Plugin.LevelEpoch, node, before, during);
            beam.offpos = during;
            Applied(in plan, now, BeamNoExt, pierce, 0f, "beam-glove");
        }
        catch (Exception e)
        {
            BeamGloveEnd(__instance, __state);
            __state = default;
            Error(e);
        }
    }

    private static void BeamGloveEnd(BeamGlove __instance, GloveOffset __state)
    {
        if (__state.Beam == IntPtr.Zero || __state.Epoch != Plugin.LevelEpoch) return;
        try
        {
            if (GameApi.Ptr(__instance) != __state.Beam || GameApi.Ptr(__instance.SkillObj) != __state.Cast ||
                __instance.m_SID != __state.Node) return;
            Vector3 current = __instance.offpos, expected = __state.During;
            if (current.x == expected.x && current.y == expected.y && current.z == expected.z)
                __instance.offpos = __state.Before;
        }
        catch (Exception e) { Error(e); }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using PhysicalBase = SkillBolt.CCartoonBase;
using PhysicalCast = SkillBolt.CSkillBase;
using PhysicalRound = SkillBolt.ThrowByPowerCartoon;

namespace GRAssist;

// Build 27663057, docs/evidence/instant-physical-053-evidence.md.
// Shorten only a clear approach. The original projectile still has to make contact in
// the physics scene. Never supply a hit, change a fuse or call a damage callback.
internal static partial class InstantHit
{
    private static bool _physicalPatched;

    internal static void PatchPhysical()
    {
        if (_physicalPatched) return;
        const string owner = "gra.assist.instantphysical", tag = "INSTANT_PHYSICAL_PATCH";
        const string label = "ThrowByPowerCartoon.HitTargetCtrl/1";
        try
        {
            var method = HookGuard.Resolve(typeof(PhysicalRound), "HitTargetCtrl", "CSkillBase");
            string reason = method == null ? "missing" : HookGuard.Reject(method, label, tag);
            var args = method?.GetParameters();
            if (reason != null || method.IsStatic || method.ReturnType != typeof(bool) ||
                args == null || args.Length != 1 || args[0].Name != "skill" ||
                args[0].ParameterType != typeof(PhysicalCast) || !HookGuard.Claim(method, owner))
            {
                Plugin.Heartbeat(tag, "0/1 " + label + " reason=" + (reason ?? "signature-or-claim"));
                return;
            }
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var before = typeof(InstantHit).GetMethod(nameof(PhysicalBefore), flags)
                ?? throw new MissingMethodException(nameof(PhysicalBefore));
            var after = typeof(InstantHit).GetMethod(nameof(PhysicalAfter), flags)
                ?? throw new MissingMethodException(nameof(PhysicalAfter));
            new Harmony(owner).Patch(method, prefix: new HarmonyMethod(before), postfix: new HarmonyMethod(after));
            _physicalPatched = true;
            Plugin.Heartbeat(tag, "1/1 " + label + " rva=" + HookGuard.RvaText(method));
        }
        catch (Exception e) { Plugin.Heartbeat(tag, "0/1 " + label + " " + e.GetType().Name + " " + e.Message); }
    }

    // Exact (weapon, cast, local slot). 9500 is the actual release from 949910.
    // 940401 has a separate correction window. 980105 is a later effect and 103205 a reload.
    private static bool PhysicalRoute(int sid, int skill, int slot) =>
        InstantRoutes.Resolve(sid, skill, slot) == InstantPath.Physical;

    // The Shark's native correction takes 1, 2 or 6 checks. No Unity/IL2CPP
    // object is retained. Consume a pending entry before checking any condition;
    // an interrupted sequence cannot re-arm a grenade already in flight.
    private readonly record struct SharkStep(IntPtr Bullet, IntPtr Cast, IntPtr Target, int Victim,
        int Item, int Epoch, int Frame, int Index, int Total, float Deadline, float Radius,
        Vector3 Origin, Vector3 Last, float Travel);
    private static readonly List<SharkStep> SharkSteps = new();

    private static SharkStep TakeSharkStep(IntPtr bullet)
    {
        int frame = Time.frameCount, epoch = Plugin.LevelEpoch;
        SharkStep previous = default;
        for (int i = SharkSteps.Count - 1; i >= 0; --i)
        {
            var step = SharkSteps[i];
            bool valid = epoch == step.Epoch && (uint)(frame - step.Frame) <= 1;
            if (valid && step.Bullet != bullet) continue;
            SharkSteps.RemoveAt(i);
            if (valid) previous = step;
        }
        return previous;
    }

    private static void PhysicalBefore(PhysicalRound __instance, PhysicalCast skill, ref IntPtr __state)
    {
        __state = IntPtr.Zero;
        try
        {
            if (!_physicalPatched || !Active)
            {
                if (SharkSteps.Count != 0) SharkSteps.Clear();
                return;
            }
            var round = __instance;
            if (HookGuard.InGameCall || round == null || skill == null || !skill.IsCtrl ||
                skill.IsCloned || skill.isOver || round.isCtrlOver || round.hitTimes != 0) return;
            if (round.m_hitOver)
            {
                if (round.m_waitTime != Time.time + round.m_lifeTime ||
                    !SamePhysicalPoint(round.m_checkStart, round.m_final)) return;
            }
            else if (skill.SkillID != 9404 || round.m_SID != 1 || round.m_hascorrect) return;
            __state = GameApi.Ptr(round.m_bullet);
        }
        catch (Exception e) { Error(e); }
    }

    private static void PhysicalAfter(PhysicalRound __instance, PhysicalCast skill, bool __result, IntPtr __state)
    {
        try
        {
            if (__state == IntPtr.Zero) return;
            var round = __instance;
            int id = skill.SkillID, slot = round.m_SID;
            bool shark = id == 9404 && slot == 1;
            // These separate wave nodes have no timer action. Keep their own flight budget,
            // including when the pierced target costs less than one penetration.
            bool wave = id is 9697 or 9794 or >= 9608 and <= 9612;
            SharkStep prior = shark ? TakeSharkStep(__state) : default;
            if (__result || !Active || HookGuard.InGameCall || !skill.IsCtrl || skill.IsCloned ||
                skill.isOver || round.isCtrlOver || round.hitTimes != 0 ||
                GameApi.Ptr(round.m_bullet) != __state) return;

            // Enable stores both values just before the initial Active / Update.
            float life = round.m_lifeTime, deadline = round.m_waitTime, clock = Time.time;
            Vector3 launch = round.m_checkStart, start = round.m_final;
            if (!Positive(life) || !Positive(deadline - clock) || !Ballistics.Finite(start) ||
                !Ballistics.Finite(launch) || !SamePhysicalPoint(launch, round.m_start) ||
                !SamePhysicalPoint(launch, round.startPos) ||
                !ShotControl.Allowed() || !NoSpreadGate.IsLocal(skill, out _)) return;
            int index = round.cornowcnt, total = round.cormaxcnt, pierce = round.m_pierce;
            float now = Time.realtimeSinceStartup;
            if (shark)
            {
                if (round.m_hitOver || round.m_hitStaticOver || pierce != 0 || round.m_changeRadius != 0.7f ||
                    total is not (1 or 2 or 6) || index < 1 || index > total ||
                    round.m_hascorrect != (index == total) || (life != 3f && life != 60f)) return;
                if (index == 1)
                {
                    if (deadline != clock + life || prior.Bullet != IntPtr.Zero) return;
                }
                else if (prior.Bullet != __state || prior.Cast != GameApi.Ptr(skill) ||
                    prior.Index + 1 != index || prior.Total != total || prior.Deadline != deadline ||
                    !SamePhysicalPoint(prior.Origin, launch)) return;
            }
            else if (!round.m_hitOver || !round.m_hascorrect ||
                round.m_changeRadius != (id == 9611 && slot == 2 ? 0.1f : 0f) ||
                deadline != clock + life || !SamePhysicalPoint(launch, start)) return;
            if (skill.WeaponSID != 0 && !PhysicalRoute(skill.WeaponSID, id, slot)) return;
            if (pierce < 0 || round.UsePreHit || ((PhysicalBase)round).UsePreHit ||
                round.Pause || round.m_ManualEnd || round.NeedRebound || round.m_isSectorRay ||
                round.sectorRayTrigger != null || round.m_ignoreShield || round.m_ignorePetrochemical ||
                (int)round.m_targetType != Enemy || (int)round.m_hitOverType != 0 ||
                round.m_hitFallAcc != 0f || round.hasBreakWind)
            { Skip("physical-special", now); return; }

            var body = round.m_rigidbody;
            var trigger = round.grenadeTrigger;
            var bullet = round.m_bullet;
            var root = bullet?.m_Bullet;
            if (!GameApi.Alive(body) || !GameApi.Alive(root) || !GameApi.Alive(trigger) ||
                body.isKinematic || !trigger.isActiveAndEnabled || !root.gameObject.activeInHierarchy ||
                GameApi.Ptr(root) != GameApi.Ptr(body.transform) ||
                GameApi.Ptr(root) != GameApi.Ptr(trigger.transform) ||
                !SamePhysicalPoint(start, root.position) ||
                round.m_Hits?.Count != 0 || round.m_allhitorstaticinfo?.Count != 0 ||
                trigger.m_tiggerID != 0 || trigger.m_collisionPos.sqrMagnitude != 0f ||
                trigger.m_HitInfo?.Count != 0 || trigger.m_weaknessHitInfo?.Count != 0 ||
                trigger.NearHitInfo?.Count != 0 || trigger.FarHitInfo?.Count != 0 || trigger.hitCollders?.Count != 0)
            { Skip("physical-body", now); return; }

            // Magazine casts, fire wheels and sword waves start at camera center. Validate
            // the player's actual muzzle too. The crane already starts at its own muzzle.
            Vector3 muzzle = launch;
            if (id is 9190 or 9198 or 9699 or 9697 or >= 9608 and <= 9612)
            {
                var gun = skill.MuzzleTran;
                if (!GameApi.Alive(gun)) { Skip("physical-muzzle", now); return; }
                muzzle = gun.position;
            }
            Vector3 velocity = body.velocity;
            float speed = velocity.magnitude, dt = Time.fixedDeltaTime;
            float spent = shark ? index == 1 ? (start - launch).magnitude :
                prior.Travel + (start - prior.Last).magnitude : 0f;
            float remaining = MathF.Min(life, deadline - clock);
            float range = global::SkillBolt.CArgBase.GetWeaponAttDis(skill);
            float budget = MathF.Min(range - spent, speed * remaining);
            if (!Positive(dt) || !Positive(speed) || !Positive(range) || !Positive(budget) || dt >= remaining)
            { Skip("physical-budget", now); return; }
            int mask = ShotControl.ProjectileMask | trigger.m_rayMask;
            if (trigger.sphereRaycastCheckSpecialQingYanLayer) mask |= 1 << 9;
            if (!PlanCore(skill, round.SkillObj, start, muzzle, budget, mask, now, slot, InstantPath.Physical,
                          out var plan, out var hit))
                return;
            if (!PhysicalRoute(plan.Sid, plan.Skill, slot) || plan.Skill != id ||
                plan.Item <= 0 || plan.Item != skill.Weapon)
            { Skip("physical-route", now); return; }

            var target = hit.collider;
            int victim = plan.Solution.TargetId;
            if (!HitZones.Live(target) || !GameApi.Alive(hit.transform) ||
                global::GrenadeTrigger.GetGameObjectID(hit.transform) != victim ||
                !Positive(hit.distance) || hit.distance > budget || !Ballistics.Finite(hit.point))
            { Skip("physical-contact", now); return; }
            if (shark)
            {
                var sphere = round.m_sphereCollider;
                float initialRadius = trigger.farRadius;
                if (!Positive(initialRadius) || !HitZones.Live(sphere) || sphere.radius != initialRadius ||
                    (index > 1 && (prior.Target != plan.Solution.ObjPtr || prior.Victim != victim ||
                     prior.Item != plan.Item || prior.Radius != initialRadius))) return;
                if (index < total)
                {
                    if (SharkSteps.Count >= 256) return;
                    SharkSteps.Add(new SharkStep(__state, GameApi.Ptr(skill), plan.Solution.ObjPtr, victim,
                        plan.Item, Plugin.LevelEpoch, Time.frameCount, index, total, deadline, initialRadius,
                        launch, start, spent));
                    return;
                }
            }
            else if (wave)
            {
                if (pierce != 99 || body.useGravity || body.drag != 0f ||
                    round.m_TriggerAct != null || round.m_EndAct != null)
                { Skip("wave-special", now); return; }
            }
            else
            {
                // A zero count can terminate. One can continue when the victim costs zero.
                int cost = round.GetVictimPierceCost(skill, victim, false, false);
                if (cost != -1 && (cost < 0 || cost < pierce)) { Skip("physical-pierce", now); return; }
            }
            if (!PhysicalEnvelope(root, body, round.m_sphereCollider, trigger, start, ref mask, out float radius) ||
                !PhysicalApproach(start, plan.Check, hit, target, body, radius, speed * dt, mask, out var position))
            { Skip("physical-clearance", now); return; }

            float newDeadline = deadline;
            if (wave)
            {
                // Only the remaining *flight* of this straight, unfused round gets shorter.
                // Don't give it the skipped distance a second time after it hits the first enemy.
                float tail = (budget - (position - start).magnitude) / speed;
                newDeadline = clock + tail;
                if (!Positive(tail) || tail < dt || !(newDeadline < deadline) ||
                    newDeadline <= clock || round.m_waitTime != deadline) return;
                if (newDeadline - clock > tail) newDeadline = MathF.BitDecrement(newDeadline);
                if (newDeadline - clock < dt) return;
            }

            // No pending write crosses a frame or a pooled instance. A failed write must
            // leave the original shot intact. Commit position last.
            int epoch = Plugin.LevelEpoch;
            var oldRotation = root.rotation;
            var rotation = Quaternion.LookRotation(plan.Check, Vector3.up);
            if (!PhysicalRotationFinite(oldRotation) || !PhysicalRotationFinite(rotation) ||
                !Active || !ShotControl.Allowed() || !ShotControl.Registered(plan.Solution) ||
                !SamePhysicalPoint(start, root.position) || !PhysicalOwns(round, body, bullet, root)) return;
            try
            {
                if (wave) round.m_waitTime = newDeadline;
                root.rotation = rotation;
                body.velocity = plan.Check * speed;
                root.position = position;
            }
            catch
            {
                if (epoch == Plugin.LevelEpoch && PhysicalOwns(round, body, bullet, root))
                {
                    try { if (wave && round.m_waitTime == newDeadline) round.m_waitTime = deadline; }
                    catch (Exception e) { Error(e); }
                    try { root.position = start; } catch (Exception e) { Error(e); }
                    try { body.velocity = velocity; } catch (Exception e) { Error(e); }
                    try { root.rotation = oldRotation; } catch (Exception e) { Error(e); }
                }
                throw;
            }
            plan = plan with { During = speed, Step = (position - start).magnitude };
            Applied(in plan, now, -1, pierce, speed, shark ? "physical-shark" : wave ? "physical-wave" : "physical");
        }
        catch (Exception e) { Error(e); }
    }

    private static bool PhysicalOwns(PhysicalRound round, Rigidbody body, global::SkillBolt.CBullet bullet, Transform root) =>
        GameApi.Alive(round) && GameApi.Alive(bullet) && GameApi.Alive(root) && GameApi.Alive(body) &&
        GameApi.Ptr(round.m_bullet) == GameApi.Ptr(bullet) && GameApi.Ptr(bullet.m_Bullet) == GameApi.Ptr(root) &&
        GameApi.Ptr(round.m_rigidbody) == GameApi.Ptr(body);

    private static bool SamePhysicalPoint(Vector3 a, Vector3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

    private static bool PhysicalRotationFinite(Quaternion q) =>
        Ballistics.Finite(q.x) && Ballistics.Finite(q.y) && Ballistics.Finite(q.z) && Ballistics.Finite(q.w);

    // A projectile can have a second inner collider. Bound every live shape around
    // the original center, including its offset, before permitting any rotation.
    private static bool PhysicalEnvelope(Transform root, Rigidbody body, SphereCollider sphere,
        global::GrenadeTrigger trigger, Vector3 start, ref int mask, out float radius)
    {
        radius = MathF.Max(trigger.farRadius, trigger.m_staticRadius);
        if (trigger.sphereRaycast) radius = MathF.Max(radius, trigger.nearRadius);
        if (trigger.hasWeaknessRay) radius = MathF.Max(radius, trigger.WeaknessRayRadius);
        var shapes = root.GetComponentsInChildren<Collider>();
        if (shapes == null || !Positive(radius)) return false;
        int layers = 0;
        for (int i = 0; i < shapes.Length; i++)
        {
            var shape = shapes[i];
            if (shape == null || !shape.enabled) continue;
            if (!HitZones.Live(shape) || GameApi.Ptr(shape.attachedRigidbody) != GameApi.Ptr(body)) return false;
            int layer = shape.gameObject.layer;
            if ((uint)layer >= 32) return false;
            if ((layers & (1 << layer)) == 0)
            {
                layers |= 1 << layer;
                mask |= PhysicalLayers(layer);
            }
            var bounds = shape.bounds;
            var e = bounds.extents;
            float size = GameApi.Ptr(shape) == GameApi.Ptr(sphere) ?
                MathF.Max(e.x, MathF.Max(e.y, e.z)) : e.magnitude;
            if (!Positive(size)) return false;
            radius = MathF.Max(radius, (bounds.center - start).magnitude + size);
        }
        return layers != 0 && Positive(radius);
    }

    private static int _physicalFrame = -1, _physicalLayer, _physicalMask, _physicalEpoch;
    private static int PhysicalLayers(int layer)
    {
        int frame = Time.frameCount, epoch = Plugin.LevelEpoch;
        if (frame == _physicalFrame && epoch == _physicalEpoch && layer == _physicalLayer) return _physicalMask;
        int mask = 0;
        for (int i = 0; i < 32; i++)
            if (!Physics.GetIgnoreLayerCollision(layer, i)) mask |= 1 << i;
        _physicalFrame = frame;
        _physicalEpoch = epoch;
        _physicalLayer = layer;
        return _physicalMask = mask;
    }

    private static bool PhysicalApproach(Vector3 start, Vector3 dir, RaycastHit hit, Collider target,
        Rigidbody body, float radius, float step, int mask, out Vector3 position)
    {
        position = default;
        if (!Positive(step) || !Ballistics.Finite(dir) || hit.distance <= step) return false;
        const QueryTriggerInteraction triggers = QueryTriggerInteraction.Collide;
        // SphereCast can ignore a collider containing the origin. Exempt only this
        // projectile's own shapes, never a wall or a shield touching its muzzle.
        if (Physics.CheckSphere(start, radius, mask, triggers))
        {
            var overlap = Physics.OverlapSphere(start, radius, mask, triggers);
            if (overlap == null || overlap.Length == 0) return false;
            for (int i = 0; i < overlap.Length; i++)
                if (overlap[i] == null || GameApi.Ptr(overlap[i].attachedRigidbody) != GameApi.Ptr(body)) return false;
        }
        if (!Physics.SphereCast(start, radius, dir, out var first, hit.distance, mask, triggers) ||
            !Positive(first.distance) || first.distance > hit.distance ||
            GameApi.Ptr(first.collider) != GameApi.Ptr(target)) return false;

        // Prefer a full native step to the measured point. For a large projectile the
        // surface can be farther from the point than one step. Leave half a step to it.
        float advance = hit.distance - step;
        if (advance >= first.distance) advance = first.distance - step * 0.5f;
        if (!Positive(advance) || advance >= first.distance) return false;
        position = start + dir * advance;
        float moved = (position - start).magnitude;
        return Ballistics.Finite(position) && Positive(moved) && moved < first.distance &&
            !Physics.CheckSphere(position, radius, mask, triggers);
    }
}

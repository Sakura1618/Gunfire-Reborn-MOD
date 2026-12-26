using System;
using UnityEngine;
using RayCartoon = SkillBolt.RayCastCartoon;

namespace GRAssist;

/// <summary>
/// 子弹瞬击. Resolve only audited weapon shots using a fresh, unobstructed weak point.
/// Native gameplay still owns contact, damage, timings and effects. See instant-catalog-053-evidence.md.
/// </summary>
internal static partial class InstantHit
{
    private const int Normal = 0, Laser = 2, OneDistance = 4, Penetration = 5;
    private const int All = 0, Enemy = 1, AllExceptSelf = 3; // GO_ENUM.OBJ_TYPE
    private static bool _armed;
    private static int _epoch = -1, _applies, _skips;
    private static float _nextApply, _nextSkip;
    private static string _status;
    private static int _stateLines;
    // Render callbacks may only read this managed timestamp, never the game clock.
    private static long _lastAppliedUntil, _hintUntil;
    internal enum Hint { Ready, Triggered, NoProjectile, Secondary, Blocked, NoWeak, Range }
    private static volatile Hint _weaponHint, _shotHint;
    private static int _weaponSid;
    internal static Hint Feedback => RecentlyApplied ? Hint.Triggered :
        _weaponHint == Hint.NoProjectile ? Hint.NoProjectile :
        Environment.TickCount64 < System.Threading.Volatile.Read(ref _hintUntil) ? _shotHint : _weaponHint;
    internal static bool RecentlyApplied =>
        Environment.TickCount64 < System.Threading.Volatile.Read(ref _lastAppliedUntil);

    private static void ResetFeedback()
    {
        System.Threading.Volatile.Write(ref _lastAppliedUntil, 0L);
        System.Threading.Volatile.Write(ref _hintUntil, 0L);
        _weaponHint = _shotHint = Hint.Ready;
    }

    private static void RefreshWeapon()
    {
        // Optional HUD only. A failed inventory read must never prevent a shot from running.
        int sid = 0;
        try { if (DualWield.DeputyId == 0) sid = global::HeroEquipWeapon.CurWeaponSid; }
        catch { }
        if (_weaponSid != sid || _epoch != Plugin.LevelEpoch) ResetFeedback();
        _weaponSid = sid;
        _weaponHint = sid switch
        {
            1415 or 1606 => Hint.NoProjectile,
            1312 or 1601 or 1602 or 1603 => Hint.Secondary,
            _ => Hint.Ready
        };
    }

    // The shared selector reads this immediately after Tick. No Unity calls from a status reader.
    internal static bool Active
    {
        get
        {
            try
            {
                return _armed && Plugin.InLevel && _epoch == Plugin.LevelEpoch &&
                    Settings.Enabled.Value && Settings.InstantHit.Value;
            }
            catch { return false; }
        }
    }

    internal static void Tick()
    {
        _armed = false;
        try
        {
            if (!Settings.Enabled.Value || !Settings.InstantHit.Value) { _status = null; return; }
            bool any = BulletTracking.Patched || _tracePatched || _stepHooks > 0 || _beamPatched ||
                _physicalPatched || _water || _needles || _hover || _arrows || SilentAim.Patched;
            string reason = any ? ShotControl.BlockReason() : "unpatched";
            if (reason == null && !global::HeroCtrlMgr.HeroLive()) reason = "hero-unavailable";
            if (reason == null && !LocalRun.Solo()) reason = "not-solo";
            if (reason == null) RefreshWeapon();
            _epoch = Plugin.LevelEpoch;
            _armed = reason == null;
            string state = reason ?? "ready";
            if (_status != state && _stateLines < 80)
            {
                _status = state;
                _stateLines++;
                Plugin.Heartbeat("INSTANT_STATE", $"state={state} epoch={_epoch}");
            }
        }
        catch (Exception e) { Error(e); }
        finally
        {
            if (!_armed)
            {
                ResetFeedback();
                if (SharkSteps.Count > 0) SharkSteps.Clear();
            }
        }
    }

    // Harmony __state lives for exactly one invocation, including nested casts. Never keep a ray
    // proxy across frames or try to restore a pooled cartoon after a scene transition.
    internal struct SpeedChange
    {
        internal IntPtr Bullet;
        internal int Epoch;
        internal float Before, During;
    }

    // Called only at the check start, before tracking can steer. A miss leaves other features alone.
    internal static bool TryApply(RayCartoon ray, object skill, IntPtr bullet, Vector3 start, float speed,
        float now, ref SpeedChange change)
    {
        try
        {
            if (!Active || bullet == IntPtr.Zero) return false;
            if (ray.UsePreHit) return Skip("pre-hit", now);
            int mode = (int)ray.m_extCheck;
            int targetType = (int)ray.m_targetType;
            int pierce = ray.m_pierce;
            // UpdateCheckRay tests != 0. A piercing modifier of zero does not tell us this count.
            if (pierce == 0) return Skip("zero-pierce", now);
            float radius = ray.m_radius;
            // Penetration still runs the game's own hit filtering and pierce consumption.
            int skillId = skill is global::SkillBolt.CSkillBase cast ? cast.SkillID : 0;
            bool nativeLaser = skillId == 9592 && ray.m_SID == 5;
            if (nativeLaser ? mode != Laser || radius <= 0f || targetType != Enemy :
                mode != Normal && mode != OneDistance && !(mode == Penetration &&
                    (skillId == 9217 && ray.m_SID == 1 || skillId == 9503 && ray.m_SID == 3)))
                return Skip("special-mode", now);
            if ((targetType != All && targetType != Enemy && targetType != AllExceptSelf) ||
                !Ballistics.Finite(radius) || radius < 0f || ray.NeedRebound || ray.m_ignoreStatic)
                return Skip("special", now);

            if (!PlanStep(skill, ray, InstantPath.Ray, start, ray.m_showbulletnowpos, speed,
                    ray.m_distance, mode, ShotControl.ProjectileMask, now, out var plan)) return false;
            float during = plan.During;
            // Set only the outgoing directions. The game owns further flight and can itself update
            // the show direction on impact. Leave the close-check visual path to UpdateRay.
            bool independent = !ray.show_close_check;
            Vector3 oldCheck = ray.m_checkbulletattdir, oldShow = ray.m_showbulletattdir;
            if (!Ballistics.Finite(oldCheck) || oldCheck.sqrMagnitude < 1e-6f) return Skip("no-dir", now);
            try
            {
                ray.m_checkbulletattdir = plan.Check;
                if (independent) ray.m_showbulletattdir = plan.Show;
                if (during != speed)
                {
                    change = new SpeedChange { Bullet = bullet, Epoch = _epoch, Before = speed, During = during };
                    ray.m_speed = during;
                }
            }
            catch
            {
                Restore(ray, change);
                try { ray.m_checkbulletattdir = oldCheck; } catch (Exception e) { Error(e); }
                try { if (independent) ray.m_showbulletattdir = oldShow; } catch (Exception e) { Error(e); }
                throw;
            }
            // The first two Split Gun stages stop at 1 m and 3 m. Their End callbacks own the
            // next round. A completed short stage is not yet a weak-spot check.
            if (plan.Distance <= ray.m_distance) Applied(in plan, now, mode, pierce, speed, "ray");
            return true;
        }
        catch (Exception e) { Error(e); return false; }
    }

    private readonly record struct ShotPlan(AimSolution Solution, Vector3 Check, Vector3 Show,
        float During, float Distance, float Step, int Sid, int Sub, Vector3 Point, int Item, int Skill, int Node);

    private static bool SamePoint(Vector3 a, Vector3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

    // The actual owner and live item matter: a skill, chain proc or recalled projectile can run
    // while a completely different gun is equipped. Never select a route from weapon name alone.
    private static bool Weapon(object skill, object owner, AimSolution sol, int node, float now,
        out int item, out int sid, out int sub, out int skillId)
    {
        skillId = 0;
        if (!NoSpreadGate.TryRangedWeapon(skill, out item, out sid, out sub, out int caster,
                out bool ctrl, out string why, instantNode: node)) return Skip(why ?? "not-player-weapon", now);
        IntPtr cast = GameApi.Ptr(skill);
        if (!ctrl || caster == 0 || cast == IntPtr.Zero || GameApi.Ptr(owner) != cast ||
            skill is not global::SkillBolt.CSkillBase s || s.IsCloned || s.isOver ||
            (s.WeaponSID != 0 && s.WeaponSID != sid) || item <= 0 ||
            (item != BulletSpeed.MainItem && item != DualWield.DeputyId))
            return Skip("not-player-cast", now);
        var hero = global::HeroEquipWeapon.HeroObj;
        if (!GameApi.Alive(hero) || hero.ObjectID != caster || caster == sol.TargetId ||
            !global::HeroCtrlMgr.HeroLive() || !LocalRun.Solo()) return Skip("not-solo-hero", now);
        skillId = s.SkillID;
        return true;
    }

    private static bool PlanStep(object skill, global::SkillBolt.CCartoonBase cartoon, InstantPath path,
        Vector3 start, Vector3 muzzle, float speed, float budget, int mode, int mask, float now, out ShotPlan plan)
    {
        plan = default;
        if (cartoon == null || cartoon.Pause || cartoon.m_ManualEnd ||
            !Positive(Time.deltaTime) || !Ballistics.Finite(speed) || (mode is not (OneDistance or Laser) && speed <= 0f))
            return Skip("range-or-step", now);
        bool splitting = path == InstantPath.Ray && mode == Normal && cartoon.m_SID is 1 or 2 &&
            skill is global::SkillBolt.CSkillBase cast && cast.SkillID == 9201;
        float limit = splitting ? global::SkillBolt.CArgBase.GetWeaponAttDis((global::SkillBolt.CSkillBase)skill) : budget;
        if (!PlanCore(skill, cartoon.SkillObj, start, muzzle, limit, mask, now, cartoon.m_SID, path,
                      out var shot, out _)) return false;
        if (mode is OneDistance or Laser)
        {
            // The engine already sweeps the entire range, even when the speed field is zero.
            plan = shot with { During = speed, Step = budget };
            return true;
        }
        return Step(in shot, speed, MathF.Min(shot.Distance, budget), budget, now, out plan);
    }

    private static bool Step(in ShotPlan shot, float speed, float distance, float budget, float now, out ShotPlan plan)
    {
        return StepForTime(in shot, speed, distance, budget, Time.deltaTime, now, out plan);
    }

    private static bool StepForTime(in ShotPlan shot, float speed, float distance, float budget, float dt, float now,
        out ShotPlan plan)
    {
        plan = default;
        if (!Positive(dt) || !Positive(speed) || !Positive(distance) || !Positive(budget) || distance > budget)
            return Skip("range-or-step", now);
        float during = speed, step = speed * dt;
        if (!Positive(step)) return Skip("invalid-step", now);
        if (step < distance)
        {
            during = distance / dt;
            if (!Positive(during)) return Skip("invalid-speed", now);
            // Division followed by multiplication can round a boundary shot past its range.
            if (during * dt > budget) during = MathF.BitDecrement(during);
            step = during * dt;
            if (!Positive(step) || step > budget) return Skip("invalid-step", now);
        }
        plan = shot with { During = during, Step = step };
        return true;
    }

    private static bool PlanCore(object skill, object owner, Vector3 start, Vector3 muzzle,
        float maxDistance, int mask, float now, int node, InstantPath path, out ShotPlan plan, out RaycastHit hit)
    {
        plan = default;
        hit = default;
        var sol = Plugin.AimSolutionNow;
        if (sol == null || !sol.Fresh(now) || sol.Objective != ZhuLongTargets.Kind.None ||
            sol.Part != "weak" || !sol.Visible || !sol.LosClear) return Skip("no-visible-weak", now);
        if (!Weapon(skill, owner, sol, node, now, out int item, out int sid, out int sub, out int skillId)) return false;
        if (path == InstantPath.None || InstantRoutes.Resolve(sid, skillId, node) != path)
            return SkipRoute(sid, skillId, node, path, now);
        var obj = sol.Obj;
        if (!ShotControl.Registered(sol)) return Skip("target-changed", now);
        var props = obj.playerProp;
        var root = obj.gameTrans;
        if (props == null || props.Dead != 0 || !GameApi.Alive(root) || !sol.Anchor.TryEval(out var point))
            return Skip("lost-weak", now);
        float range = Settings.AimMaxRange.Value;
        Vector3 to = point - start;
        float distance = to.magnitude;
        if (!Positive(range) || !Positive(maxDistance) || !Positive(sol.Distance) ||
            !Positive(distance) || distance < 0.05f || !Ballistics.Finite(muzzle)) return Skip("range-or-step", now);
        if (sol.Distance > range || distance > range || distance > maxDistance) return Skip("out-of-range", now);
        Vector3 check = to / distance;
        if (!WeakFirst(root, start, check, distance, mask, out hit)) return Skip("blocked-check", now);
        Vector3 show = check;
        if (!SamePoint(muzzle, start))
        {
            Vector3 visual = point - muzzle;
            float length = visual.magnitude;
            if (!Positive(length)) return Skip("invalid-muzzle", now);
            show = visual / length;
            if (!WeakFirst(root, muzzle, show, length, mask, out _)) return Skip("blocked-muzzle", now);
        }
        plan = new(sol, check, show, 0f, distance, distance, sid, sub, point, item, skillId, node);
        return true;
    }

    private static bool SkipRoute(int sid, int skill, int node, InstantPath path, float now)
    {
        // Don't build a diagnostic string for every pellet or every tick of an unhandled ability.
        if (now < _nextSkip) { _skips++; return false; }
        return Skip($"unmapped sid={sid} skill={skill} node={node} path={path}", now);
    }

    private static void Applied(in ShotPlan plan, float now, int mode, int pierce, float speed, string path)
    {
        try
        {
            System.Threading.Volatile.Write(ref _hintUntil, 0L);
            System.Threading.Volatile.Write(ref _lastAppliedUntil, Environment.TickCount64 + 500);
            PullEngine.NoteShot(plan.Solution);
            _applies++;
            if (now >= _nextApply)
            {
                _nextApply = now + 1f;
                Plugin.Heartbeat("INSTANT_HIT", $"apply={_applies} target={plan.Solution.TargetId} sid={plan.Sid} sub={plan.Sub} skill={plan.Skill} node={plan.Node} " +
                    $"dist={plan.Distance:F2}m ext={mode} pierce={pierce} speed={speed:F1} step={plan.Step:F2}m path={path}");
            }
        }
        catch (Exception e) { Error(e); }
    }

    private static bool Positive(float value) => value > 0f && Ballistics.Finite(value);

    private static bool WeakFirst(Transform root, Vector3 origin, Vector3 direction, float length,
        int mask, out RaycastHit hit)
    {
        hit = default;
        if (!Ballistics.Finite(direction) || !Physics.Raycast(origin, direction, out hit, length, mask))
            return false;
        var collider = hit.collider;
        return HitZones.Live(collider) && collider.transform.IsChildOf(root) &&
            HitZoneTags.Of(collider.tag) == HitZone.Weak;  // The tag can change between boss phases.
    }

    // Always run after a temporary write, even if the master switch or focus changed in the call.
    internal static void Restore(RayCartoon ray, SpeedChange change)
    {
        if (change.Bullet == IntPtr.Zero || Plugin.LevelEpoch != change.Epoch) return;
        try
        {
            if (GameApi.Ptr(ray.m_bullet) == change.Bullet && ray.m_speed == change.During)
                ray.m_speed = change.Before;
        }
        catch (Exception e) { Error(e); }
    }

    private static bool Skip(string reason, float now)
    {
        _skips++;
        var hint = reason switch
        {
            "blocked-check" or "blocked-muzzle" or "blocked-spiral" or "physical-clearance" => Hint.Blocked,
            "lost-weak" or "no-visible-weak" => Hint.NoWeak,
            "out-of-range" => Hint.Range,
            _ => Hint.Ready
        };
        if (hint != Hint.Ready && !RecentlyApplied)
        {
            _shotHint = hint;
            System.Threading.Volatile.Write(ref _hintUntil, Environment.TickCount64 + 750);
        }
        if (now >= _nextSkip)
        {
            _nextSkip = now + 3f;
            Plugin.Heartbeat("INSTANT_HIT_SKIP", $"reason={reason} n={_skips}");
        }
        return false;
    }

    private static void Error(Exception e)
    {
        try
        {
            if (Plugin.ShouldLog("INSTANT_HIT_ERR", 5.0))
                Plugin.Heartbeat("INSTANT_HIT_ERR", e.GetType().Name + " " + e.Message);
        }
        catch { }
    }
}

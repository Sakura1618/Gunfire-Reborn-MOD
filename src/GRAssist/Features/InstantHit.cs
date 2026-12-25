using System;
using UnityEngine;
using RayCartoon = SkillBolt.RayCastCartoon;

namespace GRAssist;

/// <summary>Game thread only. An already flying round can outlive the aim solution or the active window.</summary>
internal static class ShotControl
{
    internal static bool Allowed()
    {
        try
        {
            return Settings.Enabled.Value && Plugin.InLevel && !Plugin.MenuOpen && !Plugin.ShopOpen && !Plugin.CapturedInput &&
                Plugin.SafeFocused() && Time.timeScale > 0f && !global::PCPauseManager.IsShowPausePanel &&
                !global::HeroCameraName.HeroCameraManager.InCG && !Extra.HeroDead;
        }
        catch { return false; }
    }

    // A target may leave the registry between selection and shot creation.
    internal static bool Registered(AimSolution sol)
    {
        try
        {
            if (sol.ObjPtr == IntPtr.Zero || GameApi.Ptr(sol.Obj) != sol.ObjPtr ||
                GameApi.Ptr(global::NewPlayerManager.GetPlayer(sol.TargetId)) != sol.ObjPtr ||
                sol.Obj.ObjectID != sol.TargetId) return false;
            var props = sol.Obj.playerProp;
            return props == null || props.Dead == 0;
        }
        catch { return false; }
    }
}

/// <summary>
/// 子弹瞬击. One original HitTargetCtrl call from the original check position, with enough travel to
/// reach the live weak spot. See docs/evidence/instant-hit-052-evidence.md for build 27663057.
/// </summary>
internal static class InstantHit
{
    private const int CheckMask = unchecked((int)0xC0111811); // RayCastCartoonMaskWithPower
    private const int Normal = 0, OneDistance = 4;
    private const int All = 0, Enemy = 1, AllExceptSelf = 3; // GO_ENUM.OBJ_TYPE
    private static bool _armed;
    private static int _epoch = -1, _applies, _skips;
    private static float _nextApply, _nextSkip;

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
            if (!BulletTracking.Patched || !Settings.Enabled.Value || !Settings.InstantHit.Value ||
                !ShotControl.Allowed() || !global::HeroCtrlMgr.HeroLive() || !LocalRun.Solo()) return;
            _epoch = Plugin.LevelEpoch;
            _armed = true;
        }
        catch (Exception e) { Error(e); }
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
            if ((mode != Normal && mode != OneDistance) ||
                (targetType != All && targetType != Enemy && targetType != AllExceptSelf) ||
                !Ballistics.Finite(radius) || radius < 0f || ray.NeedRebound || ray.m_ignoreStatic)
                return Skip("special", now);

            var sol = Plugin.AimSolutionNow;
            if (sol == null || !sol.Fresh(now) || sol.Objective != ZhuLongTargets.Kind.None ||
                sol.Part != "weak" || !sol.Visible || !sol.LosClear) return Skip("no-visible-weak", now);
            IntPtr cast = GameApi.Ptr(skill);
            if (!NoSpreadGate.IsLocalMainWeapon(skill, out _, out int sub, out int caster, out bool ctrl, out _) ||
                !ctrl || caster == 0 || cast == IntPtr.Zero || GameApi.Ptr(ray.SkillObj) != cast)
                return Skip("not-player-weapon", now);
            var hero = global::HeroEquipWeapon.HeroObj;
            if (!GameApi.Alive(hero) || hero.ObjectID != caster || caster == sol.TargetId ||
                !global::HeroCtrlMgr.HeroLive() || !LocalRun.Solo()) return Skip("not-solo-hero", now);

            var obj = sol.Obj;
            if (!ShotControl.Registered(sol)) return Skip("target-changed", now);
            var props = obj.playerProp;
            var root = obj.gameTrans;
            // No extrapolation, intercept lead or cached point when the weak collider has disappeared.
            if (props == null || props.Dead != 0 || !GameApi.Alive(root) || !sol.Anchor.TryEval(out var point))
                return Skip("lost-weak", now);

            float dt = Time.deltaTime, range = Settings.AimMaxRange.Value, budget = ray.m_distance;
            Vector3 to = point - start;
            float distance = to.magnitude;
            if (!Positive(dt) || !Positive(range) || !Positive(budget) || !Positive(sol.Distance) ||
                sol.Distance > range || !Positive(distance) || distance < 0.05f || distance > range ||
                distance > budget || !Ballistics.Finite(speed) || (mode == Normal && speed <= 0f))
                return Skip("range-or-step", now);

            float during = speed, step = mode == Normal ? speed * dt : budget;
            if (!Ballistics.Finite(step)) return Skip("invalid-step", now);
            if (step < distance)
            {
                during = distance / dt;
                if (!Positive(during)) return Skip("invalid-speed", now);
                // Division followed by multiplication can round a boundary shot past its range.
                if (during * dt > budget) during = MathF.BitDecrement(during);
                step = during * dt;
                if (!Positive(step) || step > budget) return Skip("invalid-step", now);
            }
            Vector3 check = to / distance;
            if (!WeakFirst(root, start, check, distance)) return Skip("blocked-check", now);

            Vector3 muzzle = ray.m_showbulletnowpos;
            if (!Ballistics.Finite(muzzle)) return Skip("invalid-muzzle", now);
            Vector3 show = check;
            if ((muzzle - start).sqrMagnitude > 0f)
            {
                Vector3 visual = point - muzzle;
                float length = visual.magnitude;
                if (!Positive(length)) return Skip("invalid-muzzle", now);
                show = visual / length;
                if (!WeakFirst(root, muzzle, show, length)) return Skip("blocked-muzzle", now);
            }

            // Set only the outgoing directions. The game owns further flight and can itself update
            // the show direction on impact. Leave the close-check visual path to UpdateRay.
            bool independent = !ray.show_close_check;
            Vector3 oldCheck = ray.m_checkbulletattdir, oldShow = ray.m_showbulletattdir;
            if (!Ballistics.Finite(oldCheck) || oldCheck.sqrMagnitude < 1e-6f) return Skip("no-dir", now);
            try
            {
                ray.m_checkbulletattdir = check;
                if (independent) ray.m_showbulletattdir = show;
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
            // Observability must never turn a completed write into a fall-through to tracking.
            try
            {
                PullEngine.NoteShot(sol);
                _applies++;
                if (now >= _nextApply)
                {
                    _nextApply = now + 1f;
                    Plugin.Heartbeat("INSTANT_HIT", $"apply={_applies} target={sol.TargetId} sub={sub} dist={distance:F2}m " +
                        $"ext={mode} pierce={pierce} speed={speed:F1} step={step:F2}m");
                }
            }
            catch (Exception e) { Error(e); }
            return true;
        }
        catch (Exception e) { Error(e); return false; }
    }

    private static bool Positive(float value) => value > 0f && Ballistics.Finite(value);

    private static bool WeakFirst(Transform root, Vector3 origin, Vector3 direction, float length)
    {
        if (!Ballistics.Finite(direction) || !Physics.Raycast(origin, direction, out var hit, length, CheckMask))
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

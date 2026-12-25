using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using Keys = UnityEngine.UI.PCHotKeyCtrl;

namespace GRAssist;

internal static partial class Flight
{
    private const int Capacity = 32;
    private const float Skin = 0.002f;
    private static Il2CppStructArray<RaycastHit> _hits;
    private static Il2CppReferenceArray<Collider> _overlaps;
    private static bool _hasAnchor;
    private static Vector3 _entry, _clear, _written;
    private static float Speed => Math.Clamp(Settings.FlightSpeed.Value, 1f, 80f);

    private static bool Plan(in Rig rig, int frame, out MovePlan plan)
    {
        plan = default;
        float dt = Time.deltaTime;
        if (!float.IsFinite(dt) || dt <= 0f || !float.IsFinite(Settings.FlightSpeed.Value)) return false;
        bool noClip = Settings.FlightNoClip.Value;
        if (!noClip && _hasAnchor && !ExitNoClip(rig)) return false;
        var from = rig.Root.position;
        var rotation = rig.Root.rotation;
        if (!Finite(from) || !Valid(rotation)) return false;

        if (_hasAnchor && !SamePosition(_written, from)) _hasAnchor = false;
        if (!_hasAnchor && !Clear(rig, from, rotation)) return false;
        plan = new MovePlan { Owner = _motor, Frame = frame, From = from, Target = from, NoClip = noClip };
        if (frame == _stepFrame) return true;
        int x = Axis(KeyCode.D, KeyCode.A), z = Axis(KeyCode.W, KeyCode.S);
        int y = (JumpHeld() ? 1 : 0) - (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl) ? 1 : 0);
        if (x == 0 && y == 0 && z == 0) return true;

        // Bound one hitch without building up a catch-up displacement.
        if (!Direction(x, y, z, out var direction)) return false;
        var delta = direction * (Speed * MathF.Min(dt, 0.1f));
        plan.Target = from + (noClip ? delta : Sweep(rig, from, rotation, delta, y == 0));
        return Finite(plan.Target);
    }

    private static void Apply(in Rig rig, in MovePlan plan)
    {
        // The game has consumed jump input and updated its grounding and state callbacks.
        // Replace its displacement, never add the flight delta to the game's own delta.
        var current = rig.Root.position;
        if (!Finite(current)) { Restore("bad-position"); return; }
        var target = plan.Target;
        // The original call can move a door or change the capsule. Check the final pose now.
        var rotation = rig.Root.rotation;
        if (!Valid(rotation)) { Restore("bad-rotation"); return; }
        bool clear = Clear(rig, target, rotation);
        if (!plan.NoClip && !clear)
        {
            if (SamePosition(plan.From, target) || !Clear(rig, plan.From, rotation))
            {
                Suspend("occupied");
                return;
            }
            target = plan.From;
        }
        if (current.x != target.x || current.y != target.y || current.z != target.z)
            rig.Kinematic.SetPosition(target, true);
        if (plan.NoClip)
        {
            if (!_hasAnchor)
            {
                _entry = _clear = plan.From;
                _hasAnchor = true;
            }
            _written = target;
            if (clear) _clear = target;
        }
        // Don't accumulate gravity or let an artificial flight speed launch the player on exit.
        rig.Hero.movement.velocity = default;
    }

    private static int Axis(KeyCode positive, KeyCode negative) =>
        (Input.GetKey(positive) ? 1 : 0) - (Input.GetKey(negative) ? 1 : 0);

    private static bool JumpHeld()
    {
        // Read existing singletons only. AddinJump registers both MoveJump and setting 266.
        // PCInputSystem.isJump() would consume the game's edge.
        int primary = Keys.m_instance?.MoveJump ?? 0;
        if (Held(primary)) return true;
        float second;
        try { second = global::Game.Utility.GetSecondKeySettingVal(266); }
        catch (Exception ex)
        {
            if (Plugin.ShouldLog("FLIGHT_BIND", 5.0))
                Plugin.Heartbeat("FLIGHT_BIND", "secondary unavailable " + ex.GetType().Name);
            second = 0f;
        }
        int secondary = float.IsFinite(second) ? (int)second : 0;
        if (secondary != primary && Held(secondary)) return true;
        if (primary > 511 || secondary > 511) return global::PCInputSystem.m_instance?.onPressJump == true;
        return primary <= 0 && secondary <= 0 && Held((int)KeyCode.Space);
    }

    private static bool Held(int key)
    {
        if (key == 510 || key == 511)
            return key == 510 ? Input.mouseScrollDelta.y > 0f : Input.mouseScrollDelta.y < 0f;
        if (key <= 0 || key > (int)KeyCode.Joystick8Button19) return false;
        if (key == (int)KeyCode.Space && NativeInput.IsSyntheticKeyDown(0x20)) return false;
        if (key == (int)KeyCode.Mouse0) return Binds.Down("Mouse0");
        if (key == (int)KeyCode.Mouse1) return Binds.Down("Mouse1");
        return Input.GetKey((KeyCode)key);
    }

    // Build a horizontal orthonormal basis, even at the camera's vertical singularity.
    private static bool Direction(int x, int y, int z, out Vector3 direction)
    {
        direction = new Vector3(0f, y, 0f);
        if (x == 0 && z == 0) return true;
        var camera = EspFeature.ViewCamera();
        if (!GameApi.Alive(camera)) return false;
        var view = camera.transform;
        if (!GameApi.Alive(view)) return false;
        var f = view.forward;
        float length = MathF.Sqrt(f.x * f.x + f.z * f.z);
        if (length < 0.0001f)
        {
            var right = view.right;
            f = new Vector3(-right.z, 0f, right.x);
            length = MathF.Sqrt(f.x * f.x + f.z * f.z);
        }
        if (!float.IsFinite(length) || length < 0.0001f) return false;
        float fx = f.x / length, fz = f.z / length;
        float scale = 1f / MathF.Sqrt(x * x + y * y + z * z);
        direction = new Vector3((fx * z + fz * x) * scale, y * scale, (fz * z - fx * x) * scale);
        return Finite(direction);
    }

    // Sweep the actual character capsule, including the game's collider filters. Slide
    // at most once, in XZ only. A ramp or sloped ceiling cannot add vertical velocity.
    private static Vector3 Sweep(in Rig rig, Vector3 from, Quaternion rotation, Vector3 delta, bool slide)
    {
        float length = MathF.Sqrt(delta.x * delta.x + delta.y * delta.y + delta.z * delta.z);
        if (!float.IsFinite(length) || length <= 0.000001f) return default;
        _hits ??= new Il2CppStructArray<RaycastHit>(Capacity);
        var unit = delta * (1f / length);
        int count = rig.Kinematic.CharacterCollisionsSweep(from, rotation, unit, length,
            out var hit, _hits, 0f, false);
        if (count == 0) return delta;
        float distance = hit.distance;
        if (count < 0 || count >= Capacity || !float.IsFinite(distance) || distance <= 0f) return default;
        var n = hit.normal;
        // Preserve the perpendicular clearance when approaching a wall obliquely.
        float approach = -(unit.x * n.x + unit.y * n.y + unit.z * n.z);
        if (!float.IsFinite(approach) || approach <= 0f) return default;
        var step = unit * Math.Clamp(distance - Skin / approach, 0f, length);
        if (!slide) return step;
        float norm = n.x * n.x + n.z * n.z;
        if (!float.IsFinite(norm) || norm < 0.000001f) return step;
        var rest = delta - step;
        float into = (rest.x * n.x + rest.z * n.z) / norm;
        if (into >= 0f) return step;
        var tangent = new Vector3(rest.x - into * n.x, 0f, rest.z - into * n.z);
        return step + Sweep(rig, from + step, rotation, tangent, false);
    }

    private static bool Clear(in Rig rig, Vector3 position, Quaternion rotation)
    {
        _overlaps ??= new Il2CppReferenceArray<Collider>(Capacity);
        return rig.Kinematic.CharacterCollisionsOverlap(position, rotation, _overlaps, 0f, false) == 0;
    }

    private static bool ExitNoClip(in Rig rig)
    {
        _hasAnchor = false;
        var current = rig.Root.position;
        if (!SamePosition(_written, current)) return true; // Never undo a game teleport.
        var rotation = rig.Root.rotation;
        if (!Valid(rotation)) return false;
        if (Clear(rig, current, rotation)) return true;
        var safe = _clear;
        if (!Clear(rig, safe, rotation))
        {
            safe = _entry;
            if (!Clear(rig, safe, rotation))
            {
                Plugin.Heartbeat("FLIGHT", "rollback skipped reason=occupied");
                return false;
            }
        }
        rig.Kinematic.SetPosition(safe, true);
        Plugin.Heartbeat("FLIGHT", "rollback=clear");
        return true;
    }

    private static bool SamePosition(Vector3 a, Vector3 b) =>
        MathF.Abs(a.x - b.x) < 0.00001f && MathF.Abs(a.y - b.y) < 0.00001f && MathF.Abs(a.z - b.z) < 0.00001f;

    private static bool Finite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    private static bool Valid(Quaternion q)
    {
        float norm = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
        return norm > 0.99f && norm < 1.01f;
    }
}

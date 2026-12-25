using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Body = KinematicCharacterController.KinematicCharacterMotor;
using Motor = HeroMoveState.HeroMoveMotor;
using Motion = global::CharacterMotionManager;
using State = HeroMoveState.AnimStates;

namespace GRAssist;

/// <summary>
/// Tick grants one local rig a short-lived flight permission. The game's motor still
/// runs its state machine. See docs/evidence/flight-052-evidence.md.
/// </summary>
internal static partial class Flight
{
    private static bool _patched, _inRun;
    private static int _epoch, _scene, _tickFrame = -1, _stepFrame = -1;
    private static IntPtr _motor, _body;
    internal static bool Active { get; private set; }

    internal static void Patch()
    {
        if (_patched) return;
        const string tag = "FLIGHT_PATCH", name = "HeroMoveMotor.UpdateFunction", owner = "gra.assist.flight";
        try
        {
            // Settings.Bind precedes Patch. A previous crash may have saved an armed toggle.
            // Only the mod setting is needed here. No scene, Unity or game reads at load.
            if (Settings.FlightEnabled.Value) Settings.FlightEnabled.Value = false;
            var method = HookGuard.Resolve(typeof(Motor), "UpdateFunction", "");
            string why = method == null ? "missing" : HookGuard.Reject(method, name, tag);
            if (why != null || !HookGuard.Claim(method, owner))
            {
                Plugin.Heartbeat(tag, "0/1 " + name + " reason=" + (why ?? "claimed"));
                return;
            }
            var prefix = typeof(Flight).GetMethod(nameof(BeforeMove), BindingFlags.Static | BindingFlags.NonPublic);
            var postfix = typeof(Flight).GetMethod(nameof(AfterMove), BindingFlags.Static | BindingFlags.NonPublic);
            new Harmony(owner).Patch(method, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
            _patched = true;
            Plugin.Heartbeat(tag, "1/1 " + name + " rva=" + HookGuard.RvaText(method));
        }
        catch (Exception ex) { Plugin.Heartbeat(tag, "0/1 " + ex.Message); }
    }

    internal static void Tick()
    {
        try
        {
            if (!_patched || !Settings.Enabled.Value || (_inRun && (!Plugin.InLevel || !SameScene())))
            {
                Restore(!_patched ? "unpatched" : !Settings.Enabled.Value ? "master-off" : "level-change");
                return;
            }
            if (!Settings.FlightEnabled.Value && _inRun) Restore("disabled");
            if (!Plugin.InLevel) return;
            if (Settings.FlightEnabled.Value && !_inRun) RememberScene();
            if (Blocked())
            {
                if (_motor != IntPtr.Zero && !LiveSolo()) Restore("not-live-solo");
                else Suspend("unavailable");
                return;
            }

            string key = Settings.FlightKey.Value;
            bool toggle = !string.IsNullOrWhiteSpace(key) && !Binds.IsMouseToken(key) && Binds.DownEdge(key);
            if (toggle && NativeInput.IsSyntheticKeyDown(0x20) &&
                Enum.TryParse(key.Trim(), true, out KeyCode code) && code == KeyCode.Space) toggle = false;
            if (!toggle && !Settings.FlightEnabled.Value) return;
            if (!LiveSolo())
            {
                Restore("not-live-solo");
                return;
            }
            if (global::HeroCameraName.HeroCameraManager.InCG || global::PCPauseManager.IsShowPausePanel)
            {
                Suspend("interaction");
                return;
            }
            if (toggle)
            {
                Settings.FlightEnabled.Value = !Settings.FlightEnabled.Value;
                Plugin.Heartbeat("FLIGHT", "toggle key=" + key + (Settings.FlightEnabled.Value ? " on" : " off"));
            }
            if (!Settings.FlightEnabled.Value) { Restore("disabled"); return; }
            if (!_inRun) RememberScene();

            if (!TryRig(out var rig)) { Suspend("no-rig"); return; }
            if (_motor != IntPtr.Zero && !Owns(rig)) { Restore("hero-change"); return; }
            if (!Controllable(rig.Hero) || !float.IsFinite(Settings.FlightSpeed.Value))
            {
                Suspend("no-control");
                return;
            }
            _tickFrame = Time.frameCount;
            if (!Active)
            {
                _motor = rig.Hero.Pointer;
                _body = rig.Kinematic.Pointer;
                Active = true;
                Plugin.Heartbeat("FLIGHT", $"on speed={Speed:F1} noclip={Settings.FlightNoClip.Value} epoch={_epoch}");
            }
            if (_hasAnchor && !Settings.FlightNoClip.Value && !ExitNoClip(rig))
                Restore("no-clear-point");
        }
        catch (Exception ex) { Fail("tick", ex); }
    }

    private static bool Blocked()
    {
        if (Plugin.CapturedInput || Plugin.MenuOpen || Plugin.ShopOpen || Plugin.ShopVisible || !Plugin.SafeFocused())
            return true;
        float scale = Time.timeScale;
        return !float.IsFinite(scale) || scale <= 0f;
    }

    private static bool LiveSolo() => LocalRun.Solo() && !Extra.HeroDead && global::HeroCtrlMgr.HeroLive();

    // Scope even a pending UI choice to the level where it was made.
    private static void RememberScene()
    {
        _epoch = Plugin.LevelEpoch;
        _scene = SceneManager.GetActiveScene().handle;
        _inRun = true;
    }

    private static bool SameScene() => Plugin.LevelEpoch == _epoch && SceneManager.GetActiveScene().handle == _scene;
    private static bool Owns(in Rig rig) => rig.Hero.Pointer == _motor && rig.Kinematic.Pointer == _body;

    // Keep the UI choice across temporary pauses. A completed run must not arm
    // no-clip on the next level, after death or when the master is turned back on.
    internal static void Restore(string reason)
    {
        Suspend(reason);
        _inRun = false;
        _motor = _body = IntPtr.Zero;
        try
        {
            if (Settings.FlightEnabled?.Value == true) Settings.FlightEnabled.Value = false;
        }
        catch (Exception ex) { Report("disarm", ex); }
    }

    private static void Suspend(string reason)
    {
        if (!Active) return;
        try
        {
            // Never invoke a cached proxy. Only roll back a position that still belongs
            // to this flight, and only on a live local rig in the same scene.
            if (_hasAnchor && Plugin.InLevel && SameScene() && LiveSolo() && TryRig(out var rig) && Owns(rig))
                ExitNoClip(rig);
        }
        catch (Exception ex) { Report("restore", ex); }
        finally
        {
            // Keep identity values across a pause to detect a respawn before re-arming.
            Active = false;
            _hasAnchor = false;
            _hits = null;
            _overlaps = null;
            Plugin.Heartbeat("FLIGHT", "off reason=" + reason);
        }
    }

    private readonly struct Rig
    {
        internal readonly Motor Hero;
        internal readonly Body Kinematic;
        internal readonly Transform Root;

        internal Rig(Motor hero, Body body, Transform root)
        {
            Hero = hero;
            Kinematic = body;
            Root = root;
        }
    }

    private static bool TryRig(out Rig rig)
    {
        rig = default;
        var hero = Motion.HMMJS;
        if (!GameApi.Alive(hero) || !GameApi.Alive(hero.movement)) return false;
        var controller = hero.controller;
        var root = hero.tr;
        if (!GameApi.Alive(controller) || !GameApi.Alive(root)) return false;
        var body = controller.Motor;
        if (!GameApi.Alive(body) || !GameApi.Alive(body.Capsule) || body.CollidableLayers.value == 0 ||
            body.Transform?.Pointer != root.Pointer || body.CharacterController?.Pointer != controller.Pointer)
            return false;
        rig = new Rig(hero, body, root);
        return true;
    }

    private static bool Controllable(Motor hero)
    {
        if (!hero.canControl || hero.beForce || hero.ForceMove || hero.IsAirJetFlight || hero.IsFlying ||
            hero.IsJumpAttack || hero.bePull || hero.waitForPull || hero.isForcePro || hero.thrustStarted ||
            Motion.IsForbidMove()) return false;
        // Yield to external displacement and to special movement states (dash, grappling, jets, etc.).
        var pending = hero.saveMoveV;
        return pending.x == 0f && pending.y == 0f && pending.z == 0f &&
            Motion.CurrentAnimState is State.Idle or State.Move or State.Jump or State.Back
                or State.SpeedUp or State.SpeedDown or State.SlowMove;
    }

    private struct MovePlan
    {
        internal IntPtr Owner;
        internal int Frame;
        internal Vector3 From, Target;
        internal bool NoClip;
    }

    // The game's Update can run on either side of Drive. Recheck the live rig and the
    // permission at the write, including any transition triggered by the original call.
    private static bool Allowed(int frame, out Rig rig)
    {
        rig = default;
        return (uint)(frame - _tickFrame) <= 1 && Plugin.InLevel && SameScene() &&
            Settings.Enabled.Value && Settings.FlightEnabled.Value && !Blocked() &&
            LiveSolo() &&
            !global::PCPauseManager.IsShowPausePanel && !global::HeroCameraName.HeroCameraManager.InCG &&
            TryRig(out rig) && Owns(rig) && Controllable(rig.Hero);
    }

    // A void prefix cannot suppress UpdateFunction. Keep its jump, land, animation,
    // controller contacts and per-frame cleanup even when hovering without input.
    private static void BeforeMove(Motor __instance, ref MovePlan __state)
    {
        __state = default;
        if (!Active) return;
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("flight"); return; }
        if (!HookGuard.EnterHook()) return;
        try
        {
            if (__instance == null || __instance.Pointer != _motor) return;
            int frame = Time.frameCount;
            if (!Allowed(frame, out var rig)) { Suspend("gate"); return; }
            if (!Plan(rig, frame, out var plan)) { Suspend("step-unavailable"); return; }
            __state = plan;
        }
        catch (Exception ex) { Fail("before", ex); }
        finally { HookGuard.ExitHook(); }
    }

    private static void AfterMove(Motor __instance, MovePlan __state)
    {
        if (!Active || __state.Owner != _motor || HookGuard.InGameCall) return;
        if (!HookGuard.EnterHook()) return;
        try
        {
            if (__instance == null || __instance.Pointer != _motor || Time.frameCount != __state.Frame ||
                !Allowed(__state.Frame, out var rig) || Settings.FlightNoClip.Value != __state.NoClip)
            {
                Suspend("post-gate");
                return;
            }
            Apply(rig, __state);
            _stepFrame = __state.Frame;
        }
        catch (Exception ex) { Fail("after", ex); }
        finally { HookGuard.ExitHook(); }
    }

    private static void Fail(string stage, Exception ex)
    {
        Restore("error");
        Report(stage, ex);
    }

    private static void Report(string stage, Exception ex)
    {
        if (Plugin.ShouldLog("FLIGHT_ERR", 5.0))
            Plugin.Heartbeat("FLIGHT_ERR", stage + " " + ex.GetType().Name + " " + ex.Message);
    }
}

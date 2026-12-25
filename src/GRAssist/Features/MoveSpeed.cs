using System;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.37.0 — 移速调节 (user: 「调整玩家移速的，可以调高或降低（无限轮回时有的移速buff会把玩家移速加的很高，导致跑酷关卡完全玩不了）」).
/// Evidence: docs/evidence/move-speed-evidence.md.
///
/// The hero's motor is <c>HeroMoveState.HeroMoveMotor</c>; the local hero's instance is <c>CharacterMotionManager.HMMJS</c>
/// (static 0xD0, api-27663057:358). Three game paths write its speed fields 0x38-0x44: the "Speed"
/// property change (PlayerPropChange -> SetSpeed(Speed / 100), where the buffs land), ConcentrationStatu (reads
/// GetHeroSpeed back as its base, then SetSpeed(curve x base)) and GlideHMS.ChangeSpeed (writes the four fields
/// directly). ONE method turns them into movement: <c>GetDesiredHorizontalVelocity()</c> (RVA 0x1536520, evidence M14),
/// the velocity ApplyInputVelocityChange steers towards (M15). The postfix rescales its RETURN value - multiplier first,
/// then the cap - for normal movement (a SetSpeed hook would
/// miss the glide and compound with ConcentrationStatu, M17/M18), and switching off, a level change or death needs no
/// restore. Skill-forced movement (<c>ForceMove</c> at 0x8C) passes through, and air jets use a separate game path.
/// </summary>
internal static class MoveSpeed
{
    private const float MinMult = 0.2f, MaxMult = 3f, MaxCap = 30f;
    private const float MotorRefresh = 0.5f;     // s between two reads of CharacterMotionManager.HMMJS

    private static bool _patched;
    private static bool _on;                     // cached gate (Tick; the motor update runs on the same main thread)
    private static float _mult = 1f, _cap;       // the wanted multiplier and cap (m/s, 0 = none)
    private static IntPtr _motor;                // the local hero's motor (IntPtr.Zero = none)
    private static float _motorNext;
    private static int _motorEpoch = -1;
    private static float _gameSpeed;             // the motor's own maxSidewaysSpeed (m/s) at the last refresh
    private static string _state = "off";        // the last logged gate state
    private static int _applies, _capped, _forced;   // per log window
    private static float _lastIn, _lastOut;      // the last moving frame's desired speed before / after
    private static long _nextLog, _nextErr;

    /// <summary>Bind the postfix: name + EXACT (empty) parameter list on HeroMoveMotor only - the two other classes with
    /// a GetDesiredHorizontalVelocity (api-27663057:535 / 994449) are not touched (evidence M3); RVA logged.</summary>
    public static void Patch()
    {
        const string name = "HeroMoveMotor.GetDesiredHorizontalVelocity/0";
        try
        {
            var m = HookGuard.Resolve(typeof(global::HeroMoveState.HeroMoveMotor), "GetDesiredHorizontalVelocity", "");
            if (m == null) { Plugin.Heartbeat("MOVE_SPEED_PATCH", "0/1 " + name + " not found (no bind)"); return; }
            var why = HookGuard.Reject(m, name, "MOVE_SPEED_PATCH");
            if (why != null) { Plugin.Heartbeat("MOVE_SPEED_PATCH", "0/1 " + name + " skipped: " + why); return; }
            if (!HookGuard.Claim(m, "gra.assist.movespeed"))
            {
                Plugin.Heartbeat("MOVE_SPEED_PATCH", "0/1 " + name + " already patched by " + (HookGuard.OwnerOf(m) ?? "?"));
                return;
            }
            var harmony = new Harmony("gra.assist.movespeed");
            var post = new HarmonyMethod(typeof(MoveSpeed).GetMethod(nameof(DesiredPost),
                BindingFlags.Static | BindingFlags.NonPublic));
            harmony.Patch(m, postfix: post);
            _patched = true;
            Plugin.Heartbeat("MOVE_SPEED_PATCH", "1/1 " + name + "(post)[rva=" + HookGuard.RvaText(m) + "]");
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("MOVE_SPEED_PATCH", "err " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>The once-per-frame gate (called from Plugin.Drive, i.e. only after GameReady) + the 2 s evidence line.
    /// The postfix itself only tests one cached bool and one pointer.</summary>
    public static void Tick()
    {
        try
        {
            string reason = null;
            if (!_patched) reason = "no-patch";
            else if (!Settings.Enabled.Value) reason = "master-off";
            else if (!Settings.MoveEnabled.Value) reason = "off";
            else if (!Plugin.InLevel) reason = "not-in-level";
            else if (Flight.Active) reason = "flight";
            else if (Extra.HeroDead) reason = "dead";

            float mult = Settings.MoveMultiplier.Value, cap = Settings.MoveMaxSpeed.Value;
            if (!float.IsFinite(mult) || !float.IsFinite(cap)) reason = "invalid-config";
            mult = Mathf.Clamp(mult, MinMult, MaxMult);
            cap = Mathf.Clamp(cap, 0f, MaxCap);
            if (reason == null && Mathf.Abs(mult - 1f) < 0.005f && cap <= 0f) reason = "neutral";

            if (reason == null) RefreshMotor();
            if (reason == null && _motor == IntPtr.Zero) reason = "no-motor";

            _mult = mult;
            _cap = cap;
            _on = reason == null;

            string state = reason ?? "on";
            if (state != _state)
            {
                _state = state;
                Plugin.Heartbeat("MOVE_SPEED", _on
                    ? $"on mult={mult:F2} cap={cap:F1} game={_gameSpeed:F2} eff={Effective(_gameSpeed):F2}"
                    : "off reason=" + reason);
            }
            if (!_on) return;

            long now = Environment.TickCount64;
            if (now < _nextLog) return;
            _nextLog = now + 2000;
            Plugin.Heartbeat("MOVE_SPEED",
                $"game={_gameSpeed:F2} mult={mult:F2} cap={cap:F1} eff={Effective(_gameSpeed):F2} " +
                $"in={_lastIn:F2} out={_lastOut:F2} applies={_applies} capped={_capped} force={_forced}");
            _applies = _capped = _forced = 0;
        }
        catch (Exception e)
        {
            _on = false;
            long now = Environment.TickCount64;
            if (now >= _nextErr) { _nextErr = now + 5000; Plugin.Heartbeat("MOVE_SPEED_ERR", e.GetType().Name + ": " + e.Message); }
        }
    }

    /// <summary>The local hero's motor pointer, re-read every <see cref="MotorRefresh"/> s and on every level change (the
    /// game builds a new motor per hero). Typed interop reads only; a failure leaves IntPtr.Zero (feature inactive).</summary>
    private static void RefreshMotor()
    {
        float now = Time.realtimeSinceStartup;
        if (_motorEpoch == Plugin.LevelEpoch && now < _motorNext) return;
        _motorEpoch = Plugin.LevelEpoch;
        _motorNext = now + MotorRefresh;
        IntPtr p = IntPtr.Zero;
        try
        {
            var hm = global::CharacterMotionManager.HMMJS;    // static 0xD0 (api-27663057:358)
            if (hm != null)
            {
                p = hm.Pointer;
                _gameSpeed = hm.maxSidewaysSpeed;             // 0x40, the sideways base used by GetDesiredHorizontalVelocity
            }
        }
        catch { p = IntPtr.Zero; }
        _motor = p;
    }

    /// <summary>The top speed after the multiplier and the cap, for a game speed of <paramref name="game"/> m/s.</summary>
    private static float Effective(float game)
    {
        float v = game * _mult;
        return _cap > 0f && v > _cap ? _cap : v;
    }

    /// <summary>
    /// Rescales the motor's desired horizontal velocity. Only the local hero's motor, only while the gate is on, never
    /// a ForceMove frame. Direction is kept; the speed is |v| x multiplier, then clamped to the cap. Any exception leaves
    /// the game's own value (fail-open: a broken read must not stop the hero).
    /// </summary>
    private static void DesiredPost(object __instance, ref Vector3 __result)
    {
        if (!_on || Flight.Active || _motorEpoch != Plugin.LevelEpoch || !Plugin.InLevel || !Settings.Enabled.Value) return;
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("movespeed"); return; }   // v0.36.1 rule: pass-through during our direct game call
        try
        {
            if (__instance is not Il2CppObjectBase ob || ob.Pointer != _motor) return;
            Vector3 v = __result;
            float m = v.magnitude;
            if (!float.IsFinite(m) || m < 0.001f) return;
            if (__instance is global::HeroMoveState.HeroMoveMotor hm && hm.ForceMove) { _forced++; return; }
            float o = m * _mult;
            if (_cap > 0f && o > _cap) { o = _cap; _capped++; }
            _lastIn = m;
            _lastOut = o;
            if (Mathf.Abs(o - m) < 0.0001f) return;
            __result = v * (o / m);
            _applies++;
        }
        catch { }
    }
}

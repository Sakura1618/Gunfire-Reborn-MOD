using System;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.6.0 — **THE** aim feature: the old F1 (soft magnet) and F2 (forced aim) merged into one, driven by the
/// shared capped pull (<see cref="PullEngine"/>).
///
/// * `LockMode` selects the profile: **Soft** uses `MaxDegPerSec`/`ConeDegrees`, **Hard** uses
///   `HardMaxDegPerSec`/`HardConeDegrees` (软锁/强锁).
/// * `TriggerMode` is **Hold** (pull while the bind is held) or **Toggle** (press to latch, press again to
///   release — 按住/切换); the bind is any key or mouse button and is captured from the panel.
/// * Target choice is scored in screen space and sticky (`Priority`/`SwitchMargin`), and the aim point
///   follows `Hitbox` (Weak/Body/Auto).
///
/// It never writes any game aim state — the only thing it does is synthesise bounded relative mouse motion
/// (the pull is MouseInput-only; see docs/history/features.md v0.17.0). v0.33.0: the diagnostic `Aim/Experiment`
/// probe of the game's AimAssistCtrl flags was removed (its panel row was already gone since v0.27.0).
/// </summary>
internal sealed class AimFeature
{
    private readonly PullEngine _pull = new();
    // v0.33.0 (perf): ONE config object, refreshed in place every tick (it used to be allocated per tick).
    private readonly PullEngine.Cfg _cfg = new() { Tag = "AIM", GateInterval = 5f, Note = NoteText };
    private bool _latched;

    /// <summary>v0.34.0: target selection is running (pull, armed trigger, 静默自瞄 or 子弹追踪 needs a target).</summary>
    public bool Active => _pull.Active;
    /// <summary>v0.34.0: the camera pull itself is engaged (aim bind held, Aim/Enabled on).</summary>
    public bool Engaged => _pull.Engaged;
    /// <summary>v0.34.0: the aim bind is held (or latched) this tick - 静默自瞄 with Aim/SilentNeedBind reads it.</summary>
    public bool BindHeld => _held;
    /// <summary>v0.34.0: THE shared solution every consumer reads (game thread only).</summary>
    public AimSolution Solution => _pull.Solution;
    public int TargetId => _pull.TargetId;
    public float TargetDist => _pull.TargetDist;
    /// <summary>v0.15.0: the pull's resolved aim point (weak/head centre) at the tick.</summary>
    public Vector3 ResolvedPoint => _pull.ResolvedPoint;
    public float TargetAngle => _pull.TargetAngle;
    public bool TargetVisible => _pull.TargetVisible;

    /// <summary>v0.7.4 (item B): the auto trigger's own cover gate - the same ray as the aim, recomputed once
    /// per tick independently of Aim/RequireVisibleRay. <see cref="LosBlock"/> names the blocker.</summary>
    public bool LosClear => _pull.LosClear;
    public string LosBlock => _pull.LosBlock;
    /// <summary>v0.6.1: the target's screen-space distance from the crosshair, in pixels.</summary>
    public float TargetPxOffset => _pull.TargetPxOffset;

    internal static bool HardMode
    {
        get
        {
            string m = Settings.AimLockMode.Value;
            return string.Equals(m?.Trim(), "Hard", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Effective pull speed in degrees per second: the active profile's cap times Strength%.</summary>
    internal static float CapDegPerSec
    {
        get
        {
            float speed = HardMode ? Settings.AimHardMaxDegPerSec.Value : Settings.AimMaxDegPerSec.Value;
            return float.IsFinite(speed)
                ? Math.Clamp(speed, 0f, 180f) * (Math.Clamp(Settings.AimStrength.Value, 0, 100) / 100f) : 0f;
        }
    }

    internal static float ConeDeg
    {
        get
        {
            float cone = HardMode ? Settings.AimHardConeDegrees.Value : Settings.AimConeDegrees.Value;
            return float.IsFinite(cone) ? Math.Clamp(cone, 0f, 180f) : 0f;
        }
    }

    /// <summary>
    /// v0.34.0: <paramref name="triggerArmed"/> is the auto trigger's arm state of THIS frame
    /// (<see cref="AutoFireFeature.PollArm"/> runs first), so a trigger-only setup selects its own target.
    /// </summary>
    public void Tick(bool triggerArmed)
    {
        if (!Settings.Enabled.Value || !Plugin.InLevel || Plugin.MenuOpen || Plugin.ShopOpen ||
            Plugin.CapturedInput || !Plugin.SafeFocused() || Time.timeScale <= 0f || Extra.HeroDead ||
            !global::HeroCtrlMgr.HeroLive() || global::HeroCameraName.HeroCameraManager.InCG)
        {
            Restore();
            return;
        }
        string bind = Settings.AimBind.Value;
        if (_epoch != Plugin.LevelEpoch || _lastBind != bind)
        {
            Restore();
            _epoch = Plugin.LevelEpoch;
            _lastBind = bind;
        }
        _held = Binds.Trigger(bind, Settings.AimTriggerMode.Value, ref _latched);
        _pull.Tick(Refresh(_held, true, triggerArmed));
    }

    private bool _held;
    private int _epoch = -1;
    private string _lastBind;

    /// <summary>
    /// v0.34.0 — who needs a target this tick, and how wide the selection cone is:
    /// <list type="bullet">
    /// <item>the PULL (aim bind held + Aim/Enabled): its Soft/Hard cone - the only consumer that moves the view;</item>
    /// <item>the armed TRIGGER: the same cone (its own acquire gate is far narrower);</item>
    /// <item>静默自瞄 (Aim/SilentAim, optionally only while the aim bind is held - Aim/SilentNeedBind):
    /// Aim/SilentAimMaxDeg, the angle inside which a shot is redirected;</item>
    /// <item>子弹追踪 (Aim/BulletTracking): Aim/TrackFovDeg, the angle inside which a bullet is bound to the target.</item>
    /// </list>
    /// Aim/SelectAll still means 360 deg. Aim/Enabled now gates only the PULL: selection for the trigger / silent /
    /// tracking runs with it off (it used to switch every consumer off).
    /// </summary>
    private PullEngine.Cfg Refresh(bool held, bool master, bool triggerArmed)
    {
        var c = _cfg;
        bool hard = HardMode;
        bool pull = master && Settings.AimEnable.Value && held;
        bool silent = master && SilentAim.Armed(held);
        bool track = master && BulletTracking.On;
        bool trig = master && triggerArmed;
        c.Enabled = master;
        c.InputHeld = pull;
        c.Instant = master && InstantHit.Active;
        c.Select = pull || trig || silent || track || c.Instant;
        c.CapDegPerSec = CapDegPerSec;
        float cone = ConeDeg;
        float sel = pull || trig || c.Instant ? cone : 0f;
        if (silent) sel = Math.Max(sel, SilentAim.FovDeg);
        if (track) sel = Math.Max(sel, BulletTracking.FovDeg);
        c.ConeDegrees = sel;
        c.PullCone = cone;
        c.WeakAnyAngle = silent || track || c.Instant;
        c.MaxRange = Settings.AimMaxRange.Value;
        c.RequireVisibleRay = c.Instant || Eff.AimVisible;
        c.Hitbox = c.Instant ? "Auto" : Settings.AimHitbox.Value;
        c.Priority = Settings.AimPriority.Value;
        float margin = Settings.AimSwitchMargin.Value;
        c.SwitchMargin = float.IsFinite(margin) ? Math.Clamp(margin, 0f, 100f) : 25f;
        // v0.24.0 (Aim/SelectAll): 全向选目标 - the pull skips ONLY its cone rejection for it (PullEngine.Consider).
        c.SelectAll = Eff.SelectAll;
        c.NoDeadZone = hard;
        return c;
    }

    private static string NoteText() =>
        $"mode={(HardMode ? "Hard" : "Soft")} bind={Binds.Label(Settings.AimBind.Value)} " +
        $"trigger={Settings.AimTriggerMode.Value} cap={CapDegPerSec:F1}deg/s cone={ConeDeg:F0}deg " +
        $"auto={(Eff.Auto ? 1 : 0)} select={(Eff.SelectAll ? 1 : 0)} silent={(SilentAim.On ? 1 : 0)} track={(BulletTracking.On ? 1 : 0)} " +
        $"predict={(Eff.Predict ? 1 : 0)}";

    /// <summary>Re-asserts the frame's pending rotation from a late hook (see PullEngine.LateApply).</summary>
    public void LateApply(string hook) => _pull.LateApply(hook);

    /// <summary>Stops the pull (the aim writes no game state, so there is nothing else to revert).</summary>
    public void Restore()
    {
        var c = _cfg;
        c.Enabled = false;
        c.InputHeld = false;
        c.Select = false;
        _held = _latched = false;
        if (_pull.Active) _pull.Tick(c);
    }

    // ---- read-only census (debug page button) ------------------------------------------------

    private static string DetectorState()
    {
        var det = GameApi.GetStatic("DetectionClass", "Instance");
        return $"staticAimAssist={GameApi.Bool(GameApi.GetStatic("DetectionClass", "aimAssist"))} " +
               $"GetAimAssist={GameApi.Bool(GameApi.CallInst(det, "GetAimAssist"))} " +
               $"HasTargetFlag={GameApi.Bool(GameApi.GetInst(det, "HasTargetFlag"))} " +
               $"AimTargetID={GameApi.I(GameApi.GetInst(det, "AimTargetID"))} " +
               $"LockTargetID={GameApi.I(GameApi.GetInst(det, "LockTargetID"))}";
    }

    /// <summary>Read-only census of the game's aim-assist state (how the 504 semantics were established).</summary>
    public static void Census(string where)
    {
        try
        {
            Plugin.Heartbeat("AIM_F1_CENSUS",
                $"{where} scene={Plugin.SafeScene()} frame={Time.frameCount} " +
                $"ts={Time.timeScale:F2} focused={Plugin.SafeFocused()} " +
                $"pcset={GameApi.Bool(GameApi.GetStatic("AimAssistCtrl", "pcsetaimAssist"))} " +
                $"aim={GameApi.Bool(GameApi.GetStatic("AimAssistCtrl", "aimAssist"))} " +
                $"HasTarget={GameApi.Bool(GameApi.GetStatic("AimAssistCtrl", "HasTarget"))} " +
                $"| {DetectorState()}");
        }
        catch (Exception e) { GameApi.Warn("census: " + e.Message); }
    }
}

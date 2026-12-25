using System;
using System.Reflection;
using UnityEngine;
using HeroMoveMotor = global::HeroMoveState.HeroMoveMotor;

namespace GRAssist;

/// <summary>
/// 连跳 (auto-bhop). While <c>Bhop/Enabled</c> is on and the hero is on the ground, ONE jump request is issued and
/// released 40 ms later, so the GAME's own jump state machine does the jump.
///
/// JUMP INPUT ROUTE — two routes, chosen by mode (v0.28.0):
///
///   * <c>Always</c> — SYNTHETIC Space (<see cref="NativeInput.KeyHold"/>). In this mode nothing is ever held by
///     the player on the bind, so injecting the key cannot pollute the bind sample.
///
///   * <c>Hold</c>/<c>Toggle</c> — the game's OWN jump entry, no keyboard at all:
///       <c>HeroMoveState.HeroMoveMotor.OnJump(bool bJump)</c> — api-27663057:1573, RVA <c>0x15374A0</c>
///       is reached through <c>CharacterMotionManager.HMMJS</c> (api-27663057:358, static field 0xD0)
///       with <see cref="GameApi.InvokeGuarded"/>.
///     In build 27663057 the body is <c>if (bJump) inputJump = true;</c>. The one-shot request flag is
///     <c>HeroMoveMotor.inputJump</c> at 0x34 (api-27663057:1484). <c>ApplyGravityAndJumping</c> can consume
///     an airborne request and add upward velocity. See docs/evidence/build-27221331-evidence.md §4.
///       - The game consumes the flag. The timed read-back clears a request left pending on the same motor;
///       - the flag is consumed by the motor (vanilla play proves it: if it were never cleared, one Space press
///         would bunny-hop forever), so we only need to SET it once per jump — see <see cref="LatchWatch"/> for
///         the bounded read-back that proves the clear really happens;
///       - no OS key state is written, so <c>Binds.Down("Space")</c> keeps reading the player's REAL key — this is
///         the whole point of the route (v0.25.0–v0.27.x used synthetic Space in every mode and died exactly
///         here: our own keyup cleared the logical key state while the player was still holding Space, and
///         Windows never re-sends the keydown, so the 0.25 s grace window could not carry the feature).
///     NOTE: <c>CharacterMotorCtrl.OnJump</c> (api-27663057:575, RVA 0x12B5070) is a DIFFERENT class and is NOT what
///     HMMJS is; it must not be called.
///
/// Landing detection uses <c>HeroMoveMotor.IsGrounded()</c> (api-27663057:1607, RVA 0x1536AA0).
/// Each ground contact allows one request. Another request requires an airborne sample followed by a grounded
/// sample. Both input routes require control and a free jump latch. Presses are at least
/// <c>1000 / Bhop/MaxJumpsPerSec</c> ms apart, and a synthetic press is released after 40 ms.
///
/// Modes: <c>Always</c> (default) never reads a bind at all; <c>Hold</c>/<c>Toggle</c> read <c>Bhop/Bind</c> through
/// <see cref="Binds"/>. Sampling ignores our synthetic Space while it is held.
///
/// ARM HOLD WINDOW (<see cref="_armUntil"/>, v0.25.0, kept as a debounce only): any sample that reads "pressed"
/// arms a 0.25 s window and Hold/Toggle are judged by <c>now &lt; _armUntil</c> instead of "true this frame", so a
/// one-frame false cannot stop the feature. Since v0.28.0 the route no longer synthesises Space in these modes,
/// so the window is no longer what carries a held key across our own keyup. While a window carries the feature
/// over a sampled 0, <c>BHOP_ARM sampled=0 grace=..ms</c> is logged (throttled 1 s); the <c>BHOP</c> on line
/// carries <c>armed=0/1</c>.
///
/// Fail-safes: focus loss, pause (<c>Time.timeScale &lt;= 0</c>), level change (<see cref="Plugin.LevelEpoch"/>),
/// hero death (<see cref="Extra.HeroDead"/>), an open panel, or the master switch going off all release the jump
/// immediately (<c>BHOP off reason=...</c>) and drop the arm window. Every game-API access is wrapped, and the
/// whole tick is wrapped too (a failure releases the jump and logs <c>BHOP_ERR</c>, throttled to 5 s).
/// </summary>
internal sealed class BhopFeature
{
    private const ushort VkSpace = 0x20;          // VK_SPACE
    private const float HoldSeconds = 0.040f;     // 按下保持 40 ms 后松开
    private const float ArmGraceSeconds = 0.25f;  // v0.25.0: 武装保持窗口 - 抖动保护（不再是修复主力）
    private const float LatchCheckSeconds = 0.5f; // v0.28.0: inputJump 读回检查（松开后多久确认已被游戏消费）
    private const int ProbeCap = 200;             // Debug/BhopProbe 会话上限（行）

    // ---- mode state -------------------------------------------------------------------------
    private bool _latched;                        // Toggle mode latch
    private bool _sampled;                        // last REAL bind sample
    private float _armUntil;                      // v0.25.0: grace window end (realtime seconds; 0 = not armed)
    private bool _armed;                          // v0.25.0: now < _armUntil at the last Active() call (logs/panel)
    private bool _on;                             // the feature is currently on (logged edge)
    private string _lastMode = "Always";

    // ---- jump state -------------------------------------------------------------------------
    private bool _jumpDown;                       // our jump request is currently "held"
    private bool _jumpViaApi;                     // v0.28.0: that request went through HeroMoveMotor.OnJump
    private float _downAt;
    private float _releasedAt;                    // v0.28.0: when an API press was released (latch read-back)
    private float _lastJumpAt = -1000f;           // -1000 = "never jumped yet" (rate gate is open)
    private int _jumps;
    private int _lastEpoch = int.MinValue;
    private MethodInfo _onJumpMi;                 // v0.28.0: cached HeroMoveMotor.OnJump(bool)
    private HeroMoveMotor _pendingApiMotor;

    // ---- landing detection ------------------------------------------------------------------
    private bool _issuedOnGround;

    // ---- last sample, for the probe (read-only) ----------------------------------------------
    private bool _sGrounded;
    private float _sVy;
    private bool _sApi;
    private bool _sCanControl;
    private bool _sHasHmm;
    private int _probeLines;
    private float _probeNext;

    // ---- public state (panel / stall snapshot) ----------------------------------------------

    /// <summary>Number of synthetic jumps pressed this session (the panel's 已跳次数).</summary>
    public int JumpCount { get { try { return _jumps; } catch { return 0; } } }

    /// <summary>Alias of <see cref="JumpCount"/> (kept so the stall snapshot can read either name).</summary>
    public int Jumps { get { try { return _jumps; } catch { return 0; } } }

    /// <summary>True while the feature is actually running (switch on, in a level, guards clear).</summary>
    public bool On { get { try { return _on; } catch { return false; } } }

    /// <summary>True while our jump request is held.</summary>
    public bool KeyDown { get { try { return _jumpDown; } catch { return false; } } }

    /// <summary>The resolved mode name ("Always" / "Hold" / "Toggle"), for the panel's status row.</summary>
    public string ModeText { get { try { return ModeName(); } catch { return "Always"; } } }


    /// <summary>v0.28.0: true when the current/last jump went through the game's own <c>OnJump</c> entry.</summary>
    public bool JumpViaApi { get { try { return _jumpViaApi; } catch { return false; } } }

    // ---- lifecycle ---------------------------------------------------------------------------

    /// <summary>
    /// Drop the jump from OUTSIDE the tick (focus loss, pause, restore). Never throws and never reads a config
    /// entry, so it is safe on a path where the config bind itself failed.
    /// </summary>
    public void ForceRelease(string reason)
    {
        try { Off(reason); } catch { }
    }

    public void Tick()
    {
        try
        {
            float now = Now();

            if (Plugin.LevelEpoch != _lastEpoch)
            {
                Off("level-change");
                _lastEpoch = Plugin.LevelEpoch;
                _pendingApiMotor = null;
                _releasedAt = 0f;
            }

            // Release a held key even when one of the gates below is closed.
            if (_jumpDown && now - _downAt >= HoldSeconds) ReleaseKey();
            LatchWatch(now);

            if (!Settings.Enabled.Value || !Settings.BhopEnabled.Value) { Off("disabled"); return; }
            if (Flight.Active) { Off("flight"); _pendingApiMotor = null; _releasedAt = 0f; return; }
            if (!Plugin.InLevel) { Off("not-in-level"); return; }
            if (Time.timeScale <= 0f) { Off("paused"); return; }
            if (!Plugin.SafeFocused()) { Off("focus-lost"); return; }
            if (Plugin.MenuOpen || Plugin.CapturedInput) { Off("menu-open"); return; }
            if (Plugin.ShopOpen || global::HeroCameraName.HeroCameraManager.InCG) { Off("interaction"); return; }
            if (Extra.HeroDead || !global::HeroCtrlMgr.HeroLive()) { Off("hero-dead"); return; }
            if (!Active(now)) { Off("bind-up"); return; }

            LogOn();

            var motor = CurrentMotor();
            Sample(motor);
            Probe(now);

            if (!_sApi) { Skip("no-motor"); return; }
            if (!_sGrounded)
            {
                _issuedOnGround = false;
                return;
            }
            if (!_sCanControl || _issuedOnGround || _jumpDown || motor.inputJump) return;

            float minGapMs = 1000f / Mathf.Clamp((float)Settings.BhopMaxJumpsPerSec.Value, 1f, 20f);
            float sinceMs = (now - _lastJumpAt) * 1000f;
            if (sinceMs < minGapMs)
            {
                Skip($"rate since={sinceMs:F0}ms min={minGapMs:F0}ms");
                return;
            }

            Press(now, motor);
        }
        catch (Exception e)
        {
            Off("error");
            Plugin.HeartbeatThrottled("BHOP_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    // ---- mode / bind -------------------------------------------------------------------------

    private string ModeName()
    {
        try
        {
            string m = (Settings.BhopMode.Value ?? "").Trim();
            if (m.Equals("Hold", StringComparison.OrdinalIgnoreCase)) return "Hold";
            if (m.Equals("Toggle", StringComparison.OrdinalIgnoreCase)) return "Toggle";
            if (m.Equals("Always", StringComparison.OrdinalIgnoreCase)) return "Always";
        }
        catch { }
        return "Invalid";
    }

    /// <summary>
    /// Is the feature allowed to jump this frame? Always = yes, no bind is read at all.
    ///
    /// Hold/Toggle are judged by the ARM WINDOW, not by "the bind read true this frame": a real sample that reads
    /// pressed renews <see cref="_armUntil"/> to now + <see cref="ArmGraceSeconds"/> (a Toggle renews it while
    /// latched), so a single false frame cannot stop the feature. A genuine release stops renewing the window, it
    /// expires 0.25 s later and the guard logs <c>Off("bind-up")</c>.
    /// Ignore any synthetic Space left held during a mode transition.
    /// </summary>
    private bool Active(float now)
    {
        string mode = ModeName();
        if (!string.Equals(mode, _lastMode, StringComparison.Ordinal))
        {
            // mode switch: a window (or a latch) earned under the previous mode must not leak into the new one
            _armUntil = 0f;
            _latched = false;
        }
        _lastMode = mode;
        if (mode == "Invalid") return false;
        if (mode == "Always") { _armed = false; return true; }

        bool sampledNow = false;
        if (!NativeInput.IsSyntheticKeyDown(VkSpace))
        {
            string bind = Settings.BhopBind.Value;
            if (mode == "Toggle")
            {
                _sampled = Binds.Trigger(bind, mode, ref _latched);
                if (!_sampled) _armUntil = 0f;
            }
            else
            {
                _latched = false;
                _sampled = Binds.Down(bind);
            }
            sampledNow = true;
            if (_sampled) _armUntil = now + ArmGraceSeconds;     // every real press renews the window
        }

        _armed = now < _armUntil;
        if (_armed && sampledNow && !_sampled)
        {
            // the proof line: a sampled 0 that the arm window carried over instead of stopping bhop.
            if (Plugin.ShouldLog("BHOP_ARM", 1.0))
                Plugin.Heartbeat("BHOP_ARM",
                $"sampled=0 grace={(_armUntil - now) * 1000f:F0}ms mode={mode}");
        }
        return _armed;
    }

    // ---- jump entry (v0.28.0) ----------------------------------------------------------------

    /// <summary>
    /// Submit one jump request to the sampled motor. This is called only after checking contact and control.
    /// </summary>
    private bool ApiJump(HeroMoveMotor motor)
    {
        try
        {
            var mi = OnJumpMi();
            if (mi == null) return false;
            GameApi.InvokeGuarded(mi, motor, new object[] { true });
            return true;
        }
        catch (Exception e)
        {
            var inner = e.InnerException ?? e;
            Plugin.HeartbeatThrottled("BHOP_JUMP_ERR",
                "OnJump threw " + inner.GetType().Name + ": " + inner.Message, 5.0);
            return false;
        }
    }

    /// <summary>v0.28.0: resolve <c>HeroMoveMotor.OnJump(bool)</c> once (api-27663057:1573, RVA 0x15374A0).</summary>
    private MethodInfo OnJumpMi()
    {
        try
        {
            if (_onJumpMi != null) return _onJumpMi;
            return _onJumpMi = typeof(HeroMoveMotor).GetMethod("OnJump", new[] { typeof(bool) });
        }
        catch { return null; }
    }

    /// <summary>
    /// v0.28.0 — bounded read-back of <c>inputJump</c> (field 0x34, api-27663057:1484) 0.5 s after an API press was
    /// released. The motor is expected to consume the flag itself (vanilla play depends on it); if it is still set
    /// we clear it once and log <c>BHOP_REL</c>, so a stuck request can neither auto-jump forever nor hide.
    /// </summary>
    private void LatchWatch(float now)
    {
        try
        {
            if (_jumpDown || _releasedAt <= 0f) return;
            if (now - _releasedAt < LatchCheckSeconds) return;
            _releasedAt = 0f;                                  // exactly one check per release
            var motor = _pendingApiMotor;
            _pendingApiMotor = null;
            if (motor == null || motor.Pointer != CurrentMotor()?.Pointer || !motor.inputJump) return;
            motor.inputJump = false;
            Plugin.HeartbeatThrottled("BHOP_REL", "cleared pending jump on the same motor", 5.0);
        }
        catch { }
    }

    // ---- landing detection -------------------------------------------------------------------

    private void Sample(HeroMoveMotor motor)
    {
        _sHasHmm = motor != null;
        _sApi = false;
        _sGrounded = false;
        _sCanControl = false;
        _sVy = 0f;
        if (motor == null) return;

        _sGrounded = motor.IsGrounded();
        _sCanControl = motor.canControl && !motor.beForce && !motor.IsAirJetFlight;
        _sApi = true;
        try { _sVy = motor.movement?.velocity.y ?? 0f; }
        catch { }
    }

    private static HeroMoveMotor CurrentMotor()
    {
        var motor = global::CharacterMotionManager.HMMJS;
        return motor != null && GameApi.Alive(motor) ? motor : null;
    }

    // ---- actions -----------------------------------------------------------------------------

    /// <summary>
    /// Issue one jump. Hold/Toggle use the game's <c>OnJump</c>; Always presses synthetic Space.
    /// </summary>
    private void Press(float now, HeroMoveMotor motor)
    {
        _lastJumpAt = now;
        bool viaApi = _lastMode != "Always";
        bool ok = viaApi ? ApiJump(motor) : NativeInput.KeyHold(VkSpace, true);
        if (ok)
        {
            _jumpDown = true;
            _jumpViaApi = viaApi;
            _issuedOnGround = true;
            if (viaApi) _pendingApiMotor = motor;
            _downAt = now;
            _jumps++;
        }
        Plugin.Heartbeat("BHOP_JUMP",
            $"n={_jumps} grounded={(_sGrounded ? 1 : 0)} vy={_sVy:F2} mode={_lastMode} api={(_sApi ? 1 : 0)} " +
            $"via={(viaApi ? "api" : "key")} armed={(_armed ? 1 : 0)} input={(ok ? "ok" : "FAILED")}");
    }

    private void ReleaseKey()
    {
        if (!_jumpDown) return;
        _jumpDown = false;
        if (_jumpViaApi) _releasedAt = Now();  // Verify that the game consumed the one-shot input.
        else NativeInput.KeyHold(VkSpace, false);
    }

    /// <summary>
    /// Release the jump and log the off edge once (guards call this every frame). The arm window is dropped here
    /// too, so a grace window can never re-arm the feature after a guard released it.
    /// </summary>
    private void Off(string reason)
    {
        ReleaseKey();
        _latched = _sampled = false;
        _armUntil = 0f;
        _armed = false;
        _issuedOnGround = false;
        if (!_on) return;
        _on = false;
        Plugin.Heartbeat("BHOP", $"off reason={reason} jumps={_jumps}");
    }

    /// <summary>Log the on edge once, with the resolved mode, the arm state and the safety numbers.</summary>
    private void LogOn()
    {
        if (_on) return;
        _on = true;
        string bind = "?";
        float rate = 0f;
        try
        {
            bind = Settings.BhopBind.Value;
            rate = Settings.BhopMaxJumpsPerSec.Value;
        }
        catch { }
        Plugin.Heartbeat("BHOP",
            $"on mode={_lastMode} bind='{bind}' armed={(_armed ? 1 : 0)} graceMs={(ArmGraceSeconds * 1000f):F0} " +
            $"jump={(_lastMode == "Always" ? "key" : "api")} groundOnly=1 " +
            $"holdMs={(HoldSeconds * 1000f):F0} maxJumpsPerSec={rate:F0}");
    }

    private void Skip(string reason)
    {
        if (Plugin.ShouldLog("BHOP_SKIP", 1.0))
            Plugin.Heartbeat("BHOP_SKIP", $"reason={reason} grounded={(_sGrounded ? 1 : 0)} " +
            $"vy={_sVy:F2} mode={_lastMode}");
    }

    // ---- probe (LOG ONLY) --------------------------------------------------------------------

    private void Probe(float now)
    {
        try
        {
            if (!Settings.BhopProbe.Value) return;
            if (_probeLines >= ProbeCap) return;
            if (now < _probeNext) return;
            _probeNext = now + 0.5f;      // 2 行/秒
            _probeLines++;
            Plugin.Heartbeat("BHOP_PROBE",
                $"grounded={(_sGrounded ? 1 : 0)} vy={_sVy:F2} canControl={(_sCanControl ? 1 : 0)} " +
                $"hmmjs={(_sHasHmm ? 1 : 0)} jump={(_jumpDown ? 1 : 0)} api={(_sApi ? 1 : 0)} " +
                $"via={(_jumpViaApi ? "api" : "key")} armed={(_armed ? 1 : 0)} sampled={(_sampled ? 1 : 0)} " +
                $"n={_jumps}");
        }
        catch { }
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static float Now()
    {
        try { return Time.realtimeSinceStartup; } catch { return 0f; }
    }
}

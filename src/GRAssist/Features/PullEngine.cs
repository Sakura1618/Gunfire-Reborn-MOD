using System;
using System.Collections.Generic;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.4.8 — the shared, **capped** pull used by BOTH aim features: F1 (<c>AimAssist</c>, our own soft
/// magnet with no game-flag writes) and F2 (<c>ForceAim</c>, the Alt-held pull).
///
/// Mechanism — **MouseInput-only since v0.17.0**. The old Camera method (a capped late-hook rotation write on
/// the camera rig / hero, with a candidate-transform picker) is GONE: it fought the game's own per-frame camera
/// derivation and needed Aim/Method + Aim/DebugTransform to be probed. The view is now turned solely by
/// synthesised RELATIVE MOUSE MOTION pushed through the game's own mouse-look path, and no game state is
/// written at all:
///   while active, with a live target inside the crosshair cone + range (+ optional line of sight):
///     the target's screen offset (px) becomes a bounded relative mouse delta per frame
///     (cap = clamp(MaxDegPerSec,0,180) * clamp(Strength,0,100)/100 * dt, then 1/4 of the remaining error),
///     pushed once with NativeInput.MouseMove; a per-axis dead zone stops the Soft profile from oscillating.
///   The delta is capped, so the pull can never turn the view faster than the cap and never reverts the
///   player's own mouse input. The vertical sign is self-calibrated closed-loop (SIGN_CAL): the push is
///   graded on the NEXT pull frame (the game consumes it in its own input phase), two consecutive "away"
///   results flip the sign and three consecutive "toward" results settle it for the session.
///
/// Target sources (v0.4.8): the game's monster list <c>NewPlayerManager.GetMonsters()</c> **plus** the
/// entries of <c>NewPlayerManager.PlayerDict</c> that <c>EspTables.Classify</c> calls
/// <see cref="EspCategory.Enemy"/>. The user's v0.4.7 session showed `gate=no-monsters monsters=0` while
/// `playerDict=41` and `ESP_TYPES` still tallied `ft=134221832->Enemy`, i.e. GetMonsters() was empty while
/// the dictionary held enemies - hence the fallback source.
///
/// Every tick that is active logs <c>{Tag}_GATE</c> (once per GateInterval) naming the first gate that
/// rejected the NEAREST candidate, with the numbers, so "the cone is too tight" can be told apart from
/// "the target is out of range" / "the ray hits something" / "the point transform is null" / "no targets".
/// </summary>
internal sealed class PullEngine
{
    public sealed class Cfg
    {
        public string Tag = "PULL";
        public bool Enabled;
        /// <summary>v0.34.0: the PULL is engaged (aim bind held and Aim/Enabled): only then is mouse motion written.</summary>
        public bool InputHeld;
        /// <summary>v0.34.0: target SELECTION must run - the pull, the armed trigger, 静默自瞄 or 子弹追踪 needs a
        /// target. Selection used to run only while the aim bind was held, so the trigger / silent / tracking had no
        /// target of their own (docs/evidence/silent-tracking-evidence.md §6).</summary>
        public bool Select;
        public float CapDegPerSec;
        /// <summary>v0.34.0: the SELECTION cone (the widest cone of the consumers that are armed this tick).</summary>
        public float ConeDegrees;
        /// <summary>v0.34.0: the pull's own cone - a selected target outside it is never pulled to (the silent /
        /// tracking consumers may still use it).</summary>
        public float PullCone;
        /// <summary>v0.34.0: the weak spot may be chosen at any angle (the redirect / steering consumers carry the
        /// shot there); the pull-only rule keeps the old 8 deg reachability test.</summary>
        public bool WeakAnyAngle;
        public bool Instant;
        public float MaxRange;
        public bool RequireVisibleRay;
        /// <summary>v0.33.0 (perf): the free-text tail of the PRESS/CAP log lines, built ONLY when one of those lines
        /// is written (it used to be an interpolated string rebuilt every tick).</summary>
        public Func<string> Note;
        public float GateInterval = 1f;
        public string Hitbox = "Auto";
        /// <summary>v0.17.0 target priority: "Crosshair" (angle to the crosshair) or "Distance" (distance to
        /// the hero); lower wins. Replaced the old AngleWeight/DistanceWeight score.</summary>
        public string Priority = "Crosshair";
        public float SwitchMargin = 25f;
        /// <summary>v0.7.1: Hard profile - no dead-zone damping (Soft stops inside ~2 px).</summary>
        public bool NoDeadZone;
        /// <summary>v0.24.0 — 全向选目标 (Aim/SelectAll): the cone rejection in <see cref="Consider"/> is SKIPPED, so
        /// a target anywhere around the hero can be chosen (360°). Every other gate is untouched: MaxRange, the
        /// visible-ray gate, the strict line-of-sight predicate and the invincible filter. Refreshed every tick
        /// by the caller together with the rest of this struct (same pattern as ConeDegrees/MaxRange).</summary>
        public bool SelectAll;
        // v0.34.1: Cfg.SilentOnly (Aim/SilentOnly, 仅静默) is GONE - selection no longer needs the pull (v0.34.0), so
        // "targets without a camera pull" is simply 拉枪开关 (Aim/Enabled) off; an old SilentOnly=true is migrated to it.
    }

    private bool _active;
    private bool _instant, _curWeak, _bestWeak;
    private int _targetId = -1;
    private float _targetDist;
    private Vector3 _targetPoint;
    private bool _hasPoint;
    private string _pointKind = "-";
    private string _src = "-";
    private int _failLog;
    private float _lastCap = -1f;

    // candidate scratch (single-threaded, reset per Acquire)
    private NewPlayerObject _best;
    private float _bestDist;
    private Vector3 _bestPoint;
    private string _bestKind;
    private AimAnchor _bestAnchor;     // v0.34.0: the live source of _bestPoint
    private float _nearestDist;

    // v0.6.0 priority / stickiness
    private float _bestScore = float.MaxValue;
    private ZhuLongTargets.Kind _bestObjective, _curObjective, _targetObjective;
    private int _crystalLogs, _crystalScans, _crystalErrors, _crystalCursor;
    private ZhuLongTargets.Scan _crystals;
    private float _bestAngle;
    private bool _bestVisible = true;
    private NewPlayerObject _cur;
    private float _curScore = -1f;
    private string _curFail;
    private float _curDist;
    private Vector3 _curPoint;
    private AimAnchor _curAnchor;      // v0.34.0
    private string _curKind = "-";
    private string _curSrc = "-";
    private float _curAngle;
    private bool _curVisible = true;
    private int _cands;
    private float _targetAngle;
    private bool _targetVisible = true;

    // gate census
    private int _monsterCount, _dictEnemies;
    private int _gateFilter, _gateNoPoint, _gateRange, _gateCone, _gateLos;
    // v0.22.0: 忽略无敌/空血 - candidates skipped by the Aim/IgnoreInvincible predicate (pure read).
    private int _gateSkipInv, _gateSkipHp0;
    // v0.36.9: 沉睡石像 - the subset of those skipped because they are petrified (state 7942, Petrified).
    private int _gateSkipStone;
    // v0.37.1: 抵近射击 - candidates with state 33163 farther from the hero than FarImmuneRange (FarImmune).
    private int _gateSkipFar;
    // v0.37.2: 琉璃屏障 - barrier monsters held back after the one shot (glass-pending / glass-wait, GlassGate).
    private int _gateSkipGlass;
    // v0.36.0: 钱龙分身 - candidates skipped by the Aim/SkipDecoys predicate (pure read).
    private int _gateSkipDecoy;
    // v0.36.8: 贯月仓 - cannons skipped because no live saucer is near them (UfoKind / UfoHostDist, pure read).
    private int _gateSkipUfo;
    // v0.36.8: positions of the saucers that passed the dead filter - this tick's (filled by Consider) and last
    // tick's (what the cannons are checked against, because a cannon may be walked before its saucer).
    private List<Vector3> _ufoLive = new(), _ufoLiveNext = new();
    private int _ufoLiveEpoch = -1;
    // v0.25.0: 守护 (Shielding) - candidates RETAINED because they carry a live shield/armour layer, i.e. the
    // ones v0.24.1 dropped as "empty HP". Per-tick census, surfaced in the GATE line as keep[shield=N].
    private int _gateShieldKeep;
    // v0.36.6: 琉璃屏障 - candidates RETAINED although they carry the IGNORE-DAMAGE bit, because one of the barrier
    // states is on them (GlassMask). Per-tick census, surfaced in the GATE line as keep[glass=N].
    private int _gateGlassKeep;
    // v0.36.7: 精英飞鸟骑士 - candidates RETAINED although their blood bar shows the undie countdown, because state 7166
    // drives it. Surfaced as keep[fly=N].
    private int _gateFlyKeep;
    // v0.37.6: 隐身 / 烟雾 - live candidates RETAINED although NewPlayerObject.IsHide is set (the model is faded out, the
    // monster is still hittable; docs/evidence/hidden-monster-evidence.md). Surfaced as keep[hide=N].
    private int _gateHideKeep;
    // v0.34.1 (perf): the nearest candidate is kept as NUMBERS and only formatted by GateLog (it used to be an
    // interpolated string rebuilt for every candidate that became the nearest, every tick).
    private float _nearestD, _nearestAng;
    private string _nearestKind, _nearestSrc;
    // v0.34.1 (perf): the hero transform (re-read once a second) and the PlayerDict enemy cache (walked every 0.25 s).
    private float _heroTransNext;
    private readonly List<int> _dictEnemyCache = new();
    private float _dictCacheNext;
    private bool _dictArena;
    private int _dictCacheEpoch = -1;
    private const float DictCacheTtl = 0.25f;
    private string _nearestFail = "no-targets";
    private string _losBlockedBy;
    private float _gateLastLog;
    private string _nearestRaw;          // raw hp/hpMax/dead/hide of the first filtered candidate
    private float _targetLastLog;

    // v0.24.0 probes (Debug/Aim360Probe, Debug/TpsAimProbe). LOG ONLY: they read the two cameras and the
    // candidate census, write no game state and alter no argument or result. One line per second, hard
    // per-session cap (same discipline as VAULT_PROBE / FIRE_PROBE).
    private static int _aim360Lines;
    private static float _aim360Next;
    private const int Aim360MaxLines = 100;
    private static int _tpsProbeLines;
    private static float _tpsProbeNext;
    private const int TpsProbeMaxLines = 100;

    // ---- v0.30.0 PERF (user report: holding RMB in a crowded room drops frames) --------------------------
    // Everything below is measurement + caching only; the SELECTION RULES are unchanged (same gates, same
    // scores, same sticky switch). `AIM_COST` is the evidence line: it names the tick cost, the candidate
    // count and how many physics calls were actually made, so "is the aim the culprit" is provable.
    private const float LosTtl = 0.12f;        // 120 ms: one verdict per entity per ~7 frames at 60 fps
    private const int LosBudget = 24;          // hard cap on REAL LOS checks per tick (cache hits are free)
    private const int LosCacheMax = 256;       // the cache is cleared wholesale past this size
    private const float LosSamePoint = 0.5f;   // a cached verdict is reused only for (nearly) the same point

    private struct LosEntry
    {
        public Vector3 Point;
        public float Next;
        public bool Visible;
        public string Block;
        public IntPtr ObjectPtr;
        public Vector3 Eye;
        public bool Crystal, Strict;
    }
    private readonly Dictionary<int, LosEntry> _losCache = new();
    private int _losCacheEpoch = -1;

    /// <summary>v0.30.0: one candidate that survived the cheap gates, waiting for the (budgeted) LOS pass.</summary>
    private struct Cand
    {
        public NewPlayerObject O;
        public string Src;
        public Vector3 P;
        public AimAnchor A;            // v0.34.0: the live source of P
        public string Kind;
        public float D;
        public float Ang;
        public string CheapFail;
        public ZhuLongTargets.Kind Objective;
    }
    private readonly List<Cand> _pool = new();
    private Vector3 _acqEye, _acqFwd, _checkedPoint;

    private static int _rays, _ovl;            // REAL Physics calls this tick (RaycastAll / OverlapSphere)
    private int _losBudgetUsed, _losCacheHit, _gateLosBudget;
    private readonly System.Diagnostics.Stopwatch _tickSw = new();
    private float _costLastLog;

    // v0.25.0 SHIELD_KEEP (守护/护盾 保留证明): 1 line/s, hard per-session cap of 50 lines — the same
    // discipline as the two probes above. Counted here (not via HeartbeatThrottled) so a throttled line can
    // never burn the session budget.
    private static int _shieldKeepLines;
    private static float _shieldKeepNext;
    private const int ShieldKeepMaxLines = 50;

    // v0.35.0: the aim point of each entity (which weak / body collider, and whether a bullet sent there reaches it),
    // cached ~LosTtl per entity root so the reach rays are not re-cast every frame. See TargetPoint / PickPoint.
    // The v0.13.3 weak-centre and v0.13.4 head-bone caches are gone with the head route (evidence §3.3).
    private struct PickEntry
    {
        public IntPtr ColPtr, ObjectPtr;
        public Vector3 Eye;      // the collider picked
        public Collider Col;
        public string Kind;
        public float Next;
    }
    private readonly Dictionary<IntPtr, PickEntry> _picks = new();
    private int _pickEpoch = -1;
    private int _reachRays;                       // reach tests cast this tick (budgeted, see ReachBudget)
    private const int ReachBudget = 48, MaxWeakTests = 3, MaxBodyTests = 3;

    // v0.5.0 pending application + SCREEN-space proof: the tick decides, the late hooks re-assert.
    private string _tag = "PULL";
    private int _pendingFrame = -1;
    private float _capThisFrame;
    private bool _tickApplied;
    private float _pullLastLog;
    private int _dedup;
    // v0.7.1 closed-loop state
    private float _signX = 1f, _signY = 1f;
    private bool _noDeadZone;

    // v0.7.3 closed-loop state. The game consumes the synthesised mouse motion in its own input phase, so a
    // write can only be graded on the NEXT pull frame; v0.7.1 graded it in the same frame (vpBefore==vpAfter),
    // which meant SIGN_CAL never fired and a wrong sign ran away into the cone gate.
    private float _pendVpX, _pendVpY;      // the target's offset when the pending write happened
    private int _pendMdx, _pendMdy;        // what we pushed then (0 = no evidence for that axis)
    private int _pendTargetId = -1;
    private float _pendTime = -99f;
    private bool _pendValid;
    private int _awayX, _awayY;            // consecutive "away" confirmations per axis
    private int _towardX, _towardY;        // consecutive "toward" confirmations per axis
    private int _flipsX, _flipsY;          // SIGN_CAL_FLIP counters (instability probe)
    private bool _settledX, _settledY;     // sign proven by three consecutive "toward" results

    // v0.7.4 (item A) anti-jitter state: the slew-limited aim direction and the velocity-adaptive dead zone (the
    // target's SCREEN speed). Both smooth the INPUT of the loop. v0.34.0: the old camera-relative point velocity is
    // gone - the lead now comes from the shared AimSolution (world velocity of the entity anchor, α–β filtered).
    private Vector3 _aimDir;
    private Vector2 _prevVp;
    private float _prevStateTime = -1f, _vpVel, _dzUsed;
    private int _stateFrame = -1, _vpId = -1;
    // v0.7.4 (item B): the auto trigger's own line of sight for the current target.
    private Transform _targetRoot;
    private bool _losClear = true;
    private string _losBlock;

    // v0.19.0 strict line of sight (evidence: docs/evidence/outline-los-evidence.md §2). The record of the LAST
    // strict check: `Consider` fills it per candidate, then the CHOSEN target's check in Acquire overwrites
    // it, so {Tag}_GATE reports the chosen target. `losBlockedBy=` is only ever set from a REJECTED
    // candidate, which is why a wrong verdict on the chosen target used to be invisible in the log.
    private int _losMask = MASK_STRICT;
    private static int _strictMask;                  // memoized Layer.Mask union (0 = not resolved yet)
    private string _losMaskSrc = "-";
    private int _losPts, _losClearPts;
    private string _losVerdict = "-";
    private float _losBlockDist = -1f, _losOwnDist = -1f, _losTargetDist = -1f;
    private string _losOwnName = "-", _losWorldName = "-";
    private string _losOrder = "-";
    private int _losCamInside;
    private bool _losUnreadable;
    private float _losLastLog;
    /// <summary>v0.19.0: the up-to-3 strict-LOS sample points, reused (no per-frame allocation).</summary>
    private readonly LosPoint[] _pts = new LosPoint[3];
    private readonly System.Collections.Generic.HashSet<int> _seen = new();
    private Transform _heroTrans;
    // v0.37.1: the hero's ObjectID (read with _heroTrans) and its position, read once per Acquire for HeroDist.
    private int _heroId;
    private Vector3 _heroPos;
    private bool _heroPosOk;

    // v0.18.0 predictive lead: the ENTITY behind _targetPoint (chosen in Acquire) so AimPoint can read the
    // monster's server-driven velocity, plus the numbers of the last lead computation, which the {Tag}_PULL
    // line reports as `t=..ms speed=..m/s route=.. weaponSid=..`.
    private NewPlayerObject _targetObj;
    private float _leadT, _leadSpeed, _leadDeg;
    private string _leadRoute = "off";
    private string _leadClamp = "off";
    private int _leadSid = -1, _leadItem = -1;

    // v0.34.0 — THE shared solution (Features/AimSolution.cs) and its state. `_track` filters the target ENTITY's
    // anchor (`centerPointTrans` 0x90 / `gameTrans` 0x88 - the position the ESP boxes follow; the aim point itself
    // flips between bones, which is why v0.20.0 already preferred the entity) into a WORLD velocity. It belongs to
    // `_trackId`/`_trackPtr`: a target switch restarts it, never differentiates across it.
    private readonly AimSolution _sol = new();
    private AbTrack _track;
    private int _trackId = -1;
    private IntPtr _trackPtr;
    private int _generation;
    private int _genId = -1;
    private IntPtr _genPtr;
    private string _genPart;
    private AimAnchor _targetAnchor;
    private bool _engaged;
    private float _speedNext;
    private float _speedCache;
    private string _speedRoute = "-";
    private int _speedSid = -1, _speedEpoch = -1, _speedItem;

    // v0.5.1 single-writer state. v0.34.0: `_lastWriteFrame` makes it REAL - three LateUpdate postfixes call
    // LateApply and each used to push the same delta again (AIM_PULL writes/frame=2, evidence §5).
    private float _lastLateHookTime = -99f;
    private int _writesThisFrame;
    private int _lastWriteFrame = -1;
    private int _dupWrites;

    /// <summary>v0.34.0: target selection is running (some consumer is armed). The PULL itself is <see cref="Engaged"/>.</summary>
    public bool Active => _active;
    /// <summary>v0.34.0: the pull is engaged this tick (aim bind held, Aim/Enabled on).</summary>
    public bool Engaged => _active && _engaged;
    /// <summary>v0.34.0: the ONE published solution (game thread only).</summary>
    public AimSolution Solution => _sol;
    public int TargetId => _targetId;
    public float TargetDist => _targetDist;
    public string Source => _src;
    /// <summary>Angle from the crosshair to the current target in degrees (v0.6.0, for the auto trigger).</summary>
    public float TargetAngle => _targetAngle;
    /// <summary>Whether the current target passed the line-of-sight test (v0.6.0).</summary>
    public bool TargetVisible => _targetVisible;

    /// <summary>v0.15.0: the RESOLVED aim point (the weak/head centre the pull and the AutoFire trigger use) —
    /// exposed so 静默自瞄 redirects a shot at exactly the same point, not a second approximation.</summary>
    public Vector3 ResolvedPoint => _targetPoint;

    /// <summary>v0.6.1: the target's distance from the screen centre in pixels (what the player sees).</summary>
    public float TargetPxOffset
    {
        get
        {
            try
            {
                var cam = ProjectionCamera();       // v0.24.0: the camera that actually renders the view
                if (cam == null) return 9999f;
                return Mag(ViewportOffset(cam, _targetPoint)) * Screen.height;
            }
            catch { return 9999f; }
        }
    }

    public void Tick(Cfg cfg)
    {
        using var timing = CombatPerf.Measure(CombatPerf.Area.AimTick);
        try
        {
            _tag = cfg.Tag;
            // v0.30.0 (perf): ZERO cost while the aim is off - no PlayerDict walk, no probe read, no Stopwatch,
            // no allocation. The probe below is debug-only and must not keep the aim path warm.
            if (!cfg.Enabled)
            {
                if (_active) Stop(cfg);
                if (cfg.InputHeld) GateLog(cfg, "disabled");
                return;
            }
            TpsAimProbe();                       // v0.24.0: read-only TPS camera snapshot (Debug/TpsAimProbe)
            // v0.34.0: SELECTION runs whenever a consumer needs a target (pull / armed trigger / 静默自瞄 / 子弹追踪);
            // the PULL (mouse motion) additionally needs cfg.InputHeld. Up to v0.33.x both were the aim bind.
            if (!cfg.Select)
            {
                if (_active) Stop(cfg);
                return;
            }

            if (!_active) Start(cfg);
            if (_instant != cfg.Instant)
            {
                _instant = cfg.Instant;
                _losCache.Clear();
                _picks.Clear();
                _nextFullSelect = 0;
            }
            _engaged = cfg.InputHeld;
            // v0.34.1 (perf, user report "有掉帧情况" on v0.34.0): the FULL selection (every candidate, LOS, weak/head
            // resolution) runs every frame only while the PULL is engaged - exactly the v0.33.x cost. When only the
            // trigger / 静默自瞄 / 子弹追踪 need a target (selection used to be off then) it runs at 20 Hz, and the
            // frames in between only refresh the chosen target (RefreshChosen: liveness, live anchor, distance, angle,
            // α–β sample, publish). The shot hooks read the live anchor anyway, so nothing they use gets older than
            // one frame; only a target SWITCH can wait up to IdleSelectInterval.
            float nowT = Time.realtimeSinceStartup;
            bool full = _engaged || nowT >= _nextFullSelect || !RefreshChosen(cfg);
            if (!full) { _tickApplied = false; _lightTicks++; return; }
            _nextFullSelect = nowT + IdleSelectInterval;
            _fullTicks++;
            _rays = 0; _ovl = 0; _losBudgetUsed = 0; _losCacheHit = 0;
            _tickSw.Restart();
            ResetGates();
            Acquire(cfg);
            Publish(cfg);
            CombatPerf.Candidates(_cands, _cands - _gateRange - _gateCone, _rays, _ovl);
            GateLog(cfg, null);
            if (_engaged && _targetId >= 0 && _hasPoint) Pull(cfg);
            else _tickApplied = false;
            _tickSw.Stop();
            CostLog();
        }
        catch (Exception e)
        {
            try { _tickSw.Stop(); } catch { }
            ClearSelection();
            if (++_failLog % 60 == 1) Plugin.Heartbeat(cfg.Tag + "_ERR", e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>
    /// v0.30.0 (perf evidence) — `AIM_COST ms=.. cands=.. rays=.. losCacheHit=.. budget=used/24`. One line per
    /// second while the aim is engaged and the level is live. `rays`/`ovl` count REAL Physics calls made by this
    /// tick (see <see cref="CastPoint"/>), so "the aim is the frame drop" and "the cache works" are both
    /// provable from one session. Log only.
    /// </summary>
    private void CostLog()
    {
        try
        {
            if (!Plugin.InLevel) return;
            float now = Time.realtimeSinceStartup;
            if (now - _costLastLog < 1f) return;
            _costLastLog = now;
            // v0.34.1: full= / light= are the full selections vs the cheap refresh frames since the last line
            // (light > 0 only while the pull is NOT engaged); dictCache= the cached PlayerDict enemies.
            Plugin.Heartbeat("AIM_COST",
                $"ms={_tickSw.Elapsed.TotalMilliseconds:F2} cands={_cands} rays={_rays} ovl={_ovl} " +
                $"losCacheHit={_losCacheHit} budget={_losBudgetUsed}/{LosBudget} losBudgetDrop={_gateLosBudget} " +
                $"full={_fullTicks} light={_lightTicks} pull={(_engaged ? 1 : 0)} dictCache={_dictEnemyCache.Count} bufFallback={_bufFallbacks} " +
                $"reach={_reachRays}/{ReachBudget} zoneScans={HitZones.Scans} tagReads={HitZones.TagReads}");
            _fullTicks = 0; _lightTicks = 0;
        }
        catch { }
    }

    private void Start(Cfg cfg)
    {
        _active = true;
        _nextFullSelect = 0;
        _lastCap = -1f;
        Plugin.Heartbeat(cfg.Tag + "_PRESS",
            $"selection engaged pull={(cfg.InputHeld ? 1 : 0)} cap={cfg.CapDegPerSec:F1}deg/s cone={cfg.ConeDegrees:F0}deg " +
            $"pullCone={cfg.PullCone:F0}deg range={cfg.MaxRange:F0}m visibleOnly={cfg.RequireVisibleRay} {cfg.Note?.Invoke()}");
    }

    private void Stop(Cfg cfg)
    {
        _active = false;
        _engaged = false;
        ClearSelection();
        Plugin.Heartbeat(cfg.Tag + "_RELEASE", "selection stopped; no game state was modified");
    }

    private void ClearSelection()
    {
        _tickApplied = _hasPoint = _pendValid = _heroPosOk = false;
        _targetId = _trackId = _genId = _stateFrame = _pendingFrame = _vpId = -1;
        _targetObj = _best = _cur = null;
        _targetAnchor = _bestAnchor = _curAnchor = default;
        _targetRoot = _heroTrans = null;
        _heroId = 0;
        _aimDir = _targetPoint = _checkedPoint = default;
        _vpVel = _targetDist = _targetAngle = 0;
        _prevStateTime = -1f;
        _targetVisible = _losClear = false;
        _targetObjective = ZhuLongTargets.Kind.None;
        _src = _pointKind = "-";
        _sol.Clear();
        _track.Reset();
        _nextFullSelect = _heroTransNext = _dictCacheNext = _speedNext = 0;
        _pool.Clear();
        _seen.Clear();
        _dictEnemyCache.Clear();
        _ufoLive.Clear();
        _ufoLiveNext.Clear();
        _picks.Clear();
        _losCache.Clear();
    }

    private void ResetGates()
    {
        _monsterCount = 0;
        _dictEnemies = 0;
        _gateFilter = _gateNoPoint = _gateRange = _gateCone = _gateLos = 0;
        _gateSkipInv = _gateSkipHp0 = _gateSkipStone = _gateSkipFar = _gateSkipGlass = _gateSkipDecoy = _gateSkipUfo = 0;
        _gateShieldKeep = _gateGlassKeep = _gateFlyKeep = _gateHideKeep = 0;
        _gateLosBudget = 0;
        _nearestKind = null;
        _nearestFail = "no-targets";
        _losBlockedBy = null;
        LosReset();                        // v0.19.0: per-tick strict-LOS record (the chosen target fills it)
        _nearestRaw = null;
        _best = null;
        _bestDist = float.MaxValue;
        _bestPoint = Vector3.zero;
        _bestAnchor = default;
        _bestKind = "-";
        _bestKindSrc = "-";
        _nearestDist = float.MaxValue;
        _hasPoint = false;
        _bestScore = float.MaxValue;
        _bestObjective = _curObjective = ZhuLongTargets.Kind.None;
        _curWeak = _bestWeak = false;
        _bestAngle = 0f;
        _bestVisible = true;
        _cur = null;
        _curScore = -1f;
        _curFail = null;
        _curAnchor = default;
        _cands = 0;
        // v0.4.9: _targetId is deliberately NOT reset here - resetting it every tick made the TARGET
        // line fire on every frame (~100 lines/s in the user's session). It is cleared only when the
        // target is actually lost.
    }

    /// <summary>v0.4.8: both enemy sources, one gate set.</summary>
    private void Acquire(Cfg cfg)
    {
        using var timing = CombatPerf.Measure(CombatPerf.Area.Acquire);
        // v0.20.2/v0.35.0: the aim-point cache holds Collider proxies across frames. A level change invalidates every
        // one of them; the per-use liveness checks are the second line of defence.
        if (_pickEpoch != Plugin.LevelEpoch)
        {
            _pickEpoch = Plugin.LevelEpoch;
            _picks.Clear();
        }
        _reachRays = 0;
        // v0.30.0: the LOS cache is per-LEVEL too (a new level reuses ObjectIDs for different entities).
        if (_losCacheEpoch != Plugin.LevelEpoch) { _losCacheEpoch = Plugin.LevelEpoch; _losCache.Clear(); }
        // v0.36.8: last tick's live saucers become the reference list; this tick's are collected afresh.
        (_ufoLive, _ufoLiveNext) = (_ufoLiveNext, _ufoLive);
        _ufoLiveNext.Clear();
        if (_ufoLiveEpoch != Plugin.LevelEpoch) { _ufoLiveEpoch = Plugin.LevelEpoch; _ufoLive.Clear(); }
        var cam = CameraTransform();
        Vector3 eye = cam != null ? cam.position : Vector3.zero;
        Vector3 fwd = cam != null ? cam.forward : Vector3.forward;
        _acqEye = eye; _acqFwd = fwd;
        float nowA = Time.realtimeSinceStartup;
        // v0.34.1 (perf): two reflection reads per tick -> once a second (and immediately when the cached proxy died).
        if (nowA >= _heroTransNext || !GameApi.Alive(_heroTrans))
        {
            _heroTransNext = nowA + 1f;
            try
            {
                var h = GameApi.GetStatic("AimAssistCtrl", "HeroObj");
                _heroTrans = GameApi.GetInst(h, "gameTrans") as Transform;
                _heroId = h == null ? 0 : GameApi.I(GameApi.GetInst(h, "ObjectID"));   // v0.37.1: for STATE_CENSUS
            }
            catch { _heroTrans = null; _heroId = 0; }
        }
        // v0.37.1: one hero-position read per tick (抵近射击 distance + STATE_CENSUS), and the census' per-tick budget.
        _heroPosOk = false;
        try { if (_heroTrans != null) { _heroPos = _heroTrans.position; _heroPosOk = true; } } catch { }
        _censusReads = 0;
        GlassFlush();               // v0.37.4: one queued GLASS_SHOT line per 0.2 s
        if (nowA >= _censusHeroNext && _heroId != 0) { _censusHeroNext = nowA + CensusHeroEvery; CensusHero(_heroId); }

        // source 1 - the game's monster list
        _seen.Clear();
        _dedup = 0;
        _pool.Clear();
        // Normal monster enumeration requires the monster bit. Zhulong adds its
        // breakable points to the attackable-build list instead, even for a point
        // attached to an ordinary (non-targetable) pillar.
        bool arena = ZhuLongTargets.Active;
        if (arena) GatherCrystals(cfg, eye, fwd, nowA);
        var monsters = NewPlayerManager.GetMonsters();
        if (monsters != null)
        {
            _monsterCount = monsters.Count;
            for (int i = 0; i < monsters.Count; i++)
            {
                var m = monsters[i];
                if (m == null) continue;
                try
                {
                    if (arena)
                    {
                        if (ZhuLongTargets.IsPillar(m)) continue;
                        if (ZhuLongTargets.Shape(m.Shape))
                        {
                            ConsiderCrystal(m, cfg, eye, fwd, nowA);
                            continue;
                        }
                    }
                    if (!_seen.Add(m.ObjectID)) continue;
                }
                catch { continue; }
                Consider(m, "monsters", cfg, eye, fwd);
            }
        }

        // source 2 - PlayerDict entries the ESP classifies as Enemy (deduped by entity id, v0.5.0).
        // v0.34.1 (perf): the dictionary is WALKED at most every 0.25 s into `_dictEnemyCache` (the walk boxes an
        // IL2CPP enumerator and one KeyValuePair per entry - ~70 entries, of which ~2 are enemies, every frame);
        // every tick only re-checks the cached enemies (proxy alive + still in the dictionary).
        var dict = NewPlayerManager.PlayerDict;
        if (dict != null)
        {
            if (nowA >= _dictCacheNext || _dictCacheEpoch != Plugin.LevelEpoch || _dictArena != arena)
            {
                _dictArena = arena;
                _dictCacheNext = nowA + DictCacheTtl;
                _dictCacheEpoch = Plugin.LevelEpoch;
                _dictEnemyCache.Clear();
                foreach (var kv in dict)
                {
                    var o = kv.Value;
                    if (o == null) continue;
                    if (EspTables.Classify((int)o.FightType) != EspCategory.Enemy &&
                        !(arena && ZhuLongTargets.Shape(o.Shape))) continue;
                    _dictEnemyCache.Add(kv.Key);
                }
            }
            for (int i = 0; i < _dictEnemyCache.Count; i++)
            {
                int oid = _dictEnemyCache[i];
                if (_seen.Contains(oid)) { _dedup++; continue; }
                NewPlayerObject o;
                try
                {
                    // The list caches ids only. Never invoke a stale proxy after removal or id reuse.
                    if (!dict.TryGetValue(oid, out o) || !GameApi.Alive(o) || o.ObjectID != oid) continue;
                    if (arena)
                    {
                        if (ZhuLongTargets.IsPillar(o)) continue;
                        if (ZhuLongTargets.Shape(o.Shape))
                        {
                            ConsiderCrystal(o, cfg, eye, fwd, nowA);
                            continue;
                        }
                    }
                    if (EspTables.Classify((int)o.FightType) != EspCategory.Enemy) continue;
                }
                catch { continue; }
                _seen.Add(oid);
                _dictEnemies++;
                Consider(o, "playerDict", cfg, eye, fwd);
            }
        }

        // v0.30.0 (perf): ONE budgeted LOS pass, nearest first, instead of one per candidate in source order.
        ResolveCandidates(cfg);
        if (arena) LogCrystalScan();

        // v0.6.0 sticky target choice: keep the current target unless it is gone or another candidate
        // beats it by SwitchMargin percent. This is what stops snap-switching between two enemies.
        NewPlayerObject chosen;
        string reason;
        if (KeepCurrentClass())
        {
            float margin = Math.Max(0f, cfg.SwitchMargin) / 100f;
            if (_best == null || _best == _cur || _bestScore > _curScore * (1f - margin))
            {
                chosen = _cur;
                reason = _best == _cur ? "kept" : "kept(sticky)";
            }
            else
            {
                chosen = _best;
                reason = "better";
            }
        }
        else if (_best != null)
        {
            chosen = _best;
            reason = _curFail != null ? _curFail : "new";
        }
        else
        {
            _targetId = -1;
            _hasPoint = false;
            _targetObj = null;
            _targetAnchor = default;
            LosReset();                   // v0.19.0: no chosen target -> no verdict (the AIM_GATE los fields stay "-")
            if (Plugin.ShouldLog(cfg.Tag + "_LOST", 2.0))
                Plugin.Heartbeat(cfg.Tag + "_LOST", $"no candidate (cands={_cands})");
            Aim360Probe(cfg);             // v0.24.0: still report the census (best=-1) while the probe is on
            return;
        }

        bool useCur = chosen == _cur;
        float cDist = useCur ? _curDist : _bestDist;
        Vector3 cPoint = useCur ? _curPoint : _bestPoint;
        AimAnchor cAnchor = useCur ? _curAnchor : _bestAnchor;
        string cKind = useCur ? _curKind : _bestKind;
        string cSrc = useCur ? _curSrc : _bestKindSrc;
        float cAngle = useCur ? _curAngle : _bestAngle;
        bool cVis = useCur ? _curVisible : _bestVisible;
        float cScore = useCur ? _curScore : _bestScore;

        bool switched = chosen.ObjectID != _targetId || GameApi.Ptr(chosen) != _sol.ObjPtr;
        if (switched)
        {
            _aimDir = default;
            _vpId = -1;
            _pendValid = false;
            _targetId = chosen.ObjectID;
            float now2 = Time.realtimeSinceStartup;
            if (now2 - _targetLastLog >= 0.5f)
            {
                _targetLastLog = now2;
                Plugin.Heartbeat(cfg.Tag + "_TARGET",
                    $"id={chosen.ObjectID} sid={chosen.SID} fightType={(int)chosen.FightType} dist={cDist:F1} " +
                    $"angle={cAngle:F1} score={cScore:F1} src={cSrc} point={cKind} " +
                    $"switch=yes reason={reason} cands={_cands} world=({cPoint.x:F1},{cPoint.y:F1},{cPoint.z:F1})");
            }
        }
        else
        {
            float now3 = Time.realtimeSinceStartup;
            if (now3 - _targetLastLog >= 1f)
            {
                _targetLastLog = now3;
                Plugin.Heartbeat(cfg.Tag + "_PICK",
                    $"target={_targetId} score={cScore:F1} angle={cAngle:F1} dist={cDist:F1} " +
                    $"kept reason={reason} cands={_cands} src={cSrc} point={cKind}");
            }
        }

        _src = cSrc;
        _targetObjective = useCur ? _curObjective : _bestObjective;
        _targetDist = cDist;
        _targetPoint = _checkedPoint = cPoint;
        _targetAnchor = cAnchor;
        _pointKind = cKind;
        _targetAngle = cAngle;
        _targetVisible = cVis;
        _hasPoint = true;
        _targetObj = GameApi.Alive(chosen) ? chosen : null;   // v0.20.2: never keep a dead proxy for the lead
        Aim360Probe(cfg);                                     // v0.24.0: Debug/Aim360Probe (log only, 1/s, <=100)

        // v0.7.4 (item B) / v0.19.0: ONE strict line-of-sight check per tick for the CHOSEN target. It feeds
        // the AUTO TRIGGER's `_losClear` gate (independent of Aim/RequireVisibleRay, which gates only the aim
        // itself, so the auto trigger would otherwise silently pass when the aim's ray is off) and the
        // per-target AIM_LOS line - both use the SAME strict predicate as the aim. v0.19.0: the check now
        // runs even when Settings.AutoFireRequireVisible is off (it only logs then), because `losBlockedBy=`
        // is set from a REJECTED candidate and the chosen target's own verdict was invisible before
        // (evidence note §2.6). The duplicate work when Aim/RequireVisibleRay is on is one extra strict
        // check per frame (3 rays + 1 overlap) on the single chosen entity.
        _targetRoot = chosen.gameTrans;
        _losClear = _targetObjective == ZhuLongTargets.Kind.None && !cfg.Instant && !Eff.FireVisible;
        _losBlock = null;
        try
        {
            if (_targetRoot != null)
            {
                var losCam = CameraManager.MainCameraCom;
                if (losCam != null)
                {
                    var losEye = losCam.transform.position;
                    // v0.30.0: force=true - the CHOSEN target is never served from the cache and never denied by
                    // the budget; this verdict is what the auto trigger reads.
                    bool los = LosGate(chosen, losEye, losCam.transform.forward, _targetPoint, true, out _losBlock, out _,
                        _targetObjective != ZhuLongTargets.Kind.None);
                    // v0.32.0 (review #8): the AUTO TRIGGER fails CLOSED. The aim keeps its deliberate fail-open
                    // policy for an unreadable ray (v0.19.0, so 仅可见 never makes the pull useless), but a shot
                    // must never be fired on a verdict nobody could compute: an exception in the LOS gate or a
                    // Physics failure (losUnreadable) now counts as "blocked" for the trigger.
                    if (Eff.FireVisible || cfg.Instant || _targetObjective != ZhuLongTargets.Kind.None)
                    {
                        bool unsure = _losGateErr || _losUnreadable;
                        _losClear = los && !unsure;
                        if (unsure) _losBlock = _losGateErr ? "los-error" : "los-unreadable";
                    }
                    LogLos(chosen);
                }
            }
        }
        catch
        {
            // v0.32.0 (review #8): fail CLOSED for the trigger (was _losClear = true, i.e. fire through walls).
            _losClear = _targetObjective == ZhuLongTargets.Kind.None && !cfg.Instant && !Eff.FireVisible;
            _losBlock = "los-error";
        }
        if (_targetObjective != ZhuLongTargets.Kind.None && !_losClear)
        {
            // A blocked final ray must also invalidate steering and silent aim.
            _hasPoint = false;
            _targetObj = null;
            _targetAnchor = default;
            _targetId = -1;
            return;
        }
        if (switched && _targetObjective != ZhuLongTargets.Kind.None && _crystalLogs < 80 &&
            Plugin.ShouldLog("ZHULONG_TARGET", 0.25))
        {
            _crystalLogs++;
            Plugin.Heartbeat("ZHULONG_TARGET", $"kind={_targetObjective} id={chosen.ObjectID} shape={chosen.Shape} owner={chosen.playerProp.Owner} point={cKind} dist={cDist:F1}");
        }
    }

    /// <summary>
    /// v0.34.0 — publish THE solution of this tick (docs/evidence/silent-tracking-evidence.md §6): identity (ObjectID +
    /// native pointer + LevelEpoch), a generation that changes on a target switch OR an aim-part switch, the live
    /// anchor of the aim point, the α–β WORLD velocity of the entity anchor, both line-of-sight verdicts, and the
    /// weapon key + bullet speed (resolved at most every 0.25 s; BulletSpeed caches the weapon table per id).
    /// Every consumer (pull late write, trigger, 静默自瞄, 子弹追踪) reads only this. No game state is written.
    /// </summary>
    private void Publish(Cfg cfg)
    {
        var s = _sol;
        float now = Time.realtimeSinceStartup;
        if (_targetId < 0 || !_hasPoint || _targetObj == null)
        {
            if (s.Valid) s.Clear();
            _track.Reset();
            _trackId = -1;
            return;
        }
        IntPtr ptr = GameApi.Ptr(_targetObj);
        string part = PartFamily(_pointKind);
        if (_targetId != _genId || ptr != _genPtr || !string.Equals(part, _genPart, StringComparison.Ordinal))
        {
            _generation++;
            _genId = _targetId; _genPtr = ptr; _genPart = part;
        }
        if (_trackId != _targetId || _trackPtr != ptr) { _track.Reset(); _trackId = _targetId; _trackPtr = ptr; }
        if (EntityPos(_targetObj, out var ep)) _track.Update(ep, now);

        s.Valid = true;
        s.Objective = _targetObjective;
        s.TargetId = _targetId;
        s.Obj = _targetObj;
        s.ObjPtr = ptr;
        s.Epoch = Plugin.LevelEpoch;
        s.Generation = _generation;
        s.Part = _pointKind;
        s.Anchor = _targetAnchor;
        s.Point = _targetPoint;
        s.VelocityOk = _track.Ok;
        s.Velocity = _track.Ok ? _track.V : Vector3.zero;
        s.SampleTime = now;
        s.SampleFrame = Time.frameCount;
        s.Distance = _targetDist;
        s.AngleDeg = _targetAngle;
        s.Visible = _targetVisible;
        s.LosClear = _losClear;
        s.LosBlock = _losBlock;
        try { s.Predict = Eff.Predict; } catch { s.Predict = false; }
        try { s.LeadMs = Mathf.Clamp(Settings.AimLeadMs.Value, 0f, 500f); } catch { s.LeadMs = 0f; }
        try { s.MaxLeadDeg = Mathf.Max(0f, Settings.AimMaxLeadDeg.Value); } catch { s.MaxLeadDeg = 0f; }
        int activeItem = BulletSpeed.CurrentWeaponId();
        if (now >= _speedNext || _speedEpoch != Plugin.LevelEpoch || _speedItem != activeItem)
        {
            _speedItem = activeItem;
            _speedEpoch = Plugin.LevelEpoch;
            _speedNext = now + 0.25f;
            _speedCache = BulletSpeed.Resolve(out _speedRoute, out _speedSid, out _leadItem, out _, out _, out _);
            _leadSid = _speedSid;
        }
        s.Speed = _speedCache;
        s.SpeedRoute = _speedRoute;
        s.WeaponKey = _speedSid;
    }

    /// <summary>v0.34.1 (perf): the full-selection period while the pull is NOT engaged (trigger / silent / tracking only).</summary>
    private const float IdleSelectInterval = 0.05f;
    private float _nextFullSelect;
    private int _fullTicks, _lightTicks;

    /// <summary>
    /// v0.34.1 (perf) — a frame between two idle full selections: keep the chosen target and re-sample it from the
    /// current camera (proxy alive + same native pointer, not dead, live anchor, inside the range and the selection
    /// cone; v0.37.6: a hidden model no longer drops it), then publish (the α–β filter wants every frame). Returns false when a full selection is needed
    /// NOW (the target is gone or out of its gates). With no target there is nothing to refresh and it returns true:
    /// the next 20 Hz pass looks again. The LOS verdicts are the last full pass's (≤ IdleSelectInterval old).
    /// </summary>
    private bool RefreshChosen(Cfg cfg)
    {
        if (_targetId < 0 || !_hasPoint || _targetObj == null) return true;
        var o = _targetObj;
        try
        {
            var dict = NewPlayerManager.PlayerDict;
            if (!_sol.Valid || _sol.Epoch != Plugin.LevelEpoch || _sol.ObjPtr == IntPtr.Zero ||
                dict == null || !dict.TryGetValue(_targetId, out var current) ||
                GameApi.Ptr(current) != _sol.ObjPtr || !GameApi.Alive(o) || GameApi.Ptr(o) != _sol.ObjPtr ||
                o.ObjectID != _targetId) return false;
            if (_targetObjective != ZhuLongTargets.Kind.None &&
                (!ZhuLongTargets.Matches(o, _targetObjective) || _targetAnchor.T == null ||
                 !_targetAnchor.T.gameObject.activeInHierarchy)) return false;
            var pp = o.playerProp;
            if (pp != null && pp.Dead != 0) return false;
            if (IsDecoy(o)) return false;      // v0.36.0: Aim/SkipDecoys switched on while a decoy was chosen
        }
        catch { return false; }
        if (!_targetAnchor.TryEval(out var p)) return false;
        var cam = CameraTransform();
        if (cam == null) return false;
        Vector3 eye = cam.position, fwd = cam.forward;
        if ((cfg.RequireVisibleRay || Eff.FireVisible || _targetObjective != ZhuLongTargets.Kind.None) &&
            (Vector3.Distance(eye, _acqEye) > LosSamePoint || Vector3.Distance(p, _checkedPoint) > LosSamePoint))
            return false;
        Vector3 to = p - eye;
        float d = to.magnitude;
        if (!float.IsFinite(d) || !float.IsFinite(cfg.MaxRange) || d > cfg.MaxRange) return false;
        float ang = d > 0.01f ? Vector3.Angle(fwd, to) : 0f;
        bool allRound = cfg.SelectAll || cfg.ConeDegrees >= 180f;
        if (!allRound && ang > cfg.ConeDegrees) return false;
        _targetPoint = p;
        _targetDist = d;
        _targetAngle = ang;
        Publish(cfg);
        return true;
    }

    /// <summary>v0.34.0: the aim-part family of a point kind - a weak ↔ body switch is a new generation.</summary>
    private static string PartFamily(string kind)
    {
        if (string.IsNullOrEmpty(kind)) return "-";
        if (kind.StartsWith("weak", StringComparison.Ordinal)) return "weak";
        return kind.IndexOf("game", StringComparison.Ordinal) >= 0 ? "game" : "center";
    }

    /// <summary>
    /// v0.20.0/v0.34.0 — the target ENTITY's own world position, read from the SAME anchor the ESP boxes follow
    /// (`NewPlayerObject.centerPointTrans` 0x90, else `gameTrans` 0x88). It only moves when the entity moves, so
    /// filtering it gives the translation velocity a lead needs - unlike the resolved aim point, which flips between
    /// bones. Typed interop reads (no reflection); false when nothing readable is left.
    /// </summary>
    private static bool EntityPos(NewPlayerObject o, out Vector3 p)
    {
        p = Vector3.zero;
        try
        {
            if (o == null || !GameApi.Alive(o)) return false;
            Transform t = o.centerPointTrans;
            if (t == null) t = o.gameTrans;
            if (t == null) return false;
            p = t.position;
            return Ballistics.Finite(p);
        }
        catch { return false; }
    }

    private bool KeepCurrentClass() =>
        _cur != null && _curScore >= 0f && _curObjective == _bestObjective && _curWeak == _bestWeak;

    private void GatherCrystals(Cfg cfg, Vector3 eye, Vector3 fwd, float now)
    {
        _crystals = default;
        try
        {
            var list = NewPlayerManager.CanAttackBuildLst;
            if (list == null) return;
            _crystals.Buildings = list.Count;
            for (int i = 0; i < _crystals.Buildings; i++)
            {
                var obj = list[i];
                if (!GameApi.Alive(obj) || !ZhuLongTargets.Shape(obj.Shape)) continue;
                ConsiderCrystal(obj, cfg, eye, fwd, now);
            }
        }
        catch (Exception ex)
        {
            if (_crystalErrors < 10 && Plugin.ShouldLog("ZHULONG_ERR", 5))
            {
                _crystalErrors++;
                Plugin.Heartbeat("ZHULONG_ERR", ex.Message);
            }
        }
    }

    private void LogCrystalScan()
    {
        if (_crystalScans >= 120 || !Plugin.ShouldLog("ZHULONG_SCAN", 5)) return;
        _crystalScans++;
        var v = _crystals;
        Plugin.Heartbeat("ZHULONG_SCAN",
            $"builds={v.Buildings} crystals={v.Crystals} eligible={v.Eligible} blocked={v.Blocked} budget={v.Budget} " +
            $"immune={v.Immune} owner={v.NoOwner} inactive={v.Inactive} stale={v.Stale} noPoint={v.NoPoint} " +
            $"outside={v.Outside} first={v.FirstSkip ?? "-"} best={_bestObjective} epoch={Plugin.LevelEpoch}");
    }

    private void ConsiderCrystal(NewPlayerObject obj, Cfg cfg, Vector3 eye, Vector3 fwd, float now)
    {
        int id = obj.ObjectID;
        if (_seen.Contains(id)) return;
        var kind = ZhuLongTargets.Classify(obj, out string reason);
        // Leave the id available for a replacement in the other sources this tick.
        if (reason == "stale" || reason == "unreadable") { _crystals.Skip(reason); return; }
        _seen.Add(id);
        _crystals.Crystals++;
        if (kind == ZhuLongTargets.Kind.None) { _crystals.Skip(reason); return; }
        if (!ZhuLongTargets.AimAt(obj, kind, now, out var point, out var anchor, out string part))
        { _crystals.Skip("aim"); return; }
        var delta = point - eye;
        float distance = delta.magnitude;
        if (!float.IsFinite(distance) || !float.IsFinite(cfg.MaxRange) || distance < 0.01f || distance > cfg.MaxRange)
        { _crystals.Skip("range"); return; }
        float angle = Vector3.Angle(fwd, delta);
        if (!float.IsFinite(angle) || (!cfg.SelectAll && angle > cfg.ConeDegrees))
        { _crystals.Skip("cone"); return; }
        _crystals.Eligible++;
        _cands++;
        _pool.Add(new Cand
        {
            O = obj, P = point, A = anchor, Kind = part, D = distance, Ang = angle,
            Src = kind == ZhuLongTargets.Kind.Point ? "zhulong-point" : "zhulong-core",
            Objective = kind
        });
    }

    private bool _losGateErr;   // v0.32.0 (review #8): the last LosGate call threw (aim: fail-open, trigger: blocked)

    private string _bestKindSrc = "-";

    /// <summary>Applies the identical gate set to one candidate from either source.</summary>
    private void Consider(NewPlayerObject o, string src, Cfg cfg, Vector3 eye, Vector3 fwd)
    {
        if (o == null) return;

        // v0.36.0: 钱龙分身 (Aim/SkipDecoys, default ON; docs/evidence/money-dragon-decoy-evidence.md). Checked FIRST - two
        // int reads - so a decoy costs no HP / shield read and no ray. It only removes the decoy from the selection; ESP /
        // outline / skeleton still draw it.
        if (IsDecoy(o, src))
        {
            _gateSkipDecoy++;
            if (Plugin.ShouldLog("TARGET_SKIP_DECOY", 1.0)) Plugin.Heartbeat("TARGET_SKIP",
                $"reason=decoy id={o.ObjectID} sid={o.SID} shape={o.Shape} fightType={(int)o.FightType} src={src}");
            if (o.ObjectID == _targetId) _curFail = "decoy";
            return;
        }

        bool ignoreInv = false;
        try { ignoreInv = Eff.IgnoreInvincible; } catch { }

        // v0.4.9: read the raw alive flags and log them when a candidate is filtered out. The v0.4.8
        // filter rejected every PlayerDict enemy as "dead" while the ESP drew them, so the values (and
        // which read was responsible) must be visible. A bogus read must not silently empty the list.
        bool hide = false;
        int dead = 0, fight = 0;
        long hp = -1, hpMax = -1;
        // v0.30.0 (perf): `gameTrans` is read ONCE per candidate and handed to TargetPoint / the LOS gate -
        // the old code reflected it again inside TargetPoint (twice) and in the gate, i.e. up to 3 reads.
        Transform gTrans = null;
        try { hide = o.IsHide; } catch { }
        try
        {
            var p = o.playerProp;
            if (p != null) { dead = p.Dead; hp = p.HP; hpMax = p.HPMax; fight = p.FightMark; }
        }
        catch { }
        try { gTrans = o.gameTrans; } catch { }

        // v0.25.0 — 守护 (Shielding): read the shield/armour layer that sits ON TOP of HP, next to the HP read.
        // Field/line evidence lives in the block comment above ReadShieldLayer(). The layer counts as "alive"
        // while Shield>0 or Armor>0.
        ShieldLayer layer = ReadShieldLayer(o);

        // v0.28.0 — the server IGNORE-DAMAGE bit (fight & 1) is NOT proof of invincibility while a 守护 layer is
        // up. Session evidence (2026-10-21, plugin-heartbeat.log):
        //   TARGET_SKIP ... detail=wudi id=268439514 sid=21411 hp=7546542 hpMax=7546542 fight=5
        //                 shield=6087885 shieldMax=6087885 armor=0 layerRead=1
        //   TARGET_SKIP ... detail=wudi id=268439526 ... fight=5 shield=0 armor=5676953 layerRead=1
        // i.e. the shielded/armoured monster carries the same bit the game's own CheckWudi tests, yet it is
        // killable — so `wudi` alone used to drop it (the user had to break the shield by hand). `wudi` is now
        // only invincibility when the layer is empty (or unreadable: keep the old, conservative behaviour).
        bool wudi = (fight & 1) != 0;

        // v0.25.0 — 守护/护盾 is NOT invincibility (user report 2026-10-21): it grants the monster (and its
        // neighbours) an extra shield/armour layer, the enemy still dies to normal damage. v0.24.1 treated an
        // empty HP bar as death, which dropped every shielded monster from the pull (龙陵墓穴 10% / 安西大漠
        // 20% / 山海双屿 30%). The bar is now only trusted when the layer is readable AND empty:
        //     hpEmpty = hp<=0 && hpMax>0                     (the legacy "empty bar" read)
        //     hpDead  = hpEmpty && layer.Read && !layer.Alive
        // An unreadable layer leaves hpDead false, so only dead/hide and wudi/undie/undead can reject — the
        // contract's fallback (v025-contract §2/§3: 读不到护盾就退化为只信 wudi/undie/不朽，不信血条).
        bool hpEmpty = hp <= 0 && hpMax > 0;
        bool hpDead = hpEmpty && layer.Read && !layer.Alive;

        // v0.37.6 — 隐身 / 烟雾 (user report 2026-10-31, docs/evidence/hidden-monster-evidence.md): IsHide is NOT death.
        // Its only writers are OCMat.HideModel / ShowModel (a material fade run by monster behaviours, e.g. the 精英马贼隐士
        // stealth), its only game readers are the two blood bars - the game's own aim assist / lock / auto-shoot never read
        // it - and a hidden monster's shield fell 71.4M -> 19.7M in the 2026-10-31 session. A hidden live monster therefore
        // stays a candidate; dead / hp0 / the invincibility rules below apply to it unchanged.
        bool filtered = dead != 0 || (hpDead && !ignoreInv);
        if (filtered)
        {
            _gateFilter++;
            if (_nearestRaw == null)
            {
                // v0.22.0: the raw line now also names the invincibility inputs, so a session can settle which
                // flag actually flips (docs/evidence/ignore-invincible-evidence.md §5.1). v0.25.0 adds the shield layer,
                // v0.28.0 the derived wudi bit.
                bool undead = false; int undie = 0;
                try { undead = o.unDeadNotAim; } catch { }
                try { undie = UndieFlags(o); } catch { }
                _nearestRaw = $"hp={hp} hpMax={hpMax} dead={dead} hide={hide} undead={(undead ? 1 : 0)} " +
                              $"undie={undie} fight={fight} wudi={(wudi ? 1 : 0)} " + layer.Text +
                              $" src={src} why={(dead != 0 ? "dead" : "hp")}";
            }
            if (o.ObjectID == _targetId) _curFail = "dead";
            return;
        }

        CensusMonster(o, gTrans);   // v0.37.1: STATE_CENSUS (log only, budgeted, once per entity per level)

        // v0.36.8: 贯月仓 (docs/evidence/ufo-cannon-evidence.md). The saucer's cannons are monsters of their own that keep
        // dead=0 / IsHide=false while the dead saucer's wreck flies off the map, so a cannon only stays a candidate while a
        // saucer that passed this filter last tick is within UfoHostRadius. Always on, like `dead` above: the host is
        // dead, the cannon is not "invincible".
        int ufo = UfoKind(o, out int ufoBy);
        if (ufo == UfoSaucer)
        {
            if (!hpDead && gTrans != null) { try { _ufoLiveNext.Add(gTrans.position); } catch { } }
            UfoProbe(o, ufo, ufoBy, hp, hpMax, dead, hide, fight, float.NaN, hpDead ? "hp0" : "live", gTrans);
        }
        else if (ufo == UfoCannon)
        {
            float host = UfoHostDist(gTrans);
            bool orphan = host > UfoHostRadius;   // NaN (own position unreadable) keeps it: fail-open
            UfoProbe(o, ufo, ufoBy, hp, hpMax, dead, hide, fight, host, orphan ? "skip" : "keep", gTrans);
            if (orphan)
            {
                _gateSkipUfo++;
                if (Plugin.ShouldLog("TARGET_SKIP_UFO", 1.0)) Plugin.Heartbeat("TARGET_SKIP",
                    $"reason=ufo-part id={o.ObjectID} sid={o.SID} host={UfoHostText(host)} hp={hp} hpMax={hpMax} " +
                    $"dead={dead} fight={fight} src={src}");
                if (o.ObjectID == _targetId) _curFail = "ufo-part";
                return;
            }
        }

        // v0.22.0: 忽略无敌/空血 (Aim/IgnoreInvincible, default OFF). Pure read - it only removes candidates
        // from the pull; ESP / outline / skeleton still draw them. When the toggle is ON the hp0 case is
        // classified here instead of the legacy filter above, so the skip counters and the reason line stay
        // honest without changing the immediate dead/hide behaviour.
        if (ignoreInv)
        {
            if (SkipInvincible(o, hp, hpMax, layer, fight, out var detail, out var undead2, out var undie2))
            {
                bool glassHold = detail == "glass-pending" || detail == "glass-wait";
                if (detail == "hp0") _gateSkipHp0++;
                else if (detail == "stone") _gateSkipStone++;
                else if (glassHold) _gateSkipGlass++;
                else _gateSkipInv++;
                // v0.36.9: a 沉睡石像 room holds dozens of petrified monsters - they get their own 1 line/s, so the other
                // reasons are still logged in that room (v0.37.2: the same for the 琉璃屏障 holds).
                if (Plugin.ShouldLog(detail == "stone" ? "TARGET_SKIP_STONE" : glassHold ? "TARGET_SKIP_GLASS" : "TARGET_SKIP", 1.0)) Plugin.Heartbeat("TARGET_SKIP",
                    $"reason={(detail == "hp0" ? "hp0" : "invincible")} detail={detail} id={o.ObjectID} sid={o.SID} " +
                    $"hp={hp} hpMax={hpMax} dead={dead} undead={(undead2 ? 1 : 0)} undie={undie2} " +
                    $"fight={fight} wudi={(wudi ? 1 : 0)} " +
                    $"shield={layer.Shield} shieldMax={layer.ShieldMax} armor={layer.Armor} " +
                    $"shieldStatus={layer.Status} layerRead={(layer.Read ? 1 : 0)} src={src}");
                if (o.ObjectID == _targetId) _curFail = "skipped";
                return;
            }
            if (detail == "glass") _gateGlassKeep++;
            else if (detail == "flyrage") _gateFlyKeep++;

            // v0.37.1 — 抵近射击 (user report 2026-10-28, docs/evidence/close-range-evidence.md): a monster with state 33163
            // (妖化增幅「刀尖舔血」) takes 1 damage from beyond 16 m, so it only stays a candidate within FarImmuneRange of
            // the hero. An unreadable distance (NaN) keeps it.
            if (FarImmune(o))
            {
                float hd = HeroDist(gTrans);
                if (hd > FarImmuneRange)
                {
                    _gateSkipFar++;
                    if (Plugin.ShouldLog("TARGET_SKIP_FAR", 1.0)) Plugin.Heartbeat("TARGET_SKIP",
                        $"reason=invincible detail=far id={o.ObjectID} sid={o.SID} dist={hd:F1} limit={FarImmuneRange:F0} " +
                        $"hp={hp} hpMax={hpMax} src={src}");
                    if (o.ObjectID == _targetId) _curFail = "far";
                    return;
                }
            }
        }

        // v0.25.0 / v0.28.0: the candidate survived the dead/invincible filter WITH a live shield/armour layer —
        // the exact case v0.24.1 (hp0) and v0.27.0 (wudi) dropped. `wasWudi=1` is the batch this build fixes.
        // 1 line/s, <=50 lines/session (ShieldKeepLog); log only, nothing is written.
        if (layer.Alive)
        {
            _gateShieldKeep++;
            ShieldKeepLog(o, hp, hpMax, layer, hpEmpty, wudi, src);
        }
        if (hide)
        {
            _gateHideKeep++;
            HideKeepProbe(o, hp, hpMax, layer, fight, src);
        }

        // v0.35.0: the reach rays of TargetPoint are only spent on a candidate the cheap gates below can still accept
        // (entity anchor inside the range and, unless 360, near the selection cone); any other gets its point untested.
        bool probe = true;
        try
        {
            Transform at = o.centerPointTrans;
            if (at == null) at = gTrans;
            if (at != null)
            {
                Vector3 to0 = at.position - eye;
                float d0 = to0.magnitude;
                bool round0 = cfg.SelectAll || cfg.ConeDegrees >= 180f;
                probe = d0 <= cfg.MaxRange + 5f && (round0 || d0 < 1f || Vector3.Angle(fwd, to0) <= cfg.ConeDegrees + 30f);
            }
        }
        catch { }
        if (!TargetPoint(o, cfg, eye, fwd, gTrans, probe, out var p2, out var anchor, out var kind)) { _gateNoPoint++; if (o.ObjectID == _targetId) _curFail = "no-point"; return; }

        float d = Vector3.Distance(eye, p2);
        Vector3 to = p2 - eye;
        float ang = to.sqrMagnitude > 0.0001f ? Vector3.Angle(fwd, to) : 0f;
        _cands++;

        // v0.30.0 (perf): the CHEAP gates run here, the (expensive, budgeted) LOS pass runs later in
        // ResolveCandidates, nearest first. `range`/`cone` rejections never spend a ray.
        bool allRound = cfg.SelectAll || cfg.ConeDegrees >= 180f;
        string cheap = null;
        if (!float.IsFinite(d) || !float.IsFinite(ang) || !float.IsFinite(cfg.MaxRange) || d > cfg.MaxRange) cheap = "range";
        else if (!allRound && ang > cfg.ConeDegrees) cheap = "cone";
        _pool.Add(new Cand { O = o, Src = src, P = p2, A = anchor, Kind = kind, D = d, Ang = ang, CheapFail = cheap });
    }

    /// <summary>
    /// v0.30.0 (perf) — phase B of <see cref="Consider"/>: ONE LOS pass over the candidates that survived the
    /// cheap gates, ordered by DISTANCE so the nearest enemies are always tested first (a crowded room used to
    /// run one full strict-LOS predicate per candidate in source order). The verdicts come from
    /// <see cref="LosGate"/>, i.e. the 120 ms per-entity cache plus a hard 24-check budget; a candidate that
    /// cannot get a check is REJECTED (`fail=budget`) instead of being admitted untested, so
    /// `Aim/RequireVisibleRay` keeps its meaning: a wall is never picked. Scoring, the sticky switch and the
    /// nearest-candidate line are unchanged.
    /// </summary>
    private void ResolveCandidates(Cfg cfg)
    {
        if (_pool.Count == 0) return;
        // Reserve the first visibility checks for active objectives, with the nearest
        // one first. Blocked objectives fall through to normal targets.
        _pool.Sort(static (a, b) => a.Objective != b.Objective
            ? ((int)b.Objective).CompareTo((int)a.Objective) : a.D.CompareTo(b.D));

        // Nearby blocked nodes must not exhaust every pass. Keep the closest few
        // and the current node first, then rotate the rest. Reserve a check for
        // each lower tier present, so a protected arena still allows normal combat.
        int pointLimit = LosBudget, coreLimit = LosBudget;
        int fixedCount = 0, rotating = 0, start = 0;
        if (_pool.Count > LosBudget && _pool[0].Objective != ZhuLongTargets.Kind.None)
        {
            int points = 0, current = -1;
            while (points < _pool.Count && _pool[points].Objective == ZhuLongTargets.Kind.Point)
            {
                if (_pool[points].O.ObjectID == _targetId) current = points;
                points++;
            }
            if (_pool[^1].Objective == ZhuLongTargets.Kind.None) coreLimit--;
            pointLimit = coreLimit;
            if (points < _pool.Count && _pool[points].Objective == ZhuLongTargets.Kind.Core) pointLimit--;
            if (points > pointLimit)
            {
                fixedCount = 6;
                if (current >= fixedCount)
                {
                    (_pool[fixedCount], _pool[current]) = (_pool[current], _pool[fixedCount]);
                    fixedCount++;
                }
                rotating = points - fixedCount;
                start = _crystalCursor % rotating;
                _crystalCursor = (start + pointLimit - fixedCount) % rotating;
            }
        }

        for (int i = 0; i < _pool.Count; i++)
        {
            int index = i >= fixedCount && i < fixedCount + rotating
                ? fixedCount + (start + i - fixedCount) % rotating : i;
            var c = _pool[index];
            string fail = c.CheapFail;
            bool visible = true;
            if (fail == null && (cfg.RequireVisibleRay || c.Objective != ZhuLongTargets.Kind.None))
            {
                int limit = c.Objective == ZhuLongTargets.Kind.Point ? pointLimit
                    : c.Objective == ZhuLongTargets.Kind.Core ? coreLimit : LosBudget;
                bool vis = LosGate(c.O, _acqEye, _acqFwd, c.P, false, out var block, out var denied,
                    c.Objective != ZhuLongTargets.Kind.None, limit);
                if (denied) fail = "budget";
                else if (!vis) { fail = "los"; visible = false; _losBlockedBy ??= block; }
                if (c.Objective != ZhuLongTargets.Kind.None)
                {
                    if (denied) _crystals.Budget++;
                    else if (!vis) _crystals.Blocked++;
                }
            }

            if (c.D < _nearestDist)
            {
                _nearestDist = c.D;
                _nearestD = c.D; _nearestAng = c.Ang; _nearestKind = c.Kind; _nearestSrc = c.Src;
                _nearestFail = fail ?? "ok";
            }

            if (fail != null)
            {
                if (fail == "range") _gateRange++;
                else if (fail == "cone") _gateCone++;
                else if (fail == "budget") _gateLosBudget++;
                else _gateLos++;
                if (c.O.ObjectID == _targetId) _curFail = fail;
                continue;
            }

            // v0.6.0 score, simplified in v0.17.0 to ONE metric - lower wins: the angle to the crosshair
            // (Aim/Priority=Crosshair) or the distance to the hero (Aim/Priority=Distance).
            float score = string.Equals(cfg.Priority, "Distance", StringComparison.OrdinalIgnoreCase) ? c.D : c.Ang;

            bool weak = cfg.Instant && c.Objective == ZhuLongTargets.Kind.None && c.Kind == "weak";
            if (c.O.ObjectID == _targetId)
            {
                _curWeak = weak;
                _cur = c.O; _curScore = score; _curFail = null;
                _curObjective = c.Objective;
                _curDist = c.D; _curPoint = c.P; _curAnchor = c.A; _curKind = c.Kind; _curSrc = c.Src;
                _curAngle = c.Ang; _curVisible = visible;
            }

            // Only instant mode gives a confirmed weak spot priority over a body.
            // The encounter objective stays ahead of both.
            if (c.Objective > _bestObjective || (c.Objective == _bestObjective &&
                (weak != _bestWeak ? weak : score < _bestScore)))
            {
                _bestWeak = weak;
                _bestObjective = c.Objective;
                _best = c.O; _bestDist = c.D; _bestPoint = c.P; _bestAnchor = c.A; _bestKind = c.Kind; _bestKindSrc = c.Src;
                _bestScore = score; _bestAngle = c.Ang; _bestVisible = visible;
            }
        }
    }

    /// <summary>
    /// v0.30.0 (perf) — the ONE strict-LOS entry point. `Aim/RequireVisibleRay` still means "the ray is cast";
    /// a verdict can be reused for up to 120 ms on the same native entity, sample mode and both
    /// endpoints within <see cref="LosSamePoint"/> of the original segment. At most
    /// <see cref="LosBudget"/> REAL checks are made per tick. `force` = bypass cache AND budget: the chosen
    /// target's per-tick check in <see cref="Acquire"/> uses it, because that verdict feeds the auto trigger.
    /// `denied` reports "budget exhausted" separately from "blocked". An unreadable ray
    /// excludes a crystal. Ordinary aim retains its previous exception policy.
    /// </summary>
    private bool LosGate(NewPlayerObject o, Vector3 eye, Vector3 fwd, Vector3 point, bool force,
                         out string block, out bool denied, bool crystal = false, int limit = LosBudget)
    {
        block = null; denied = false;
        int id = 0;
        try { id = o.ObjectID; } catch { }
        float now = Time.realtimeSinceStartup;

        IntPtr objectPtr = GameApi.Ptr(o);
        bool strict = !crystal && StrictSamples();
        bool cacheable = id != 0 && objectPtr != IntPtr.Zero;
        if (!force && cacheable)
        {
            if (_losCache.TryGetValue(id, out var e) && e.ObjectPtr == objectPtr &&
                e.Crystal == crystal && e.Strict == strict && now < e.Next && e.Next - now <= LosTtl + 0.002f &&
                Vector3.Distance(e.Eye, eye) <= LosSamePoint && Vector3.Distance(e.Point, point) <= LosSamePoint)
            {
                _losCacheHit++;
                block = e.Block;
                return e.Visible;
            }
        }
        if (!force && _losBudgetUsed >= limit) { denied = true; block = "budget"; return false; }

        bool vis;
        _losGateErr = false;
        try { vis = Visible(eye, fwd, point, _heroTrans, o.gameTrans, crystal ? null : o, out block); }
        catch { vis = true; block = null; _losGateErr = true; }   // the AIM stays fail-open; the trigger reads _losGateErr
        if (crystal && (_losGateErr || _losUnreadable)) { vis = false; block = "crystal-unreadable"; }
        if (!force) _losBudgetUsed++;

        if (cacheable && !_losGateErr && !_losUnreadable)
        {
            try
            {
                if (_losCache.Count >= LosCacheMax) _losCache.Clear();
                _losCache[id] = new LosEntry { Point = point, Next = now + LosTtl, Visible = vis, Block = block,
                    Eye = eye, ObjectPtr = objectPtr, Strict = strict, Crystal = crystal };
            }
            catch { }
        }
        return vis;
    }

    /// <summary>
    /// v0.22.0: the 忽略无敌/空血 predicate (docs/evidence/ignore-invincible-evidence.md 4.1). Returns true when the
    /// candidate must not be aimed at / fired at / tracked, with a <paramref name="detail"/> of
    /// <c>undead | stone | undie | wudi | glass-pending | glass-wait | hp0</c> (plus the informational <c>whistle | flyrage | wudi-shield | glass</c>, all of which
    /// return false) and the raw inputs for the log line. O(1), allocation-free, pure read: no game state is
    /// written. Every read is individually guarded - a reflection failure just yields the neutral value
    /// (fail-open).
    ///
    /// v0.25.0: <paramref name="layer"/> is the 守护/护盾 (Shielding) layer read by the caller. It affects
    /// case (4): an empty HP bar is death ONLY when the layer is readable and empty too, because a shielded
    /// monster's HP segment can read as empty while it is very much killable (contract §2/§3).
    /// v0.28.0: it also affects case (3) — <paramref name="fight"/>'s IGNORE-DAMAGE bit is carried by 守护
    /// monsters too, so it only means invincibility while that layer is empty or unreadable.
    /// v0.36.6: case (3) also keeps a 琉璃屏障 monster (<see cref="GlassMask"/>): the barrier carries the same bit
    /// before the first hit, so skipping it meant the barrier was never broken.
    /// v0.36.9: case (1b) skips a petrified monster (<see cref="Petrified"/>) whatever its shield or fight bits say.
    /// </summary>
    private static bool SkipInvincible(NewPlayerObject o, long hp, long hpMax, ShieldLayer layer, int fight,
        out string detail, out bool undead, out int undie)
    {
        detail = null;
        undead = false;
        undie = 0;

        // The raw inputs are read first so the log line and the probe always carry them; the DECISION order
        // below is: whistle -> undead -> stone -> glass hold -> undie (unless 7166) -> wudi -> hp0.
        try { undead = o.unDeadNotAim; } catch { }
        try { undie = UndieFlags(o); } catch { }

        // v0.23.1 probe (log only): settles whether the 哨子 icon is SID 7118 (and whether 7166 ever shows up).
        if (undie != 0) WhistleProbe(o, hp, hpMax, undead, undie, fight);

        // (0) v0.23.1: the 精英黄眉枪手 whistle / summon countdown is NOT invincibility. SID 7118
        // (StateDefine.EleRiderSummonCount) makes OCBloodBar.AddStateView call StartUndie(isLongUndie:true),
        // which sets OCBloodBar.isUndie (0x16D) and lights go_whistle - but the enemy stays damageable, so
        // this must short-circuit BEFORE undead/undie/wudi/hp0. detail=whistle is informational only.
        if (InWhistleState(o)) { detail = "whistle"; return false; }

        // (1) the game's own "undead -> do not aim" marker (NewPlayerObject.unDeadNotAim, 0x2D3; 0x2CA in 25979701)
        if (undead) { detail = "undead"; return true; }

        // (1b) v0.36.9 — 沉睡石像 (user report 2026-10-27, docs/evidence/petrified-monster-evidence.md): state 7942 is the
        // game's own "petrified" test (NewPlayerObject.IsPetrochemical / IsAutoFireTarget), and its aim assist, target
        // lock and click auto-shoot all drop such a monster. It runs BEFORE the shield exception in (3): every monster of
        // that room carries a live layer, so a petrified one (fight=5) was kept as wudi-shield, shot at, and woken.
        if (Petrified(o, hp, hpMax, fight, layer)) { detail = "stone"; return true; }

        // (1c) v0.37.3 — 琉璃屏障: one shot, then wait (user reports 2026-10-28, glass-barrier-evidence §6 / §7). Decided by
        // the barrier states ALONE: v0.37.2 sat inside (3), behind the IGNORE-DAMAGE bit and the shield exception, and
        // never ran - session 2026-10-28: 1210 on an unshot monster, 1209 0.24 s after the first shot, no wudi line,
        // keep[shield=3]. GlassGate holds the monster after one shot until the after-hit barrier is gone (<= 4 s).
        int glass = GlassMask(o);
        string hold = GlassGate(o, glass, hp, fight);
        if (hold != null) { detail = hold; return true; }

        // (2) undie countdown / empty-HP-but-alive: OCBloodBar.isUndie + the two PCMonster*Bar flags
        // v0.36.7 — SID 7166 (StateDefine.EleFlyCount, 精英飞鸟骑士飞行狂暴) takes the same AddStateView ->
        // StartUndie(isLongUndie:true) path as the whistle, and the enemy stays damageable: session 2026-10-27,
        // id=268460042 sid=33861 undead=0 undie=1 st7166=1 skipped as detail=undie for 6 min while its hp fell
        // 387551728 -> 10067968 (docs/evidence/whistle-exception-evidence.md §9). Narrower than the whistle: it only
        // cancels THIS rule - the wudi and hp0 rules below still apply (detail=flyrage is informational).
        bool flyRage = false;
        if (undie != 0)
        {
            flyRage = InState(o, EleFlyCountSid);
            if (!flyRage) { detail = "undie"; return true; }
        }

        // (3) the server's IGNORE-DAMAGE bit - the exact bit CArgBase.CheckWudi tests (FIGHT_KEY_IGNOREDAMAGE=1).
        // v0.28.0 — 守护 (Shielding) monsters carry this bit too: session evidence 2026-10-21 shows
        // detail=wudi with fight=5 together with shield=6.08M / armor=5.67M, and those monsters are killable
        // (the user had to break the shield by hand before the pull would fire). So the bit is only
        // invincibility while the shield/armour layer is EMPTY; with a live layer the target is KEPT
        // (detail=wudi-shield is informational). An unreadable layer keeps the old, conservative behaviour.
        // v0.36.6 — 琉璃屏障 is NOT invincibility either (user report 2026-10-27, docs/evidence/glass-barrier-evidence.md):
        // the barrier monster carries FIGHT_KEY_WUDI (=5, api-27663057:3431) at full HP until it is first hit - session
        // evidence: id=268460045 sid=23861 fight=37 hp=hpMax skipped as detail=wudi for 64 s, i.e. never shot, so the
        // barrier never broke. A candidate with one of the barrier states is KEPT (detail=glass is informational).
        if ((fight & 1) != 0)
        {
            if (layer.Read && layer.Alive) { detail = "wudi-shield"; return false; }
            WudiStatesProbe(o, hp, hpMax, fight, glass);
            if (glass != 0) { detail = "glass"; return false; }   // (1c) did not hold it: shoot it
            detail = "wudi";
            return true;
        }

        // (4) the legacy trusted empty-HP case (hpMax>0 guards the v0.4.9 bad-read).
        // v0.25.0 — 守护/护盾 is NOT invincibility: an empty bar with shield>0 or armor>0 must be KEPT, and an
        // unreadable layer means the bar is not trusted at all (only wudi/undie/undead may reject). This is
        // the fix for the 龙陵墓穴 10% / 安西大漠 20% / 山海双屿 30% 守护 monsters dropped as "invincible".
        if (hp <= 0 && hpMax > 0 && layer.Read && !layer.Alive) { detail = "hp0"; return true; }
        if (flyRage) detail = "flyrage";
        return false;
    }

    // ---- v0.25.0: 守护 (Shielding) layer ---------------------------------------------------------------
    // The extra layer lives in the server props of PlayerProp — the object behind NewPlayerObject.playerProp
    // (field 0x48, api-27663057:2068). Confirmed members of that class (api-27663057:2746 `public class PlayerProp`):
    //   PlayerProp.Shield        long  api-27663057:2778   get_Shield        api-27663057:2930
    //   PlayerProp.ShieldMax     long  api-27663057:2780   get_ShieldMax     api-27663057:2934
    //   PlayerProp.ShieldStatus  int   api-27663057:2782   get_ShieldStatus  api-27663057:2938
    //   PlayerProp.Armor         long  api-27663057:2767   get_Armor         api-27663057:2908
    //   PlayerProp.ArmorMax      long  api-27663057:2768   get_ArmorMax      api-27663057:2910
    //   PlayerProp.ExcessShield  long  api-27663057:2852   get_ExcessShield  api-27663057:3078
    //   PlayerProp.ClientShield  long  api-27663057:2865   get_ClientShield  api-27663057:3104
    // The client-side shield simulator that keeps those in sync is OCShieldCal (api-27663057:2717; fields
    // m_ShieldStatus 0x50 / m_Shield 0x58 / m_ShieldMax 0x60 / m_RShield 0x68 / excessShield 0x70), and the
    // blood bar consumes the same triple through OCBloodBar.SetBloodBarValue(health, armor, shield)
    // (api-27663057:2369) / SetBloodBarValueMax(healthMax, armorMax, shieldMax) (api-27663057:2371) — which is why a
    // shielded monster's HP segment can read as empty while its shield segment is full.
    // [OPEN] Which of Shield / Armor the 守护 level modifier actually fills is NOT settled by the dump (the
    // buff table is data, not code): both are therefore treated as "still alive", and the log carries the
    // values so a session can settle it.
    // [OPEN] ShieldStatus is an enum-ish int whose value list is not in the dump — logged, never interpreted.

    /// <summary>v0.25.0: one read of the 守护/护盾 layer. <c>Read=false</c> means the layer could not be read
    /// (no playerProp, or the accessor threw) — callers must then NOT trust the HP bar.</summary>
    private readonly struct ShieldLayer
    {
        public readonly bool Read;
        public readonly long Shield, ShieldMax, Armor;
        public readonly int Status;

        public ShieldLayer(bool read, long shield, long shieldMax, long armor, int status)
        {
            Read = read; Shield = shield; ShieldMax = shieldMax; Armor = armor; Status = status;
        }

        /// <summary>A live layer: the monster is still damageable through shield/armour even at HP 0.</summary>
        public bool Alive => Read && (Shield > 0 || Armor > 0);

        /// <summary>Log fragment shared by TARGET_SKIP and the GATE raw line.</summary>
        public string Text => "shield=" + Shield + " shieldMax=" + ShieldMax + " armor=" + Armor +
                              " shieldStatus=" + Status + " layerRead=" + (Read ? 1 : 0);
    }

    /// <summary>v0.25.0: read PlayerProp.Shield / ShieldMax / Armor / ShieldStatus through the interop
    /// properties (present in the shipped <c>BepInEx\interop\Assembly-CSharp.dll</c> as get_Shield /
    /// get_ShieldMax / get_Armor / get_ShieldStatus). Pure read, allocation-free, every read guarded: a throw
    /// marks the layer unreadable instead of guessing a value. Field/line evidence in the block above.</summary>
    private static ShieldLayer ReadShieldLayer(NewPlayerObject o)
    {
        bool read = false;
        long shield = 0, shieldMax = 0, armor = 0;
        int status = 0;
        try
        {
            var p = o.playerProp;                                           // NewPlayerObject 0x48
            if (p != null)
            {
                try { shield = p.Shield; read = true; } catch { }           // api-27663057:2778 / get_Shield 904867
                try { shieldMax = p.ShieldMax; } catch { }                  // api-27663057:2780
                try { armor = p.Armor; } catch { }                          // api-27663057:2767
                try { status = p.ShieldStatus; } catch { }                  // api-27663057:2782
            }
        }
        catch { }
        return new ShieldLayer(read, shield, shieldMax, armor, status);
    }

    /// <summary>v0.25.0: proof line that a 守护/护盾 candidate was KEPT (1 line/s, hard cap 50 lines per
    /// session). Log only — nothing is written. <c>wasHp0=1</c> marks the v0.24.1 regression (empty HP bar +
    /// live shield); <c>wasWudi=1</c> marks the v0.27.0 regression fixed in v0.28.0 (the server IGNORE-DAMAGE
    /// bit set while the shield/armour layer was alive).</summary>
    private static void ShieldKeepLog(NewPlayerObject o, long hp, long hpMax, ShieldLayer layer, bool hpEmpty,
        bool wudi, string src)
    {
        try
        {
            if (_shieldKeepLines >= ShieldKeepMaxLines) return;
            float now = Time.realtimeSinceStartup;
            if (now < _shieldKeepNext) return;
            _shieldKeepNext = now + 1f;
            _shieldKeepLines++;
            Plugin.Heartbeat("SHIELD_KEEP",
                $"id={o.ObjectID} hp={hp} shield={layer.Shield} shieldMax={layer.ShieldMax} armor={layer.Armor} " +
                $"shieldStatus={layer.Status} hpMax={hpMax} wasHp0={(hpEmpty ? 1 : 0)} " +
                $"wasWudi={(wudi ? 1 : 0)} src={src} lines={_shieldKeepLines}");
        }
        catch { }
    }

    // ---- v0.36.0: 钱龙分身 (docs/evidence/money-dragon-decoy-evidence.md) -------------------------------------
    // The 钱龙关 dragon (宝箱怪, the user's 「金龙」) fields decoys - 钱尤 - that are entities of their own, created from their
    // own model rows: monsterconfig_16 / modeldata 2344-2346 「一/二/三幕宝箱怪分身」 (ModelFile 2341_fake / 2342_fake /
    // 2343_fake); no real 钱龙 row uses those shapes (evidence D3-D6). NewPlayerObject.Shape (0x2C) is written once, by
    // NewPlayerObject.SetInit (RVA 0xF334B0) from PlayerProp.get_Shape, and is the key SetInit hands to
    // ModelData.GetModelData (RVA 0x99EA90); nothing writes 0x2C afterwards (D8-D12). The SID cannot be used: 23422 /
    // 23432 are 钱尤 in monsterdata_3001 but the real 钱龙 in monsterdata_3020 (D5, D17).
    private const int MoneyDragonFightType = 134221842;   // the 13 宝箱怪 rows of monsterconfig_16 (D3), decoys included
    private const int DecoyShapeMin = 2344, DecoyShapeMax = 2346;
    private const int DecoyProbeMaxLines = 40;
    private static int _decoyProbeLines;
    private static int _decoyProbeEpoch = -1;
    private static readonly HashSet<int> _decoyProbed = new();

    /// <summary>v0.36.0: is this candidate a 钱龙 decoy the selector must skip? False while Aim/SkipDecoys is off (and
    /// 自动战斗 is off) and on any read failure - fail-open, a bad read never drops the real dragon. A non-null
    /// <paramref name="src"/> (the Consider call) also feeds the one-line-per-entity DECOY_PROBE.</summary>
    private static bool IsDecoy(NewPlayerObject o, string src = null)
    {
        int ft, shape;
        try { ft = (int)o.FightType; shape = o.Shape; } catch { return false; }
        if (ft != MoneyDragonFightType) return false;
        bool decoy = shape >= DecoyShapeMin && shape <= DecoyShapeMax;
        bool skip = false;
        try { skip = Eff.SkipDecoys; } catch { }
        if (src != null) DecoyProbe(o, shape, decoy, skip, src);
        return decoy && skip;
    }

    /// <summary>v0.36.0: LOG ONLY - one line per 宝箱怪 entity per level, at most 40 lines per session. It settles evidence
    /// D14 (the Shape the server gives 钱尤) and cross-checks it against the entity's own model row; the two model strings
    /// are copied out of the game heap only for this line.</summary>
    private static void DecoyProbe(NewPlayerObject o, int shape, bool decoy, bool skip, string src)
    {
        try
        {
            if (_decoyProbeLines >= DecoyProbeMaxLines) return;
            if (_decoyProbeEpoch != Plugin.LevelEpoch) { _decoyProbeEpoch = Plugin.LevelEpoch; _decoyProbed.Clear(); }
            int id = o.ObjectID;
            if (!_decoyProbed.Add(id)) return;
            _decoyProbeLines++;
            string model = "-", file = "-";
            try
            {
                var md = o.modelData;                                   // LuaObjectBase 0x18 (modeldataclass)
                if (md != null) { model = md.Name ?? "-"; file = md.ModelFile ?? "-"; }
            }
            catch { }
            long hp = -1, hpMax = -1;
            try { var p = o.playerProp; if (p != null) { hp = p.HP; hpMax = p.HPMax; } } catch { }
            Plugin.Heartbeat("DECOY_PROBE",
                $"id={id} sid={o.SID} shape={shape} decoy={(decoy ? 1 : 0)} skip={(skip ? "on" : "off")} model={model} " +
                $"file={file} hp={hp} hpMax={hpMax} src={src} lines={_decoyProbeLines}");
        }
        catch { }
    }

    // ---- v0.23.1: 精英黄眉枪手「哨子」例外 (docs/evidence/whistle-exception-evidence.md) --------------------
    // SID 7118 = CommonDefine.StateDefine.EleRiderSummonCount (api-27663057:694); 7166 (EleFlyCount, api-27663057:695,
    // statedata 「#NT#精英飞鸟骑士飞行狂暴状态」) takes the same blood-bar path and, since v0.36.7, cancels the undie rule
    // only (evidence §9).
    private const int WhistleStateSid = 7118;
    private const int EleFlyCountSid = 7166;
    private static System.Reflection.MethodInfo _hasStateSidMi;
    private static bool _hasStateSidInit;
    private static readonly object[] _stateSidArgs = new object[2];

    /// <summary>v0.23.1: is the whistle / summon countdown (SID 7118) running on this entity?</summary>
    private static bool InWhistleState(NewPlayerObject o) => InState(o, WhistleStateSid);

    /// <summary>v0.23.1 (generalised in v0.36.7): does this entity carry state <paramref name="sid"/>? Pure read:
    /// <c>StateManager.HasStateSID</c> only does <c>StateCacheDict[pid].StateSIDList.Contains(sid)</c>; the
    /// <c>OCState.HasState</c> fallback only does <c>StateEffDict.ContainsKey(sid)</c>. Fail-open (false).</summary>
    private static bool InState(NewPlayerObject o, int sid)
    {
        int pid;
        try { pid = o.ObjectID; } catch { return false; }
        if (pid == 0) return false;
        if (HasStateSid(pid, sid)) return true;

        // fallback: the state cache entry may be missing on the frame it is rebuilt
        try
        {
            var st = o.StateCom;                                   // NewPlayerObject 0x140
            if (st != null && GameApi.Bool(GameApi.CallInst(st, "HasState", sid))) return true;
        }
        catch { }
        return false;
    }

    /// <summary>StateManager.HasStateSID(int pid, int statesid) - resolved once (exact int,int overload), args
    /// array reused. A missing/blocked method leaves the whistle exception inert (fail-open false).</summary>
    private static bool HasStateSid(int pid, int sid)
    {
        if (!_hasStateSidInit)
        {
            _hasStateSidInit = true;
            try
            {
                _hasStateSidMi = GameApi.T("StateManager")?.GetMethod("HasStateSID",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static,
                    null, new[] { typeof(int), typeof(int) }, null);
                if (_hasStateSidMi != null && HookGuard.OwnerOf(_hasStateSidMi) != null) _hasStateSidMi = null;
                Plugin.Heartbeat("WHISTLE_SID_API", _hasStateSidMi == null
                    ? "StateManager.HasStateSID unavailable (whistle exception inert)"
                    : "StateManager.HasStateSID bound (RVA " + HookGuard.RvaText(_hasStateSidMi) + ")");
            }
            catch (Exception e)
            {
                _hasStateSidMi = null;
                Plugin.Heartbeat("WHISTLE_SID_API", "unavailable reason=" + e.GetType().Name + ": " + e.Message);
            }
        }
        if (_hasStateSidMi == null) return false;
        try
        {
            _stateSidArgs[0] = pid;
            _stateSidArgs[1] = sid;
            return GameApi.Bool(GameApi.InvokeGuarded(_hasStateSidMi, null, _stateSidArgs));
        }
        catch { return false; }
    }

    /// <summary>v0.23.1: log-only probe, 1 line/s while a candidate shows an undie countdown and
    /// <c>Aim/IgnoreInvincible</c> is ON (this predicate is only reached from that gate).</summary>
    private static void WhistleProbe(NewPlayerObject o, long hp, long hpMax, bool undead, int undie, int fight)
    {
        try
        {
            int pid = o.ObjectID;
            if (Plugin.ShouldLog("WHISTLE_PROBE", 1.0))
                Plugin.Heartbeat("WHISTLE_PROBE", "id=" + pid + " sid=" + o.SID + " hp=" + hp + " hpMax=" + hpMax +
                " undead=" + (undead ? 1 : 0) + " undie=" + undie + " fight=" + fight +
                " st7118=" + (HasStateSid(pid, WhistleStateSid) ? 1 : 0) +
                " st7166=" + (HasStateSid(pid, EleFlyCountSid) ? 1 : 0));
        }
        catch { }
    }

    // ---- v0.36.6: 琉璃屏障 (docs/evidence/glass-barrier-evidence.md) -------------------------------------------
    // Room challenge 1054/1082 「琉璃屏障」 and the 妖化增幅 50758 「琉璃花木」 grant the same barrier through two pairs of
    // state SIDs, matched by their shared behaviour rows (statedata.json): 7967 = barrier intact (1210 「内衬护盾未破盾状态」,
    // 33172 「妖化增幅-琉璃护盾」), 7964 = barrier (1209 「内衬护盾」, 33173 「妖化增幅-琉璃破盾」). All four are Showable=0
    // with no icon and no effect, so only StateManager.HasStateSID can see them (evidence G6, G19, G20).
    private static readonly int[] GlassSids = { 1209, 1210, 33172, 33173 };   // mask bit i = GlassSids[i]
    private const float GlassTtl = 0.25f;
    private const float GlassTtlNone = 1f;          // v0.37.3: a monster without a barrier is re-checked once a second
    private const int GlassCacheMax = 256;
    private struct GlassEntry { public float Next; public int Mask; }
    private static readonly Dictionary<int, GlassEntry> _glassCache = new();
    private static int _glassCacheEpoch = -1;

    /// <summary>v0.36.6: which 琉璃屏障 states the candidate carries, as a <see cref="GlassSids"/> bit mask (0 = none).
    /// Cached per ObjectID: <see cref="GlassTtl"/> while a barrier is on it, <see cref="GlassTtlNone"/> otherwise (v0.37.3:
    /// asked for every candidate, not only the ones with the IGNORE-DAMAGE bit - at most 4 HasStateSID calls per monster
    /// per second outside barrier rooms). Pure read, fail-open (0).</summary>
    private static int GlassMask(NewPlayerObject o, bool fresh = false)   // v0.37.2: fresh = skip the cache (GlassGate)
    {
        int pid;
        try { pid = o.ObjectID; } catch { return 0; }
        if (pid == 0) return 0;
        float now = Time.realtimeSinceStartup;
        if (_glassCacheEpoch != Plugin.LevelEpoch) { _glassCacheEpoch = Plugin.LevelEpoch; _glassCache.Clear(); }
        if (!fresh && _glassCache.TryGetValue(pid, out var e) && now < e.Next) return e.Mask;

        int mask = 0;
        for (int i = 0; i < GlassSids.Length; i++)
            if (HasStateSid(pid, GlassSids[i])) mask |= 1 << i;
        try
        {
            if (_glassCache.Count >= GlassCacheMax) _glassCache.Clear();
            _glassCache[pid] = new GlassEntry { Next = now + (mask != 0 ? GlassTtl : GlassTtlNone), Mask = mask };
        }
        catch { }
        return mask;
    }

    // ---- v0.37.2 / v0.37.3: 琉璃屏障 one shot, then wait (glass-barrier-evidence §6 / §7) -------------------------
    // The barrier states decide (v0.37.3; v0.37.2 waited for the IGNORE-DAMAGE bit, which these monsters do not show):
    // 1210 / 33172 = not hit yet (G28: on an unshot monster), 1209 / 33173 = after the hit (G28: 0.24 s after the first
    // shot). Per barrier monster: Idle (a target) -> a shot goes its way -> Pending (held; the mask is re-read fresh every
    // tick) -> an after-hit state, any other mask change or an HP drop = the game took the hit -> Wait (held) until the
    // after-hit state AND the IGNORE-DAMAGE bit are gone (v0.37.4: the bit can outlast 1209, G36) -> Done (an ordinary
    // target for the rest of the level). An unconfirmed shot is retried after GlassConfirmS + flight; a Wait longer than
    // GlassWaitMaxS ends anyway, so a monster is never held for good.
    private const int GlassBroken = 1 | 8;        // GlassSids bits of 1209 「内衬护盾」 / 33173 「妖化增幅-琉璃破盾」 (behaviour 7964)
    private const float GlassConfirmS = 1.0f;     // v0.37.4 (was 0.7): 1209 was first seen ~0.7 s after the shot (G35)
    private const float GlassWaitMaxS = 4f;
    private const float ShotAimDeg = 2f;          // a shot NOT redirected by us counts when it flies this close to the target point
    private const int GlassTrackMax = 256;
    private const int GlassShotMaxLines = 60;
    private const int GlassSeenPerLevel = 8;
    private enum GlassPhase { Idle, Pending, Wait, Done }
    private sealed class GlassTrack
    {
        public GlassPhase Phase;
        public float SeenAt, ShotAt, Window, BrokenAt;
        public int Mask, Mask0, Shots;
        public long Hp, Hp0;
    }
    private struct ShotMark { public float At, Flight; }
    private static readonly Dictionary<int, GlassTrack> _glassTrack = new();
    private static readonly Dictionary<int, ShotMark> _shotMarks = new();
    private static int _glassEpoch = -1;
    private static int _glassShotLines, _glassSeenLines;
    private const int GlassQueueMax = 16;
    private const float GlassLineGap = 0.2f;      // under the 6 lines/s heartbeat limit, which dropped bursts (G38)
    private static readonly Queue<string> _glassQueue = new();
    private static float _glassNext;

    /// <summary>v0.37.2: the shot hooks note shots only while the tracker can use them.</summary>
    internal static bool GlassWatchOn { get { try { return Eff.IgnoreInvincible; } catch { return false; } } }

    private static void GlassEpoch()
    {
        if (_glassEpoch == Plugin.LevelEpoch) return;
        _glassEpoch = Plugin.LevelEpoch;
        _glassTrack.Clear();
        _shotMarks.Clear();
        _glassSeenLines = 0;
    }

    /// <summary>v0.37.2: one local shot went to <paramref name="sol"/>'s target - called by SilentAim (a redirected shot)
    /// and BulletTracking (a shot bound to the target). Main thread; one dictionary write.</summary>
    internal static void NoteShot(AimSolution sol)
    {
        try
        {
            if (sol == null || sol.TargetId <= 0 || !GlassWatchOn) return;
            GlassEpoch();
            float flight = sol.Speed > 0f ? Mathf.Min(sol.Distance / sol.Speed, AimSolution.MaxFlight) : 0f;
            if (_shotMarks.Count >= GlassTrackMax && !_shotMarks.ContainsKey(sol.TargetId)) _shotMarks.Clear();
            _shotMarks[sol.TargetId] = new ShotMark { At = Time.realtimeSinceStartup, Flight = flight };
        }
        catch { }
    }

    /// <summary>v0.37.2: a local shot the silent aim did not redirect - it counts for the current target only when its
    /// ray passes within <see cref="ShotAimDeg"/> of the target point (the crosshair was on it).</summary>
    internal static void NoteShotAlong(Vector3 origin, Vector3 dir)
    {
        try
        {
            if (!GlassWatchOn) return;
            var sol = Plugin.AimSolutionNow;
            if (sol == null || !sol.Fresh(Time.realtimeSinceStartup)) return;
            Vector3 to = sol.Point - origin;
            if (to.sqrMagnitude < 1e-4f || dir.sqrMagnitude < 1e-8f) return;
            if (Vector3.Angle(dir, to) <= ShotAimDeg) NoteShot(sol);
        }
        catch { }
    }

    /// <summary>v0.37.2 / v0.37.3: null = the barrier monster is a target (shoot it), else the hold reason
    /// (<c>glass-pending</c> / <c>glass-wait</c>). Called for every candidate; returns at once outside barrier rooms.
    /// Pure read.</summary>
    private static string GlassGate(NewPlayerObject o, int mask, long hp, int fight)
    {
        if (mask == 0 && _glassTrack.Count == 0) return null;
        int pid;
        try { pid = o.ObjectID; } catch { return null; }
        if (pid == 0) return null;
        float now = Time.realtimeSinceStartup;
        GlassEpoch();
        _glassTrack.TryGetValue(pid, out var g);
        if (mask == 0 && (g == null || g.Phase != GlassPhase.Wait))
        {
            // every barrier state is gone (a waiting monster stays until its IGNORE-DAMAGE bit is gone too)
            if (g != null) _glassTrack.Remove(pid);
            return null;
        }
        if (g == null)
        {
            if (_glassTrack.Count >= GlassTrackMax) _glassTrack.Clear();
            g = new GlassTrack { Phase = GlassPhase.Idle, SeenAt = now, Mask = mask, Mask0 = mask, Hp = hp, Hp0 = hp };
            _glassTrack[pid] = g;
            if (_glassSeenLines < GlassSeenPerLevel) { _glassSeenLines++; GlassLog(o, pid, "seen", g, mask, hp, 0f); }
        }

        switch (g.Phase)
        {
            case GlassPhase.Done:
                return null;

            case GlassPhase.Pending:
            {
                int fm = GlassMask(o, fresh: true);
                if ((fm & GlassBroken) != 0 || fm != g.Mask0 || hp < g.Hp0)
                {
                    g.Phase = GlassPhase.Wait;
                    g.BrokenAt = now;
                    GlassLog(o, pid, "confirm", g, fm, hp, now - g.ShotAt);
                    return "glass-wait";
                }
                if (now - g.ShotAt > g.Window)
                {
                    GlassLog(o, pid, "retry", g, fm, hp, now - g.ShotAt);
                    g.Phase = GlassPhase.Idle; g.Mask = fm; g.Hp = hp; g.SeenAt = now;
                    return null;
                }
                return "glass-pending";
            }

            case GlassPhase.Wait:
                if ((mask & GlassBroken) == 0 && (fight & 1) == 0)
                {
                    GlassLog(o, pid, "clear", g, mask, hp, now - g.BrokenAt);
                    g.Phase = GlassPhase.Done;
                    if (mask == 0) _glassTrack.Remove(pid);
                    return null;
                }
                if (now - g.BrokenAt > GlassWaitMaxS)
                {
                    GlassLog(o, pid, "timeout", g, mask, hp, now - g.BrokenAt);
                    g.Phase = GlassPhase.Done;
                    if (mask == 0) _glassTrack.Remove(pid);
                    return null;
                }
                return "glass-wait";

            default:   // Idle
                if ((mask & GlassBroken) != 0)
                {
                    // already hit without a noted shot of ours (another weapon, an explosion, or first seen like this): wait too
                    g.Phase = GlassPhase.Wait;
                    g.BrokenAt = now;
                    g.Mask0 = g.Mask; g.Hp0 = g.Hp;
                    GlassLog(o, pid, "broken", g, mask, hp, 0f);
                    return "glass-wait";
                }
                if (_shotMarks.TryGetValue(pid, out var sm) && sm.At > g.SeenAt)
                {
                    g.Phase = GlassPhase.Pending;
                    g.ShotAt = sm.At;
                    g.Window = GlassConfirmS + sm.Flight;
                    g.Mask0 = g.Mask;
                    g.Hp0 = g.Hp;
                    g.Shots++;
                    GlassLog(o, pid, "shot", g, g.Mask0, hp, 0f);
                    return "glass-pending";
                }
                g.Mask = mask; g.Hp = hp; g.SeenAt = now;
                return null;
        }
    }

    // GLASS_SHOT (log only): every transition of the tracker above ("seen" at most GlassSeenPerLevel per level),
    // <= GlassShotMaxLines per session. v0.37.4: queued and written >= GlassLineGap apart (GlassFlush), because several
    // monsters changing in the same tick used to exceed the heartbeat's per-tag rate and lose lines (G38).
    private static void GlassLog(NewPlayerObject o, int pid, string ev, GlassTrack g, int maskNow, long hpNow, float dt)
    {
        try
        {
            if (_glassShotLines >= GlassShotMaxLines || _glassQueue.Count >= GlassQueueMax) return;
            _glassShotLines++;
            _glassQueue.Enqueue(
                $"id={pid} sid={o.SID} event={ev} shots={g.Shots} mask={g.Mask0}->{maskNow} " +
                $"hp={g.Hp0}->{hpNow} dt={dt * 1000f:F0}ms window={g.Window * 1000f:F0}ms lines={_glassShotLines}");
            GlassFlush();
        }
        catch { }
    }

    private static void GlassFlush()
    {
        try
        {
            if (_glassQueue.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _glassNext) return;
            _glassNext = now + GlassLineGap;
            Plugin.Heartbeat("GLASS_SHOT", _glassQueue.Dequeue());
        }
        catch { }
    }

    // v0.36.6 WUDI_STATES (log only): settles which barrier SID is on a monster while it carries the IGNORE-DAMAGE bit,
    // and - when the predicate still skips it - what states it really has. One line per entity per level per
    // (fight, glass) combination, >= 0.2 s apart (under the 6/s heartbeat rate, so no line is dropped), <= 40 per session.
    private const int WudiStatesMaxLines = 40;
    private const int WudiStatesMaxSids = 32;
    private static int _wudiStatesLines;
    private static float _wudiStatesNext;
    private static int _wudiStatesEpoch = -1;
    private static readonly HashSet<long> _wudiStatesSeen = new();

    private static void WudiStatesProbe(NewPlayerObject o, long hp, long hpMax, int fight, int glass)
    {
        try
        {
            if (_wudiStatesLines >= WudiStatesMaxLines) return;
            if (_wudiStatesEpoch != Plugin.LevelEpoch) { _wudiStatesEpoch = Plugin.LevelEpoch; _wudiStatesSeen.Clear(); }
            int pid = o.ObjectID;
            long key = ((long)pid << 32) | (uint)((glass << 16) | (fight & 0xFFFF));
            if (_wudiStatesSeen.Contains(key)) return;
            float now = Time.realtimeSinceStartup;
            if (now < _wudiStatesNext) return;   // not marked seen: the combination is logged on a later tick
            _wudiStatesNext = now + 0.2f;
            _wudiStatesSeen.Add(key);
            _wudiStatesLines++;
            Plugin.Heartbeat("WUDI_STATES",
                $"id={pid} sid={o.SID} hp={hp} hpMax={hpMax} fight={fight} glass={glass} " +
                $"verdict={(glass != 0 ? "keep" : "skip")} sids=[{StateSidsText(pid)}] lines={_wudiStatesLines}");
        }
        catch { }
    }

    // v0.37.6 HIDE_KEEP (log only): a live candidate kept although its model is hidden (NewPlayerObject.IsHide), with the
    // states on it, so a session can name which behaviours hide which monsters (hidden-monster-evidence.md [OPEN]).
    // One line per entity per level, >= 0.2 s apart, <= 40 per session - the same budget as WUDI_STATES.
    private const int HideKeepMaxLines = 40;
    private static int _hideKeepLines;
    private static float _hideKeepNext;
    private static int _hideKeepEpoch = -1;
    private static readonly HashSet<int> _hideKeepSeen = new();

    private static void HideKeepProbe(NewPlayerObject o, long hp, long hpMax, ShieldLayer layer, int fight, string src)
    {
        try
        {
            if (_hideKeepLines >= HideKeepMaxLines) return;
            if (_hideKeepEpoch != Plugin.LevelEpoch) { _hideKeepEpoch = Plugin.LevelEpoch; _hideKeepSeen.Clear(); }
            int pid = o.ObjectID;
            if (_hideKeepSeen.Contains(pid)) return;
            float now = Time.realtimeSinceStartup;
            if (now < _hideKeepNext) return;   // not marked seen: the entity is logged on a later tick
            _hideKeepNext = now + 0.2f;
            _hideKeepSeen.Add(pid);
            _hideKeepLines++;
            Plugin.Heartbeat("HIDE_KEEP",
                $"id={pid} sid={o.SID} hp={hp} hpMax={hpMax} fight={fight} {layer.Text} src={src} " +
                $"sids=[{StateSidsText(pid)}] lines={_hideKeepLines}");
        }
        catch { }
    }

    /// <summary>v0.36.6: the first <see cref="WudiStatesMaxSids"/> entries of
    /// <c>StateManager.GetStateCache(pid).StateSIDList</c> (api-27663057:4911 / GOStateCache 0x18) for the probe line.
    /// Probe only (<= 40 calls per session); "?" when the cache cannot be read.</summary>
    private static string StateSidsText(int pid)
    {
        var sids = new List<int>(WudiStatesMaxSids);
        int n = ReadStateSids(pid, sids, WudiStatesMaxSids);
        if (n < 0) return "?";
        var sb = new System.Text.StringBuilder(n * 6);
        for (int i = 0; i < sids.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(sids[i]);
        }
        if (n > WudiStatesMaxSids) sb.Append(",+").Append(n - WudiStatesMaxSids);
        return sb.ToString();
    }

    /// <summary>v0.37.1 (split out of StateSidsText): the first <paramref name="max"/> entries of
    /// <c>StateManager.GetStateCache(pid).StateSIDList</c> into <paramref name="into"/>; returns the list's full length,
    /// or -1 when the cache cannot be read. Reflection - probe paths only.</summary>
    private static int ReadStateSids(int pid, List<int> into, int max)
    {
        into.Clear();
        try
        {
            var cache = GameApi.CallStatic("StateManager", "GetStateCache", pid);
            var list = GameApi.GetInst(cache, "StateSIDList");
            if (list == null) return -1;
            int n = GameApi.I(GameApi.GetInst(list, "Count"));
            for (int i = 0; i < n && i < max; i++) into.Add(GameApi.I(GameApi.CallInst(list, "get_Item", i)));
            return n;
        }
        catch { into.Clear(); return -1; }
    }

    // ---- v0.36.9: 沉睡石像 (docs/evidence/petrified-monster-evidence.md) --------------------------------------------
    // Room challenge 1062 「沉睡石像」 (「小心射击，不要惊醒石化怪物！」) keeps its monsters in state 7942 「#NT#石化怪石化状态」 =
    // StateDefine.STATE_PETROCHEMICAL (api-27663057:648). NewPlayerObject.IsPetrochemical (RVA 0xF32C30) is
    // StateEffDict.ContainsKey(7942) - OCState.AddStateEff puts 7942 there although it has no effect - and
    // IsAutoFireTarget (0xF32990) asks StateManager.HasStateSID(pid, 7942); InState reads both (evidence P10-P13).
    // 7943 「石化溶解」 is not checked: neither game predicate does.
    private const int PetrifiedSid = 7942;
    private const float StoneTtl = 0.25f;
    private const int StoneCacheMax = 256;
    private struct StoneEntry { public float Next, OnAt, OffAt; public bool On; }
    private static readonly Dictionary<int, StoneEntry> _stoneCache = new();
    private static int _stoneCacheEpoch = -1;

    /// <summary>v0.36.9: is the candidate petrified (state 7942)? Cached <see cref="StoneTtl"/> per ObjectID, so a 沉睡石像
    /// room costs one InState per monster per 0.25 s. Pure read, fail-open (false). The entry also remembers when the
    /// state was first seen and when it went away, for <see cref="StoneProbe"/>.</summary>
    private static bool Petrified(NewPlayerObject o, long hp, long hpMax, int fight, ShieldLayer layer)
    {
        int pid;
        try { pid = o.ObjectID; } catch { return false; }
        if (pid == 0) return false;
        float now = Time.realtimeSinceStartup;
        if (_stoneCacheEpoch != Plugin.LevelEpoch) { _stoneCacheEpoch = Plugin.LevelEpoch; _stoneCache.Clear(); }
        if (!_stoneCache.TryGetValue(pid, out var e)) e = default;
        else if (now < e.Next) return e.On;

        bool on = InState(o, PetrifiedSid);
        if (on) { if (e.OnAt == 0f || e.OffAt != 0f) { e.OnAt = now; e.OffAt = 0f; } }
        else if (e.OnAt != 0f && e.OffAt == 0f) e.OffAt = now;
        e.On = on;
        e.Next = now + StoneTtl;
        try
        {
            if (_stoneCache.Count >= StoneCacheMax) _stoneCache.Clear();
            _stoneCache[pid] = e;
        }
        catch { }
        if (e.OnAt != 0f) StoneProbe(o, pid, on, on ? 0f : e.OffAt - e.OnAt, hp, hpMax, fight, layer);
        return on;
    }

    // v0.36.9 STONE_STATE (log only): one line when a monster is first seen petrified (state=on, at most StoneOnPerLevel
    // per level, so a full room cannot use the budget up) and one when it wakes (state=off held=<s petrified>). A
    // combination the 0.2 s spacing holds back is not marked seen, so it is logged on a later refresh; <= 40 per session.
    private const int StoneProbeMaxLines = 40;
    private const int StoneOnPerLevel = 8;
    private static int _stoneProbeLines, _stoneOnLines;
    private static float _stoneProbeNext;
    private static int _stoneProbeEpoch = -1;
    private static readonly HashSet<long> _stoneProbeSeen = new();

    private static void StoneProbe(NewPlayerObject o, int pid, bool on, float held, long hp, long hpMax, int fight,
        ShieldLayer layer)
    {
        try
        {
            if (_stoneProbeLines >= StoneProbeMaxLines) return;
            if (_stoneProbeEpoch != Plugin.LevelEpoch) { _stoneProbeEpoch = Plugin.LevelEpoch; _stoneProbeSeen.Clear(); _stoneOnLines = 0; }
            long key = ((long)pid << 1) | (on ? 1L : 0L);
            if (_stoneProbeSeen.Contains(key)) return;
            if (on && _stoneOnLines >= StoneOnPerLevel) return;
            float now = Time.realtimeSinceStartup;
            if (now < _stoneProbeNext) return;
            _stoneProbeNext = now + 0.2f;
            _stoneProbeSeen.Add(key);
            if (on) _stoneOnLines++;
            _stoneProbeLines++;
            Plugin.Heartbeat("STONE_STATE",
                $"id={pid} sid={o.SID} state={(on ? "on" : "off")} held={(on ? "-" : held.ToString("F1") + "s")} " +
                $"hp={hp} hpMax={hpMax} fight={fight} wudi={fight & 1} " + layer.Text + $" lines={_stoneProbeLines}");
        }
        catch { }
    }

    // ---- v0.37.1: 抵近射击 (docs/evidence/close-range-evidence.md) -------------------------------------------------
    // Room challenge 1101 / 1128 「抵近射击」 and the 妖化增幅 50760 「刀尖舔血」: hits from beyond 16 m (12 m in the _3020
    // table's 1101) deal 1 damage. The server does the maths; all the client has is the state on the monster - 33163
    // 「#NT#妖化增幅-远战赦免」 for the 妖化增幅 (evidence R4/R5). It has no effect, so only HasStateSID can see it (R12).
    // Which state the room-challenge version uses is not settled (R7) - STATE_CENSUS below records it.
    private const int FarImmuneSid = 33163;
    private const float FarImmuneRange = 15f;     // the 16 m of 刀尖舔血 minus a 1 m margin (which two points the server measures is unknown)
    private const float FarTtl = 0.25f;
    private const int FarCacheMax = 256;
    private struct FarEntry { public float Next; public bool On; }
    private static readonly Dictionary<int, FarEntry> _farCache = new();
    private static int _farCacheEpoch = -1;

    /// <summary>v0.37.1: does the candidate carry state 33163? Cached <see cref="FarTtl"/> per ObjectID (one HasStateSID
    /// per monster per 0.25 s). Pure read, fail-open (false).</summary>
    private static bool FarImmune(NewPlayerObject o)
    {
        int pid;
        try { pid = o.ObjectID; } catch { return false; }
        if (pid == 0) return false;
        float now = Time.realtimeSinceStartup;
        if (_farCacheEpoch != Plugin.LevelEpoch) { _farCacheEpoch = Plugin.LevelEpoch; _farCache.Clear(); }
        if (_farCache.TryGetValue(pid, out var e) && now < e.Next) return e.On;
        bool on = HasStateSid(pid, FarImmuneSid);
        try
        {
            if (_farCache.Count >= FarCacheMax) _farCache.Clear();
            _farCache[pid] = new FarEntry { Next = now + FarTtl, On = on };
        }
        catch { }
        return on;
    }

    /// <summary>v0.37.1: hero root -> entity root distance (m); NaN when either position cannot be read.</summary>
    private float HeroDist(Transform t)
    {
        if (!_heroPosOk || t == null) return float.NaN;
        try { return Vector3.Distance(_heroPos, t.position); }
        catch { return float.NaN; }
    }

    // v0.37.1 STATE_CENSUS (log only): which state SIDs show up - on the hero (every CensusHeroEvery s) and on the monsters
    // (each one once per level, at most CensusReadsPerTick reads per tick). A line is written only for SIDs not yet seen
    // in this SESSION (so the hero's permanent states and the common monster states are logged once, and a room's own
    // state stands out), >= 0.2 s apart (a monster held back by the spacing is read again later), <= 60 lines per
    // session. It settles which state the 抵近射击 room challenge puts on the monsters or the hero (evidence §4).
    private const int CensusMaxLines = 60;
    private const int CensusReadsPerTick = 4;
    private const int CensusMaxSids = 64;
    private const float CensusHeroEvery = 2f;
    private static int _censusLines, _censusReads, _censusEpoch = -1;
    private static float _censusNext, _censusHeroNext;
    private static readonly HashSet<int> _censusDone = new();                  // monsters read in this level
    private static readonly HashSet<int> _censusMonSids = new(), _censusHeroSids = new();   // SIDs seen this session
    private static readonly List<int> _censusScratch = new(CensusMaxSids), _censusNew = new(16);

    private static void CensusLevel()
    {
        if (_censusEpoch == Plugin.LevelEpoch) return;
        _censusEpoch = Plugin.LevelEpoch;
        _censusDone.Clear();                   // ObjectIDs are reused by the next level
    }

    /// <summary>Collect the SIDs of <see cref="_censusScratch"/> that <paramref name="seen"/> does not hold yet.</summary>
    private static bool CensusNew(HashSet<int> seen)
    {
        _censusNew.Clear();
        for (int i = 0; i < _censusScratch.Count; i++)
            if (seen.Add(_censusScratch[i])) _censusNew.Add(_censusScratch[i]);
        return _censusNew.Count > 0;
    }

    private void CensusMonster(NewPlayerObject o, Transform gTrans)
    {
        try
        {
            if (_censusLines >= CensusMaxLines || _censusReads >= CensusReadsPerTick) return;
            CensusLevel();
            int pid = o.ObjectID;
            if (pid == 0 || _censusDone.Contains(pid)) return;
            float now = Time.realtimeSinceStartup;
            if (now < _censusNext) return;          // not marked as read: it is read on a later tick
            _censusReads++;
            _censusDone.Add(pid);
            int n = ReadStateSids(pid, _censusScratch, CensusMaxSids);
            if (n < 0 || !CensusNew(_censusMonSids)) return;
            _censusNext = now + 0.2f;
            _censusLines++;
            float hd = HeroDist(gTrans);
            Plugin.Heartbeat("STATE_CENSUS",
                $"who=monster epoch={Plugin.LevelEpoch} id={pid} sid={o.SID} dist={(float.IsNaN(hd) ? "?" : hd.ToString("F1"))} n={n} " +
                $"new=[{string.Join(",", _censusNew)}] lines={_censusLines}");
        }
        catch { }
    }

    private static void CensusHero(int pid)
    {
        try
        {
            if (_censusLines >= CensusMaxLines) return;
            CensusLevel();
            float now = Time.realtimeSinceStartup;
            if (now < _censusNext) return;
            int n = ReadStateSids(pid, _censusScratch, CensusMaxSids);
            if (n < 0 || !CensusNew(_censusHeroSids)) return;
            _censusNext = now + 0.2f;
            _censusLines++;
            Plugin.Heartbeat("STATE_CENSUS", $"who=hero epoch={Plugin.LevelEpoch} id={pid} n={n} new=[{string.Join(",", _censusNew)}] lines={_censusLines}");
        }
        catch { }
    }

    // ---- v0.36.8: 贯月仓 cannons (docs/evidence/ufo-cannon-evidence.md) ----------------------------------------
    // The saucer's ServerMoveCom (NewPlayerObject 0xE8, api-27663057:2090) is a UFOAirMoveCom - the only ClientViewMove,
    // which OCRagdollUFO.CreateRagdoll uses to fly the wreck off the map (evidence U9/U10); its cannons carry a
    // UFOCannonMoveCom, which only turns (U12). The runtime class is read once per entity; the SIDs seen in the session
    // log (24011 / 24012) and the elite row (34011) back it up when the class says otherwise or cannot be read.
    private const int UfoNone = 0, UfoSaucer = 1, UfoCannon = 2;
    private const int UfoSaucerSid = 24011, UfoEliteSaucerSid = 34011, UfoCannonSid = 24012;
    private const float UfoHostRadius = 25f;
    private const int UfoKindCacheMax = 512;
    private static readonly Dictionary<int, int> _ufoKind = new();   // ObjectID -> kind | by << 4
    private static int _ufoKindEpoch = -1;

    /// <summary>v0.36.8: <see cref="UfoSaucer"/>, <see cref="UfoCannon"/> or <see cref="UfoNone"/>, with
    /// <paramref name="by"/> = 1 (class) | 2 (SID). Cached per ObjectID until the level changes - except while the
    /// entity has no ServerMoveCom yet (first frames of a spawn), which is read again next tick. Pure read.</summary>
    private static int UfoKind(NewPlayerObject o, out int by)
    {
        by = 0;
        int id, sid;
        try { id = o.ObjectID; sid = o.SID; } catch { return UfoNone; }
        if (_ufoKindEpoch != Plugin.LevelEpoch) { _ufoKindEpoch = Plugin.LevelEpoch; _ufoKind.Clear(); }
        if (_ufoKind.TryGetValue(id, out int v)) { by = v >> 4; return v & 0xF; }

        int bySid = sid == UfoCannonSid ? UfoCannon
                  : sid == UfoSaucerSid || sid == UfoEliteSaucerSid ? UfoSaucer : UfoNone;
        string cls = UfoClass(o);
        int byCls = cls == "UFOCannonMoveCom" ? UfoCannon : cls == "UFOAirMoveCom" ? UfoSaucer : UfoNone;
        int kind = byCls != UfoNone ? byCls : bySid;
        if (kind != UfoNone) by = (byCls == kind ? 1 : 0) | (bySid == kind ? 2 : 0);
        if (cls != null)
        {
            try
            {
                if (_ufoKind.Count >= UfoKindCacheMax) _ufoKind.Clear();
                _ufoKind[id] = kind | (by << 4);
            }
            catch { }
        }
        return kind;
    }

    /// <summary>v0.36.8: the IL2CPP class name of <c>o.ServerMoveCom</c>; null when there is none or it cannot be read.</summary>
    private static string UfoClass(NewPlayerObject o)
    {
        try
        {
            var mc = o.ServerMoveCom;                                  // NewPlayerObject 0xE8
            return mc == null ? null : BossCgSkip.ClassName(mc.Pointer);
        }
        catch { return null; }
    }

    /// <summary>v0.36.8: distance from a cannon to the nearest saucer that passed the dead filter last tick:
    /// MaxValue when there was none, NaN when the cannon's own position cannot be read (the caller keeps it).</summary>
    private float UfoHostDist(Transform t)
    {
        if (t == null) return float.NaN;
        Vector3 p;
        try { p = t.position; } catch { return float.NaN; }
        float best = float.MaxValue;
        for (int i = 0; i < _ufoLive.Count; i++)
        {
            float d = Vector3.Distance(p, _ufoLive[i]);
            if (d < best) best = d;
        }
        return best;
    }

    private static string UfoHostText(float host) =>
        float.IsNaN(host) ? "?" : host == float.MaxValue ? "none" : host.ToString("F1");

    // v0.36.8 UFO_PART (log only): settles evidence U13/U19/U21 - the cannon's runtime class, its raw HP and flags, the
    // distance to its host and the three transforms above it. One line per entity per level per verdict, >= 0.2 s
    // apart (under the 6/s heartbeat rate), <= 40 per session.
    private const int UfoProbeMaxLines = 40;
    private static int _ufoProbeLines;
    private static float _ufoProbeNext;
    private static int _ufoProbeEpoch = -1;
    private static readonly HashSet<long> _ufoProbeSeen = new();

    private static void UfoProbe(NewPlayerObject o, int kind, int by, long hp, long hpMax, int dead, bool hide, int fight,
                                 float host, string verdict, Transform t)
    {
        try
        {
            if (_ufoProbeLines >= UfoProbeMaxLines) return;
            if (_ufoProbeEpoch != Plugin.LevelEpoch) { _ufoProbeEpoch = Plugin.LevelEpoch; _ufoProbeSeen.Clear(); }
            int id = o.ObjectID;
            long key = ((long)id << 8) | (uint)(verdict[0] & 0xFF);
            if (_ufoProbeSeen.Contains(key)) return;
            float now = Time.realtimeSinceStartup;
            if (now < _ufoProbeNext) return;   // not marked seen: logged on a later tick
            _ufoProbeNext = now + 0.2f;
            _ufoProbeSeen.Add(key);
            _ufoProbeLines++;

            var sb = new System.Text.StringBuilder(48);
            Transform p = t;
            for (int i = 0; i < 3; i++)
            {
                try { p = p == null ? null : p.parent; } catch { p = null; }
                if (p == null) break;
                if (i > 0) sb.Append('/');
                sb.Append(p.name);
            }
            Plugin.Heartbeat("UFO_PART",
                $"id={id} sid={o.SID} kind={(kind == UfoCannon ? "cannon" : "saucer")} " +
                $"by={(by == 3 ? "both" : by == 1 ? "cls" : "sid")} cls={UfoClass(o) ?? "-"} hp={hp} hpMax={hpMax} " +
                $"dead={dead} hide={(hide ? 1 : 0)} fight={fight} host={(kind == UfoCannon ? UfoHostText(host) : "-")} " +
                $"verdict={verdict} parent={(sb.Length == 0 ? "-" : sb.ToString())} lines={_ufoProbeLines}");
        }
        catch { }
    }


    /// <summary>v0.22.0: bit flags of the undie state, 0 = none.
    /// 1 = OCBloodBar.isUndie, 2 = PCMonsterBloodBar.isUndieChallenge, 4 = m_isLongCountdown,
    /// 8 = PCMonsterPartBloodBar.isUndieStart, 16 = PCMonsterPartBloodBar.isUndieChallenge.</summary>
    private static int UndieFlags(NewPlayerObject o)
    {
        int f = 0;
        try
        {
            var bb = o.BloodBarCom;                       // NewPlayerObject 0x100
            if (bb != null)
            {
                if (GameApi.Bool(GameApi.GetInst(bb, "isUndie"))) f |= 1;
                var bar = GameApi.GetInst(bb, "BloodBar"); // OCBloodBar 0x78 (PCMonsterBloodBar)
                if (bar != null)
                {
                    if (GameApi.Bool(GameApi.GetInst(bar, "isUndieChallenge"))) f |= 2;
                    if (GameApi.Bool(GameApi.GetInst(bar, "m_isLongCountdown"))) f |= 4;
                }
            }
            var pb = o.PartBloodBarCom;                   // NewPlayerObject 0x108
            var pbar = pb == null ? null : GameApi.GetInst(pb, "BloodBar");
            if (pbar != null)
            {
                if (GameApi.Bool(GameApi.GetInst(pbar, "isUndieStart"))) f |= 8;
                if (GameApi.Bool(GameApi.GetInst(pbar, "isUndieChallenge"))) f |= 16;
            }
        }
        catch { }
        return f;
    }

    private void Pull(Cfg cfg)
    {
        // v0.24.0: the PROJECTION camera - in third person the rendered view belongs to TpsCameraCom (see
        // ProjectionCamera). The direction base below stays CameraTransform() so the aim maths is unchanged.
        var cam = ProjectionCamera();
        var t = CameraTransform();
        if (t == null || cam == null) { _nearestFail = "no-camera"; _tickApplied = false; return; }

        float cap = cfg.CapDegPerSec;
        if (cap <= 0f) { _nearestFail = "cap"; _tickApplied = false; return; }

        // v0.34.0: the selection cone may be wider than the pull's own (an armed 静默自瞄 / 子弹追踪 widens it); the
        // pull never turns toward a target outside ITS cone. Aim/SelectAll keeps the old all-round behaviour.
        if (!cfg.SelectAll && cfg.PullCone < 180f && _targetAngle > cfg.PullCone)
        {
            _nearestFail = "pull-cone";
            _tickApplied = false;
            return;
        }

        Vector3 dir = _targetPoint - t.position;
        if (dir.sqrMagnitude < 0.0001f) { _nearestFail = "zero-dir"; _tickApplied = false; return; }

        float ang = Vector3.Angle(t.forward, dir);
        if (ang < 0.5f) { _nearestFail = "centered"; _tickApplied = false; return; }

        _nearestFail = "ok";
        _noDeadZone = cfg.NoDeadZone;
        _pendingFrame = Time.frameCount;
        _capThisFrame = cap;
        _tickApplied = true;
        _writesThisFrame = 0;

        if (Math.Abs(cap - _lastCap) > 0.01f)
        {
            _lastCap = cap;
            Plugin.Heartbeat(cfg.Tag + "_CAP", $"pull cap {cap:F1} deg/s ({cfg.Note?.Invoke()})");
        }

        // v0.5.1: the tick only selects/logs. The single write happens in the late hook (after
        // ThirdPersonCamera.LateUpdate, i.e. after the game's own camera update). If no late hook has run
        // for a while (none patched / none firing), fall back to writing here so the feature still works.
        float now = Time.realtimeSinceStartup;
        if (now - _lastLateHookTime > 0.25f)
        {
            ApplyNow(cam, cfg.Tag, "tick-fallback");
        }
    }

    /// <summary>v0.14.4 (B): is the game's ADS input held? This is the EXACT input the game's own camera snap
    /// reads - <c>Input.GetButton("Fire2")</c> in ThirdPersonCamera.Apply (RVA 0x10B9E10, decompiled-logic.md §4).</summary>
    private static bool GameAdsHeld()
    {
        try { return Input.GetButton("Fire2"); } catch { return false; }
    }

    /// <summary>
    /// v0.17.0 — the ONE write per frame: synthesised relative mouse motion. The tick selects the target; the
    /// late hooks (and the tick fallback) call this. The target's screen offset is converted into a bounded
    /// relative mouse delta, pushed once through <c>NativeInput.MouseMove</c> and graded on the NEXT pull frame
    /// (the game consumes the motion in its own input phase). Every second it logs <c>{Tag}_PULL</c> with the
    /// dead zone, the step, the pushed delta and the viewport before/after.
    /// </summary>
    private void ApplyNow(Camera cam, string tag, string hook)
    {
        // v0.34.0: ONE push per frame (evidence §5). The three LateUpdate postfixes and the tick fallback all land
        // here; the game consumes the motion in its next input phase, so a second push in the same frame doubled
        // the bounded step (AIM_PULL writes/frame=2). Later callers in the same frame are counted and skipped.
        if (_lastWriteFrame == Time.frameCount) { _dupWrites++; return; }
        // v0.32.0 (review #1): the pull is SYNTHETIC relative mouse motion, and SendInput delivers it to whatever
        // window is in the FOREGROUND. Up to v0.31.0 this path had none of the guards the auto trigger / bhop /
        // recycle have, so a latched Toggle, an "Always" bind or an Alt that stayed "held" across Alt+Tab kept
        // pushing the user's cursor in another application (the error never shrinks there, so it pushes at the
        // full cap). Same guard set as AutoFireFeature.Tick, plus the open panel / shop (the user is using the mouse).
        // NativeInput.MouseMove additionally refuses to send unless this process owns the foreground window.
        string idle = null;
        try
        {
            idle = !Plugin.InLevel ? "not-in-level"
                 : !Plugin.SafeFocused() ? "focus-lost"
                 : Time.timeScale <= 0f ? "paused"
                 : Plugin.MenuOpen ? "menu-open"
                 : Plugin.ShopOpen ? "shop-open"
                 : null;
        }
        catch { idle = "guard-error"; }
        if (idle != null)
        {
            if (Plugin.ShouldLog("AIM_SKIP", 5.0))
                Plugin.Heartbeat("AIM_SKIP", "reason=" + idle + " (no mouse write)");
            _pendValid = false;
            return;
        }

        // v0.11.0 (feasibility §4): in THIRD PERSON the view belongs to CameraBoom/Cinemachine, so a CAMERA write
        // would either be ignored or fight the boom. Since v0.17.0 the pull only synthesises RELATIVE MOUSE
        // MOTION through the game's own mouse-look path, so it no longer needs the camera rig - v0.24.0 therefore
        // makes the interlock conditional (ThirdPerson/AimInTps, default OFF = the old behaviour): with the
        // switch ON the pull keeps working in third person and the projection camera follows the rendered view
        // (see ProjectionCamera). No camera writer is added: the write is still the same bounded mouse delta.
        if (Extra.TpsActive && !Settings.TpsAimInTps.Value)
        {
            if (Plugin.ShouldLog("AIM_SKIP", 5.0))
                Plugin.Heartbeat("AIM_SKIP", "reason=tps ThirdPerson/AimInTps is off");
            _pendValid = false;
            return;
        }

        // v0.14.4 (B): the game's own ADS yaw snap. ThirdPersonCamera.Apply (RVA 0x10B9E10, decompiled-logic.md §4)
        // sets `snap = true` the moment Input.GetButton("Fire2") is held and drives the yaw with
        // snapSmoothLag/snapMaxSpeed toward the player's facing, clearing `snap` only once the error drops below
        // 3 deg. That snap is the authoritative writer of the SAME yaw our pull wants to write, so while it runs
        // the two would fight and the game would win (Apply runs in LateUpdate, before our postfix only for the
        // position it writes; the yaw comes from SetUpRotation). Suspend the pull and say so; it resumes the
        // instant ADS is released. Aim/RespectGameSnap = off restores the old always-write behaviour.
        // v0.25.0 (Aim/NoAdsSnap): once the game's own ADS yaw snap is neutralised there is no competing writer
        // any more, so the pull no longer has to stand down while Fire2 is held.
        if (Settings.RespectGameSnap.Value && !Eff.NoAdsSnap && GameAdsHeld())
        {
            if (Plugin.ShouldLog("AIM_SKIP", 5.0))
                Plugin.Heartbeat("AIM_SKIP",
                "reason=game-snap (Fire2/ADS held; the game's own yaw snap is authoritative - the pull writes nothing)");
            _pendValid = false;
            return;
        }

        // v0.24.0 (全向选目标 / 静默 360) — BEHIND GATE. A target behind the view (|ang| > 90°) projects to a
        // mirrored viewport offset (WorldToViewportPoint flips once the point is behind the camera plane), so
        // feeding that to the mouse would turn the view the WRONG way. Write nothing here and let 静默自瞄 carry
        // the shot instead; the target selection and the published AimSolution are untouched (they are set by
        // Acquire/Publish and this early return never clears them), which is exactly what the silent path reads.
        float angBehind = -1f;
        try
        {
            var tNow = CameraTransform();
            if (tNow != null)
            {
                Vector3 toNow = _targetPoint - tNow.position;
                if (toNow.sqrMagnitude > 0.0001f) angBehind = Vector3.Angle(tNow.forward, toNow);
            }
        }
        catch { }
        if (angBehind > 90f)
        {
            if (Plugin.ShouldLog("AIM_SKIP", 1.0))
                Plugin.Heartbeat("AIM_SKIP",
                $"reason=behind ang={angBehind:F1}deg (target is behind the view; no mouse write - 静默自瞄 takes the shot)");
            _pendValid = false;
            return;
        }

        float dt = Mathf.Min(Time.deltaTime, 0.05f);           // a hitch must not produce a huge jump
        float step = _capThisFrame * dt;
        if (!float.IsFinite(step) || step <= 0f) { _pendValid = false; return; }
        // v0.6.0: recompute the aim direction from the CURRENT camera position. The tick's value is stale by
        // the time this late hook runs - the camera bobs while jumping, which is what made the vertical aim
        // inaccurate (the user's "人物在跳跃时自瞄的上下判断不准").
        // v0.7.4 (item A): the loop aims at the LEAD + SLEW-LIMITED point, not the raw target point - this is
        // the anti-jitter fix (smooth the input of the loop, never the output).
        Vector3 aimPoint = _targetPoint;
        try { aimPoint = AimPoint(cam, _targetPoint); } catch { }

        var vpBefore = ViewportOffset(cam, aimPoint);
        if (!float.IsFinite(vpBefore.x) || !float.IsFinite(vpBefore.y) || !float.IsFinite(cam.fieldOfView))
        { _pendValid = false; return; }
        float pxBefore = Mag(vpBefore) * Screen.height;

        // v0.7.1 dead zone: inside ~2 px (scaled) there is nothing left to correct, so stop - this is what
        // keeps a Soft pull from overshooting/oscillating around the target. Hard has no damping.
        // v0.7.4 (item A): the stop band widens with the target's screen speed (dz = base + gain*|vpVel|/60),
        // so a fast target is not chased into an oscillation. Logged as dz= on every pull line.
        float dzPx = _noDeadZone ? 0f
                   : UiScale.S(2f) + Mathf.Max(0f, Settings.AimDzVelGain.Value) * _vpVel / 60f;
        _dzUsed = dzPx;
        if (dzPx > 0f && pxBefore <= dzPx) { _nearestFail = "deadzone"; _pendValid = false; return; }

        float nowM = Time.realtimeSinceStartup;
        float pointY = _targetPoint.y, aimY = aimPoint.y, camY = 0f;
        try { camY = cam.transform.position.y; } catch { }
        // v0.33.0 (perf): the geom= text is built inside the 1 s log block below (it used to be built every pull frame).

        // ---- v0.7.3 closed loop, step 1: grade the PREVIOUS pull frame's write -----------------------
        // The game consumes synthesised mouse motion in its own input phase, so the camera has NOT moved yet
        // when we sample it in the same tick. v0.7.1 graded the write in the same frame (vpBefore == vpAfter
        // in every line), so SIGN_CAL never fired and a wrong sign ran away to the cone gate - the "pitch to
        // the sky / at the feet" pumping the user reported. Grade it one frame later instead.
        float fromX = vpBefore.x, fromY = vpBefore.y;      // where the pending write started
        string movedX = "n/a", movedY = "n/a";
        if (_pendValid && _pendTargetId == _targetId && nowM - _pendTime <= 0.25f)
        {
            fromX = _pendVpX; fromY = _pendVpY;
            movedX = AxisMoved(_pendMdx, _pendVpX, vpBefore.x);
            movedY = AxisMoved(_pendMdy, _pendVpY, vpBefore.y);
            FeedSign(ref _signX, ref _awayX, ref _towardX, ref _flipsX, ref _settledX, movedX, "x");
            FeedSign(ref _signY, ref _awayY, ref _towardY, ref _flipsY, ref _settledY, movedY, "y");
        }
        _pendValid = false;

        // v0.6.1 MouseInput method: turn the view through the game's own mouse-look path instead of writing a
        // transform, so the game's per-frame re-derivation cannot undo it. The per-frame movement is bounded
        // by the same angular cap, converted to pixels with the camera's own FOV, and (v0.7.3) by a quarter of
        // the remaining error, so a step can never cross the target.
        float pxPerDeg = Screen.height / Mathf.Max(20f, cam.fieldOfView);
        float maxPx = Mathf.Max(1f, step * pxPerDeg);
        // v0.34.0: frame-rate independent proportional controller. The v0.7.3 constants (0.15 of the error, at most
        // 1/4 of it per frame) were PER FRAME, so 144 fps converged 2.4x faster than 60 fps and 30 fps overshot.
        // They are now the 60 fps values of a per-second decay: identical at 60 fps, the same convergence per
        // SECOND at any other rate. The angular cap (step = cap * dt) was already dt-scaled.
        float frames = Mathf.Clamp(dt * 60f, 0.05f, 3f);
        float gain = 1f - Mathf.Pow(1f - 0.15f, frames);
        float frac = 1f - Mathf.Pow(1f - 0.25f, frames);
        float errPxX = Math.Abs(vpBefore.x) * Screen.width;
        float errPxY = Math.Abs(vpBefore.y) * Screen.height;
        float limX = Mathf.Max(1f, Mathf.Min(maxPx, frac * errPxX));
        float limY = Mathf.Max(1f, Mathf.Min(maxPx, frac * errPxY));
        string clamp = frac * errPxY < maxPx ? "err" : "cap";
        // per-axis dead zone: an axis already centred must not be nudged by the 1 px minimum step
        bool pushX = errPxX > dzPx, pushY = errPxY > dzPx;
        int mdx = pushX ? Mathf.RoundToInt(Mathf.Clamp(vpBefore.x * Screen.width * gain * _signX, -limX, limX)) : 0;
        int mdy = pushY ? Mathf.RoundToInt(Mathf.Clamp(vpBefore.y * Screen.height * gain * _signY, -limY, limY)) : 0;
        bool ok = NativeInput.MouseMove(mdx, mdy);
        _writesThisFrame++;
        _lastWriteFrame = Time.frameCount;

        // remember the write so the NEXT pull frame can grade it (the game has not applied it yet)
        _pendVpX = vpBefore.x; _pendVpY = vpBefore.y;
        _pendMdx = mdx; _pendMdy = mdy;
        _pendTargetId = _targetId; _pendTime = nowM; _pendValid = true;

        if (nowM - _pullLastLog >= 1f)
        {
            _pullLastLog = nowM;
            string geom = $"point={_pointKind} targetY={pointY:F2} aimY={aimY:F2} camY={camY:F2} dyWorld={pointY - camY:+0.00;-0.00} " +
                          $"lead={Settings.AimLeadMs.Value:F0}ms t={_leadT:F1}ms speed={_leadSpeed:F1}m/s route={_leadRoute}/{_sol.SpeedRoute} " +
                          $"weaponSid={_leadSid} itemId={_leadItem} leadDeg={_leadDeg:F2} leadClamp={_leadClamp} " +
                          $"clampDeg={Settings.AimMaxLeadDeg.Value:F1} " +
                          $"slew={Settings.AimSlewDegPerSec.Value:F0}deg/s vpVel={_vpVel:F0}px/s dz={dzPx:F1}px";
            string movedM = movedX == "away" || movedY == "away" ? "away"
                          : movedX == "toward" || movedY == "toward" ? "toward" : "n/a";
            Plugin.Heartbeat(tag + "_PULL",
                $"target={_targetId} dist={_targetDist:F1} src={_src} {geom} cap={_capThisFrame:F1}deg/s " +
                $"method=MouseInput sign=({_signX:+0;-0},{_signY:+0;-0}) " +
                $"settled=({(_settledX ? "y" : "n")},{(_settledY ? "y" : "n")}) flips=({_flipsX},{_flipsY}) " +
                $"hook={hook} dt={dt:F3}s step={step:F3}deg gain={gain:F3} clamp={clamp} maxPx={maxPx:F1}px d=({mdx},{mdy})px " +
                $"input={(ok ? "ok" : "FAILED")} vpBefore=({fromX:F3},{fromY:F3}) vpAfter=({vpBefore.x:F3},{vpBefore.y:F3}) " +
                $"moved={movedM} movedX={movedX} movedY={movedY} " +
                $"px={Mag(new Vector2(fromX, fromY)) * Screen.height:F1}->{pxBefore:F1} writes/frame={_writesThisFrame} " +
                $"dupSkipped={_dupWrites} gen={_sol.Generation}");
        }
    }

    private int _noWeakLines;
    private const int NoWeakMaxLines = 40;

    /// <summary>v0.36.4: one bounded AIM_NOWEAK line (1/s, at most <see cref="NoWeakMaxLines"/> per session) when
    /// Hitbox=Weak fell back to the body centre because the monster has no usable weak spot - the proof that the
    /// 灯笼鬼 swarm (fightType=134221825) is now a candidate. Log only.</summary>
    private void NoWeakProbe(NewPlayerObject o, HitZones.Entry zones)
    {
        if (_noWeakLines >= NoWeakMaxLines || !Plugin.ShouldLog("AIM_NOWEAK", 1.0)) return;
        _noWeakLines++;
        int id = 0, sid = 0, ft = 0;
        float h = -1f;
        try { id = o.ObjectID; sid = o.SID; ft = (int)o.FightType; h = o.height; } catch { }
        Plugin.Heartbeat("AIM_NOWEAK", $"id={id} sid={sid} fightType={ft} height={h:F2} " +
            $"weakCols={(zones != null ? zones.Weak.Count : -1)} bodyCols={(zones != null ? zones.Body.Count : -1)} " +
            $"-> body centre (Hitbox=Weak, no usable weak spot) lines={_noWeakLines}");
    }

    /// <summary>
    /// v0.36.4: half the entity's height, for the body samples (strict-LOS "low" point = centre - half/2, the gameTrans
    /// fallback point = feet + half). The old <c>max(0.5, h/2)</c> floor was sized for a man: for the 0.7 m 一刀怪
    /// (modeldata ModelHight 0.7, assuming <c>NewPlayerObject.height</c> carries it - [INFERENCE]) it put the low sample
    /// at or under the floor, so the strict ray hit the ground and the monster was "blocked", and the fallback point
    /// above its body. The 0.5 m now only replaces an unreadable / zero height. Unchanged for anything >= 1 m tall.
    /// </summary>
    private static float HalfHeight(NewPlayerObject o)
    {
        float h = 0f;
        try { h = o.height; } catch { }
        return h > 0.1f ? h * 0.5f : 0.5f;
    }

    /// <summary>v0.7.3: is this point sitting at the entity origin (i.e. the feet)? A weak transform there
    /// would make the pull aim at the ground.</summary>
    private static bool AtFeet(NewPlayerObject o, Vector3 p)
    {
        try
        {
            var root = o.gameTrans;
            return root != null && p.y <= root.position.y + 0.35f;
        }
        catch { return false; }
    }

    /// <summary>
    /// v0.13.3/v0.35.0 — one throttled line proving where the aim point came from: <c>src=</c> the tag of the collider
    /// aimed at (a weak-spot tag, <c>body:&lt;tag&gt;</c>, <c>center</c>, <c>weak-trans</c> or <c>game</c>), <c>reach=</c> the
    /// verdict of the ray to it (<c>ok</c> / <c>covered</c> / <c>shield</c> / <c>blocked</c> / <c>untested</c>) and the
    /// point used. The v0.13.4 head-bone route and the bounds-up shift are gone (evidence §3.3): the point is the
    /// collider's own bounds centre (+ Aim/WeakOffsetY).
    /// </summary>
    private static void LogAimPoint(NewPlayerObject o, string src, Vector3 used, string reach)
    {
        if (!Plugin.ShouldLog("AIM_POINT", 2.0)) return;
        try
        {
            int id = 0, sid = 0;
            try { id = o.ObjectID; sid = o.SID; } catch { }
            float off = 0f;
            try { off = Settings.AimWeakOffsetY.Value; } catch { }
            Plugin.Heartbeat("AIM_POINT", "id=" + id + " sid=" + sid + " used=(" + F(used) + ") src=" + src +
                " reach=" + reach + " off=" + off.ToString("F2") + "m");
        }
        catch { }
    }

    private static string F(Vector3 v) =>
        v.x.ToString("F2") + "," + v.y.ToString("F2") + "," + v.z.ToString("F2");

    /// <summary>v0.7.4 (item B): the auto trigger's line of sight for the current target, recomputed once per
    /// tick in Acquire(). True when the ray is clear or when the gate is off.</summary>
    internal bool LosClear => _losClear;
    internal string LosBlock => _losBlock;

    /// <summary>
    /// v0.34.0 — the point the pull's late write steers to: <see cref="AimSolution.AimFrom"/> from the CURRENT camera
    /// position (the live anchor, plus the intercept lead when `Aim/PredictLead` is on and a bullet speed is known,
    /// clamped by `Aim/MaxLeadDeg`), then the optional `Aim/SlewDegPerSec` input slew. The trigger measures its error
    /// against the SAME AimFrom (without the slew - the slew is a control smoothing, not where the bullet goes).
    ///
    /// What changed against v0.18.0-v0.33.x (docs/evidence/silent-tracking-evidence.md §2.3, §6):
    /// (1) the lead velocity is the target's WORLD velocity (α–β on the entity anchor) - the bullet does not
    ///     inherit the shooter's motion (`pos += dir*m_speed*dt`), so the old `vRel = vTarget - vCam` was wrong
    ///     whenever the player moved, and the reverted v0.26.0 `LeadUsePlayerVel` made it worse;
    /// (2) the flight time is the exact no-drag intercept `|P + V t - O| = s t` instead of `d / s`;
    /// (3) the server-velocity sanity swap and the 250 ms "parabola" ceiling are gone (the RayCastCartoon advance
    ///     has no gravity term; the intercept carries its own 1 s ceiling);
    /// (4) the point is re-evaluated from the live anchor here, not the tick's (up to a frame older) sample.
    /// The screen-speed estimate for the adaptive dead zone is unchanged.
    /// </summary>
    private Vector3 AimPoint(Camera cam, Vector3 raw)
    {
        Vector3 camPos = raw;
        try { camPos = cam.transform.position; } catch { }
        float now = Time.realtimeSinceStartup;
        bool fresh = _sol.Fresh(now) && _sol.TargetId == _targetId;
        Vector3 live = fresh ? _sol.Live(now) : raw;
        Vector2 vpNow = ViewportOffset(cam, live);

        // the target's SCREEN speed (adaptive dead zone, Aim/DzVelGain) - per target, once per frame
        bool same = _vpId == _targetId;
        _vpId = _targetId;
        if (!same) _vpVel = 0f;
        if (Time.frameCount != _stateFrame && _prevStateTime > 0f && same)
        {
            _stateFrame = Time.frameCount;
            float dtv = now - _prevStateTime;
            if (dtv > 0.0005f && dtv < 0.5f)
            {
                float vpx = Mag(vpNow - _prevVp) * Screen.height / dtv;
                if (vpx < 50000f) _vpVel = Mathf.Lerp(_vpVel, vpx, 0.3f);
            }
        }
        _prevStateTime = now; _prevVp = vpNow;

        Vector3 point = live;
        var lead = new AimSolution.Lead { Route = "off" };
        if (fresh) point = _sol.AimFrom(camPos, now, 0f, out lead);
        _leadT = lead.T * 1000f;
        _leadSpeed = lead.Speed;
        _leadDeg = lead.Deg;
        _leadRoute = lead.Route ?? "-";               // composed with the speed route only inside the 1 s log block
        _leadClamp = lead.T <= 0f ? "off" : lead.Clamped ? "deg" : "none";
        LogLead(camPos, live, point, lead);

        float slew = Mathf.Clamp(Settings.AimSlewDegPerSec.Value, 0f, 3600f);
        var to = point - camPos;
        float dist = to.magnitude;
        if (!float.IsFinite(slew) || slew <= 0f || dist < 0.05f) return point;
        var dir = to / dist;
        float dt2 = Mathf.Min(Time.deltaTime, 0.05f);
        _aimDir = _aimDir.sqrMagnitude < 1e-6f ? dir
               : Vector3.RotateTowards(_aimDir, dir, slew * Mathf.Deg2Rad * dt2, 0f);
        return camPos + _aimDir * dist;
    }

    /// <summary>
    /// v0.18.0/v0.34.0 — the `AIM_LEAD` line (1 s throttle): which lead route answered (`intercept`, `fixed`,
    /// `no-vel`, `no-intercept`, `none`, `cap0` when Aim/MaxLeadDeg = 0) and from which speed route (`r1` = the live
    /// ray's own m_speed fed by 子弹追踪's HitTargetCtrl prefix, `r2` = the weapon table), the world velocity and its
    /// sample count, the flight time and the angular lead before/after the clamp.
    /// </summary>
    private void LogLead(Vector3 camPos, Vector3 live, Vector3 point, AimSolution.Lead lead)
    {
        if (!Plugin.ShouldLog("AIM_LEAD", 1.0)) return;
        try
        {
            var v = _sol.Velocity;
            Plugin.Heartbeat("AIM_LEAD",
                "id=" + _targetId + " gen=" + _sol.Generation + " dist=" + Vector3.Distance(camPos, live).ToString("F1") +
                " predict=" + (_sol.Predict ? 1 : 0) + " route=" + (lead.Route ?? "-") + " speedRoute=" + _sol.SpeedRoute +
                " speed=" + lead.Speed.ToString("F1") + " weaponSid=" + _sol.WeaponKey + " itemId=" + _leadItem +
                " t=" + (lead.T * 1000f).ToString("F1") + "ms v=(" + F(v) + ") |v|=" + v.magnitude.ToString("F2") +
                " vOk=" + (_sol.VelocityOk ? 1 : 0) + " leadDeg=" + lead.Deg.ToString("F2") +
                " clamp=" + (lead.Clamped ? "deg" : "none") + " clampDeg=" + _sol.MaxLeadDeg.ToString("F1") +
                " leadMs=" + _sol.LeadMs.ToString("F0") + " shift=" + Vector3.Distance(live, point).ToString("F2") + "m");
        }
        catch { }
    }

    /// <summary>v0.7.3: did the axis we pushed on actually move the target toward the screen centre?</summary>
    private static string AxisMoved(int pushed, float before, float now)
    {
        if (pushed == 0) return "n/a";                    // no evidence: this axis was not pushed
        float b = Math.Abs(before), a = Math.Abs(now);
        if (a <= b - 0.0002f) return "toward";
        if (a >= b + 0.0002f) return "away";
        return "same";
    }

    /// <summary>
    /// v0.7.3: fold one closed-loop observation into an axis' sign. A single noisy frame must not flip it, so
    /// two CONSECUTIVE "away" results are required; three consecutive "toward" results settle the sign for
    /// the rest of the session. The flip counter is logged so instability stays visible.
    /// </summary>
    private void FeedSign(ref float sign, ref int away, ref int toward, ref int flips, ref bool settled, string moved, string axis)
    {
        if (settled || moved == "n/a" || moved == "same") return;
        if (moved == "away")
        {
            toward = 0;
            if (++away < 2) return;
            away = 0;
            sign = -sign;
            flips++;
            Plugin.Heartbeat("SIGN_CAL",
                $"method=MouseInput axis={axis} sign={(sign > 0 ? "+1" : "-1")} reason=moved-away x2 flips={flips} " +
                $"settled=({(_settledX ? "y" : "n")},{(_settledY ? "y" : "n")})");
        }
        else if (moved == "toward")
        {
            away = 0;
            if (++toward < 3) return;
            settled = true;
            Plugin.Heartbeat("SIGN_CAL",
                $"method=MouseInput axis={axis} sign={(sign > 0 ? "+1" : "-1")} settled=({_signX:+0;-0},{_signY:+0;-0}) " +
                $"flips=({_flipsX},{_flipsY}) reason=toward x3 - the sign is fixed for this session");
        }
    }

    /// <summary>Target offset from the screen centre in viewport units (0.5 = half a screen).</summary>
    private static Vector2 ViewportOffset(Camera cam, Vector3 world)
    {
        try
        {
            var vp = cam.WorldToViewportPoint(world);
            return new Vector2(vp.x - 0.5f, vp.y - 0.5f);
        }
        catch { return Vector2.zero; }
    }

    private static float Mag(Vector2 v) => Mathf.Sqrt(v.x * v.x + v.y * v.y);

    /// <summary>
    /// v0.5.1 — the single writer: called from the game's own LateUpdate hooks. ThirdPersonCamera drives
    /// the camera in its LateUpdate, and our postfix runs after it, so this write is the last one before
    /// rendering (that is why the view now moves instead of being re-derived). The tick does NOT write.
    /// </summary>
    public void LateApply(string hook)
    {
        try
        {
            _lastLateHookTime = Time.realtimeSinceStartup;
            if (_pendingFrame != Time.frameCount || !_hasPoint || !_tickApplied) return;
            using var timing = CombatPerf.Measure(CombatPerf.Area.LateAim);
            var cam = ProjectionCamera();          // v0.24.0: TpsCameraCom in third person, else MainCameraCom
            var t = CameraTransform();
            if (cam == null || t == null) return;
            ApplyNow(cam, _tag, hook);
        }
        catch (Exception e)
        {
            if (++_failLog % 60 == 1) Plugin.Heartbeat(_tag + "_ERR", "late: " + e.GetType().Name + ": " + e.Message);
        }
    }

    private void GateLog(Cfg cfg, string forced)
    {
        float now = Time.realtimeSinceStartup;
        if (now - _gateLastLog < Math.Max(0.5f, cfg.GateInterval)) return;
        _gateLastLog = now;

        var sb = new System.Text.StringBuilder();
        sb.Append("gate=").Append(forced ?? _nearestFail);
        sb.Append($" monsters={_monsterCount} playerDictEnemies={_dictEnemies} dedup={_dedup}");
        sb.Append($" cone={cfg.ConeDegrees:F0}deg range={cfg.MaxRange:F0}m visibleOnly={cfg.RequireVisibleRay}");
        sb.Append($" cap={cfg.CapDegPerSec:F1}deg/s");
        sb.Append(" nearest=[");
        if (_nearestKind == null) sb.Append("-");
        else sb.Append($"dist={_nearestD:F1} angle={_nearestAng:F1} point={_nearestKind} src={_nearestSrc}");
        sb.Append("]");
        sb.Append($" rejects[filter={_gateFilter} noPoint={_gateNoPoint} range={_gateRange} cone={_gateCone} los={_gateLos} budget={_gateLosBudget}]");
        sb.Append($" skips[inv={_gateSkipInv} hp0={_gateSkipHp0} decoy={_gateSkipDecoy} ufo={_gateSkipUfo} stone={_gateSkipStone} far={_gateSkipFar} glasswait={_gateSkipGlass}] keep[shield={_gateShieldKeep} glass={_gateGlassKeep} fly={_gateFlyKeep} hide={_gateHideKeep}]");
        if (_nearestRaw != null) sb.Append($" raw=[{_nearestRaw}]");
        if (_losBlockedBy != null) sb.Append($" losBlockedBy={_losBlockedBy}");
        // v0.19.0 strict-LOS fields (the CHOSEN target's verdict; see Visible/LogLos). losOrder=compared is
        // the fix for the v0.5.1 array-order verdict, losCamInside=1 means the camera sat in geometry.
        sb.Append($" losMask=0x{_losMask:X8} losMaskSrc={_losMaskSrc} losPts={_losPts} losSamples={LosSamples()}");
        sb.Append($" losVerdict={_losVerdict} losBlockDist={M(_losBlockDist)} losOwnDist={M(_losOwnDist)}");
        sb.Append($" losOrder={_losOrder} losCamInside={_losCamInside} losUnreadable={(_losUnreadable ? 1 : 0)}");
        sb.Append($" targetPoint={_pointKind} losTargetDist={M(_losTargetDist)}");
        if (_targetId >= 0) sb.Append($" target={_targetId} dist={_targetDist:F1} src={_src} point={_pointKind}");
        Plugin.Heartbeat(cfg.Tag + "_GATE", sb.ToString());
    }

    /// <summary>
    /// v0.6.0/v0.35.0 — where to aim, per `Aim/Hitbox` (evidence: docs/evidence/absorb-weakspot-shield-evidence.md §3–§4):
    ///   Weak = a weak-spot collider only;
    ///   Body = the hitbox centre (`OCBodyPart.GetCenterTrans`, else centerPointTrans, else the transform raised by half
    ///          the entity's height);
    ///   Auto = the weak spot when a bullet sent at it REACHES it, else the body centre - and when the body centre is
    ///          behind a shield, the first exposed body collider.
    /// v0.35.0: the weak spot is a collider whose TAG the game pays as a weak hit (HitZones / HitZoneTags) - its bounds
    /// centre, nearest the crosshair first. "Reaches" = the nearest collider on the camera ray to that point is that weak
    /// collider or another weak collider of the same target (body in front = covered, shield = shield, world = blocked).
    /// The v0.13.4 head-bone route is gone. `OCBodyPart.GetWeakTrans` is only used when the scan found no weak collider,
    /// and only when it is not its own `centerPointTrans` fallback. A collider pick is cached per entity for LosTtl.
    /// </summary>
    private bool TargetPoint(NewPlayerObject o, Cfg cfg, Vector3 eye, Vector3 fwd, Transform gTrans, bool probe, out Vector3 p,
                             out AimAnchor anchor, out string kind)
    {
        p = Vector3.zero; kind = "-"; anchor = default;
        var mode = cfg.Hitbox?.Trim();
        bool bodyOnly = string.Equals(mode, "Body", StringComparison.OrdinalIgnoreCase);
        bool weakOnly = string.Equals(mode, "Weak", StringComparison.OrdinalIgnoreCase);
        float now = Time.realtimeSinceStartup;
        float dy = 0f;
        try { if (!cfg.Instant) dy = Settings.AimWeakOffsetY.Value; } catch { }
        if (!float.IsFinite(dy)) dy = 0f;
        var off = new Vector3(0f, dy, 0f);
        var zones = gTrans != null ? HitZones.Get(gTrans, now) : null;
        IntPtr rootPtr = GameApi.Ptr(gTrans);

        // the cached pick of this entity (same collider, still a live hit box): no ray this tick
        if (rootPtr != IntPtr.Zero && _picks.TryGetValue(rootPtr, out var pk) && now < pk.Next &&
            pk.ObjectPtr != IntPtr.Zero && pk.ObjectPtr == GameApi.Ptr(o) && Vector3.Distance(pk.Eye, eye) <= LosSamePoint &&
            pk.ColPtr != IntPtr.Zero && GameApi.Ptr(pk.Col) == pk.ColPtr && HitZones.Live(pk.Col) &&
            (!bodyOnly || !pk.Kind.StartsWith("weak", StringComparison.Ordinal)) &&
            (!weakOnly || pk.Kind.StartsWith("weak", StringComparison.Ordinal)))
        {
            Vector3 cc = pk.Col.bounds.center;
            bool weakPick = pk.Kind.StartsWith("weak", StringComparison.Ordinal);
            p = cc + (weakPick ? off : Vector3.zero);
            anchor = ColliderAnchor(pk.Col, cc, weakPick ? off : Vector3.zero);
            kind = pk.Kind;
            return true;
        }

        string why = null;
        if (!bodyOnly && zones != null && zones.Weak.Count > 0)
        {
            Collider first = null;
            Vector3 firstC = default;
            int tests = 0;
            int n = OrderByAngle(zones.Weak, eye, fwd);
            for (int k = 0; k < n; k++)
            {
                var c = zones.Weak[_order[k]];
                Vector3 wc = _orderPt[k];
                if (first == null) { first = c; firstC = wc; }
                // v0.34.0: the 8 deg "reachable" test is a PULL rule (no big jump onto a far weak spot); with 静默自瞄 /
                // 子弹追踪 carrying the shot (cfg.WeakAnyAngle) any angle is fine.
                if (!cfg.WeakAnyAngle && Vector3.Angle(fwd, wc - eye) > 8f) { why ??= "angle"; continue; }
                if (!probe || tests >= MaxWeakTests || _reachRays >= ReachBudget) { why ??= "untested"; break; }
                tests++;
                string r = ReachTest(eye, wc, gTrans, zones, c);
                if (r == "ok" || (r == "blocked" && !cfg.RequireVisibleRay))
                {
                    p = wc + off; anchor = ColliderAnchor(c, wc, off);
                    kind = "weak";
                    string src = HitZones.TagOf(c);
                    Remember(o, eye, rootPtr, c, kind, now);
                    if (r == "ok" && cfg.RequireVisibleRay && dy == 0f) CacheVisible(o, eye, p);
                    LogAimPoint(o, src, p, r);
                    return true;
                }
                why = r;
            }
            if (weakOnly && first != null)
            {
                p = firstC + off; anchor = ColliderAnchor(first, firstC, off);
                kind = "weak reason=" + (why ?? "untested");
                LogAimPoint(o, HitZones.TagOf(first), p, why ?? "untested");
                return true;
            }
        }
        else if (!bodyOnly && WeakTransPoint(o, cfg, eye, fwd, gTrans, off, out p, out anchor))
        {
            kind = "weak";
            LogAimPoint(o, "weak-trans", p, "los");
            return true;
        }
        else if (weakOnly)
        {
            // v0.36.4: Hitbox=Weak used to return "no point" here, i.e. a monster WITHOUT a usable weak spot (no
            // weak-tagged collider, no real GetWeakTrans node - the tiny 一刀怪 family, modeldata 2001-2007/2421/2423,
            // ModelHight 0.7) was never a candidate: the user's 「体型非常小的小怪自动战斗不打」, AIM_GATE
            // rejects[noPoint=3] at 2026-10-26 23:23:30. It now takes the body centre like Hitbox=Auto does; a monster
            // that HAS a weak spot still gets the weak spot (above). Evidence: chest-label-font-smallmob-evidence.md 3.
            // The user named the swarm: 灯笼鬼 / 自爆灯笼鬼 / 炎爆灯笼鬼 (monsterdata 20031/20041/30041, models 2003/2004/3004
            // 「一刀怪」, FightType 134221825 WARRIOR_NORBADGER) - 0 AIM_TARGET lines with that fightType in every log.
            why = "none";
            NoWeakProbe(o, zones);
        }

        // the body centre
        Transform centre = null;
        try
        {
            var b = o.BodyPartCom;
            if (b != null) centre = b.GetCenterTrans();
        }
        catch { }
        if (centre == null) { try { centre = o.centerPointTrans; } catch { } }
        if (centre != null)
        {
            p = centre.position;
            anchor = AimAnchor.At(centre, Vector3.zero);
            kind = bodyOnly || weakOnly ? "center" : "auto->center";
            if (why != null) kind += " reason=weak-" + why;
            if (weakOnly) LogAimPoint(o, "center:no-weak", p, "fallback");   // v0.36.4: the Weak-mode fallback above
            // v0.35.0: a shield-carrying target - is the centre behind the shield? Then aim at an exposed body part.
            if (probe && zones != null && zones.Shields > 0 && _reachRays < ReachBudget &&
                ReachTest(eye, p, gTrans, zones, null) == "shield" &&
                ExposedBodyPoint(zones, eye, fwd, gTrans, out var bp, out var bc))
            {
                p = bp; anchor = ColliderAnchor(bc, bp, Vector3.zero);
                kind = "body reason=shield";
                Remember(o, eye, rootPtr, bc, kind, now);
                LogAimPoint(o, "body:" + HitZones.TagOf(bc), p, "ok");
            }
            return true;
        }
        try
        {
            var g = gTrans;
            if (g != null)
            {
                var up = Vector3.up * HalfHeight(o);   // v0.36.4: was max(0.5, h/2) - above a 0.7 m monster's body
                p = g.position + up;
                anchor = AimAnchor.At(g, up);
                kind = bodyOnly || weakOnly ? "game" : "auto->game";
                return true;
            }
        }
        catch { }
        return false;
    }

    // v0.35.0: scratch for OrderByAngle (main thread, at most 8 entries; HitZones keeps <= 6 per list)
    private readonly int[] _order = new int[8];
    private readonly Vector3[] _orderPt = new Vector3[8];
    private readonly float[] _orderAng = new float[8];

    /// <summary>v0.35.0: the live colliders of <paramref name="list"/> by angle from the crosshair (insertion sort into
    /// <see cref="_order"/> / <see cref="_orderPt"/>); returns how many. Equal angles keep the list order, so a
    /// first-choice weak tag stays ahead of a second-choice one.</summary>
    private int OrderByAngle(List<Collider> list, Vector3 eye, Vector3 fwd)
    {
        int n = 0;
        for (int i = 0; i < list.Count && n < _order.Length; i++)
        {
            var c = list[i];
            if (!HitZones.Live(c)) continue;
            Vector3 pt;
            try { pt = c.bounds.center; } catch { continue; }
            if (!Ballistics.Finite(pt)) continue;
            float a = Vector3.Angle(fwd, pt - eye);
            int j = n++;
            while (j > 0 && _orderAng[j - 1] > a) { _order[j] = _order[j - 1]; _orderPt[j] = _orderPt[j - 1]; _orderAng[j] = _orderAng[j - 1]; j--; }
            _order[j] = i; _orderPt[j] = pt; _orderAng[j] = a;
        }
        return n;
    }

    /// <summary>v0.35.0: the live anchor of a collider's bounds centre (local to the collider's transform).</summary>
    private static AimAnchor ColliderAnchor(Collider c, Vector3 centre, Vector3 off)
    {
        try
        {
            var t = c.transform;
            return AimAnchor.Offset(t, t.InverseTransformPoint(centre), off);
        }
        catch { return default; }
    }

    private void Remember(NewPlayerObject o, Vector3 eye, IntPtr rootPtr, Collider c, string kind, float now)
    {
        if (rootPtr == IntPtr.Zero || c == null) return;
        if (_picks.Count >= LosCacheMax) _picks.Clear();
        _picks[rootPtr] = new PickEntry { ColPtr = GameApi.Ptr(c), Col = c, Kind = kind,
            ObjectPtr = GameApi.Ptr(o), Eye = eye, Next = now + LosTtl };
    }

    /// <summary>v0.30.0/v0.35.0: a reach-tested weak point is also the aim sample of the strict LOS - publish the verdict so
    /// the candidate's gate (ResolveCandidates) does not cast the same ray again. A rejected point is never cached.</summary>
    private void CacheVisible(NewPlayerObject o, Vector3 eye, Vector3 p)
    {
        try
        {
            // A single aim sample cannot stand in for all three strict samples.
            if (StrictSamples()) return;
            int wid = o.ObjectID;
            IntPtr ptr = GameApi.Ptr(o);
            if (wid == 0 || ptr == IntPtr.Zero) return;
            if (_losCache.Count >= LosCacheMax) _losCache.Clear();
            _losCache[wid] = new LosEntry { ObjectPtr = ptr, Eye = eye, Point = p, Next = Time.realtimeSinceStartup + LosTtl, Visible = true };
        }
        catch { }
    }

    /// <summary>
    /// v0.35.0 — the entity has no bullet-hittable weak-tagged collider in its hierarchy: fall back to
    /// <c>OCBodyPart.GetWeakTrans</c> (RVA 0xFDBE60), but only when it returned a real tagged node - its own fallback is
    /// <c>centerPointTrans</c>, which is the body, not a weak spot. The point is that node's collider centre (or the node);
    /// the old angle / visibility / at-feet rules apply.
    /// </summary>
    private bool WeakTransPoint(NewPlayerObject o, Cfg cfg, Vector3 eye, Vector3 fwd, Transform gTrans, Vector3 off,
                                out Vector3 p, out AimAnchor anchor)
    {
        p = default; anchor = default;
        try
        {
            var b = o.BodyPartCom;
            if (b == null) return false;
            var wt = b.GetWeakTrans(false, false, false);
            if (wt == null) return false;
            Transform cpt = null;
            try { cpt = o.centerPointTrans; } catch { }
            if (cpt != null && GameApi.Ptr(cpt) == GameApi.Ptr(wt)) return false;
            var col = wt.GetComponent<Collider>();
            Vector3 c = col != null ? col.bounds.center : wt.position;
            if (AtFeet(o, c)) return false;
            if (!cfg.WeakAnyAngle && Vector3.Angle(fwd, c - eye) > 8f) return false;
            p = c + off;
            if (cfg.RequireVisibleRay)
            {
                if (!Visible(eye, fwd, p, _heroTrans, gTrans, out _)) return false;
                if (!_losUnreadable) CacheVisible(o, eye, p);
            }
            anchor = col != null ? ColliderAnchor(col, c, off) : AimAnchor.At(wt, off);
            return true;
        }
        catch { return false; }
    }

    /// <summary>v0.35.0: the first body collider (nearest the crosshair) a bullet reaches without a shield in the way.</summary>
    private bool ExposedBodyPoint(HitZones.Entry zones, Vector3 eye, Vector3 fwd, Transform root, out Vector3 p, out Collider col)
    {
        p = default; col = null;
        int n = OrderByAngle(zones.Body, eye, fwd);
        int tests = 0;
        for (int k = 0; k < n && tests < MaxBodyTests && _reachRays < ReachBudget; k++)
        {
            tests++;
            if (ReachTest(eye, _orderPt[k], root, zones, null) != "ok") continue;
            p = _orderPt[k]; col = zones.Body[_order[k]];
            return true;
        }
        return false;
    }

    /// <summary>
    /// v0.35.0 — would a bullet sent from <paramref name="eye"/> at <paramref name="to"/> land on the target, on its weak
    /// spot (<paramref name="want"/> non-null), or on something else? The NEAREST collider on the ray decides (a bullet
    /// stops at the first thing it meets): a shield (anyone's) = "shield", not the target = "blocked", for a weak point
    /// anything but a weak collider of the target = "covered", else "ok". Nothing hit at all = "ok" (fail-open: the aim
    /// is never made useless by an unreadable ray). One RaycastNonAlloc into the shared buffer, counted in rays= and
    /// budgeted by <see cref="ReachBudget"/> per tick.
    /// </summary>
    private string ReachTest(Vector3 eye, Vector3 to, Transform root, HitZones.Entry zones, Collider want)
    {
        using var timing = CombatPerf.Measure(CombatPerf.Area.Los);
        try
        {
            Vector3 dir = to - eye;
            float dist = dir.magnitude;
            if (dist < 0.05f) return "ok";
            _rays++; _reachRays++;
            _rayBuf ??= new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<RaycastHit>(RayBufSize);
            var ray = new Ray(eye, dir / dist);
            var hits = _rayBuf;
            // Layer 17 is a targeting volume, not a bullet collision. It often surrounds
            // the real head. Retain the separate strict LOS check for the selected target.
            int mask = want != null ? ShotControl.ProjectileMask : StrictMask();
            int n = Physics.RaycastNonAlloc(ray, hits, dist + 0.3f, mask);
            if (n >= RayBufSize) { hits = Physics.RaycastAll(ray, dist + 0.3f, mask); n = hits != null ? hits.Length : 0; _bufFallbacks++; }
            if (hits == null) return "ok";
            Collider best = null;
            float bestD = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                var c = hits[i].collider;
                if (c == null) continue;
                float d = hits[i].distance;
                if (d >= bestD) continue;
                if (_heroTrans != null && IsUnder(c.transform, _heroTrans)) continue;
                best = c; bestD = d;
            }
            if (best == null) return "ok";
            var z = HitZones.ZoneOf(best);
            if (z == HitZone.Shield) return "shield";
            if (!Owned(best, root, zones)) return "blocked";
            if (want == null) return "ok";
            return best.Pointer == want.Pointer || HitZoneTags.IsWeak(z) ? "ok" : "covered";
        }
        catch { return "ok"; }
    }

    /// <summary>v0.35.0: is this collider part of the target? The scanned collider set first (exact), then the parent walk.</summary>
    private static bool Owned(Collider c, Transform root, HitZones.Entry zones)
    {
        try
        {
            if (zones != null && zones.All.Contains(c.Pointer)) return true;
            return IsUnder(c.transform, root);
        }
        catch { return false; }
    }

    // ---- v0.19.0 strict-LOS masks. `Layer.Mask` constants (api-27663057:1687/1704), decoded in
    // docs/evidence/outline-los-evidence.md §2.1: AimatMask = {0,12,16,17,30,31}, RayCastCartoonMask =
    // {0,11,12,16,30,31}. The UNION is the right blocker set for our predicate - it adds layer 11 (the enemy
    // BODY, `Layer.Mask.RayCastMonster` = 2048), which AimatMask is missing, so the target's own body
    // collider becomes findable, and it is what the game's own bullets use (RayCastCartoonMask).
    private const int MASK_AIMAT = unchecked((int)0xC0031001);
    private const int MASK_CARTOON = unchecked((int)0xC0011801);
    private const int MASK_STRICT = MASK_AIMAT | MASK_CARTOON;   // 0xC0031801, both halves live in the log

    /// <summary>
    /// v0.19.0 — the mask the strict LOS ray uses: the game's own statics OR'ed at runtime, with the literal
    /// union as the last resort, so a bad read can NEVER fail open (the v0.5.1 code returned `true` on
    /// `mask == 0`, which would silently disable the whole gate). A disagreement is logged, throttled.
    /// The resolved value is memoized (0 = not resolved yet) because the predicate runs once per candidate
    /// per frame and the two `Layer.Mask` members are C# literal statics that cannot change at runtime; a
    /// failed read stays unresolved, so it is retried instead of being frozen into the literal.
    /// </summary>
    private int StrictMask()
    {
        int m = _strictMask;
        if (m == 0)
        {
            m = GameApi.I(GameApi.GetStatic("Layer.Mask", "AimatMask"))
              | GameApi.I(GameApi.GetStatic("Layer.Mask", "RayCastCartoonMask"));
            _strictMask = m;
        }
        _losMaskSrc = m == MASK_STRICT ? "static" : "literal";
        if (m != MASK_STRICT)
            if (Plugin.ShouldLog("AIM_LOS", 30.0))
                Plugin.Heartbeat("AIM_LOS", $"losMaskSrc=static mask=0x{m:X8} want=0x{MASK_STRICT:X8} (aimat=0x{MASK_AIMAT:X8} cartoon=0x{MASK_CARTOON:X8})");
        return m != 0 ? m : MASK_STRICT;
    }

    /// <summary>v0.19.0: Aim/StrictLos — sample the body centre + a low torso point as well (default ON).</summary>
    private static bool StrictSamples()
    {
        try { return Settings.AimStrictLos.Value; } catch { return true; }
    }

    /// <summary>v0.19.0: one strict-LOS sample point and its verdict.</summary>
    private struct LosPoint
    {
        public string Label;
        public Vector3 To;
        public float Dist;
        public bool Clear;
        public float Own, World;
        public string OwnName, WorldName;
        public bool CamInside;
        public string CamInsideBy;
        /// <summary>v0.35.0: the nearest thing on the ray is a shield (the target's own or anyone's).</summary>
        public bool Shield;
        public string ShieldName;
    }

    /// <summary>
    /// v0.19.0 — the body centre + half height the strict samples use: the SAME transforms
    /// <see cref="TargetPoint"/> resolves (OCBodyPart.GetCenterTrans, else centerPointTrans, else
    /// gameTrans + up*half). False when none of them resolves, in which case only the aim point is sampled.
    /// </summary>
    private static bool BodyCentre(NewPlayerObject o, out Vector3 c, out float half)
    {
        c = Vector3.zero;
        half = HalfHeight(o);   // v0.36.4 (was max(0.5, h/2): the "low" sample of a small monster went under the floor)
        try
        {
            var b = o.BodyPartCom;
            if (b != null)
            {
                var t = b.GetCenterTrans();
                if (t != null) { c = t.position; return true; }
            }
        }
        catch { }
        try { var t = o.centerPointTrans; if (t != null) { c = t.position; return true; } } catch { }
        try
        {
            var g = o.gameTrans;
            if (g != null) { c = g.position + Vector3.up * half; return true; }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// v0.19.0 — the verdict for ONE sample point: a ray cast from <paramref name="eye"/> ITSELF (the v0.5.1
    /// "0.5 m in front of the camera" origin is GONE - no mask contains the hero's layer, so the offset was
    /// unnecessary, and it silently skipped every wall within 0.5 m), verdict by DISTANCE and never by the
    /// RaycastAll array order (the game itself List.Sort's before scanning: AimAssistCtrl.CheckRaycastAll,
    /// RVA 0xDA8D10). Throws only when Physics itself throws - the caller fails OPEN there.
    /// </summary>
    // v0.34.1 (perf): the reusable LOS result buffers (game-heap arrays allocated once) and the name-sampling clock.
    private const int RayBufSize = 32, OvlBufSize = 16;
    private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<RaycastHit> _rayBuf;
    private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Collider> _ovlBuf;
    private static int _bufFallbacks;
    private static float _losNameNext;

    private static LosPoint CastPoint(Vector3 eye, Vector3 to, int mask, Transform hero, Transform targetRoot, string label)
    {
        using var timing = CombatPerf.Measure(CombatPerf.Area.Los);
        var r = new LosPoint { Label = label, To = to, Dist = Vector3.Distance(eye, to), Clear = true, Own = float.MaxValue, World = float.MaxValue };

        // (A) the camera itself must not sit inside geometry - this replaces the 0.5 m forward origin as the
        // guard against the hero's own colliders (IsUnder(hero) below is kept) and closes the "peeking a
        // corner / standing in a doorway" hole of the evidence note §2.4 (hole 2).
        _ovl++;
        // v0.34.1 (perf): fill a reusable buffer (OverlapSphereNonAlloc, api-27663057:5407); a FULL buffer falls back
        // to the allocating call so the verdict is exactly the old one.
        _ovlBuf ??= new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Collider>(OvlBufSize);
        var near = _ovlBuf;
        int nNear = Physics.OverlapSphereNonAlloc(eye, 0.15f, near, mask);
        if (nNear >= OvlBufSize) { near = Physics.OverlapSphere(eye, 0.15f, mask); nNear = near != null ? near.Length : 0; _bufFallbacks++; }
        if (near != null)
        {
            for (int i = 0; i < nNear; i++)
            {
                var col = near[i];
                if (col == null) continue;
                var go = col.gameObject;
                if (go == null) continue;
                var t = go.transform;
                if (IsUnder(t, hero) || IsUnder(t, targetRoot)) continue;
                r.CamInside = true; r.CamInsideBy = go.name + "/layer" + go.layer;
                r.Clear = false;
                return r;
            }
        }

        Vector3 dir = to - eye;
        float dist = dir.magnitude;
        if (dist < 0.05f) return r;                  // the point is on the eye: nothing can be in between

        // The cast runs 0.5 m PAST the point so the target's own collider is still found when the aim point
        // sits just inside its mesh; hits at/behind the point are not blockers. The -0.15 m epsilon is on
        // THIS SKIP ONLY (note §2.4: "keep the epsilon only on the skip").
        _rays++;
        // v0.34.1 (perf): RaycastNonAlloc (api-27663057:5387) into a reusable buffer instead of a new RaycastHit[] on
        // the GAME heap per check; a full buffer falls back to RaycastAll (identical hit set - the verdict below is by
        // distance, never by order).
        _rayBuf ??= new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<RaycastHit>(RayBufSize);
        var ray = new Ray(eye, dir / dist);
        var hits = _rayBuf;
        int nHits = Physics.RaycastNonAlloc(ray, hits, dist + 0.5f, mask);
        if (nHits >= RayBufSize) { hits = Physics.RaycastAll(ray, dist + 0.5f, mask); nHits = hits != null ? hits.Length : 0; _bufFallbacks++; }
        if (hits == null) return r;                  // unreadable -> fail open; the caller logs it
        GameObject ownGo = null, worldGo = null;
        Collider ownCol = null, worldCol = null;
        var zones = HitZones.Peek(targetRoot);       // v0.35.0: exact ownership by the scanned collider set
        for (int i = 0; i < nHits; i++)
        {
            var col = hits[i].collider;
            if (col == null) continue;
            var go = col.gameObject;
            if (go == null) continue;
            var t = go.transform;
            if (IsUnder(t, hero)) continue;          // cannot happen with these masks; v0.5.1 guard kept
            float d = hits[i].distance;
            if (d >= dist - 0.15f) continue;
            if (Owned(col, targetRoot, zones))
            {
                if (d < r.Own) { r.Own = d; ownGo = go; ownCol = col; }
            }
            else if (d < r.World) { r.World = d; worldGo = go; worldCol = col; }
        }

        if (r.World == float.MaxValue) r.Clear = true;    // nothing but the target (or nothing at all) in the way
        else if (r.Own < r.World) r.Clear = true;         // the target's own collider is IN FRONT of the world hit
        else r.Clear = false;                             // coplanar/behind -> blocked
        // v0.35.0 (evidence absorb-weakspot-shield §4): the bullet stops at the NEAREST collider. A shield there - the
        // target's own held shield (which v0.19.0 counted as "the target", i.e. clear) or anyone else's - blocks.
        var nearest = r.Own < r.World ? ownCol : worldCol;
        if (nearest != null && HitZones.ZoneOf(nearest) == HitZone.Shield)
        {
            r.Clear = false;
            r.Shield = true;
            try { r.ShieldName = HitZones.TagOf(nearest) + "/" + nearest.gameObject.name; } catch { r.ShieldName = "?"; }
        }
        // v0.34.1 (perf): the collider NAMES are log text only (block reason, AIM_LOS / AIM_GATE). Each .name copies a
        // string out of the game heap, so they are read for a BLOCKED verdict (it carries the reason) and otherwise at
        // most twice a second for the diagnostic lines.
        float nowN = Time.realtimeSinceStartup;
        if (!r.Clear || nowN >= _losNameNext)
        {
            if (r.Clear) _losNameNext = nowN + 0.5f;
            if (ownGo != null) r.OwnName = ownGo.name + "/layer" + ownGo.layer;
            if (worldGo != null) r.WorldName = worldGo.name + "/layer" + worldGo.layer;
        }
        // v0.19.0: `own < world` is a strict inequality on raw distances, so two coplanar colliders (an aimat
        // box flush against a wall) can flap on float noise. If that is observed, use `r.Own + 0.05f < r.World`
        // (evidence note §2.4(iii)); `own=`/`world=` are logged on both the AIM_LOS line and in the block text.
        return r;
    }

    /// <summary>
    /// v0.19.0 — STRICT line of sight (evidence: docs/evidence/outline-los-evidence.md §2). The v0.5.1 predicate had
    /// five holes, all of which the user's 「概率出现隔墙瞄人，尤其是打死一个敌人转火」 report sits on:
    ///   (1) verdict by RaycastAll ARRAY ORDER - a world hit only blocked when it came BEFORE the target's own
    ///       collider in the array (fixed: distances are compared, the game sorts for the same reason);
    ///   (2) the 0.5 m forward origin - a wall within 0.5 m of the eye was skipped (fixed: cast from `eye`,
    ///       with the camera-inside-geometry guard in <see cref="CastPoint"/>);
    ///   (3) a single sample point (fixed: 3 points when Aim/StrictLos is on, EVERY one of them must be clear);
    ///   (4) `AimatMask` (0xC0031001) lacks layer 11, the enemy BODY layer (fixed: the union mask, above);
    ///   (5) the `MonsterDefaultMask` fallback is the game's GROUND mask (`CheckLandMask`) and `mask == 0 ->
    ///       true` failed open (fixed: literal union in <see cref="StrictMask"/>, never fails open).
    /// Fail policy: mask -> never fail-open (literal + throttled log); a Physics failure -> fail OPEN with a
    /// throttled `AIM_LOS losUnreadable=1` (failing closed there would reproduce the v0.5.1
    /// 「开启可见瞄准后完全失效」 complaint); everything else -> fail closed.
    /// KNOWN LIMITATION (behaviour deliberately unchanged, only logged): the predictive lead applied later in
    /// <see cref="AimPoint"/> can move the aim point up to `Aim/MaxLeadDeg` off the segment checked here, and
    /// `Aim/PredictLead`'s time-of-flight offset is unchecked too; `leadDeg=`/`t=` are reported on the
    /// `AIM_LOS` line while they are non-zero so a future session can decide what to do about them.
    /// The 6-arg overload samples the aim point ONLY: it is used by <see cref="TargetPoint"/>'s weak-spot
    /// reachability test, where the extra points would change WHICH point is chosen, not just the verdict.
    /// </summary>
    private bool Visible(Vector3 eye, Vector3 fwd, Vector3 to, Transform hero, Transform targetRoot, out string block)
        => Visible(eye, fwd, to, hero, targetRoot, null, out block);

    /// <summary>v0.19.0 — as above, with the entity so the body centre / low torso can be sampled as well.</summary>
    private bool Visible(Vector3 eye, Vector3 fwd, Vector3 to, Transform hero, Transform targetRoot, NewPlayerObject target, out string block)
    {
        block = null;
        int mask = StrictMask();
        _losMask = mask;
        _losOrder = "compared";                  // v0.19.0: distance verdict, never the RaycastAll order
        _losCamInside = 0;
        _losUnreadable = false;
        _losVerdict = "-";
        _losBlockDist = -1f; _losOwnDist = -1f; _losTargetDist = -1f;
        _losOwnName = "-"; _losWorldName = "-";
        _losClearPts = 0;

        // the sample points: the resolved aim point, plus (Aim/StrictLos, default ON) the body centre and a
        // low torso point, so a head that clears cover cannot make a body behind it "visible".
        int n = 0;
        _pts[n].Label = "aim"; _pts[n].To = to; n++;
        // A floating point has no humanoid feet. Keep the strict blocker/shield test
        // on its actual anchor, without sampling the unrelated column below it.
        if (target != null && StrictSamples() && BodyCentre(target, out var centre, out var half))
        {
            _pts[n].Label = "center"; _pts[n].To = centre; n++;
            _pts[n].Label = "low"; _pts[n].To = centre - Vector3.up * (half * 0.5f); n++;
        }
        _losPts = n;
        _losTargetDist = Vector3.Distance(eye, to);

        int blocking = -1;
        for (int i = 0; i < n; i++)
        {
            LosPoint p;
            try { p = CastPoint(eye, _pts[i].To, mask, hero, targetRoot, _pts[i].Label); }
            catch (Exception e)
            {
                // v0.19.0 fail policy: Physics itself failed -> fail OPEN (never reproduce v0.5.1's
                // 「开启可见瞄准后完全失效」) and log it so the verdict stays diagnosable.
                _losUnreadable = true;
                if (Plugin.ShouldLog("AIM_LOS", 5.0))
                    Plugin.Heartbeat("AIM_LOS", "losUnreadable=1 " + e.GetType().Name + ": " + e.Message);
                p = new LosPoint { Label = _pts[i].Label, To = _pts[i].To, Dist = Vector3.Distance(eye, _pts[i].To), Clear = true, Own = float.MaxValue, World = float.MaxValue };
            }
            // v0.35.0: a SHIELD on the extra body samples (center / low) is not cover - a shield over the legs must not
            // reject a head that is exposed; the aim sample (i == 0) is where the bullet goes, and a shield there blocks.
            if (!p.Clear && p.Shield && !p.CamInside && i > 0) p.Clear = true;
            _pts[i] = p;
            if (p.CamInside) _losCamInside = 1;
            if (p.Clear) _losClearPts++;
            else if (blocking < 0) blocking = i;
        }

        // the reported numbers come from the point that decided the verdict (the first blocker), else the aim
        var d = _pts[blocking >= 0 ? blocking : 0];
        _losOwnDist = d.Own == float.MaxValue ? -1f : d.Own;
        _losBlockDist = d.World == float.MaxValue ? -1f : d.World;
        _losOwnName = d.OwnName ?? "-";
        _losWorldName = d.WorldName ?? "-";

        if (blocking < 0) { _losVerdict = "clear"; return true; }     // EVERY sample point clear (strict)
        _losVerdict = d.Shield ? "shield" : "blocked";
        block = d.CamInside ? "cam-inside:" + d.CamInsideBy
              : d.Shield ? "shield:" + (d.ShieldName ?? "?")
              : $"{d.WorldName}@{d.World:F1}m (own={(d.Own == float.MaxValue ? "none" : d.Own.ToString("F1") + "m")})";
        return false;
    }

    /// <summary>v0.19.0: `aim@12.4m,center@12.9m,low@13.1m` for the {Tag}_GATE / AIM_LOS lines.</summary>
    private string LosSamples()
    {
        if (_losPts <= 0) return "-";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _losPts && i < _pts.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(_pts[i].Label).Append('@').Append(_pts[i].Dist.ToString("F1")).Append('m');
        }
        return sb.ToString();
    }

    /// <summary>v0.19.0: a LOS distance for the log (`-` when that point saw nothing).</summary>
    private static string M(float v) => v < 0f ? "-" : v.ToString("F1") + "m";

    /// <summary>v0.19.0: clear the strict-LOS record (per tick, and when no target is chosen).</summary>
    private void LosReset()
    {
        _losPts = 0; _losClearPts = 0; _losVerdict = "-"; _losMaskSrc = "-";
        _losBlockDist = -1f; _losOwnDist = -1f; _losTargetDist = -1f;
        _losOwnName = "-"; _losWorldName = "-"; _losOrder = "-"; _losCamInside = 0; _losUnreadable = false;
    }

    /// <summary>
    /// v0.19.0 — the per-CHOSEN-target `AIM_LOS` line (throttled 1 s). `losBlockedBy=` is only ever set from
    /// a REJECTED candidate, so without this line a wrong verdict on the CHOSEN target is invisible (the
    /// evidence note §2.6: the user's report was unfalsifiable from the log alone).
    /// </summary>
    private void LogLos(NewPlayerObject o)
    {
        try
        {
            float now = Time.realtimeSinceStartup;
            if (now - _losLastLog < 1f) return;
            _losLastLog = now;
            var sb = new System.Text.StringBuilder();
            sb.Append($"target={o.ObjectID} verdict={_losVerdict} mask=0x{_losMask:X8} maskSrc={_losMaskSrc}");
            sb.Append($" pts={_losClearPts}/{_losPts} samples={LosSamples()} order={_losOrder}");
            sb.Append($" own={_losOwnName}@{M(_losOwnDist)} world={_losWorldName}@{M(_losBlockDist)}");
            sb.Append($" camInside={_losCamInside} dist={M(_losTargetDist)} point={_pointKind} strict={(StrictSamples() ? 1 : 0)}");
            if (_losUnreadable) sb.Append(" losUnreadable=1");
            // v0.19.0 KNOWN LIMITATION (behaviour unchanged): the lead applied later in AimPoint can move the
            // aim point up to Aim/MaxLeadDeg off the segment checked here, and Aim/PredictLead's flight-time
            // offset is unchecked - reported while non-zero so a future session can decide.
            if (Math.Abs(_leadDeg) > 0.01f || _leadT > 0.01f) sb.Append($" leadDeg={_leadDeg:F2} t={_leadT:F1}ms");
            Plugin.Heartbeat("AIM_LOS", sb.ToString());
        }
        catch { }
    }

    /// <summary>True when <paramref name="t"/> is the root or a descendant of it (bounded parent walk). v0.35.0: 24
    /// levels (was 12 - a weak collider under a Bip001 head can sit deeper than that and counted as world cover).</summary>
    private static bool IsUnder(Transform t, Transform root)
    {
        if (t == null || root == null) return false;
        try
        {
            for (int i = 0; i < 24 && t != null; i++)
            {
                if (t == root) return true;
                t = t.parent;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// v0.24.0 — the camera that PROJECTS the world for the pull (<c>WorldToViewportPoint</c> / the pixel offset
    /// fed to the mouse). In third person the rendered view belongs to <c>CameraManager.TpsCameraCom</c>
    /// (<c>api-27663057:284</c> public static property over the private <c>_tpsCameraCom</c>, 0x18); when that
    /// component is live it is used, otherwise the main camera - and always the main camera in first person.
    /// READ ONLY: this adds no camera writer, the pull still writes nothing but a bounded relative mouse delta.
    /// The DIRECTION base stays <see cref="CameraTransform"/> so the aim maths is unchanged.
    /// </summary>
    internal static Camera ProjectionCamera() => EspFeature.ViewCamera();

    /// <summary>
    /// v0.24.0 (Debug/Aim360Probe) — LOG ONLY. One line per second (hard cap 100 lines/session) naming the
    /// candidate census and the chosen target, so a session can prove that 360° selection really picks a target
    /// outside the old cone. `select=1` means the cone rejection is bypassed (SelectAll or cone&gt;=180).
    /// Nothing is written: every field is a read of state Acquire already computed.
    /// </summary>
    private void Aim360Probe(Cfg cfg)
    {
        try
        {
            if (!Settings.Aim360Probe.Value) return;
            if (_aim360Lines >= Aim360MaxLines) return;
            float now = Time.realtimeSinceStartup;
            if (now < _aim360Next) return;
            _aim360Next = now + 1f;
            _aim360Lines++;
            bool allRound = cfg.SelectAll || cfg.ConeDegrees >= 180f;
            Plugin.Heartbeat("AIM360",
                $"select={(allRound ? 1 : 0)} cands={_cands} best={_targetId} ang={_targetAngle:F1} " +
                $"cone={cfg.ConeDegrees:F0} range={cfg.MaxRange:F0}m visibleOnly={(cfg.RequireVisibleRay ? 1 : 0)} " +
                $"dist={_targetDist:F1} src={_src} point={_pointKind} lines={_aim360Lines}");
        }
        catch { }
    }

    /// <summary>
    /// v0.24.0 (Debug/TpsAimProbe) — LOG ONLY. One line per second (hard cap 100 lines/session) with both
    /// cameras' modes/positions and the crosshair ray, so a session can settle which camera the game renders
    /// and shoots through in third person (csgo-rage-plan §3.1). Read only: no position, rotation or field of
    /// view is written, and the ray is obtained through the game's own pure screen-pos helper.
    /// </summary>
    private static void TpsAimProbe()
    {
        try
        {
            if (!Settings.TpsAimProbe.Value) return;
            if (_tpsProbeLines >= TpsProbeMaxLines) return;
            float now = Time.realtimeSinceStartup;
            if (now < _tpsProbeNext) return;
            _tpsProbeNext = now + 1f;
            _tpsProbeLines++;

            string cur = "?", tps = "?";
            try { cur = CameraManager.CurCameraMode.ToString(); } catch { }
            try { tps = CameraManager.CurTpsMode.ToString(); } catch { }

            var main = CameraManager.MainCameraCom;
            var tpsCam = CameraManager.TpsCameraCom;

            string ray = "-";
            try
            {
                if (main != null)
                {
                    var r = GameApi.CallStatic("UnityHelper", "GetRayByScreenPos", main, 0f, 0f);
                    if (r is Ray cr) ray = DirText(cr.direction);
                }
            }
            catch { }
            if (ray == "-")
            {
                try { if (main != null) ray = DirText(main.transform.forward); } catch { }
            }

            bool projTps = false;
            try { projTps = Extra.TpsActive && tpsCam != null; } catch { }

            Plugin.Heartbeat("TPS_AIM_PROBE",
                $"cur={cur} tps={tps} mainPos={PosText(main)} tpsPos={PosText(tpsCam)} ray={ray} " +
                $"proj={(projTps ? "tps" : "main")} lines={_tpsProbeLines}");
        }
        catch { }
    }

    /// <summary>v0.24.0: `(x,y,z)` for the probes; "-" when the camera component is gone.</summary>
    private static string PosText(Camera c)
    {
        try { return c == null ? "-" : $"({c.transform.position.x:F1},{c.transform.position.y:F1},{c.transform.position.z:F1})"; }
        catch { return "-"; }
    }

    /// <summary>v0.24.0: `(x,y,z)` unit direction for the probes.</summary>
    private static string DirText(Vector3 v) => $"({v.x:F3},{v.y:F3},{v.z:F3})";

    /// <summary>CameraManager.MainCamera (Transform), falling back to the Camera component's transform.</summary>
    internal static Transform CameraTransform()
    {
        var t = CameraManager.MainCamera;
        if (t != null) return t;
        var cam = CameraManager.MainCameraCom;
        return cam != null ? cam.transform : null;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GRAssist;

// Plugin main loop: the GameReady gate, the once-per-frame Drive(), the phase/PERF/COST probes and the
// liveness watchdog. Part of the Plugin partial class (see Core/Plugin.cs).
public partial class Plugin
{
    private static bool _gameReady;
    private static volatile bool _inLevel;
    private static string _lastSceneName;   // v0.14.0 (C): scene-change detection for the AutoFire fail-safe
    private static int _lastSceneHandle;    // v0.32.0 (review #7): a same-name reload changes the handle
    internal static int LevelEpoch;         // increments on every scene change (a synthetic hold must not survive it)

    /// <summary>True once a level scene is active (scene name is a numeric level id).</summary>
    internal static bool InLevel => _inLevel;

    /// <summary>
    /// Hard gate for every game-API access. The plugin must not touch game types during boot:
    /// a lazy <c>Singleton&lt;T&gt;.instance</c> from our code runs the game's table init too early
    /// and leaves it half-built (that is exactly what broke the boot in v0.4.0). Uses Unity APIs
    /// only, so the gate itself can never trigger game initialisation.
    /// </summary>
    private static bool GameReady()
    {
        if (_gameReady)
        {
            // v0.33.0 (review: GameReady never re-gated): returning to the boot/login scenes (logout, "back to title")
            // puts the game back into the state the gate exists for - half-initialised singletons, no gameplay
            // objects. Pause every per-frame path again until a playable scene is stable for ReadyStableFrames.
            string now = FrameScene();
            if (!IsLoadingScene(now)) return true;
            _gameReady = false;
            _inLevel = false;
            _lastSceneName = null;
            _lastSceneHandle = 0;
            LevelEpoch++;
            _perfPrevStamp = 0;
            PerfReset();
            _readyScene = null;
            _readySceneFrames = 0;
            Heartbeat("GAME_READY", "lost scene=" + now + " (back to boot/login; per-frame work paused until a playable scene is stable)");
            try { RestoreAll(); } catch { }
            return false;
        }
        try
        {
            if (Time.realtimeSinceStartup < 5f) return false;          // never during the first seconds
            var scene = FrameScene();
            // v0.26.1 (2026-10-21 triage): the 4.7-5.2 s freeze logged as `ALIVE hang … phase=census` right
            // after GAME_READY is the GAME loading `start` -> `home` (engine log: asset unload + shader and
            // Enlighten setup; only 38 frames pass in 5.2 s). GameReady used to fire in the middle of it, so our
            // whole per-frame pipeline ran inside the load and the watchdog reported the load as a hang.
            // Gate on a playable scene that has been STABLE for ReadyStableFrames frames - a load cannot reach
            // that count (38 frames in 5.2 s), so the counter itself is the "load finished" signal.
            if (IsLoadingScene(scene))
            {
                _readyScene = null;
                _readySceneFrames = 0;
                if (ShouldLog("READY_WAIT", 5.0))
                    Heartbeat("READY_WAIT", "scene=" + scene + " reason=boot-or-login (per-frame work deferred)");
                return false;
            }
            if (!string.Equals(scene, _readyScene, StringComparison.Ordinal))
            {
                _readyScene = scene;
                _readySceneFrames = 0;
                return false;
            }
            if (++_readySceneFrames < ReadyStableFrames) return false;
            _gameReady = true;
            _inLevel = int.TryParse(scene, out _);
            Heartbeat("GAME_READY", $"scene={scene} frame={Time.frameCount} t={Time.realtimeSinceStartup:F1} inLevel={_inLevel} stable={_readySceneFrames}f");
            StartWatchdog();   // v0.20.5: file-IO-only liveness thread (no Unity/game API)
            // v0.34.1: the game heap's GC counter for COMBAT_PERF gameGc= (a read of System.GC.CollectionCount, never
            // hooked). Wired here, after the ready gate, never in Load().
            CombatPerf.GameGcCount ??= static () => Il2CppSystem.GC.CollectionCount(0);
            Volatile.Write(ref _warmUntilMs, Environment.TickCount64 + WarmupMs);   // v0.26.1
            return true;
        }
        catch { return false; }
    }

    /// <summary>v0.26.1 — the boot/login scenes. No gameplay object exists there, so every game API we would
    /// touch is half-initialised; `start` is what the engine log shows while logging in (GAME_READY scene=start,
    /// 2026-10-21). Empty covers the frame(s) before the first scene is active.</summary>
    private static bool IsLoadingScene(string scene) =>
        string.IsNullOrEmpty(scene) || scene == "?" || scene == "copyassets" || scene == "updater" ||
        scene == "start" || scene == "login";

    // v0.33.0 (perf): the active scene name is read ONCE per frame. GameReady() runs from the tick AND from each of
    // the three late hooks, and Drive() needs the name too; every read is an icall plus a managed string.
    private static int _sceneFrame = -1;
    private static string _sceneName = "";

    internal static string FrameScene()   // v0.38.0: internal for the DPS_RUN lines (main thread only)
    {
        int f = Time.frameCount;
        if (f != _sceneFrame)
        {
            _sceneFrame = f;
            _sceneName = SafeScene();
        }
        return _sceneName;
    }

    private const int ReadyStableFrames = 60;   // ~1 s at 60 fps; a scene load cannot reach it (38 f in 5.2 s)
    private const long WarmupMs = 3000;         // v0.26.1: the first 3 s after GAME_READY are annotated, not "hang"
    private static string _readyScene;
    private static int _readySceneFrames;
    private static long _warmUntilMs;

    // v0.26.1 — one-shot cost probe for our OWN tick body. The 2026-10-21 triage could not attribute the
    // 4.7-5.2 s startup freeze because the watchdog only knows the LAST phase entered (which is always
    // "census", the last phase of Drive, when the stall happens after Drive returned). This measures Drive
    // itself: ONE line per session, after 300 post-ready frames.
    private static long _costFrames, _costTotalTicks, _costMaxTicks;
    private static bool _costDone;

    private static void CostProbe(long t0)
    {
        if (_costDone || !_gameReady) return;
        long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        _costFrames++;
        _costTotalTicks += dt;
        if (dt > _costMaxTicks) _costMaxTicks = dt;
        if (_costFrames < 300) return;
        _costDone = true;
        double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        Heartbeat("COST", $"drive frames={_costFrames} avg_ms={(_costTotalTicks * toMs / _costFrames):F3} " +
            $"max_ms={(_costMaxTicks * toMs):F3} scene={SafeScene()} inLevel={_inLevel}");
    }

    // v0.30.0 — per-phase cost probe. The v0.26.1 COST line only measured the HOME scene (avg 0.21 ms), which
    // says nothing about combat. This times the gap between consecutive Phase() calls, i.e. the real cost of the
    // phase that just finished, and emits ONE line per second while in a level:
    //   PERF frames=N frame_ms_avg=.. frame_ms_max=.. <phase>=..ms(max ..ms) ... (top 6 by total)
    // Gated on General/Enabled + in-level; costs two Stopwatch reads per phase.
    private static long _perfPrevStamp;
    private static string _perfPrevPhase = "-";
    private static readonly System.Collections.Generic.Dictionary<string, double> _perfSum = new();
    private static readonly System.Collections.Generic.Dictionary<string, double> _perfMax = new();
    private static double _perfFrameSum, _perfFrameMax;
    private static double _perfThisFrame;
    private static double _perfOutsideSum, _perfOutsideMax;   // v0.32.0: time spent OUTSIDE Drive (the game's frame)
    private const string IdlePhase = "idle";                   // v0.32.0: the phase name between two Drive calls
    private static int _perfFrames;
    private static float _perfNextLog;

    private static void PerfMark(string name)
    {
        try
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_perfPrevStamp != 0 && _perfPrevPhase == IdlePhase)
            {
                // v0.32.0 (review #4): the gap from the end of one Drive to the start of the next is the GAME's
                // frame (render, Present, every Harmony hook, the ImGui render thread hand-off) - NOT ours. Up to
                // v0.31.0 it was booked under the last phase name ("census"), which is why every PERF line and every
                // `ALIVE hang` blamed census. It is reported separately as outside= and never added to frame_ms.
                double oms = (now - _perfPrevStamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _perfOutsideSum += oms;
                if (oms > _perfOutsideMax) _perfOutsideMax = oms;
            }
            else if (_perfPrevStamp != 0 && _perfPrevPhase != "-")
            {
                double ms = (now - _perfPrevStamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _perfSum.TryGetValue(_perfPrevPhase, out double s);
                _perfSum[_perfPrevPhase] = s + ms;
                _perfMax.TryGetValue(_perfPrevPhase, out double m);
                if (ms > m) _perfMax[_perfPrevPhase] = ms;
                _perfFrameSum += ms;
                _perfThisFrame += ms;
                if (name == IdlePhase)
                {
                    _perfFrameMax = Math.Max(_perfFrameMax, _perfThisFrame);
                    _perfThisFrame = 0;
                }
            }
            _perfPrevStamp = now;
            _perfPrevPhase = name;
        }
        catch { }
    }

    private static void PerfFlush()
    {
        try
        {
            _perfFrames++;
            float now = Time.realtimeSinceStartup;
            if (_perfNextLog <= 0f) _perfNextLog = now + 1f;
            if (now < _perfNextLog) return;
            _perfNextLog = now + 1f;
            if (!_inLevel || _perfFrames < 2) { PerfReset(); return; }

            var order = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, double>>(_perfSum);
            order.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new System.Text.StringBuilder();
            // v0.32.0: drive_ms = OUR tick only; outside = the rest of the game's frame (not attributable to a phase).
            sb.Append("frames=").Append(_perfFrames)
              .Append(" drive_ms_avg=").Append((_perfFrameSum / _perfFrames).ToString("F2"))
              .Append(" drive_ms_max=").Append(_perfFrameMax.ToString("F2"))
              .Append(" outside_ms_avg=").Append((_perfOutsideSum / _perfFrames).ToString("F2"))
              .Append(" outside_ms_max=").Append(_perfOutsideMax.ToString("F2"));
            int n = 0;
            foreach (var kv in order)
            {
                if (n++ >= 6) break;
                _perfMax.TryGetValue(kv.Key, out double mx);
                sb.Append(' ').Append(kv.Key).Append('=').Append((kv.Value / _perfFrames).ToString("F2"))
                  .Append("ms(max ").Append(mx.ToString("F2")).Append(')');
            }
            Heartbeat("PERF", sb.ToString());
            PerfReset();
        }
        catch { }
    }

    private static void PerfReset()
    {
        _perfSum.Clear(); _perfMax.Clear();
        _perfFrameSum = _perfFrameMax = _perfThisFrame = 0;
        _perfOutsideSum = 0; _perfOutsideMax = 0;
        _perfFrames = 0;
    }

    private static void Drive()
    {
        long __cost0 = System.Diagnostics.Stopwatch.GetTimestamp();   // v0.26.1 COST probe
        try
        {
            // v0.20.5: the watchdog's "frame advanced" signal. v0.33.0: stamped BEFORE the GameReady gate, so a
            // re-gated session (back at the login scene) is not reported as one long hang.
            _watchFrame = Time.frameCount;
            Volatile.Write(ref _watchStamp, Environment.TickCount64);
            if (!GameReady()) { _watchPhase = "not-ready"; return; }
            CombatPerf.Frame(Time.frameCount);
            string sceneNow = FrameScene();
            _inLevel = int.TryParse(sceneNow, out _);
            // v0.32.0 (review #7): the epoch also follows the active scene's HANDLE (UnityEngine.SceneManagement.Scene
            // .handle, api-27663057:5287). Reloading the SAME level (death -> retry) keeps the scene NAME but creates a
            // new scene with a new handle; up to v0.31.0 that path kept every per-level cache (outline / bones / FOV /
            // recoil originals / aim heads / LOS) pointing at destroyed objects.
            int handleNow = SafeSceneHandle();
            if (!string.Equals(sceneNow, _lastSceneName, StringComparison.Ordinal) || handleNow != _lastSceneHandle)
            {
                bool sameName = string.Equals(sceneNow, _lastSceneName, StringComparison.Ordinal);
                _lastSceneName = sceneNow;
                _lastSceneHandle = handleNow;
                LevelEpoch++;
                Heartbeat("LEVEL_EPOCH", $"epoch={LevelEpoch} scene={sceneNow} handle={handleNow} reason={(sameName ? "reload" : "scene-change")}");
            }
            Phase("ui"); UiScale.Tick();      // v0.4.5: resolve the global UI scale before anything draws
            Phase("focus"); FocusTick();         // v0.7.4 (item D): focus/pause guard - releases synthetic input, owns the passthrough
            Phase("menu"); MenuTick();          // T2(a): the menu toggle is read HERE, once per frame, not in OnGUI
            Phase("capture"); CaptureTick();       // v0.6.0: in-menu key capture for the aim / auto-fire binds
            Phase("config"); ConfigTick();        // T4: pick up gra.assist.cfg edits at most once per second
            Phase("imgui"); ImGuiTick();         // v0.7.0: native backend counters + queued menu edits + ESP primitives
            Phase("damage-caps"); DamageCaps.Tick();
            // v0.34.0: the trigger's arm state is polled FIRST (once per frame - a Toggle edge must never be read twice),
            // so a trigger-only setup makes the aim engine select a target this very tick; the trigger then decides
            // on the solution the aim just published (same frame, same identity).
            Phase("auto"); AutoCombat.Tick();     // v0.35.0: 自动战斗 toggle key + AUTO_COMBAT (the override itself is Eff)
            Phase("instant"); InstantHit.Tick();
            Phase("aim"); AutoFire.PollArm(); Aim.Tick(AutoFire.Armed);
            Phase("autofire"); AutoFire.Tick();
            Phase("skill"); AutoSkill.Tick();       // v0.42.0: 自动技能 (E 獒乌·精英双持 / G 陆吾护盾, own guards + combat test)
            Phase("flight"); Flight.Tick();
            FlightActiveSnapshot = Flight.Active;
            InstantActiveSnapshot = InstantHit.Active;
            Phase("bhop"); Bhop.Tick();           // v0.24.0: 连跳 - synthetic Space (own guards + watchdog)
            Phase("move"); MoveSpeed.Tick();      // v0.37.0: 移速调节 gate (the postfix only reads the cached gate)
            Phase("interact"); InteractFire.Tick();   // v0.37.7: 开火时可互动 gate (+ the per-frame clear when the prefix is not bound)
            Phase("smith"); SmithUpgrade.Tick();
            Phase("scrollhint"); ScrollAdvisor.Tick(); // refresh protection rules before the recycle scan
            Phase("recycle"); Recycle.Tick();     // v0.25.0: 一键回收 (gated on Misc/RecycleEnabled)
            Phase("extra"); Extra.Tick();        // v0.9.0 §1/§5: the outline sweep + the recoil fallback
            Phase("bosscg"); BossCgSkip.Tick();   // v0.23.1: 跳过BOSS过场 (10 Hz / per frame during a CG, gated on Misc/AutoSkipBossCG)
            Phase("pickup"); PickupRange.Tick();  // v0.19.0: the pickup-range gate + revert + the 1/s PICKUP evidence line
            Phase("demon"); DemonDrop.Tick();     // v0.39.0: 自动激活妖气掉落物 gate + revert + the fired-drop outcome sweep
            Phase("cannon"); AutoCannon.Tick();   // v0.43.0: 自动炮弹 (夜姬丸 cannonball pickup + cannon load, 4 Hz scan)
            Phase("dps"); DpsMeter.Tick();        // v0.38.0: 秒伤统计 gate + post-settlement reset (the math runs on GRAssist-Dps)
            Phase("runstats"); RunStats.Tick();   // v0.44.0: 总伤害 (1 Hz C2GSTeamDamage) + 回收增益 layers, 4 Hz reads
            Phase("dmgprobe"); DamageProbe.Tick(); // v0.46.0: 伤害分析 gate, weapon names, 1 Hz panel read, 2 Hz snapshot
            Phase("buildprobe"); BuildProbe.Tick(); // v0.47.0: 构筑数据, one read every 3 s while 伤害分析 is on
            // The notice skip (NoticeSkip) is hook-driven and has no per-frame work.
            // v0.32.0 (review #4): the END marker is Phase(IdlePhase) in the finally below: PERF reports the time
            // between two Drive calls as outside=, and an ALIVE hang with phase=idle means the stall happened OUTSIDE
            // our tick (game / hooks / render thread).
        }
        catch (Exception e)
        {
            // A failed upstream phase must not leave a held input or a pending purchase.
            try { Flight.Restore("error"); } catch { }
            FlightActiveSnapshot = InstantActiveSnapshot = false;
            try { InteractFire.Release(); } catch { }
            try { AutoSkill.ForceRelease("error"); } catch { }
            try { Esp.ClearWorld(); } catch { }
            try { Aim.Restore(); } catch { }
            try { AutoFire.ForceRelease("error"); } catch { }
            try { Bhop.ForceRelease("error"); } catch { }
            try { SmithUpgrade.Stop("error", true); } catch { }
            try { Recycle.ForceRelease("error"); } catch { }
            HeartbeatThrottled("DRIVE_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
        finally
        {
            if (_gameReady)
            {
                Phase(IdlePhase);
                try { CostProbe(__cost0); } catch { }
                try { PerfFlush(); } catch { }
            }
        }
    }

    // v0.20.5 — liveness breadcrumb. The main thread only writes three static fields (no logging):
    //   _watchFrame = Time.frameCount once per Drive, _watchPhase = the phase name, _watchStamp = TickCount64.
    // A background thread (started after GameReady) reads them and writes ONE `ALIVE hang` line every 250 ms
    // once the frame has not advanced for >500 ms, then one `ALIVE resume` when it advances again. It never
    // touches Unity or a game API — only static fields + the heartbeat file.
    private static volatile string _watchPhase = "?";
    private static volatile int _watchFrame = -1;
    private static long _watchStamp;
    private static Thread _watchdog;
    private static int _watchdogStarted;

    private static void Phase(string name)
    {
        try
        {
            PerfMark(name);
            _watchPhase = name;
            Volatile.Write(ref _watchStamp, Environment.TickCount64);
        }
        catch { }
    }

    private static void StartWatchdog()
    {
        if (Interlocked.Exchange(ref _watchdogStarted, 1) != 0) return;
        try
        {
            _watchFrame = Time.frameCount;
            _watchPhase = "game-ready";
            Volatile.Write(ref _watchStamp, Environment.TickCount64);
            _watchdog = new Thread(WatchdogLoop) { IsBackground = true, Name = "GRAssist-Watchdog" };
            _watchdog.Start();
            Heartbeat("ALIVE", "watchdog started period=250ms threshold=500ms");
        }
        catch (Exception e)
        {
            HeartbeatThrottled("WATCHDOG_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    private static void WatchdogLoop()
    {
        int lastFrame = -1;
        bool hung = false;
        long hangStart = 0;
        int hangLines = 0, total = 0;
        while (true)
        {
            try
            {
                Thread.Sleep(250);
                int frame = _watchFrame;
                string phase = _watchPhase ?? "?";
                long stamp = Volatile.Read(ref _watchStamp);
                long now = Environment.TickCount64;
                long since = now - stamp;
                if (frame != lastFrame)
                {
                    if (hung)
                    {
                        Heartbeat("ALIVE", "resume frame=" + frame + " phase=" + phase + " hangMs=" + (now - hangStart));
                        hung = false;
                        hangLines = 0;
                    }
                    lastFrame = frame;
                    continue;
                }
                // Same frame as the previous poll and the main thread has not stamped for >500 ms.
                if (since > 500 && total < 200 && hangLines < 20)
                {
                    if (!hung) { hung = true; hangStart = stamp; hangLines = 0; }
                    bool warm = now < Volatile.Read(ref _warmUntilMs);
                    hangLines++;
                    total++;
                    // v0.26.1: during the post-GAME_READY warmup a stall is the game finishing its scene load,
                    // not a freeze of ours - log it as such and keep it to two lines.
                    if (warm && hangLines > 2) continue;
                    Heartbeat("ALIVE", "hang frame=" + frame + " phase=" + phase + " sinceMs=" + since + (warm ? " warmup=1" : ""));
                }
            }
            catch { }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;

namespace GRAssist;

/// <summary>
/// v0.38.0 — 状态栏 DPS (user: 「给模组右上角HUD加个条目：当前DPS、本局（轮回重开不同关卡也算同一局，只有结算了才算下一把）
/// 最高DPS，以中文计数单位显示（500万、16亿、1兆），这个DPS计算要及时且性能优秀（最好独立于游戏线程、避免计算卡顿影响游戏本身）」).
/// Evidence: docs/evidence/dps-meter-evidence.md. Read-only: no game field is written and nothing is sent.
///
/// Three parts on three threads:
/// <list type="bullet">
/// <item><description>COLLECT (game main thread): a prefix on <c>s2cnetwar.GS2CWStatusHP</c> - the handler of the server's
/// per-hit packet, called once per packet by the network parser and before the floating-text frame cap queues it
/// (evidence D4/D5/N4). It drops <c>iHP &lt;= 0</c>, self hits and victims that are not enemies (FightType, cached per
/// victim id per level) and adds <c>iHP</c> to one 64-bit total. No game call except the first sight of a victim, no
/// allocation, no log.</description></item>
/// <item><description>COMPUTE (own background thread <c>GRAssist-Dps</c>, below normal priority): every
/// <see cref="SampleMs"/> ms (time stamp, total) goes into a ring; the current DPS is the increase over the last
/// <c>GUI/DpsWindow</c> seconds, the run max the largest such value, and the HUD text is formatted here. The game
/// thread does no division, formatting or disk I/O for this.</description></item>
/// <item><description>DRAW (render thread): <c>ImGuiUi.DrawStatusHud</c> reads <see cref="HudText"/> - one string
/// reference.</description></item>
/// </list>
/// A run ends at the settlement: <c>MainManager.RecWarReport</c> consumes <c>WarEndPanelManager.RecWarReport</c> (1 -> 0,
/// evidence D10/N5-N7). The max is cleared at the first scene change after that, so the settlement screen still shows
/// it; level changes, 轮回 and revives never clear it. The run max is kept in <c>dps-run.txt</c>, so 保存退出 /
/// a game restart continues the same run.
/// </summary>
internal static class DpsMeter
{
    private const int SampleMs = 50;            // the compute thread's period
    private const int Ring = 256;               // >= 10 s window / 50 ms + slack
    private const int PublishEvery = 2;         // HUD text at 10 Hz (readable, still timely)
    private const long SaveMs = 5000;           // dps-run.txt at most this often
    private const long SummaryMs = 15000;       // the DPS summary line while damage flows
    private const int SummaryMax = 240;         // DPS summary lines per session
    private const int SrcMax = 40;              // DPS_SRC lines per session
    private const int VictimCacheMax = 4096;    // victim-id -> enemy cache (cleared per level anyway)
    private const int OtherMax = 64;            // non-hero attackers tracked for DPS_SRC per level

    // ---- collect side: game main thread only (the hook and Tick run there), except the Interlocked/Volatile fields
    private static bool _patched, _settlePatched;
    private static bool _on;                    // gate of the last Tick (the prefix reads it; same thread)
    private static int _heroId;                 // HeroCtrlMgr.HeroID, refreshed by Tick (probe split only)
    private static int _epoch = -1;             // Plugin.LevelEpoch the victim cache belongs to
    private static readonly Dictionary<int, bool> _enemy = new(256);
    private static readonly Dictionary<int, long> _other = new(OtherMax);   // non-hero attacker -> damage (this level)
    private static readonly HashSet<int> _srcLogged = new();
    private static int _srcLines;
    private static long _total;                 // the run-independent damage total (Interlocked; read by the compute thread)
    private static long _hits, _heroDmg, _skipNonPos, _skipSelf, _skipNotEnemy, _skipNoObj, _hookTicks, _hookTimed;
    private static readonly long[] _nibble = new long[16];   // iType & 0xF histogram (evidence D4: 1 = weapon hit)
    private static bool _settled;               // settlement seen, max not cleared yet
    private static int _settleEpoch;
    private static long _nextHero;
    private static string _gateLogged;

    // ---- main -> compute requests
    private static int _settleReq, _resetReq;   // Interlocked counters
    private static volatile float _window = 2f; // seconds (clamped in Tick)
    private static volatile bool _active;       // master + 秒伤统计 switch on: compute, else idle

    // ---- compute side: the GRAssist-Dps thread only, except the published fields
    private static Thread _thread;
    private static int _started;
    private static readonly long[] _ts = new long[Ring];
    private static readonly long[] _tot = new long[Ring];
    private static int _head, _count;
    private static long _hudCur = -1, _hudMax = -1;
    private static long _cur, _max;             // published (Volatile)
    private static volatile string _hudText = "DPS 0 · 最高 0";
    private static volatile string _hudTextEn = "DPS 0 · Peak 0";

    /// <summary>The ready-made HUD line (formatted on the compute thread). Any thread.</summary>
    public static string HudText => UiLanguage.English ? _hudTextEn : _hudText;

    /// <summary>Current DPS / run max (damage per second). Any thread.</summary>
    public static long Current => Volatile.Read(ref _cur);
    public static long RunMax => Volatile.Read(ref _max);

    /// <summary>v0.44.0: the run-independent damage total the hook adds up (only grows while 秒伤统计 counts). RunStats
    /// uses its increase between two TeamWarData replies. Any thread.</summary>
    public static long RawTotal => Volatile.Read(ref _total);

    /// <summary>v0.46.0: the GS2CWStatusHP prefix is bound (DamageProbe needs it). Main thread.</summary>
    public static bool Bound => _patched;

    private static string SavePath => Path.Combine(Path.GetDirectoryName(Plugin.HeartbeatPath) ?? ".", "dps-run.txt");

    // ------------------------------------------------------------------ hooks

    /// <summary>Bind both hooks: name + EXACT parameter types, HookGuard Resolve -> Reject -> Claim; RVA logged.</summary>
    public static void Patch()
    {
        _patched = PatchOne(typeof(global::s2cnetwar), "GS2CWStatusHP", "s2cnetwar_GS2CWStatusHPClass",
            "s2cnetwar.GS2CWStatusHP/1", "gra.assist.dps", nameof(WStatusHpPre), null);
        _settlePatched = PatchOne(typeof(global::MainManager), "RecWarReport", "",
            "MainManager.RecWarReport/0", "gra.assist.dps.settle", nameof(RecWarReportPre), nameof(RecWarReportPost));
    }

    private static bool PatchOne(Type t, string method, string sig, string name, string owner, string pre, string post)
    {
        try
        {
            var m = HookGuard.Resolve(t, method, sig);
            if (m == null) { Plugin.Heartbeat("DPS_PATCH", "0/1 " + name + " not found"); return false; }
            var why = HookGuard.Reject(m, name, "DPS_PATCH");
            if (why != null) { Plugin.Heartbeat("DPS_PATCH", "0/1 " + name + " skipped: " + why); return false; }
            if (!HookGuard.Claim(m, owner))
            {
                Plugin.Heartbeat("DPS_PATCH", "0/1 " + name + " already patched by " + (HookGuard.OwnerOf(m) ?? "?"));
                return false;
            }
            var harmony = new Harmony(owner);
            const BindingFlags F = BindingFlags.Static | BindingFlags.NonPublic;
            harmony.Patch(m,
                prefix: pre != null ? new HarmonyMethod(typeof(DpsMeter).GetMethod(pre, F)) : null,
                postfix: post != null ? new HarmonyMethod(typeof(DpsMeter).GetMethod(post, F)) : null);
            Plugin.Heartbeat("DPS_PATCH", "1/1 " + name + "(" + (post != null ? "pre+post" : "pre") + ")[rva=" + HookGuard.RvaText(m) + "]");
            return true;
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("DPS_PATCH", "err " + name + " " + e.GetType().Name + ": " + e.Message);
            return false;
        }
    }

    /// <summary>One damage packet. Counts iHP of a hit on an enemy; never throws into the game, never changes the
    /// argument (the original always runs).</summary>
    private static void WStatusHpPre(DYPublic.Duonet.s2cnetwar_GS2CWStatusHPClass data)
    {
        bool probe = DamageProbe.On;   // v0.46.0: 伤害分析 rides on this prefix (no hook of its own)
        if (!_on && !probe) return;
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("dps"); return; }   // v0.36.1 rule
        try
        {
            bool timed = (++_hits & 63) == 0;
            long t0 = timed ? Stopwatch.GetTimestamp() : 0;
            long hp = data.iHP;
            int victim = data.iVictim, att = data.iAttack;
            _nibble[data.iType & 0xF]++;
            if (hp <= 0) { _skipNonPos++; return; }
            if (victim == att) { _skipSelf++; return; }
            int e = IsEnemy(victim);
            if (e <= 0) { if (e < 0) _skipNoObj++; else _skipNotEnemy++; return; }
            if (_on)
            {
                Interlocked.Add(ref _total, hp);
                if (att == _heroId) _heroDmg += hp;
                else if (_other.TryGetValue(att, out long d)) _other[att] = d + hp;
                else if (_other.Count < OtherMax) _other[att] = hp;
            }
            if (probe)
                DamageProbe.Collect(att, data.iActNum, victim, data.iType, hp, data.iAbnormal, data.iBreakShield, data.iLuckyHitEff, data.iExInfo);
            if (timed) { _hookTicks += Stopwatch.GetTimestamp() - t0; _hookTimed++; }
        }
        catch { }
    }

    /// <summary>1 = enemy, 0 = not an enemy, -1 = no such object (not cached: the packet may precede the spawn).</summary>
    private static int IsEnemy(int id)
    {
        int ep = Plugin.LevelEpoch;
        if (ep != _epoch) { _epoch = ep; _enemy.Clear(); _other.Clear(); _srcLogged.Clear(); }
        if (_enemy.TryGetValue(id, out bool en)) return en ? 1 : 0;
        var o = global::NewPlayerManager.GetPlayer(id);
        if (o == null) return -1;
        en = EspTables.Classify((int)o.FightType) == EspCategory.Enemy;
        if (_enemy.Count >= VictimCacheMax) _enemy.Clear();
        _enemy[id] = en;
        return en ? 1 : 0;
    }

    /// <summary>Settlement detector, part 1: is the war report waiting? (the gate MainManager.RecWarReport tests).</summary>
    private static void RecWarReportPre(ref bool __state)
    {
        __state = false;
        try { __state = global::WarEndPanelManager.RecWarReport; } catch { }
    }

    /// <summary>Settlement detector, part 2: the report was waiting and this call consumed it -> the run is settled.
    /// A call that returned early (a cutscene is playing) leaves the flag set and is ignored.</summary>
    private static void RecWarReportPost(bool __state)
    {
        if (!__state) return;
        try
        {
            if (global::WarEndPanelManager.RecWarReport) return;
            _settled = true;
            _settleEpoch = Plugin.LevelEpoch;
            Interlocked.Increment(ref _settleReq);
            Plugin.Heartbeat("DPS_RUN", $"settle max={RunMax} ({Cn(RunMax)}) total={Volatile.Read(ref _total)} packets={_hits} " +
                $"scene={Plugin.FrameScene()} epoch={_settleEpoch} (cleared at the next scene change)");
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("DPS_ERR", "settle " + e.GetType().Name + ": " + e.Message, 5.0); }
    }

    // ------------------------------------------------------------------ main-thread tick

    /// <summary>Once per frame from Plugin.Drive (after GameReady; main thread): the gate, the hero id, the post-settlement
    /// reset, the DPS_SRC probe and the compute thread's start.</summary>
    public static void Tick()
    {
        try
        {
            if (Interlocked.Exchange(ref _started, 1) == 0) StartThread();

            // counting follows the feature switch only - hiding the HUD must not make the run max miss a peak
            bool on = Settings.Enabled.Value && Settings.StatusHudDps.Value;
            _active = on && _patched;
            // The run total uses the raw accumulator even with the DPS row hidden.
            _on = _patched && Plugin.InLevel && (on ||
                (Settings.Enabled.Value && Settings.StatusHud.Value && Settings.StatusHudTotalDamage.Value));
            float w = Settings.DpsWindow.Value;
            _window = float.IsNaN(w) ? 2f : Math.Clamp(w, 1f, 10f);
            string gate = !_patched ? "unbound" : on ? "on" : "off";
            if (gate != _gateLogged)
            {
                _gateLogged = gate;
                Plugin.Heartbeat("DPS_METER", gate + " window=" + _window.ToString("F0", CultureInfo.InvariantCulture) + "s settleHook=" + (_settlePatched ? 1 : 0));
            }

            // the run ends at the settlement; clear the max once the war scene is left (the settlement screen keeps it)
            if (_settled && Plugin.LevelEpoch != _settleEpoch)
            {
                _settled = false;
                Interlocked.Increment(ref _resetReq);
                Plugin.Heartbeat("DPS_RUN", "reset reason=after-settle scene=" + Plugin.FrameScene() + " epoch=" + Plugin.LevelEpoch);
            }

            if (!_on) return;
            long now = Environment.TickCount64;
            if (now >= _nextHero)
            {
                _nextHero = now + 500;
                try { _heroId = global::HeroCtrlMgr.HeroID; } catch { }
                SrcProbe();
            }
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("DPS_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
    }

    /// <summary>DPS_SRC (log only): who, besides the hero, dealt damage to enemies this level - the evidence for
    /// summons / pets / DoT attribution ([OPEN] 2). One line per attacker per level, at most one per call, session cap.</summary>
    private static void SrcProbe()
    {
        if (_srcLines >= SrcMax || _other.Count == 0) return;
        foreach (var kv in _other)
        {
            if (_srcLogged.Contains(kv.Key)) continue;
            _srcLogged.Add(kv.Key);
            _srcLines++;
            string sid = "-", ft = "-", cat = "gone";
            try
            {
                var o = global::NewPlayerManager.GetPlayer(kv.Key);
                if (o != null)
                {
                    int f = (int)o.FightType;
                    sid = o.SID.ToString(CultureInfo.InvariantCulture);
                    ft = f.ToString(CultureInfo.InvariantCulture);
                    cat = EspTables.Classify(f).ToString();
                }
            }
            catch { }
            long total = Volatile.Read(ref _total);
            Plugin.Heartbeat("DPS_SRC", $"attacker={kv.Key} sid={sid} fightType={ft} cat={cat} dmg={kv.Value} heroId={_heroId} " +
                $"heroDmg={_heroDmg} total={total} n={_srcLines}/{SrcMax}");
            return;
        }
    }

    // ------------------------------------------------------------------ compute thread

    private static void StartThread()
    {
        try
        {
            _thread = new Thread(ComputeLoop) { IsBackground = true, Name = "GRAssist-Dps", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
        catch (Exception e) { Plugin.Heartbeat("DPS_ERR", "thread " + e.GetType().Name + ": " + e.Message); }
    }

    private static void ComputeLoop()
    {
        Restore();   // the file read happens here, not on the game thread
        long freq = Stopwatch.Frequency;
        int settleSeen = Volatile.Read(ref _settleReq), resetSeen = Volatile.Read(ref _resetReq);
        int n = 0, summaries = 0;
        bool settled = false;   // the saved state: the run is settled, its max only kept for the settlement screen
        long saved = Volatile.Read(ref _max), lastSave = 0, nextSummary = 0, summaryTotal = Volatile.Read(ref _total);
        long workTicks = 0, workMax = 0, works = 0;
        Plugin.Heartbeat("DPS_METER", $"thread started period={SampleMs}ms restoredMax={saved} ({Cn(saved)})");
        while (true)
        {
            try
            {
                Thread.Sleep(SampleMs);
                long now = Stopwatch.GetTimestamp();
                long nowMs = Environment.TickCount64;
                bool save = false;

                int s = Volatile.Read(ref _settleReq);
                if (s != settleSeen) { settleSeen = s; settled = true; save = true; }
                int r = Volatile.Read(ref _resetReq);
                if (r != resetSeen)
                {
                    resetSeen = r;
                    settled = false;
                    _count = 0;
                    Volatile.Write(ref _cur, 0);
                    Volatile.Write(ref _max, 0);
                    PublishHud(0, 0);
                    save = true;
                }

                long total = Volatile.Read(ref _total);
                _ts[_head] = now;
                _tot[_head] = total;
                _head = (_head + 1) % Ring;
                if (_count < Ring) _count++;

                long cur = 0, max = Volatile.Read(ref _max);
                if (_active)
                {
                    cur = WindowDps(now, total, freq, _window);
                    if (cur > max) { max = cur; Volatile.Write(ref _max, max); }
                    Volatile.Write(ref _cur, cur);
                    if (++n % PublishEvery == 0) PublishHud(cur, max);
                    long work = Stopwatch.GetTimestamp() - now;
                    workTicks += work; works++;
                    if (work > workMax) workMax = work;
                }

                if (save || (max != saved && nowMs - lastSave >= SaveMs))
                {
                    Save(max, settled);
                    saved = max;
                    lastSave = nowMs;
                }

                if (nowMs >= nextSummary)
                {
                    nextSummary = nowMs + SummaryMs;
                    if (total != summaryTotal && summaries < SummaryMax)
                    {
                        summaries++;
                        Summary(cur, max, total, total - summaryTotal, workTicks, workMax, works, freq, summaries);
                        workTicks = workMax = works = 0;
                    }
                    summaryTotal = total;
                }
            }
            catch (Exception e) { Plugin.HeartbeatThrottled("DPS_ERR", "compute " + e.GetType().Name + ": " + e.Message, 5.0); }
        }
    }

    /// <summary>Damage in the last <paramref name="window"/> seconds per second: total now minus the newest sample at or
    /// before now - window, over the real time between them. A ring younger than the window (start-up / just reset)
    /// uses its oldest sample over the FULL window, so the first seconds never read high.</summary>
    private static long WindowDps(long now, long total, long freq, float window)
    {
        long edge = now - (long)(window * freq);
        int idx = (_head - 1 + Ring) % Ring;
        long t0 = now, v0 = total;
        bool full = false;
        for (int i = 0; i < _count; i++)
        {
            t0 = _ts[idx];
            v0 = _tot[idx];
            if (t0 <= edge) { full = true; break; }
            idx = (idx - 1 + Ring) % Ring;
        }
        double dt = full ? (double)(now - t0) / freq : window;
        if (dt <= 0) return 0;
        long inc = total - v0;
        return inc <= 0 ? 0 : (long)(inc / dt);
    }

    private static void PublishHud(long cur, long max)
    {
        cur = DamageCaps.Display(cur);
        max = DamageCaps.Display(max);
        if (cur == _hudCur && max == _hudMax) return;
        _hudCur = cur;
        _hudMax = max;
        _hudText = "DPS " + Cn(cur) + " · 最高 " + Cn(max);
        _hudTextEn = "DPS " + UiLanguage.EnglishNumber(cur) + " · Peak " + UiLanguage.EnglishNumber(max);
    }

    private static void Summary(long cur, long max, long total, long inc, long workTicks, long workMax, long works, long freq, int k)
    {
        double hookNs = _hookTimed > 0 ? _hookTicks * 1e9 / freq / _hookTimed : 0;
        double workUs = works > 0 ? workTicks * 1e6 / freq / works : 0;
        var sb = new StringBuilder(64);
        for (int i = 0; i < 16; i++)
        {
            long c = _nibble[i];
            if (c == 0) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(i).Append(':').Append(c);
        }
        Plugin.Heartbeat("DPS", $"cur={cur} ({Cn(cur)}) max={max} ({Cn(max)}) total={total} last15s={inc} packets={_hits} " +
            $"heroDmg={_heroDmg} skip[nonpos={_skipNonPos} self={_skipSelf} notEnemy={_skipNotEnemy} noObj={_skipNoObj}] " +
            $"type&F[{sb}] window={_window.ToString("F0", CultureInfo.InvariantCulture)}s " +
            $"hookNs={hookNs.ToString("F0", CultureInfo.InvariantCulture)} computeUs={workUs.ToString("F1", CultureInfo.InvariantCulture)}" +
            $"(max {(workMax * 1e6 / freq).ToString("F1", CultureInfo.InvariantCulture)}) n={k}/{SummaryMax}");
    }

    // ------------------------------------------------------------------ persistence (dps-run.txt)

    /// <summary>Load the run max of an unsettled run (保存退出 / restart). Called once before the compute thread starts.</summary>
    private static void Restore()
    {
        try
        {
            string p = SavePath;
            if (!File.Exists(p)) return;
            long max = 0;
            bool settled = false;
            foreach (var line in File.ReadAllLines(p))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                if (k == "max") long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out max);
                else if (k == "settled") settled = v == "1";
            }
            if (settled || max <= 0) max = 0;
            Volatile.Write(ref _max, max);
            PublishHud(0, max);
            Plugin.Heartbeat("DPS_RUN", $"restore max={max} ({Cn(max)}) settled={(settled ? 1 : 0)} file={p}");
        }
        catch (Exception e) { Plugin.Heartbeat("DPS_ERR", "restore " + e.GetType().Name + ": " + e.Message); }
    }

    /// <summary>Write the run max (compute thread). <paramref name="settled"/> = the run ended and the max is only kept for
    /// the settlement screen - the next start begins at 0.</summary>
    private static void Save(long max, bool settled)
    {
        try
        {
            string p = SavePath, tmp = p + ".tmp";
            File.WriteAllText(tmp, "max=" + max.ToString(CultureInfo.InvariantCulture) + "\nsettled=" + (settled ? "1" : "0") +
                "\nupdated=" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + "\n");
            File.Move(tmp, p, true);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("DPS_ERR", "save " + e.GetType().Name + ": " + e.Message, 30.0); }
    }

    // ------------------------------------------------------------------ Chinese count units

    private static readonly string[] UnitName = { "万", "亿", "兆", "京" };
    private static readonly double[] UnitValue = { 1e4, 1e8, 1e12, 1e16 };

    /// <summary>
    /// 中文计数单位: below 1 万 the plain integer; otherwise the largest unit (万 1e4, 亿 1e8, 兆 1e12, 京 1e16) with three
    /// significant digits and no trailing zeros - 5,000,000 → 500万, 1,600,000,000 → 16亿, 1e12 → 1兆, 123,456,789 → 1.23亿.
    /// A value that rounds up to 10000 of a unit moves to the next one (99,995,000 → 1亿, not 10000万).
    /// </summary>
    internal static string Cn(long v)
    {
        if (v < 0) return "-" + Cn(v == long.MinValue ? long.MaxValue : -v);
        if (v < 10000) return v.ToString(CultureInfo.InvariantCulture);
        int u = UnitValue.Length - 1;
        while (u > 0 && v < UnitValue[u]) u--;
        while (true)
        {
            double x = v / UnitValue[u];
            string fmt = x < 10 ? "0.##" : x < 100 ? "0.#" : "0";
            string s = x.ToString(fmt, CultureInfo.InvariantCulture);
            if (u < UnitValue.Length - 1 && double.Parse(s, CultureInfo.InvariantCulture) >= 10000) { u++; continue; }
            return s + UnitName[u];
        }
    }
}

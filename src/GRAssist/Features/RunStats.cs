using System;
using System.Globalization;
using System.Text;
using System.Threading;

namespace GRAssist;

/// <summary>
/// v0.44.0 — 状态栏 总伤害 + 回收增益层数 (user: 「给模组右上角HUD添加：当前总伤害，计数单位与DPS一致（总伤害数据能从长按C键的游戏统计
/// 面板里获取到），当前金爵（觉醒）回收层数」). Evidence: docs/evidence/hud-total-damage-recycle-evidence.md. No hook, no game
/// field is written.
///
/// <list type="bullet">
/// <item><description>总伤害 = the number of the hold-C team panel: <c>TeamWarData.GetTeamerDmg(hero)</c>. The game fills it only
/// when it asks for it (<c>WarTeamerInfoManager.OpenTeamerInfo</c> → <c>s2cnetwar.C2GSTeamDamage()</c> → the reply
/// <c>GS2CTeamDamage</c> → <c>TeamWarData.AddTeamerDMG</c>, which REPLACES the stored run total, evidence T1-T5), so while
/// the line is on we send the same request once per <see cref="PollMs"/> in a level. Between two replies the DPS meter's
/// own counter (<see cref="DpsMeter.RawTotal"/>) fills the gap, so the line moves with the damage; the shown value never
/// goes down inside a run and re-anchors on every reply.</description></item>
/// <item><description>回收增益 = <c>StateObject.Count</c> of the hero's state SID 1858 or (v0.44.2) 1862 - statedata has two
/// 「回收增益」 rows: 1858 weapon +2%·n, skill +10%·n, cooldown −0.5%·n (−90% from n = 181); 1862 weapon +2%·n, skill
/// +20%·n, cooldown −1%·n (−90% from n = 91). Read with <c>StateManager.GetStateObjectBySID</c>, which returns
/// <c>StateManager.defaultObject</c> - not null - when the hero has no such state (T8). 0 when absent; while absent a
/// bounded RECYCLE_PROBE lists the hero's states and looks for either SID on any object.</description></item>
/// </list>
/// Main thread: <see cref="Tick"/> (4 Hz work). Render thread: <see cref="DamageText"/> / <see cref="RecycleText"/>, one
/// string reference each.
/// </summary>
internal static class RunStats
{
    // statedata 1858 and 1862 are both 「回收增益」 (T7, v0.44.2 R1): 1858 skill +10%·n, cd -0.5%·n (cap at 181);
    // 1862 skill +20%·n, cd -1%·n (cap at 91). Weapon +2%·n in both. v0.44.0 read 1858 only and the hero had neither.
    private static readonly int[] RecycleStateSids = { 1858, 1862 };
    private const long ProbeMs = 5000;          // RECYCLE_PROBE while no 回收增益 state is found
    private const int ProbeMax = 6;             // per level (Plugin.LevelEpoch)
    private const int ProbeTotalMax = 120;      // per session
    private const int ProbeListMax = 48;
    private const long PollMs = 1000;           // C2GSTeamDamage at most this often
    private const long ReadMs = 250;            // TeamWarData / state reads + text refresh
    private const long SummaryMs = 30000;       // the TOTAL_DMG summary line while the value moves
    private const int SummaryMax = 200;         // TOTAL_DMG summary lines per session
    private const int LayerLinesMax = 200;      // RECYCLE_LAYERS lines per session

    private static long _nextRead, _nextPoll, _nextSummary;
    private static string _gateLogged;
    private static int _hero;
    private static int _level = -1;
    private static long _lastDisplay = -1;
    private static long _polls, _pollErr, _replies;
    private static int _summaries, _layerLines;

    // total-damage interpolation (main thread)
    private static double _server = -1;         // the last TeamWarData value read
    private static long _rawAnchor;             // DpsMeter.RawTotal when _server last changed
    private static long _shown;
    private static string _source = "-";        // "hero" | "all" (solo fallback) | "-"

    private static int _layers = -1, _layerSid = -1;
    private static int _owner;                  // v0.44.2: the object the probe found the state on (0 = none)
    private static long _nextProbe;
    private static int _probes, _probesTotal, _probeEpoch = -1;

    private static volatile string _damageText = "总伤害 0";
    private static volatile string _recycleText = "回收增益 0层";
    private static volatile string _damageTextEn = "Total damage 0";
    private static volatile string _recycleTextEn = "Recycle stacks 0";
    private static long _damage;                // published (Volatile) for the ASCII fallback
    private static int _layersPub;

    public static string DamageText => UiLanguage.English ? _damageTextEn : _damageText;
    public static string RecycleText => UiLanguage.English ? _recycleTextEn : _recycleText;
    public static long Damage => Volatile.Read(ref _damage);
    public static int Layers => Volatile.Read(ref _layersPub);

    /// <summary>Once per frame from Plugin.Drive (after GameReady; main thread).</summary>
    public static void Tick()
    {
        try
        {
            bool show = Settings.Enabled.Value && Settings.StatusHud.Value && Plugin.InLevel;
            bool dmgOn = show && Settings.StatusHudTotalDamage.Value;
            bool recOn = show && Settings.StatusHudRecycle.Value;
            string gate = dmgOn ? (recOn ? "dmg/recycle" : "dmg/-") : (recOn ? "-/recycle" : "-/-");
            if (gate != _gateLogged)
            {
                _gateLogged = gate;
                _nextRead = 0;
                Plugin.Heartbeat("TOTAL_DMG", "gate " + gate + " poll=" + PollMs + "ms read=" + ReadMs + "ms");
            }
            if (!dmgOn && !recOn)
            {
                if (_hero != 0) Reset(0);
                return;
            }
            if (_level != Plugin.LevelEpoch)
            {
                _level = Plugin.LevelEpoch;
                _owner = 0;
                _nextProbe = _nextRead = 0;
                _probes = 0;
            }

            long now = Environment.TickCount64;
            if (now < _nextRead) return;
            _nextRead = now + ReadMs;

            int hero = HeroId();
            if (hero <= 0) { if (_hero != 0) Reset(0); return; }
            if (hero != _hero) Reset(hero);

            if (dmgOn)
            {
                if (now >= _nextPoll) { _nextPoll = now + PollMs; Poll(); }
                ReadDamage(now);
            }
            if (recOn) ReadLayers(now);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("TOTAL_DMG_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
    }

    private static void Reset(int hero)
    {
        _hero = hero;
        _server = _lastDisplay = -1;
        _rawAnchor = DpsMeter.RawTotal;
        _shown = 0;
        _layers = _layerSid = -1;
        _owner = 0;
        _nextProbe = 0;
        Volatile.Write(ref _damage, 0);
        Volatile.Write(ref _layersPub, 0);
        _damageText = "总伤害 0";
        _damageTextEn = "Total damage 0";
        _recycleText = "回收增益 0层";
        _recycleTextEn = "Recycle stacks 0";
    }

    /// <summary>The hold-C request (s2cnetwar.C2GSTeamDamage, no arguments), inside HookGuard.BeginGameCall.</summary>
    private static void Poll()
    {
        HookGuard.BeginGameCall();
        try { global::s2cnetwar.C2GSTeamDamage(); _polls++; }
        catch (Exception e)
        {
            if (++_pollErr <= 5) Plugin.Heartbeat("TOTAL_DMG_ERR", "poll " + e.GetType().Name + ": " + e.Message + " n=" + _pollErr);
        }
        finally { HookGuard.EndGameCall(); }
    }

    private static void ReadDamage(long now)
    {
        double hero = global::TeamWarData.GetTeamerDmg(_hero);
        double v = hero;
        string src = "hero";
        if (v <= 0)
        {
            // [OPEN] T6: the reply's iHero is assumed to be the hero's ObjectID; solo falls back to the panel's own sum
            double all = global::TeamWarData.GetAllDmg();
            if (all > 0 && !global::TeamWarData.HasTeammate()) { v = all; src = "all"; }
            else src = "-";
        }
        if (double.IsNaN(v) || v < 0) v = 0;
        long raw = DpsMeter.RawTotal;

        if (v != _server)
        {
            if (_server >= 0 && v < _server) _shown = 0;   // the stored total went down: a new run
            _replies++;   // a changed value = a reply arrived (an unchanged reply is not counted)
            if (_server <= 0 && v > 0)
                Plugin.Heartbeat("TOTAL_DMG", $"first value={v:F0} ({DpsMeter.Cn((long)v)}) src={src} hero={_hero} polls={_polls} scene={Plugin.FrameScene()}");
            _server = v;
            _rawAnchor = raw;
        }
        _source = src;

        long delta = raw - _rawAnchor;
        if (delta < 0) { delta = 0; _rawAnchor = raw; }
        long shown = DamageCaps.AddForHud(v, delta);
        if (shown < _shown) shown = _shown;   // never backwards inside a run (a reply may lag the meter)
        _shown = shown;
        Volatile.Write(ref _damage, shown);
        long display = DamageCaps.Display(shown);
        if (_lastDisplay != display)
        {
            _lastDisplay = display;
            _damageText = "总伤害 " + DpsMeter.Cn(display);
            _damageTextEn = "Total damage " + UiLanguage.EnglishNumber(display);
        }

        if (now >= _nextSummary)
        {
            _nextSummary = now + SummaryMs;
            if (_summaries < SummaryMax && _server > 0)
            {
                _summaries++;
                Plugin.Heartbeat("TOTAL_DMG", $"server={_server:F0} src={_source} shown={shown} ({DpsMeter.Cn(shown)}) " +
                    $"meterDelta={delta} hero={_hero} polls={_polls} replies={_replies} pollErr={_pollErr} n={_summaries}/{SummaryMax}");
            }
        }
    }

    /// <summary>v0.44.2: the first of <see cref="RecycleStateSids"/> the object carries (its StateObject), else null.
    /// GetStateObjectBySID returns StateManager.defaultObject - not null - for "none" (T8), hence the SID test.</summary>
    private static global::StateObject FindRecycle(int objectId, out int sid)
    {
        foreach (int s in RecycleStateSids)
        {
            var so = global::StateManager.GetStateObjectBySID(objectId, s);
            if (so != null && so.SID == s) { sid = s; return so; }
        }
        sid = 0;
        return null;
    }

    private static void ReadLayers(long now)
    {
        int n = 0, max = 0, view = 0, inst = 0, sid = 0, owner = _hero;
        var so = FindRecycle(_hero, out sid);
        // v0.44.2: not on the hero - in a solo run, the object the probe found it on (if any)
        if (so == null && _owner != 0 && _owner != _hero && !global::TeamWarData.HasTeammate())
        {
            so = FindRecycle(_owner, out sid);
            owner = _owner;
        }
        if (so != null)
        {
            n = so.Count;
            max = so.MaxCount;
            view = so.ViewCount;
        }
        else if (now >= _nextProbe && _probesTotal < ProbeTotalMax)
        {
            if (Plugin.LevelEpoch != _probeEpoch) { _probeEpoch = Plugin.LevelEpoch; _probes = 0; }
            if (_probes < ProbeMax)
            {
                _nextProbe = now + ProbeMs;
                Probe();
            }
        }
        if (n < 0) n = 0;
        if (n != _layers || sid != _layerSid)
        {
            if (_layerLines < LayerLinesMax)
            {
                _layerLines++;
                if (sid != 0) try { inst = global::StateManager.GetStateCntBySid(owner, sid); } catch { inst = -1; }
                double cdPer = sid == 1862 ? 1.0 : 0.5;
                int skillPer = sid == 1862 ? 20 : 10;
                Plugin.Heartbeat("RECYCLE_LAYERS", $"layers={n} (was {_layers}) sid={sid} max={max} view={view} instances={inst} " +
                    $"stateId={(so != null ? so.StateID : 0)} owner={owner} hero={_hero} " +
                    $"weapon=+{n * 2}% skill=+{n * skillPer}% cd=-{Math.Min(n * cdPer, 90).ToString("0.#", CultureInfo.InvariantCulture)}% " +
                    $"scene={Plugin.FrameScene()} n={_layerLines}/{LayerLinesMax}");
            }
            _layers = n;
            _layerSid = sid;
            Volatile.Write(ref _layersPub, n);
            _recycleText = "回收增益 " + n.ToString(CultureInfo.InvariantCulture) + "层";
            _recycleTextEn = "Recycle stacks " + n.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// v0.44.2 probe (log only, bounded): the hero has neither 回收增益 state. Lists the hero's states (sid:count, at most
    /// <see cref="ProbeListMax"/>) and searches every object's state cache (StateManager.StateCacheDict) for 1858 / 1862;
    /// a hit is remembered as <see cref="_owner"/>. One RECYCLE_PROBE line per call, <see cref="ProbeMax"/> per session.
    /// </summary>
    private static void Probe()
    {
        _probes++;
        _probesTotal++;
        var sb = new StringBuilder(256);
        int states = 0, caches = 0, hitObj = 0, hitSid = 0, hitCount = 0;
        try
        {
            var cache = global::StateManager.GetStateCache(_hero);
            var dict = cache?.StateDict;
            if (dict != null)
                foreach (var kv in dict)
                {
                    var o = kv.Value;
                    if (o == null) continue;
                    states++;
                    if (states > ProbeListMax) continue;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(o.SID).Append(':').Append(o.Count);
                }
        }
        catch (Exception e) { sb.Append(" heroErr=").Append(e.GetType().Name); }
        try
        {
            var all = global::StateManager.StateCacheDict;
            if (all != null)
                foreach (var kv in all)
                {
                    caches++;
                    if (hitObj != 0 || kv.Key == _hero) continue;
                    var so = FindRecycle(kv.Key, out int s);
                    if (so == null) continue;
                    hitObj = kv.Key; hitSid = s; hitCount = so.Count;
                }
        }
        catch (Exception e) { sb.Append(" scanErr=").Append(e.GetType().Name); }
        if (hitObj != 0) _owner = hitObj;
        Plugin.Heartbeat("RECYCLE_PROBE", $"hero={_hero} heroStates={states} [{sb}] caches={caches} " +
            $"found={(hitObj != 0 ? hitObj + " sid=" + hitSid + " count=" + hitCount : "none")} " +
            $"scene={Plugin.FrameScene()} n={_probes}/{ProbeMax} total={_probesTotal}/{ProbeTotalMax}");
    }

    private static int HeroId()
    {
        try { return global::HeroCtrlMgr.GetHeroID(); } catch { return 0; }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using static GRAssist.UiLanguage;

namespace GRAssist;

/// <summary>
/// v0.46.0 — 伤害分析 (user: 「能否加个伤害探针，用于探测伤害来源、构成、乘区，我想知道多弹道散弹枪、高射速冲锋枪、发射器类武器谁能
/// 做到更高的总伤害量」). Evidence: docs/evidence/damage-probe-evidence.md. Read-only: no hook of its own (DpsMeter's prefix on
/// <c>s2cnetwar.GS2CWStatusHP</c> hands every hit on an enemy to <see cref="Collect"/>), no game write, nothing sent.
///
/// Three parts on three threads:
/// <list type="bullet">
/// <item><description>COLLECT (game main thread, inside the packet prefix): decode the packet (evidence F4-F7: hit part,
/// element, merged hit count N, special-damage kind, lucky multiplier), find its source and add it to that source's
/// counters. The source of an (attacker, action number) pair is <c>SkillManager.QuerySkill</c> (evidence S1, a pure
/// dictionary lookup) once per action, cached per level. Weapon names are looked up later in <see cref="Tick"/>.</description></item>
/// <item><description>SNAPSHOT (game main thread, <see cref="Tick"/>, 2 Hz while hits come in): copy the counters into an
/// immutable <see cref="Snap"/>; read the current weapon's and the hero's raw panel stats once a second.</description></item>
/// <item><description>FORMAT (own background thread <c>GRAssist-DmgProbe</c>, below normal priority): the panel table
/// (<see cref="CurrentView"/>), <c>damage-probe.txt</c> (at most every 2 s), the <c>DMG_PROBE</c> summary
/// (every 30 s while damage flows, session cap) and, at every restart of the measurement, the finished report appended to
/// <c>damage-probe-history.txt</c>.</description></item>
/// </list>
/// </summary>
internal static class DamageProbe
{
    private const int MaxSrc = 48;               // distinct sources per measurement (the rest only count in the total)
    private const int ActCacheMax = 8192;        // (attacker, action number) -> source; cleared per level anyway
    private const int TopMax = 256;              // distinct single-hit values tracked per source (cap detection)
    private const long SnapMs = 500;             // snapshot period while hits come in
    private const long PanelMs = 1000;           // weapon / hero panel read period
    private const long FileMs = 2000;            // damage-probe.txt at most this often
    private const long LogMs = 30000;            // DMG_PROBE summary period while damage flows
    private const int LogMax = 1200;             // DMG_PROBE lines per session (v0.47.0: 400 -> 1200, a summary is ~22 lines)
    private const int LogSources = 6;            // sources per summary
    private const int NameTries = 3;             // weapon-name lookups per source before the provisional name stays

    // Source kinds (evidence §3 attribution rules).
    private const int KWeapon = 0, KWeaponSkill = 1, KSkill = 2, KExtra = 3, KSummon = 4, KGuess = 5, KUnknown = 6;
    private static readonly string[] KindTag = { "weapon", "wskill", "skill", "extra", "summon", "guess", "unknown" };

    // Evidence F7: (iExInfo & 0xFF0) >> 4 -> the game's key (…_DAMAGE). 0 = none.
    private static readonly string[] ExtraKey =
    {
        "", "FLOWER", "SWORD_DOUBLE", "SWORD_TREBLE", "BOX_DOUBLE", "BOX_TREBLE", "QINGLUAN_PUSH", "THUNDERSTEP_CONDUCT",
        "KILL", "FIREFALL_MULTI", "INK", "SIGN", "WATER_BUBBLE", "MAGIC_WAND", "DOUBLE_SHOOT_SETTLE", "YDMW_MINOR",
        "ZF_PASSIVE", "GARDENER_THROW", "S6_DICE", "S6_BLOOM_DICE", "LC_PASSIVE_BLEED", "JL_CONTINUE", "COMMON_SEASON",
        "LASER_TURRET", "TORNADO_SPRINT", "MUSIC_BOOM",
    };

    // Evidence F5: 0 普通, 1 火 (bit 10), 2 雷 (bit 8), 3 腐蚀 (bit 9), 4 真实 (bit 12); priority fire > true > corrosion > thunder.
    private static readonly string[] ElemZh = { "普", "火", "雷", "蚀", "真" };
    private static readonly string[] ElemEn = { "Normal ", "Fire ", "Lightning ", "Corrosion ", "True " };
    private static string[] ElemShort => English ? ElemEn : ElemZh;

    /// <summary>One source's counters. Hits = merged hit count N summed (evidence F4); a single hit = iHP / N.</summary>
    private struct Acc
    {
        public int Kind, Id, Sub;
        public long Dmg, Packets, Hits, FirstMs, LastMs;
        public long MaxHit, AtMax;                       // the highest single hit and how many hits had exactly it
        public long WeakHits, HardHits;
        public long L0, L1, L2, L3;                      // v0.46.1: iLuckyHitEff 0-9 / 10-19 / 20-29 / 30+ (a code, evidence R7)
        public long WeakSum, WeakN, NormSum, NormN;      // damage / hits of NON-lucky weak / normal hits (weak-spot ratio)
        public long E0, E1, E2, E3, E4;                  // damage per element
        public long AbnHits, ShieldHits;
    }

    /// <summary>v0.46.0 (user: 「另外还要探一下每个被攻击怪物的血量（有时候单发武器伤害会比怪血量高，造成计入的伤害比怪物多，这是刷总伤害的
    /// 关键）」): one enemy that took a hit - its HP pool (HP + Armor + Shield, evidence V1) and the damage counted on it.</summary>
    private sealed class Victim
    {
        public int Id, Sid, Cat;                          // Cat: 0 普通, 1 精英, 2 首领 (evidence V2)
        public IntPtr Ptr;                                // the object, so a reused ObjectID is not mistaken for this one
        public global::PlayerProp Prop;
        public long MaxPool, FirstPool, LastPool, LastHit, Dealt, Packets, Hits, MaxHit, OverHits, OverSum, LastMs;
        public bool FromFull;                             // first seen at (or one hit below) full pool: the ratio is complete
        // v0.46.1 — 死前剩余: the latest distinct pool reading while alive and the damage counted since it appeared. The
        // reading is taken before the hit lands (evidence R2), so at death PoolSeen - SinceSeen is HP that went away
        // without a damage packet (斩杀-type effects). A death-time reading never updates it (an execution may zero it).
        public long PoolSeen = -1, SinceSeen;
        // v0.47.0 — 按血层: the layer maxima at the first reading and the counted damage split over the layers that
        // were there when each hit arrived (shield, then armor, then HP; evidence V4)
        public long HpMax, ArMax, ShMax, HpDealt, ArDealt, ShDealt;
        // v0.47.1 — the monster's own relics (祸福相依: 灵猫九命 / 救命稻草 / 三重轮回 …, evidence B15), read at its first hit
        public RelicAgg Relics;
    }

    /// <summary>v0.47.1: the hits on (and full kills of) monsters carrying one combination of monster relics.</summary>
    private sealed class RelicAgg
    {
        public string Key;                                // sorted relic ids, "" = none
        public int[] Ids;
        public long Hits, Dmg, Max, Capped, Kills, FullPool, FullDealt;
        public readonly Dictionary<long, int> Top = new(32);
    }

    private struct RelicRow
    {
        public bool HasRelics;
        public string Names;
        public long Hits, Dmg, Max, Capped, Kills, FullPool, FullDealt, Top1, Top1Cnt;
    }

    /// <summary>v0.47.0 (user: 「研究怎么刷总伤害、单次最高伤害」): one of the biggest single hits, with everything the packet and
    /// the victim said about it.</summary>
    private struct BigHit
    {
        public long Per, Hp, Ms, Pool;
        public int N, Att, Act, Src, Type, Elem, Part, Lucky, Ex, Abn, Shield, VSid, VCat, Layer;
        public RelicAgg Relics;                           // v0.47.1: the victim's monster relics (null = untracked)
    }

    /// <summary>Kills of one monster SID (or all of them): counted damage against the HP pool it had.</summary>
    private struct KillAgg
    {
        public int Sid, Cat;
        public long Kills, Full, FullPool, FullDealt, OneShot, OverHits, OverSum, Gone;
        public long FullOver, FullResidual, ResidualKills;   // v0.46.1: over the full-pool kills: overkill, HP left at death
        public long FullHpMax, FullArMax, FullShMax, FullHpDealt, FullArDealt, FullShDealt;   // v0.47.0: per layer
        public double MaxRatio;
    }

    private struct Panel
    {
        public bool Ok;
        public int WeaponSid, Crazy, Lucky, Traj, AttSpeed, Debuff, Elem, Level, Grade;
        public float Att;
        public string WeaponName;
    }

    /// <summary>An immutable copy of the counters (main thread builds it, the format thread reads it).</summary>
    private sealed class Snap
    {
        public bool IsEnglish;
        public bool Final;
        public string Reason;
        public long StartMs, NowMs;
        public int ActiveSec;
        public Acc All;
        public long AllTop1, AllTop1Cnt;
        public Acc[] Rows;
        public string[] Names;
        public long[] Top1, Top1Cnt, Top2, Top2Cnt;
        public long Resolved, Unresolved, QueryErr, Dropped;
        public long[] TypeBits, Part, Extra;
        public KeyValuePair<int, long>[] Lucky;
        public Panel Panel;
        public KillAgg KillAll;
        public KillAgg[] Kills;
        public long FirstFull, FirstBelow, Live;
        public bool TargetOk;
        public int TargetSid, TargetCat;
        public long TargetPool, TargetMax, TargetDealt;
        public BigHit[] Big;                              // v0.47.0: biggest single hits, largest first
        public string[] BigNames;
        public KeyValuePair<long, long>[] Caps;           // v0.47.0: (cap value, element, layer) key -> hits
        public KeyValuePair<int, long[]>[] LuckyStat;     // v0.47.0: lucky code * 2 + weak -> {hits, capped, sum, n}
        public long[] LayerHits;                          // v0.47.0: hits by the layer they landed on (0 HP 1 armor 2 shield 3 ?)
        public string[] BigRelics;                        // v0.47.1: the monster relics of each big hit's victim
        public RelicRow[] RelicRows;                      // v0.47.1: by monster-relic combination, most damage first
        public string Scene, Build;                       // v0.48.0: the scene and the build one-liner (segment table)
    }

    /// <summary>What the panel draws (render thread): data lines above the table, then one string per cell.</summary>
    internal sealed class View
    {
        public bool IsEnglish;
        public string[] Head;
        public string[][] Rows;
        public string[][] Kills;     // per monster SID, KillCols cells each (empty = no kill yet)
    }

    public const int ViewCols = 10;   // 来源 占比 秒伤 实例/秒 平均单发 最高单发 最常见单发 弱点 幸运 元素
    public const int KillCols = 9;    // 怪物 击杀 满血起算 平均血量 平均计入 计入÷血量 一击击杀 超出剩余血量 死前剩余

    // ---- main thread only
    private static bool _on;
    private static string _gateLogged;
    private static int _guessFrame = -1;
    private static int _heroId, _curSid, _epoch = -1;
    private static readonly Acc[] _acc = new Acc[MaxSrc];
    private static readonly Dictionary<long, int>[] _top = new Dictionary<long, int>[MaxSrc];
    private static readonly string[] _names = new string[MaxSrc];
    private static readonly int[] _nameTries = new int[MaxSrc];
    private static int _n, _namesPending;
    private static Acc _all;
    private static readonly Dictionary<long, int> _topAll = new(TopMax);
    private static readonly List<long> _sweep = new(TopMax);
    private static readonly Dictionary<(int, int, int), int> _index = new();
    private static readonly Dictionary<long, int> _act = new(1024);     // (attacker << 32 | actnum) -> source, -1 = not found
    private static readonly Dictionary<int, int> _summon = new();       // non-hero attacker -> source (this level)
    private static readonly int[] _extraIdx = new int[256];   // (iExInfo & 0xFF0) >> 4 is 0..255
    private static int _guessSid = int.MinValue, _guessIdx = -1;
    private static readonly long[] _typeBits = new long[32];
    private static readonly long[] _part = new long[16];
    private static readonly long[] _extra = new long[256];
    private static readonly Dictionary<int, long> _lucky = new();
    private static long _resolved, _unresolved, _queryErr, _dropped;
    private static long _startMs, _lastSec;
    private static int _activeSec;
    private static long _version, _snapVersion, _nextSnap, _nextPanel, _nextHero;
    private static bool _snapEnglish;
    private static Panel _panel;
    private const int VictimMax = 512, KillSidMax = 64;
    private const long SweepMs = 250;            // kill / despawn check of the tracked victims
    private static readonly Dictionary<int, Victim> _victims = new(128);
    private static readonly List<int> _gone = new(32);
    private static readonly KillAgg[] _kills = new KillAgg[KillSidMax];
    private static readonly Dictionary<int, int> _killIdx = new();
    private static int _killN;
    private static KillAgg _killAll;
    private static long _firstFull, _firstBelow, _nextSweep;
    private static Victim _target;               // the victim of the latest hit
    private static object _items, _skills;
    private static long _itemsNext, _skillsNext;
    private static readonly Dictionary<int, string> _weaponNames = new();
    private static readonly Dictionary<int, string> _skillNames = new();
    // v0.47.0
    private const int BigMax = 12, CapKeysMax = 512, LuckyKeysMax = 128;
    private const long CapStep = 2_500_000;      // the caps seen so far are multiples of 250万 (or one below), evidence R1/R11
    private static readonly BigHit[] _big = new BigHit[BigMax];
    private static int _bigN;
    private static readonly Dictionary<long, long> _caps = new(64);
    private static readonly Dictionary<int, long[]> _luckyStat = new(32);
    private static readonly long[] _layerHits = new long[4];
    private static int _lastLayer = 3;           // VictimHit -> Collect: the layer the current hit landed on
    private static long _lastPoolRead = -1;
    private static Victim _lastVictim;           // the victim VictimHit tracked for the current hit (null = untracked)
    private const int RelicKeysMax = 32;
    private static readonly Dictionary<string, RelicAgg> _byRelic = new();
    private static readonly List<int> _relicTmp = new(8);
    // v0.48.0 — 测量自动分段 (GUI/DamageProbeAutoSegment): a new measurement per level, at a boss's first hit and at its death
    private static bool _autoSeg;
    private static int _segBoss;                 // the boss whose fight the current segment is (0 = none)
    private static string _pendingRestart;       // set inside Sweep (a restart there would clear the dict it walks)
    private static string _segScene = "";        // the scene of the segment's first hit (a level restart already sees the next one)
    private const long BossMergeMs = 5000;       // v0.48.1: a boss within this of the segment's first hit joins that segment

    // ---- format thread -> render thread (v0.48.0: 刷伤状态栏)
    private static volatile string _hud1, _hud2;

    /// <summary>v0.48.0: the two 刷伤状态栏 lines (null = nothing measured). Any thread.</summary>
    internal static string HudFarm1 => _on ? _hud1 : null;
    internal static string HudFarm2 => _on ? _hud2 : null;

    // ---- main -> format thread
    private static Snap _snap;                                    // Volatile
    private static readonly ConcurrentQueue<Snap> _finals = new(); // finished measurements (restart / off)
    private static int _started;

    // ---- format thread -> render thread
    private static volatile View _view;

    /// <summary>The probe is counting (the packet prefix asks this; main thread).</summary>
    public static bool On => _on;

    /// <summary>The panel's table (null = nothing measured yet). Any thread.</summary>
    public static View CurrentView
    {
        get
        {
            var view = _view;
            return view?.IsEnglish == English ? view : null;
        }
    }

    private static string Dir => Path.GetDirectoryName(Plugin.HeartbeatPath) ?? ".";

    // ------------------------------------------------------------------ collect (main thread, inside DpsMeter's prefix)

    /// <summary>One damage packet whose victim is an enemy (DpsMeter already dropped iHP &lt;= 0 and self hits). Never
    /// throws into the game.</summary>
    internal static void Collect(int att, int act, int victim, int type, long hp, int abn, int shield, int lucky, int ex)
    {
        try
        {
            long now = Environment.TickCount64;
            int n = (ex >> 1) & 7;
            if (n == 0) n = 1;
            int extra = (ex & 0xFF0) >> 4;
            long per = hp / n;
            int part = type & 0xF;
            int elem = (type & 0x400) != 0 ? 1 : (type & 0x1000) != 0 ? 4 : (type & 0x200) != 0 ? 3 : (type & 0x100) != 0 ? 2 : 0;
            bool lk = lucky >= 10;   // v0.46.1: codes 10+ excluded from the weak-spot ratio (meaning [OPEN], evidence R7)

            // v0.48.0: the first hit on a boss (while no boss segment runs) starts a segment of its own, before it is counted.
            // v0.48.1: a segment younger than BossMergeMs becomes the boss segment instead (live 11-02: a boss 5 s after the
            // level change left a 1-second row of 1750万 in damage-probe-segments.txt)
            if (_autoSeg && _segBoss == 0 && _victims.Count < VictimMax && !_victims.ContainsKey(victim) && IsBoss(victim))
            {
                if (_all.Packets > 0)
                {
                    if (now - _startMs >= BossMergeMs) Restart("boss-start");
                    else Plugin.Heartbeat("DMG_PROBE", "boss-start merged ms=" + (now - _startMs).ToString(CultureInfo.InvariantCulture)
                        + " packets=" + _all.Packets.ToString(CultureInfo.InvariantCulture));
                }
                _segBoss = victim;
            }

            if (_all.Packets == 0) { _startMs = now; _segScene = Plugin.FrameScene(); }
            long sec = now / 1000;
            if (sec != _lastSec) { _lastSec = sec; _activeSec++; }

            Add(ref _all, now, hp, per, n, part, elem, lk, lucky, abn, shield);
            TopAdd(_topAll, per, n);
            int src = SourceOf(att, act, extra);
            if (src >= 0)
            {
                Add(ref _acc[src], now, hp, per, n, part, elem, lk, lucky, abn, shield);
                TopAdd(_top[src], per, n);
            }
            else _dropped++;
            _lastLayer = 3;
            _lastPoolRead = -1;
            _lastVictim = null;
            VictimHit(victim, hp, n, per, now);
            Shape(att, act, src, type, hp, per, n, elem, part, lucky, ex, abn, shield, now);

            uint t = (uint)type;
            while (t != 0)
            {
                _typeBits[BitOperations.TrailingZeroCount(t)]++;
                t &= t - 1;
            }
            _part[part]++;
            _extra[extra]++;
            if (_lucky.TryGetValue(lucky, out long lc)) _lucky[lucky] = lc + 1;
            else if (_lucky.Count < 64) _lucky[lucky] = 1;
            _version++;
        }
        catch { }
    }

    private static void Add(ref Acc a, long now, long hp, long per, int n, int part, int elem, bool lk, int lucky, int abn, int shield)
    {
        if (a.Packets == 0) a.FirstMs = now;
        a.LastMs = now;
        a.Dmg += hp;
        a.Packets++;
        a.Hits += n;
        if (per > a.MaxHit) { a.MaxHit = per; a.AtMax = n; }
        else if (per == a.MaxHit) a.AtMax += n;
        if (part == 1) a.WeakHits += n;
        else if (part == 8) a.HardHits += n;
        if (lucky < 10) a.L0 += n;
        else if (lucky < 20) a.L1 += n;
        else if (lucky < 30) a.L2 += n;
        else a.L3 += n;
        if (!lk)
        {
            if (part == 1) { a.WeakSum += hp; a.WeakN += n; }
            else if (part != 8) { a.NormSum += hp; a.NormN += n; }
        }
        switch (elem)
        {
            case 1: a.E1 += hp; break;
            case 2: a.E2 += hp; break;
            case 3: a.E3 += hp; break;
            case 4: a.E4 += hp; break;
            default: a.E0 += hp; break;
        }
        if (abn != 0) a.AbnHits += n;
        if (shield != 0) a.ShieldHits += n;
    }

    /// <summary>A cap-like single hit: a multiple of <see cref="CapStep"/> or one below it (7,499,999 / 30,000,000 /
    /// 350,000,000 …). A random hit lands on one about once in 2.5 million.</summary>
    private static bool CapLike(long per) => per >= CapStep && (per % CapStep == 0 || (per + 1) % CapStep == 0);

    /// <summary>v0.47.0: the shape of the damage - the biggest hits, which cap value goes with which element and HP layer,
    /// and per lucky code the average of the hits that are not capped (decodes iLuckyHitEff, evidence R7).</summary>
    private static void Shape(int att, int act, int src, int type, long hp, long per, int n, int elem, int part, int lucky,
                              int ex, int abn, int shield, long now)
    {
        int layer = _lastLayer;
        _layerHits[layer] += n;
        bool capped = CapLike(per);
        var ra = _lastVictim?.Relics;
        if (ra != null)
        {
            ra.Hits += n;
            ra.Dmg += hp;
            if (per > ra.Max) ra.Max = per;
            if (capped) ra.Capped += n;
            TopAdd(ra.Top, per, n);
        }
        if (capped)
        {
            long key = per * 64 + elem * 4 + layer;
            if (_caps.TryGetValue(key, out long c)) _caps[key] = c + n;
            else if (_caps.Count < CapKeysMax) _caps[key] = n;
        }
        int lkey = lucky * 2 + (part == 1 ? 1 : 0);
        if (!_luckyStat.TryGetValue(lkey, out var ls))
        {
            if (_luckyStat.Count >= LuckyKeysMax) ls = null;
            else _luckyStat[lkey] = ls = new long[4];
        }
        if (ls != null)
        {
            ls[0] += n;
            if (capped) ls[1] += n;
            else { ls[2] += hp; ls[3] += n; }
        }
        if (_bigN == BigMax && per <= _big[BigMax - 1].Per) return;
        var b = new BigHit
        {
            Per = per, Hp = hp, Ms = now, Pool = _lastPoolRead, N = n, Att = att, Act = act, Src = src, Type = type, Elem = elem,
            Part = part, Lucky = lucky, Ex = ex, Abn = abn, Shield = shield, Layer = layer, Relics = ra,
            VSid = _lastVictim != null ? _lastVictim.Sid : 0, VCat = _lastVictim != null ? _lastVictim.Cat : 0,
        };
        int i = _bigN < BigMax ? _bigN++ : BigMax - 1;
        while (i > 0 && _big[i - 1].Per < per) { _big[i] = _big[i - 1]; i--; }
        _big[i] = b;
    }

    /// <summary>Exact single-hit value -> hit count. When full, the values seen only once are dropped (a cap repeats, noise
    /// does not), so a cap that appears late still gets in.</summary>
    private static void TopAdd(Dictionary<long, int> d, long per, int n)
    {
        if (d.TryGetValue(per, out int c)) { d[per] = c + n; return; }
        if (d.Count >= TopMax)
        {
            _sweep.Clear();
            foreach (var kv in d) if (kv.Value <= 1) _sweep.Add(kv.Key);
            foreach (long k in _sweep) d.Remove(k);
            if (d.Count >= TopMax) return;
        }
        d[per] = n;
    }

    /// <summary>Evidence §3 attribution: special damage kind, then non-hero attacker, then the action's skill, then the
    /// weapon in hand (推定). -1 = the source table is full.</summary>
    private static int SourceOf(int att, int act, int extra)
    {
        if (extra != 0)
        {
            int e = _extraIdx[extra];
            if (e < 0) _extraIdx[extra] = e = Index(KExtra, extra, 0);
            return e;
        }
        if (att != _heroId && _heroId != 0)
        {
            if (_summon.TryGetValue(att, out int s)) return s;
            int sid = 0;
            try
            {
                var o = global::NewPlayerManager.GetPlayer(att);
                if (o != null) sid = o.SID;
            }
            catch { }
            s = Index(KSummon, sid, 0);
            if (_summon.Count >= ActCacheMax) _summon.Clear();
            _summon[att] = s;
            return s;
        }
        long key = ((long)att << 32) | (uint)act;
        if (!_act.TryGetValue(key, out int src))
        {
            src = Resolve(att, act);
            if (_act.Count >= ActCacheMax) _act.Clear();
            _act[key] = src;
        }
        if (src >= 0) return src;
        // This fallback is used only for an unresolved action. Do not attribute
        // a shot immediately after a weapon switch to the half-second-old snapshot.
        if (_guessFrame != UnityEngine.Time.frameCount)
        {
            _guessFrame = UnityEngine.Time.frameCount;
            try { _curSid = global::HeroCtrlMgr.HeroObj?.PlayerCom?.CurWeaponSID ?? 0; } catch { _curSid = 0; }
        }
        if (_curSid != _guessSid)
        {
            _guessSid = _curSid;
            _guessIdx = _curSid > 0 ? Index(KGuess, _curSid, 0) : Index(KUnknown, 0, 0);
        }
        return _guessIdx;
    }

    /// <summary>Evidence S1/S3: <c>SkillManager.QuerySkill(attid, actnum)</c> - objectDict[attid].skillDict[actnum] or null.</summary>
    private static int Resolve(int att, int act)
    {
        try
        {
            var sk = global::SkillBolt.SkillManager.QuerySkill(att, act);
            if (sk == null) { _unresolved++; return -1; }
            _resolved++;
            int wsid = sk.WeaponSID, sid = sk.SkillID;
            if (sk.isWeaponSkill && wsid > 0) return Index(KWeapon, wsid, 0);
            if (wsid > 0) return Index(KWeaponSkill, wsid, sid);
            return Index(KSkill, sid, 0);
        }
        catch { _queryErr++; return -1; }
    }

    private static int Index(int kind, int id, int sub)
    {
        if (_index.TryGetValue((kind, id, sub), out int i)) return i;
        if (_n >= MaxSrc) return -1;
        i = _n++;
        _acc[i] = new Acc { Kind = kind, Id = id, Sub = sub };
        if (_top[i] == null) _top[i] = new Dictionary<long, int>(64);
        else _top[i].Clear();
        _names[i] = null;   // Store only game data. Localize the prefix when publishing a snapshot.
        _nameTries[i] = kind == KWeapon || kind == KWeaponSkill || kind == KSkill || kind == KGuess ? 0 : NameTries;
        if (_nameTries[i] < NameTries) _namesPending++;
        _index[(kind, id, sub)] = i;
        return i;
    }

    // v0.46.1: a non-weapon skill's WeaponSID is a common-active-skill id (爆破子弹 1668, 雷鸣反击被动 1649 …, evidence R6),
    // so KWeaponSkill is "技能" with that id; the SkillID is only shown when it differs.
    private static string ProvisionalName(int kind, int id, int sub) => kind switch
    {
        KWeapon => T("武器 ", "Weapon ") + id,
        KWeaponSkill => T("技能 ", "Skill ") + id + (sub != id ? "/" + sub : ""),
        KSkill => T("技能 ", "Skill ") + id,
        KExtra => T("额外·", "Extra - ") + (id < ExtraKey.Length ? ExtraKey[id] : id.ToString(CultureInfo.InvariantCulture)),
        KSummon => T("召唤物 ", "Summon ") + id,
        KGuess => T("武器 ", "Weapon ") + id + T("（推定）", " (estimated)"),
        _ => T("未识别", "Unknown"),
    };

    // ------------------------------------------------------------------ victims (HP pool vs counted damage)

    /// <summary>Evidence V1: the pool a hit has to get through = HP + Armor + Shield (PlayerProp, the same triple the blood
    /// bar draws). -1 = unreadable.</summary>
    private static long Pool(global::PlayerProp p)
    {
        try
        {
            long hp = p.HP, ar = p.Armor, sh = p.Shield;
            return Math.Max(0, hp) + Math.Max(0, ar) + Math.Max(0, sh);
        }
        catch { return -1; }
    }

    private static long MaxPool(global::PlayerProp p)
    {
        try { return Math.Max(0, p.HPMax) + Math.Max(0, p.ArmorMax) + Math.Max(0, p.ShieldMax); }
        catch { return -1; }
    }

    /// <summary>Main thread (Collect). The pool is read when the packet arrives; whether the game has already taken this hit
    /// off it then is what <c>首击读数</c> settles (a fresh victim reads full = the reading is from before the hit).</summary>
    private static void VictimHit(int id, long hp, int n, long per, long now)
    {
        if (!_victims.TryGetValue(id, out var v))
        {
            if (_victims.Count >= VictimMax) return;
            global::NewPlayerObject o = null;
            try { o = global::NewPlayerManager.GetPlayer(id); } catch { }
            if (o == null) return;
            v = new Victim { Id = id };
            try { v.Sid = o.SID; } catch { }
            try
            {
                int ft = (int)o.FightType & 0x800F000;   // MONSTER_TYPE_MASK (evidence V2)
                v.Cat = ft == 0x8004000 ? 2 : ft == 0x8002000 ? 1 : 0;
            }
            catch { }
            try { v.Ptr = o.Pointer; v.Prop = o.playerProp; } catch { }
            if (v.Prop == null) return;
            v.MaxPool = MaxPool(v.Prop);
            try
            {
                v.HpMax = Math.Max(0, v.Prop.HPMax);
                v.ArMax = Math.Max(0, v.Prop.ArmorMax);
                v.ShMax = Math.Max(0, v.Prop.ShieldMax);
            }
            catch { }
            v.Relics = RelicOf(o);
            _victims[id] = v;
        }
        long pool = -1, lhp = 0, lar = 0, lsh = 0;
        try
        {
            lhp = Math.Max(0, v.Prop.HP);
            lar = Math.Max(0, v.Prop.Armor);
            lsh = Math.Max(0, v.Prop.Shield);
            pool = lhp + lar + lsh;
        }
        catch { }
        if (pool >= 0)
        {
            // v0.47.0 (evidence V4): the hit goes through shield, then armor, then HP; the part past all three is overkill
            _lastLayer = lsh > 0 ? 2 : lar > 0 ? 1 : 0;
            _lastPoolRead = pool;
            long rest = hp, take;
            take = Math.Min(rest, lsh); v.ShDealt += take; rest -= take;
            take = Math.Min(rest, lar); v.ArDealt += take; rest -= take;
            take = Math.Min(rest, lhp); v.HpDealt += take;
        }
        _lastVictim = v;
        if (v.Packets == 0)
        {
            v.FirstPool = pool;
            // a full reading = taken before this hit; full minus this hit = taken after it (both mean "tracked from full")
            bool full = pool >= 0 && v.MaxPool > 0 && pool >= v.MaxPool;
            bool below = !full && pool >= 0 && v.MaxPool > 0 && pool + hp >= v.MaxPool;
            v.FromFull = full || below;
            if (full) _firstFull++;
            else if (below) _firstBelow++;
        }
        if (pool > v.MaxPool) v.MaxPool = pool;   // healing above the max read / a late max update
        if (pool >= 0 && hp > pool) { v.OverHits++; v.OverSum += hp - pool; }
        if (pool > 0 && pool != v.PoolSeen) { v.PoolSeen = pool; v.SinceSeen = 0; }
        v.SinceSeen += hp;
        v.LastPool = pool;
        v.LastHit = hp;
        v.Dealt += hp;
        v.Packets++;
        v.Hits += n;
        if (per > v.MaxHit) v.MaxHit = per;
        v.LastMs = now;
        _target = v;
    }

    /// <summary>v0.48.0: the victim is a 首领 (FightType & MONSTER_TYPE_MASK == 0x8004000, evidence V2 - the Victim.Cat rule).</summary>
    private static bool IsBoss(int id)
    {
        try
        {
            var o = global::NewPlayerManager.GetPlayer(id);
            return o != null && ((int)o.FightType & 0x800F000) == 0x8004000;
        }
        catch { return false; }
    }

    /// <summary>v0.47.1 (evidence B15): the monster's relic combination - <c>BloodBarCom.monsterRelicDict</c>'s keys,
    /// sorted. Read once per victim; null when the table of combinations is full or unreadable.</summary>
    private static RelicAgg RelicOf(global::NewPlayerObject o)
    {
        _relicTmp.Clear();
        try
        {
            var d = o.BloodBarCom?.monsterRelicDict;
            if (d != null) foreach (var kv in d) if (_relicTmp.Count < 16) _relicTmp.Add(kv.Key);
        }
        catch { return null; }
        _relicTmp.Sort();
        string key = string.Join(",", _relicTmp);
        if (_byRelic.TryGetValue(key, out var a)) return a;
        if (_byRelic.Count >= RelicKeysMax) return null;
        a = new RelicAgg { Key = key, Ids = _relicTmp.ToArray() };
        _byRelic[key] = a;
        return a;
    }

    /// <summary>Main thread, 4 Hz: a tracked victim that is dead (Dead flag or empty pool) or gone is booked. A victim that
    /// vanished without being seen dead counts as a kill only when its last hit was at least the pool read with it.</summary>
    private static void Sweep(bool all)
    {
        if (_victims.Count == 0) return;
        _gone.Clear();
        foreach (var kv in _victims)
        {
            var v = kv.Value;
            bool gone = all, dead = false;
            if (!gone)
            {
                global::NewPlayerObject o = null;
                try { o = global::NewPlayerManager.GetPlayer(v.Id); } catch { }
                gone = o == null || o.Pointer != v.Ptr;
            }
            if (!gone)
            {
                try { dead = v.Prop.Dead != 0; } catch { }
                long pool = Pool(v.Prop);
                if (pool >= 0) { v.LastPool = pool; if (pool == 0) dead = true; }
                if (!dead && pool > 0 && pool != v.PoolSeen) { v.PoolSeen = pool; v.SinceSeen = 0; }
            }
            if (dead) Book(v, false);
            else if (gone)
            {
                if (v.LastPool <= 0 || v.LastHit >= v.LastPool) Book(v, false);
                else Book(v, true);
            }
            if (dead || gone) _gone.Add(kv.Key);
        }
        foreach (int id in _gone)
        {
            if (_target != null && _target.Id == id) _target = null;
            _victims.Remove(id);
        }
        if (_gone.Count > 0) _version++;
    }

    private static void Book(Victim v, bool vanished)
    {
        if (v.Id == _segBoss)   // v0.48.0: the boss of this segment is dead (or gone): the next Tick closes the segment
        {
            _segBoss = 0;
            _pendingRestart = "boss-end";
        }
        if (!_killIdx.TryGetValue(v.Sid, out int i))
        {
            if (_killN >= KillSidMax) i = -1;
            else
            {
                i = _killN++;
                _kills[i] = new KillAgg { Sid = v.Sid, Cat = v.Cat };
                _killIdx[v.Sid] = i;
            }
        }
        BookInto(ref _killAll, v, vanished);
        if (i >= 0) BookInto(ref _kills[i], v, vanished);
        if (!vanished && v.Relics != null)
        {
            v.Relics.Kills++;
            if (v.FromFull && v.MaxPool > 0) { v.Relics.FullPool += v.MaxPool; v.Relics.FullDealt += v.Dealt; }
        }
    }

    private static void BookInto(ref KillAgg k, Victim v, bool vanished)
    {
        if (vanished) { k.Gone++; return; }
        k.Kills++;
        if (v.Packets == 1) k.OneShot++;
        k.OverHits += v.OverHits;
        k.OverSum += v.OverSum;
        if (v.FromFull && v.MaxPool > 0)
        {
            k.Full++;
            k.FullPool += v.MaxPool;
            k.FullDealt += v.Dealt;
            k.FullOver += v.OverSum;
            k.FullHpMax += v.HpMax; k.FullArMax += v.ArMax; k.FullShMax += v.ShMax;
            k.FullHpDealt += v.HpDealt; k.FullArDealt += v.ArDealt; k.FullShDealt += v.ShDealt;
            long residual = Residual(v);
            k.FullResidual += residual;
            // more than 1 % of the pool AND more than two of its biggest hits: not a reading-lag artefact
            if (residual > v.MaxPool / 100 && residual > 2 * v.MaxHit) k.ResidualKills++;
            double r = (double)v.Dealt / v.MaxPool;
            if (r > k.MaxRatio) k.MaxRatio = r;
        }
    }

    /// <summary>v0.46.1: HP the victim still had at death that no damage packet took (see <see cref="Victim.PoolSeen"/>).
    /// Upper bound: a pool update that lags behind a hit or two inflates it by those hits.</summary>
    private static long Residual(Victim v) => v.PoolSeen > 0 ? Math.Max(0, v.PoolSeen - v.SinceSeen) : 0;

    // ------------------------------------------------------------------ main-thread tick

    /// <summary>Once per frame from Plugin.Drive (main thread): the gate, the hero id / weapon in hand, weapon names, the
    /// panel read and the snapshot.</summary>
    public static void Tick()
    {
        try
        {
            bool want = Settings.DmgProbe.Value && Settings.Enabled.Value && DpsMeter.Bound;
            string gate = !DpsMeter.Bound ? "unbound" : want ? "on" : "off";
            if (gate != _gateLogged)
            {
                _gateLogged = gate;
                Plugin.Heartbeat("DMG_PROBE", gate + (DpsMeter.Bound ? "" : " (the 秒伤统计 packet hook is not bound)"));
            }
            if (want != _on)
            {
                if (want)
                {
                    Clear();
                    if (Interlocked.Exchange(ref _started, 1) == 0) StartThread();
                }
                else Restart("off");
                _on = want;
            }
            if (!_on) return;
            _autoSeg = Settings.DmgProbeAutoSegment.Value;

            int ep = Plugin.LevelEpoch;
            if (ep != _epoch)
            {
                bool first = _epoch == -1;
                _epoch = ep;
                _nextHero = _nextPanel = _nextSweep = _nextSnap = 0;
                _heroId = _curSid = 0;
                _act.Clear();      // action numbers are reused; summons are new objects every level
                _summon.Clear();
                Sweep(true);       // the old level's victims are gone
                _pendingRestart = null;
                _segBoss = 0;
                if (_autoSeg && !first && _all.Packets > 0) Restart("level");   // v0.48.0: one segment per level
            }
            long now = Environment.TickCount64;
            if (now >= _nextSweep)
            {
                _nextSweep = now + SweepMs;
                Sweep(false);
            }
            if (_pendingRestart != null)
            {
                string r = _pendingRestart;
                _pendingRestart = null;
                if (_autoSeg && _all.Packets > 0) Restart(r);
            }
            if (Plugin.InLevel && now >= _nextHero)
            {
                _nextHero = now + 500;
                try { _heroId = global::HeroCtrlMgr.HeroID; } catch { }
                try { _curSid = global::HeroCtrlMgr.HeroObj?.PlayerCom?.CurWeaponSID ?? 0; } catch { _curSid = 0; }
            }
            if (_namesPending > 0 && Plugin.InLevel) ResolveNames();
            if (Plugin.InLevel && now >= _nextPanel)
            {
                _nextPanel = now + PanelMs;
                ReadPanel();
            }
            if (now >= _nextSnap && (_version != _snapVersion || _snapEnglish != English))
            {
                _nextSnap = now + SnapMs;
                Volatile.Write(ref _snap, Build(false, null));
            }
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("DMG_PROBE_ERR", "tick " + e.GetType().Name + ": " + e.Message, 5.0); }
    }

    /// <summary>The panel's 重新开始测量 (main thread, ImGuiUi.ApplyPending): hand the finished measurement to the format
    /// thread (log + history file) and start from zero.</summary>
    public static void Restart(string reason)
    {
        try
        {
            if (_all.Packets > 0) _finals.Enqueue(Build(true, reason));
            Clear();
            Volatile.Write(ref _snap, Build(false, null));
            Plugin.Heartbeat("DMG_PROBE", "restart reason=" + reason);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("DMG_PROBE_ERR", "restart " + e.GetType().Name + ": " + e.Message, 5.0); }
    }

    private static void Clear()
    {
        for (int i = 0; i < _n; i++) _top[i]?.Clear();
        _n = 0;
        _namesPending = 0;
        _all = default;
        _topAll.Clear();
        _index.Clear();
        _act.Clear();
        _summon.Clear();
        for (int i = 0; i < _extraIdx.Length; i++) _extraIdx[i] = -1;
        _guessSid = int.MinValue;
        _guessIdx = _guessFrame = -1;
        Array.Clear(_typeBits, 0, _typeBits.Length);
        Array.Clear(_part, 0, _part.Length);
        Array.Clear(_extra, 0, _extra.Length);
        _lucky.Clear();
        _resolved = _unresolved = _queryErr = _dropped = 0;
        _victims.Clear();
        _target = null;
        _killIdx.Clear();
        _killN = 0;
        _killAll = default;
        _firstFull = _firstBelow = 0;
        _bigN = 0;
        _caps.Clear();
        _luckyStat.Clear();
        Array.Clear(_layerHits, 0, _layerHits.Length);
        _lastVictim = null;
        _byRelic.Clear();
        _startMs = _lastSec = 0;
        _activeSec = 0;
        _pendingRestart = null;
        _segBoss = 0;
        _segScene = null;
        _nextSnap = _nextPanel = _nextHero = _nextSweep = 0;
        _view = null;
        _hud1 = _hud2 = null;
        _version++;
    }

    /// <summary>Replace the provisional "武器 &lt;sid&gt;" / "技能 &lt;id&gt;" names with the game tables' (one source per frame).
    /// A table that is not up yet does not use up a source's tries.</summary>
    private static void ResolveNames()
    {
        for (int i = 0; i < _n; i++)
        {
            if (_nameTries[i] >= NameTries) continue;
            var a = _acc[i];
            bool skill = a.Kind == KWeaponSkill || a.Kind == KSkill;
            string nm = skill ? SkillName(a.Id) : WeaponName(a.Id);
            if (nm == null && a.Kind == KWeaponSkill) nm = WeaponName(a.Id);
            if (nm == null)
            {
                bool tableUp = skill ? _skills != null : _items != null;
                if (tableUp && ++_nameTries[i] >= NameTries) _namesPending--;
                return;
            }
            _names[i] = nm;
            _nameTries[i] = NameTries;
            _namesPending--;
            _version++;
            return;
        }
        _namesPending = 0;
    }

    private static string SourceName(Acc a, string nm)
    {
        if (nm == null) return ProvisionalName(a.Kind, a.Id, a.Sub);
        return a.Kind switch
        {
            KWeaponSkill => T("技能·", "Skill - ") + nm + (a.Sub != a.Id ? "/" + a.Sub : ""),
            KSkill => T("技能·", "Skill - ") + nm,
            KGuess => nm + T("（推定）", " (estimated)"),
            _ => nm,
        };
    }

    /// <summary>Evidence S4: DataHelper.ItemData.GetWeaponData(sid).Name, the table v0.25.0's drop names use. Cached per SID;
    /// never touched outside a level (the table singletons are lazy).</summary>
    internal static string WeaponName(int sid) =>
        TableName(sid, _weaponNames, ref _items, ref _itemsNext, "DataHelper.ItemData", "GetWeaponData");

    /// <summary>v0.46.1, evidence S6: DataHelper.CommonAtiveSkillData.GetData(id).Name (attackdataclass.Name) - the names of
    /// the common active skills scrolls / relics cast (爆破子弹, 雷鸣反击被动, 火焰之环波动 …).</summary>
    private static string SkillName(int id) =>
        TableName(id, _skillNames, ref _skills, ref _skillsNext, "DataHelper.CommonAtiveSkillData", "GetData");

    private static string TableName(int id, Dictionary<int, string> cache, ref object table, ref long next, string type, string getter)
    {
        if (id <= 0) return null;
        if (cache.TryGetValue(id, out var s)) return s.Length == 0 ? null : s;
        if (table == null)
        {
            long now = Environment.TickCount64;
            if (now < next) return null;
            next = now + 5000;
            table = EspFeature.ResolveSingleton(type, out _);
            if (table == null) return null;
        }
        string name = null;
        try { name = EspFeature.DataName(GameApi.CallInst(table, getter, id)); } catch { }
        cache[id] = name ?? string.Empty;
        return name;
    }

    /// <summary>Evidence §4: the weapon in hand (NewItemProp), raw values, once a second. v0.46.1: the hero's PlayerProp
    /// Att / CrazyEff / MagicPower / ComAtt are gone - they read 0 for the hero (evidence R10).</summary>
    private static void ReadPanel()
    {
        var p = new Panel();
        try
        {
            var hero = global::HeroCtrlMgr.HeroObj;
            if (hero != null)
            {
                try
                {
                    var pc = hero.PlayerCom;
                    if (pc != null)
                    {
                        int wid = pc.CurWeaponID;
                        p.WeaponSid = pc.CurWeaponSID;
                        var ip = wid != 0 ? global::Item.ItemManager.GetItemByID(wid)?.SIProp : null;
                        if (ip != null)
                        {
                            p.Att = ip.Att;
                            p.Crazy = ip.CrazyEff;
                            p.Lucky = ip.LuckyHit;
                            p.Traj = ip.Trajectory;
                            var asl = ip.AttSpeed;
                            p.AttSpeed = asl != null && asl.Count > 0 ? asl[0] : 0;
                            p.Debuff = ip.DebuffProb;
                            p.Elem = ip.ElementType;
                            p.Level = ip.Level;
                            p.Grade = ip.Grade;
                            p.Ok = true;
                        }
                    }
                }
                catch { }
            }
            p.WeaponName = WeaponName(p.WeaponSid);
        }
        catch { }
        bool changed = p.Ok != _panel.Ok || p.WeaponSid != _panel.WeaponSid || p.Att != _panel.Att || p.Crazy != _panel.Crazy ||
                       p.Lucky != _panel.Lucky || p.Traj != _panel.Traj || p.AttSpeed != _panel.AttSpeed;
        _panel = p;
        if (changed) _version++;
    }

    private static Snap Build(bool final, string reason)
    {
        var s = new Snap
        {
            IsEnglish = English,
            Final = final,
            Reason = reason,
            StartMs = _startMs,
            NowMs = Environment.TickCount64,
            ActiveSec = _activeSec,
            All = _all,
            Rows = new Acc[_n],
            Names = new string[_n],
            Top1 = new long[_n], Top1Cnt = new long[_n], Top2 = new long[_n], Top2Cnt = new long[_n],
            Resolved = _resolved, Unresolved = _unresolved, QueryErr = _queryErr, Dropped = _dropped,
            TypeBits = (long[])_typeBits.Clone(),
            Part = (long[])_part.Clone(),
            Extra = (long[])_extra.Clone(),
            Panel = _panel,
        };
        Array.Copy(_acc, s.Rows, _n);
        _snapEnglish = s.IsEnglish;
        for (int i = 0; i < _n; i++) s.Names[i] = SourceName(_acc[i], _names[i]);
        for (int i = 0; i < _n; i++) Top2(_top[i], out s.Top1[i], out s.Top1Cnt[i], out s.Top2[i], out s.Top2Cnt[i]);
        Top2(_topAll, out s.AllTop1, out s.AllTop1Cnt, out _, out _);
        var lk = new KeyValuePair<int, long>[_lucky.Count];
        int k = 0;
        foreach (var kv in _lucky) lk[k++] = kv;
        s.Lucky = lk;
        s.KillAll = _killAll;
        s.Kills = new KillAgg[_killN];
        Array.Copy(_kills, s.Kills, _killN);
        s.FirstFull = _firstFull;
        s.FirstBelow = _firstBelow;
        s.Live = _victims.Count;
        var t = _target;
        if (t != null)
        {
            s.TargetOk = true;
            s.TargetSid = t.Sid;
            s.TargetCat = t.Cat;
            s.TargetPool = t.LastPool;
            s.TargetMax = t.MaxPool;
            s.TargetDealt = t.Dealt;
        }
        s.Big = new BigHit[_bigN];
        Array.Copy(_big, s.Big, _bigN);
        s.BigNames = new string[_bigN];
        for (int i = 0; i < _bigN; i++) s.BigNames[i] = _big[i].Src >= 0 && _big[i].Src < _n ? s.Names[_big[i].Src] : "-";
        var caps = new KeyValuePair<long, long>[_caps.Count];
        k = 0;
        foreach (var kv in _caps) caps[k++] = kv;
        s.Caps = caps;
        var lst = new KeyValuePair<int, long[]>[_luckyStat.Count];
        k = 0;
        foreach (var kv in _luckyStat) lst[k++] = new KeyValuePair<int, long[]>(kv.Key, (long[])kv.Value.Clone());
        s.LuckyStat = lst;
        s.LayerHits = (long[])_layerHits.Clone();
        // v0.47.1: names of the monster relics (main thread: the game's table)
        s.BigRelics = new string[_bigN];
        for (int i = 0; i < _bigN; i++) s.BigRelics[i] = RelicNames(_big[i].Relics);
        var rr = new List<RelicRow>(_byRelic.Count);
        foreach (var a in _byRelic.Values)
        {
            if (a.Hits == 0) continue;
            Top2(a.Top, out long t1, out long c1, out _, out _);
            rr.Add(new RelicRow
            {
                HasRelics = a.Ids.Length != 0,
                Names = RelicNames(a), Hits = a.Hits, Dmg = a.Dmg, Max = a.Max, Capped = a.Capped, Kills = a.Kills,
                FullPool = a.FullPool, FullDealt = a.FullDealt, Top1 = t1, Top1Cnt = c1,
            });
        }
        rr.Sort((x, y) => y.Dmg.CompareTo(x.Dmg));
        s.RelicRows = rr.ToArray();
        if (final)
        {
            s.Scene = _segScene;
            s.Build = BuildProbe.ShortText ?? "";
        }
        _snapVersion = _version;
        return s;
    }

    private static string RelicNames(RelicAgg a)
    {
        if (a == null) return "-";
        if (a.Ids.Length == 0) return T("无怪物秘卷", "No Monster Scrolls");
        var sb = new StringBuilder(32);
        foreach (int id in a.Ids) sb.Append(sb.Length > 0 ? T("、", ", ") : "").Append(BuildProbe.MonsterRelicName(id) ?? (T("怪物秘卷 ", "Monster Scroll ") + id));
        return sb.ToString();
    }

    /// <summary>v0.47.0: the object id of the latest hit's victim (BuildProbe reads its relics and states). Main thread.</summary>
    internal static int TargetId => _target?.Id ?? 0;

    /// <summary>v0.47.0: the ids of the tracked (live) victims into <paramref name="into"/>. Main thread.</summary>
    internal static void VictimIds(List<int> into)
    {
        into.Clear();
        foreach (var kv in _victims) into.Add(kv.Key);
    }

    private static void Top2(Dictionary<long, int> d, out long v1, out long c1, out long v2, out long c2)
    {
        v1 = c1 = v2 = c2 = 0;
        if (d == null) return;
        foreach (var kv in d)
        {
            if (kv.Value > c1 || (kv.Value == c1 && kv.Key > v1)) { v2 = v1; c2 = c1; v1 = kv.Key; c1 = kv.Value; }
            else if (kv.Value > c2 || (kv.Value == c2 && kv.Key > v2)) { v2 = kv.Key; c2 = kv.Value; }
        }
    }

    // ------------------------------------------------------------------ format thread

    private static void StartThread()
    {
        try
        {
            new Thread(FormatLoop) { IsBackground = true, Name = "GRAssist-DmgProbe", Priority = ThreadPriority.BelowNormal }.Start();
        }
        catch (Exception e) { Plugin.Heartbeat("DMG_PROBE_ERR", "thread " + e.GetType().Name + ": " + e.Message); }
    }

    private static void FormatLoop()
    {
        Snap last = null;
        bool fileDirty = false;
        long lastFile = 0, nextLog = 0, loggedDmg = 0;
        int lines = 0;
        Plugin.Heartbeat("DMG_PROBE", "thread started file=" + Path.Combine(Dir, "damage-probe.txt"));
        while (true)
        {
            try
            {
                Thread.Sleep(250);
                long now = Environment.TickCount64;
                while (_finals.TryDequeue(out var f))
                {
                    string report = Report(f);
                    lines = Log(f, lines, "final reason=" + f.Reason);
                    try { File.AppendAllText(Path.Combine(Dir, "damage-probe-history.txt"), report + "\n", Encoding.UTF8); }
                    catch (Exception e) { Plugin.HeartbeatThrottled("DMG_PROBE_ERR", "history " + e.GetType().Name + ": " + e.Message, 30.0); }
                    AppendSegment(f);   // v0.48.0: one comparable row per finished measurement
                    loggedDmg = 0;
                }
                var s = Volatile.Read(ref _snap);
                if (s != null && s != last)
                {
                    last = s;
                    _view = s.All.Packets > 0 ? BuildView(s) : null;
                    fileDirty = true;
                }
                if (fileDirty && last != null && now - lastFile >= FileMs)
                {
                    fileDirty = false;
                    lastFile = now;
                    WriteFile(Path.Combine(Dir, "damage-probe.txt"), Report(last));
                }
                if (last != null && now >= nextLog && last.All.Dmg != loggedDmg && last.All.Packets > 0)
                {
                    nextLog = now + LogMs;
                    loggedDmg = last.All.Dmg;
                    lines = Log(last, lines, "summary");
                }
                Hud(last, now);   // v0.48.0: 刷伤状态栏 (the run rate keeps falling while idle, so every pass)
                BuildProbe.FormatTick(now);   // v0.47.0: build-probe.txt + BUILD_PROBE lines, on this thread
            }
            catch (Exception e) { Plugin.HeartbeatThrottled("DMG_PROBE_ERR", "format " + e.GetType().Name + ": " + e.Message, 5.0); }
        }
    }

    // ------------------------------------------------------------------ v0.48.0: 刷伤状态栏 / 分段对比表 (format thread)

    private static readonly double[] KSteps = { 0.75, 1.0, 1.5, 1.75 };

    /// <summary>The element factor of a capped single hit: weapon caps are K × 1000万 − 1, skill caps K × 3000万 (evidence R1/R11,
    /// K ∈ 0.75 / 1 / 1.5 / 1.75). 0 = a cap-like value with no known base (350,000,000 …).</summary>
    private static double CapK(long per)
    {
        foreach (double k in KSteps)
        {
            if (per == (long)(k * 10_000_000) - 1) return k;
            if (per == (long)(k * 30_000_000)) return k;
        }
        return 0;
    }

    /// <summary>Capped hits (every cap-like value) and the hit-weighted average K of those with a known base.</summary>
    private static void CapStats(Snap s, out long capped, out double avgK)
    {
        capped = 0;
        double kSum = 0;
        long kN = 0;
        if (s.Caps != null)
            foreach (var kv in s.Caps)
            {
                capped += kv.Value;
                double k = CapK(kv.Key / 64);
                if (k > 0) { kSum += k * kv.Value; kN += kv.Value; }
            }
        avgK = kN > 0 ? kSum / kN : 0;
    }

    private static void Hud(Snap s, long now)
    {
        if (s == null || s.All.Packets == 0 || s.StartMs <= 0) { _hud1 = _hud2 = null; return; }
        double wall = Math.Max(1, (now - s.StartMs) / 1000.0);   // since the segment's first hit, idle time included
        double secs = Secs(s);
        CapStats(s, out long capped, out double k);
        _hud1 = T("刷伤 全程 ", "Overall ") + UiLanguage.Number((long)(s.All.Dmg / wall)) + T("/秒 · 打怪 ", "/s · Active ") + UiLanguage.Number((long)(s.All.Dmg / secs)) +
                T("/秒 · 有伤害 ", "/s · Uptime ") + Pct(Math.Min(s.ActiveSec, (long)wall), (long)wall);
        _hud2 = T("封顶 ", "Capped ") + Pct(capped, s.All.Hits) + (k > 0 ? T(" · 克制 ×", " · Element x") + k.ToString("0.00", CultureInfo.InvariantCulture) : "") +
                T(" · 命中 ", " · Hits ") + F0(s.All.Hits / secs) + T("/秒", "/s");
    }

    private static readonly Dictionary<string, string> SegReason = new()
    {
        ["menu"] = "手动", ["off"] = "关闭", ["level"] = "换关", ["boss-start"] = "首领出现", ["boss-end"] = "首领击败",
    };

    /// <summary>One row of <c>damage-probe-segments.txt</c> per finished measurement, so builds / levels / bosses compare at a
    /// glance (the full report stays in the history file).</summary>
    private static void AppendSegment(Snap s)
    {
        try
        {
            if (s.All.Packets == 0) return;
            string p = Path.Combine(Dir, "damage-probe-segments.txt");
            var sb = new StringBuilder(512);
            if (!File.Exists(p) || new FileInfo(p).Length == 0)
                sb.Append("结束时间 | 原因 | 场景 | 段长秒 | 打怪秒 | 有伤害占比 | 总伤害 | 全程秒伤 | 打怪秒伤 | 每秒命中 | 封顶占比 | 平均克制 | 最常见单发 | 主来源（占比） | 满血击杀 计入÷血量 | 构筑\n");
            double seg = Math.Max(1, (s.NowMs - s.StartMs) / 1000.0);
            double secs = Secs(s);
            CapStats(s, out long capped, out double k);
            string top = "-";
            if (s.Rows.Length > 0)
            {
                int i = Order(s)[0];
                top = s.Names[i] + "（" + Pct(s.Rows[i].Dmg, s.All.Dmg) + "）";
            }
            sb.Append(DateTime.Now.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
              .Append(" | ").Append(SegReason.TryGetValue(s.Reason ?? "", out var r) ? r : s.Reason)
              .Append(" | ").Append(string.IsNullOrEmpty(s.Scene) ? "-" : s.Scene)
              .Append(" | ").Append(F0(seg)).Append(" | ").Append(s.ActiveSec)
              .Append(" | ").Append(Pct(Math.Min(s.ActiveSec, (long)seg), (long)seg))
              .Append(" | ").Append(DpsMeter.Cn(s.All.Dmg))
              .Append(" | ").Append(DpsMeter.Cn((long)(s.All.Dmg / seg)))
              .Append(" | ").Append(DpsMeter.Cn((long)(s.All.Dmg / secs)))
              .Append(" | ").Append(F0(s.All.Hits / secs))
              .Append(" | ").Append(Pct(capped, s.All.Hits))
              .Append(" | ").Append(k > 0 ? T("×", "x") + k.ToString("0.00", CultureInfo.InvariantCulture) : "-")
              .Append(" | ").Append(Common(s.AllTop1, s.AllTop1Cnt, s.All.Hits))
              .Append(" | ").Append(top)
              .Append(" | ").Append(s.KillAll.Full > 0 ? N0(s.KillAll.Full) + " 只 " + Ratio(s.KillAll.FullDealt, s.KillAll.FullPool) : "-")
              .Append(" | ").Append(string.IsNullOrEmpty(s.Build) ? "-" : s.Build.Replace('\r', ' ').Replace('\n', '／'))
              .Append('\n');
            File.AppendAllText(p, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("DMG_PROBE_ERR", "segments " + e.GetType().Name + ": " + e.Message, 30.0); }
    }

    private static void WriteFile(string p, string text)
    {
        try
        {
            string tmp = p + ".tmp";
            File.WriteAllText(tmp, text, Encoding.UTF8);
            File.Move(tmp, p, true);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("DMG_PROBE_ERR", "file " + e.GetType().Name + ": " + e.Message, 30.0); }
    }

    private static int[] Order(Snap s)
    {
        var o = new int[s.Rows.Length];
        for (int i = 0; i < o.Length; i++) o[i] = i;
        Array.Sort(o, (a, b) => s.Rows[b].Dmg.CompareTo(s.Rows[a].Dmg));
        return o;
    }

    /// <summary>Seconds the rates are taken over: the seconds in which at least one hit landed (idle time between fights
    /// does not dilute them).</summary>
    private static double Secs(Snap s) => Math.Max(1, s.ActiveSec);

    private static double Wall(Snap s) => s.StartMs > 0 ? Math.Max(0, (s.All.LastMs - s.StartMs) / 1000.0) : 0;

    private static View BuildView(Snap s)
    {
        double secs = Secs(s);
        var head = new List<string>(4)
        {
            T("测量 ", "Sample ") + F0(Wall(s)) + T(" 秒（有伤害 ", " s (active ") + s.ActiveSec + T(" 秒）· 总伤害 ", " s) · Damage ") + UiLanguage.Number(s.All.Dmg) +
            T(" · 秒伤 ", " · DPS ") + UiLanguage.Number((long)(s.All.Dmg / secs)) + T(" · 实例 ", " · Hits ") + N0(s.All.Hits) + T("（", " (") + F1(s.All.Hits / secs) + T("/秒）", "/s)") +
            // v0.47.0: over the whole measurement, idle time included - the rate the run total actually grows at
            (Wall(s) >= 1 ? T(" · 全程秒伤 ", " · Overall DPS ") + UiLanguage.Number((long)(s.All.Dmg / Wall(s))) + T("（有伤害的时间占 ", " (uptime ") +
                            Pct(s.ActiveSec, (long)Math.Max(1, Wall(s))) + T("）", ")") : ""),
            T("最高单发 ", "Peak hit ") + N0(s.All.MaxHit) + T("（占 ", " (") + Pct(s.All.AtMax, s.All.Hits) + T("）· 最常见单发 ", ") · Most frequent hit ") + Common(s.AllTop1, s.AllTop1Cnt, s.All.Hits) +
            T(" · 归属：查到动作 ", " · Resolved ") + N0(s.Resolved) + T("，查不到 ", ", unknown ") + N0(s.Unresolved) + (s.Dropped > 0 ? T("，来源过多未分 ", ", overflow ") + N0(s.Dropped) : ""),
        };
        head.Add(KillLine(s));
        string layers = LayerLine(s);
        if (layers != null) head.Add(layers);
        if (s.Big != null && s.Big.Length > 0) head.Add(T("最高单发前三：", "Top 3 hits - ") + BigShort(s, 3));
        if (s.RelicRows != null && (s.RelicRows.Length > 1 || (s.RelicRows.Length == 1 && s.RelicRows[0].HasRelics)))
        {
            var sb = new StringBuilder(T("按怪物秘卷：", "By Monster Scroll - "));
            for (int i = 0; i < s.RelicRows.Length && i < 4; i++)
            {
                var r = s.RelicRows[i];
                sb.Append(i > 0 ? T("；", " / ") : "").Append(r.Names).Append(T(" 平均单发 ", " · Avg hit ")).Append(UiLanguage.Number(r.Hits > 0 ? r.Dmg / r.Hits : 0))
                  .Append(T(" 最高 ", " · Max ")).Append(N0(r.Max));
                if (r.FullPool > 0) sb.Append(T(" 计入÷血量 ", " · Counted/pool ")).Append(Ratio(r.FullDealt, r.FullPool));
            }
            head.Add(sb.ToString());
        }
        if (s.TargetOk)
            head.Add(T("当前目标 ", "Target ") + Monster(s.TargetCat, s.TargetSid) + T("：剩余血量 ", " · HP left ") + UiLanguage.Number(s.TargetPool) + " / " +
                     UiLanguage.Number(s.TargetMax) + T(" · 已计入伤害 ", " · Counted damage ") + UiLanguage.Number(s.TargetDealt) +
                     (s.TargetMax > 0 ? T("（血量的 ", " (") + Ratio(s.TargetDealt, s.TargetMax) + T(" 倍）", "x pool)") : ""));
        string panel = PanelLine(s.Panel);
        if (panel != null) head.Add(panel);
        var ko = KillOrder(s);
        var kills = new string[ko.Length][];
        for (int k = 0; k < ko.Length; k++) kills[k] = KillCells(s.Kills[ko[k]]);
        var o = Order(s);
        var rows = new string[o.Length][];
        for (int k = 0; k < o.Length; k++)
        {
            int i = o[k];
            var a = s.Rows[i];
            rows[k] = new[]
            {
                s.Names[i],
                Pct(a.Dmg, s.All.Dmg),
                UiLanguage.Number((long)(a.Dmg / secs)),
                F1(a.Hits / secs),
                UiLanguage.Number(a.Hits > 0 ? a.Dmg / a.Hits : 0),
                N0(a.MaxHit),
                Common(s.Top1[i], s.Top1Cnt[i], a.Hits),
                Weak(a),
                Lucky(a),
                Elements(a),
            };
        }
        return new View { IsEnglish = s.IsEnglish, Head = head.ToArray(), Rows = rows, Kills = kills };
    }

    /// <summary>The kill summary: counted damage on the monsters killed from full pool against that pool. A ratio above 1
    /// means the counter books more than the monsters had (the overkill of the killing hit counts).</summary>
    private static string KillLine(Snap s)
    {
        var k = s.KillAll;
        var sb = new StringBuilder(160);
        sb.Append(T("怪物：击杀 ", "Kills ")).Append(N0(k.Kills));
        if (k.Full > 0)
        {
            sb.Append(T("（满血起算 ", " (from full ")).Append(N0(k.Full)).Append(T("）· 它们的总血量 ", ") · Total pool ")).Append(UiLanguage.Number(k.FullPool))
              .Append(T(" · 计入伤害 ", " · Counted damage ")).Append(UiLanguage.Number(k.FullDealt)).Append(T("（", " (")).Append(Ratio(k.FullDealt, k.FullPool)).Append(T(" 倍，其中溢出 ", "x, overkill "))
              .Append(UiLanguage.Number(k.FullOver)).Append(T("）", ")"));
            // v0.46.1: HP that went without a counted hit = pool - (counted - overkill); the part still there at death
            long uncounted = Math.Max(0, k.FullPool - (k.FullDealt - k.FullOver));
            sb.Append(T(" · 没经过伤害包就没了的血 ", " · Uncounted HP ")).Append(UiLanguage.Number(uncounted)).Append(T("（", " (")).Append(Pct(uncounted, k.FullPool))
              .Append(T("；死前一次性消失 ", " · Lost at death ")).Append(UiLanguage.Number(k.FullResidual)).Append(T("，", ", ")).Append(N0(k.ResidualKills)).Append(T(" 次击杀）", " kills)"));
        }
        sb.Append(T(" · 一击击杀 ", " · One-shot kills ")).Append(Pct(k.OneShot, k.Kills));
        if (k.OverHits > 0) sb.Append(T(" · 单发超过剩余血量 ", " · Overkill hits ")).Append(N0(k.OverHits)).Append(T(" 次，超出 ", ", excess damage ")).Append(UiLanguage.Number(k.OverSum));
        if (k.Gone > 0) sb.Append(T(" · 未见死亡就消失 ", " · Vanished before death ")).Append(N0(k.Gone));
        sb.Append(T(" · 首击读数 满血 ", " · First hit at full HP ")).Append(N0(s.FirstFull)).Append(T(" / 已扣 ", " / wounded ")).Append(N0(s.FirstBelow));
        return sb.ToString();
    }

    /// <summary>v0.47.0 (evidence V4): over the full-pool kills, each layer's maximum against the counted damage that went
    /// through it - a layer whose counted share stays far below its pool loses HP some other way. Plus the hit share by
    /// the layer the hit landed on. Null before the first full kill.</summary>
    private static string LayerLine(Snap s)
    {
        var k = s.KillAll;
        if (k.Full == 0) return null;
        var sb = new StringBuilder(160);
        sb.Append(T("按血层（满血起算的击杀）：生命 ", "Kills tracked from full - HP ")).Append(UiLanguage.Number(k.FullHpMax)).Append(T(" 计入 ", " counted ")).Append(UiLanguage.Number(k.FullHpDealt))
          .Append(T("（", " (")).Append(Ratio(k.FullHpDealt, k.FullHpMax)).Append(T("）", ")"));
        if (k.FullArMax > 0)
            sb.Append(T(" · 护甲 ", " · Armor ")).Append(UiLanguage.Number(k.FullArMax)).Append(T(" 计入 ", " counted ")).Append(UiLanguage.Number(k.FullArDealt))
              .Append(T("（", " (")).Append(Ratio(k.FullArDealt, k.FullArMax)).Append(T("）", ")"));
        if (k.FullShMax > 0)
            sb.Append(T(" · 护盾 ", " · Shield ")).Append(UiLanguage.Number(k.FullShMax)).Append(T(" 计入 ", " counted ")).Append(UiLanguage.Number(k.FullShDealt))
              .Append(T("（", " (")).Append(Ratio(k.FullShDealt, k.FullShMax)).Append(T("）", ")"));
        long all = 0;
        foreach (long h in s.LayerHits) all += h;
        if (all > 0)
            sb.Append(T(" · 命中落在 生命 ", " · Hits on HP ")).Append(Pct(s.LayerHits[0], all)).Append(T(" / 护甲 ", " / armor ")).Append(Pct(s.LayerHits[1], all))
              .Append(T(" / 护盾 ", " / shield ")).Append(Pct(s.LayerHits[2], all));
        return sb.ToString();
    }

    private static readonly string[] LayersZh = { "生命", "护甲", "护盾", "?" };
    private static readonly string[] LayersEn = { "HP", "Armor", "Shield", "?" };
    private static readonly string[] PartsZh = { "普通", "弱点", "", "", "", "", "", "", "坚硬" };
    private static readonly string[] PartsEn = { "Normal", "Weak spot", "", "", "", "", "", "", "Hardened" };
    private static string[] LayerName => English ? LayersEn : LayersZh;
    private static string[] PartName => English ? PartsEn : PartsZh;

    private static string PartOf(int part) => part >= 0 && part < PartName.Length && PartName[part].Length > 0 ? PartName[part] : T("部位", "Part ") + part;

    /// <summary>The first <paramref name="max"/> biggest hits: value, source, element, layer.</summary>
    private static string BigShort(Snap s, int max)
    {
        var sb = new StringBuilder(96);
        for (int i = 0; i < s.Big.Length && i < max; i++)
        {
            var b = s.Big[i];
            if (sb.Length > 0) sb.Append(T("；", " / "));
            sb.Append(N0(b.Per)).Append(T("（", " (")).Append(s.BigNames[i]).Append(" · ").Append(ElemShort[b.Elem]).Append(" · ")
              .Append(LayerName[b.Layer]).Append(" · ").Append(Monster(b.VCat, b.VSid)).Append(T("）", ")"));
        }
        return sb.ToString();
    }

    /// <summary>Monster SIDs by the counted damage of their full-pool kills, largest first.</summary>
    private static int[] KillOrder(Snap s)
    {
        var ko = new int[s.Kills.Length];
        for (int i = 0; i < ko.Length; i++) ko[i] = i;
        Array.Sort(ko, (x, y) => s.Kills[y].FullDealt.CompareTo(s.Kills[x].FullDealt));
        return ko;
    }

    private static string[] KillCells(KillAgg a) => new[]
    {
        Monster(a.Cat, a.Sid),
        N0(a.Kills),
        N0(a.Full),
        a.Full > 0 ? UiLanguage.Number(a.FullPool / a.Full) : "-",
        a.Full > 0 ? UiLanguage.Number(a.FullDealt / a.Full) : "-",
        a.Full > 0 ? Ratio(a.FullDealt, a.FullPool) + T("（最高 ", " (max ") + a.MaxRatio.ToString("0.##", CultureInfo.InvariantCulture) + T("）", ")") : "-",
        Pct(a.OneShot, a.Kills),
        a.OverHits > 0 ? N0(a.OverHits) + T(" 次 · ", " hits · ") + UiLanguage.Number(a.OverSum) : "-",
        // v0.46.1: 死前剩余 - share of the pool still there at death, and in how many of the full kills
        a.Full > 0 ? Pct(a.FullResidual, a.FullPool) + " · " + N0(a.ResidualKills) + "/" + N0(a.Full) + T(" 次", " times") : "-",
    };

    private static string Monster(int cat, int sid) => (cat == 2 ? T("首领 ", "Boss ") : cat == 1 ? T("精英 ", "Elite ") : T("普通 ", "Normal ")) + sid;

    private static string Ratio(long a, long b) =>
        b <= 0 ? "-" : ((double)a / b).ToString("0.00", CultureInfo.InvariantCulture);

    private static string PanelLine(Panel p)
    {
        if (!p.Ok) return null;
        return new StringBuilder(160)
            .Append(T("面板 ", "Weapon stats ")).Append(p.WeaponName ?? (T("武器 ", "Weapon ") + p.WeaponSid)).Append(T("：Att ", " - Att ")).Append(F0(p.Att))
            .Append(" · CrazyEff ").Append(p.Crazy).Append(" · LuckyHit ").Append(p.Lucky).Append(" · Trajectory ").Append(p.Traj)
            .Append(" · AttSpeed ").Append(p.AttSpeed).Append(" · DebuffProb ").Append(p.Debuff).Append(" · ElementType ").Append(p.Elem)
            .Append(" · Level ").Append(p.Level).Append(" · Grade ").Append(p.Grade).ToString();
    }

    private static string Weak(Acc a)
    {
        if (a.Hits == 0) return "-";
        string r = Pct(a.WeakHits, a.Hits);
        if (a.WeakN > 0 && a.NormN > 0 && a.NormSum > 0)
        {
            double ratio = ((double)a.WeakSum / a.WeakN) / ((double)a.NormSum / a.NormN);
            r += " ×" + ratio.ToString("0.00", CultureInfo.InvariantCulture);
        }
        return r;
    }

    private static string Lucky(Acc a)
    {
        // v0.46.1: iLuckyHitEff is a code, not a multiplier (evidence R7) - its distribution by tens, shares under 1 % left out
        if (a.Hits == 0) return "-";
        var sb = new StringBuilder(32);
        long[] g = { a.L0, a.L1, a.L2, a.L3 };
        string[] tag = { "0-9", "1x", "2x", "3x+" };
        for (int i = 0; i < g.Length; i++)
        {
            if (g[i] * 100 < a.Hits) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(tag[i]).Append(':').Append((100.0 * g[i] / a.Hits).ToString("0", CultureInfo.InvariantCulture));
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    private static string Elements(Acc a)
    {
        if (a.Dmg <= 0) return "-";
        var sb = new StringBuilder(24);
        long[] e = { a.E0, a.E1, a.E2, a.E3, a.E4 };
        for (int i = 0; i < e.Length; i++)
        {
            if (e[i] * 20 < a.Dmg) continue;   // under 5 %
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(ElemShort[i]).Append((100.0 * e[i] / a.Dmg).ToString("0", CultureInfo.InvariantCulture));
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    /// <summary>The most common exact single-hit value and its share of the hits; a cap shows up as one value with a large
    /// share. "分散" when no value repeats much (no cap in reach).</summary>
    private static string Common(long v, long c, long hits)
    {
        if (c < 3 || hits <= 0 || c * 20 < hits) return T("分散", "Varied");
        return N0(v) + " ×" + Pct(c, hits);
    }

    private static string Report(Snap s)
    {
        double secs = Secs(s);
        var sb = new StringBuilder(4096);
        sb.Append("# 伤害分析 GRAssist ").Append(BuildInfo.Version).Append(' ')
          .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
          .Append(s.Final ? "（结束：" + s.Reason + "）" : "").Append('\n');
        if (s.All.Packets == 0) return sb.Append("还没有伤害数据。\n").ToString();
        var v = BuildView(s);
        foreach (var h in v.Head) sb.Append(h).Append('\n');
        sb.Append('\n').Append("来源 | 伤害 | 占比 | 秒伤 | 实例 | 实例/秒 | 包 | 平均单发 | 最高单发 | 最高占比 | 最常见单发 | 第二常见 | 弱点率 弱点倍率 | 坚硬率 | 幸运率 平均倍率 | 元素 | 异常率 | 破盾率 | 种类\n");
        var o = Order(s);
        foreach (int i in o)
        {
            var a = s.Rows[i];
            sb.Append(s.Names[i]).Append(" | ").Append(N0(a.Dmg)).Append(" | ").Append(Pct(a.Dmg, s.All.Dmg))
              .Append(" | ").Append(N0((long)(a.Dmg / secs))).Append(" | ").Append(N0(a.Hits)).Append(" | ").Append(F1(a.Hits / secs))
              .Append(" | ").Append(N0(a.Packets)).Append(" | ").Append(N0(a.Hits > 0 ? a.Dmg / a.Hits : 0))
              .Append(" | ").Append(N0(a.MaxHit)).Append(" | ").Append(Pct(a.AtMax, a.Hits))
              .Append(" | ").Append(Common(s.Top1[i], s.Top1Cnt[i], a.Hits)).Append(" | ").Append(Common(s.Top2[i], s.Top2Cnt[i], a.Hits))
              .Append(" | ").Append(Weak(a)).Append(" | ").Append(Pct(a.HardHits, a.Hits)).Append(" | ").Append(Lucky(a))
              .Append(" | ").Append(Elements(a)).Append(" | ").Append(Pct(a.AbnHits, a.Hits)).Append(" | ").Append(Pct(a.ShieldHits, a.Hits))
              .Append(" | ").Append(KindTag[a.Kind]).Append(' ').Append(a.Id).Append(a.Sub != 0 ? "/" + a.Sub : "").Append('\n');
        }
        sb.Append('\n').Append("怪物 | 击杀 | 满血起算 | 平均血量 | 平均计入 | 计入÷血量（最高） | 一击击杀 | 单发超过剩余血量 | 死前剩余（占血量 · 次数） | 未见死亡就消失\n");
        foreach (int k in KillOrder(s))
            sb.Append(string.Join(" | ", KillCells(s.Kills[k]))).Append(" | ").Append(N0(s.Kills[k].Gone)).Append('\n');
        sb.Append('\n').Append("iType 各位计数（命中包）：").Append(Bits(s.TypeBits)).Append('\n');
        sb.Append("命中部位（iType 低 4 位，1 弱点 / 8 坚硬）：").Append(Hist(s.Part)).Append('\n');
        sb.Append("幸运一击取值（iLuckyHitEff，是编码不是倍率，含义未确认；表里「幸运」列按十位分组）：").Append(LuckyHist(s.Lucky)).Append('\n');
        sb.Append("特殊伤害（iExInfo）：").Append(ExtraHist(s.Extra)).Append('\n');
        // v0.47.0: the biggest hits, the cap table and the lucky decode
        sb.Append('\n').Append("怪物秘卷组合（祸福相依）| 命中 | 伤害 | 平均单发 | 最高单发 | 最常见单发 | 封顶占比 | 击杀 | 满血起算 计入÷血量\n");
        foreach (var r in s.RelicRows)
            sb.Append(r.Names).Append(" | ").Append(N0(r.Hits)).Append(" | ").Append(N0(r.Dmg)).Append(" | ").Append(N0(r.Hits > 0 ? r.Dmg / r.Hits : 0))
              .Append(" | ").Append(N0(r.Max)).Append(" | ").Append(Common(r.Top1, r.Top1Cnt, r.Hits)).Append(" | ").Append(Pct(r.Capped, r.Hits))
              .Append(" | ").Append(N0(r.Kills)).Append(" | ").Append(Ratio(r.FullDealt, r.FullPool)).Append('\n');
        sb.Append('\n').Append("最高单发 | 来源 | 元素 | 部位 | 幸运取值 | 落在 | 收包时剩余 | 怪物 | 怪物秘卷 | iType | iExInfo | 合并数 | 攻击者/动作 | 异常 | 破盾 | 距开测\n");
        for (int i = 0; i < s.Big.Length; i++)
        {
            var b = s.Big[i];
            sb.Append(N0(b.Per)).Append(" | ").Append(s.BigNames[i]).Append(" | ").Append(ElemShort[b.Elem]).Append(" | ").Append(PartOf(b.Part))
              .Append(" | ").Append(b.Lucky).Append(" | ").Append(LayerName[b.Layer]).Append(" | ").Append(b.Pool >= 0 ? N0(b.Pool) : "-")
              .Append(" | ").Append(Monster(b.VCat, b.VSid)).Append(" | ").Append(s.BigRelics[i])
              .Append(" | 0x").Append(b.Type.ToString("X", CultureInfo.InvariantCulture))
              .Append(" | 0x").Append(b.Ex.ToString("X", CultureInfo.InvariantCulture)).Append(" | ").Append(b.N)
              .Append(" | ").Append(b.Att).Append('/').Append(b.Act).Append(" | ").Append(b.Abn).Append(" | ").Append(b.Shield)
              .Append(" | ").Append(F1((b.Ms - s.StartMs) / 1000.0)).Append(" 秒\n");
        }
        sb.Append('\n').Append("封顶值 × 元素 × 落在哪层（只列 250 万整数倍或差 1 的单发，按次数）：\n").Append(CapTable(s, 40)).Append('\n');
        sb.Append("幸运取值 → 次数 · 封顶占比 · 未封顶平均单发（普通部位 / 弱点）：\n").Append(LuckyTable(s)).Append('\n');
        string layer = LayerLine(s);
        if (layer != null) sb.Append(layer).Append('\n');
        if (s.Final)
        {
            string build = s.Build;
            if (!string.IsNullOrEmpty(build)) sb.Append('\n').Append("这一次测量时的构筑：\n").Append(build).Append('\n');
        }
        sb.Append("说明：单发 = iHP / 合并命中数；实例 = 命中次数；秒伤、实例/秒按「有伤害的秒数」算；弱点倍率 = 弱点平均单发 / 普通平均单发（只算幸运取值 0–9 的命中，封顶时会偏低）。\n");
        sb.Append("怪物血量 = 生命 + 护甲 + 护盾（PlayerProp 的 HP / Armor / Shield 及其上限）；「计入÷血量」只算从满血打起的击杀，大于 1 说明计入的伤害比怪物的血多（击杀那一下的溢出也算进去了）；");
        sb.Append("「单发超过剩余血量」= 伤害包的 iHP 大于收包时读到的剩余血量；「首击读数」满血 = 收包时这一下还没扣（读数在扣血之前），已扣 = 读数已含这一下。护盾回复、回血会让比值偏高。\n");
        sb.Append("「没经过伤害包就没了的血」= 血量 −（计入 − 溢出）；「死前剩余」= 死亡时最近一次读到的血量减去之后计入的伤害，即一次性消失、没有伤害包的血（斩杀类效果）。");
        sb.Append("血量读数比命中晚一两下时会多算这一两下，所以「次数」只算剩余超过血量 1% 且超过它最大两次单发的击杀。\n");
        return sb.ToString();
    }

    /// <summary>v0.47.0: one line per (cap value, element, layer), most hits first.</summary>
    private static string CapTable(Snap s, int max)
    {
        if (s.Caps == null || s.Caps.Length == 0) return "-";
        var c = (KeyValuePair<long, long>[])s.Caps.Clone();
        Array.Sort(c, (x, y) => y.Value.CompareTo(x.Value));
        var sb = new StringBuilder(512);
        for (int i = 0; i < c.Length && i < max; i++)
        {
            long key = c[i].Key;
            long per = key / 64;
            int elem = (int)(key % 64 / 4), layer = (int)(key % 4);
            sb.Append(N0(per)).Append(" · ").Append(ElemShort[elem]).Append(" · ").Append(LayerName[layer]).Append(" · ")
              .Append(N0(c[i].Value)).Append(" 次\n");
        }
        return sb.ToString();
    }

    private static string CapLog(Snap s, int max)
    {
        if (s.Caps == null || s.Caps.Length == 0) return "-";
        var c = (KeyValuePair<long, long>[])s.Caps.Clone();
        Array.Sort(c, (x, y) => y.Value.CompareTo(x.Value));
        var sb = new StringBuilder(256);
        for (int i = 0; i < c.Length && i < max; i++)
        {
            long key = c[i].Key;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(key / 64).Append('/').Append("nftcx"[(int)(key % 64 / 4)]).Append('/').Append("has?"[(int)(key % 4)])
              .Append(':').Append(c[i].Value);
        }
        return sb.ToString();
    }

    /// <summary>v0.47.0: per lucky code, hits, the capped share and the average uncapped single hit (normal / weak part).</summary>
    private static string LuckyTable(Snap s)
    {
        if (s.LuckyStat == null || s.LuckyStat.Length == 0) return "-";
        var codes = new SortedDictionary<int, (long[] norm, long[] weak)>();
        foreach (var kv in s.LuckyStat)
        {
            int code = kv.Key >> 1;
            codes.TryGetValue(code, out var p);
            if ((kv.Key & 1) == 1) p.weak = kv.Value; else p.norm = kv.Value;
            codes[code] = p;
        }
        var sb = new StringBuilder(512);
        foreach (var kv in codes)
        {
            long hits = (kv.Value.norm?[0] ?? 0) + (kv.Value.weak?[0] ?? 0);
            long capped = (kv.Value.norm?[1] ?? 0) + (kv.Value.weak?[1] ?? 0);
            sb.Append(kv.Key).Append("：").Append(N0(hits)).Append(" 次 · 封顶 ").Append(Pct(capped, hits)).Append(" · ")
              .Append(Avg(kv.Value.norm)).Append(" / ").Append(Avg(kv.Value.weak)).Append('\n');
        }
        return sb.ToString();
    }

    private static string Avg(long[] a) => a == null || a[3] == 0 ? "-" : N0(a[2] / a[3]);

    private static string LuckyLog(Snap s)
    {
        if (s.LuckyStat == null || s.LuckyStat.Length == 0) return "-";
        var c = (KeyValuePair<int, long[]>[])s.LuckyStat.Clone();
        Array.Sort(c, (x, y) => x.Key.CompareTo(y.Key));
        var sb = new StringBuilder(256);
        foreach (var kv in c)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(kv.Key >> 1).Append((kv.Key & 1) == 1 ? "w" : "n").Append(':').Append(kv.Value[0]).Append('/')
              .Append(kv.Value[1]).Append('/').Append(kv.Value[3] > 0 ? kv.Value[2] / kv.Value[3] : 0);
        }
        return sb.ToString();
    }

    private static int Log(Snap s, int lines, string what)
    {
        if (lines >= LogMax) return lines;
        double secs = Secs(s);
        Plugin.Heartbeat("DMG_PROBE", $"{what} wall={F0(Wall(s))}s active={s.ActiveSec}s total={s.All.Dmg} ({DpsMeter.Cn(s.All.Dmg)}) " +
            $"dps={(long)(s.All.Dmg / secs)} hits={s.All.Hits} packets={s.All.Packets} maxHit={s.All.MaxHit}@{Pct(s.All.AtMax, s.All.Hits)} " +
            $"common={s.AllTop1}x{s.AllTop1Cnt} resolved={s.Resolved}/{s.Resolved + s.Unresolved} queryErr={s.QueryErr} dropped={s.Dropped} " +
            $"sources={s.Rows.Length} lines={lines + 1}/{LogMax}");
        lines++;
        var o = Order(s);
        for (int k = 0; k < o.Length && k < LogSources && lines < LogMax; k++, lines++)
        {
            int i = o[k];
            var a = s.Rows[i];
            Plugin.Heartbeat("DMG_PROBE", $"  src {k + 1}/{o.Length} {KindTag[a.Kind]} id={a.Id}{(a.Sub != 0 ? "/" + a.Sub : "")} name='{s.Names[i]}' " +
                $"dmg={a.Dmg} share={Pct(a.Dmg, s.All.Dmg)} hits={a.Hits} packets={a.Packets} avg={(a.Hits > 0 ? a.Dmg / a.Hits : 0)} " +
                $"max={a.MaxHit}@{Pct(a.AtMax, a.Hits)} top1={s.Top1[i]}x{s.Top1Cnt[i]} top2={s.Top2[i]}x{s.Top2Cnt[i]} weak={Weak(a)} " +
                $"hard={Pct(a.HardHits, a.Hits)} lucky={Lucky(a)} elem={Elements(a)} abn={Pct(a.AbnHits, a.Hits)} shield={Pct(a.ShieldHits, a.Hits)}");
        }
        if (lines < LogMax)
        {
            Plugin.Heartbeat("DMG_PROBE", $"  bits type[{Bits(s.TypeBits)}] part[{Hist(s.Part)}] lucky[{LuckyHist(s.Lucky)}] extra[{ExtraHist(s.Extra)}]");
            lines++;
        }
        var ka = s.KillAll;
        if (lines < LogMax)
        {
            Plugin.Heartbeat("DMG_PROBE", $"  kills n={ka.Kills} full={ka.Full} fullPool={ka.FullPool} fullDealt={ka.FullDealt} " +
                $"ratio={Ratio(ka.FullDealt, ka.FullPool)} maxRatio={ka.MaxRatio.ToString("0.##", CultureInfo.InvariantCulture)} " +
                $"oneShot={ka.OneShot} overHits={ka.OverHits} overSum={ka.OverSum} fullOver={ka.FullOver} " +
                $"uncounted={Math.Max(0, ka.FullPool - (ka.FullDealt - ka.FullOver))} residual={ka.FullResidual} residualKills={ka.ResidualKills} " +
                $"vanished={ka.Gone} firstRead[full={s.FirstFull} below={s.FirstBelow}] live={s.Live}");
            lines++;
        }
        // v0.47.0
        if (lines < LogMax)
        {
            Plugin.Heartbeat("DMG_PROBE", $"  layers hpMax={ka.FullHpMax} hpDealt={ka.FullHpDealt} arMax={ka.FullArMax} arDealt={ka.FullArDealt} " +
                $"shMax={ka.FullShMax} shDealt={ka.FullShDealt} hitsOn[hp={s.LayerHits[0]} ar={s.LayerHits[1]} sh={s.LayerHits[2]} ?={s.LayerHits[3]}] " +
                $"caps[{CapLog(s, 16)}] lucky(code n|w:hits/capped/avgUncapped)[{LuckyLog(s)}]");
            lines++;
        }
        for (int i = 0; i < s.Big.Length && i < 5 && lines < LogMax; i++, lines++)
        {
            var b = s.Big[i];
            Plugin.Heartbeat("DMG_PROBE", $"  big {i + 1} per={b.Per} hp={b.Hp} n={b.N} src='{s.BigNames[i]}' elem={b.Elem} part={b.Part} " +
                $"lucky={b.Lucky} layer={b.Layer} pool={b.Pool} victim={b.VSid} cat={b.VCat} type=0x{b.Type:X} ex=0x{b.Ex:X} " +
                $"att={b.Att} act={b.Act} abn={b.Abn} shield={b.Shield} relics='{s.BigRelics[i]}' t={F1((b.Ms - s.StartMs) / 1000.0)}s");
        }
        for (int i = 0; i < s.RelicRows.Length && i < LogSources && lines < LogMax; i++, lines++)
        {
            var r = s.RelicRows[i];
            Plugin.Heartbeat("DMG_PROBE", $"  relic {i + 1}/{s.RelicRows.Length} '{r.Names}' hits={r.Hits} dmg={r.Dmg} avg={(r.Hits > 0 ? r.Dmg / r.Hits : 0)} " +
                $"max={r.Max} top1={r.Top1}x{r.Top1Cnt} capped={Pct(r.Capped, r.Hits)} kills={r.Kills} fullPool={r.FullPool} fullDealt={r.FullDealt} " +
                $"ratio={Ratio(r.FullDealt, r.FullPool)}");
        }
        var ko = KillOrder(s);
        for (int k = 0; k < ko.Length && k < LogSources && lines < LogMax; k++, lines++)
        {
            var a = s.Kills[ko[k]];
            Plugin.Heartbeat("DMG_PROBE", $"  monster {k + 1}/{ko.Length} sid={a.Sid} cat={a.Cat} kills={a.Kills} full={a.Full} " +
                $"avgPool={(a.Full > 0 ? a.FullPool / a.Full : 0)} avgDealt={(a.Full > 0 ? a.FullDealt / a.Full : 0)} " +
                $"ratio={Ratio(a.FullDealt, a.FullPool)} maxRatio={a.MaxRatio.ToString("0.##", CultureInfo.InvariantCulture)} oneShot={a.OneShot} " +
                $"overHits={a.OverHits} overSum={a.OverSum} fullOver={a.FullOver} residual={a.FullResidual} residualKills={a.ResidualKills} vanished={a.Gone}");
        }
        return lines;
    }

    private static string Bits(long[] b)
    {
        var sb = new StringBuilder(64);
        for (int i = 0; i < b.Length; i++)
        {
            if (b[i] == 0) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append('b').Append(i).Append(':').Append(b[i]);
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    private static string Hist(long[] h)
    {
        var sb = new StringBuilder(32);
        for (int i = 0; i < h.Length; i++)
        {
            if (h[i] == 0) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(i).Append(':').Append(h[i]);
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    private static string LuckyHist(KeyValuePair<int, long>[] l)
    {
        if (l == null || l.Length == 0) return "-";
        var c = (KeyValuePair<int, long>[])l.Clone();
        Array.Sort(c, (x, y) => x.Key.CompareTo(y.Key));
        var sb = new StringBuilder(32);
        foreach (var kv in c)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(kv.Key).Append(':').Append(kv.Value);
        }
        return sb.ToString();
    }

    private static string ExtraHist(long[] h)
    {
        var sb = new StringBuilder(32);
        for (int i = 1; i < h.Length; i++)
        {
            if (h[i] == 0) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(i < ExtraKey.Length ? ExtraKey[i] : i.ToString(CultureInfo.InvariantCulture)).Append(':').Append(h[i]);
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    private static string Pct(long a, long b) =>
        b <= 0 ? "-" : (100.0 * a / b).ToString(a * 10 < b ? "0.#" : "0", CultureInfo.InvariantCulture) + "%";

    private static string N0(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
    private static string F0(double v) => v.ToString("0", CultureInfo.InvariantCulture);
    private static string F1(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
}

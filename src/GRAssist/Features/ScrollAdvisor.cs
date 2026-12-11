using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.48.0 — 刷伤助手 (user: 「把1~5全做了」 = §6 of GRMod/刷总伤害/伤害模型与刷伤害路线.md: 秘卷候选标注, 怪物秘卷候选标注,
/// 测量自动分段, 刷伤状态栏, 自动丢弃不适用的秘卷). Evidence: docs/evidence/farm-assist-evidence.md. This file is the read-only
/// part the other four lean on (main thread only):
/// <list type="bullet">
/// <item><description>a total-damage rating for hero scrolls and monster relics (<see cref="HeroRates"/> / <see cref="MonsterRates"/>,
/// from relicdata / monsterrelicdata and §2 of the model doc: once every hit is capped, what matters is hits, uptime and
/// element match, not damage text);</description></item>
/// <item><description>the 灵气连接 a scroll would advance (SuitInfoManager.TeamerSuitDict[hero].AllSuit, the 构筑数据 read, evidence B11);</description></item>
/// <item><description>the candidates on screen (evidence F1-F6): 祸福相依's choose panel (MonsterRelicManager.monsterRelicDict[panelIndex];
/// each entry's relicID is the HERO scroll, the monster gets MonsterRelicData.GetMonsterRelicID(relicID) = the row whose
/// HeroRelicID is it), the 行脚商 (WarShopManager.ShopItemDict, goods type ShopGoodsDefine.GOODS_TYPE_RELIC) and the scroll
/// choose panels (PCChooseRelicPanel_Logic.rvObjLst / PCRelicChoosePanel_Logic.chooseItemObjects) - shown when the
/// CUIManager registry has their form enabled, the read Plugin.ShopTick already makes every frame;</description></item>
/// <item><description>the ESP tags on scroll drops and enemies, and the verdict RecycleFeature's 自动丢弃 asks (<see cref="Verdict"/>).</description></item>
/// </list>
/// Nothing here writes game state or sends anything; the only writes are the mod's own discard / keep lists (panel buttons).
/// </summary>
internal static class ScrollAdvisor
{
    internal enum Kind : byte { None = 0, Good = 1, Harmless = 2, Bad = 3 }

    private readonly struct Rate
    {
        public readonly Kind K;
        public readonly string Why;
        public readonly string Tag;   // the short ESP word for a monster relic ("" = none)
        public Rate(Kind k, string why, string tag = "") { K = k; Why = why; Tag = tag; }
    }

    // ---- ratings (relicdata / monsterrelicdata 26318253; model doc §2) ------------------------------------------

    /// <summary>Hero scrolls. Good = more hits / fire time / extra counted hits; Harmless = the damage it costs is cut before
    /// the cap; Bad = fewer hits, more reloads, less element procs or more running. Unlisted = no effect on the counter.</summary>
    private static readonly Dictionary<int, Rate> HeroRates = new()
    {
        [5802] = new(Kind.Good, "封顶后每条弹道多打一次"),
        [5828] = new(Kind.Good, "触发元素异常时多打一次"),
        [5820] = new(Kind.Good, "每 2 秒多一次爆炸伤害"),
        [5863] = new(Kind.Good, "换弹时范围多次伤害"),
        [5884] = new(Kind.Good, "进关 40 秒射速 +40%"),
        [5715] = new(Kind.Good, "异常扩散，元素弹夹多触发"),
        [5741] = new(Kind.Good, "切枪必触发异常"),
        [5752] = new(Kind.Good, "每 6 秒范围脉冲多一次命中"),
        [5779] = new(Kind.Good, "每 6 秒范围脉冲多一次命中"),
        [5780] = new(Kind.Good, "每 6 秒范围脉冲多一次命中"),
        [5735] = new(Kind.Good, "少换弹，开火时间更长"),
        [5736] = new(Kind.Good, "少换弹，开火时间更长"),
        [5747] = new(Kind.Good, "击杀后不耗弹"),
        [5728] = new(Kind.Good, "携弹翻倍，少断弹"),
        [5709] = new(Kind.Good, "捡弹直接进弹夹"),
        [5789] = new(Kind.Good, "持续补弹夹"),
        [5792] = new(Kind.Good, "切枪补满弹夹"),
        [5793] = new(Kind.Good, "冲刺补满弹夹"),
        [5762] = new(Kind.Good, "弹药统一，少断弹"),
        [5778] = new(Kind.Good, "移动回弹"),

        [5767] = new(Kind.Harmless, "降的伤害在封顶前，封顶时不影响计入"),
        [5965] = new(Kind.Harmless, "单人降伤在封顶前，封顶时不影响"),
        [5953] = new(Kind.Harmless, "对精英降伤在封顶前，封顶时不影响"),
        [5939] = new(Kind.Harmless, "对盾甲降伤在封顶前，封顶时不影响"),
        [5720] = new(Kind.Harmless, "未暴击减半，原始伤害够高时不影响"),
        [5920] = new(Kind.Harmless, "暴击倍率降低，封顶时不影响"),
        [5865] = new(Kind.Harmless, "技能降伤在封顶前，封顶时不影响"),

        [5951] = new(Kind.Bad, "15% 的弹道只打 1 点，直接少计入"),
        [5952] = new(Kind.Bad, "随机少子弹，多换弹"),
        [5909] = new(Kind.Bad, "弹夹变小，多换弹"),
        [5935] = new(Kind.Bad, "换弹多耗弹"),
        [5928] = new(Kind.Bad, "携弹变少"),
        [5758] = new(Kind.Bad, "一半几率耗双倍弹"),
        [5817] = new(Kind.Bad, "每发多耗一发备弹"),
        [5852] = new(Kind.Bad, "额外扣弹药"),
        [5853] = new(Kind.Bad, "额外扣弹药"),
        [5854] = new(Kind.Bad, "额外扣弹药"),
        [5857] = new(Kind.Bad, "换弹后持续扣弹夹"),
        [5915] = new(Kind.Bad, "元素异常几率大降"),
        [5707] = new(Kind.Bad, "不能自动换弹，空弹夹射击扣血"),
        [5954] = new(Kind.Bad, "移速降低，跑图更久"),
        [5968] = new(Kind.Bad, "移速降低，跑图更久"),
        [5929] = new(Kind.Bad, "移速降低，跑图更久"),
    };

    /// <summary>Monster relics (祸福相依). Good = the monster absorbs more counted hits (更多血、复活、回血、受伤增加、锁伤 / 鞭尸);
    /// Bad = hits that do not count (免伤), less HP to absorb them (少血: a level yields its monsters' HP, counted ÷ HP ≈ 1 live
    /// 2026-11-02), fewer hits from you, or damage taken cut (if that cut is applied after the cap - not measured yet);
    /// Harmless = measured not to touch the capped value (v0.48.1: 25746, model doc §1.4).</summary>
    private static readonly Dictionary<int, Rate> MonsterRates = new()
    {
        [25734] = new(Kind.Good, "每次扣血不超过 14%，至少挨 8 下（锁伤）", "锁伤"),
        [25705] = new(Kind.Good, "锁 1 点血 1 秒，每挨一下回 10%（鞭尸）", "鞭尸"),
        [25716] = new(Kind.Good, "多一次重生", "多一命"),
        [25717] = new(Kind.Good, "血量 +50%，受到伤害 +50%", "易伤"),
        [25703] = new(Kind.Good, "盾甲翻倍，总血量变多", "利刷"),
        [25704] = new(Kind.Good, "盾甲转成血并回血", "利刷"),
        [25726] = new(Kind.Good, "同区每死一只，血和盾甲 +2.5%", "利刷"),
        [25764] = new(Kind.Good, "死后给其它怪回 20% 血", "利刷"),
        [25806] = new(Kind.Good, "持续回血", "利刷"),
        [25821] = new(Kind.Good, "受伤后回血", "利刷"),
        [25795] = new(Kind.Good, "一直燃烧并回血", "利刷"),
        [25823] = new(Kind.Good, "召唤更多怪", "利刷"),
        [25787] = new(Kind.Good, "盾甲破碎后回 40%", "利刷"),
        [25750] = new(Kind.Good, "定时回盾甲", "利刷"),
        [25733] = new(Kind.Good, "攻击时回盾甲", "利刷"),
        [25946] = new(Kind.Good, "掉血后受伤增加", "易伤"),
        [25929] = new(Kind.Good, "10 米内受伤翻倍", "易伤"),
        [25790] = new(Kind.Good, "攻击后可能回血", "利刷"),
        [25794] = new(Kind.Good, "受伤后回血", "利刷"),

        [25769] = new(Kind.Bad, "每次攻击后免疫伤害 0.5 秒", "免伤"),
        [25784] = new(Kind.Bad, "25% 几率免疫伤害", "免伤"),
        [25798] = new(Kind.Bad, "每 3 次攻击免疫 1 秒", "免伤"),
        [25749] = new(Kind.Bad, "挡下一次伤害并免疫 1 秒", "免伤"),
        [25827] = new(Kind.Bad, "护盾挡技能伤害", "挡技能"),
        [25950] = new(Kind.Bad, "初始血量只有一半到九成", "少血"),
        [25964] = new(Kind.Bad, "怪越少越弱", "少血"),
        [25738] = new(Kind.Bad, "生命上限 −50%，这只怪能计入的伤害少一半", "少血"),
        [25748] = new(Kind.Bad, "打中你后弹夹 −25%，多换弹少命中", "少弹"),
        [25833] = new(Kind.Bad, "打中你后主武器每层降 1 级、最多 8 层（是否掉出封顶待测）", "降级"),
        [25702] = new(Kind.Bad, "15 米外受伤减半（是否影响封顶后待测）", "减伤"),
        [25743] = new(Kind.Bad, "受伤 −20%（是否影响封顶后待测）", "减伤"),
        [25746] = new(Kind.Harmless, "掉血后减伤，实测在封顶之前，封顶时不影响计入"),
        [25773] = new(Kind.Bad, "有盾甲时受伤 −30%（是否影响封顶后待测）", "减伤"),
        [25781] = new(Kind.Bad, "火焰伤害 −30%（是否影响封顶后待测）", "减伤"),
        [25782] = new(Kind.Bad, "雷电伤害 −30%（是否影响封顶后待测）", "减伤"),
        [25783] = new(Kind.Bad, "腐蚀伤害 −30%（是否影响封顶后待测）", "减伤"),
        [25796] = new(Kind.Bad, "受伤 −20%（是否影响封顶后待测）", "减伤"),
        [25805] = new(Kind.Bad, "受伤略减（是否影响封顶后待测）", "减伤"),
        [25825] = new(Kind.Bad, "受伤后减伤 30%（是否影响封顶后待测）", "减伤"),
    };

    private static readonly string[] KindWord = { "", "推荐", "封顶无害", "不建议" };
    private static readonly string[] MonsterWord = { "中性", "有利", "无影响", "有害" };

    internal const uint ColGood = 0xFF66FF66, ColBad = 0xFF6666FF, ColHarmless = 0xFFFFCC88, ColNone = 0xE0FFFFFF;

    internal static Kind HeroKind(int sid, out string why)
    {
        if (HeroRates.TryGetValue(sid, out var r)) { why = r.Why; return r.K; }
        why = null;
        return Kind.None;
    }

    internal static Kind MonsterKind(int mid, out string why, out string tag)
    {
        if (MonsterRates.TryGetValue(mid, out var r)) { why = r.Why; tag = r.Tag; return r.K; }
        why = null; tag = "";
        return Kind.None;
    }

    internal static uint ColorOf(Kind k) => k switch
    {
        Kind.Good => ColGood,
        Kind.Bad => ColBad,
        Kind.Harmless => ColHarmless,
        _ => ColNone,
    };

    // ---- names -----------------------------------------------------------------------------------------------

    internal static string Name(int sid) => BuildProbe.RelicName(sid) ?? ("秘卷 " + sid.ToString(CultureInfo.InvariantCulture));

    internal static string MonsterName(int mid) => BuildProbe.MonsterRelicName(mid) ?? ("怪物秘卷 " + mid.ToString(CultureInfo.InvariantCulture));

    private static readonly Dictionary<int, int> _monsterOf = new();   // hero scroll -> monster relic (0 = none)
    private static bool _monsterMapOk;

    /// <summary>Evidence F2: the monster relic a hero scroll brings in 祸福相依 = the monsterrelicdata row whose HeroRelicID is it
    /// (what MonsterRelicData.GetMonsterRelicID returns). Built once from the game's table; until then sid + 20000, which holds
    /// for every row of the 26318253 table.</summary>
    internal static int MonsterOf(int sid)
    {
        if (!_monsterMapOk)
        {
            try
            {
                var d = BuildProbe.MonsterRelicRows;
                if (d != null)
                {
                    foreach (var kv in d)
                        if (kv.Value != null && kv.Value.HeroRelicID > 0) _monsterOf[kv.Value.HeroRelicID] = kv.Key;
                    _monsterMapOk = _monsterOf.Count > 0;
                }
            }
            catch { }
        }
        if (_monsterOf.TryGetValue(sid, out int m)) return m;
        return _monsterMapOk ? 0 : MonsterRates.ContainsKey(sid + 20000) ? sid + 20000 : 0;
    }

    // ---- 灵气连接: what a scroll would add ------------------------------------------------------------------------

    private static readonly Dictionary<int, string> _suitHint = new();   // scroll sid -> "灵气「X」还差 N" / "灵气「X」凑齐"
    private static long _suitNext;
    private const long SuitMs = 1000;

    /// <summary>The best 灵气连接 hint for a scroll: a not-yet-active suit whose unmet SUIT_RELIC condition it is, among the suits
    /// that already have a condition met (or that it would complete). Null = none.</summary>
    internal static string SuitHint(int sid) => _suitHint.TryGetValue(sid, out var s) ? s : null;

    private static void RefreshSuits()
    {
        _suitHint.Clear();
        int hero = 0;
        try { hero = global::HeroCtrlMgr.HeroID; } catch { }
        var best = new Dictionary<int, (int miss, int met, string text)>();
        try
        {
            var tsd = global::UIScript.SuitInfoManager.m_instance?.TeamerSuitDict;
            if (tsd == null || !tsd.ContainsKey(hero)) return;
            var all = tsd[hero]?.AllSuit;
            if (all == null) return;
            foreach (var kv in all)
            {
                var o = kv.Value;
                if (o == null || (int)o.activeState == 2) continue;
                var conds = o.Conditions;
                if (conds == null) continue;
                var table = BuildProbe.SuitConditions(o.SID);
                int need = Math.Max(o.NeedConditionCount, 1);
                foreach (var ck in conds)
                {
                    var c = ck.Value;
                    if (c == null || c.Meet != 0 || c.SID <= 0) continue;
                    if (!IsRelicCondition(table, ck.Key, c.SID)) continue;
                    int miss = Math.Max(0, need - o.curMeetNum - 1);
                    if (o.curMeetNum <= 0 && miss > 0) continue;   // a suit nothing has started is no hint
                    string name = BuildProbe.SuitNameOf(o.SID) ?? ("套装 " + o.SID.ToString(CultureInfo.InvariantCulture));
                    string text = miss == 0 ? "灵气「" + name + "」凑齐" : "灵气「" + name + "」还差 " + miss.ToString(CultureInfo.InvariantCulture);
                    if (!best.TryGetValue(c.SID, out var b) || miss < b.miss || (miss == b.miss && o.curMeetNum > b.met))
                        best[c.SID] = (miss, o.curMeetNum, text);
                }
            }
        }
        catch { }
        foreach (var kv in best) _suitHint[kv.Key] = kv.Value.text;
    }

    /// <summary>A suit condition that is a scroll: the table row says SUIT_RELIC (the game's own type); without the table, only
    /// SIDs in the scroll range count.</summary>
    private static bool IsRelicCondition(Il2CppSystem.Collections.Generic.Dictionary<int, global::DataHelper.SuitConditionInfo> table,
                                         int key, int sid)
    {
        try
        {
            if (table != null && table.ContainsKey(key) && table[key] != null)
                return table[key].ConType == "SUIT_RELIC";
        }
        catch { }
        return sid >= 5000 && sid < 20000;
    }

    // ---- the verdict for one scroll ------------------------------------------------------------------------------

    /// <summary>The short tag the ESP and the lists show for a scroll: its rating word and the suit hint.</summary>
    internal static string Tag(int sid)
    {
        var k = HeroKind(sid, out _);
        string suit = SuitHint(sid);
        if (k == Kind.None && suit == null) return "";
        var sb = new StringBuilder(24);
        if (k != Kind.None) sb.Append('·').Append(KindWord[(int)k]);
        if (suit != null) sb.Append('·').Append(suit);
        return sb.ToString();
    }

    /// <summary>
    /// 自动丢弃 (Misc/AutoDiscardScrolls): should this scroll drop be recycled for you? Order: your keep list; the owned state
    /// the game's own tip shows (RecycleFeature.OwnedGrade, scroll-recycle-evidence §1.3) - a duplicate you cannot pick
    /// (CheckRelicCanGet false) goes with Misc/AutoDiscardOwned, 已拥有普通版 (an upgrade) never goes; then your discard list;
    /// then, with Misc/AutoDiscardBad, the 不建议 rating; a scroll that advances a 灵气连接 stays with Misc/AutoDiscardKeepSuit.
    /// The game's own CheckCanRecovery is asked by the caller. <paramref name="why"/> is the log word.
    /// </summary>
    internal static bool Verdict(int sid, int level, out string why)
    {
        try
        {
            if (sid <= 0) { why = "unreadable"; return false; }
            if (Keep.Contains(sid)) { why = "keep-list"; return false; }
            int grade = RecycleFeature.OwnedGrade(sid);
            if (grade < 0) { why = "unreadable"; return false; }
            if (grade == 2 || (grade == 1 && level == 1))
            {
                if (!Settings.AutoDiscardOwned.Value) { why = "owned-kept"; return false; }
                if (global::Relic.RelicManager.CheckRelicCanGet(sid, level)) { why = "owned-can-get"; return false; }
                why = "owned";
                return true;
            }
            if (grade == 1 && level == 2) { why = "upgrade"; return false; }
            bool listed = Drop.Contains(sid);
            if (!listed)
            {
                if (!Settings.AutoDiscardBad.Value) { why = "not-listed"; return false; }
                if (HeroKind(sid, out _) != Kind.Bad) { why = "not-bad"; return false; }
            }
            if (Settings.AutoDiscardKeepSuit.Value && SuitHint(sid) != null) { why = "suit"; return false; }
            why = listed ? "drop-list" : "bad";
            return true;
        }
        catch { why = "unreadable"; return false; }
    }

    // ---- the mod's own discard / keep lists (Misc/AutoDiscardIds, Misc/AutoDiscardKeepIds) -----------------------

    private static string _dropText, _keepText;
    private static HashSet<int> _drop = new(), _keep = new();

    private static HashSet<int> Drop => Parsed(Settings.AutoDiscardIds.Value, ref _dropText, ref _drop);
    private static HashSet<int> Keep => Parsed(Settings.AutoDiscardKeepIds.Value, ref _keepText, ref _keep);

    internal static bool InDropList(int sid) => Drop.Contains(sid);
    internal static bool InKeepList(int sid) => Keep.Contains(sid);

    private static HashSet<int> Parsed(string text, ref string last, ref HashSet<int> set)
    {
        text ??= "";
        if (text == last) return set;
        var s = new HashSet<int>();
        foreach (var part in text.Split(new[] { ',', '，', ' ', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > 0) s.Add(v);
        last = text;
        set = s;
        return s;
    }

    /// <summary>The panel's buttons (main thread, ImGuiUi.ApplyPending): "drop:SID" / "keep:SID" / "clear:SID".</summary>
    internal static void ApplyListAction(string action)
    {
        int c = action.IndexOf(':');
        if (c < 0 || !int.TryParse(action.Substring(c + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sid) || sid <= 0) return;
        string verb = action.Substring(0, c);
        var drop = new HashSet<int>(Drop);
        var keep = new HashSet<int>(Keep);
        drop.Remove(sid);
        keep.Remove(sid);
        if (verb == "drop") drop.Add(sid);
        else if (verb == "keep") keep.Add(sid);
        Settings.AutoDiscardIds.Value = Join(drop);
        Settings.AutoDiscardKeepIds.Value = Join(keep);
        Plugin.Heartbeat("SCROLL_LIST", $"{verb} sid={sid} name={Name(sid)} drop=[{Settings.AutoDiscardIds.Value}] keep=[{Settings.AutoDiscardKeepIds.Value}]");
        _groundNext = 0;   // the list shows the change at once
    }

    private static string Join(HashSet<int> s)
    {
        var l = new List<int>(s);
        l.Sort();
        return string.Join(",", l);
    }

    // ---- ESP tags (main thread, EspFeature) --------------------------------------------------------------------

    private struct Cached { public string Tag; public long Until; public int Sid; }
    private static readonly Dictionary<int, Cached> _dropTags = new(), _enemyTags = new();
    private static int _tagEpoch = -1;
    private const long TagMs = 1000, EnemyTagMs = 2000;

    /// <summary>The suffix the ESP adds to a label: a scroll drop's rating / suit / 将丢弃, an enemy's monster-relic words.</summary>
    internal static string LabelTag(global::NewPlayerObject o, EspCategory cat)
    {
        if (cat != EspCategory.Drop && cat != EspCategory.Enemy) return "";
        try
        {
            if (!Settings.Enabled.Value || o == null) return "";
            if (_tagEpoch != Plugin.LevelEpoch) { _tagEpoch = Plugin.LevelEpoch; _dropTags.Clear(); _enemyTags.Clear(); }
            long now = Environment.TickCount64;
            int id = o.ObjectID;
            if (cat == EspCategory.Drop)
            {
                if (!Settings.ScrollHints.Value) return "";
                int ft = (int)o.FightType;
                if (ft != EspTables.FIGHTTYPE_NWARRIOR_DROP_RELIC && ft != EspTables.FIGHTTYPE_NWARRIOR_DROP_RELIC_CURSE) return "";
                if (_dropTags.TryGetValue(id, out var c) && now < c.Until) return c.Tag;
                var drop = o.DropOPCom;
                int sid = drop != null ? drop.DropFirstItemSID : 0;
                int level = drop != null ? drop.ItemLevel : 1;
                string tag = sid > 0 ? Tag(sid) : "";
                if (sid > 0 && Settings.AutoDiscardScrolls.Value && Verdict(sid, level, out _)) tag += "·将丢弃";
                if (_dropTags.Count > 512) _dropTags.Clear();
                _dropTags[id] = new Cached { Tag = tag, Until = now + TagMs, Sid = sid };
                return tag;
            }
            if (cat == EspCategory.Enemy)
            {
                if (!Settings.MonsterRelicHints.Value) return "";
                if (_enemyTags.TryGetValue(id, out var c) && now < c.Until) return c.Tag;
                string tag = EnemyTag(o);
                if (_enemyTags.Count > 512) _enemyTags.Clear();
                _enemyTags[id] = new Cached { Tag = tag, Until = now + EnemyTagMs };
                return tag;
            }
        }
        catch { }
        return "";
    }

    /// <summary>The monster relics on an enemy (BloodBarCom.monsterRelicDict, evidence B15) as short words: 锁伤 / 鞭尸 / 多一命 /
    /// 易伤 / 利刷 for the ones that let it absorb more counted hits, 免伤 / 减伤 … for the ones that do not.</summary>
    private static string EnemyTag(global::NewPlayerObject o)
    {
        var d = o.BloodBarCom?.monsterRelicDict;
        if (d == null || d.Count == 0) return "";
        var sb = new StringBuilder(16);
        int n = 0;
        foreach (var kv in d)
        {
            MonsterKind(kv.Key, out _, out string tag);
            if (tag.Length == 0 || sb.ToString().Contains(tag)) continue;
            sb.Append('·').Append(tag);
            if (++n >= 3) break;
        }
        return sb.ToString();
    }

    // ---- candidates on screen (main thread, 4 Hz) -----------------------------------------------------------------

    internal sealed class Line
    {
        public string Text;
        public uint Col;
        public int Sid;
    }

    internal sealed class Overlay
    {
        public string Title;
        public Line[] Lines;
    }

    /// <summary>What the candidate box draws (render thread); null = no candidate panel open.</summary>
    internal static volatile Overlay Current;

    /// <summary>The scroll drops on the map with their tag and the 自动丢弃 verdict (render thread, the panel list).</summary>
    internal static volatile Line[] Ground = Array.Empty<Line>();

    private static long _next, _groundNext;
    private const long CandMs = 250, GroundMs = 500;
    private static string _lastSig;
    private static int _hintLines, _panelLines;
    private const int HintLineCap = 200, PanelLineCap = 60;
    private static readonly Dictionary<string, int> _panelKind = new();   // registry UIName -> 1 choose-logic, 2 relic-choose-logic, 0 none
    private static readonly HashSet<string> _panelLogged = new();        // v0.48.1: "name|kind" already logged (kept across levels)
    private static int _panelEpoch = -1;

    /// <summary>Once per frame from Plugin.Drive (main thread).</summary>
    public static void Tick()
    {
        try
        {
            if (!Settings.Enabled.Value) { Current = null; return; }
            long now = Environment.TickCount64;
            if (now >= _suitNext && Plugin.InLevel && (Settings.ScrollHints.Value || Settings.AutoDiscardScrolls.Value))
            {
                _suitNext = now + SuitMs;
                RefreshSuits();
            }
            if (now >= _next)
            {
                _next = now + CandMs;
                Current = Settings.ScrollHints.Value || Settings.MonsterRelicHints.Value ? ReadCandidates() : null;
            }
            if (now >= _groundNext)
            {
                _groundNext = now + GroundMs;
                Ground = Plugin.InLevel && (Plugin.MenuOpen || Settings.AutoDiscardScrolls.Value) && Settings.ScrollHints.Value
                    ? ReadGround() : Array.Empty<Line>();
            }
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("SCROLL_HINT_ERR", "tick " + e.GetType().Name + ": " + e.Message, 10.0); }
    }

    private struct Cand { public int Sid, Level, Monster; }

    private static Overlay ReadCandidates()
    {
        var list = new List<Cand>(8);
        string src = null;
        var panels = SafeRegistry();
        if (panels != null)
        {
            if (Plugin.LevelEpoch != _panelEpoch) { _panelEpoch = Plugin.LevelEpoch; _panelKind.Clear(); }
            // F1-F3: 祸福相依 - the form MonsterRelicManager.AddChoose named, its list for the current menu index
            string monsterPanel = null;
            try { monsterPanel = global::UIScript.MonsterRelicManager.ChooseRelicPanel; } catch { }
            if (!string.IsNullOrEmpty(monsterPanel) && Shown(panels, monsterPanel))
            {
                try
                {
                    int idx = global::UIScript.MonsterRelicManager.panelIndex;
                    var d = global::UIScript.MonsterRelicManager.monsterRelicDict;
                    if (d != null && d.ContainsKey(idx))
                    {
                        var rl = d[idx];
                        if (rl != null)
                            for (int i = 0; i < rl.Count && i < 12; i++)
                            {
                                var m = rl[i];
                                if (m == null || m.relicID <= 0) continue;
                                list.Add(new Cand { Sid = m.relicID, Level = Math.Max(1, m.relicLevel), Monster = MonsterOf(m.relicID) });
                            }
                    }
                }
                catch { }
                if (list.Count > 0) src = "祸福相依";
            }
            // F4: the 行脚商
            if (list.Count == 0 && Plugin.ShopVisible && Plugin.ShopName.IndexOf("warshop", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                ReadShop(list);
                if (list.Count > 0) src = "行脚商";
            }
            // F5/F6: the scroll choose panels (神秘宝箱 / 三选一 …), found once per form name
            if (list.Count == 0)
            {
                foreach (var entry in panels)
                {
                    var tr = entry.Value;
                    if (tr == null || !tr.gameObject.activeInHierarchy) continue;
                    string name = entry.Key ?? "";
                    if (name == monsterPanel) continue;
                    if (!_panelKind.TryGetValue(name, out int kind))
                    {
                        kind = PanelKind(tr);
                        _panelKind[name] = kind;
                        // the kinds are re-read every level (forms may be rebuilt), the log line only for a new name or kind
                        if (_panelLines < PanelLineCap && _panelLogged.Add(name + "|" + kind.ToString(CultureInfo.InvariantCulture)))
                        {
                            _panelLines++;
                            Plugin.Heartbeat("SCROLL_HINT", $"panel name='{name}' kind={kind} lines={_panelLines}/{PanelLineCap}");
                        }
                    }
                    if (kind == 0) continue;
                    ReadChoosePanel(tr, kind, list);
                    if (list.Count > 0) { src = "选秘卷"; break; }
                }
            }
        }
        if (list.Count == 0) { _lastSig = null; return null; }

        var lines = new Line[list.Count];
        var sig = new StringBuilder(64).Append(src).Append(':');
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            lines[i] = CandLine(i + 1, c, src == "祸福相依");
            sig.Append(c.Sid).Append('/').Append(c.Monster).Append(',');
        }
        string s = sig.ToString();
        if (s != _lastSig)
        {
            _lastSig = s;
            if (_hintLines < HintLineCap)
            {
                _hintLines++;
                var log = new StringBuilder(256);
                foreach (var c in list)
                {
                    var k = HeroKind(c.Sid, out _);
                    var mk = c.Monster > 0 ? MonsterKind(c.Monster, out _, out _) : Kind.None;
                    log.Append(c.Sid).Append(':').Append(Name(c.Sid)).Append(":lv").Append(c.Level).Append(':').Append((int)k);
                    if (c.Monster > 0) log.Append(":m").Append(c.Monster).Append(':').Append((int)mk);
                    log.Append(' ');
                }
                Plugin.Heartbeat("SCROLL_HINT", $"candidates src={src} n={list.Count} [{log.ToString().TrimEnd()}] lines={_hintLines}/{HintLineCap}");
            }
        }
        return new Overlay { Title = "秘卷候选（模组标注）· " + src, Lines = lines };
    }

    private static Line CandLine(int n, Cand c, bool monster)
    {
        var k = HeroKind(c.Sid, out string why);
        var sb = new StringBuilder(96);
        sb.Append(n.ToString(CultureInfo.InvariantCulture)).Append(". ").Append(Name(c.Sid));
        if (c.Level >= 2) sb.Append("（强化）");
        if (Settings.ScrollHints.Value)
        {
            if (k != Kind.None) sb.Append(" · ").Append(KindWord[(int)k]).Append("：").Append(why);
            string suit = SuitHint(c.Sid);
            if (suit != null) sb.Append(" · ").Append(suit);
            int grade = RecycleFeature.OwnedGrade(c.Sid);
            if (grade == 2 || (grade == 1 && c.Level == 1)) sb.Append(" · 已拥有");
        }
        uint col = ColorOf(Settings.ScrollHints.Value ? k : Kind.None);
        if (monster && c.Monster > 0 && Settings.MonsterRelicHints.Value)
        {
            var mk = MonsterKind(c.Monster, out string mwhy, out _);
            sb.Append(" · 怪：").Append(MonsterName(c.Monster)).Append('（').Append(MonsterWord[(int)mk]);
            if (mwhy != null) sb.Append("：").Append(mwhy);
            sb.Append('）');
            if (mk != Kind.None) col = ColorOf(mk);   // in 祸福相依 the monster side decides the colour
        }
        return new Line { Text = sb.ToString(), Col = col, Sid = c.Sid };
    }

    /// <summary>F4: the shop's goods (WarShopManager.ShopItemDict); a scroll is goods type ShopGoodsDefine.GOODS_TYPE_RELIC and its
    /// item SID is the SID getter (PropertyDict["SID"]), falling back to the goods row's Sid.</summary>
    private static void ReadShop(List<Cand> list)
    {
        try
        {
            int relicType = global::ShopGoodsDefine.GOODS_TYPE_RELIC;
            var d = global::WarShopManager.ShopItemDict;
            if (d == null) return;
            foreach (var kv in d)
            {
                var g = kv.Value;
                if (g == null || g.GoodStype != relicType || g.IsSellOut) continue;
                int sid = 0;
                try { sid = g.SID; } catch { }
                if (sid <= 0 || BuildProbe.RelicName(sid) == null) sid = g.Sid;
                if (sid <= 0) continue;
                int level = 1;
                try { level = Math.Max(1, g.Grade); } catch { }
                list.Add(new Cand { Sid = sid, Level = level });
                if (list.Count >= 12) break;
            }
        }
        catch { }
    }

    /// <summary>F5/F6: which scroll choose logic (if any) an enabled form carries.</summary>
    private static int PanelKind(Transform tr)
    {
        try
        {
            if (tr.GetComponentInChildren(Il2CppInterop.Runtime.Il2CppType.Of<global::UIScript.PCChooseRelicPanel_Logic>(), true) != null) return 1;
            if (tr.GetComponentInChildren(Il2CppInterop.Runtime.Il2CppType.Of<global::UIScript.PCRelicChoosePanel_Logic>(), true) != null) return 2;
        }
        catch { }
        return 0;
    }

    private static void ReadChoosePanel(Transform tr, int kind, List<Cand> list)
    {
        try
        {
            if (kind == 1)
            {
                var p = tr.GetComponentInChildren(Il2CppInterop.Runtime.Il2CppType.Of<global::UIScript.PCChooseRelicPanel_Logic>(), true)
                          ?.TryCast<global::UIScript.PCChooseRelicPanel_Logic>();
                var l = p?.rvObjLst;
                if (l == null) return;
                for (int i = 0; i < l.Count && list.Count < 12; i++)
                {
                    var r = l[i]?.m_RelicObj;
                    if (r == null || r.RelicID <= 0) continue;
                    list.Add(new Cand { Sid = r.RelicID, Level = Math.Max(1, l[i].curGrade) });
                }
            }
            else if (kind == 2)
            {
                var p = tr.GetComponentInChildren(Il2CppInterop.Runtime.Il2CppType.Of<global::UIScript.PCRelicChoosePanel_Logic>(), true)
                          ?.TryCast<global::UIScript.PCRelicChoosePanel_Logic>();
                var l = p?.chooseItemObjects;
                if (l == null) return;
                for (int i = 0; i < l.Count && list.Count < 12; i++)
                {
                    var c = l[i];
                    if (c == null || c.ItemSID <= 0) continue;
                    list.Add(new Cand { Sid = c.ItemSID, Level = Math.Max(1, c.CurGrade) });
                }
            }
        }
        catch { }
    }

    private static Il2CppSystem.Collections.Generic.Dictionary<string, Transform> SafeRegistry()
    {
        try { return UI.CUIManagerInstance.Instance?.DictAllUITransform; }
        catch { return null; }
    }

    private static bool Shown(Il2CppSystem.Collections.Generic.Dictionary<string, Transform> panels, string name)
    {
        try
        {
            if (!panels.ContainsKey(name)) return false;
            var t = panels[name];
            return t != null && t.gameObject.activeInHierarchy;
        }
        catch { return false; }
    }

    // ---- scroll drops on the map (main thread, 2 Hz while the menu is open or 自动丢弃 is on) ----------------------

    private static Line[] ReadGround()
    {
        var rows = new List<Line>(8);
        try
        {
            var dict = global::NewPlayerManager.PlayerDict;
            if (dict == null) return Array.Empty<Line>();
            foreach (var kv in dict)
            {
                var o = kv.Value;
                if (o == null) continue;
                int ft;
                try { ft = (int)o.FightType; } catch { continue; }
                if (ft != EspTables.FIGHTTYPE_NWARRIOR_DROP_RELIC && ft != EspTables.FIGHTTYPE_NWARRIOR_DROP_RELIC_CURSE) continue;
                int sid = 0, level = 1;
                try
                {
                    if (o.IsHide) continue;
                    var drop = o.DropOPCom;
                    if (drop == null || drop.IsPickUp) continue;
                    sid = drop.DropFirstItemSID;
                    level = drop.ItemLevel;
                }
                catch { continue; }
                if (sid <= 0) continue;
                var k = HeroKind(sid, out string why);
                var sb = new StringBuilder(80).Append(Name(sid));
                if (level >= 2) sb.Append("（强化）");
                if (ft == EspTables.FIGHTTYPE_NWARRIOR_DROP_RELIC_CURSE) sb.Append("（诅咒）");
                if (k != Kind.None) sb.Append(" · ").Append(KindWord[(int)k]).Append("：").Append(why);
                string suit = SuitHint(sid);
                if (suit != null) sb.Append(" · ").Append(suit);
                bool go = Verdict(sid, level, out string vwhy);
                sb.Append(" · ").Append(go ? "会丢弃" : "保留").Append("（").Append(VerdictWord(vwhy)).Append('）');
                if (InDropList(sid)) sb.Append(" · 在丢弃名单");
                if (InKeepList(sid)) sb.Append(" · 在保留名单");
                rows.Add(new Line { Text = sb.ToString(), Col = ColorOf(k), Sid = sid });
                if (rows.Count >= 24) break;
            }
        }
        catch { }
        return rows.ToArray();
    }

    internal static string VerdictWord(string why) => why switch
    {
        "keep-list" => "保留名单",
        "owned" => "已拥有、捡不起来",
        "owned-kept" => "已拥有",
        "owned-can-get" => "已拥有但还能捡",
        "upgrade" => "捡起来会升级",
        "drop-list" => "丢弃名单",
        "bad" => "不建议",
        "not-bad" => "没在名单里",
        "not-listed" => "没在名单里",
        "suit" => "能凑灵气连接",
        _ => "读不到",
    };
}

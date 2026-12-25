using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using static GRAssist.UiLanguage;

namespace GRAssist;

/// <summary>
/// v0.47.0 — 构筑数据 (user: 「加武器属性（两把及其相互效果）、已拥有秘卷BUFF、英雄BUFF、妖魂万象相关、灵气连接、及轮回10可开启的附属玩法，
/// 所有数据的详细探针」). Evidence: docs/evidence/damage-probe-evidence.md §9 (B1-B16). Read-only: static fields, object fields,
/// auto-property-style getters (PropObject lookups, evidence B3) and the game's own table dictionaries read with
/// ContainsKey + indexer - none of the lazy <c>Instance</c> getters (B5) and none of the table methods that log or write (B6).
///
/// Runs only while 伤害分析 (<see cref="DamageProbe.On"/>) is on and the hero is in a level: one read every
/// <see cref="ReadMs"/> on the main thread (<see cref="Tick"/>) builds the sections as text; the damage probe's format
/// thread (<see cref="FormatTick"/>) writes <c>build-probe.txt</c> and, when the build itself changes
/// (weapons, scrolls, awakenings, blessings, active suits, 魂坠 items, 怪奇梦境 options, tasks - not the buff counts), one
/// <c>BUILD_PROBE</c> line per section (session cap <see cref="LogMax"/>). The panel draws <see cref="CurrentView"/>.
/// </summary>
internal static class BuildProbe
{
    private const long ReadMs = 3000;
    private const long FileMs = 3000;
    private const int LogMax = 600;              // BUILD_PROBE lines per session
    private const int ListMax = 24;              // list elements shown per property
    private const int StateMax = 120;            // hero / target states listed

    /// <summary>One section: panel lines, file-only extra lines, one log line, and the part of it that marks a build
    /// change.</summary>
    internal sealed class Section
    {
        public string Title;
        public readonly List<string> Lines = new();
        public readonly List<string> File = new();   // after the panel lines, in build-probe.txt only
        public string Log = "", Sig = "", Short;
    }

    internal sealed class View
    {
        public bool IsEnglish;
        public Section[] Sections;
        public string Sig, Stamp;
        public long Version;
    }

    private static long _next, _version;
    private static View _view;                   // Volatile
    private static volatile string _short;
    private static readonly List<int> _ids = new(64);

    // format thread
    private static long _filedVersion = -1, _lastFile;
    private static string _loggedSig;
    private static int _logLines;

    /// <summary>The latest reading (null before the first one). Any thread.</summary>
    public static View CurrentView
    {
        get
        {
            var view = Volatile.Read(ref _view);
            return view?.IsEnglish == English ? view : null;
        }
    }

    /// <summary>A few lines of the build for the damage probe's history report. Any thread.</summary>
    public static string ShortText => _short;

    // ------------------------------------------------------------------ main thread

    private static int _viewEpoch = -1;
    private static bool _viewEnglish;

    /// <summary>Once per frame from Plugin.Drive (main thread).</summary>
    public static void Tick()
    {
        if (!DamageProbe.On || !Plugin.InLevel || _viewEpoch != Plugin.LevelEpoch)
        {
            if (_view != null) Volatile.Write(ref _view, null);
            _short = null;
            _next = 0;
            _viewEpoch = Plugin.LevelEpoch;
            if (!DamageProbe.On || !Plugin.InLevel) return;
        }
        long now = Environment.TickCount64;
        if (now < _next && _viewEnglish == English) return;
        _viewEnglish = English;
        _next = now + ReadMs;
        try
        {
            var v = Read();
            if (_viewEnglish != English) return; // Retry next tick if the language changed during this read.
            v.IsEnglish = _viewEnglish;
            v.Version = ++_version;
            Volatile.Write(ref _view, v);
            var sb = new StringBuilder(512);
            foreach (var s in v.Sections) if (s.Short != null) sb.Append(s.Short).Append('\n');
            _short = sb.ToString().TrimEnd('\n');
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("BUILD_PROBE_ERR", "read " + e.GetType().Name + ": " + e.Message, 10.0); }
    }

    private static View Read()
    {
        int hero = 0;
        try { hero = global::HeroCtrlMgr.HeroID; } catch { }
        var list = new List<Section>(12);
        Run(list, T("局况（难度 / 怪奇梦境）", "Run and difficulty"), ReadRun);
        Run(list, T("武器", "Weapons"), s => ReadWeapons(s));
        Run(list, T("秘卷", "Occult Scrolls"), s => ReadRelics(s));
        Run(list, T("觉醒", "Ascensions"), s => ReadTalents(s, hero));
        Run(list, T("灵佑", "Spiritual Blessings"), s => ReadBenedictions(s, hero));
        Run(list, T("灵气连接（套装）", "Spiritual Links"), s => ReadSuits(s, hero));
        Run(list, T("妖魂万象（魂坠 / 魂玉 / 魂印）", "Soul Pendants, Jades and Seals"), s => ReadS8(s, hero));
        Run(list, T("天降大任（任务）", "Challenges and tasks"), ReadTasks);
        Run(list, T("英雄状态（增益 / 减益）", "Hero buffs and debuffs"), s => ReadStates(s, hero, true));
        Run(list, T("英雄属性", "Hero stats"), s => ReadHero(s));
        Run(list, T("当前目标", "Current target"), ReadTarget);
        Run(list, T("场上怪物（秘卷 / 词缀）", "Enemies and modifiers"), ReadMonsters);
        Run(list, T("统计面板（服务器数据）", "Team damage report"), s => ReadTeamPanel(s, hero));
        var sig = new StringBuilder(1024);
        foreach (var s in list) sig.Append(s.Sig).Append('|');
        return new View
        {
            Sections = list.ToArray(),
            Sig = sig.ToString(),
            Stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };
    }

    private static void Run(List<Section> list, string title, Action<Section> read)
    {
        var s = new Section { Title = title };
        try { read(s); }
        catch (Exception e) { s.Lines.Add(T("读不到：", "Unavailable - ") + e.GetType().Name + " " + e.Message); }
        if (s.Lines.Count == 0) s.Lines.Add(T("无", "None"));
        list.Add(s);
    }

    // ---- 局况 (evidence B9 / B10)

    private static void ReadRun(Section s)
    {
        var sb = new StringBuilder(160);
        int cycle = 0, season = 0, mode = 0, round = 0, room = 0;
        bool endless = false;
        try { cycle = global::WarCache.CurCycle; round = global::WarCache.CurRound; room = global::WarCache.CurRoom; } catch { }
        try { mode = global::WarCache.PlayMode; season = global::WarCache.SeasonNum; endless = global::WarCache.EndlessJourney; } catch { }
        sb.Append(T("轮回 ", "Reincarnation ")).Append(cycle).Append(T(" 层 · 第 ", " · Act ")).Append(round).Append(T(" 幕 第 ", " · Stage ")).Append(room).Append(T(" 关 · 模式 ", " · Mode "))
          .Append(mode).Append(T(" · 赛季 ", " · Season ")).Append(season).Append(endless ? T(" · 无垠梦境", " · Endless Dream") : "");
        s.Lines.Add(sb.ToString());
        s.Log = $"cycle={cycle} round={round} room={room} mode={mode} season={season} endless={endless}";
        s.Sig = cycle + "/" + mode + "/" + season;

        var team = global::TeamHomeData.MyTeamData;
        if (team != null)
        {
            var names = new List<string>();
            var ids = new StringBuilder();
            var mp = team.m_MultiPattern;
            if (mp != null)
                for (int i = 0; i < mp.Length; i++)
                {
                    int id = mp[i];
                    names.Add(Nm(TPattern, id) ?? id.ToString(CultureInfo.InvariantCulture));
                    ids.Append(id).Append(',');
                }
            s.Lines.Add(T("怪奇梦境：", "Bizarre Dream - ") + (names.Count > 0 ? string.Join(T("、", ", "), names) : T("未选", "None")));
            s.File.Add("组队数据：主玩法 " + team.m_Pattern + " · 轮回 " + team.m_Cycle + " · 无垠 " + team.m_Endless + " · 赛季 " +
                       team.m_Season + " · 玩法编号 " + team.PatternID + " · 难度 " + Ints(team.m_MultiDifficulty) +
                       " · 模式类型 " + Ints(team.m_ModeTypes) + " · 人数 " + team.TeamCnt);
            s.Log += $" patterns=[{ids}] teamCycle={team.m_Cycle} endlessLayer={team.m_Endless} pattern={team.m_Pattern}";
            s.Sig += "/" + ids;
            s.Short = T("局况：轮回 ", "Reincarnation ") + cycle + T(" 层 · 怪奇梦境 ", " · Bizarre Dream ") + (names.Count > 0 ? string.Join(T("、", ", "), names) : T("未选", "None"));
        }
        try
        {
            var mt = global::WarCache.ModeTypes;
            if (mt != null && mt.Count > 0)
            {
                var t = new StringBuilder();
                for (int i = 0; i < mt.Count && i < ListMax; i++) t.Append(i > 0 ? "," : "").Append(mt[i]);
                s.File.Add("战斗内模式类型：" + t);
            }
            var ra = global::WarCache.RidingAloneInfo;
            if (ra != null && ra.Count > 0)
            {
                var t = new StringBuilder();
                foreach (var kv in ra) t.Append(t.Length > 0 ? " · " : "").Append(kv.Key).Append('=').Append(kv.Value);
                s.Lines.Add(T("百里单骑：", "Lone Wolf - ") + t);
            }
        }
        catch { }
    }

    // ---- 武器 (evidence B1-B3)

    private static void ReadWeapons(Section s)
    {
        var pc = global::HeroCtrlMgr.HeroObj?.PlayerCom;
        if (pc == null) return;
        int cur = pc.CurWeaponID, dep = pc.DeputyWeaponID;
        var seen = new HashSet<int>();
        var order = new List<(int pos, int id)>();
        var wd = pc.m_weaponDict;
        if (wd != null) foreach (var kv in wd) if (kv.Value != null) order.Add((kv.Key, kv.Value.WeaponID));
        order.Sort((a, b) => a.pos.CompareTo(b.pos));
        if (cur != 0 && !order.Exists(o => o.id == cur)) order.Add((-1, cur));
        if (dep != 0 && !order.Exists(o => o.id == dep)) order.Add((-2, dep));
        var shortSb = new StringBuilder(T("武器：", "Weapons - "));
        var log = new StringBuilder();
        var sig = new StringBuilder();
        foreach (var (pos, id) in order)
        {
            if (id == 0 || !seen.Add(id)) continue;
            global::NewItemProp ip = null;
            try { ip = global::Item.ItemManager.GetItemByID(id)?.SIProp; } catch { }
            if (ip == null) { s.Lines.Add(T("栏位 ", "Slot ") + pos + T("：物品 ", " · Item ") + id + T(" 读不到属性", " stats unavailable")); continue; }
            int sid = ip.SID;
            string name = DamageProbe.WeaponName(sid) ?? (T("武器 ", "Weapon ") + sid);
            string role = id == cur ? T("手持", "Equipped") : id == dep ? T("副手（双持）", "Off hand") : T("备用", "Reserve");
            s.Lines.Add(T("【", "[") + role + T("】", "] ") + name + T(" · 编号 ", " · ID ") + sid + T(" · 品质 ", " · Quality ") + ip.Quality + T(" · 等级 ", " · Level ") + ip.Level + T(" · 栏位 ", " · Slot ") + pos);
            var ins = Inscriptions(ip.Inscription);
            if (ins.Length > 0) s.Lines.Add(T("　铭刻：", "  Inscriptions - ") + ins);
            var share = Inscriptions(ip.ShareInscription);
            if (share.Length > 0) s.Lines.Add(T("　共享铭刻：", "  Shared inscriptions - ") + share);
            var seal = Inscriptions(ip.SealedInscription);
            if (seal.Length > 0) s.Lines.Add(T("　封印铭刻：", "  Sealed inscriptions - ") + seal);
            var dis = Inscriptions(ip.DisableInscription);
            if (dis.Length > 0) s.Lines.Add(T("　失效铭刻：", "  Inactive inscriptions - ") + dis);
            var enh = Enhances(ip.Enhance);
            if (enh.Length > 0) s.Lines.Add(T("　词缀：", "  Modifiers - ") + enh);
            s.Lines.Add(T("　属性：", "  Stats - ") + Props(ip, ItemProps));
            shortSb.Append(name).Append(id == cur ? T("（手持）", " (equipped)") : "").Append(T("；", " / "));
            log.Append($"[{role} sid={sid} lv={ip.Level} q={ip.Quality} ins={Ints(ip.Inscription)} enh={Nested(ip.Enhance)}] ");
            sig.Append(sid).Append(':').Append(Ints(ip.Inscription)).Append(':').Append(ip.Level).Append(';');
        }
        // v0.47.0 「两把及其相互效果」: the off-hand gun and the suits whose conditions name a weapon (灵气连接 below)
        s.File.Add("说明：手持 = 当前武器（CurWeaponID）；副手 = 双持时另一把（DeputyWeaponID）。共享铭刻是双子铭刻之类在两把枪之间共享的条目；" +
                   "和武器有关的灵气连接见「灵气连接」一节。属性是游戏面板的原始值（Att 基础伤害、CrazyEff 暴击倍率万分比、Trajectory 弹道数×100、" +
                   "LuckyHit 幸运一击、DebuffProb 异常几率、AttSpeed 射速值），百分比加成在服务器端，客户端读不到。");
        s.Log = log.ToString();
        s.Sig = sig.ToString();
        s.Short = shortSb.ToString().TrimEnd('；');
    }

    private static string Inscriptions(Il2CppSystem.Collections.Generic.List<int> l)
    {
        if (l == null || l.Count == 0) return "";
        var sb = new StringBuilder(64);
        for (int i = 0; i < l.Count && i < ListMax; i++)
        {
            int id = l[i];
            if (sb.Length > 0) sb.Append(T("、", ", "));
            sb.Append(Nm(TInscr, id) ?? (T("铭刻 ", "Inscription ") + id));
        }
        return sb.ToString();
    }

    private static string Enhances(Il2CppSystem.Collections.Generic.List<Il2CppSystem.Collections.Generic.List<int>> l)
    {
        if (l == null || l.Count == 0) return "";
        var sb = new StringBuilder(64);
        for (int i = 0; i < l.Count && i < ListMax; i++)
        {
            var e = l[i];
            if (e == null || e.Count == 0) continue;
            if (sb.Length > 0) sb.Append(T("、", ", "));
            sb.Append(Nm(TEnh, e[0]) ?? (T("词缀 ", "Modifier ") + e[0]));
            if (e.Count > 1) sb.Append('（').Append(IntsList(e, 1)).Append('）');
        }
        return sb.ToString();
    }

    // ---- 秘卷 (evidence B7)

    private static void ReadRelics(Section s)
    {
        var eq = global::Relic.RelicManager.m_EquipRelic;
        if (eq == null) return;
        var rows = new List<(int q, int sid, string line, string desc)>();
        int enhanced = 0, disabled = 0;
        var log = new StringBuilder();
        var sig = new StringBuilder();
        foreach (var kv in eq)
        {
            var r = kv.Value;
            if (r == null) continue;
            int sid = r.RelicID, grade = 0;
            try { grade = r.CurGrade; } catch { }
            bool off = false;
            try { off = r.IsForceDisable; } catch { }
            if (grade >= 2) enhanced++;
            if (off) disabled++;
            string name = Nm(TRelic, sid) ?? (T("秘卷 ", "Scroll ") + sid);
            string line = name + (grade >= 2 ? T("（强化）", " (enhanced)") : "") + (off ? T("（被禁用）", " (disabled)") : "") + T(" · 品质 ", " · Quality ") + r.Quality;
            rows.Add((r.Quality, sid, line, RelicDesc(sid, grade >= 2 ? 2 : 1)));
            log.Append(sid).Append(grade >= 2 ? "+" : "").Append(off ? "!" : "").Append(',');
            sig.Append(sid).Append(':').Append(grade).Append(';');
        }
        rows.Sort((a, b) => a.q != b.q ? b.q.CompareTo(a.q) : a.sid.CompareTo(b.sid));
        s.Lines.Add(T("共 ", "Total ") + rows.Count + T(" 个，强化 ", " · Enhanced ") + enhanced + (disabled > 0 ? T("，被禁用 ", ", disabled ") + disabled : ""));
        var names = new StringBuilder();
        foreach (var r in rows)
        {
            s.File.Add(T("　", "  ") + r.line + (r.desc != null ? T("：", " - ") + r.desc : ""));
            if (names.Length > 0) names.Append(T("、", ", "));
            names.Append(r.line.Split(' ')[0]);
        }
        s.Lines.Add(names.ToString());
        try
        {
            var extra = global::Relic.RelicManager.m_ExtraRelic;
            if (extra != null && extra.Count > 0)
            {
                var t = new StringBuilder();
                for (int i = 0; i < extra.Count && i < ListMax; i++)
                    if (extra[i] != null) t.Append(t.Length > 0 ? T("、", ", ") : "").Append(Nm(TRelic, extra[i].RelicID) ?? (T("秘卷 ", "Scroll ") + extra[i].RelicID));
                s.Lines.Add(T("额外秘卷栏：", "Extra slots - ") + t);
            }
        }
        catch { }
        s.Log = $"n={rows.Count} enhanced={enhanced} disabled={disabled} sids=[{log}]";
        s.Sig = sig.ToString();
        s.Short = T("秘卷 ", "Scroll ") + rows.Count + T(" 个：", " - ") + names;
    }

    private static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled);

    private static string RelicDesc(int sid, int grade)
    {
        int key = sid * 4 + grade;
        if (_relicDesc.TryGetValue(key, out var d)) return d.Length == 0 ? null : d;
        d = "";
        try
        {
            var t = Table(TRelic) as global::DataHelper.RelicData;
            var dict = t?.m_RelicDataDict;
            if (dict != null && dict.ContainsKey(sid))
            {
                var info = dict[sid]?.RelicDescInfo;
                if (info != null)
                {
                    int g = info.ContainsKey(grade) ? grade : info.ContainsKey(1) ? 1 : -1;
                    if (g >= 0) d = Tags.Replace(info[g]?.Desc ?? "", "").Replace('\n', ' ').Trim();
                }
            }
        }
        catch { }
        if (_relicDesc.Count < 2048) _relicDesc[key] = d;
        return d.Length == 0 ? null : d;
    }

    private static readonly Dictionary<int, string> _relicDesc = new();

    // ---- 觉醒 / 灵佑 (evidence B8)

    private static void ReadTalents(Section s, int hero)
    {
        var all = global::Talent.TalentManager.m_AllPlayerTalentDict;
        Il2CppSystem.Collections.Generic.Dictionary<int, global::TalentObject> mine = null;
        if (all != null && all.ContainsKey(hero)) mine = all[hero];
        mine ??= global::Talent.TalentManager.m_TalentDict;
        if (mine == null) return;
        var rows = new List<(int id, string text)>();
        foreach (var kv in mine)
        {
            var t = kv.Value;
            if (t == null) continue;
            rows.Add((t.TalentID, (Nm(TTalent, t.TalentID) ?? (T("觉醒 ", "Ascension ") + t.TalentID)) + " " + t.BaseGrade + "/" + t.MaxGrade + T(" 级", " levels") +
                                  (t.IsRare ? T("（稀有）", " (rare)") : "")));
        }
        rows.Sort((a, b) => a.id.CompareTo(b.id));
        var sb = new StringBuilder();
        var sig = new StringBuilder();
        foreach (var r in rows) { sb.Append(sb.Length > 0 ? T("、", ", ") : "").Append(r.text); sig.Append(r.id).Append(','); }
        s.Lines.Add(T("共 ", "Total ") + rows.Count + T(" 个：", " - ") + sb);
        s.Log = $"n={rows.Count} [{sig}]";
        s.Sig = sig.ToString();
    }

    private static void ReadBenedictions(Section s, int hero)
    {
        var all = global::Benediction.BenedictionManager.SaveBenedictionDict;
        if (all == null || !all.ContainsKey(hero)) return;
        var mine = all[hero];
        if (mine == null) return;
        var sb = new StringBuilder();
        var sig = new StringBuilder();
        int n = 0;
        foreach (var kv in mine)
        {
            var b = kv.Value;
            if (b == null) continue;
            n++;
            sb.Append(sb.Length > 0 ? T("、", ", ") : "").Append(Nm(TBene, b.BenedictionSID) ?? (T("灵佑 ", "Blessing ") + b.BenedictionSID))
              .Append(b.Level > 1 ? " " + b.Level + T(" 级", " levels") : "").Append(b.layer > 0 ? " " + b.layer + T(" 层", " stacks") : "").Append(b.Exclusive ? T("（专属）", " (exclusive)") : "");
            sig.Append(b.BenedictionSID).Append(':').Append(b.Level).Append(',');
        }
        s.Lines.Add(T("共 ", "Total ") + n + T(" 个：", " - ") + sb);
        s.Log = $"n={n} [{sig}]";
        s.Sig = sig.ToString();
    }

    // ---- 灵气连接 (evidence B11)

    private static void ReadSuits(Section s, int hero)
    {
        var mgr = global::UIScript.SuitInfoManager.m_instance;
        var tsd = mgr?.TeamerSuitDict;
        if (tsd == null || !tsd.ContainsKey(hero)) return;
        var info = tsd[hero];
        var all = info?.AllSuit;
        if (all == null) return;
        var active = new List<string>();
        var partial = new List<(int miss, string text)>();
        var sig = new StringBuilder();
        var log = new StringBuilder();
        int total = 0;
        foreach (var kv in all)
        {
            var o = kv.Value;
            if (o == null) continue;
            total++;
            int state = (int)o.activeState;
            string name = SuitName(o.SID) ?? (T("套装 ", "Link ") + o.SID);
            string grade = o.maxGrade > 1 ? " " + o.curGrade + "/" + o.maxGrade + T(" 级", " levels") : "";
            if (state == 2)
            {
                active.Add(name + grade);
                sig.Append(o.SID).Append(':').Append(o.curGrade).Append(',');
                log.Append(o.SID).Append(',');
                s.File.Add("　已激活 " + name + grade + "：" + SuitDesc(o.SID));
            }
            else if (o.curMeetNum > 0)
            {
                int need = Math.Max(o.NeedConditionCount, 1);
                int miss = Math.Max(0, need - o.curMeetNum);
                partial.Add((miss, name + " " + o.curMeetNum + "/" + need + T("（", " (") + Missing(o) + T("）", ")")));
                s.File.Add("　未激活 " + name + " " + o.curMeetNum + "/" + need + "：" + SuitDesc(o.SID) + " · 条件：" + Conditions(o));
            }
        }
        partial.Sort((a, b) => a.miss.CompareTo(b.miss));
        s.Lines.Add(T("已激活 ", "Active ") + active.Count + T("：", " - ") + (active.Count > 0 ? string.Join(T("、", ", "), active) : T("无", "None")));
        if (partial.Count > 0)
        {
            var sb = new StringBuilder(T("差一点：", "Almost complete - "));
            for (int i = 0; i < partial.Count && i < 8; i++) sb.Append(i > 0 ? T("；", " / ") : "").Append(partial[i].text);
            s.Lines.Add(sb.ToString());
        }
        s.File.Add("说明：灵气连接 = 秘卷 / 武器 / 觉醒 / 灵佑的特定组合给的额外效果（怪奇梦境「灵气连接」）；共列出 " + total + " 个已登记的套装。");
        s.Log = $"total={total} active=[{log}] partial={partial.Count}";
        s.Sig = sig.ToString();
        s.Short = T("灵气连接：", "Spiritual Links - ") + (active.Count > 0 ? string.Join(T("、", ", "), active) : T("无", "None"));
    }

    /// <summary>The suit's conditions that are not met, by the table's own condition text.</summary>
    private static string Missing(global::UIScript.SuitObjcet o)
    {
        var sb = new StringBuilder();
        var conds = o.Conditions;
        var table = SuitRow(o.SID)?.SuitCondition;
        if (conds == null) return "-";
        foreach (var kv in conds)
        {
            var c = kv.Value;
            if (c == null || c.Meet != 0) continue;
            if (sb.Length > 0) sb.Append(T("、", ", "));
            sb.Append(CondText(table, kv.Key, c.SID));
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    private static string Conditions(global::UIScript.SuitObjcet o)
    {
        var sb = new StringBuilder();
        var conds = o.Conditions;
        var table = SuitRow(o.SID)?.SuitCondition;
        if (conds == null) return "-";
        foreach (var kv in conds)
        {
            var c = kv.Value;
            if (c == null) continue;
            if (sb.Length > 0) sb.Append(T("、", ", "));
            sb.Append(c.Meet != 0 ? T("✓", "[+]") : T("✗", "[-]")).Append(CondText(table, kv.Key, c.SID));
        }
        return sb.ToString();
    }

    private static string CondText(Il2CppSystem.Collections.Generic.Dictionary<int, global::DataHelper.SuitConditionInfo> table, int key, int sid)
    {
        try
        {
            if (table != null)
            {
                if (table.ContainsKey(key) && table[key] != null) return table[key].Desc;
                foreach (var kv in table) if (kv.Value != null && kv.Value.ItemSID == sid) return kv.Value.Desc;
            }
        }
        catch { }
        return T("条件 ", "Condition ") + sid;
    }

    private static global::DataHelper.suitdataclass SuitRow(int sid)
    {
        try
        {
            var t = Table(TSuit) as global::DataHelper.SuitData;
            if (t == null) return null;
            var a = t.m_suitData;
            if (a != null && a.ContainsKey(sid)) return a[sid];
            var b = t.m_seasonSuitData;
            if (b != null && b.ContainsKey(sid)) return b[sid];
        }
        catch { }
        return null;
    }

    private static string SuitName(int sid)
    {
        if (_suitNames.TryGetValue(sid, out var n)) return n.Length == 0 ? null : n;
        n = SuitRow(sid)?.Name?.Trim() ?? "";
        if (n.Length > 0 || Table(TSuit) != null) _suitNames[sid] = n;
        return n.Length == 0 ? null : n;
    }

    private static string SuitDesc(int sid)
    {
        try { return Tags.Replace(SuitRow(sid)?.SuitDesc ?? "", "").Replace('\n', ' ').Trim(); }
        catch { return ""; }
    }

    private static readonly Dictionary<int, string> _suitNames = new();

    // ---- 妖魂万象 (evidence B12)

    private static void ReadS8(Section s, int hero)
    {
        int season = 0;
        try { season = global::WarCache.SeasonNum; } catch { }
        var m = global::S8Manager._instance;
        if (m == null) { s.Lines.Add(T("这一局没有魂坠系统（赛季 ", "Soul Pendants unavailable (season ") + season + T("）", ")")); return; }
        var sig = new StringBuilder();
        var log = new StringBuilder();
        int equipped = 0;
        try { equipped = m.curEquipItemID; } catch { }
        var gems = m.S8GemItemDict;
        if (gems != null && gems.ContainsKey(hero) && gems[hero] != null)
        {
            var on = new List<(int pos, string t)>();
            var bag = new List<string>();
            foreach (var kv in gems[hero])
            {
                var g = kv.Value;
                if (g == null) continue;
                string a = g.abilility != null ? (Nm(TS8Abil, g.abilility.sid) ?? (T("能力 ", "Ability ") + g.abilility.sid)) + " " + g.abilility.level + T(" 级", " levels") : "";
                string t = (Nm(TS8Gem, g.sid) ?? (T("魂玉 ", "Jade ") + g.sid)) + T(" · 品质 ", " · Quality ") + g.quality + (a.Length > 0 ? " · " + a : "");
                if (g.pos > 0) { on.Add((g.pos, T("槽 ", "Slot ") + g.pos + T("：", " - ") + t)); sig.Append(g.sid).Append('@').Append(g.pos).Append(','); log.Append(g.sid).Append('@').Append(g.pos).Append(','); }
                else bag.Add(t);
            }
            on.Sort((x, y) => x.pos.CompareTo(y.pos));
            var sb = new StringBuilder(T("魂玉（已镶嵌 ", "Socketed Jades (") + on.Count + T("）：", ") - "));
            for (int i = 0; i < on.Count; i++) sb.Append(i > 0 ? T("；", " / ") : "").Append(on[i].t);
            s.Lines.Add(sb.ToString());
            if (bag.Count > 0) s.File.Add("魂玉（未镶嵌 " + bag.Count + "）：" + string.Join("；", bag));
        }
        var thirds = m.S8ThirdItemDict;
        if (thirds != null && thirds.ContainsKey(hero) && thirds[hero] != null)
        {
            foreach (var kv in thirds[hero])
            {
                var t = kv.Value;
                if (t == null) continue;
                var sb = new StringBuilder();
                sb.Append(t.id == equipped ? T("【装备】", "[Equipped] ") : T("　", "  ")).Append(Nm(TS8Third, t.sid) ?? (T("魂坠 ", "Pendant ") + t.sid)).Append(T(" · 品质 ", " · Quality ")).Append(t.quality);
                var al = t.abilityList;
                if (al != null)
                    for (int i = 0; i < al.Count && i < ListMax; i++)
                        if (al[i] != null) sb.Append(" · ").Append(Nm(TS8Abil, al[i].sid) ?? (T("能力 ", "Ability ") + al[i].sid)).Append(' ').Append(al[i].level).Append(T(" 级", " levels"));
                var ad = t.attrDict;
                if (ad != null && ad.Count > 0)
                {
                    sb.Append(" · ");
                    foreach (var a in ad) sb.Append(a.Key).Append('=').Append(a.Value).Append(' ');
                }
                if (t.AutoSkill) sb.Append(T("（自动释放）", " (auto-cast)"));
                s.Lines.Add(T("魂坠", "Pendant ") + sb.ToString().TrimEnd());
                if (t.id == equipped) { sig.Append("T").Append(t.sid).Append(','); log.Append("third=").Append(t.sid).Append(' '); }
            }
        }
        int sp = 0, cp = 0;
        try { sp = m.InWarSpecialPassive; cp = m.CurSpecialPassive; } catch { }
        if (sp != 0 || cp != 0)
            s.Lines.Add(T("魂印：", "Seal - ") + (Nm(TS8Pass, sp != 0 ? sp : cp) ?? (T("魂印 ", "Seal ") + (sp != 0 ? sp : cp))));
        var spd = m.S8SpecialPassive;
        if (spd != null && spd.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var kv in spd) sb.Append(sb.Length > 0 ? "、" : "").Append(Nm(TS8Pass, kv.Key) ?? ("魂印 " + kv.Key)).Append('=').Append(kv.Value);
            s.File.Add("魂印表：" + sb);
        }
        var con = m.S8ConInfoDict;
        if (con != null && con.ContainsKey(hero) && con[hero] != null)
            s.File.Add("魂玉槽：" + con[hero].CurGemGroove + " / " + con[hero].MaxGemGroove);
        s.File.Add("赛季 " + season + " · 魂币 " + m.coin + " · 自动释放 " + (m.AutoRelease ? "开" : "关") + "（不是赛季 8 的局里，这里可能是上一局留下的数据）");
        sig.Append("P").Append(sp);
        s.Log = $"season={season} gems=[{log}] seal={sp}/{cp}";
        s.Sig = sig.ToString();
        s.Short = T("妖魂万象：", "Season 8 - ") + (s.Lines.Count > 0 ? s.Lines[0] : "-");
    }

    // ---- 天降大任 (evidence B13)

    private static void ReadTasks(Section s)
    {
        var mgr = global::GreatTaskMgr.m_instance;
        var tasks = mgr?.m_GreatTasks;
        if (tasks == null || tasks.Count == 0) return;
        var sched = mgr.m_AllSchedules;
        var sig = new StringBuilder();
        for (int i = 0; i < tasks.Count && i < ListMax; i++)
        {
            var t = tasks[i];
            if (t == null) continue;
            string st = t.Status == 1 ? T("进行中", "In progress") : t.Status == 2 ? T("已完成", "Complete") : t.Status == 3 ? T("失败", "Failed") : T("状态 ", "Status ") + t.Status;
            var sb = new StringBuilder();
            sb.Append(Nm(TTask, t.SID) ?? (T("任务 ", "Task ") + t.SID)).Append(" · ").Append(st);
            if (sched != null && sched.ContainsKey(t.ID) && sched[t.ID] != null)
            {
                var l = sched[t.ID];
                for (int k = 0; k < l.Count; k++)
                    if (l[k] != null) sb.Append(T(" · 进度 ", " · Progress ")).Append(l[k].NowSchedule).Append('/').Append(l[k].TotalSchedule);
            }
            s.Lines.Add(sb.ToString());
            string gain = TaskStatus(t.SID, true), loss = TaskStatus(t.SID, false);
            if (gain.Length > 0 || loss.Length > 0) s.File.Add("　祝福：" + gain + " · 厄运：" + loss);
            sig.Append(t.SID).Append(':').Append(t.Status).Append(',');
        }
        s.Log = $"tasks=[{sig}]";
        s.Sig = sig.ToString();
    }

    private static string TaskStatus(int sid, bool gain)
    {
        try
        {
            var t = Table(TTask) as global::DataHelper.TaskData;
            var d = t?.m_TaskDatas;
            if (d == null || !d.ContainsKey(sid) || d[sid] == null) return "";
            var st = gain ? d[sid].GainStatus : d[sid].DiminishStatus;
            if (st == null) return "";
            var sb = new StringBuilder();
            foreach (var kv in st) if (kv.Value != null) sb.Append(sb.Length > 0 ? T("；", " / ") : "").Append(Tags.Replace(kv.Value.Desc ?? "", ""));
            return sb.ToString();
        }
        catch { return ""; }
    }

    // ---- 状态 (evidence B14, the RunStats read)

    private static void ReadStates(Section s, int id, bool hero)
    {
        var cache = global::StateManager.GetStateCache(id);
        var dict = cache?.StateDict;
        if (dict == null) return;
        var rows = new List<(bool show, int sid, string text, string file)>();
        foreach (var kv in dict)
        {
            var o = kv.Value;
            if (o == null) continue;
            int sid = o.SID;
            string name = Nm(TState, sid);
            bool show = StateShowable(sid);
            if (string.IsNullOrEmpty(name)) name = T("状态 ", "Status ") + sid;
            var sb = new StringBuilder(name);
            if (o.Count > 1 || o.MaxCount > 1) sb.Append(" ×").Append(o.Count).Append(o.MaxCount > 1 ? "/" + o.MaxCount : "");
            if (o.RemainTime > 0 && o.RemainTime < 1e6f) sb.Append(T(" 剩 ", " · Remaining ")).Append(o.RemainTime.ToString("0.#", CultureInfo.InvariantCulture)).Append(T(" 秒", " s"));
            var file = new StringBuilder("　").Append(sid).Append(' ').Append(sb).Append(" · 显示层数 ").Append(o.ViewCount)
                .Append(" · 来源 ").Append(o.Attacker).Append(o.IsImmortal ? " · 常驻" : "");
            var pd = o.stateParamDict;
            if (pd != null && pd.Count > 0)
            {
                file.Append(" · 参数 ");
                foreach (var p in pd) file.Append(p.Key).Append('=').Append(p.Value).Append(' ');
            }
            rows.Add((show, sid, sb.ToString(), file.ToString().TrimEnd()));
        }
        rows.Sort((a, b) => a.show != b.show ? (a.show ? -1 : 1) : a.sid.CompareTo(b.sid));
        int shown = 0;
        var line = new StringBuilder();
        foreach (var r in rows)
        {
            if (shown < StateMax) s.File.Add(r.file);
            if (!r.show) continue;
            shown++;
            line.Append(line.Length > 0 ? T("、", ", ") : "").Append(r.text);
        }
        s.Lines.Insert(0, T("共 ", "Total ") + rows.Count + T(" 个状态，其中界面会显示的 ", " effects · Shown ") + shown + T(" 个：", " - ") + (line.Length > 0 ? line.ToString() : T("无", "None")));
        if (hero) s.Log = $"n={rows.Count} shown={shown}";
    }

    private static bool StateShowable(int sid)
    {
        if (_stateShow.TryGetValue(sid, out bool b)) return b;
        b = false;
        try
        {
            var t = Table(TState) as global::DataHelper.StateData;
            var d = t?.m_StateDataDict;
            if (d != null && d.ContainsKey(sid) && d[sid] != null) b = d[sid].Showable != 0;
            if (t != null && _stateShow.Count < 4096) _stateShow[sid] = b;
        }
        catch { }
        return b;
    }

    private static readonly Dictionary<int, bool> _stateShow = new();

    // ---- 英雄属性 (evidence B3)

    private static void ReadHero(Section s)
    {
        var p = global::HeroCtrlMgr.HeroObj?.playerProp;
        if (p == null) return;
        s.Lines.Add(T("生命 ", "HP ") + p.HP + "/" + p.HPMax + T(" · 护甲 ", " · Armor ") + p.Armor + "/" + p.ArmorMax + T(" · 护盾 ", " · Shield ") + p.Shield + "/" + p.ShieldMax);
        s.File.Add("全部非零属性：" + Props(p, PlayerProps));
    }

    // ---- 当前目标 / 场上怪物 (evidence B15 / B16)

    private static void ReadTarget(Section s)
    {
        int id = DamageProbe.TargetId;
        if (id == 0) return;
        var o = global::NewPlayerManager.GetPlayer(id);
        if (o == null) return;
        int ft = (int)o.FightType;
        int cat = (ft & 0x800F000) == 0x8004000 ? 2 : (ft & 0x800F000) == 0x8002000 ? 1 : 0;
        var p = o.playerProp;
        var head = new StringBuilder(cat == 2 ? T("首领 ", "Boss ") : cat == 1 ? T("精英 ", "Elite ") : T("普通 ", "Normal ")).Append(o.SID);
        if (p != null)
            head.Append(T(" · 生命 ", " · HP ")).Append(UiLanguage.Number(p.HP)).Append('/').Append(UiLanguage.Number(p.HPMax)).Append(T(" · 护甲 ", " · Armor ")).Append(UiLanguage.Number(p.Armor))
                .Append('/').Append(UiLanguage.Number(p.ArmorMax)).Append(T(" · 护盾 ", " · Shield ")).Append(UiLanguage.Number(p.Shield)).Append('/').Append(UiLanguage.Number(p.ShieldMax));
        s.Lines.Add(head.ToString());
        MonsterExtras(o, s.Lines, null);
        var stack = global::UIScript.MonsterRelicManager.monsterRelicStackDict;
        if (stack != null && stack.ContainsKey(id) && stack[id] != null && stack[id].Count > 0)
        {
            var sb = new StringBuilder(T("秘卷叠层：", "Scroll stacks - "));
            foreach (var kv in stack[id]) sb.Append(Nm(TMonRelic, kv.Key) ?? (T("怪物秘卷 ", "Monster Scroll ") + kv.Key)).Append('×').Append(kv.Value).Append(' ');
            s.Lines.Add(sb.ToString().TrimEnd());
        }
        var st = new Section();
        ReadStates(st, id, false);
        foreach (var l in st.Lines) s.Lines.Add(T("状态：", "Effects - ") + l);
        s.File.AddRange(st.File);
        if (p != null) s.File.Add("全部非零属性：" + Props(p, PlayerProps));
    }

    /// <summary>The monster's own relics (祸福相依) and affix ids, from its blood bar (OCBloodBar, evidence B15).</summary>
    private static void MonsterExtras(global::NewPlayerObject o, List<string> lines, Dictionary<string, int> hist)
    {
        var bar = o.BloodBarCom;
        if (bar == null) return;
        var rd = bar.monsterRelicDict;
        if (rd != null && rd.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var kv in rd)
            {
                string n = Nm(TMonRelic, kv.Key) ?? (T("怪物秘卷 ", "Monster Scroll ") + kv.Key);
                if (hist != null) { hist.TryGetValue(n, out int c); hist[n] = c + 1; }
                sb.Append(sb.Length > 0 ? T("、", ", ") : "").Append(n);
            }
            lines?.Add(T("怪物秘卷：", "Monster Scrolls - ") + sb);
        }
        int plus = bar.attrPlusSid, af = bar.monsterafSid;
        if (hist != null)
        {
            if (plus != 0) { string k = T("妖化 ", "Demonic ") + plus; hist.TryGetValue(k, out int c); hist[k] = c + 1; }
            if (af != 0) { string k = T("词缀 ", "Modifier ") + af; hist.TryGetValue(k, out int c); hist[k] = c + 1; }
            if (bar.IsSuper) { string k = T("超级", "Super"); hist.TryGetValue(k, out int c); hist[k] = c + 1; }
            if (bar.IsIntensify) { string k = T("强化", "Enhanced"); hist.TryGetValue(k, out int c); hist[k] = c + 1; }
        }
        if (lines != null && (plus != 0 || af != 0 || bar.IsSuper || bar.IsIntensify || bar.IsWeak))
            lines.Add(T("词缀：妖化 ", "Demonic modifier ") + plus + T(" · 怪物词缀 ", " · Enemy modifier ") + af + (bar.IsSuper ? T(" · 超级", " · Super") : "") + (bar.IsIntensify ? T(" · 强化", " · Enhanced") : "") +
                      (bar.IsWeak ? T(" · 虚弱", " · Weakened") : ""));
    }

    private static void ReadMonsters(Section s)
    {
        DamageProbe.VictimIds(_ids);
        if (_ids.Count == 0) return;
        var hist = new Dictionary<string, int>();
        int n = 0;
        foreach (int id in _ids)
        {
            global::NewPlayerObject o = null;
            try { o = global::NewPlayerManager.GetPlayer(id); } catch { }
            if (o == null) continue;
            n++;
            try { MonsterExtras(o, null, hist); } catch { }
        }
        var rows = new List<KeyValuePair<string, int>>(hist);
        rows.Sort((a, b) => b.Value.CompareTo(a.Value));
        var sb = new StringBuilder(T("正在追踪的 ", "Tracking ") + n + T(" 个怪物：", " enemies - "));
        for (int i = 0; i < rows.Count && i < 16; i++) sb.Append(i > 0 ? T("、", ", ") : "").Append(rows[i].Key).Append('×').Append(rows[i].Value);
        if (rows.Count == 0) sb.Append(T("没有秘卷或词缀", "No scrolls or modifiers"));
        s.Lines.Add(sb.ToString());
    }

    /// <summary>v0.47.1 (evidence B17): the hold-C panel's numbers as the server last sent them (GS2CTeamDamage →
    /// TeamWarData.AddTeamerDMG): run total, season damage, revive count and the extra breakdown dictionary, raw. They
    /// refresh only when something asks the server - the 总伤害 status line polls once a second, otherwise the last
    /// hold-C.</summary>
    private static void ReadTeamPanel(Section s, int hero)
    {
        double dmg = -1, season = -1;
        int relife = -1;
        var dd = global::TeamWarData.teamerDamageDict;
        if (dd != null && dd.ContainsKey(hero)) dmg = dd[hero];
        var sd = global::TeamWarData.teamSeasonDmgDict;
        if (sd != null && sd.ContainsKey(hero)) season = sd[hero];
        var rd = global::TeamWarData.teamerRelifeDict;
        if (rd != null && rd.ContainsKey(hero)) relife = rd[hero];
        s.Lines.Add(T("总伤害 ", "Total damage ") + (dmg >= 0 ? UiLanguage.Number((long)dmg) + T("（", " (") + dmg.ToString("0", CultureInfo.InvariantCulture) + T("）", ")") : "-") +
                    T(" · 赛季伤害 ", " · Season damage ") + (season >= 0 ? UiLanguage.Number((long)season) : "-") + T(" · 复活 ", " · Revives ") + (relife >= 0 ? relife.ToString(CultureInfo.InvariantCulture) : "-") +
                    (Settings.StatusHud.Value && Settings.StatusHudTotalDamage.Value ? "" : T("（状态栏「总伤害」关着时，这是最后一次长按 C 的数据）", " (total damage HUD off, last team panel reading)")));
        var ed = global::TeamWarData.teamerExtraDict;
        if (ed != null && ed.ContainsKey(hero) && ed[hero] != null)
        {
            var sb = new StringBuilder(T("分类（原始键值，含义未确认）：", "Raw categories (meanings unconfirmed) - "));
            int n = 0;
            foreach (var t in ed[hero])
            {
                if (t.Value == null) continue;
                sb.Append(n++ > 0 ? T("；", " / ") : "").Append(t.Key).Append(T(" → ", " -> "));
                int k = 0;
                foreach (var e in t.Value)
                {
                    if (k++ >= ListMax) { sb.Append("…"); break; }
                    sb.Append(e.Key).Append('=').Append(e.Value).Append(' ');
                }
            }
            s.Lines.Add(sb.ToString().TrimEnd());
        }
        s.Log = $"dmg={dmg:0} season={season:0} relife={relife}";
    }

    /// <summary>v0.47.1: a monster relic's name (DamageProbe's relic table, main thread).</summary>
    internal static string MonsterRelicName(int id) => Nm(TMonRelic, id);

    // v0.48.0: the reads ScrollAdvisor shares (main thread)
    internal static string RelicName(int id) => Nm(TRelic, id);

    internal static string SuitNameOf(int sid) => SuitName(sid);

    internal static Il2CppSystem.Collections.Generic.Dictionary<int, global::DataHelper.SuitConditionInfo> SuitConditions(int sid) =>
        SuitRow(sid)?.SuitCondition;

    /// <summary>The monster relic table's rows (their HeroRelicID links a hero scroll to the relic it brings in 祸福相依).</summary>
    internal static Il2CppSystem.Collections.Generic.Dictionary<int, global::DataHelper.monsterrelicdataclass> MonsterRelicRows =>
        (Table(TMonRelic) as global::DataHelper.MonsterRelicData)?.m_RelicDataDict;

    // ------------------------------------------------------------------ generic property dump (evidence B3)

    private static PropertyInfo[] _itemProps, _playerProps;
    private static PropertyInfo[] ItemProps => _itemProps ??= SimpleProps(typeof(global::NewItemProp));
    private static PropertyInfo[] PlayerProps => _playerProps ??= SimpleProps(typeof(global::PlayerProp));

    private static PropertyInfo[] SimpleProps(Type t)
    {
        var l = new List<PropertyInfo>();
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (!p.CanRead || p.GetIndexParameters().Length != 0) continue;
            var pt = p.PropertyType;
            if (pt == typeof(int) || pt == typeof(long) || pt == typeof(float) || pt == typeof(bool) || pt == typeof(string) ||
                pt == typeof(Il2CppSystem.Collections.Generic.List<int>) ||
                pt == typeof(Il2CppSystem.Collections.Generic.List<Il2CppSystem.Collections.Generic.List<int>>))
                l.Add(p);
        }
        l.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return l.ToArray();
    }

    /// <summary>Every non-zero / non-empty simple property as name=value.</summary>
    private static string Props(object o, PropertyInfo[] props)
    {
        var sb = new StringBuilder(512);
        foreach (var p in props)
        {
            object v;
            try { v = p.GetValue(o); } catch { continue; }
            string t = v switch
            {
                int i when i != 0 => i.ToString(CultureInfo.InvariantCulture),
                long l when l != 0 => l.ToString(CultureInfo.InvariantCulture),
                float f when f != 0f => f.ToString("0.###", CultureInfo.InvariantCulture),
                bool b when b => "1",
                string str when !string.IsNullOrEmpty(str) => str,
                Il2CppSystem.Collections.Generic.List<int> li when li.Count > 0 => "[" + IntsList(li, 0) + "]",
                Il2CppSystem.Collections.Generic.List<Il2CppSystem.Collections.Generic.List<int>> ll when ll.Count > 0 => Nested(ll),
                _ => null,
            };
            if (t == null) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(p.Name).Append('=').Append(t);
        }
        return sb.ToString();
    }

    private static string IntsList(Il2CppSystem.Collections.Generic.List<int> l, int from)
    {
        var sb = new StringBuilder();
        for (int i = from; i < l.Count && i < from + ListMax; i++) sb.Append(i > from ? "," : "").Append(l[i]);
        return sb.ToString();
    }

    private static string Ints(Il2CppSystem.Collections.Generic.List<int> l) => l == null || l.Count == 0 ? "" : IntsList(l, 0);

    private static string Ints(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int> a)
    {
        if (a == null || a.Length == 0) return "-";
        var sb = new StringBuilder();
        for (int i = 0; i < a.Length && i < ListMax; i++) sb.Append(i > 0 ? "," : "").Append(a[i]);
        return sb.ToString();
    }

    private static string Nested(Il2CppSystem.Collections.Generic.List<Il2CppSystem.Collections.Generic.List<int>> ll)
    {
        if (ll == null || ll.Count == 0) return "";
        var sb = new StringBuilder("[");
        for (int i = 0; i < ll.Count && i < ListMax; i++)
            sb.Append(i > 0 ? "," : "").Append('[').Append(ll[i] != null ? IntsList(ll[i], 0) : "").Append(']');
        return sb.Append(']').ToString();
    }

    // ------------------------------------------------------------------ table names (evidence B4-B6)

    private const int TState = 0, TRelic = 1, TTalent = 2, TBene = 3, TSuit = 4, TInscr = 5, TEnh = 6, TS8Gem = 7, TS8Third = 8,
                      TS8Abil = 9, TS8Pass = 10, TPattern = 11, TTask = 12, TMonRelic = 13, TCount = 14;

    private static readonly string[] TableType =
    {
        "DataHelper.StateData", "DataHelper.RelicData", "DataHelper.TalentData", "DataHelper.BenedictionData", "DataHelper.SuitData",
        "DataHelper.inscriptionData", "DataHelper.EnhanceData", "DataHelper.S8GemItemData", "DataHelper.S8ThirdItemData",
        "DataHelper.S8AbilityData", "DataHelper.S8SpecialPassiveData", "DataHelper.NewPatternData", "DataHelper.TaskData",
        "DataHelper.MonsterRelicData",
    };

    private static readonly object[] _tables = new object[TCount];
    private static readonly long[] _tableNext = new long[TCount];
    private static readonly Dictionary<int, string>[] _names = NewNameCaches();

    private static Dictionary<int, string>[] NewNameCaches()
    {
        var a = new Dictionary<int, string>[TCount];
        for (int i = 0; i < a.Length; i++) a[i] = new Dictionary<int, string>();
        return a;
    }

    /// <summary>The table singleton (EspFeature.ResolveSingleton, the read the drop names use); retried at most every 5 s.</summary>
    private static object Table(int t)
    {
        if (_tables[t] != null) return _tables[t];
        long now = Environment.TickCount64;
        if (now < _tableNext[t]) return null;
        _tableNext[t] = now + 5000;
        try { _tables[t] = EspFeature.ResolveSingleton(TableType[t], out _); } catch { }
        return _tables[t];
    }

    /// <summary>The name of row <paramref name="id"/> of table <paramref name="t"/>, cached; null when the table has no such
    /// row (or is not up yet - then it is asked again later).</summary>
    private static string Nm(int t, int id)
    {
        var cache = _names[t];
        if (cache.TryGetValue(id, out var n)) return n.Length == 0 ? null : n;
        var tab = Table(t);
        if (tab == null) return null;
        try { n = Lookup(t, tab, id); } catch { n = null; }
        n = n?.Trim() ?? "";
        if (n.StartsWith("#NT#", StringComparison.Ordinal)) n = n.Substring(4);
        if (cache.Count < 4096) cache[id] = n;
        return n.Length == 0 ? null : n;
    }

    private static string Lookup(int t, object tab, int id)
    {
        switch (t)
        {
            case TState: { var d = ((global::DataHelper.StateData)tab).m_StateDataDict; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TRelic: { var d = ((global::DataHelper.RelicData)tab).m_RelicDataDict; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TTalent: { var d = ((global::DataHelper.TalentData)tab).m_TalentDataDict; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TBene: { var d = ((global::DataHelper.BenedictionData)tab).m_BenedictionData; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TInscr: { var d = ((global::DataHelper.inscriptionData)tab).m_InscriptionDict; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TEnh: { var d = ((global::DataHelper.EnhanceData)tab).EnhancesData; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TS8Gem: { var d = ((global::DataHelper.S8GemItemData)tab).S8GemItemDict; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TS8Third: { var d = ((global::DataHelper.S8ThirdItemData)tab).S8ThirdItemDict; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TS8Abil: { var d = ((global::DataHelper.S8AbilityData)tab).S8AbilityDatas; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TS8Pass: { var d = ((global::DataHelper.S8SpecialPassiveData)tab).S8SpPassiveDatas; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TPattern: { var d = ((global::DataHelper.NewPatternData)tab).m_NewPatternData; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TTask: { var d = ((global::DataHelper.TaskData)tab).m_TaskDatas; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            case TMonRelic: { var d = ((global::DataHelper.MonsterRelicData)tab).m_RelicDataDict; return d != null && d.ContainsKey(id) ? d[id]?.Name : null; }
            default: return null;
        }
    }

    // ------------------------------------------------------------------ format thread (DamageProbe's GRAssist-DmgProbe)

    /// <summary>Called from the damage probe's format loop every 250 ms: the file when the reading changed (at most every
    /// <see cref="FileMs"/>), the log lines when the build changed.</summary>
    internal static void FormatTick(long now)
    {
        var v = Volatile.Read(ref _view);
        if (v == null) return;
        if (v.Version != _filedVersion && now - _lastFile >= FileMs)
        {
            _filedVersion = v.Version;
            _lastFile = now;
            WriteFile(v);
        }
        if (v.Sig != _loggedSig && _logLines < LogMax)
        {
            bool first = _loggedSig == null;
            _loggedSig = v.Sig;
            Plugin.Heartbeat("BUILD_PROBE", (first ? "first" : "changed") + " at=" + v.Stamp + " lines=" + (_logLines + 1) + "/" + LogMax);
            _logLines++;
            foreach (var s in v.Sections)
            {
                if (_logLines >= LogMax) break;
                if (string.IsNullOrEmpty(s.Log) && s.Lines.Count == 0) continue;
                string text = s.Lines.Count > 0 ? s.Lines[0] : "";
                if (text.Length > 300) text = text.Substring(0, 300) + "…";
                Plugin.Heartbeat("BUILD_PROBE", "  " + s.Title + " " + s.Log + " | " + text);
                _logLines++;
            }
        }
    }

    private static void WriteFile(View v)
    {
        var sb = new StringBuilder(16384);
        sb.Append("# 构筑数据 GRAssist ").Append(BuildInfo.Version).Append(' ').Append(v.Stamp).Append('\n');
        foreach (var s in v.Sections)
        {
            sb.Append('\n').Append("## ").Append(s.Title).Append('\n');
            foreach (var l in s.Lines) sb.Append(l).Append('\n');
            foreach (var l in s.File) sb.Append(l).Append('\n');
        }
        try
        {
            string p = Path.Combine(Path.GetDirectoryName(Plugin.HeartbeatPath) ?? ".", "build-probe.txt");
            string tmp = p + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
            File.Move(tmp, p, true);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("BUILD_PROBE_ERR", "file " + e.GetType().Name + ": " + e.Message, 30.0); }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using BepInEx.Configuration;
using ImGuiNET;

namespace GRAssist;

/// <summary>
/// v0.7.0 — the GRAssist panel and ESP drawn with Dear ImGui instead of Unity IMGUI.
///
/// Everything in this class runs on the game's <b>render thread</b> (called from the native Present hook),
/// so it must never touch a Unity or game API:
/// <list type="bullet">
/// <item><description>the ESP geometry is computed on the main thread (<see cref="EspFeature.CollectImGui"/>)
/// and only <i>drawn</i> here from the foreground draw list;</description></item>
/// <item><description>every settings write is queued with <see cref="PostSet"/> and applied on the main
/// thread by <see cref="ApplyPending"/> (a <c>ConfigEntry</c> setter writes the config file, so doing it here
/// would put disk I/O on the render thread);</description></item>
/// <item><description>the live status block is a snapshot the main thread refreshes
/// (v0.35.0: only the HUD snapshots, <c>Plugin.*Snapshot</c>).</description></item>
/// </list>
/// The rows mirror the IMGUI menu (v0.6.2) one-for-one, with the same labels, ranges and log tags; the only
/// addition is the ESP colour rows (the colours were config-file-only before).
/// </summary>
internal static class ImGuiUi
{
    // v0.36.4: no cached ImFontPtr any more - the on-demand glyph rebuild (FontGlyphs) recreates the font, so the draw
    // code takes the live one from ImGui.GetFont() every frame.

    private static string _imguiVersion;
    private static float _styleScale = -1f;   // v0.12.1: last scale the spacing tweak was applied at
    private static bool _fontChecked;         // v0.12.3: the glyph-coverage check runs once, on the first draw
    private static bool _drawLogged;

    // ------------------------------------------------------------------ labels

    /// <summary>Every Chinese label used by the panel — fed to the glyph-range builder so no glyph is missing.</summary>
    public static readonly string[] CjkStrings =
    {
        "总开关", "辅助瞄准", "已合并", "启用", "触发键", "触发模式", "锁定模式", "旋转方式", "强度", "度/秒",
        "软锁", "上限", "锥角", "强锁", "最大距离", "需要可见", "击打部位", "优先", "角度", "距离", "切换阈值",
        "调试旋转目标", "诊断实验", "仅诊断", "步骤", "自动扳机", "开火角度", "像素半径", "需要按住瞄准键",
        "透视", "方框", "文字", "连线", "显示距离", "敌人", "宝箱", "工匠", "商人", "掉落", "传送", "其它",
        "实时状态", "恢复原始数值", "立即记录游戏辅瞄状态", "菜单键", "备用键", "点击绑定", "常用",
        "按下任意键", "取消", "颜色", "测试",
        // v0.17.0: the FOV-range rows, the aim-priority combo, the per-group ESP sections and 仅可见.
        "FOV范围", "强锁FOV范围", "绘制FOV范围", "优先瞄准", "靠近准星", "敌我距离",
        "敌人透视", "物品透视", "仅可见",
        // v0.18.0: the status-HUD toggle row on the 界面 page.
        "实时状态栏",
        // v0.18.0: the opened-chest filter row (物品透视), the outline-width row (描边) and the two
        // predictive-lead rows (瞄准/目标选择).
        "过滤开过的宝箱", "描边宽度", "弹道预判", "预判角度上限",
        // v0.19.0: 跳过更新公告 (界面), 隔墙可见 (描边), 拾取 / 吸取范围 / 吸取距离 (视觉) and
        // 严格可见 (瞄准/目标选择). v0.21.1 removed 隔墙强度 / 隔墙路线.
        "跳过更新公告", "隔墙可见", "拾取", "吸取范围", "吸取距离", "严格可见", "杂项",
    };

    /// <summary>
    /// v0.8.0: the panel is CHINESE ONLY. T() returns the Chinese label whenever the CJK font is live (it is on
    /// this install - IMGUI_FONT path='…NotoSerifSC-VF.ttf'), and falls back to the English string ONLY when the
    /// CJK font failed to load (Chinese would render as tofu boxes then). The English argument is therefore a
    /// fallback, never a second column - "禁止中英文混合排版".
    /// </summary>

    /// <summary>
    /// v0.12.3: EVERY CJK character the panel, the ESP and the extra features can render, extracted from the UI
    /// sources. The font atlas is built from the common simplified table PLUS this exact set, so a label can
    /// never silently fall outside the atlas - that was the v0.12.2 bug, where 骼 (骨骼) and 槛 (门槛) rendered
    /// as "?" because only a stale sample list was fed in. CheckFontCoverage() verifies the built atlas and logs
    /// IMGUI_FONT chars=<n> missing=<m> <list>; missing=0 is the acceptance criterion.
    /// </summary>
    // v0.24.1: the two new rows (仅静默（不拉视角） / 移动判定速度 and their tooltips).
    private const string UiCharsV241 =
        "仅拉视移判定速度低于这个水平当作原地只在打开时起用想边跑看风景又必中交给完全敌人镜头向默";
    // v0.25.0: 压制武器右键吸附 / 掉落物显示真实名称 / 一键回收 / 回收半径 / 回收按键 / 追猎 / 档位 / 捕获 ...
    private const string UiCharsV250 =
        "压制武器右键吸附追猎档位技能开镜切换真实名称本名词条统一回收半径铜币等价每件长按触发捕获";
    // v0.26.1: 六 (U+516D) - the only character of the 暴力 tooltip ("一次打开下面六个开关…") that was not in
    // this set; it was rendering as "?" and logged as IMGUI_FONT_MISSING every 5 s (2026-10-21 triage).
    private const string UiCharsV261 = "六";
    // v0.26.3: the three characters the 2026-10-21 20:42 session reported (例 U+4F8B in the 追猎 tooltip,
    // 侧 U+4FA7 in the 一键回收 tooltip, 「/」 U+300C/U+300D around 追猎/掉落物). The audit now logs the whole
    // accumulated miss set in one line, so one session is enough to clear the rest.
    private const string UiCharsV263 = "例侧「」";
    // v0.34.0: the aim/trigger refactor rows (静默FOV范围 / 静默需按瞄准键 / 追踪FOV范围 / 目标阵亡改追 / 联动开火)
    // and their tooltips (出膛 / 曳光 / 夹角 / 解出 / 继承 / 钩子 / 颗 / 外 / 和).
    private const string UiCharsV340 = "外夹和解承颗膛曳阵联钩";
    // v0.34.1: the rebuilt 暴力 / 瞄准 / 子弹 / 自动扳机 pages (拉枪开关 tooltip 代替 / 只管, the ring colours 白 / 青 / 橙,
    // the aim marker 绿 / 红叉, 共用 / 遵守 / 处理 / 远 / 考 / 些 / 者 / 查) and the 子弹 page's live lines (放弃 / 弹种 /
    // 未覆盖); 接 / 钮 were the two pre-existing labels the source audit still reported.
    private const string UiCharsV341 = "些管代替考白青橙共远遵守绿红叉者查处理弃种覆盖接钮";
    // v0.35.0: the 3-page panel (战斗 / 屏蔽武器吸附 / 键盘键 / 灰色 / 打得到 / 沿准星 / 拽动).
    private const string UiCharsV350 = "斗蔽盘灰得沿拽";
    // v0.36.4: the 击打部位 tooltip's Weak-mode line (很小的一刀怪). Since v0.36.4 a missing character is also added on
    // demand (FontGlyphs), but the panel's own text stays baked so it never needs a rebuild.
    private const string UiCharsV364 = "很刀";
    // v0.37.5: the 双持两枪齐射 row and its tooltip (獒乌「精英双持」/ 齐射 / 各 / 反转 / 松开 / 代按).
    private const string UiCharsV375 = "獒乌精英齐各反转松代";
    // v0.37.7: the 开火时可互动 row and its tooltip (互动 / 含 / 没反应 / 拾取 / 找商人 / 秘卷 / 夜姬丸 / 炮弹 / 明确 / 照旧).
    private const string UiCharsV377 = "互含没应拾找秘卷夜姬丸炮明旧";
    // v0.38.0: the 秒伤统计 / 秒伤窗口 rows and tooltips, and the HUD's 京 unit (万 / 亿 / 兆 were already in the set).
    private const string UiCharsV380 = "伤害局清独读均短厉京";
    // v0.39.0: the 自动激活妖气掉落物 / 妖气激活距离 rows and their tooltips (激活 / 妖气 / 爆出 / 仍由).
    private const string UiCharsV390 = "激气爆仍";
    // v0.40.0: the 回收秘卷 / 只回收已拥有的秘卷 rows and their tooltips (诅咒 / 操作 / 拥有 / 捡 / 升级 / 保留).
    private const string UiCharsV400 = "诅咒操拥捡升级留";
    // v0.41.0: the 回收替换金爵 row and its tooltip (金爵 / 觉醒 / 拿 / 一律).
    private const string UiCharsV410 = "爵醒拿律浮站";   // v0.41.1: 浮在宝箱上 / 站在交互范围内
    // v0.42.0: the 技能 page (自动技能 / 英雄技能 / 魂坠技能 / 獒乌·精英双持 / 陆吾护盾 and their tooltips).
    private const string UiCharsV420 = "适施足列表雄双槽装陆吾耗玉拟套释";
    // v0.43.0: the 自动炮弹 row and its tooltip (不论距离 / 击破 / 屏障).
    private const string UiCharsV430 = "论破障";
    // v0.46.0: the 伤害分析 row, its results fold and the formatted table / head lines (蚀 / 额外 / 未识别 / 占比 / 归属 / 幸运 /
    // 元素 / 封顶 / 坚硬 / 异常 …, plus the full-width （）：， and the ideographic space).
    private const string UiCharsV460 = "蚀额（）识占归：，　析二倍坚幸元异说封刚历史较堆拆造构剩余满们扣甲及溢" +
        "编码十减斩晚且况";   // v0.46.1: 幸运取值 / 死前剩余 / 斩杀
    // v0.47.0: 构筑数据 fold, its section titles and notes (觉醒 / 灵佑 / 灵气连接 / 妖魂万象 魂坠 魂玉 魂印 / 怪奇梦境 / 天降大任 / 护盾 …)
    private const string UiCharsV470 = "觉醒灵佑连接妖魂万象坠印玉怪奇梦境降任务益盾层落祸福秒读";
    // v0.48.0: 刷伤助手 - scroll / monster-relic ratings, the candidate box, 地上的秘卷, 自动丢弃, 测量自动分段, 刷伤状态栏
    private const string UiCharsV480 = "炸脉少携翻补刺至挨鞭尸利燃烧碎攻疫初九焰电腐建议凑将丢依但克败筑系怎遇";
    public static readonly string UiChars = UiCharsV241 + UiCharsV250 + UiCharsV261 + UiCharsV263 + UiCharsV340 + UiCharsV341 + UiCharsV350 + UiCharsV364 + UiCharsV375 + UiCharsV377 + UiCharsV380 + UiCharsV390 + UiCharsV400 + UiCharsV410 + UiCharsV420 + UiCharsV430 + UiCharsV460 + UiCharsV470 + UiCharsV480 +
        "。一三上下不与两严个中为主久么义之也了人仅他以件任优会传位住体何保修候值偏停像先光入全关其具内再写冲准几出击函分" +
        "切判别到制前力加动助匠区半单即原去参反发取变叠只可合名后向否启命响商器回因围固圈在坐垂基增备复多大失头始子字它完" +
        "定宝实宽小就屏属工差已带帧常幕平并库底度延开式弱弹强当录影径微心必志态性总恢意戏或才打扩扳护拉择持按挡换据掉排探" +
        "推描提插撞改放效敌散数整文断新方旋无日时是显暂更最有未本机权来板枪标格框槛模次止正此步死每比毫求流测消混游源滑火" +
        "点版物状狮率用由画界的益目直相真着瞄础硬碰示禁离秒称移立端第签箱米类素索线组绑绕绘续缩置而能脖脚脱脸自色英范荐菜" +
        "落藏被裕要见视觉角触计认记评诊试请调贴起超越跃距跟跳身转软辅输边过近返这进连迟退送选透速遮部都重野量金针锁锥键镜" +
        "门闭间阈防限随隐需非面靶页顶须颜验骤骨骼高默鼠" +
        // v0.14.0: the AutoFire safety row (安全/最长连按/松开) and the vault shape rows (形状/地上罐子/墙上裂缝).
        "安长成左松形地罐墙裂缝勾确那" +
        // v0.14.2: the stall-diagnostic rows (停滞快照/停滞检测/一行/怪物).
        "滞快照检行怪" +
        // v0.14.5: the aim row 尊重游戏吸附.
        "尊吸附" +
        // v0.15.0: the silent-aim rows (静默自瞄 / 偏转 / 朝目标).
        "静射朝" +
        // v0.16.0: the bullet-tracking rows (子弹追踪 / 转向 / 使用).
        "追踪使" +
        // v0.17.0: the FOV-range rows + the aim-priority combo (靠近准星 / 敌我距离) and the ESP group
        // sections (敌人透视 / 物品透视); the tooltips add 场圆配算生路除另好百则亡、.
        "我靠星品场圆配算生路除另好百则亡、" +
        // v0.18.0: the status-HUD lines (自瞄/强锁/拉枪中/软锁/待机/目标/优先/靠近准星/敌我距离/扳机/开火中/
        // 静默自瞄/子弹追踪/透视/敌人) and its toggle row 实时状态栏 - only 栏 and 待 were still missing.
        "栏待" +
        // v0.18.0: the opened-chest filter row (过滤开过的宝箱 - 滤), the outline-width row (描边宽度, tooltip
        // 通道/轮廓/够粗) and the predictive-lead rows (弹道预判 / 预判角度上限 - 道/预, tooltip 避免/错误/星).
        "滤通道轮廓够粗预避免错误星" +
        // v0.19.0: 跳过更新公告 (界面 - 公/告), 隔墙可见 (描边 - 隔; 隔墙强度 已于 v0.21.1 删除), 拾取 +
        // 吸取范围 + 吸取距离 (视觉 - 拾, tooltip 武/规) and 严格可见 (瞄准/目标选择 - tooltip 对/采/样/掩/拒/绝).
        "公含告太对拒拾掩样武绝规让采隔" +
        // v0.20.0: 紧急退出 (界面) - 紧急退出 / 启用紧急退出 / 组合键, the combo capture hint (同) and the
        // tooltip (于/从/刻/功/受/坏/如/存/恰/损/杀/束/果/档/注/程/约/结/继).
        "于从刻功受同坏如存急恰损杀束果档注程紧约结继" +
        // v0.22.0: 忽略无敌/空血 (瞄准 - 忽/略/空/血/条/朽/倒/阶/段), the NPC category row (人物单位) and the
        // NPC ESP labels (灵佑使 / 奇货商 / 训练大师 / 妖灵商人 / 令牌商人 / 鸿运商人 / 符石商人 / 魂坠商人 /
        // 神兵宝库 / 秘卷重组 / 宝叔) plus the 等 in the NPC tooltip.
        // v0.23.0: 魂玉商人 -> 魂坠商人 (玉 dropped, 坠 added), the 杂项 tab, the seven new NPC labels
        // (刷新NPC / 刷新事件 / 秘卷商店 / 抽奖商人 / 房间挑战 / S8任务NPC / S9赛季商人), the 掉落分类 grid
        // (武器 / 弹药 / 手雷/投掷 / 药品/食物 / 金币/精魄 / 秘卷/遗物 / 钥匙/任务 / 图纸/材料 / 赛季物品 /
        // 复活 / 宝藏/特殊 / 未知掉落) and the five aim tooltips + the drop master tooltip.
        "忽略空血条朽倒阶段灵佑奇货训练师等妖令牌鸿运符石魂坠神兵秘卷叔" +
        "杂项刷新事件商店抽奖商房间挑战赛季任务" +
        "掉落分类武器弹药雷投掷药品食物金币精魄遗钥匙图纸材料复活宝藏特殊未知总开关" +
        "把往兜还布右己控期终设看化经拐弯逐飞作你" +
        "每发最多朝目标偏转角度距离不变视角看出偏移忽略主按准星中心发射散布值置零后不绘制子" +
        "所交互普法杖斧块各魔手水盾冷却包召唤型" +
        // v0.23.1: 杂项 → 过场 (跳过首领过场 + its tooltip: 首/领/节/剧/情/；).
        "首领；节剧情" +
        // v0.24.0: the 暴力 tab (暴力 / 狂暴 / 一键狂暴 / 全向自瞄 / 连跳 / 稳定延时 / 落地预输入 /
        // 每秒最大跳跃 / 第三人称中自瞄) and its tooltips (风险 / 淘汰 / 照旧 / 背后 / 容易 / 看门狗 /
        // 出现 / 卡死 / 走游戏完整输入链 / 失焦 / 窗口 / 瞬间 / 锁在跳跃里 / 允许 / 没有效果).
        "暴狂五风险淘汰旧背容易狗稳现卡走链焦窗口瞬里允许没";

    private static string T(string zh, string en) => ImGuiBackend.FontHasCjk ? zh : en;

    // ---- v0.8.0 language accounting (the MENU_LANG proof line) ------------------------------
    // Every rendered string is reported through Note() (UI labels/tooltips - these must contain NO ASCII
    // letters) or NoteData() (user data that is Latin by nature: key names like LeftAlt, the version number,
    // the raw diagnostic status block). The counters ACCUMULATE across the session and are logged (throttled)
    // as pages are visited, so opening all seven tabs proves the whole panel (v0.24.0 added 暴力 as the first
    // tab); `complete` marks the moment all seven pages have been rendered.
    private static int _langLabels, _langAscii, _langData;
    private static long _langNextLog;
    private static bool _langComplete;
    private static readonly List<string> _langBad = new(8);
    private static readonly HashSet<string> _langPages = new();

    private static bool HasAsciiLetter(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) return true;
        }
        return false;
    }

    /// <summary>
    /// v0.17.0: the SINGLE ASCII allowlist of the Chinese-only panel — the token "FOV" (视场角) in the aim
    /// labels and tooltips. A string whose ASCII letters ALL sit inside a literal "FOV" token is counted as
    /// data (<see cref="NoteData"/>) instead of a label, so the MENU_LANG ascii=0 proof stays true without
    /// broadening the allowlist to arbitrary Latin text: any other ASCII letter still counts as a label and
    /// shows up in the MENU_LANG bad= list.
    /// </summary>
    private static bool AsciiLettersOnlyInFov(string s)
    {
        if (!HasAsciiLetter(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) continue;
            if (c != 'F' || i + 2 >= s.Length || s[i + 1] != 'O' || s[i + 2] != 'V') return false;
            i += 2;   // the O and the V of this token
        }
        return true;
    }

    private static void Note(string label)
    {
        if (string.IsNullOrEmpty(label)) return;
        AuditLabel(label);   // v0.12.3: a CJK char outside the atlas set is logged, never silently a "?"
        if (AsciiLettersOnlyInFov(label)) { _langData++; return; }   // v0.17.0: the FOV token is data, not a label
        _langLabels++;
        if (HasAsciiLetter(label))
        {
            _langAscii++;
            if (_langBad.Count < 10) _langBad.Add(label);
        }
    }

    private static void NoteData() { _langData++; }

    /// <summary>v0.8.0: record the rendered page and log the running language proof (throttled).</summary>
    private static void LogLang(string page)
    {
        if (!string.IsNullOrEmpty(page)) _langPages.Add(page);
        long now = Environment.TickCount64;
        bool complete = _langPages.Count >= 4 && !_langComplete;   // v0.42.0: 4 pages (战斗 / 视觉 / 技能 / 杂项)
        if (complete) _langComplete = true;
        if (!complete && now < _langNextLog) return;
        _langNextLog = now + 5000;
        Plugin.Heartbeat("MENU_LANG", $"zh labels={_langLabels} ascii={_langAscii} data={_langData} " +
            $"pages={string.Join(",", _langPages)}{(_langComplete ? " complete" : "")}" +
            (_langBad.Count > 0 ? " bad='" + string.Join(" | ", _langBad) + "'" : ""));
    }

    /// <summary>
    /// v0.12.3: the glyph-coverage proof. The atlas is now built from the EXACT character set our UI renders
    /// (UiChars, extracted from the sources) on top of the common simplified table, so coverage is guaranteed by
    /// construction - that is what fixes 骼 (骨骼) and 槛 (门槛) rendering as "?". The per-glyph lookup API
    /// (ImFont.FindGlyphNoFallback) cannot be used here: in this ImGui.NET build it returns a pointer type that
    /// cannot be null-compared outside an unsafe block, so instead every character that reaches the panel is
    /// audited against UiChars at render time (AuditLabel) and a miss is logged - a new label whose characters
    /// are not in the set can therefore never fall outside the atlas silently.
    /// </summary>
    private static void CheckFontCoverage()
    {
        try
        {
            Plugin.Heartbeat("IMGUI_FONT", "base=" + FontGlyphs.BaseChars + " onDemand=+" + FontGlyphs.Extra +
                " rebuilds=" + ImGuiBackend.FontRebuilds +
                " (v0.36.4: panel + game-name characters are baked; anything else drawn is added on demand, FONT_GLYPHS)");
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("IMGUI_FONT_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
    }

    /// <summary>v0.12.3: called for every label the panel renders. v0.36.4: a character outside the atlas is no longer
    /// only logged (IMGUI_FONT_MISSING, "add these to UiChars") - it is queued for the on-demand rebuild
    /// (<see cref="FontGlyphs.Want"/>), so it renders correctly from the next rebuild on.</summary>
    private static void AuditLabel(string label) => FontGlyphs.Want(label);

    /// <summary>v0.8.0: a section header (Chinese) that also feeds the language accounting.</summary>
    private static void Section(string text)
    {
        Note(text);
        ImGui.SeparatorText(text);
    }

    private static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);
    private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    // ------------------------------------------------------------------ pending writes (render thread -> main thread)

    private sealed class Pending
    {
        public ConfigEntryBase Entry;
        public object Value;
        public string Action;
    }

    private static readonly List<Pending> _pending = new(16);
    private static readonly object _pendingLock = new();

    public static void PostSet(ConfigEntryBase entry, object value)
    {
        lock (_pendingLock) _pending.Add(new Pending { Entry = entry, Value = value });
        try { Plugin.Heartbeat("MENU_SET", $"{Key(entry)}={value} queued"); } catch { }
    }

    /// <summary>v0.7.5 (item 3): `Section.Key` of a config entry, for the widget logs.</summary>
    private static string Key(ConfigEntryBase e) => e.Definition.Section + "." + e.Definition.Key;

    // v0.7.5 (item 3): the LOCAL EDIT STATE of every interactive widget. An immediate-mode slider must not be
    // re-seeded from the config every frame: the config only changes when the queued MENU_SET is applied on the
    // main thread, so a per-frame re-seed visibly reverts the drag - the user's "拉了数值以后会弹回去".
    private sealed class Edit
    {
        public bool Dirty;    // the widget owns the value (being dragged, or the queued apply is in flight)
        public bool Active;   // ImGui::IsItemActive() last frame
        public bool Set;      // the cached value is valid
        public int Frames;    // frames spent dirty (watchdog against an apply that never lands)
        public float F;
        public int I;
        public string S;
        public bool B;
        public Vector3 V;
    }

    private static readonly Dictionary<string, Edit> _edits = new();

    private static Edit EditFor(string id)
    {
        if (!_edits.TryGetValue(id, out var e)) { e = new Edit(); _edits[id] = e; }
        return e;
    }

    /// <summary>v0.7.5 (item 3): a tooltip on the item that was just submitted.</summary>
    private static void Tip(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }

    public static void PostAction(string action)
    {
        lock (_pendingLock) _pending.Add(new Pending { Action = action });
    }

    /// <summary>Main thread: apply the menu's queued edits to the real ConfigEntries (and persist them).</summary>
    public static void ApplyPending()
    {
        Pending[] items;
        lock (_pendingLock)
        {
            if (_pending.Count == 0) return;
            items = _pending.ToArray();
            _pending.Clear();
        }
        foreach (var it in items)
        {
            try
            {
                if (it.Action != null)
                {
                    // v0.32.0 (review #3): every "capture:<key>" action starts the capture for <key>. Up to v0.31.0
                    // only aim/autofire/bhop were listed, so the recycle / menu / menufb capture buttons did nothing.
                    // Plugin.CaptureTick owns the key -> ConfigEntry mapping.
                    if (it.Action.StartsWith("capture:", StringComparison.Ordinal))
                        Plugin.StartCapture(it.Action.Substring("capture:".Length));
                    else if (it.Action == "restore") Plugin.RestoreAll();
                    else if (it.Action == "dmgreset") DamageProbe.Restart("menu");   // v0.46.0: 重新开始测量
                    else if (it.Action.StartsWith("scroll:", StringComparison.Ordinal)) ScrollAdvisor.ApplyListAction(it.Action.Substring(7));   // v0.48.0
                    else if (it.Action == "census") AimFeature.Census("menu");
                    Plugin.Heartbeat("MENU_ACTION", it.Action);
                }
                else if (it.Entry != null)
                {
                    it.Entry.BoxedValue = it.Value;
                    Plugin.Heartbeat("MENU_SET",
                        $"{it.Entry.Definition.Section}.{it.Entry.Definition.Key}={it.Entry.BoxedValue} applied (sent {it.Value})");
                }
            }
            catch (Exception e)
            {
                Plugin.HeartbeatThrottled("MENU_SET_ERR", e.GetType().Name + ": " + e.Message, 5.0);
            }
        }
    }

    // ------------------------------------------------------------------ widgets

    /// <summary>
    /// v0.7.5 (item 3) — the ownership rule shared by every widget:
    /// while the widget is ACTIVE (being dragged / held) or the queued apply is still in flight, its LOCAL
    /// value is authoritative and the config must not overwrite it. Once the config round-trips (matches to
    /// `eps`) ownership is handed back; a config value that differs while the widget is idle is a real change
    /// (a cfg edit / CONFIG_RELOAD) and logs MENU_SYNC. A dirty widget whose apply never lands resyncs after
    /// ~3 s so it can never get stuck.
    /// </summary>
    private static bool DirtyF(Edit ed, float cfg, float eps)
    {
        if (!ed.Dirty) return false;
        if (Math.Abs(cfg - ed.F) <= eps) { ed.Dirty = false; ed.Frames = 0; return false; }
        if (++ed.Frames > 180) { ed.Dirty = false; ed.Frames = 0; }
        return ed.Dirty;
    }

    private static bool DirtyI(Edit ed, int cfg)
    {
        if (!ed.Dirty) return false;
        if (cfg == ed.I) { ed.Dirty = false; ed.Frames = 0; return false; }
        if (++ed.Frames > 180) { ed.Dirty = false; ed.Frames = 0; }
        return ed.Dirty;
    }

    private static void Check(string label, ConfigEntry<bool> e, string tip = null)
    {
        Note(label);
        if (tip != null) Note(tip);
        var ed = EditFor(Key(e));
        bool v;
        if (ed.Dirty)
        {
            v = ed.B;
            if (e.Value == ed.B) { ed.Dirty = false; ed.Frames = 0; }
            else if (++ed.Frames > 180) { ed.Dirty = false; ed.Frames = 0; }
        }
        else
        {
            v = e.Value;
            if (ed.Set && ed.B != v) Plugin.Heartbeat("MENU_SYNC", $"{Key(e)}={v} (widget idle; was {ed.B})");
            ed.B = v; ed.Set = true;
        }
        // v0.7.5: the id comes from the config key - the old shared "##chk" id collided between rows/sections.
        bool clicked = ImGui.Checkbox(label + "##" + Key(e), ref v);
        if (tip != null) Tip(tip);   // v0.17.0: optional hover text (the FOV-range circle row)
        if (clicked)
        {
            LogHit(Key(e));
            ed.B = v; ed.Dirty = true; ed.Set = true; ed.Frames = 0;
            PostSet(e, v);
            Plugin.Heartbeat("WIDGET apply", $"{Key(e)}={v}");
        }
    }

    /// <summary>
    /// Log the mouse position together with the rect of the item that was just activated. This is the
    /// log-only proof that the WndProc's client coordinates land exactly on the widget that was clicked
    /// (`inside=true` means the click point is inside the item ImGui reported as hit).
    /// </summary>
    private static void LogHit(string id)
    {
        try
        {
            var io = ImGui.GetIO();
            var mn = ImGui.GetItemRectMin();
            var mx = ImGui.GetItemRectMax();
            float x = io.MousePos.X, y = io.MousePos.Y;
            bool inside = x >= mn.X && x <= mx.X && y >= mn.Y && y <= mx.Y;
            Plugin.Heartbeat("MENU_HIT", $"id='{id}' mouse={x:F0},{y:F0} item={mn.X:F0},{mn.Y:F0}-{mx.X:F0},{mx.Y:F0} " +
                $"inside={inside} bb={ImGuiBackend.BbWidth}x{ImGuiBackend.BbHeight}");
        }
        catch { }
    }

    private static long _lastRectLogMs;

    /// <summary>Throttled widget-rect dump so an external tester can aim a synthetic click exactly.</summary>
    private static void LogRects(string id)
    {
        try
        {
            long now = Environment.TickCount64;
            if (now - _lastRectLogMs < 5000) return;
            _lastRectLogMs = now;
            var mn = ImGui.GetItemRectMin();
            var mx = ImGui.GetItemRectMax();
            var mp = ImGui.GetIO().MousePos;
            Plugin.Heartbeat("MENU_RECTS", $"id='{id}' item={mn.X:F0},{mn.Y:F0}-{mx.X:F0},{mx.Y:F0} " +
                $"center={(mn.X + mx.X) * 0.5f:F0},{(mn.Y + mx.Y) * 0.5f:F0} mouse={mp.X:F0},{mp.Y:F0} " +
                $"hovered={ImGui.IsAnyItemHovered()} " +
                $"bb={ImGuiBackend.BbWidth}x{ImGuiBackend.BbHeight} scale={UiScale.Value:F2}");
        }
        catch { }
    }

    // v0.12.1/v0.12.2 compact layout: the control sits IMMEDIATELY after its own label (LabelGap = intra-item,
    // small) while the gap BETWEEN items on the same row is ItemGap (large, carried by the table's
    // style.CellPadding.x - see DrawMenu), so three controls in a row read as three separate items.
    private static float LabelGap => UiScale.S(6f);
    private static float CtlW => UiScale.S(96f);

    private static void SlideI(string caption, ConfigEntry<int> e, int min, int max, string id, string fmt = "%d", string tip = null)
    {
        Note(caption);
        if (tip != null) Note(tip);
        ImGui.TextUnformatted(caption);
        ImGui.SameLine(0f, LabelGap);
        ImGui.SetNextItemWidth(CtlW);
        var ed = EditFor(id);
        int v;
        if (DirtyI(ed, e.Value)) v = ed.I;
        else
        {
            v = e.Value;
            if (ed.Set && ed.I != v) Plugin.Heartbeat("MENU_SYNC", $"{Key(e)}={v} (widget idle; was {ed.I})");
            ed.I = v; ed.Set = true;
        }
        bool wasActive = ed.Active;
        ImGui.SliderInt("##" + id, ref v, min, max, fmt);
        if (tip != null) Tip(tip);
        bool active = ImGui.IsItemActive();
        if (active && !wasActive) Plugin.Heartbeat("SLIDER begin", $"{Key(e)}={v}");
        ed.Active = active;
        if (active) { ed.I = v; ed.Dirty = true; ed.Set = true; ed.Frames = 0; }
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            LogHit(id);
            ed.I = v; ed.Dirty = true; ed.Set = true; ed.Frames = 0;
            PostSet(e, v);
            Plugin.Heartbeat("SLIDER apply", $"{Key(e)}={v}");
        }
    }

    private static void SlideF(string caption, ConfigEntry<float> e, float min, float max, string id, string fmt = "%.1f", string tip = null)
    {
        Note(caption);
        if (tip != null) Note(tip);
        ImGui.TextUnformatted(caption);
        ImGui.SameLine(0f, LabelGap);
        ImGui.SetNextItemWidth(CtlW);
        var ed = EditFor(id);
        float v;
        if (DirtyF(ed, e.Value, 1e-4f)) v = ed.F;
        else
        {
            v = e.Value;
            if (ed.Set && ed.F != v) Plugin.Heartbeat("MENU_SYNC", $"{Key(e)}={v} (widget idle; was {ed.F})");
            ed.F = v; ed.Set = true;
        }
        bool wasActive = ed.Active;
        ImGui.SliderFloat("##" + id, ref v, min, max, fmt);
        if (tip != null) Tip(tip);
        bool active = ImGui.IsItemActive();
        if (active && !wasActive) Plugin.Heartbeat("SLIDER begin", $"{Key(e)}={v}");
        ed.Active = active;
        if (active) { ed.F = v; ed.Dirty = true; ed.Set = true; ed.Frames = 0; }
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            LogHit(id);
            ed.F = v; ed.Dirty = true; ed.Set = true; ed.Frames = 0;
            PostSet(e, v);
            Plugin.Heartbeat("SLIDER apply", $"{Key(e)}={v}");
        }
    }

    private static void ComboRow(string label, ConfigEntry<string> e, string[] opts, string id, string[] display = null, string tip = null)
    {
        Note(label);
        if (tip != null) Note(tip);
        ImGui.TextUnformatted(label);
        // v0.24.0: optional hover text on the ROW LABEL (a combo has no single item to hang it on); the existing
        // call sites pass nothing and are unchanged.
        if (tip != null) Tip(tip);
        ImGui.SameLine(0f, LabelGap);
        var ed = EditFor(id);
        string cur;
        if (ed.Dirty)
        {
            cur = ed.S ?? opts[0];
            if (string.Equals(e.Value ?? opts[0], ed.S, StringComparison.OrdinalIgnoreCase)) { ed.Dirty = false; ed.Frames = 0; }
            else if (++ed.Frames > 180) { ed.Dirty = false; ed.Frames = 0; }
        }
        else
        {
            cur = e.Value ?? opts[0];
            if (ed.Set && !string.Equals(ed.S, cur, StringComparison.OrdinalIgnoreCase))
                Plugin.Heartbeat("MENU_SYNC", $"{Key(e)}={cur} (widget idle; was {ed.S})");
            ed.S = cur; ed.Set = true;
        }
        // v0.8.0: the combo renders the CHINESE display label, the config keeps the English token.
        ImGui.SetNextItemWidth(CtlW);
        if (ImGui.BeginCombo("##" + id, Disp(opts, display, cur)))
        {
            for (int i = 0; i < opts.Length; i++)
            {
                bool sel = string.Equals(cur, opts[i], StringComparison.OrdinalIgnoreCase);
                string text = Disp(opts, display, opts[i]);
                Note(text);
                if (ImGui.Selectable(text + "##" + id + i, sel))
                {
                    LogHit(id);
                    ed.S = opts[i]; ed.Dirty = true; ed.Set = true; ed.Frames = 0;
                    PostSet(e, opts[i]);
                    Plugin.Heartbeat("WIDGET apply", $"{Key(e)}={opts[i]}");
                }
            }
            ImGui.EndCombo();
        }
    }

    /// <summary>v0.8.0: the Chinese display text of a config token (falls back to the token itself).</summary>
    private static string Disp(string[] opts, string[] display, string token)
    {
        if (display == null) return token;
        for (int i = 0; i < opts.Length && i < display.Length; i++)
            if (string.Equals(opts[i], token, StringComparison.OrdinalIgnoreCase)) return display[i];
        return token;
    }

    private static readonly string[] BindOptions =
    {
        "LeftAlt", "RightAlt", "RightMouse", "Mouse0", "Mouse1", "Mouse2", "Mouse3", "Mouse4", "Mouse5", "Mouse6", "Always",
    };

    // v0.33.0 (review: the menu key could be set to Mouse0 = every left click toggles the panel): the menu keys and
    // the recycle key are KEYBOARD keys (UnityEngine.KeyCode); their preset list has no mouse buttons and no Always,
    // and their capture ignores mouse presses (Plugin.CaptureTick).
    private static readonly string[] KeyOnlyOptions =
    {
        "Home", "End", "Insert", "Delete", "PageUp", "PageDown", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
    };

    private static bool KeyboardOnly(string captureKey) =>
        captureKey == "menu" || captureKey == "menufb" || captureKey == "recycle" || captureKey == "auto";

    private static void BindRow(string label, ConfigEntry<string> e, string captureKey, string tip = null)
    {
        Note(label);
        NoteData();   // the key name itself (LeftAlt, Mouse3…) is user data, not a UI label
        if (tip != null) Note(tip);
        ImGui.TextUnformatted(label + ": " + Binds.Label(e.Value));
        if (tip != null) Tip(tip);   // v0.24.0: optional hover text on the label (existing rows pass nothing)
        ImGui.SameLine();
        if (Plugin.Capturing == captureKey)
            ImGui.TextUnformatted(T("请按任意键…(按退出键取消)", "press any key... (Esc cancels)"));
        else if (ImGui.Button(T("点击绑定", "capture") + "##cap_" + captureKey))
            PostAction("capture:" + captureKey);
        ComboRow(T("常用键", "common"), e, KeyboardOnly(captureKey) ? KeyOnlyOptions : BindOptions, "bind_" + captureKey);
    }

    private static void ColorRow(string label, ConfigEntry<string> e, Vector3 fallback, string id)
    {
        Note(label);
        ImGui.TextUnformatted(label);
        ImGui.SameLine(0f, LabelGap);
        var ed = EditFor("col_" + id);
        Vector3 cfg = HexToVec3(e.Value, fallback);
        Vector3 v;
        if (ed.Dirty)
        {
            v = ed.V;
            if (cfg == v) { ed.Dirty = false; ed.Frames = 0; }
            else if (++ed.Frames > 180) { ed.Dirty = false; ed.Frames = 0; }
        }
        else
        {
            v = cfg;
            if (ed.Set && ed.V != v) Plugin.Heartbeat("MENU_SYNC", $"{Key(e)}={e.Value} (widget idle; was {ed.V})");
            ed.V = v; ed.Set = true;
        }
        ImGui.ColorEdit3("##" + id, ref v, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel);
        bool active = ImGui.IsItemActive();
        if (active || ed.Dirty) { ed.V = v; ed.Dirty = true; ed.Set = true; ed.Frames = 0; }
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            LogHit(id);
            int rgb = ((int)(Clamp01(v.X) * 255f) << 16) | ((int)(Clamp01(v.Y) * 255f) << 8) | (int)(Clamp01(v.Z) * 255f);
            ed.V = v; ed.Dirty = true; ed.Set = true; ed.Frames = 0;
            PostSet(e, rgb.ToString("X6"));
            Plugin.Heartbeat("WIDGET apply", $"{Key(e)}={rgb:X6}");
        }
    }

    private static Vector3 HexToVec3(string hex, Vector3 fallback)
    {
        var s = (hex ?? "").Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s.Substring(0, 2), NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(s.Substring(2, 2), NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(s.Substring(4, 2), NumberStyles.HexNumber, null, out var b))
            return new Vector3(r / 255f, g / 255f, b / 255f);
        return fallback;
    }

    // ------------------------------------------------------------------ menu

    public static void DrawMenu()
    {
        float s = UiScale.Value;
        if (s < 0.5f) s = 1f;
        // v0.12.1/v0.12.2 spacing: TWO clearly different gaps so the grouping is unmistakable.
        //   LabelGap  = intra-item  : the control sits right after its OWN label (SameLine(0, LabelGap)).
        //   ItemGap   = inter-item  : the gap between items on the same row. The layout uses tables, and a
        //               table's column gap is style.CellPadding.x, so that is what carries the inter-item gap.
        //   ItemSpacing.x stays moderate for the vertical rhythm; ItemInnerSpacing.x stays small.
        // The optional vertical separator between items is NOT drawn: ImGui.NET 1.91.6.1 has no SeparatorEx /
        // ImGuiSeparatorFlags binding, and per the instruction we skip it rather than hack around it.
        if (Math.Abs(_styleScale - s) > 0.001f)
        {
            _styleScale = s;
            try
            {
                var st = ImGui.GetStyle();
                st.ItemSpacing = new Vector2(8f * s, st.ItemSpacing.Y);
                st.ItemInnerSpacing = new Vector2(4f * s, st.ItemInnerSpacing.X);
                st.CellPadding = new Vector2(24f * s, st.CellPadding.Y);
            }
            catch { }
        }
        if (_imguiVersion == null) _imguiVersion = ImGui.GetVersion();
        if (!_fontChecked) { _fontChecked = true; CheckFontCoverage(); }   // v0.12.3: prove the atlas covers our labels
        if (!_drawLogged)
        {
            _drawLogged = true;
            Plugin.Heartbeat("MENU_DRAW", $"first frame backend=imgui imgui={_imguiVersion} scale={s:F2} " +
                $"font={(ImGuiBackend.FontHasCjk ? "cjk" : "latin")} raster={ImGuiBackend.RasterSize:F0}px " +
                $"bb={ImGuiBackend.BbWidth}x{ImGuiBackend.BbHeight} frame={ImGuiBackend.FrameCount}");
            Plugin.Heartbeat("MENU_PAGES", "pages=战斗,视觉,技能,杂项 lang=zh theme=StyleColorsDark(stock)");
        }

        ImGui.SetNextWindowPos(new Vector2(20f * s, 20f * s), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(620f * s, 560f * s), ImGuiCond.FirstUseEver);
        // v0.8.0: no window tint of our own - the panel is the stock ImGui Dark theme (StyleColorsDark is
        // applied once in the native backend), so the previous SetNextWindowBgAlpha(0.94) override is gone.

        bool open = true;
        if (!ImGui.Begin(T("辅助面板", "GRAssist") + "##graassist", ref open, ImGuiWindowFlags.NoCollapse))
        {
            ImGui.End();
            return;
        }
        if (!open)
        {
            // the window's own [x] behaves exactly like the menu key
            Plugin.RequestMenuClose();
            ImGui.End();
            return;
        }

        // header: version + the menu key (key names are user data, not labels)
        ImGui.TextUnformatted($"{T("版本", "version")} {BuildInfo.Version}    {T("菜单键", "menu key")}: {Settings.MenuKey.Value}");
        NoteData();
        ImGui.Separator();

        if (ImGui.BeginTabBar("页签##gra"))
        {
            // v0.35.0: three pages (the user: 「GUI现在还是太复杂了，尽量做的简单一些」) - 战斗 (自动战斗 + the manual
            // switches), 视觉, 杂项. The v0.34.1 pages 暴力 / 瞄准 / 子弹 / 自动扳机 / 界面 / 调试 are folded in or gone.
            if (ImGui.BeginTabItem(T("战斗", "Combat"))) { PageCombat(); ImGui.EndTabItem(); LogLang("战斗"); }
            if (ImGui.BeginTabItem(T("视觉", "ESP"))) { PageEsp(); ImGui.EndTabItem(); LogLang("视觉"); }
            // v0.42.0: 技能 - its own page because every hero / 魂坠 needs its own adapter row (the user: 「这个作为GUI中新的总分类，
            // 因为后面补充适配需要挺大的篇幅」).
            if (ImGui.BeginTabItem(T("技能", "Skills"))) { PageSkill(); ImGui.EndTabItem(); LogLang("技能"); }
            if (ImGui.BeginTabItem(T("杂项", "Misc"))) { PageMisc(); ImGui.EndTabItem(); LogLang("杂项"); }
            ImGui.EndTabBar();
        }

        ImGui.End();
    }

    /// <summary>v0.8.0: a 2/3-column grid so related settings share a row (the panel is much shorter now).</summary>
    private static bool Grid(string id, int cols)
    {
        return ImGui.BeginTable("g_" + id, cols, ImGuiTableFlags.SizingFixedFit);
    }

    // ------------------------------------------------------------------ 战斗 (v0.35.0)

    /// <summary>
    /// v0.35.0 — 战斗, the first page. The user: 「GUI现在还是太复杂了，尽量做的简单一些，剩下的都交给模组自己判断，尤其是一些
    /// 显示实时状态的信息」. So the panel keeps only the switches a player decides; every tuning knob of v0.34.1 (cones, speeds,
    /// fire gates, FOVs, tracking limits, offsets, probes) is a cfg key with a working default (docs/user/config-reference.md),
    /// and no page shows live status lines (the logs carry the evidence).
    ///
    /// 自动战斗 (Auto/Enabled) is the one switch the user asked for: target choice and firing are the mod's. It is an
    /// OVERRIDE (<see cref="Eff"/>), never a writer, so 一键狂暴 / 一键还原 are gone - there is nothing to restore. While it
    /// is on, the switches it takes over are drawn disabled (their own values are untouched); the camera pull stays the
    /// player's.
    /// </summary>
    private static void PageCombat()
    {
        bool auto = Eff.Auto;
        Section(T("自动战斗", "auto combat"));
        if (Grid("cb_a", 2))
        {
            ImGui.TableNextColumn(); Check(T("总开关", "master"), Settings.Enabled,
                T("关闭后所有功能停止，改过的游戏状态全部还原。", "off = every feature stops and every game state we changed is restored."));
            ImGui.TableNextColumn(); Check(T("自动战斗", "auto combat"), Settings.AutoCombat,
                T("只需控制视角和移动：模组自己选目标、自己开火，无扩散、无后坐力、静默自瞄、子弹追踪、弹道预判、屏蔽武器吸附一起生效；被墙或盾牌挡住、打不到的目标不开火。关掉后各开关回到你自己的设置。默认关闭。",
                  "you only steer and move: the mod picks the target and fires, with no spread, no recoil, silent aim, bullet tracking, lead and no weapon snap; a target behind a wall or a shield is not fired at. off = every switch is back to your own setting. default off."));
            ImGui.EndTable();
        }
        BindRow(T("切换键", "toggle key"), Settings.AutoCombatKey, "auto",
            T("游戏中按这个键开关自动战斗（只能是键盘键）。", "press this key in game to switch auto combat on/off (keyboard keys only)."));

        Section(T("拉枪", "pull"));
        if (Grid("cb_p", 3))
        {
            ImGui.TableNextColumn(); Check(T("拉枪开关", "camera pull"), Settings.AimEnable,
                T("按住绑定键时把准星拉向目标。自动战斗不拉镜头，镜头始终由你控制。", "while the bind is held the crosshair is pulled onto the target. auto combat never moves the camera."));
            ImGui.TableNextColumn(); ComboRow(T("锁定模式", "lock"), Settings.AimLockMode, new[] { "Soft", "Hard" }, "aim_lock", new[] { "软锁", "强锁" });
            ImGui.TableNextColumn(); SlideI(T("强度", "strength"), Settings.AimStrength, 0, 100, "aim_strength", "%d %%");
            ImGui.EndTable();
        }
        BindRow(T("绑定", "bind"), Settings.AimBind, "aim");
        if (Grid("cb_p2", 1))
        {
            ImGui.TableNextColumn(); ComboRow(T("触发方式", "trigger"), Settings.AimTriggerMode, new[] { "Hold", "Toggle" }, "aim_trigger", new[] { "按住", "切换" });
            ImGui.EndTable();
        }

        // the switches 自动战斗 takes over: greyed out while it is on (Eff reads them as on)
        ImGui.BeginDisabled(auto);
        try { DisabledWhileAuto(); }
        finally { ImGui.EndDisabled(); }   // never leave the disabled stack unbalanced
        if (auto)
        {
            string note = T("自动战斗开启中：灰色的开关由模组接管。", "auto combat is on: the greyed switches are run by the mod.");
            Note(note);
            ImGui.TextUnformatted(note);
        }

        Section(T("目标", "target"));
        if (Grid("cb_t", 2))
        {
            ImGui.TableNextColumn(); ComboRow(T("击打部位", "hitbox"), Settings.AimHitbox, new[] { "Auto", "Weak", "Body" }, "aim_hitbox", new[] { "自动", "弱点", "身体" },
                T("自动 = 子弹打得到弱点就打弱点（按游戏自己的弱点判定），被挡住时打身体；盾牌后的部位不打。" +
                  "弱点 = 总是打弱点；没有弱点的怪（例如很小的一刀怪）打身体中心。身体 = 打身体中心。",
                  "auto = the weak spot when a shot can reach it (the game's own weak-spot colliders), else the body; nothing behind a shield. " +
                  "weak = always the weak spot; a monster without one (e.g. the tiny one-hit critters) is aimed at its body centre. body = the body centre."));
            ImGui.TableNextColumn(); SlideF(T("最大距离", "range"), Settings.AimMaxRange, 5f, 300f, "aim_range", "%.0f 米",
                T("超过这个距离的敌人不会被选为目标。", "enemies beyond this distance are never selected."));
            ImGui.EndTable();
        }
        LogRects("master");   // keeps the harness's widget-rect calibration alive (MENU_RECTS)
    }

    /// <summary>v0.35.0: the 战斗 rows 自动战斗 takes over (drawn inside BeginDisabled while it is on).</summary>
    private static void DisabledWhileAuto()
    {
        Section(T("自动扳机", "auto fire"));
        if (Grid("cb_f", 2))
        {
            ImGui.TableNextColumn(); Check(T("扳机开关", "auto fire"), Settings.AutoFireEnable,
                T("按住（或切换开启）绑定键时，子弹能打到目标就自动开火；自己选目标，不必按瞄准键。", "while the bind is held (or latched) the trigger fires whenever the shot can land; picks its own target."));
            ImGui.TableNextColumn(); ComboRow(T("触发方式", "trigger"), Settings.AutoFireTriggerMode, new[] { "Hold", "Toggle" }, "af_trigger", new[] { "按住", "切换" });
            ImGui.TableNextColumn(); Check(T("双持两枪齐射", "dual wield: both guns"), Settings.AutoFireDualWield,
                T("獒乌「精英双持」时，开火键和武器技能键各开一把枪。打开后扳机开火时同时按住右键，两把枪一起打；游戏里的「双持开火模式」选默认或反转都一样。双持结束立即松开右键；你自己按着右键时不再代按。",
                  "while 獒乌 dual wields, fire and weapon-skill each fire one gun. On: the trigger also holds the right button so both guns fire, in either 双持开火模式. Released the moment the dual wield ends; never pressed over your own right button."));
            ImGui.EndTable();
        }
        BindRow(T("绑定", "bind"), Settings.AutoFireBind, "autofire");

        Section(T("子弹", "shots"));
        if (Grid("cb_s", 3))
        {
            ImGui.TableNextColumn(); Check(T("静默自瞄", "silent aim"), Settings.SilentAim,
                T("不动镜头，子弹直接打向目标。", "the shot goes to the target, the camera never moves."));
            ImGui.TableNextColumn(); Check(T("子弹追踪", "bullet tracking"), Settings.BulletTracking,
                T("打出去的子弹会追着目标飞。", "fired bullets home in on the target."));
            ImGui.TableNextColumn(); Check(T("弹道预判", "predictive lead"), Settings.AimPredictLead,
                T("按目标的移动打提前量。", "leads a moving target."));
            ImGui.TableNextColumn(); Check(T("无后坐力", "no recoil"), Settings.RecoilOff,
                T("开枪时镜头不再上跳。默认开启。", "no camera kick when firing. default on."));
            ImGui.TableNextColumn(); Check(T("无扩散", "no spread"), Settings.SpreadOff,
                T("子弹沿准星中心飞出。默认开启。", "bullets fly along the crosshair centre. default on."));
            ImGui.TableNextColumn(); Check(T("屏蔽武器吸附", "no weapon snap"), Settings.AimNoAdsSnap,
                T("「追猎」等武器的右键吸附（三档）不再拽动镜头，右键其它功能照常。", "weapons such as 追猎 no longer pull the camera with their right-button tiers; every other right-button function still works."));
            ImGui.EndTable();
        }
    }

    /// <summary>v0.24.0: a button whose label AND tooltip still go through the language accounting (Note), the way
    /// <see cref="Check"/> does with its tip - the panel's MENU_LANG ascii=0 proof covers it too.</summary>
    private static bool ButtonT(string zh, string en, string id, float width, string tipZh, string tipEn)
    {
        string label = T(zh, en);
        Note(label);
        if (tipZh != null) Note(T(tipZh, tipEn));
        bool hit = ImGui.Button(label + "##" + id, new Vector2(UiScale.S(width), 0f));
        if (tipZh != null) Tip(T(tipZh, tipEn));
        return hit;
    }

    /// <summary>v0.35.0: a collapsed-by-default group (the rarely used rows: drop groups, styles, colours).</summary>
    private static bool Fold(string zh, string en)
    {
        string label = T(zh, en);
        Note(label);
        return ImGui.CollapsingHeader(label + "##fold_" + en);
    }

    // ------------------------------------------------------------------ 视觉 (v0.35.0)

    private static void PageEsp()
    {
        Section(T("透视", "ESP"));
        if (Grid("esp_a", 4))
        {
            ImGui.TableNextColumn(); Check(T("透视开关", "esp enabled"), Settings.EspEnable);
            ImGui.TableNextColumn(); Check(T("敌人", "enemies"), Settings.EspEnemies);
            ImGui.TableNextColumn(); Check(T("宝箱", "chests"), Settings.EspChests);
            ImGui.TableNextColumn(); Check(T("掉落", "drops"), Settings.EspDrops);
            ImGui.TableNextColumn(); Check(T("传送门", "portals"), Settings.EspPortals);
            ImGui.TableNextColumn(); Check(T("人物单位", "npcs"), Settings.EspNpcs,
                T("商人、工匠、灵佑使等可交互人物；交互过的会隐藏。", "merchants, craftsmen and other interactive NPCs; a used one is hidden."));
            ImGui.TableNextColumn(); Check(T("金库", "vault"), Settings.EspVault);
            ImGui.TableNextColumn(); Check(T("其他", "other"), Settings.EspOther);
            ImGui.EndTable();
        }
        if (Grid("esp_b", 2))
        {
            ImGui.TableNextColumn(); Check(T("过滤开过的宝箱", "filter opened chests"), Settings.EspFilterOpenedChests);
            ImGui.TableNextColumn(); Check(T("掉落物显示真实名称", "real drop names"), Settings.EspDropItemNames);
            ImGui.EndTable();
        }
        // v0.23.0: 掉落分类 - the 12 per-group sub-toggles of 掉落 (the master row above stays the kill switch).
        if (Fold("掉落分类", "drop groups") && Grid("esp_dg", 4))
        {
            ImGui.TableNextColumn(); Check(T("武器", "weapons"), Settings.DropWeapons);
            ImGui.TableNextColumn(); Check(T("弹药", "ammo"), Settings.DropAmmo);
            ImGui.TableNextColumn(); Check(T("手雷/投掷", "throwables"), Settings.DropThrowables);
            ImGui.TableNextColumn(); Check(T("药品/食物", "consumables"), Settings.DropConsumables);
            ImGui.TableNextColumn(); Check(T("金币/精魄", "currency"), Settings.DropCurrency);
            ImGui.TableNextColumn(); Check(T("秘卷/遗物", "relics"), Settings.DropRelics);
            ImGui.TableNextColumn(); Check(T("钥匙/任务", "keys"), Settings.DropKeys);
            ImGui.TableNextColumn(); Check(T("图纸/材料", "materials"), Settings.DropMaterials);
            ImGui.TableNextColumn(); Check(T("赛季物品", "season"), Settings.DropSeason);
            ImGui.TableNextColumn(); Check(T("复活", "revive"), Settings.DropRevive);
            ImGui.TableNextColumn(); Check(T("宝藏/特殊", "special"), Settings.DropSpecial);
            ImGui.TableNextColumn(); Check(T("未知掉落", "unknown"), Settings.DropUnknown);
            ImGui.EndTable();
        }
        if (Fold("显示样式", "draw style") && Grid("esp_st", 4))
        {
            ImGui.TableNextColumn(); Check(T("敌人方框", "enemy boxes"), Settings.EspEnemyBoxes);
            ImGui.TableNextColumn(); Check(T("敌人文字", "enemy labels"), Settings.EspEnemyLabels);
            ImGui.TableNextColumn(); Check(T("敌人连线", "enemy lines"), Settings.EspEnemyLines);
            ImGui.TableNextColumn(); Check(T("敌人距离", "enemy distance"), Settings.EspEnemyDistance);
            ImGui.TableNextColumn(); Check(T("物品方框", "item boxes"), Settings.EspItemBoxes);
            ImGui.TableNextColumn(); Check(T("物品文字", "item labels"), Settings.EspItemLabels);
            ImGui.TableNextColumn(); Check(T("物品连线", "item lines"), Settings.EspItemLines);
            ImGui.TableNextColumn(); Check(T("物品距离", "item distance"), Settings.EspItemDistance);
            ImGui.EndTable();
        }

        Section(T("描边与骨骼", "outline and skeleton"));
        if (Grid("esp_o", 3))
        {
            ImGui.TableNextColumn(); Check(T("描边开关", "outline"), Settings.OutlineEnable);
            ImGui.TableNextColumn(); Check(T("隔墙可见", "through walls"), Settings.OutlineThroughWalls);
            ImGui.TableNextColumn(); Check(T("骨骼开关", "skeleton"), Settings.SkeletonEnable);
            ImGui.EndTable();
        }

        Section(T("视角", "view"));
        if (Grid("esp_v", 3))
        {
            ImGui.TableNextColumn(); Check(T("第三人称开关", "third person"), Settings.TpsEnable);
            ImGui.TableNextColumn(); ComboRow(T("第三人称模式", "tps mode"), Settings.TpsMode,
                new[] { "FREE", "FIXED", "LION_FREE", "WIN_GOD" }, "tps_mode",
                new[] { "自由视角", "固定视角", "狮子自由", "无敌视角" });
            ImGui.TableNextColumn(); Check(T("视野开关", "custom fov"), Settings.FovEnable);
            ImGui.EndTable();
        }
        if (Grid("esp_v2", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("视野角度", "fov"), Settings.FovValue, 60f, 140f, "fov_value", "%.0f 度",
                T("开镜时游戏自身的缩放优先。", "the game's own ADS zoom wins while scoped."));
            ImGui.EndTable();
        }

        if (Fold("颜色", "colours") && Grid("esp_c", 3))
        {
            ImGui.TableNextColumn(); ColorRow(T("敌人", "enemy"), Settings.ColEnemy, new Vector3(1f, 0.23f, 0.19f), "col_enemy");
            ImGui.TableNextColumn(); ColorRow(T("宝箱", "chest"), Settings.ColChest, new Vector3(1f, 0.84f, 0f), "col_chest");
            ImGui.TableNextColumn(); ColorRow(T("掉落", "drop"), Settings.ColDrop, new Vector3(1f, 1f, 1f), "col_drop");
            ImGui.TableNextColumn(); ColorRow(T("传送门", "portal"), Settings.ColPortal, new Vector3(1f, 0f, 1f), "col_portal");
            ImGui.TableNextColumn(); ColorRow(T("人物", "npc"), Settings.ColNpc, new Vector3(1f, 0.41f, 0.71f), "col_npc");
            ImGui.TableNextColumn(); ColorRow(T("金库", "vault"), Settings.ColVault, new Vector3(1f, 0.65f, 0f), "col_vault");
            ImGui.TableNextColumn(); ColorRow(T("其他", "other"), Settings.ColOther, new Vector3(0.5f, 0.5f, 0.5f), "col_other");
            ImGui.TableNextColumn(); ColorRow(T("描边", "outline"), Settings.ColOutline, new Vector3(1f, 0.23f, 0.19f), "col_outline");
            ImGui.TableNextColumn(); ColorRow(T("骨骼", "skeleton"), Settings.ColSkeleton, new Vector3(0f, 0.9f, 1f), "col_skeleton");
            ImGui.EndTable();
        }
    }

    // ------------------------------------------------------------------ 技能 (v0.42.0)

    /// <summary>
    /// v0.42.0 — 技能 (Features/AutoSkill.cs, docs/evidence/auto-skill-evidence.md): the 自动技能 switch and the combat range,
    /// then one row per ADAPTED skill, grouped by key - E (英雄技能, one row per hero) and G (魂坠技能, one row per 魂坠). A new
    /// adapter is a new row here plus a rule in AutoSkill. The rows stay usable while 自动技能 is off (they are its sub-switches).
    /// </summary>
    private static void PageSkill()
    {
        Section(T("自动技能", "auto skills"));
        if (Grid("sk_a", 2))
        {
            ImGui.TableNextColumn(); Check(T("自动技能开关", "auto skills"), Settings.AutoSkillEnabled,
                T("战斗中，已适配的技能一能放就由模组替你放；没适配的技能不碰。施放走游戏自己的按键入口，放之前先按游戏自己的条件判断（冷却、能量、武器、禁用），所以不会刷「冷却中」「能量不足」之类的提示。暂停、切出游戏、过场、打开面板或商店、死亡时不放。默认关闭。",
                  "in combat, every adapted skill is cast by the mod as soon as it can be; skills that are not adapted are left alone. Casts go through the game's own key entry points after the game's own checks (cooldown, energy, weapons, forbidden), so no 冷却中 / 能量不足 toasts. Never while paused, alt-tabbed, in a cutscene, with a panel or shop open, or dead. default off."));
            ImGui.TableNextColumn(); SlideF(T("战斗判定距离", "combat range"), Settings.AutoSkillCombatRange, 0f, 150f, "sk_range", "%.0f 米",
                T("这个距离内有活着的怪就算战斗中（怪物列表取自游戏自己的「战斗中」判定）。0 = 本关只要有活着的怪就算。",
                  "the fight is on while a live monster is this close (the game's own fighting list). 0 = any live monster of the level."));
            ImGui.EndTable();
        }

        // no Latin key letters in the labels / tips: MENU_LANG ascii=0 (the keys are named by their game titles)
        Section(T("英雄技能（主要技能键）", "hero skills (E)"));
        if (Grid("sk_e", 2))
        {
            ImGui.TableNextColumn(); Check(T("獒乌·精英双持", "Ao Wu: dual wield"), Settings.AutoSkillAoWuDualWield,
                T("战斗中、不在双持时，精英双持一好就替你放。冷却没好、两个武器槽没都装枪、当前武器不能双持、技能被禁用时不放；放了 2 秒还没进入双持就停 8 秒再试。双持中两把枪一起开火见「战斗」页的「双持两枪齐射」。",
                  "in combat and not dual wielding, the dual wield is cast for you as soon as it is ready. Not while it cools down, with an empty weapon slot, with a weapon that cannot be dual held, or while the skill is forbidden; no dual wield 2 s after a cast = 8 s pause. Firing both guns: 双持两枪齐射 on the 战斗 page."));
            ImGui.EndTable();
        }

        Section(T("魂坠技能（魂坠键）", "soul pendant (G)"));
        if (Grid("sk_g", 2))
        {
            ImGui.TableNextColumn(); Check(T("陆吾护盾", "Lu Wu shield"), Settings.AutoSkillLuWuShield,
                T("战斗中能量一够就放（每次消耗 30 点），能量回得快时会接连放好几次叠加护盾。冷却中、能量不足、被禁用时不放。装了「无法主动施放、进入战斗后自动施放」的魂玉时交给游戏自己放。不模拟按键（游戏里这个键还会触发套装技能和秘器回收），只调用其中魂坠那一部分。",
                  "in combat, cast whenever the energy covers it (30 per cast); fast energy means several casts in a row and the shields stack. Not while cooling down, short of energy or forbidden. With the gem that makes the game auto-cast it, the game does it. The G key itself is not pressed (it also fires the suit skill and the 秘器 recycle) - only its 魂坠 part is called."));
            ImGui.EndTable();
        }

        string note = T("其它英雄和魂坠还没有适配，不会自动释放。", "other heroes and soul pendants are not adapted yet and are never cast.");
        Note(note);
        ImGui.TextUnformatted(note);
    }

    // ------------------------------------------------------------------ 杂项 (v0.35.0)

    /// <summary>v0.35.0 — 杂项: movement, the map helpers, the two login/boss skips and the interface (what used to be the
    /// 界面 page). The old 调试 page is gone with its live status block; 恢复原始数值 stays.</summary>
    private static void PageMisc()
    {
        Section(T("连跳", "bhop"));
        if (Grid("misc_b", 2))
        {
            ImGui.TableNextColumn(); Check(T("连跳开关", "bhop"), Settings.BhopEnabled,
                T("落地即自动跳；失焦、暂停、换关、死亡或菜单打开时立即松开。", "jumps on landing; released on focus loss, pause, level change, death or menu open."));
            ImGui.TableNextColumn(); ComboRow(T("连跳模式", "bhop mode"), Settings.BhopMode,
                new[] { "Always", "Hold", "Toggle" }, "rage_bhopmode", new[] { "始终", "按住", "切换" });
            ImGui.EndTable();
        }
        BindRow(T("连跳绑定", "bhop bind"), Settings.BhopBind, "bhop",
            T("按住 / 切换模式下用的键（默认空格键）。", "the key the Hold / Toggle modes watch (default Space)."));

        // v0.37.0 — 移速调节 (MoveSpeed.cs, docs/evidence/move-speed-evidence.md)
        Section(T("移速", "move speed"));
        if (Grid("misc_mv", 2))
        {
            ImGui.TableNextColumn(); Check(T("移速调节", "move speed"), Settings.MoveEnabled,
                T("按倍率放大或缩小英雄移速，再按上限截断。只改这一帧的移动速度，不改游戏数值，关掉立即恢复；技能冲刺不受影响。提速只建议单人使用。",
                  "scales the hero's movement speed, then caps it; no game value is changed and turning it off restores it at once; skill dashes are untouched. Speeding up: single-player only."));
            ImGui.TableNextColumn(); SlideF(T("移速倍率", "multiplier"), Settings.MoveMultiplier, 0.2f, 3f, "move_mult", "%.2f 倍",
                T("1 = 游戏原速；0.5 = 一半，2 = 两倍。", "1 = the game's own speed; 0.5 = half, 2 = double."));
            ImGui.EndTable();
        }
        if (Grid("misc_mv2", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("移速上限", "max speed"), Settings.MoveMaxSpeed, 0f, 30f, "move_cap", "%.1f 米/秒",
                T("0 = 不限。英雄基础移速约 5～6 米/秒；无限轮回里加成太多、跑酷关跳不准时，设成 6 左右。",
                  "0 = no cap. Heroes start at about 5-6 m/s; set about 6 when buffs make the parkour rooms unplayable."));
            ImGui.EndTable();
        }

        Section(T("地图", "map"));
        if (Grid("misc_m", 2))
        {
            ImGui.TableNextColumn(); Check(T("一键回收开关", "recycle"), Settings.RecycleEnabled,
                T("按回收键把地图上所有可回收的掉落武器回收成铜币；打开「回收秘卷」后也回收秘卷。", "the recycle key turns every recyclable dropped weapon on the map into coins; with 回收秘卷 on, scrolls too."));
            ImGui.TableNextColumn(); Check(T("吸取范围", "pickup range"), Settings.PickupEnabled);
            // v0.37.7 — 开火时可互动 (InteractFire.cs, docs/evidence/interact-while-firing-evidence.md)
            ImGui.TableNextColumn(); Check(T("开火时可互动", "interact while firing"), Settings.MiscInteractWhileFiring,
                T("开火时（含自动扳机、自动战斗）游戏会藏起互动提示，按互动键没反应，长按回收键也会被打断。打开后能边开火边用互动键开宝箱、找商人、拾取掉落物和夜姬丸关的炮弹，也能长按回收键回收武器和秘卷。开镜、技能明确禁止互动或打开面板时照旧。关掉立即恢复。",
                  "while firing (trigger / auto combat included) the game hides the interaction prompt, F does nothing and a Z hold (recycle) breaks; with this on F works on every chest, merchant, ground drop and the 夜姬丸 cannonball while firing, and the Z hold is no longer broken by firing. Aim-down-sights, a skill's own interaction ban and open panels still apply. Turning it off restores the game's behaviour at once."));
            // v0.39.0 — 自动激活妖气掉落物 (DemonDrop.cs, docs/evidence/demon-drop-evidence.md)
            ImGui.TableNextColumn(); Check(T("自动激活妖气掉落物", "auto-trigger demon drops"), Settings.DemonDropAutoTrigger,
                T("妖气掉落物要走到它身边 6～8 米内才会爆出精魄和其它物品。打开后，激活距离内的妖气掉落物落地后会自动爆开（默认全图），判定和拾取仍由游戏自己完成。关掉、换关或死亡时，还没爆开的恢复原来的距离。",
                  "a demon drop only bursts into souls and items when you come within 6-8 m of it. With this on, every demon drop inside the radius bursts by itself once it has landed (the whole map by default); the check and the pickup are still the game's. Off, level change or death: drops that have not burst get their own radius back."));
            // v0.43.0 — 自动炮弹 (AutoCannon.cs, docs/evidence/cannon-shell-evidence.md)
            ImGui.TableNextColumn(); Check(T("自动炮弹", "auto cannonball"), Settings.MiscAutoCannon,
                T("夜姬丸关卡：手上没有炮弹时，自动捡起地图上的炮弹（不论距离）；手上有炮弹时，自动把它装进火炮发射，击破夜姬丸的无敌屏障。拾取和装弹都使用游戏的互动操作。暂停、过场、打开面板或死亡时不动作。",
                  "夜姬丸 level: with no cannonball in hand, the cannonball on the map is picked up for you at any distance; with one in hand, it is loaded into the cannon, which breaks 夜姬丸's barrier. Both are what the game's F does. Nothing happens while paused, in a cutscene, with a panel open or dead."));
            ImGui.EndTable();
        }
        BindRow(T("回收按键", "recycle key"), Settings.RecycleKey, "recycle");
        // v0.40.0 — 一键回收秘卷 (RecycleFeature.cs, docs/evidence/scroll-recycle-evidence.md)
        if (Grid("misc_rs", 2))
        {
            ImGui.TableNextColumn(); Check(T("回收秘卷", "recycle scrolls"), Settings.RecycleScrolls,
                T("按模组的回收键也会回收地上的秘卷（含诅咒秘卷），相当于在游戏里对着秘卷长按回收键。只回收游戏自己允许回收的秘卷；空白秘卷、神秘秘卷不回收。",
                  "the recycle key also recycles scrolls on the ground (cursed ones included) - the same action as the game's Z hold on a scroll. Only scrolls the game itself lets you recycle; blank and mystery scrolls are never recycled."));
            ImGui.TableNextColumn(); Check(T("只回收已拥有的秘卷", "owned scrolls only"), Settings.RecycleScrollsOwnedOnly,
                T("按游戏面板上的提示判断：只回收显示「已拥有」的秘卷（你已有同一个，捡不起来）。没拥有的、显示「已拥有普通版」的（掉的是强化版，捡起来会把你的升级）都保留；读不到的也保留。关掉则回收所有游戏允许回收的秘卷。",
                  "decided by the game's own panel tip: only scrolls marked 已拥有 (you already have it and cannot pick it up) are recycled. Scrolls you do not own, and 已拥有普通版 ones (an enhanced drop that would upgrade your normal one) are kept, as is anything unreadable. Off = every scroll the game lets you recycle."));
            // v0.41.0 — 回收替换金爵 (RecycleFeature.cs, docs/evidence/golden-cup-evidence.md)
            ImGui.TableNextColumn(); Check(T("回收替换金爵", "recycle replace cups"), Settings.RecycleGoldenCups,
                T("按回收键时也回收地图上打开会显示「替换已有觉醒」的金爵（拿新觉醒要换掉一个已有的），和面板上点「回收」是同一个操作。新增觉醒、正常获取的金爵（不用换掉已有觉醒）一律不回收。关卡完成后的金爵要先开箱才会出现：按回收键时，地图上已解锁（走近能用互动键打开）的金爵宝箱会在任意距离被替你打开，出来的是替换金爵就接着回收。",
                  "the recycle key also recycles every 金爵 on the map whose panel would read 替换已有觉醒 (taking it means giving up an awakening you have) - the same action as the panel's 回收 button. A 金爵 that adds an awakening without giving one up is never recycled. A level-clear 金爵 only appears once its chest is opened: the recycle key opens every unlocked 金爵 chest on the map (one you could open with F up close) at any distance, then recycles the 金爵 if it is a replace one."));
            ImGui.EndTable();
        }
        // v0.48.0 — 刷伤助手 (ScrollAdvisor.cs / RecycleFeature.cs, docs/evidence/farm-assist-evidence.md)
        if (Grid("misc_farmsc", 2))
        {
            ImGui.TableNextColumn(); Check(T("秘卷标注", "scroll hints"), Settings.ScrollHints,
                T("地上的秘卷名字后面标出对刷总伤害的评价（推荐 / 封顶无害 / 不建议）和能凑的灵气连接；打开祸福相依选秘卷、行脚商、选秘卷面板时，屏幕左侧列出候选和评价。只读。",
                  "scroll drops get a total-damage rating and the suit they advance; choose panels and the shop get a candidate box on the left. Read-only."));
            ImGui.TableNextColumn(); Check(T("怪物秘卷标注", "monster relic hints"), Settings.MonsterRelicHints,
                T("祸福相依选秘卷时，每个候选标出怪会拿到的怪物秘卷，以及它对刷伤害有利（锁伤、鞭尸、多一命、易伤）还是有害（免伤、减伤）；敌人名字后面也标出它身上的这些秘卷。只读。",
                  "in the 祸福相依 choose panel each candidate shows the monster relic it brings and whether it helps farming; enemy labels show their relics. Read-only."));
            ImGui.TableNextColumn(); Check(T("自动丢弃秘卷", "auto-discard scrolls"), Settings.AutoDiscardScrolls,
                T("地上的秘卷落地一会后，符合下面规则的自动回收成铜币（和长按回收是同一个操作，游戏允许回收的才回收，每次回收也会加回收增益）：在保留名单里的不丢；已拥有、捡不起来的重复秘卷丢；捡起来会升级的不丢；在丢弃名单里的丢；不建议的丢；能凑灵气连接的不丢。不需要打开一键回收。",
                  "scroll drops matching the rules below are recycled for you a moment after landing (the game's own recycle; only what the game allows)."));
            ImGui.TableNextColumn(); Check(T("丢弃不建议的秘卷", "discard not-advised"), Settings.AutoDiscardBad,
                T("减少命中次数、多换弹、降低元素异常几率、降低移速的秘卷。写着降伤害的秘卷封顶时没有坏处，不算在内。", "scrolls that cost hits, reloads, element procs or speed; damage cuts do not count."));
            ImGui.TableNextColumn(); Check(T("丢弃已拥有的重复秘卷", "discard owned duplicates"), Settings.AutoDiscardOwned,
                T("显示「已拥有」、游戏不让捡的秘卷，反正只能回收。", "scrolls marked 已拥有 that the game will not let you pick."));
            ImGui.TableNextColumn(); Check(T("保留能凑灵气连接的", "keep suit pieces"), Settings.AutoDiscardKeepSuit,
                T("能让一个已经开始凑的灵气连接再进一步的秘卷不丢。", "a scroll that advances a suit you have started is kept."));
            ImGui.EndTable();
        }
        if (Grid("misc_farmdl", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("丢弃前等待", "discard delay"), Settings.AutoDiscardDelay, 0.5f, 10f, "discard_delay", "%.1f 秒",
                T("秘卷落地、可以交互之后等这么久再回收，给你时间看清。", "how long a scroll lies before it is recycled."));
            ImGui.EndTable();
        }
        if (Settings.ScrollHints.Value) GroundScrollFold();
        if (Grid("misc_pk", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("吸取距离", "pickup metres"), Settings.PickupRange, 0f, 50f, "pick_range", "%.0f 米",
                T("0 = 游戏原值；武器不会被自动拾取。", "0 = the game's own value; weapons are never auto-picked."));
            ImGui.EndTable();
        }
        if (Grid("misc_dd", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("妖气激活距离", "demon drop metres"), Settings.DemonDropRadius, 0f, 200f, "demon_range", "%.0f 米",
                T("0 = 全图；小于 6～8 米时按游戏原值。", "0 = the whole map; below 6-8 m the game's own radius applies."));
            ImGui.EndTable();
        }

        Section(T("跳过", "skip"));
        if (Grid("misc_s", 2))
        {
            ImGui.TableNextColumn(); Check(T("跳过首领过场", "skip boss cutscene"), Settings.MiscAutoSkipBossCG);
            ImGui.TableNextColumn(); Check(T("跳过更新公告", "skip update notice"), Settings.NoticeSkipAnnouncement);
            ImGui.EndTable();
        }

        Section(T("界面", "interface"));
        if (Grid("misc_u", 2))
        {
            ImGui.TableNextColumn(); Check(T("实时状态栏", "status hud"), Settings.StatusHud,
                T("屏幕右上角显示自动战斗 / 拉枪状态和当前目标。", "the top-right corner shows auto combat / pull and the current target."));
            ImGui.TableNextColumn(); SlideF(T("界面缩放", "scale"), Settings.UiScale, 0f, 3f, "ui_scale", "%.2f",
                T("0 = 自动。", "0 = automatic."));
            // v0.38.0 — 秒伤统计 (DpsMeter.cs, docs/evidence/dps-meter-evidence.md)
            ImGui.TableNextColumn(); Check(T("秒伤统计", "dps meter"), Settings.StatusHudDps,
                T("状态栏多一行：当前每秒伤害和本局最高每秒伤害，用万 / 亿 / 兆显示。换关、无限轮回都算同一局，结算后才清零，重启游戏也接着算。只统计打在敌人身上的伤害；计算在单独的线程里，只读，不改游戏。",
                  "one more status line: the current damage per second and the run's highest, in 万 / 亿 / 兆. Level changes and 轮回 are the same run; it is cleared after the settlement and survives a restart. Only damage on enemies counts; computed on its own thread, read-only."));
            ImGui.TableNextColumn(); SlideF(T("秒伤窗口", "dps window"), Settings.DpsWindow, 1f, 10f, "dps_window", "%.0f 秒",
                T("当前秒伤取最近几秒的平均：越短反应越快，数字也跳得越厉害。", "the current value averages the last N seconds: shorter reacts faster but jumps more."));
            // v0.44.0 — 总伤害 / 回收增益 (RunStats.cs, docs/evidence/hud-total-damage-recycle-evidence.md)
            ImGui.TableNextColumn(); Check(T("总伤害", "total damage"), Settings.StatusHudTotalDamage,
                T("状态栏多一行：本局总伤害，和长按队伍信息键打开的统计面板是同一个数，单位同秒伤。开着时模组每秒替你向游戏要一次这个数（就是打开那个面板时游戏发的请求），两次之间用秒伤统计的累计补上。不改游戏。",
                  "one more status line: the run's total damage, the same number as the hold-C team panel, in the DPS units. While on, the mod asks the game for it once per second (the request holding C sends); in between the DPS meter fills the gap. Changes nothing in the game."));
            ImGui.TableNextColumn(); Check(T("回收增益层数", "recycle layers"), Settings.StatusHudRecycle,
                T("状态栏多一行：当前「回收增益」层数（回收金爵 / 墨核、秘能觉醒满后再获得都会 +1；每层武器伤害 +2%、技能伤害 +10%、技能冷却 -0.5%，冷却最多 -90%）。只读。",
                  "one more status line: the current 「回收增益」 layers (+1 per golden cup / ink core recycled in the endless modes; per layer weapon damage +2%, skill damage +10%, skill cooldown -0.5%, cooldown at most -90%). Read-only."));
            // v0.46.0 — 伤害分析 (DamageProbe.cs, docs/evidence/damage-probe-evidence.md)
            ImGui.TableNextColumn(); Check(T("伤害分析", "damage analysis"), Settings.DmgProbe,
                T("按来源（武器、武器带出的技能、技能、特殊伤害、召唤物）拆分你对敌人造成的伤害：占比、秒伤、每秒命中次数、平均 / 最高 / 最常见的单发伤害、弱点和幸运一击的比例、元素构成，并列出当前武器和英雄的面板原始值；另按怪物统计血量和打在它身上计入的伤害，看溢出伤害有没有被算进去。打开后下面多一栏「伤害分析结果」，同时写进日志目录里的文本文件。只读，不改游戏。",
                  "splits the damage you deal on enemies by source (weapon, weapon-borne skill, skill, special damage, summon): share, DPS, hits per second, average / highest / most common single hit, weak-spot and lucky-hit rates, element mix, plus the raw weapon and hero panel stats. Results appear below and in a text file next to the log. Read-only."));
            ImGui.EndTable();
        }
        // v0.48.0 — 测量自动分段 / 刷伤状态栏 (DamageProbe.cs, docs/evidence/farm-assist-evidence.md)
        if (Grid("misc_farm", 2))
        {
            ImGui.TableNextColumn(); Check(T("测量自动分段", "auto segments"), Settings.DmgProbeAutoSegment,
                T("开着伤害分析时，每次换关、第一次打到首领、首领死亡时自动重新开始测量；每一段写进历史记录，并在分段对比表文件里记一行（时长、有伤害占比、全程秒伤、封顶占比、平均克制、构筑）。只读。",
                  "with damage analysis on, the measurement restarts on every level change, at a boss's first hit and at its death; each part goes to the history file and one row of the segments file. Read-only."));
            ImGui.TableNextColumn(); Check(T("刷伤状态栏", "farming hud"), Settings.StatusHudFarm,
                T("开着伤害分析时，状态栏多两行：本段全程秒伤（含没打怪的时间）、打怪秒伤、有伤害的时间占比；封顶占比、平均克制系数、每秒命中。只读。",
                  "with damage analysis on, two more status lines: run rate, fighting rate, uptime; capped share, element factor, hits per second. Read-only."));
            ImGui.EndTable();
        }
        if (Settings.DmgProbe.Value) { DamageProbeFold(); BuildProbeFold(); }
        BindRow(T("菜单键", "menu key"), Settings.MenuKey, "menu");
        BindRow(T("备用键", "fallback key"), Settings.MenuKeyFallback, "menufb");

        ImGui.Separator();
        if (ButtonT("恢复原始数值", "restore", "restore", 200f,
            "立即停止拉枪、松开合成按键、恢复光标；配置不变。", "stops the pull, releases synthetic input and restores the cursor; the config is unchanged."))
            PostAction("restore");
    }

    // ------------------------------------------------------------------ 伤害分析 (v0.46.0)

    private static readonly string[] DmgCols = { "来源", "占比", "秒伤", "实例/秒", "平均单发", "最高单发", "最常见单发", "弱点", "幸运取值", "元素" };
    private static readonly string[] DmgColsEn = { "source", "share", "dps", "hits/s", "avg hit", "max hit", "common hit", "weak", "lucky code", "element" };
    private static readonly string[] KillCols = { "怪物", "击杀", "满血起算", "平均血量", "平均计入", "计入÷血量", "一击击杀", "单发超过剩余血量", "死前剩余" };
    private static readonly string[] KillColsEn = { "monster", "kills", "from full", "avg pool", "avg counted", "counted/pool", "one-shot", "hit > pool left", "left at death" };
    private const int DmgRowsShown = 14;   // the table scrolls beyond this

    /// <summary>v0.46.0: the 伤害分析 results (DamageProbe.cs, docs/evidence/damage-probe-evidence.md). Render thread: every
    /// cell was formatted on GRAssist-DmgProbe; here it is only drawn.</summary>
    private static void DamageProbeFold()
    {
        if (!Fold("伤害分析结果", "damage analysis results")) return;
        if (ButtonT("重新开始测量", "restart", "dmg_restart", 160f,
            "清空当前统计，从下一次命中重新开始；刚结束的这一次写进日志和历史记录文件。比较不同武器时，每把枪开测前按一次。",
            "clears the numbers and starts again at the next hit; the finished measurement goes to the log and the history file."))
            PostAction("dmgreset");
        var v = DamageProbe.CurrentView;
        if (v == null)
        {
            string t = T("还没有伤害数据：对敌人开火后，这里按来源列出伤害。", "no damage yet: hit an enemy and the sources show up here.");
            Note(t);
            ImGui.TextUnformatted(t);
            return;
        }
        foreach (var line in v.Head)
        {
            FontGlyphs.Want(line);   // weapon names come from the game's table
            ImGui.TextWrapped(line);
        }
        NoteData();

        float rowH = ImGui.GetTextLineHeight() + UiScale.S(4f) + 1f;
        int shown = Math.Min(v.Rows.Length, DmgRowsShown) + 1;
        float h = shown * rowH + ImGui.GetStyle().ScrollbarSize + UiScale.S(4f);
        var flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit |
                    ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY;
        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(UiScale.S(6f), UiScale.S(2f)));
        if (ImGui.BeginTable("dmg_probe", DamageProbe.ViewCols, flags, new Vector2(0f, h)))
        {
            for (int c = 0; c < DamageProbe.ViewCols; c++)
            {
                string l = T(DmgCols[c], DmgColsEn[c]);
                Note(l);
                ImGui.TableSetupColumn(l);
            }
            ImGui.TableSetupScrollFreeze(1, 1);
            ImGui.TableHeadersRow();
            foreach (var row in v.Rows)
            {
                ImGui.TableNextRow();
                for (int c = 0; c < row.Length; c++)
                {
                    ImGui.TableNextColumn();
                    if (c == 0) FontGlyphs.Want(row[0]);
                    ImGui.TextUnformatted(row[c]);
                }
            }
            ImGui.EndTable();
        }
        // v0.46.0: 按怪物 - HP pool of the killed monsters against the damage counted on them
        if (v.Kills != null && v.Kills.Length > 0)
        {
            int kshown = Math.Min(v.Kills.Length, DmgRowsShown) + 1;
            float kh = kshown * rowH + ImGui.GetStyle().ScrollbarSize + UiScale.S(4f);
            if (ImGui.BeginTable("dmg_kills", DamageProbe.KillCols, flags, new Vector2(0f, kh)))
            {
                for (int c = 0; c < DamageProbe.KillCols; c++)
                {
                    string l = T(KillCols[c], KillColsEn[c]);
                    Note(l);
                    ImGui.TableSetupColumn(l);
                }
                ImGui.TableSetupScrollFreeze(1, 1);
                ImGui.TableHeadersRow();
                foreach (var row in v.Kills)
                {
                    ImGui.TableNextRow();
                    for (int c = 0; c < row.Length; c++)
                    {
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(row[c]);
                    }
                }
                ImGui.EndTable();
            }
        }
        ImGui.PopStyleVar();
        string note = T("单发 = 一次命中的伤害，实例 = 命中次数；秒伤和实例/秒只算有伤害的秒数。「最常见单发」占比很高，说明那个数就是封顶值，再堆加成也不会变大，只能靠更多命中。弱点一栏是弱点命中比例和弱点平均单发 ÷ 普通平均单发；幸运取值一栏是伤害包里幸运一击编码按十位分组的占比（含义还没确认，不是倍率）。怪物表里的血量 = 生命 + 护甲 + 护盾，只算从满血打起的击杀：「计入÷血量」大于 1，说明计入的伤害比怪物的血多（击杀那一下超出的部分也算进去了）；「单发超过剩余血量」是一下的伤害比当时剩下的血还多的次数和超出的总量；「死前剩余」是怪物死的时候还剩、没有经过伤害包就一次性消失的血（斩杀类效果）占血量的比例，和出现这种情况的击杀次数。",
            "single hit = one hit's damage, hits = number of hits; DPS and hits/s count only seconds with damage. A most-common single hit with a large share is the cap. Weak = weak-spot share and weak / normal average; lucky code = the packet's lucky-hit code grouped by tens (meaning unconfirmed). Monster pool = HP + armor + shield, kills from full only: counted/pool above 1 means more damage was counted than the monster had; left at death = HP that vanished without a damage packet (executions).");
        Note(note);
        ImGui.TextWrapped(note);
    }

    /// <summary>v0.48.0: the scroll drops on the map (ScrollAdvisor.Ground, main thread 2 Hz while the menu is open) with their
    /// rating, suit hint and 自动丢弃 verdict; the buttons edit the mod's own discard / keep lists (ScrollAdvisor.ApplyListAction).</summary>
    private static void GroundScrollFold()
    {
        if (!Fold("地上的秘卷", "scrolls on the map")) return;
        var rows = ScrollAdvisor.Ground;
        if (rows == null || rows.Length == 0)
        {
            string t = T("地图上没有秘卷掉落。秘卷落地后这里列出评价和自动丢弃会怎么处理；按钮把它加进丢弃名单或保留名单（以后遇到同一个秘卷都按名单处理）。",
                         "no scroll on the map. Dropped scrolls are listed here with their rating and what auto-discard would do.");
            Note(t);
            ImGui.TextWrapped(t);
            return;
        }
        string bDrop = T("丢弃", "drop"), bKeep = T("保留", "keep"), bClear = T("移出名单", "unlist");
        Note(bDrop); Note(bKeep); Note(bClear);
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            if (ImGui.SmallButton(bDrop + "##sc_d" + i)) PostAction("scroll:drop:" + r.Sid);
            ImGui.SameLine();
            if (ImGui.SmallButton(bKeep + "##sc_k" + i)) PostAction("scroll:keep:" + r.Sid);
            if (ScrollAdvisor.InDropList(r.Sid) || ScrollAdvisor.InKeepList(r.Sid))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(bClear + "##sc_c" + i)) PostAction("scroll:clear:" + r.Sid);
            }
            ImGui.SameLine();
            FontGlyphs.Want(r.Text);
            ImGui.PushStyleColor(ImGuiCol.Text, r.Col);
            ImGui.TextWrapped(r.Text);
            ImGui.PopStyleColor();
        }
        NoteData();
    }

    /// <summary>v0.47.0: 构筑数据 - BuildProbe's sections (weapons, scrolls, awakenings, blessings, suits, 魂坠, 怪奇梦境, tasks,
    /// states, the current target), one tree node each; the lines are game-table names, so they go through FontGlyphs.Want.</summary>
    private static void BuildProbeFold()
    {
        if (!Fold("构筑数据", "build data")) return;
        var v = BuildProbe.CurrentView;
        if (v == null)
        {
            string t = T("进入关卡后每 3 秒读一次：武器、秘卷、觉醒、灵佑、灵气连接、妖魂万象、怪奇梦境、天降大任、英雄和当前目标的状态。完整内容写在日志目录的构筑数据文件里。",
                         "read every 3 s in a level: weapons, scrolls, awakenings, blessings, suits, season items, modes, tasks, hero and target states. The full text goes to a file next to the log.");
            Note(t);
            ImGui.TextWrapped(t);
            return;
        }
        for (int i = 0; i < v.Sections.Length; i++)
        {
            var s = v.Sections[i];
            Note(s.Title);
            if (!ImGui.TreeNode(s.Title + "##bp" + i)) continue;
            foreach (var line in s.Lines)
            {
                FontGlyphs.Want(line);
                ImGui.TextWrapped(line);
            }
            NoteData();
            ImGui.TreePop();
        }
        string note = T("读数时间 " + v.Stamp + "。更多细节（秘卷描述、未激活套装的条件、状态参数、全部面板属性）在日志目录的构筑数据文件里。",
                        "read at " + v.Stamp + ". Details are in the build data file next to the log.");
        NoteData();
        ImGui.TextWrapped(note);
    }

    // ------------------------------------------------------------------ ESP

    private struct LabelRect { public float X, Y, W, H; }

    private static readonly EspFeature.EspItem[] _render = new EspFeature.EspItem[EspFeature.MaxItems];
    private static readonly List<LabelRect> _placed = new(64);

    // ------------------------------------------------------------------ status HUD (v0.18.0)

    private struct HudLine { public string Text; public uint Col; }

    private static readonly List<HudLine> _hudLines = new(8);
    private static readonly Vector2[] _hudSize = new Vector2[10];

    /// <summary>
    /// v0.18.0/v0.35.0: the fixed status HUD, right-aligned in the TOP-RIGHT corner of the game screen. v0.35.0 (「尽量做的
    /// 简单一些…尤其是一些显示实时状态的信息」): at most two lines - who is in charge (自动战斗 / 拉枪中 / 手动) and, while there
    /// is a target, its distance and whether the trigger is firing. The v0.34.1 lines (priority, FOV, trigger route,
    /// silent / tracking FOVs, ESP count) are gone. v0.38.0: plus the 秒伤统计 line (current DPS · run max,
    /// <see cref="DpsMeter.HudText"/>) while GUI/StatusHudDps is on.
    ///
    /// Native ImGui draw list ONLY: it is called from <c>ImGuiBackend.OnFrame</c> (before the FOV circle and
    /// the ESP, so it is drawn with the panel closed too). Without cimgui.dll there is no HUD (and no panel).
    ///
    /// Render thread: every value is a <c>Settings</c> / <see cref="Eff"/> read (plain config reads) or a
    /// <c>*Snapshot</c> field the main thread refreshed in <c>Plugin.ImGuiTick</c> (0.25 s).
    /// </summary>
    public static void DrawStatusHud(ImDrawListPtr dl)
    {
        if (ImGuiBackend.BbWidth <= 0 || ImGuiBackend.BbHeight <= 0) return;
        if (!Settings.Enabled.Value || !Settings.StatusHud.Value || !Plugin.InLevel) return;

        float s = UiScale.Value;
        if (s < 0.5f) s = 1f;
        float margin = 12f * s;   // the block's distance from the top edge and from the right edge
        float pad = 4f * s;       // the backdrop rect's padding around the text
        float gap = 2f * s;       // the spacing between two lines

        bool auto = Eff.Auto;
        bool pulling = Plugin.AimActiveSnapshot;
        const uint normal = 0xE0FFFFFF;
        const uint hot = 0xFF66FF66;   // green: 自动战斗 on, or the pull is actually pulling

        var hud = _hudLines;
        hud.Clear();
        hud.Add(new HudLine
        {
            Text = auto ? T("自动战斗", "auto combat") : pulling ? T("拉枪中", "pulling") : T("手动", "manual"),
            Col = auto || pulling ? hot : normal,
        });
        if (Plugin.AimTargetSnapshot >= 0)
            hud.Add(new HudLine
            {
                Text = T("目标 ", "target ") + Plugin.AimDistSnapshot.ToString("F0") + "m" +
                       (Plugin.AutoFireFiringSnapshot ? T(" · 开火", " · firing") : ""),
                Col = normal,
            });
        // v0.38.0: 秒伤统计 - the text is formatted on the GRAssist-Dps thread; here it is one reference read.
        if (Settings.StatusHudDps.Value)
            hud.Add(new HudLine
            {
                Text = ImGuiBackend.FontHasCjk ? DpsMeter.HudText : "DPS " + DpsMeter.Current + " max " + DpsMeter.RunMax,
                Col = normal,
            });
        // v0.44.0: 总伤害 / 回收增益 - formatted on the main thread by RunStats (4 Hz); one reference read each.
        if (Settings.StatusHudTotalDamage.Value)
            hud.Add(new HudLine
            {
                Text = ImGuiBackend.FontHasCjk ? RunStats.DamageText : "total " + RunStats.Damage,
                Col = normal,
            });
        if (Settings.StatusHudRecycle.Value)
            hud.Add(new HudLine
            {
                Text = ImGuiBackend.FontHasCjk ? RunStats.RecycleText : "recycle " + RunStats.Layers,
                Col = normal,
            });
        // v0.48.0: 刷伤状态栏 - formatted on GRAssist-DmgProbe; two reference reads
        if (Settings.StatusHudFarm.Value && ImGuiBackend.FontHasCjk)
        {
            string f1 = DamageProbe.HudFarm1, f2 = DamageProbe.HudFarm2;
            if (f1 != null) hud.Add(new HudLine { Text = f1, Col = normal });
            if (f2 != null) hud.Add(new HudLine { Text = f2, Col = normal });
        }

        // The target line carries numbers/units (m, digits), so the block is DATA for the MENU_LANG proof
        // (a label must contain no ASCII letters/digits); the CJK glyphs are in UiChars.
        NoteData();

        // Right-aligned layout: measure every line first (the backdrop needs the block's bounding box).
        int n = hud.Count;
        if (n > _hudSize.Length) n = _hudSize.Length;
        float right = ImGuiBackend.BbWidth - margin;
        float minX = right;
        float yEnd = margin;
        for (int i = 0; i < n; i++)
        {
            FontGlyphs.Want(hud[i].Text);   // v0.36.4: a character the atlas lacks is added on demand
            var size = ImGui.CalcTextSize(hud[i].Text);
            _hudSize[i] = size;
            float x = right - size.X;
            if (x < minX) minX = x;
            yEnd += size.Y + gap;
        }
        yEnd -= gap;

        var font = ImGui.GetFont();        // v0.36.4: the live font (a glyph rebuild recreates it)
        float fontSize = DrawFontSize();   // v0.32.0 (review #5): the SAME size CalcTextSize measured with
        float shadow = Math.Max(1f, 1f * s);

        // ONE translucent dark backdrop behind the whole block so the text reads on bright scenes.
        dl.AddRectFilled(new Vector2(minX - pad, margin - pad), new Vector2(right + pad, yEnd + pad), 0x60000000);

        float y = margin;
        for (int i = 0; i < n; i++)
        {
            var size = _hudSize[i];
            var pos = new Vector2(right - size.X, y);
            dl.AddText(font, fontSize, new Vector2(pos.X + shadow, pos.Y + shadow), ShadowCol, hud[i].Text);
            dl.AddText(font, fontSize, pos, hud[i].Col, hud[i].Text);
            y += size.Y + gap;
        }
    }

    /// <summary>v0.48.0: the 秘卷候选 box (ScrollAdvisor.Current, built on the main thread at 4 Hz) - left edge, a quarter down
    /// the screen, wrapped at 40 % of the width; drawn with the panel closed too. Render thread: one reference read.</summary>
    public static void DrawScrollCandidates(ImDrawListPtr dl)
    {
        if (ImGuiBackend.BbWidth <= 0 || ImGuiBackend.BbHeight <= 0 || !ImGuiBackend.FontHasCjk) return;
        if (!Settings.Enabled.Value) return;
        var c = ScrollAdvisor.Current;
        if (c == null || c.Lines == null || c.Lines.Length == 0) return;
        float s = UiScale.Value;
        if (s < 0.5f) s = 1f;
        float x = 16f * s, y = ImGuiBackend.BbHeight * 0.25f, pad = 6f * s, gap = 3f * s;
        float wrap = ImGuiBackend.BbWidth * 0.40f;
        var font = ImGui.GetFont();
        float fontSize = DrawFontSize();
        NoteData();
        FontGlyphs.Want(c.Title);
        var ts = ImGui.CalcTextSize(c.Title, false, wrap);
        float w = ts.X, h = ts.Y;
        foreach (var l in c.Lines)
        {
            FontGlyphs.Want(l.Text);
            var sz = ImGui.CalcTextSize(l.Text, false, wrap);
            if (sz.X > w) w = sz.X;
            h += gap + sz.Y;
        }
        dl.AddRectFilled(new Vector2(x - pad, y - pad), new Vector2(x + w + pad, y + h + pad), 0xA0000000);
        dl.AddText(font, fontSize, new Vector2(x, y), 0xFFFFFFFF, c.Title, wrap);
        y += ts.Y + gap;
        foreach (var l in c.Lines)
        {
            dl.AddText(font, fontSize, new Vector2(x, y), l.Col, l.Text, wrap);
            y += ImGui.CalcTextSize(l.Text, false, wrap).Y + gap;
        }
    }

    /// <summary>
    /// v0.17.0: the FOV-range circle - a fixed circle centred on the crosshair (the backbuffer centre) whose
    /// radius the MAIN thread converted from the configured FOV range (EspFeature.CollectAimCircle). It is a
    /// thin, subtle white ring so it never competes with the ESP; radius &lt;= 0 means "do not draw".
    /// </summary>
    public static void DrawAimFovCircle(ImDrawListPtr dl)
    {
        float s = UiScale.Value;
        if (s < 0.5f) s = 1f;
        float th = 1f * s;
        if (th < 1f) th = 1f;
        if (th > 2f) th = 2f;
        var c = new Vector2(ImGuiBackend.BbWidth * 0.5f, ImGuiBackend.BbHeight * 0.5f);
        // ImGui colours are 0xAABBGGRR. White = the pull's FOV range; v0.34.1: cyan = 静默FOV范围, orange = 追踪FOV范围.
        Ring(dl, c, EspFeature.AimCircleRadiusPx, 0x66FFFFFF, th);
        Ring(dl, c, EspFeature.SilentCircleRadiusPx, 0x99FFE500, th);
        Ring(dl, c, EspFeature.TrackCircleRadiusPx, 0x9900A0FF, th);

        // v0.34.1 (绘制瞄点): green dot = the target's aim point now, red cross = the lead hit point, a line between.
        if (EspFeature.AimMarkOn)
        {
            var a = new Vector2(EspFeature.AimMarkX, EspFeature.AimMarkY);
            if (Finite(a))
            {
                float rr = 4f * s;
                if (EspFeature.LeadMarkOn)
                {
                    var l = new Vector2(EspFeature.LeadMarkX, EspFeature.LeadMarkY);
                    if (Finite(l))
                    {
                        dl.AddLine(a, l, 0xAA5050FF, th);
                        dl.AddLine(new Vector2(l.X - rr, l.Y - rr), new Vector2(l.X + rr, l.Y + rr), 0xFF5050FF, th + 1f);
                        dl.AddLine(new Vector2(l.X - rr, l.Y + rr), new Vector2(l.X + rr, l.Y - rr), 0xFF5050FF, th + 1f);
                    }
                }
                dl.AddCircleFilled(a, rr * 0.75f, 0xFF66FF66, 12);
                dl.AddCircle(a, rr * 0.75f + 1f, 0xFF000000, 12, 1f);
            }
        }
    }

    /// <summary>v0.19.1/v0.34.1: one reference ring; `!(r > 0f)` also rejects NaN (every comparison with NaN is
    /// false), infinity is rejected explicitly.</summary>
    private static void Ring(ImDrawListPtr dl, Vector2 c, float r, uint col, float th)
    {
        if (!(r > 0f) || float.IsInfinity(r)) return;
        dl.AddCircle(c, r, col, 96, th);
    }

    private static bool Finite(Vector2 v) =>
        !float.IsNaN(v.X) && !float.IsNaN(v.Y) && !float.IsInfinity(v.X) && !float.IsInfinity(v.Y);

    /// <summary>Draw the ESP primitives the main thread collected this frame. Render thread.
    /// v0.8.0: thin boxes (1-2 px by scale), no fills and no tint anywhere, and every label is drawn twice -
    /// first a black shadow offset by 1 px (scaled), then the category colour on top - so the text reads on
    /// both the bright and the dark scenes. The de-overlap/clamp logic is unchanged.</summary>
    public static void DrawEsp(ImDrawListPtr dl)
    {
        int n = EspFeature.CopyForImGui(_render);
        if (n <= 0) return;

        float s = UiScale.Value;
        if (s < 0.5f) s = 1f;
        float thickness = 1f * s;
        if (thickness < 1f) thickness = 1f;
        if (thickness > 2f) thickness = 2f;          // v0.8.0: never thicker than 2 px
        var font = ImGui.GetFont();        // v0.36.4: the live font (a glyph rebuild recreates it)
        float fontSize = DrawFontSize();   // v0.32.0 (review #5): the SAME size CalcTextSize measured with
        float shadow = Math.Max(1f, 1f * s);
        _placed.Clear();

        for (int i = 0; i < n; i++)
        {
            var it = _render[i];
            float x0 = it.X0, y0 = it.Y0, x1 = it.X1, y1 = it.Y1;

            if (it.Box)
                dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), it.Col, 0f, ImDrawFlags.None, thickness);
            if (it.Line)
                dl.AddLine(new Vector2(it.LineFromX, it.LineFromY), new Vector2((x0 + x1) * 0.5f, y1), it.Col, thickness);

            if (!it.LabelOn || string.IsNullOrEmpty(it.Label)) continue;

            // v0.36.4: game names (items / monsters / NPCs) are data - a character the atlas lacks is added on demand
            // instead of rendering as "?" for the rest of the session.
            FontGlyphs.Want(it.Label);
            var size = ImGui.CalcTextSize(it.Label);
            var r = new LabelRect { X = x0 - 24f * s, Y = y0 - size.Y - 3f * s, W = size.X + 8f * s, H = size.Y + 4f * s };
            if (!Place(ref r)) continue;
            var pos = new Vector2(r.X + 4f * s, r.Y + 2f * s);
            dl.AddText(font, fontSize, new Vector2(pos.X + shadow, pos.Y + shadow), ShadowCol, it.Label);
            dl.AddText(font, fontSize, pos, it.Col, it.Label);
        }
    }

    /// <summary>
    /// v0.32.0 (review #5): the pixel size the HUD/ESP text is DRAWN at. It must equal the size
    /// <c>ImGui.CalcTextSize</c> measures with - the current font size, i.e. <c>font.FontSize * io.FontGlobalScale</c>
    /// (ImGuiBackend.OnConfig sets FontGlobalScale = 16*scale/RasterSize). Up to v0.31.0 the draw used RasterSize
    /// itself, so at 1080p the text was drawn 1.5x larger than measured (1.13x at 1440p): the right-aligned HUD ran
    /// off the screen edge, its backdrop was too small and the ESP label de-overlap rects were wrong.
    /// </summary>
    private static float DrawFontSize()
    {
        float fs = 0f;
        try { fs = ImGui.GetFontSize(); } catch { }
        if (fs > 0f) return fs;
        float s = UiScale.Value;
        return 16f * (s < 0.5f ? 1f : s);
    }

    /// <summary>v0.8.0: the label drop shadow - black at ~80 % alpha (ABGR, ImGui's IM_COL32 layout).</summary>
    private const uint ShadowCol = 0xCC000000;

    private static readonly EspFeature.BoneSeg[] _boneRender = new EspFeature.BoneSeg[EspFeature.MaxBoneSegs];

    /// <summary>
    /// v0.10.0 (feasibility §2): draw the skeleton segments EspFeature published this frame - thin 1-2 px lines
    /// with a 1 px black shadow underneath so they read on any background (same discipline as the ESP labels).
    /// </summary>
    public static void DrawBones(ImDrawListPtr dl)
    {
        int n = EspFeature.CopyBonesForImGui(_boneRender);
        if (n <= 0) return;
        float s = UiScale.Value;
        if (s < 0.5f) s = 1f;
        float th = 1f * s;
        if (th < 1f) th = 1f;
        if (th > 2f) th = 2f;
        float shadow = Math.Max(1f, 1f * s);
        for (int i = 0; i < n; i++)
        {
            var b = _boneRender[i];
            var p0 = new Vector2(b.X0, b.Y0);
            var p1 = new Vector2(b.X1, b.Y1);
            dl.AddLine(new Vector2(p0.X + shadow, p0.Y + shadow), new Vector2(p1.X + shadow, p1.Y + shadow), ShadowCol, th);
            dl.AddLine(p0, p1, b.Col, th);
        }
    }

    /// <summary>Nudge a label down until it is on screen and clear of the labels already placed this frame
    /// (same rule as the IMGUI path: a missing label beats a pile of overlapping ones).</summary>
    private static bool Place(ref LabelRect r)
    {
        float step = r.H + 2f;
        for (int i = 0; i < 3; i++)
        {
            r.X = Clamp(r.X, 0f, Math.Max(0f, ImGuiBackend.BbWidth - r.W));
            r.Y = Clamp(r.Y, 0f, Math.Max(0f, ImGuiBackend.BbHeight - r.H));
            bool hit = false;
            for (int j = 0; j < _placed.Count; j++)
            {
                var o = _placed[j];
                if (r.X < o.X + o.W && r.X + r.W > o.X && r.Y < o.Y + o.H && r.Y + r.H > o.Y) { hit = true; break; }
            }
            if (!hit) { _placed.Add(r); return true; }
            if (r.Y + r.H + step > ImGuiBackend.BbHeight) break;
            r.Y += step;
        }
        return false;
    }
}

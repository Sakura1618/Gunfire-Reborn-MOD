using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using BepInEx.Configuration;
using ImGuiNET;
using static GRAssist.UiLanguage;

namespace GRAssist;

/// <summary>
/// v0.7.0 — the GRAssist panel and ESP drawn with Dear ImGui instead of Unity IMGUI.
///
/// Everything in this class runs on the game's <b>render thread</b> (called from the native Present hook),
/// so it must never touch a Unity or game API:
/// <list type="bullet">
/// <item><description>the ESP geometry is computed on the main thread (<see cref="EspFeature.CollectWorld"/>)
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
    private const string UiCharsV500 = "除己房结算";
    private const string UiCharsV510 = "买供尽购烛龙晶柱受击点核心优先";
    private const string UiCharsV520 = "零限制半径表示全图地面处理距离单独暂未读到灵气信息飞行模式平移下降升控制键允许穿墙空旷位置子弹瞬击支持立即命中可见弱点连跳调整准星前后左右移动结束第三人称拉枪独立于普通射击仅限单人默认关闭";
    private const string UiCharsV530 = "校正逐发物理弹抵达束节奏榴动作贴近保留特殊分裂碰撞照常由游戏决定准备用于判断星环逐风无适用弹体仅副射击路径受阻暂未找到超出射程";
    public static readonly string UiChars = "中文" + UiCharsV530 + UiCharsV520 + UiCharsV510 + UiCharsV241 + UiCharsV250 + UiCharsV261 + UiCharsV263 + UiCharsV340 + UiCharsV341 + UiCharsV350 + UiCharsV364 + UiCharsV375 + UiCharsV377 + UiCharsV380 + UiCharsV390 + UiCharsV400 + UiCharsV410 + UiCharsV420 + UiCharsV430 + UiCharsV460 + UiCharsV470 + UiCharsV480 + UiCharsV500 +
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

    // Keep diagnostics for one language at a time. Key names, game data and the language
    // switch itself can legitimately use another script.
    private static string _loggedLanguage;
    private static int _langLabels, _langWrong, _langData;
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
    /// FOV is the only English acronym in Chinese control labels.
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

    private static bool HasHan(string text)
    {
        foreach (char c in text) if (c >= '\u3400' && c <= '\u9fff') return true;
        return false;
    }

    private static void Note(string label)
    {
        if (string.IsNullOrEmpty(label)) return;
        AuditLabel(label);
        if (!English && AsciiLettersOnlyInFov(label)) { _langData++; return; }
        _langLabels++;
        if (English ? HasHan(label) : HasAsciiLetter(label))
        {
            _langWrong++;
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
        string diagnostic = English ? "cjk" : "ascii";
        Plugin.Heartbeat("MENU_LANG", $"{Code} labels={_langLabels} {diagnostic}={_langWrong} data={_langData} " +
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

    /// <summary>v0.8.0: a section header that also feeds the language accounting.</summary>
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
        if (!ImGui.IsItemHovered()) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + UiScale.S(400f));
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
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
        var key = Key(e);
        var ed = EditFor(key);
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
        bool clicked = ImGui.Checkbox(label + "###" + key, ref v);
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
        // Localize only the preview and visible choices. opts holds the persisted values.
        float width = CtlW;
        if (display != null)
            foreach (string choice in opts)
                width = Math.Max(width, ImGui.CalcTextSize(Disp(opts, display, choice)).X + ImGui.GetFrameHeight() + UiScale.S(12f));
        ImGui.SetNextItemWidth(width);
        if (display != null) Note(Disp(opts, display, cur));
        if (ImGui.BeginCombo("##" + id, Disp(opts, display, cur)))
        {
            for (int i = 0; i < opts.Length; i++)
            {
                bool sel = string.Equals(cur, opts[i], StringComparison.OrdinalIgnoreCase);
                string text = Disp(opts, display, opts[i]);
                if (display == null) NoteData(); else Note(text);
                if (ImGui.Selectable(text + "###" + id + i, sel))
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

    /// <summary>Keyboard tokens are data. Camera mode tokens need friendly names in both languages.</summary>
    private static string Disp(string[] opts, string[] display, string token)
    {
        if (display == null) return token;
        for (int i = 0; i < opts.Length && i < display.Length; i++)
            if (string.Equals(opts[i], token, StringComparison.OrdinalIgnoreCase))
            {
                if (!English) return display[i];
                return opts[i] switch
                {
                    "FREE" => "Free", "FIXED" => "Fixed", "LION_FREE" => "Lion", "WIN_GOD" => "Invincible",
                    "Weak" => "Weak spot", _ => opts[i],
                };
            }
        return token;
    }

    private static readonly string[] LockModes = { "Soft", "Hard" };
    private static readonly string[] LockModesZh = { "软锁", "强锁" };
    private static readonly string[] KeyModes = { "Hold", "Toggle" };
    private static readonly string[] KeyModesZh = { "按住", "切换" };
    private static readonly string[] Hitboxes = { "Auto", "Weak", "Body" };
    private static readonly string[] HitboxesZh = { "自动", "弱点", "身体" };
    private static readonly string[] ViewModes = { "FREE", "FIXED", "LION_FREE", "WIN_GOD" };
    private static readonly string[] ViewModesZh = { "自由视角", "固定视角", "狮子自由", "无敌视角" };
    private static readonly string[] JumpModes = { "Always", "Hold", "Toggle" };
    private static readonly string[] JumpModesZh = { "始终", "按住", "切换" };
    private static readonly string[] Priorities = { "Crosshair", "Distance" };
    private static readonly string[] PrioritiesZh = { "靠近准星", "距离最近" };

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
        captureKey == "menu" || captureKey == "menufb" || captureKey == "recycle" || captureKey == "auto" || captureKey == "flight";

    private static void BindRow(string label, ConfigEntry<string> e, string captureKey, string tip = null)
    {
        Note(label);
        NoteData();   // the key name itself (LeftAlt, Mouse3…) is user data, not a UI label
        if (tip != null) Note(tip);
        ImGui.TextUnformatted(label + ": " + Binds.Label(e.Value));
        if (tip != null) Tip(tip);   // v0.24.0: optional hover text on the label (existing rows pass nothing)
        ImGui.SameLine();
        if (Plugin.Capturing == captureKey)
            ImGui.TextUnformatted(T("请按任意键…(按退出键取消)", "Press a key (Esc to cancel)"));
        else if (ImGui.Button(T("点击绑定", "Rebind") + "###cap_" + captureKey))
            PostAction("capture:" + captureKey);
        ComboRow(T("常用键", "Presets"), e, KeyboardOnly(captureKey) ? KeyOnlyOptions : BindOptions, "bind_" + captureKey);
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
        }
        if (_loggedLanguage != Code)
        {
            _loggedLanguage = Code;
            _langLabels = _langWrong = _langData = 0;
            _langNextLog = 0;
            _langComplete = false;
            _langBad.Clear();
            _langPages.Clear();
            string pages = T("战斗,视觉,技能,杂项", "Combat,Visuals,Skills,Misc");
            Plugin.Heartbeat("MENU_PAGES", $"pages={pages} lang={Code} theme=StyleColorsDark(stock)");
        }

        ImGui.SetNextWindowPos(new Vector2(20f * s, 20f * s), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(620f * s, 560f * s), ImGuiCond.FirstUseEver);
        // v0.8.0: no window tint of our own - the panel is the stock ImGui Dark theme (StyleColorsDark is
        // applied once in the native backend), so the previous SetNextWindowBgAlpha(0.94) override is gone.

        bool open = true;
        if (!ImGui.Begin(T("辅助面板", "GRAssist") + "###graassist", ref open, ImGuiWindowFlags.NoCollapse))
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
        ImGui.TextUnformatted($"{T("版本", "Version")} {BuildInfo.Version}    {T("菜单键", "Menu key")}: {Settings.MenuKey.Value}");
        NoteData();
        // Show the destination language even if the reader cannot understand the current one.
        string next = English ? "中文" : "English";
        if (ImGuiBackend.FontHasCjk)
        {
            float width = ImGui.CalcTextSize(next).X + 2f * ImGui.GetStyle().FramePadding.X;
            float x = ImGui.GetContentRegionAvail().X - width;
            if (x > ImGui.GetItemRectSize().X + ImGui.GetStyle().ItemSpacing.X)
                ImGui.SameLine(ImGui.GetCursorPosX() + x);
            if (ImGui.SmallButton(next + "###language"))
                PostSet(Settings.Language, English ? "zh" : "en");
        }
        else
        {
            ImGui.TextDisabled("English (Chinese font unavailable)");
        }
        ImGui.Separator();

        if (ImGui.BeginTabBar("##gra_tabs"))
        {
            // v0.35.0: three pages (the user: 「GUI现在还是太复杂了，尽量做的简单一些」) - 战斗 (自动战斗 + the manual
            // switches), 视觉, 杂项. The v0.34.1 pages 暴力 / 瞄准 / 子弹 / 自动扳机 / 界面 / 调试 are folded in or gone.
            if (ImGui.BeginTabItem(T("战斗###combat", "Combat###combat"))) { PageCombat(); ImGui.EndTabItem(); LogLang(T("战斗", "Combat")); }
            if (ImGui.BeginTabItem(T("视觉###visuals", "Visuals###visuals"))) { PageEsp(); ImGui.EndTabItem(); LogLang(T("视觉", "Visuals")); }
            // v0.42.0: 技能 - its own page because every hero / 魂坠 needs its own adapter row (the user: 「这个作为GUI中新的总分类，
            // 因为后面补充适配需要挺大的篇幅」).
            if (ImGui.BeginTabItem(T("技能###skills", "Skills###skills"))) { PageSkill(); ImGui.EndTabItem(); LogLang(T("技能", "Skills")); }
            if (ImGui.BeginTabItem(T("杂项###misc", "Misc###misc"))) { PageMisc(); ImGui.EndTabItem(); LogLang(T("杂项", "Misc")); }
            ImGui.EndTabBar();
        }

        ImGui.End();
    }

    /// <summary>v0.8.0: a 2/3-column grid so related settings share a row (the panel is much shorter now).</summary>
    private static bool Grid(string id, int cols)
    {
        // English labels need more room, especially for key modes and drop categories.
        float available = ImGui.GetContentRegionAvail().X;
        if (available < UiScale.S(510f)) cols = 1;
        else if (English && available < UiScale.S(780f)) cols = Math.Min(cols, 2);
        return ImGui.BeginTable("g_" + id + cols, cols, ImGuiTableFlags.SizingFixedFit);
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
        Section(T("自动战斗", "Auto combat"));
        if (Grid("cb_a", 3))
        {
            ImGui.TableNextColumn(); Check(T("总开关", "Enable mod"), Settings.Enabled,
                T("关闭后所有功能停止，改过的游戏状态全部还原。", "Turn off all features and restore the game values changed by the mod."));
            ImGui.TableNextColumn(); Check(T("自动战斗", "Auto combat"), Settings.AutoCombat,
                T("只需控制视角和移动：模组自己选目标、自己开火，无扩散、无后坐力、静默自瞄、子弹追踪、弹道预判、屏蔽武器吸附一起生效；遇到烛龙时优先击破晶柱受击点，再攻击可受伤的核心。被墙或盾挡住时不开火。关掉后恢复原设置。默认关闭。",
                  "You control movement and the camera. The mod selects targets and shoots when it has a clear shot. Against Zhulong it prioritizes exposed crystal nodes, then the vulnerable core. It also enables silent aim, tracking and lead, removes recoil and spread, and blocks weapon snap. Turn this off to use your own settings again."));
            ImGui.TableNextColumn(); Check(T("解除伤害上限", "Remove damage caps"), Settings.RemoveDamageCaps,
                T("单人或自己当房主时，自动解除武器和技能的单次伤害上限。超大数字只限制显示，不影响结算。默认关闭。",
                  "Automatically remove the weapon and skill hit limits in solo runs and runs you host. Only the display of very large numbers is capped. Off by default."));
            ImGui.EndTable();
        }
        BindRow(T("切换键", "Toggle key"), Settings.AutoCombatKey, "auto",
            T("游戏中按这个键开关自动战斗（只能是键盘键）。", "Press this keyboard key in game to toggle auto combat."));

        Check(T("子弹瞬击", "Instant hit"), Settings.InstantHit,
            T("仅限单人。射击时优先打向可见弱点。物理弹保留最后一段碰撞，光束按原有节奏结算。星环、逐风和近战挥砍保持原样。刚触发表示模组已处理本次射击，命中由游戏判定。独立于自动战斗，默认关闭。",
              "Solo only. Aim supported shots at exposed weak spots. Physical rounds keep their final approach and beams keep their damage ticks. Rings, melee swings and weapon 1606 are unchanged. Triggered means a shot was adjusted. The game decides hits. Off by default."));
        Section(T("拉枪", "Aim assist"));
        if (Grid("cb_p", 3))
        {
            ImGui.TableNextColumn(); Check(T("拉枪开关", "Camera pull"), Settings.AimEnable,
                T("按住绑定键时把准星拉向目标。自动战斗不拉镜头，镜头始终由你控制。", "Hold the bound key to move the crosshair toward the target. Auto combat leaves the camera under your control."));
            ImGui.TableNextColumn(); ComboRow(T("锁定模式", "Lock mode"), Settings.AimLockMode, LockModes, "aim_lock", LockModesZh);
            ImGui.TableNextColumn(); SlideI(T("强度", "Strength"), Settings.AimStrength, 0, 100, "aim_strength", "%d %%");
            ImGui.EndTable();
        }
        BindRow(T("绑定", "Aim key"), Settings.AimBind, "aim");
        if (Grid("cb_p2", 1))
        {
            ImGui.TableNextColumn(); ComboRow(T("触发方式", "Key mode"), Settings.AimTriggerMode, KeyModes, "aim_trigger", KeyModesZh);
            ImGui.EndTable();
        }

        // the switches 自动战斗 takes over: greyed out while it is on (Eff reads them as on)
        ImGui.BeginDisabled(auto);
        try { DisabledWhileAuto(); }
        finally { ImGui.EndDisabled(); }   // never leave the disabled stack unbalanced
        if (auto)
        {
            string note = T("自动战斗开启中：灰色的开关由模组接管。", "Auto combat controls the grayed-out settings.");
            Note(note);
            ImGui.TextWrapped(note);
        }

        Section(T("目标", "Target selection"));
        if (Grid("cb_t", 2))
        {
            ImGui.TableNextColumn(); ComboRow(T("击打部位", "Aim point"), Settings.AimHitbox, Hitboxes, "aim_hitbox", HitboxesZh,
                T("自动 = 子弹打得到弱点就打弱点（按游戏自己的弱点判定），被挡住时打身体；盾牌后的部位不打。" +
                  "弱点 = 总是打弱点；没有弱点的怪（例如很小的一刀怪）打身体中心。身体 = 打身体中心。",
                  "Auto aims at an exposed weak spot, then the body. It avoids shielded areas. " +
                  "Weak prioritizes weak spots and uses the center of the body for enemies without one. Body always aims at the center."));
            ImGui.TableNextColumn(); SlideF(T("最大距离", "Max range"), Settings.AimMaxRange, 5f, 300f, "aim_range", T("%.0f 米", "%.0f m"),
                T("超过这个距离的敌人不会被选为目标。", "Ignore enemies beyond this distance."));
            ImGui.EndTable();
        }
        if (Plugin.InstantActiveSnapshot)
        {
            string note = T("子弹瞬击生效中，优先选择可见弱点。", "Instant hit is prioritizing exposed weak spots.");
            Note(note);
            ImGui.TextWrapped(note);
        }
        if (Fold("选敌与标记", "Targeting and markers") && Grid("target_tune", 2))
        {
            ImGui.TableNextColumn(); ComboRow(T("优先目标", "Priority"), Settings.AimPriority,
                Priorities, "aim_priority", PrioritiesZh);
            ImGui.TableNextColumn(); SlideF(T("换目标门槛", "Switch margin"), Settings.AimSwitchMargin, 0f, 100f,
                "aim_margin", "%.0f %%",
                T("新目标比当前目标好多少才切换。越大越不容易转火。", "A higher margin makes it harder for a new target to replace the current one."));
            ImGui.TableNextColumn(); SlideF(T("软锁角度", "Soft cone"), Settings.AimConeDegrees, 0f, 45f, "aim_soft_cone", "%.1f°");
            ImGui.TableNextColumn(); SlideF(T("强锁角度", "Hard cone"), Settings.AimHardConeDegrees, 0f, 45f, "aim_hard_cone", "%.1f°");
            ImGui.TableNextColumn(); Check(T("显示瞄准范围", "Show aim cone"), Settings.AimDrawFovRange,
                T("手动瞬击和拉枪使用当前锁定模式的角度。全向选敌不受该角度限制。", "Manual instant hit and camera pull use the active cone. Full-circle selection ignores this limit."));
            ImGui.TableNextColumn(); Check(T("显示瞄点", "Show aim point"), Settings.AimDrawAimPoint);
            ImGui.EndTable();
        }
        LogRects("master");   // keeps the harness's widget-rect calibration alive (MENU_RECTS)
    }

    /// <summary>v0.35.0: the 战斗 rows 自动战斗 takes over (drawn inside BeginDisabled while it is on).</summary>
    private static void DisabledWhileAuto()
    {
        Section(T("自动扳机", "Auto fire"));
        if (Grid("cb_f", 2))
        {
            ImGui.TableNextColumn(); Check(T("扳机开关", "Auto fire"), Settings.AutoFireEnable,
                T("按住（或切换开启）绑定键时，子弹能打到目标就自动开火；自己选目标，不必按瞄准键。", "While active, the trigger selects a target and fires when a shot can land. The aim key is optional."));
            ImGui.TableNextColumn(); ComboRow(T("触发方式", "Key mode"), Settings.AutoFireTriggerMode, KeyModes, "af_trigger", KeyModesZh);
            ImGui.TableNextColumn(); Check(T("双持两枪齐射", "Fire both guns"), Settings.AutoFireDualWield,
                T("獒乌「精英双持」时，开火键和武器技能键各开一把枪。打开后扳机开火时同时按住右键，两把枪一起打；游戏里的「双持开火模式」选默认或反转都一样。双持结束立即松开右键；你自己按着右键时不再代按。",
                  "During Ao Bai's Dual-Wield, auto fire holds the right mouse button to shoot both guns in either firing mode. It releases the button when Dual-Wield ends and respects manual input."));
            ImGui.EndTable();
        }
        BindRow(T("绑定", "Fire key"), Settings.AutoFireBind, "autofire");

        Section(T("子弹", "Shots"));
        if (Grid("cb_s", 3))
        {
            ImGui.TableNextColumn(); Check(T("静默自瞄", "Silent aim"), Settings.SilentAim,
                T("不动镜头，子弹直接打向目标。", "Direct shots toward the target without moving the camera."));
            ImGui.TableNextColumn(); Check(T("子弹追踪", "Bullet tracking"), Settings.BulletTracking,
                T("打出去的子弹会追着目标飞。", "Projectiles home in on the target after firing."));
            ImGui.TableNextColumn(); Check(T("弹道预判", "Lead targets"), Settings.AimPredictLead,
                T("按目标的移动打提前量。", "Aim ahead of moving targets."));
            ImGui.TableNextColumn(); Check(T("无后坐力", "No recoil"), Settings.RecoilOff,
                T("开枪时镜头不再上跳。默认开启。", "Remove camera kick when firing. Enabled by default."));
            ImGui.TableNextColumn(); Check(T("无扩散", "No spread"), Settings.SpreadOff,
                T("子弹沿准星中心飞出。默认开启。", "Fire along the center of the crosshair. Enabled by default."));
            ImGui.TableNextColumn(); Check(T("屏蔽武器吸附", "Block aim snap"), Settings.AimNoAdsSnap,
                T("「追猎」等武器的右键吸附（三档）不再拽动镜头，右键其它功能照常。", "Prevent weapon skills from pulling the camera toward an enemy. Other right-click actions still work."));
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
        bool hit = ImGui.Button(label + "###" + id, new Vector2(UiScale.S(width), 0f));
        if (tipZh != null) Tip(T(tipZh, tipEn));
        return hit;
    }

    /// <summary>v0.35.0: a collapsed-by-default group (the rarely used rows: drop groups, styles, colours).</summary>
    private static bool Fold(string zh, string en)
    {
        string label = T(zh, en);
        Note(label);
        return ImGui.CollapsingHeader(label + "###fold_" + en);
    }

    // ------------------------------------------------------------------ 视觉 (v0.35.0)

    private static void PageEsp()
    {
        Section(T("透视", "ESP overlay"));
        if (Grid("esp_a", 4))
        {
            ImGui.TableNextColumn(); Check(T("透视开关", "Enable ESP"), Settings.EspEnable);
            ImGui.TableNextColumn(); Check(T("敌人", "Enemies"), Settings.EspEnemies);
            ImGui.TableNextColumn(); Check(T("宝箱", "Chests"), Settings.EspChests);
            ImGui.TableNextColumn(); Check(T("掉落", "Drops"), Settings.EspDrops);
            ImGui.TableNextColumn(); Check(T("传送门", "Portals"), Settings.EspPortals);
            ImGui.TableNextColumn(); Check(T("人物单位", "NPCs"), Settings.EspNpcs,
                T("商人、工匠、灵佑使等可交互人物；交互过的会隐藏。", "Show interactive NPCs such as peddlers and craftsmen. Hide them after use."));
            ImGui.TableNextColumn(); Check(T("金库", "Vaults"), Settings.EspVault);
            ImGui.TableNextColumn(); Check(T("其他", "Other"), Settings.EspOther);
            ImGui.EndTable();
        }
        if (Grid("esp_b", 2))
        {
            ImGui.TableNextColumn(); Check(T("过滤开过的宝箱", "Hide opened chests"), Settings.EspFilterOpenedChests);
            ImGui.TableNextColumn(); Check(T("掉落物显示真实名称", "Show item names"), Settings.EspDropItemNames);
            ImGui.EndTable();
        }
        // v0.23.0: 掉落分类 - the 12 per-group sub-toggles of 掉落 (the master row above stays the kill switch).
        if (Fold("掉落分类", "Drop groups") && Grid("esp_dg", 4))
        {
            ImGui.TableNextColumn(); Check(T("武器", "Weapons"), Settings.DropWeapons);
            ImGui.TableNextColumn(); Check(T("弹药", "Ammo"), Settings.DropAmmo);
            ImGui.TableNextColumn(); Check(T("手雷/投掷", "Throwables"), Settings.DropThrowables);
            ImGui.TableNextColumn(); Check(T("药品/食物", "Consumables"), Settings.DropConsumables);
            ImGui.TableNextColumn(); Check(T("金币/精魄", "Currency"), Settings.DropCurrency);
            ImGui.TableNextColumn(); Check(T("秘卷/遗物", "Scrolls"), Settings.DropRelics);
            ImGui.TableNextColumn(); Check(T("钥匙/任务", "Keys"), Settings.DropKeys);
            ImGui.TableNextColumn(); Check(T("图纸/材料", "Materials"), Settings.DropMaterials);
            ImGui.TableNextColumn(); Check(T("赛季物品", "Season items"), Settings.DropSeason);
            ImGui.TableNextColumn(); Check(T("复活", "Revive"), Settings.DropRevive);
            ImGui.TableNextColumn(); Check(T("宝藏/特殊", "Special"), Settings.DropSpecial);
            ImGui.TableNextColumn(); Check(T("未知掉落", "Unknown"), Settings.DropUnknown);
            ImGui.EndTable();
        }
        if (Fold("显示样式", "Display style") && Grid("esp_st", 4))
        {
            ImGui.TableNextColumn(); Check(T("敌人方框", "Enemy boxes"), Settings.EspEnemyBoxes);
            ImGui.TableNextColumn(); Check(T("敌人文字", "Enemy labels"), Settings.EspEnemyLabels);
            ImGui.TableNextColumn(); Check(T("敌人连线", "Enemy lines"), Settings.EspEnemyLines);
            ImGui.TableNextColumn(); Check(T("敌人距离", "Enemy distance"), Settings.EspEnemyDistance);
            ImGui.TableNextColumn(); Check(T("物品方框", "Item boxes"), Settings.EspItemBoxes);
            ImGui.TableNextColumn(); Check(T("物品文字", "Item labels"), Settings.EspItemLabels);
            ImGui.TableNextColumn(); Check(T("物品连线", "Item lines"), Settings.EspItemLines);
            ImGui.TableNextColumn(); Check(T("物品距离", "Item distance"), Settings.EspItemDistance);
            ImGui.EndTable();
        }

        Section(T("描边与骨骼", "Outline and skeleton"));
        if (Grid("esp_o", 3))
        {
            ImGui.TableNextColumn(); Check(T("描边开关", "Outline"), Settings.OutlineEnable);
            ImGui.TableNextColumn(); Check(T("隔墙可见", "Through walls"), Settings.OutlineThroughWalls);
            ImGui.TableNextColumn(); Check(T("骨骼开关", "Skeleton"), Settings.SkeletonEnable);
            ImGui.EndTable();
        }

        if (Fold("绘制范围与数量", "Drawing limits") && Grid("esp_limits", 2))
        {
            ImGui.TableNextColumn(); SlideF(T("透视距离", "Overlay range"), Settings.EspMaxDistance, 1f, 300f, "esp_range", T("%.0f 米", "%.0f m"));
            ImGui.TableNextColumn(); SlideI(T("标记上限", "Marker limit"), Settings.EspMaxDraw, 1, EspFeature.MaxItems, "esp_limit");
            ImGui.TableNextColumn(); SlideF(T("描边距离", "Outline range"), Settings.OutlineRange, 1f, 300f, "outline_range", T("%.0f 米", "%.0f m"));
            ImGui.TableNextColumn(); SlideF(T("描边宽度", "Outline width"), Settings.OutlineWidth, Extra.OutlineWidthMin, Extra.OutlineWidthMax, "outline_width", "%.3f");
            ImGui.TableNextColumn(); SlideF(T("骨骼距离", "Skeleton range"), Settings.SkeletonRange, 5f, 300f, "bone_range", T("%.0f 米", "%.0f m"));
            ImGui.TableNextColumn(); SlideI(T("骨骼人数", "Skeleton limit"), Settings.SkeletonMaxEnemies, 1, 16, "bone_limit");
            ImGui.TableNextColumn(); Check(T("只画主要骨骼", "Major bones only"), Settings.SkeletonMajorOnly);
            ImGui.EndTable();
        }

        Section(T("视角", "View"));
        if (Grid("esp_v", 3))
        {
            ImGui.TableNextColumn(); Check(T("第三人称开关", "Third person"), Settings.TpsEnable);
            ImGui.TableNextColumn(); ComboRow(T("第三人称模式", "Camera"), Settings.TpsMode,
                ViewModes, "tps_mode",
                ViewModesZh);
            ImGui.TableNextColumn(); Check(T("视野开关", "Custom FOV"), Settings.FovEnable);
            ImGui.EndTable();
        }
        if (Grid("esp_v2", 2))
        {
            ImGui.TableNextColumn(); Check(T("第三人称拉枪", "Third-person pull"), Settings.TpsAimInTps,
                T("第三人称下允许用拉枪绑定键调整准星。静默自瞄和自动战斗独立生效。默认关闭。",
                  "Allow the aim key to pull the camera in third person. Silent aim and Auto combat work independently. Off by default."));
            ImGui.TableNextColumn(); SlideF(T("视野角度", "FOV"), Settings.FovValue, 60f, 140f, "fov_value", T("%.0f 度", "%.0f deg"),
                T("开镜时游戏自身的缩放优先。", "The game's zoom takes priority while aiming down sights."));
            ImGui.EndTable();
        }

        if (Fold("颜色", "Colors") && Grid("esp_c", 3))
        {
            ImGui.TableNextColumn(); ColorRow(T("敌人", "Enemy"), Settings.ColEnemy, new Vector3(1f, 0.23f, 0.19f), "col_enemy");
            ImGui.TableNextColumn(); ColorRow(T("宝箱", "Chest"), Settings.ColChest, new Vector3(1f, 0.84f, 0f), "col_chest");
            ImGui.TableNextColumn(); ColorRow(T("掉落", "Drop"), Settings.ColDrop, new Vector3(1f, 1f, 1f), "col_drop");
            ImGui.TableNextColumn(); ColorRow(T("传送门", "Portal"), Settings.ColPortal, new Vector3(1f, 0f, 1f), "col_portal");
            ImGui.TableNextColumn(); ColorRow(T("人物", "NPC"), Settings.ColNpc, new Vector3(1f, 0.41f, 0.71f), "col_npc");
            ImGui.TableNextColumn(); ColorRow(T("金库", "Vault"), Settings.ColVault, new Vector3(1f, 0.65f, 0f), "col_vault");
            ImGui.TableNextColumn(); ColorRow(T("其他", "Other"), Settings.ColOther, new Vector3(0.5f, 0.5f, 0.5f), "col_other");
            ImGui.TableNextColumn(); ColorRow(T("描边", "Outline"), Settings.ColOutline, new Vector3(1f, 0.23f, 0.19f), "col_outline");
            ImGui.TableNextColumn(); ColorRow(T("骨骼", "Skeleton"), Settings.ColSkeleton, new Vector3(0f, 0.9f, 1f), "col_skeleton");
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
        Section(T("自动技能", "Auto skills"));
        if (Grid("sk_a", 2))
        {
            ImGui.TableNextColumn(); Check(T("自动技能开关", "Auto skills"), Settings.AutoSkillEnabled,
                T("战斗中，已适配的技能一能放就由模组替你放；没适配的技能不碰。施放走游戏自己的按键入口，放之前先按游戏自己的条件判断（冷却、能量、武器、禁用），所以不会刷「冷却中」「能量不足」之类的提示。暂停、切出游戏、过场、打开面板或商店、死亡时不放。默认关闭。",
                  "Cast supported skills in combat when cooldown, energy and weapon requirements are met. Pauses when the game loses focus, during cutscenes, while a menu or shop is open, when paused or when dead. Off by default."));
            ImGui.TableNextColumn(); SlideF(T("战斗判定距离", "Combat radius"), Settings.AutoSkillCombatRange, 0f, 150f, "sk_range", T("%.0f 米", "%.0f m"),
                T("这个距离内有活着的怪就算战斗中（怪物列表取自游戏自己的「战斗中」判定）。0 = 本关只要有活着的怪就算。",
                  "Combat starts when a living enemy is within range. Set this to 0 to count any living enemy in the level."));
            ImGui.EndTable();
        }

        // no Latin key letters in the labels / tips: MENU_LANG ascii=0 (the keys are named by their game titles)
        Section(T("英雄技能（主要技能键）", "Primary skill"));
        if (Grid("sk_e", 2))
        {
            ImGui.TableNextColumn(); Check(T("獒乌·精英双持", "Ao Bai - Dual-Wield"), Settings.AutoSkillAoWuDualWield,
                T("战斗中、不在双持时，精英双持一好就替你放。冷却没好、两个武器槽没都装枪、当前武器不能双持、技能被禁用时不放；放了 2 秒还没进入双持就停 8 秒再试。双持中两把枪一起开火见「战斗」页的「双持两枪齐射」。",
                  "Activate Dual-Wield in combat when ready and both weapons are eligible. If it fails to start within 2 seconds, wait 8 seconds before retrying. Use Fire both guns on the Combat tab to shoot both weapons."));
            ImGui.EndTable();
        }

        Section(T("魂坠技能（魂坠键）", "Soul Pendant"));
        if (Grid("sk_g", 2))
        {
            ImGui.TableNextColumn(); Check(T("陆吾护盾", "Lu Wu's Shield"), Settings.AutoSkillLuWuShield,
                T("战斗中能量一够就放（每次消耗 30 点），能量回得快时会接连放好几次叠加护盾。冷却中、能量不足、被禁用时不放。装了「无法主动施放、进入战斗后自动施放」的魂玉时交给游戏自己放。不模拟按键（游戏里这个键还会触发套装技能和秘器回收），只调用其中魂坠那一部分。",
                  "Cast the shield in combat when ready. Each cast costs 30 energy and stacks with previous shields. If a gem handles automatic casting, the game takes over. Other actions bound to the same key stay untouched."));
            ImGui.EndTable();
        }

        string note = T("其它英雄和魂坠还没有适配，不会自动释放。", "Other heroes and pendants require manual activation.");
        Note(note);
        ImGui.TextWrapped(note);
    }

    // ------------------------------------------------------------------ 杂项 (v0.35.0)

    /// <summary>v0.35.0 — 杂项: movement, the map helpers, the two login/boss skips and the interface (what used to be the
    /// 界面 page). The old 调试 page is gone with its live status block; 恢复原始数值 stays.</summary>
    private static void PageMisc()
    {
        Section(T("飞行", "Flight"));
        if (Grid("misc_flight", 2))
        {
            ImGui.TableNextColumn(); Check(T("飞行模式", "Flight mode"), Settings.FlightEnabled,
                T("仅限单人。前后左右移动键控制水平移动，跳跃键上升，控制键下降。飞行时暂停连跳和移速调节。默认关闭。",
                  "Solo only. Move horizontally with WASD, climb with Jump and descend with Ctrl. Flight suspends bunny hop and speed adjustments. Off by default."));
            ImGui.TableNextColumn(); Check(T("允许穿墙", "No clip"), Settings.FlightNoClip,
                T("仅在飞行时生效。请先回到空旷位置再关闭穿墙或结束飞行。默认关闭。",
                  "Only applies in flight. Move into open space before disabling this option or ending flight. Off by default."));
            ImGui.EndTable();
        }
        if (Grid("misc_flight_speed", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("飞行速度", "Flight speed"), Settings.FlightSpeed, 1f, 80f,
                "flight_speed", T("%.1f 米/秒", "%.1f m/s"));
            ImGui.EndTable();
        }
        BindRow(T("飞行开关按键", "Flight key"), Settings.FlightKey, "flight",
            T("按此键切换飞行，仅支持键盘。", "Press to toggle flight. Keyboard only."));

        Section(T("连跳", "Bunny hop"));
        if (Grid("misc_b", 2))
        {
            ImGui.TableNextColumn(); Check(T("连跳开关", "Jump on landing"), Settings.BhopEnabled,
                T("落地即自动跳；失焦、暂停、换关、死亡或菜单打开时立即松开。", "Jump as soon as you land. Stops on focus loss, pause, level change, death or opening the menu."));
            ImGui.TableNextColumn(); ComboRow(T("连跳模式", "Key mode"), Settings.BhopMode,
                JumpModes, "rage_bhopmode", JumpModesZh);
            ImGui.EndTable();
        }
        BindRow(T("连跳绑定", "Jump key"), Settings.BhopBind, "bhop",
            T("按住 / 切换模式下用的键（默认空格键）。", "Hold and Toggle use this key. The default is Space."));

        // v0.37.0 — 移速调节 (MoveSpeed.cs, docs/evidence/move-speed-evidence.md)
        Section(T("移速", "Movement"));
        if (Grid("misc_mv", 2))
        {
            ImGui.TableNextColumn(); Check(T("移速调节", "Adjust speed"), Settings.MoveEnabled,
                T("按倍率放大或缩小英雄移速，再按上限截断。只改这一帧的移动速度，不改游戏数值，关掉立即恢复；技能冲刺不受影响。提速只建议单人使用。",
                  "Scale movement speed and apply the speed limit. Dashes stay unchanged. Switching this off restores normal speed immediately. For solo play only."));
            ImGui.TableNextColumn(); SlideF(T("移速倍率", "Multiplier"), Settings.MoveMultiplier, 0.2f, 3f, "move_mult", T("%.2f 倍", "%.2fx"),
                T("1 = 游戏原速；0.5 = 一半，2 = 两倍。", "1 is normal speed, 0.5 is half speed and 2 is double speed."));
            ImGui.EndTable();
        }
        if (Grid("misc_mv2", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("移速上限", "Speed limit"), Settings.MoveMaxSpeed, 0f, 30f, "move_cap", T("%.1f 米/秒", "%.1f m/s"),
                T("0 = 不限。英雄基础移速约 5～6 米/秒；无限轮回里加成太多、跑酷关跳不准时，设成 6 左右。",
                  "0 removes the limit. Base speed is around 5 to 6 m/s. Try 6 for platforming when bonuses make movement too fast."));
            ImGui.EndTable();
        }

        Section(T("地图", "Map"));
        if (Grid("misc_m", 2))
        {
            ImGui.TableNextColumn(); Check(T("一键回收开关", "Quick recycle"), Settings.RecycleEnabled,
                T("按回收键把地图上所有可回收的掉落武器回收成铜币；打开「回收秘卷」后也回收秘卷。", "Press the recycle key to turn eligible weapons across the map into copper. Enable Recycle scrolls to include scrolls."));
            ImGui.TableNextColumn(); Check(T("吸取范围", "Extend pickup range"), Settings.PickupEnabled);
            // v0.37.7 — 开火时可互动 (InteractFire.cs, docs/evidence/interact-while-firing-evidence.md)
            ImGui.TableNextColumn(); Check(T("开火时可互动", "Interact while firing"), Settings.MiscInteractWhileFiring,
                T("开火时（含自动扳机、自动战斗）游戏会藏起互动提示，按互动键没反应，长按回收键也会被打断。打开后能边开火边用互动键开宝箱、找商人、拾取掉落物和夜姬丸关的炮弹，也能长按回收键回收武器和秘卷。开镜、技能明确禁止互动或打开面板时照旧。关掉立即恢复。",
                  "Allow interaction and hold-to-recycle while firing, including auto fire. Aiming down sights, skills that block interactions and open menus can still prevent use."));
            // v0.39.0 — 自动激活妖气掉落物 (DemonDrop.cs, docs/evidence/demon-drop-evidence.md)
            ImGui.TableNextColumn(); Check(T("自动激活妖气掉落物", "Trigger demon drops"), Settings.DemonDropAutoTrigger,
                T("妖气掉落物要走到它身边 6～8 米内才会爆出精魄和其它物品。打开后，激活距离内的妖气掉落物落地后会自动爆开（默认全图），判定和拾取仍由游戏自己完成。关掉、换关或死亡时，还没爆开的恢复原来的距离。",
                  "Demon drops release their contents when they land within range. The default covers the map. Normal pickup rules still apply. Switching this off, changing levels or dying restores the original radius."));
            // v0.43.0 — 自动炮弹 (AutoCannon.cs, docs/evidence/cannon-shell-evidence.md)
            ImGui.TableNextColumn(); Check(T("自动炮弹", "Auto-load cannon"), Settings.MiscAutoCannon,
                T("夜姬丸关卡：手上没有炮弹时，自动捡起地图上的炮弹（不论距离）；手上有炮弹时，自动把它装进火炮发射，击破夜姬丸的无敌屏障。拾取和装弹都使用游戏的互动操作。暂停、过场、打开面板或死亡时不动作。",
                  "During the Yoruhime-Maru fight, collect and load cannonballs to break the ship's barrier. Pauses during cutscenes, while paused, with a panel open or while dead."));
            ImGui.EndTable();
        }
        BindRow(T("回收按键", "Recycle key"), Settings.RecycleKey, "recycle");
        if (Grid("misc_repeat", 2))
        {
            ImGui.TableNextColumn(); Check(T("工匠连续强化", "Repeat upgrades"), Settings.SmithUpgradeAll,
                T("单人模式下，在工匠页面按住换挡键单击所选武器的强化按钮，逐次购买到铜币不足或次数用尽。点击空白处可停止。普通单击只强化一次。",
                  "In solo play, Shift + click Upgrade to keep buying upgrades on that weapon. Click an empty area to stop. Normal clicks still buy one upgrade."));
            ImGui.TableNextColumn(); Check(T("定时回收", "Timed recycling"), Settings.RecycleTimer,
                T("单人关卡中定时回收已选类别。秘卷和替换金爵沿用下方开关。离开游戏窗口、暂停或打开商店时停止。无需开启一键回收。",
                  "Periodically recycle selected categories in solo play. Scrolls and goblets use the switches below. Pauses in shops, on pause or focus loss. Independent of the manual key."));
            ImGui.TableNextColumn(); Check(T("定时回收武器", "Include weapons"), Settings.RecycleTimerWeapons,
                T("定时回收开启后，回收地上可回收的武器。关闭可保留武器供挑选，不影响手动回收。",
                  "Include eligible dropped weapons in timed scans. Turn this off to inspect weapons first. Manual recycling is unchanged."));
            ImGui.TableNextColumn(); SlideF(T("回收间隔", "Recycle interval"), Settings.RecycleInterval, 1f, 60f, "recycle_interval", T("%.1f 秒", "%.1f s"),
                T("定时回收和自动丢弃秘卷共用这个间隔。开启自动丢弃后，定时处理秘卷优先使用丢弃条件、等待时间和保留名单。",
                  "Both features use this interval. With auto-discard enabled, its filters, delay and keep list govern timed scroll recycling."));
            ImGui.EndTable();
        }
        if (Grid("misc_recycle_radius", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("回收半径", "Recycle radius"), Settings.RecycleRadius, 0f, 300f,
                "recycle_radius", T("%.0f 米", "%.0f m"),
                T("零表示全图。限制一键回收、定时回收和自动丢弃秘卷处理地面武器与秘卷的距离。通关金爵和宝箱单独处理。",
                  "Zero covers the map. Applies to weapons and scrolls, including auto-discard. Goblets and level-clear chests are handled separately."));
            ImGui.EndTable();
        }
        // v0.40.0 — 一键回收秘卷 (RecycleFeature.cs, docs/evidence/scroll-recycle-evidence.md)
        if (Grid("misc_rs", 2))
        {
            ImGui.TableNextColumn(); Check(T("回收秘卷", "Recycle scrolls"), Settings.RecycleScrolls,
                T("手动或定时回收也会处理地上的秘卷（含诅咒秘卷），相当于在游戏里对着秘卷长按回收键。只回收游戏自己允许回收的秘卷；空白秘卷、神秘秘卷不回收。",
                  "Include eligible scrolls, even cursed ones, in manual and timed recycling. Blank and mysterious scrolls are excluded."));
            ImGui.TableNextColumn(); Check(T("只回收已拥有的秘卷", "Duplicates only"), Settings.RecycleScrollsOwnedOnly,
                T("按游戏面板上的提示判断：只回收显示「已拥有」的秘卷（你已有同一个，捡不起来）。没拥有的、显示「已拥有普通版」的（掉的是强化版，捡起来会把你的升级）都保留；读不到的也保留。关掉则回收所有游戏允许回收的秘卷。",
                  "Only recycle duplicates that the game prevents you from picking up. Keep new scrolls, enhanced upgrades and unreadable drops. Turn this off to recycle every eligible scroll."));
            // v0.41.0 — 回收替换金爵 (RecycleFeature.cs, docs/evidence/golden-cup-evidence.md)
            ImGui.TableNextColumn(); Check(T("回收替换金爵", "Recycle spare goblets"), Settings.RecycleGoldenCups,
                T("手动或定时回收时，在单人关卡远程开启已解锁的通关金爵宝箱。只回收需要替换已有觉醒的金爵，能新增觉醒的金爵留给你。",
                  "Manual and timed recycling open unlocked level-clear goblet chests at range in solo play. Only goblets that replace an existing Ascension are recycled."));
            ImGui.EndTable();
        }
        // v0.48.0 — 刷伤助手 (ScrollAdvisor.cs / RecycleFeature.cs, docs/evidence/farm-assist-evidence.md)
        if (Grid("misc_farmsc", 2))
        {
            ImGui.TableNextColumn(); Check(T("秘卷标注", "Scroll hints"), Settings.ScrollHints,
                T("地上的秘卷名字后面标出对刷总伤害的评价（推荐 / 封顶无害 / 不建议）和能凑的灵气连接；打开祸福相依选秘卷、行脚商、选秘卷面板时，屏幕左侧列出候选和评价。只读。",
                  "Rate scrolls for total damage and show progress toward Spiritual Links. Compare options on the left when shopping or choosing a scroll."));
            ImGui.TableNextColumn(); Check(T("怪物秘卷标注", "Enemy scroll hints"), Settings.MonsterRelicHints,
                T("祸福相依选秘卷时，每个候选标出怪会拿到的怪物秘卷，以及它对刷伤害有利（锁伤、鞭尸、多一命、易伤）还是有害（免伤、减伤）；敌人名字后面也标出它身上的这些秘卷。只读。",
                  "In Interdependent Fortunes, show which scroll enemies receive for each choice and how it affects damage farming. Enemy labels list their effects."));
            ImGui.TableNextColumn(); Check(T("自动丢弃秘卷", "Auto-discard scrolls"), Settings.AutoDiscardScrolls,
                T("地上的秘卷落地一会后，符合下面规则的自动回收成铜币（和长按回收是同一个操作，游戏允许回收的才回收，每次回收也会加回收增益）：在保留名单里的不丢；已拥有、捡不起来的重复秘卷丢；捡起来会升级的不丢；在丢弃名单里的丢；不建议的丢；能凑灵气连接的不丢。不需要打开一键回收。",
                  "Automatically recycle eligible scrolls that match the rules below after the delay."));
            ImGui.TableNextColumn(); Check(T("丢弃不建议的秘卷", "Discard poor picks"), Settings.AutoDiscardBad,
                T("减少命中次数、多换弹、降低元素异常几率、降低移速的秘卷。写着降伤害的秘卷封顶时没有坏处，不算在内。", "Discard scrolls that reduce hit rate, time spent firing, elemental effects or movement speed. A damage penalty alone does not qualify."));
            ImGui.TableNextColumn(); Check(T("丢弃已拥有的重复秘卷", "Discard duplicates"), Settings.AutoDiscardOwned,
                T("显示「已拥有」、游戏不让捡的秘卷，反正只能回收。", "Discard owned scrolls that the game prevents you from picking up."));
            ImGui.TableNextColumn(); Check(T("保留能凑灵气连接的", "Keep link pieces"), Settings.AutoDiscardKeepSuit,
                T("能让一个已经开始凑的灵气连接再进一步的秘卷不丢。", "Keep scrolls that advance a Spiritual Link already in progress."));
            ImGui.EndTable();
        }
        if (Grid("misc_farmdl", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("丢弃前等待", "Discard delay"), Settings.AutoDiscardDelay, 0.5f, 10f, "discard_delay", T("%.1f 秒", "%.1f s"),
                T("秘卷落地、可以交互之后等这么久再回收，给你时间看清。", "Time to wait before recycling a dropped scroll."));
            ImGui.EndTable();
        }
        if (Settings.ScrollHints.Value || Settings.AutoDiscardScrolls.Value) GroundScrollFold();
        if (Grid("misc_pk", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("吸取距离", "Pickup range"), Settings.PickupRange, 0f, 50f, "pick_range", T("%.0f 米", "%.0f m"),
                T("0 = 游戏原值；武器不会被自动拾取。", "0 uses the default range. Weapons are never picked up automatically."));
            ImGui.EndTable();
        }
        if (Grid("misc_dd", 1))
        {
            ImGui.TableNextColumn(); SlideF(T("妖气激活距离", "Demon drop radius"), Settings.DemonDropRadius, 0f, 200f, "demon_range", T("%.0f 米", "%.0f m"),
                T("0 = 全图；小于 6～8 米时按游戏原值。", "0 covers the entire map. Shorter values respect the game's minimum radius of 6 to 8 m."));
            ImGui.EndTable();
        }

        Section(T("跳过", "Skip"));
        if (Grid("misc_s", 2))
        {
            ImGui.TableNextColumn(); Check(T("跳过首领过场", "Skip boss cutscenes"), Settings.MiscAutoSkipBossCG);
            ImGui.TableNextColumn(); Check(T("跳过更新公告", "Skip update notice"), Settings.NoticeSkipAnnouncement);
            ImGui.EndTable();
        }

        Section(T("界面", "Interface"));
        if (Grid("misc_u", 2))
        {
            ImGui.TableNextColumn(); Check(T("实时状态栏", "Status HUD"), Settings.StatusHud,
                T("屏幕右上角显示自动战斗 / 拉枪状态和当前目标。", "Show the active mode and current target in the top-right corner."));
            ImGui.TableNextColumn(); SlideF(T("界面缩放", "Interface scale"), Settings.UiScale, 0f, 3f, "ui_scale", "%.2f",
                T("0 = 自动。", "0 selects the scale automatically."));
            // v0.38.0 — 秒伤统计 (DpsMeter.cs, docs/evidence/dps-meter-evidence.md)
            ImGui.TableNextColumn(); Check(T("秒伤统计", "DPS meter"), Settings.StatusHudDps,
                T("状态栏多一行：当前每秒伤害和本局最高每秒伤害，用万 / 亿 / 兆显示。换关、无限轮回都算同一局，结算后才清零，重启游戏也接着算。只统计打在敌人身上的伤害；计算在单独的线程里，只读，不改游戏。",
                  "Show current and peak damage per second against enemies. Peak DPS persists across levels, loops and restarts until the run ends."));
            ImGui.TableNextColumn(); SlideF(T("秒伤窗口", "DPS window"), Settings.DpsWindow, 1f, 10f, "dps_window", T("%.0f 秒", "%.0f s"),
                T("当前秒伤取最近几秒的平均：越短反应越快，数字也跳得越厉害。", "Average damage over the last few seconds. A shorter window reacts faster and fluctuates more."));
            // v0.44.0 — 总伤害 / 回收增益 (RunStats.cs, docs/evidence/hud-total-damage-recycle-evidence.md)
            ImGui.TableNextColumn(); Check(T("总伤害", "Total damage"), Settings.StatusHudTotalDamage,
                T("状态栏多一行：本局总伤害，和长按队伍信息键打开的统计面板是同一个数，单位同秒伤。开着时模组每秒替你向游戏要一次这个数（就是打开那个面板时游戏发的请求），两次之间用秒伤统计的累计补上。不改游戏。",
                  "Show the run total from the game's team panel. Refresh it once a second and use the DPS meter to estimate damage between updates."));
            ImGui.TableNextColumn(); Check(T("回收增益层数", "Recycle stacks"), Settings.StatusHudRecycle,
                T("状态栏多一行：当前「回收增益」层数（回收金爵 / 墨核、秘能觉醒满后再获得都会 +1；每层武器伤害 +2%、技能伤害 +10%、技能冷却 -0.5%，冷却最多 -90%）。只读。",
                  "Show recycle buff stacks in endless modes. Each recycled Golden Goblet or Ink Core adds a stack (+2% weapon damage, +10% skill damage, -0.5% skill cooldown, up to 90% cooldown reduction)."));
            // v0.46.0 — 伤害分析 (DamageProbe.cs, docs/evidence/damage-probe-evidence.md)
            ImGui.TableNextColumn(); Check(T("伤害分析", "Damage analysis"), Settings.DmgProbe,
                T("按来源（武器、武器带出的技能、技能、特殊伤害、召唤物）拆分你对敌人造成的伤害：占比、秒伤、每秒命中次数、平均 / 最高 / 最常见的单发伤害、弱点和幸运一击的比例、元素构成，并列出当前武器和英雄的面板原始值；另按怪物统计血量和打在它身上计入的伤害，看溢出伤害有没有被算进去。打开后下面多一栏「伤害分析结果」，同时写进日志目录里的文本文件。只读，不改游戏。",
                  "Break down damage by weapon, skill, summon and other sources. Compare DPS, hit rates, weak spots, Lucky Shots and elements in the table below. A detailed report is saved beside the log."));
            ImGui.EndTable();
        }
        // v0.48.0 — 测量自动分段 / 刷伤状态栏 (DamageProbe.cs, docs/evidence/farm-assist-evidence.md)
        if (Grid("misc_farm", 2))
        {
            ImGui.TableNextColumn(); Check(T("测量自动分段", "Split by stage and boss"), Settings.DmgProbeAutoSegment,
                T("开着伤害分析时，每次换关、第一次打到首领、首领死亡时自动重新开始测量；每一段写进历史记录，并在分段对比表文件里记一行（时长、有伤害占比、全程秒伤、封顶占比、平均克制、构筑）。只读。",
                  "Start a new damage analysis segment on level changes, the first hit on a boss and boss deaths. Each segment is saved to history."));
            ImGui.TableNextColumn(); Check(T("刷伤状态栏", "Farming HUD"), Settings.StatusHudFarm,
                T("开着伤害分析时，状态栏多两行：本段全程秒伤（含没打怪的时间）、打怪秒伤、有伤害的时间占比；封顶占比、平均克制系数、每秒命中。只读。",
                  "With damage analysis enabled, show overall and active DPS, uptime, share of hits at the damage cap, elemental multiplier and hits per second."));
            ImGui.EndTable();
        }
        if (Settings.DmgProbe.Value) { DamageProbeFold(); BuildProbeFold(); }
        BindRow(T("菜单键", "Menu key"), Settings.MenuKey, "menu");
        BindRow(T("备用键", "Fallback key"), Settings.MenuKeyFallback, "menufb");

        ImGui.Separator();
        if (ButtonT("恢复原始数值", "Restore controls", "restore", 200f,
            "立即停止拉枪、松开合成按键、恢复光标；配置不变。", "Stop camera pull, release simulated keys and restore the cursor. Your settings stay unchanged."))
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
        if (!Fold("伤害分析结果", "Damage breakdown")) return;
        if (ButtonT("重新开始测量", "Reset sample", "dmg_restart", 160f,
            "清空当前统计，从下一次命中重新开始；刚结束的这一次写进日志和历史记录文件。比较不同武器时，每把枪开测前按一次。",
            "Save this sample to the log and history, then start a new sample on the next hit."))
            PostAction("dmgreset");
        var v = DamageProbe.CurrentView;
        if (v == null)
        {
            string t = T("还没有伤害数据：对敌人开火后，这里按来源列出伤害。", "Hit an enemy to see damage by source.");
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
            "DPS and hits/s use only seconds in which you dealt damage. A frequent hit value can indicate a damage cap. Weak shows the weak-spot hit rate and the ratio of average weak-spot to normal damage. Lucky codes are grouped by tens and their meaning is unconfirmed. The pool includes HP, armor and shields. For kills tracked from full health, a counted/pool ratio over 1 indicates overkill. Left at death tracks health lost without a damage event, such as an execution.");
        Note(note);
        ImGui.TextWrapped(note);
    }

    /// <summary>v0.48.0: the scroll drops on the map (ScrollAdvisor.Ground, main thread 2 Hz while the menu is open) with their
    /// rating, suit hint and 自动丢弃 verdict; the buttons edit the mod's own discard / keep lists (ScrollAdvisor.ApplyListAction).</summary>
    private static void GroundScrollFold()
    {
        if (!Fold("地上的秘卷", "Scrolls on the ground")) return;
        var rows = ScrollAdvisor.Ground;
        if (rows == null || rows.Length == 0)
        {
            string t = T("地图上没有秘卷掉落。秘卷落地后这里列出评价和自动丢弃会怎么处理；按钮把它加进丢弃名单或保留名单（以后遇到同一个秘卷都按名单处理）。",
                         "No scrolls on the ground. Dropped scrolls will appear here with ratings and discard decisions. Use the buttons to save a rule for future drops.");
            Note(t);
            ImGui.TextWrapped(t);
            return;
        }
        string bDrop = T("丢弃", "Discard"), bKeep = T("保留", "Keep"), bClear = T("移出名单", "Remove rule");
        Note(bDrop); Note(bKeep); Note(bClear);
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            if (ImGui.SmallButton(bDrop + "##sc_d" + r.ObjectId)) PostAction("scroll:drop:" + r.Sid);
            ImGui.SameLine();
            if (ImGui.SmallButton(bKeep + "##sc_k" + r.ObjectId)) PostAction("scroll:keep:" + r.Sid);
            if (r.HasRule)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(bClear + "##sc_c" + r.ObjectId)) PostAction("scroll:clear:" + r.Sid);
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
        if (!Fold("构筑数据", "Build details")) return;
        var v = BuildProbe.CurrentView;
        if (v == null)
        {
            string t = T("进入关卡后每 3 秒读一次：武器、秘卷、觉醒、灵佑、灵气连接、妖魂万象、怪奇梦境、天降大任、英雄和当前目标的状态。完整内容写在日志目录的构筑数据文件里。",
                         "In a level, equipment, scrolls, Ascensions, blessings, links, season items, modes, tasks and status effects refresh every 3 seconds. The full report is saved beside the log.");
            Note(t);
            ImGui.TextWrapped(t);
            return;
        }
        for (int i = 0; i < v.Sections.Length; i++)
        {
            var s = v.Sections[i];
            Note(s.Title);
            if (!ImGui.TreeNode(s.Title + "###bp" + i)) continue;
            foreach (var line in s.Lines)
            {
                FontGlyphs.Want(line);
                ImGui.TextWrapped(line);
            }
            NoteData();
            ImGui.TreePop();
        }
        string note = T("读数时间 " + v.Stamp + "。更多细节（秘卷描述、未激活套装的条件、状态参数、全部面板属性）在日志目录的构筑数据文件里。",
                        "Updated at " + v.Stamp + ". Details are in the build data file next to the log.");
        NoteData();
        ImGui.TextWrapped(note);
    }

    // ------------------------------------------------------------------ ESP

    private struct LabelRect { public float X, Y, W, H; }

    private static readonly EspFeature.EspItem[] _render = new EspFeature.EspItem[EspFeature.MaxItems];
    private static readonly List<LabelRect> _placed = new(64);

    // ------------------------------------------------------------------ status HUD (v0.18.0)

    private static string _hudTarget;
    private static int _hudMetres;
    private static bool _hudFiring, _hudEnglish;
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
            Text = auto ? T("自动战斗", "Auto combat") : pulling ? T("拉枪中", "Pulling") : T("手动", "Manual"),
            Col = auto || pulling ? hot : normal,
        });
        if (Plugin.FlightActiveSnapshot)
            hud.Add(new HudLine
            {
                Text = Settings.FlightNoClip.Value ? T("飞行 · 穿墙", "Flight · No clip") : T("飞行", "Flight"),
                Col = Settings.FlightNoClip.Value ? 0xFF38C5FF : hot,
            });
        if (Plugin.InstantActiveSnapshot)
        {
            var hint = InstantHit.Feedback;
            hud.Add(new HudLine
            {
                Text = hint switch
                {
                    InstantHit.Hint.Triggered => T("子弹瞬击 · 刚触发", "Instant hit · Triggered"),
                    InstantHit.Hint.NoProjectile => T("子弹瞬击 · 无适用弹体", "Instant hit · No projectile"),
                    InstantHit.Hint.Secondary => T("子弹瞬击 · 仅副射击", "Instant hit · Secondary only"),
                    InstantHit.Hint.Blocked => T("子弹瞬击 · 路径受阻", "Instant hit · Path blocked"),
                    InstantHit.Hint.NoWeak => T("子弹瞬击 · 未找到弱点", "Instant hit · No exposed weak spot"),
                    InstantHit.Hint.Range => T("子弹瞬击 · 超出射程", "Instant hit · Out of range"),
                    _ => T("子弹瞬击 · 已就绪", "Instant hit · Ready")
                },
                Col = hint == InstantHit.Hint.Triggered ? hot : normal,
            });
        }
        if (Plugin.AimTargetSnapshot >= 0)
        {
            int metres = (int)MathF.Round(Plugin.AimDistSnapshot);
            bool firing = Plugin.AutoFireFiringSnapshot;
            if (_hudTarget == null || _hudEnglish != English || _hudFiring != firing || _hudMetres != metres)
            {
                _hudEnglish = English;
                _hudFiring = firing;
                _hudMetres = metres;
                _hudTarget = T("目标 ", "Target ") + metres + "m" + (firing ? T(" · 开火", " · firing") : "");
            }
            hud.Add(new HudLine { Text = _hudTarget, Col = normal });
        }
        // v0.38.0: 秒伤统计 - the text is formatted on the GRAssist-Dps thread; here it is one reference read.
        if (Settings.StatusHudDps.Value)
            hud.Add(new HudLine
            {
                Text = DpsMeter.HudText,
                Col = normal,
            });
        // v0.44.0: 总伤害 / 回收增益 - formatted on the main thread by RunStats (4 Hz); one reference read each.
        if (Settings.StatusHudTotalDamage.Value)
            hud.Add(new HudLine
            {
                Text = RunStats.DamageText,
                Col = normal,
            });
        if (Settings.StatusHudRecycle.Value)
            hud.Add(new HudLine
            {
                Text = RunStats.RecycleText,
                Col = normal,
            });
        // v0.48.0: 刷伤状态栏 - formatted on GRAssist-DmgProbe; two reference reads
        if (Settings.StatusHudFarm.Value)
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
        if (ImGuiBackend.BbWidth <= 0 || ImGuiBackend.BbHeight <= 0) return;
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

    internal static void DrawSmithHint(ImDrawListPtr dl)
    {
        string text = SmithUpgrade.Caption;
        if (string.IsNullOrEmpty(text) || ImGuiBackend.BbWidth <= 0 || ImGuiBackend.BbHeight <= 0) return;
        FontGlyphs.Want(text);
        var size = ImGui.CalcTextSize(text);
        float pad = 7f * Math.Max(0.5f, UiScale.Value);
        var pos = new Vector2((ImGuiBackend.BbWidth - size.X) * 0.5f, ImGuiBackend.BbHeight - size.Y - pad * 2.2f);
        dl.AddRectFilled(pos - new Vector2(pad * 1.6f, pad), pos + size + new Vector2(pad * 1.6f, pad), 0xDF131418, pad);
        dl.AddText(ImGui.GetFont(), DrawFontSize(), pos, 0xFF88DBFF, text);
    }

    internal static void DrawWorld(ImDrawListPtr dl)
    {
        var marks = EspFeature.CopyWorld(_render, _boneRender, out int count, out int bones);
        DrawAimFovCircle(dl, marks);
        DrawEsp(dl, count);
        DrawBones(dl, bones);
    }

    /// <summary>
    /// v0.17.0: the FOV-range circle - a fixed circle centred on the crosshair (the backbuffer centre) whose
    /// radius the MAIN thread converted from the configured FOV range (EspFeature.CollectAimCircle). It is a
    /// thin, subtle white ring so it never competes with the ESP; radius &lt;= 0 means "do not draw".
    /// </summary>
    private static void DrawAimFovCircle(ImDrawListPtr dl, EspFeature.Marks marks)
    {
        float s = UiScale.Value;
        if (s < 0.5f) s = 1f;
        float th = 1f * s;
        if (th < 1f) th = 1f;
        if (th > 2f) th = 2f;
        var c = new Vector2(ImGuiBackend.BbWidth * 0.5f, ImGuiBackend.BbHeight * 0.5f);
        // ImGui colours are 0xAABBGGRR. White = the pull's FOV range; v0.34.1: cyan = 静默FOV范围, orange = 追踪FOV范围.
        Ring(dl, c, marks.AimCircleRadiusPx, 0x66FFFFFF, th);
        Ring(dl, c, marks.SilentCircleRadiusPx, 0x99FFE500, th);
        Ring(dl, c, marks.TrackCircleRadiusPx, 0x9900A0FF, th);

        // v0.34.1 (绘制瞄点): green dot = the target's aim point now, red cross = the lead hit point, a line between.
        if (marks.AimMarkOn)
        {
            var a = new Vector2(marks.AimMarkX, marks.AimMarkY);
            if (Finite(a))
            {
                float rr = 4f * s;
                if (marks.LeadMarkOn)
                {
                    var l = new Vector2(marks.LeadMarkX, marks.LeadMarkY);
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
    private static void DrawEsp(ImDrawListPtr dl, int n)
    {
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
    private static void DrawBones(ImDrawListPtr dl, int n)
    {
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

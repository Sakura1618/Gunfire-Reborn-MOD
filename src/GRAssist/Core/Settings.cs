using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace GRAssist;

/// <summary>Every user-facing knob, persisted to <c>BepInEx/config/gra.assist.cfg</c>.</summary>
internal static class Settings
{
    public static ConfigFile File;

    // General
    public static ConfigEntry<bool> Enabled;
    public static ConfigEntry<string> ConfigVersion;
    public static ConfigEntry<string> MenuKey;
    public static ConfigEntry<string> MenuKeyFallback;
    // v0.14.2 (A/B)
    public static ConfigEntry<bool> RecoverPaused;      // v0.7.6: bounded ESC-tap recovery from the game's alt-tab pause

    // UI
    public static ConfigEntry<float> UiScale;

    // GUI (v0.7.0)
    public static ConfigEntry<string> Language;
    public static ConfigEntry<bool> HideGameCursor;
    public static ConfigEntry<bool> StatusHud;         // v0.18.0: the fixed top-right live-status HUD
    public static ConfigEntry<bool> StatusHudDps;      // v0.38.0: 秒伤统计 - the HUD's DPS line (current + run max)
    public static ConfigEntry<float> DpsWindow;        // v0.38.0: 秒伤窗口 - seconds the current DPS is averaged over
    public static ConfigEntry<bool> StatusHudTotalDamage;   // v0.44.0: 总伤害 - the hold-C panel's run total on the HUD
    public static ConfigEntry<bool> StatusHudRecycle;       // v0.44.0: 回收增益 - the hero's recycle-buff layers on the HUD
    public static ConfigEntry<bool> DmgProbe;               // v0.46.0: 伤害分析 - per-source damage breakdown (GUI/DamageProbe)
    public static ConfigEntry<bool> DmgProbeAutoSegment;    // v0.48.0: 测量自动分段 - restart the measurement per level / boss
    public static ConfigEntry<bool> StatusHudFarm;          // v0.48.0: 刷伤状态栏 - run-rate / capped share / element factor lines
    // v0.19.0: skip the startup update announcement (「把游戏开始时的更新公告跳过，直接进入主菜单」). The notice panel
    // (LoadingNoticePanel_Logic) lives in the LOGIN/loading scene, so this feature is deliberately NOT gated on
    // Plugin.InLevel (which is false there) - see docs/evidence/launch-pickup-evidence.md 1.
    public static ConfigEntry<bool> NoticeSkipAnnouncement;

    // Aim — v0.6.0: ONE feature (F1+F2 merged). LockMode selects the Soft/Hard profile.
    public static ConfigEntry<bool> AimEnable;
    public static ConfigEntry<string> AimBind;
    public static ConfigEntry<string> AimTriggerMode;   // Hold | Toggle
    public static ConfigEntry<string> AimLockMode;      // Soft | Hard
    public static ConfigEntry<int> AimStrength;
    public static ConfigEntry<float> AimMaxDegPerSec;
    public static ConfigEntry<float> AimConeDegrees;
    public static ConfigEntry<float> AimHardMaxDegPerSec;
    public static ConfigEntry<float> AimHardConeDegrees;
    public static ConfigEntry<float> AimMaxRange;
    public static ConfigEntry<bool> AimRequireVisible;
    // v0.19.0: the strict multi-point line-of-sight gate. The KEY is frozen here (Settings.cs is owned by the
    // panel session) so the aim workstream codes against it; the row is drawn on the 瞄准 page.
    public static ConfigEntry<bool> AimStrictLos;
    // v0.22.0: 忽略无敌/空血 - the pull skips invincible / empty-HP candidates (pure read; no game write).
    public static ConfigEntry<bool> AimIgnoreInvincible;
    // v0.36.0: 跳过钱龙分身 - the selector never picks the 钱龙 (宝箱怪) decoys (pure read; no game write).
    public static ConfigEntry<bool> AimSkipDecoys;
    public static ConfigEntry<string> AimHitbox;        // Weak | Body | Auto
    public static ConfigEntry<string> AimPriority;      // Crosshair | Distance (v0.17.0)
    public static ConfigEntry<bool> AimDrawFovRange;    // v0.17.0: draw the FOV-range reference circle
    // v0.18.0: the predictive-lead pair. The keys are FROZEN here (Settings.cs is owned by the ESP/panel
    // session) so the aim workstream can code against them; the rows are drawn on the 瞄准 page.
    public static ConfigEntry<bool> AimPredictLead;     // v0.18.0: 弹道预判 - aim ahead of the target's motion
    public static ConfigEntry<float> AimMaxLeadDeg;     // v0.18.0: 预判角度上限 - the clamp on the computed lead

    // v0.24.0 — 全向选目标 (360°): the crosshair-cone elimination is skipped, every other gate stays. The KEY is
    // frozen here (Settings.cs is owned by the core-config session) so the aim workstream codes against this
    // exact name; the row is drawn on the 暴力 page by ImGuiUi.cs.
    public static ConfigEntry<bool> AimSelectAll;
    public static ConfigEntry<bool> AimDrawAimPoint;    // v0.34.1: 绘制瞄点 - mark where the shared solution sends the shot
    public static ConfigEntry<bool> AimNoAdsSnap;       // v0.25.0: 压制武器右键（ADS）自带的镜头吸附
    public static ConfigEntry<float> AimSwitchMargin;
    public static ConfigEntry<float> AimLeadMs;           // v0.7.4 lead time (ms, 0 = off)
    public static ConfigEntry<float> AimSlewDegPerSec;    // v0.7.4 input slew limit (deg/s, 0 = off)
    public static ConfigEntry<float> AimDzVelGain;        // v0.7.4 velocity-adaptive dead zone gain
    public static ConfigEntry<float> AimWeakOffsetY;      // v0.13.4: live vertical fine adjustment of the weak point
    public static ConfigEntry<bool> RespectGameSnap;      // v0.14.4: suspend the pull while the game's ADS yaw snap runs
    public static ConfigEntry<bool> SilentAim;            // v0.15.0: 静默自瞄 - redirect the shot, never the camera
    public static ConfigEntry<float> SilentAimMaxDeg;     // v0.15.0: the per-shot redirect bound; v0.34.0: the silent FOV
    public static ConfigEntry<bool> SilentNeedBind;       // v0.34.0: 静默需按住瞄准键
    public static ConfigEntry<bool> BulletTracking;       // v0.16.0: 子弹追踪 - steer our live rays, never the camera
    public static ConfigEntry<float> TrackTurnDegPerSec;  // v0.16.0: the per-frame steering limit; v0.34.0: 0 = no limit
    public static ConfigEntry<float> TrackMaxRange;       // v0.16.0: 0 = use Aim/MaxRange
    public static ConfigEntry<float> TrackFovDeg;         // v0.34.0: 追踪FOV - bind a bullet only to a target this close to its heading
    public static ConfigEntry<bool> TrackRetarget;        // v0.34.0: 目标阵亡改追 - re-bind a bullet whose target died

    // AutoFire — v0.6.0
    public static ConfigEntry<bool> AutoFireEnable;
    public static ConfigEntry<string> AutoFireBind;
    public static ConfigEntry<string> AutoFireTriggerMode;   // Hold | Toggle
    public static ConfigEntry<float> AutoFireAngle;
    public static ConfigEntry<float> AutoFirePixelRadius;
    public static ConfigEntry<bool> AutoFireRequireAimBind;
    public static ConfigEntry<bool> AutoFireRequireVisible;
    public static ConfigEntry<float> AutoFireSettleMs;         // v0.7.4 continuous on-target time before the first shot
    public static ConfigEntry<float> AutoFireFireMaxAngle;     // v0.7.4 fire-time angle gate
    public static ConfigEntry<float> AutoFireFirePixelRadius;  // v0.7.4 fire-time pixel gate
    public static ConfigEntry<float> AutoFireMaxRange;
    // v0.35.0: AutoFire/MaxHoldMs (最长连按) and AutoFire/RageMaxHoldMs (狂暴最大按住) are no longer bound - the user's
    // decision of 2026-10-26: every other release path stays, and the cap only ever cut a live fight (11 max-hold
    // releases in the 2026-10-26 session, docs/evidence/absorb-weakspot-shield-evidence.md §5).
    // v0.24.0 — 狂暴扳机: BOTH accuracy gates (the acquire angle/pixel gate and the fire-time angle/pixel gate)
    // are skipped. The KEYS are frozen here (Settings.cs is owned by the core-config session) so the trigger
    // workstream codes against these exact names; the rows are drawn on the 暴力 page by ImGuiUi.cs.
    public static ConfigEntry<bool> AutoFireRageMode;
    public static ConfigEntry<float> AutoFireRageSettleMs;
    public static ConfigEntry<bool> AutoFireLinkFire;     // v0.34.0: 联动开火 - fire when 静默自瞄 / 子弹追踪 carry the shot
    public static ConfigEntry<bool> AutoFireDualWield;    // v0.37.5: 獒乌 精英双持 - also hold the right button (the other gun)

    // v0.35.0 — 自动战斗: the player only steers the view and moves; target choice and firing (with 无扩散 / 无后坐力 /
    // 静默自瞄 / 子弹追踪) are the mod's. An OVERRIDE read through Eff - it writes none of the switches above, so turning
    // it off is the whole revert.
    public static ConfigEntry<bool> AutoCombat;
    public static ConfigEntry<string> AutoCombatKey;
    public static ConfigEntry<bool> RemoveDamageCaps;

    // v0.9.0 — feasibility §1/§3/§5/§6 (all default OFF, opt-in)
    public static ConfigEntry<bool> FovEnable;
    public static ConfigEntry<float> FovValue;
    public static ConfigEntry<bool> RecoilOff;
    public static ConfigEntry<bool> SpreadOff;
    public static ConfigEntry<bool> OutlineEnable;
    public static ConfigEntry<string> ColOutline;
    public static ConfigEntry<float> OutlineRange;
    public static ConfigEntry<float> OutlineWidth;      // v0.18.0: the game's own outline-pass width (model units)
    public static ConfigEntry<bool> OutlineVisibleOnly;
    // v0.19.0: 隔墙可见 - the game's OWN see-through outline (the separate "HideOutLine" shader pass driven by
    // OCMat.ShowTransParentOutLineByDis) is switched on together with the existing outline sweep, and reverted
    // with it. Off by default.
    // v0.20.1: the extra MaterialCtrl.SetTransparentOutlineSpecialProperty call of v0.19.0/v0.20.0 is GONE -
    // it belongs to the kill-effect route and rewrote the normal outline pass's stencil state (thicker
    // contour, no through-wall contour); see ExtraFeatures.cs §4 and the Correction section of
    // docs/evidence/outline-los-evidence.md.
    // v0.21.1: ONE route, no knobs - the game's own plain 透视 route (ShowTransParentOutLineByDis and nothing
    // else), the same colour/width/visibility as the unobstructed outline and NO separate wall-strength
    // scaling. The old cfg keys Outline/XrayInfluence (隔墙强度) and Outline/XrayStencil (隔墙路线) are no
    // longer bound; an existing file keeps them as inert, ignored keys.
    public static ConfigEntry<bool> OutlineThroughWalls;
    // v0.19.0: 拾取 - widen OCDrop.OCDropBase.AutoPickRange (the game's own magnet radius, read EVERY FRAME by
    // DropManager.AutoPickUpUpdate). Weapons never register with DropManager.AddAutoPickItem, so widening can
    // never make a weapon auto-pick (the game's own rule stays intact).
    public static ConfigEntry<bool> PickupEnabled;
    public static ConfigEntry<float> PickupRange;            // 0 = keep the game's own per-item value

    // v0.23.1 — 杂项: auto-skip BOSS cutscenes. v0.36.2: gated on the game's own skip panel, action = the panel's own
    // OnConfirmSkipCG (docs/evidence/boss-cg-skip-fix-evidence.md).
    public static ConfigEntry<bool> MiscAutoSkipBossCG;
    public static ConfigEntry<bool> SmithUpgradeAll;
    public static ConfigEntry<bool> RecycleTimer;
    public static ConfigEntry<bool> RecycleTimerWeapons;
    public static ConfigEntry<float> RecycleInterval;
    public static ConfigEntry<bool> RecycleEnabled;      // v0.25.0: 一键回收
    public static ConfigEntry<string> RecycleKey;        // v0.25.0: 回收键（默认 F8）
    public static ConfigEntry<float> RecycleRadius;      // v0.25.0: 回收半径（0 = 全图）
    public static ConfigEntry<bool> RecycleScrolls;          // v0.40.0: 一键回收也回收秘卷
    public static ConfigEntry<bool> RecycleScrollsOwnedOnly; // v0.40.0: 只回收「已拥有」的秘卷（默认开）
    public static ConfigEntry<bool> RecycleGoldenCups;       // v0.41.0: 一键回收也回收替换型金爵
    // v0.48.0 — 刷伤助手 (docs/evidence/farm-assist-evidence.md): scroll / monster-relic labels and the 自动丢弃 rules.
    public static ConfigEntry<bool> ScrollHints;             // 秘卷标注 (read-only, default on)
    public static ConfigEntry<bool> MonsterRelicHints;       // 怪物秘卷标注 (read-only, default on)
    public static ConfigEntry<bool> AutoDiscardScrolls;      // 自动丢弃秘卷 (effect, default off)
    public static ConfigEntry<bool> AutoDiscardBad;          // 丢弃「不建议」的秘卷
    public static ConfigEntry<bool> AutoDiscardOwned;        // 丢弃已拥有、捡不起来的重复秘卷
    public static ConfigEntry<bool> AutoDiscardKeepSuit;     // 保留能凑灵气连接的秘卷
    public static ConfigEntry<string> AutoDiscardIds;        // 丢弃名单（秘卷 SID，逗号分隔）
    public static ConfigEntry<string> AutoDiscardKeepIds;    // 保留名单（秘卷 SID，逗号分隔）
    public static ConfigEntry<float> AutoDiscardDelay;       // 落地后等几秒再丢
    // v0.37.7 — 开火时可互动 (docs/evidence/interact-while-firing-evidence.md): clears TriggerManager.isAtkHide while firing.
    public static ConfigEntry<bool> MiscInteractWhileFiring;
    // v0.39.0 — 自动激活妖气掉落物 (docs/evidence/demon-drop-evidence.md): widens OCDropDemon.checkDis inside the game's own check.
    public static ConfigEntry<bool> DemonDropAutoTrigger;
    public static ConfigEntry<float> DemonDropRadius;    // 0 = the whole map
    // v0.43.0 — 自动炮弹 (docs/evidence/cannon-shell-evidence.md): 夜姬丸 cannonball pickup + cannon load at any distance.
    public static ConfigEntry<bool> MiscAutoCannon;

    // v0.42.0 — 自动技能 (Features/AutoSkill.cs, docs/evidence/auto-skill-evidence.md): the panel's 技能 page. In combat the
    // adapted skills are cast through the game's own key entry points as soon as the game would accept them.
    public static ConfigEntry<bool> AutoSkillEnabled;
    public static ConfigEntry<float> AutoSkillCombatRange;   // metres; 0 = no limit
    public static ConfigEntry<bool> AutoSkillAoWuDualWield;  // E: 獒乌 精英双持 while not dual wielding
    public static ConfigEntry<bool> AutoSkillLuWuShield;     // G: 魂坠 陆吾护盾 whenever castable

    // v0.10.0 — feasibility §2: enemy skeleton (bones as lines)
    public static ConfigEntry<bool> SkeletonEnable;
    public static ConfigEntry<string> ColSkeleton;
    public static ConfigEntry<float> SkeletonRange;
    public static ConfigEntry<bool> SkeletonVisibleOnly;
    public static ConfigEntry<int> SkeletonMaxEnemies;
    public static ConfigEntry<bool> SkeletonMajorOnly;

    // v0.11.0 — feasibility §4: third person (the game's own TPS switch)
    public static ConfigEntry<bool> TpsEnable;
    public static ConfigEntry<string> TpsMode;
    public static ConfigEntry<bool> TpsAimFollow;
    // v0.24.0 — 第三人称中自瞄: with TPS active the aim/silent/trigger interlock is lifted. Frozen key, read by
    // the aim workstream; the row is drawn on the 暴力 page.
    public static ConfigEntry<bool> TpsAimInTps;

    // v0.24.0 — 连跳 (auto-bhop): a SYNTHETIC Space drives the game's own jump logic; nothing else is written.
    // The KEYS are frozen here (Settings.cs is owned by the core-config session) so BhopFeature.cs and the
    // 暴力 page code against these exact names.
    public static ConfigEntry<bool> BhopEnabled;
    public static ConfigEntry<string> BhopBind;          // Hold/Toggle only; Always never reads it
    public static ConfigEntry<string> BhopMode;          // Always | Hold | Toggle
    public static ConfigEntry<int> BhopMaxJumpsPerSec;   // 1-20, the safety cap

    // v0.37.0 — 移速调节 (docs/evidence/move-speed-evidence.md): a postfix scales the hero motor's desired horizontal
    // velocity; no game field is written.
    public static ConfigEntry<bool> MoveEnabled;
    public static ConfigEntry<float> MoveMultiplier;     // 0.2-3.0, 1 = the game's own speed
    public static ConfigEntry<float> MoveMaxSpeed;       // m/s, 0 = no cap


    // F3 — ESP
    public static ConfigEntry<bool> EspEnable;
    public static ConfigEntry<float> EspMaxDistance;
    // v0.17.0: the ESP overlay knobs are split per category family - one set for enemies (ESP.Enemy/*) and
    // one for items (ESP.Item/*) - so enemies and drops can be styled independently.
    public static ConfigEntry<bool> EspEnemyBoxes;
    public static ConfigEntry<bool> EspEnemyLabels;
    public static ConfigEntry<bool> EspEnemyLines;
    public static ConfigEntry<bool> EspEnemyDistance;
    public static ConfigEntry<bool> EspItemBoxes;
    public static ConfigEntry<bool> EspItemLabels;
    public static ConfigEntry<bool> EspItemLines;
    public static ConfigEntry<bool> EspItemDistance;
    public static ConfigEntry<int> EspMaxDraw;
    public static ConfigEntry<bool> EspEnemies;
    public static ConfigEntry<bool> EspChests;
    public static ConfigEntry<bool> EspFilterOpenedChests;   // v0.18.0: skip chests whose interact status is DONE
    public static ConfigEntry<bool> EspDrops;
    public static ConfigEntry<bool> EspDropItemNames;    // v0.25.0: 掉落物显示真实名称
    // v0.23.0: the 12 per-group drop sub-toggles (ESP.DropGroups/*, all default true). The master stays
    // EspDrops (ESP.Categories/Drops): master off suppresses every group.
    public static ConfigEntry<bool> DropWeapons, DropAmmo, DropThrowables, DropConsumables, DropCurrency,
        DropRelics, DropKeys, DropMaterials, DropSeason, DropRevive, DropSpecial, DropUnknown;
    public static ConfigEntry<bool> EspPortals;
    public static ConfigEntry<bool> EspOther;
    public static ConfigEntry<bool> EspVault;        // v0.13.0: the 金库 (vault) category
    public static ConfigEntry<bool> EspNpcs;         // v0.22.0: NPC entities (EspCategory.Npc)
    public static ConfigEntry<string> ColNpc;        // v0.22.0: its colour
    public static ConfigEntry<string> ColVault;      // v0.13.0: its colour
    // v0.24.0 — the three read-only recon probes of the rage batch (LOG ONLY, each with its own line budget).
    public static ConfigEntry<bool> BhopProbe;       // 连跳探针: 2 lines/s, <=200 lines per session
    public static ConfigEntry<bool> TpsAimProbe;     // TPS 相机探针: 1 line/s, <=100 lines per session
    public static ConfigEntry<bool> Aim360Probe;     // 全向选目标探针: 1 line/s, <=100 lines per session
    public static ConfigEntry<string> ColEnemy;
    public static ConfigEntry<string> ColChest;
    public static ConfigEntry<string> ColDrop;
    public static ConfigEntry<string> ColPortal;
    public static ConfigEntry<string> ColOther;

    public static KeyCode MenuKeyCode = KeyCode.Home;
    public static KeyCode MenuFallbackCode = KeyCode.F7;

    public static void Bind(ConfigFile cfg)
    {
        File = cfg;

        // Read the file BEFORE any Bind call: BepInEx writes a newly bound key into the file
        // immediately, so a check made after binding could never see the old schema.
        var preBind = ReadConfigText(cfg);

        Enabled = cfg.Bind("General", "Enabled", true, "Master switch for all GRAssist features.");
        ConfigVersion = cfg.Bind("General", "ConfigVersion", ConfigSchema,
            "Config schema version written by the plugin (internal; drives the one-time migrations). " +
            "v0.12.1: the default is now ConfigSchema itself, so a FRESH config file starts at the current " +
            "version and no migration runs on a new install (it used to be hard-coded to an old value, which " +
            "made every later migration fire on the first launch).");
        MenuKey = cfg.Bind("General", "MenuKey", "Home", "Key that toggles the GRAssist panel (Dear ImGui; the Unity-IMGUI panel is the fallback). UnityEngine.KeyCode name.");
        MenuKeyFallback = cfg.Bind("General", "MenuKeyFallback", "F7",
            "Fallback key that ALSO toggles the GRAssist panel (UnityEngine.KeyCode name), so one bad MenuKey can never lock the menu away.");
        RecoverPaused = cfg.Bind("General", "RecoverPaused", true,
            "v0.7.6: bounded recovery from the game's alt-tab pause. When Time.timeScale stays 0 for >2 s " +
            "while the window is FOCUSED, our panel is closed, no bind capture is active and the game is NOT " +
            "showing its own pause panel, send exactly one synthetic ESC tap (the same action the player would " +
            "take; ESC is the game's own pause toggle). At most once per 5 s, never while our menu is open, " +
            "never while the game's pause panel is up. v0.33.0: only when the pause began within 3 s of the game " +
            "LOSING FOCUS (alt-tab) - any other pause (pickers, reward/map panels, shops) belongs to the game and is " +
            "left alone (PAUSE_RECOVER skip reason=not-after-focus-loss). Logged as PAUSE_RECOVER.");

        UiScale = cfg.Bind("UI", "Scale", 0f,
            "v0.4.5: global UI scale for the menu and the ESP. 0 = auto = clamp(min(Screen.width/1920, Screen.height/1080), " +
            "0.75, 3.0) (1.00 at 1080p, 1.33 at 1440p, 2.00 at 4K). Any value in 0.5-4.0 overrides it (e.g. 1.5 for a " +
            "bigger menu on a small screen). Resolved once per change and logged as UI_SCALE.");
        Language = cfg.Bind("GUI", "Language", "zh",
            "界面语言 / Interface language. zh = 中文 (default), en = English. Switch in the panel header. Game names follow the game language.");
        HideGameCursor = cfg.Bind("GUI", "HideGameCursor", false,
            "v0.7.0: while the ImGui panel is open AND the game window is focused, hide the game/OS cursor and let " +
            "Dear ImGui draw its own. OFF by default, because the real cursor is already visible in this game: drawing " +
            "ImGui's cursor on top of it is exactly the 'two cursors' (有两层鼠标) defect. Turn it ON only if you prefer " +
            "ImGui's cursor; the game cursor is always restored when the panel closes.");
        StatusHud = cfg.Bind("GUI", "StatusHud", true,
            "v0.18.0: a fixed, right-aligned status overlay in the TOP-RIGHT corner of the game screen - one line " +
            "per item, showing only the important live states (aim mode + pull state, target distance/angle, " +
            "priority, the active FOV range, trigger, silent aim, bullet tracking, ESP + entity count). Drawn on " +
            "the native ImGui draw list, so it is visible with the panel closed. Panel row 实时状态栏 on the 界面 page. ON by default.");
        StatusHudDps = cfg.Bind("GUI", "StatusHudDps", true,
            "v0.38.0: 秒伤统计 - one more status-HUD line: the current DPS and the highest DPS of this run, in Chinese " +
            "count units (500万 / 16亿 / 1兆). Damage = the iHP of every server damage packet (s2cnetwar.GS2CWStatusHP, " +
            "read in a prefix that only adds it up) whose victim is an enemy; the averaging, the max and the text run on " +
            "an own background thread. A run lasts until the settlement (MainManager.RecWarReport consumes the war " +
            "report): level changes and 轮回 keep the max, it is cleared at the first scene change after the settlement " +
            "and kept in dps-run.txt across restarts. Read-only. Needs GUI/StatusHud to be seen. Default ON. " +
            "Logged DPS_PATCH / DPS_METER / DPS / DPS_RUN / DPS_SRC.");
        DpsWindow = cfg.Bind("GUI", "DpsWindow", 2f,
            "v0.38.0: 秒伤窗口 (seconds, 1-10, clamped) - the current DPS is the damage of the last N seconds divided by " +
            "N; the run max is the highest such value. Shorter = reacts faster but jumps more. Default 2.");
        StatusHudTotalDamage = cfg.Bind("GUI", "StatusHudTotalDamage", true,
            "v0.44.0: 总伤害 - one more status-HUD line: this run's total damage as the hold-C team panel shows it " +
            "(TeamWarData.GetTeamerDmg(hero)), in the same Chinese count units as the DPS line. The game only refreshes " +
            "that value when it asks for it, so while this is on the mod sends the panel's own request " +
            "(s2cnetwar.C2GSTeamDamage, no arguments) once per second inside a level; between two replies the DPS " +
            "meter's counter fills the gap (needs GUI/StatusHudDps for that, otherwise the line steps once per second). " +
            "Writes no game state. Needs GUI/StatusHud to be seen. Default ON. Logged TOTAL_DMG.");
        StatusHudRecycle = cfg.Bind("GUI", "StatusHudRecycle", true,
            "v0.44.0: 回收增益 - one more status-HUD line: the stack count of the hero's 「回收增益」 state (statedata " +
            "1858; +1 per golden cup / ink core recycled or per full 秘能觉醒 in the endless modes; weapon damage +2% and " +
            "skill damage +10% per layer, skill cooldown -0.5% per layer up to -90%). Read with " +
            "StateManager.GetStateObjectBySID(hero, 1858).Count; 0 without the state. Read-only. Needs GUI/StatusHud " +
            "to be seen. Default ON. Logged RECYCLE_LAYERS on every change.");
        DmgProbe = cfg.Bind("GUI", "DamageProbe", false,
            "v0.46.0: 伤害分析 - splits the damage you deal on enemies by source (weapon / weapon-borne skill / skill / the " +
            "game's special damage kinds / summons) with share, DPS, hits per second, average / highest / most common single " +
            "hit, weak-spot and lucky-hit rates and the element mix, plus the weapon's and hero's raw panel stats. Read-only; " +
            "uses the 秒伤统计 packet hook (works with that switch off). Shown under 杂项 → 界面 → 伤害分析结果 and written to " +
            "damage-probe.txt; 重新开始测量 appends the finished one to damage-probe-history.txt. Default OFF. " +
            "Logged DMG_PROBE.");
        DmgProbeAutoSegment = cfg.Bind("GUI", "DamageProbeAutoSegment", true,
            "v0.48.0: 测量自动分段 - with GUI/DamageProbe, the measurement restarts by itself on every level change, when the " +
            "first hit lands on a boss (首领) and when that boss dies; each finished part is appended to damage-probe-history.txt " +
            "and as one row to damage-probe-segments.txt (time, reason, scene, seconds, uptime, run rate, DPS, hits/s, capped " +
            "share, element factor, most common hit, top source, build). Read-only. Default ON.");
        StatusHudFarm = cfg.Bind("GUI", "StatusHudFarm", true,
            "v0.48.0: 刷伤状态栏 - with GUI/DamageProbe, two more status-HUD lines for the current measurement: the run rate " +
            "(damage / seconds since its first hit, idle included), the share of seconds with damage, the capped share of hits, " +
            "the average element factor of the capped hits (cap / base cap: weapon 1000万, skill 3000万) and hits per second. " +
            "Read-only. Needs GUI/StatusHud to be seen. Default ON.");
        NoticeSkipAnnouncement = cfg.Bind("Notice", "SkipAnnouncement", true,
            "v0.21.0: 跳过更新公告 (true skip) - the startup update announcement is never shown. The login flow's " +
            "notice step (MainProcess.InitSteamNotice / InitWegameNotice / InitZhanMengNotice .Start) is hooked: while " +
            "it runs, LoadingNoticePanel_Logic.ShowNotice is suppressed (the panel never activates, not even for one " +
            "frame), and the step then finishes itself via OnePObjectBase.Finish() - exactly what the 确认 button's " +
            "ClickLogin event does. No per-frame detection, no simulated click. If Finish() ever fails the notice is " +
            "shown again so 确认 stays reachable. Off = the hooks return immediately. Logged NOTICE_SKIP / " +
            "NOTICE_SKIP_PATCH. Default ON.");

        AimEnable = cfg.Bind("Aim", "Enabled", true,
            "v0.6.0: the ONE aim feature (the old F1 soft magnet and F2 forced aim are merged). ON by default; the " +
            "pull is our own capped rotation, synthesised as relative mouse motion (MouseInput-only since v0.17.0) " +
            "and never writes any game aim state. v0.34.0/v0.34.1: 拉枪开关 - this gates ONLY the camera pull; target " +
            "selection for the trigger / 静默自瞄 / 子弹追踪 runs with it off (that replaced Aim/SilentOnly).");
        AimBind = cfg.Bind("Aim", "Bind", "Alt",
            "Aim trigger bind: any UnityEngine.KeyCode name (Alt/LeftAlt/RightAlt/...), or a mouse button as " +
            "Mouse0=left, Mouse1=right, Mouse2=middle, Mouse3=X1 side, Mouse4=X2 side (Mouse5/Mouse6 for the " +
            "rest), or Always. Use the panel's bind row to capture a key/mouse button instead of typing it.");
        AimTriggerMode = cfg.Bind("Aim", "TriggerMode", "Hold",
            "Hold = pull while the bind is held; Toggle = press once to latch, press again to release (按住/切换).");
        AimLockMode = cfg.Bind("Aim", "LockMode", "Soft",
            "Soft = gentle magnet (MaxDegPerSec/ConeDegrees); Hard = strong lock (HardMaxDegPerSec/HardConeDegrees). 软锁/强锁.");
        AimStrength = cfg.Bind("Aim", "Strength", 50,
            "Pull strength 0-100 -> % of the active cap: effective degrees/second = cap * strength/100.");
        AimMaxDegPerSec = cfg.Bind("Aim", "MaxDegPerSec", 40f, "Soft-lock cap in degrees/second (0-180).");
        AimConeDegrees = cfg.Bind("Aim", "ConeDegrees", 20f, "Soft-lock crosshair cone in degrees (0-45).");
        AimHardMaxDegPerSec = cfg.Bind("Aim", "HardMaxDegPerSec", 180f, "Hard-lock cap in degrees/second (0-180).");
        AimHardConeDegrees = cfg.Bind("Aim", "HardConeDegrees", 45f, "Hard-lock crosshair cone in degrees (0-45).");
        AimMaxRange = cfg.Bind("Aim", "MaxRange", 60f, "Maximum target distance in metres.");
        AimRequireVisible = cfg.Bind("Aim", "RequireVisibleRay", true,
            "v0.17.0: default ON (it was OFF). Require a clear line of sight before pulling - the pull refuses a " +
            "target behind cover, and AIM_GATE names the blocking collider. Set it to false in the cfg to pull " +
            "through cover again.");
        AimStrictLos = cfg.Bind("Aim", "StrictLos", true,
            "v0.19.0: 严格可见 - the aim's visibility check samples SEVERAL points (weak spot + body) and rejects " +
            "the target if ANY of them is blocked, instead of accepting a target when a single ray happens to pass. " +
            "This is the fix for the reported 隔墙瞄人 / 转火锁到墙后敌人 (the game's own AimatMask ray can miss thin " +
            "cover). ON by default; set it to false in the cfg to fall back to the single-ray check. Logged as " +
            "AIM_GATE (the aim workstream owns the reader).");
        AimIgnoreInvincible = cfg.Bind("Aim", "IgnoreInvincible", false,
            "v0.22.0: 忽略无敌/空血 - the aim, auto trigger, silent aim and bullet tracking skip a candidate that is " +
            "currently invincible or whose blood bar is already empty (不朽倒计时 / 延时退场 / Boss 阶段无敌 / HP 已空). " +
            "Not skipped: 守护 shield/armour monsters (v0.25.0/v0.28.0), the 哨子 summon countdown (v0.23.1), 琉璃屏障 " +
            "monsters (v0.36.6: the barrier carries the invincible bit until the first hit; v0.37.2: each one gets ONE shot, then is held " +
            "back until the game shows the hit landed and its short immunity is over - an unconfirmed shot is retried; v0.37.3: decided by the barrier states 1210 / 1209 alone, whatever the invincible bit or shield say) and the 精英飞鸟骑士 flight-rage " +
            "countdown (v0.36.7, state 7166: only the undie rule is lifted). " +
            "Always skipped, shield or not: 沉睡石像 petrified monsters (v0.36.9, state 7942, the game's own IsPetrochemical). " +
            "Skipped beyond 15 m of the hero: 抵近射击 / 刀尖舔血 monsters (v0.37.1, state 33163 - hits from beyond 16 m deal 1 damage). " +
            "Pure read: no game state is written and ESP/outline drawing is unaffected. Logged TARGET_SKIP reason=..., WUDI_STATES, GLASS_SHOT, STONE_STATE and STATE_CENSUS.");
        AimSkipDecoys = cfg.Bind("Aim", "SkipDecoys", true,
            "v0.36.0: 跳过钱龙分身 - in the 钱龙关 (宝箱怪, the golden dragon room) the aim, auto trigger, silent aim and " +
            "bullet tracking never pick the dragon's decoys (钱尤, model rows 2344-2346 「宝箱怪分身」), only the real one. " +
            "A selection rule like Aim/StrictLos (default ON): pure read, no game state is written, ESP still draws the " +
            "decoys. Logged TARGET_SKIP reason=decoy and DECOY_PROBE. Evidence: docs/evidence/money-dragon-decoy-evidence.md.");
        AimHitbox = cfg.Bind("Aim", "Hitbox", "Auto",
            "Where to aim: Weak (the weak spot; v0.36.4: a monster WITHOUT a usable weak spot - e.g. the tiny one-hit " +
            "critters - is aimed at its body centre instead of never being selected), Body (hitbox centre via " +
            "OCBodysPart.GetCenterTrans), Auto (weak spot when it is reachable and within a small angle, else the body " +
            "centre). 弱点 / 全身 / 自动.");
        AimPriority = cfg.Bind("Aim", "Priority", "Crosshair",
            "v0.17.0 target priority (replaced AngleWeight/DistanceWeight): Crosshair = 靠近准星 (the angle to the " +
            "crosshair), Distance = 敌我距离 (the distance to the hero). Lower wins; the switch margin " +
            "(Aim/SwitchMargin) is applied to this score.");
        AimDrawFovRange = cfg.Bind("Aim", "DrawFovRange", false, "v0.17.0: draw a fixed screen-centre circle whose radius is converted from the active FOV range and the camera's field of view - a reference for the pull's working area. ImGui overlay path only.");
        AimPredictLead = cfg.Bind("Aim", "PredictLead", false,
            "v0.18.0: 弹道预判 - predict the target's motion and aim ahead by the bullet's flight time instead of " +
            "at where the target is right now. The computed lead is clamped by Aim/MaxLeadDeg. Default OFF.");
        AimMaxLeadDeg = cfg.Bind("Aim", "MaxLeadDeg", 10f,
            "v0.18.0: 预判角度上限 - the computed lead is clamped to this many degrees (0 = off, i.e. no lead at " +
            "all) so a bogus velocity can never throw the crosshair.");

        AimSwitchMargin = cfg.Bind("Aim", "SwitchMargin", 25f,
            "Stickiness: the current target is kept unless another candidate is better by this many percent " +
            "(0 = always take the best). This is what stops snap-switching between two enemies.");
        AimLeadMs = cfg.Bind("Aim", "LeadMs", 0f,
            "v0.7.5: OFF by default and NOT RECOMMENDED. A fixed time lead overshoots badly at close range " +
            "(an adjacent enemy makes the camera circle it), which is why v0.7.4's default of 100 was reverted. " +
            "0 = no lead (the v0.7.3 behaviour); only raise it for very fast distant targets. Logged as lead=.");
        AimSlewDegPerSec = cfg.Bind("Aim", "SlewDegPerSec", 0f,
            "v0.7.5: OFF by default (0 = unlimited, the v0.7.3 behaviour). The v0.7.4 slew limit smoothed the " +
            "input of the loop but added lag on a jumping/close target, so it is opt-in now. Logged as slew=.");
        AimDzVelGain = cfg.Bind("Aim", "DzVelGain", 0f,
            "v0.7.5: 0 by default = the fixed v0.7.3 dead zone (UiScale.S(2px)). The v0.7.4 velocity-adaptive " +
            "widening (dz = base + gain * |vpVel|/60) is opt-in: it made the pull stop too early on a moving " +
            "target. Logged as dz= on every pull line.");
        AimWeakOffsetY = cfg.Bind("Aim", "WeakOffsetY", 0f,
            "v0.13.4/v0.35.0: 弱点上下微调 - a live vertical fine adjustment (metres, positive = HIGHER) applied on top of " +
            "the resolved weak point. v0.35.0: the weak point is the bounds centre of a collider the game itself counts as " +
            "a weak spot (tag Monster_Weakness / Monster_PartWeakness / Flaw / Weakness_Flaw, docs/evidence/absorb-" +
            "weakspot-shield-evidence.md §3), so the right value is 0 and the 0.35.0 migration resets it once (it is no " +
            "longer on the panel). Logged as AIM_POINT used=(..) src=<tag> off=<m>.");
        RespectGameSnap = cfg.Bind("Aim", "RespectGameSnap", true,
            "v0.14.4: while the player holds ADS (right mouse / Fire2) the game's own third-person camera snap " +
            "runs (ThirdPersonCamera.Apply, RVA 0x10B9E10: `snap=true` on Input.GetButton(\"Fire2\"), yaw driven by " +
            "snapSmoothLag/snapMaxSpeed, cleared once the error is < 3 deg - decompiled-logic.md §4). That snap " +
            "writes the SAME yaw our pull wants to write, so the pull is suspended while it is active (logged " +
            "AIM_SKIP reason=game-snap) and resumes the moment ADS is released. Off = the pull always writes.");
        SilentAim = cfg.Bind("Aim", "SilentAim", false,
            "v0.15.0/v0.34.0: 静默自瞄 - redirect the SHOT, never the camera. A postfix on CArgBase.GetScreenRayEndPos " +
            "(RVA 0x12EB3B0, unique, 3 callers) returns the shared target solution's point itself (the live weak/head/" +
            "body anchor, plus the intercept lead when Aim/PredictLead is on) for every shot of ours whose target lies " +
            "within Aim/SilentAimMaxDeg of the crosshair; any other shot is left untouched (v0.34.0: no partial " +
            "rotation - that only ever missed). The ray's own spread/fan deviation is kept around the target and the " +
            "cartoon's pre-hit flag is cleared on a redirected shot. Target selection runs whenever this is on " +
            "(Aim/SilentNeedBind = only while the aim bind is held). Logged SILENT_AIM apply=.. / skip reason=.. and " +
            "SHOT_CARTOON type=.. (the bullet family of each redirected shot, bounded).");
        SilentAimMaxDeg = cfg.Bind("Aim", "SilentAimMaxDeg", 15f,
            "v0.15.0/v0.34.0: 静默FOV范围 in degrees (0.1..180) - a shot is redirected only when the point it is sent " +
            "to lies within this angle of the crosshair (180 = anywhere, with Aim/SelectAll for targets behind you). " +
            "Up to v0.33.x this was a per-shot rotation cap; the default (15) is unchanged.");
        SilentNeedBind = cfg.Bind("Aim", "SilentNeedBind", false,
            "v0.34.0: 静默需按住瞄准键 - 静默自瞄 only redirects while the aim bind (Aim/Bind) is held or latched. " +
            "Default OFF: the silent redirect works on its own whenever Aim/SilentAim is on (up to v0.33.x it " +
            "silently required the aim bind, unless Aim/SelectAll was on).");
        AimSelectAll = cfg.Bind("Aim", "SelectAll", false,
            "v0.24.0: 全向选目标 (360 deg) - the crosshair-CONE elimination is skipped, so a target anywhere around " +
            "the hero is a candidate. Aim/MaxRange, Aim/RequireVisibleRay, Aim/StrictLos and 忽略无敌 are all still " +
            "applied, and the camera is never forced to turn: a target beyond +/-90 deg is reached through 静默自瞄 " +
            "(the shot is redirected, see Aim/SilentAimMaxDeg), while a nearer one keeps the normal pull. Default " +
            "OFF. Logged AIM360 (Debug/Aim360Probe) and AIM_SKIP reason=behind.");
        // v0.34.1: Aim/SilentOnly (仅静默) is no longer bound - see the 0.34.1 migration below.
        AimDrawAimPoint = cfg.Bind("Aim", "DrawAimPoint", false,
            "v0.34.1: 绘制瞄点 - draw a small marker where the shared aim solution sends the shot (the live weak/head/" +
            "body point; with Aim/PredictLead a second marker at the intercept lead and a line between them). The " +
            "point is projected on the main thread once per frame; drawing only, nothing is written. Default OFF.");
        AimNoAdsSnap = cfg.Bind("Aim", "NoAdsSnap", false,
            "v0.25.0/v0.35.0: 屏蔽武器吸附 - weapons whose right button pulls the view onto a monster (追猎's three " +
            "吸附 tiers) can no longer turn the camera. v0.35.0 found the real writer (docs/evidence/absorb-weakspot-" +
            "shield-evidence.md §2): the trace-gun absorb - AbsordComBase.RotateToTargetDir (skipped), " +
            "AbsordComManager.SetFastAbsord (skipped) and AbsordComBase.OpenDamp (its mouse slowdown rewritten to 0 = " +
            "none). The v0.25.0/v0.28.0 hooks (ThirdPersonCamera.Apply, AutoAimat.Rotation) stay bound for the other " +
            "snaps. Target finding, the tier switch and every other right-button function are untouched. Default OFF; " +
            "自动战斗 turns it on. Logged ADS_SNAP suppressed=1 src=absorb|fast|damp|tps|fps.");
        EspDropItemNames = cfg.Bind("ESP", "DropItemNames", true,
            "v0.25.0: 掉落物显示真实名称 - a drop label shows the item's own name (weapon name, affix name, ...) " +
            "instead of the generic 掉落物. ON by default; turn it OFF to get the old generic text back. Names " +
            "are resolved through the item config and cached per id (ESP_NAME_MISS id=.. when a name is missing).");
        SmithUpgradeAll = cfg.Bind("Misc", "SmithUpgradeAll", false,
            "Shift + click Upgrade at the craftsman to repeat the original action on that weapon until the game disallows it. Click to cancel. Solo only, default off. Logged SMITH.");
        RecycleTimer = cfg.Bind("Misc", "RecycleTimer", false,
            "In solo play, periodically recycle eligible drops using the selected categories and open unlocked goblet chests with RecycleGoldenCups. Independent of the manual key. Default off. Logged RECYCLE.");
        RecycleTimerWeapons = cfg.Bind("Misc", "RecycleTimerWeapons", true,
            "Include dropped weapons when RecycleTimer is enabled. Turn off to keep weapons for inspection. Default on.");
        RecycleInterval = cfg.Bind("Misc", "RecycleInterval", 3f,
            "Seconds between automatic recycling scans, including automatic scroll discard. Range 1 to 60, default 3. Discard delay and protection rules still apply.");
        RecycleEnabled = cfg.Bind("Misc", "RecycleEnabled", false,
            "v0.25.0: 一键回收 - press Misc/RecycleKey to recycle every recyclable dropped weapon on the current " +
            "map (the same thing the game's Z 长按 回收 does). Default OFF; nothing is read or pressed while it " +
            "is off. Logged RECYCLE start / RECYCLE item / RECYCLE done.");
        RecycleKey = cfg.Bind("Misc", "RecycleKey", "F8",
            "v0.25.0: 一键回收的按键 (any UnityEngine.KeyCode name, captured from the panel). Default F8.");
        RecycleRadius = cfg.Bind("Misc", "RecycleRadius", 0f,
            "Manual and timed recycling range in metres for dropped items. Zero covers the map. Chest interactions are separate.");
        RecycleScrolls = cfg.Bind("Misc", "RecycleScrolls", false,
            "v0.40.0: 回收秘卷 - the recycle key also recycles scroll drops (RELIC / RELIC_CURSE) through the same " +
            "C2GSRecycleDrop message the game's own Z-hold on a scroll sends (RelicManager.RecycleDropRelic). A scroll is " +
            "sent only when the game itself would offer 按住回收 for it (HeroCtrlMgr.CheckCanRecovery) and, with " +
            "Misc/RecycleScrollsOwnedOnly, only when the game's own panel tip reads 已拥有. Blank / mystery scrolls are never " +
            "sent. Default OFF. Logged RECYCLE_SCROLL (one line per scroll considered, <= 120 per session).");
        RecycleScrollsOwnedOnly = cfg.Bind("Misc", "RecycleScrollsOwnedOnly", true,
            "v0.40.0: 只回收已拥有的秘卷 - with Misc/RecycleScrolls, keep every scroll the game does not mark 已拥有: not owned, " +
            "and 已拥有普通版 (a 强化 drop while you own only the normal version - picking it up upgrades yours). The owned " +
            "state is the game's own (RelicManager.m_EquipRelic[sid].CurGrade, the read behind PCItemBaseTitle.SetOwnTips); " +
            "a scroll the game would still let you pick (RelicManager.CheckRelicCanGet, e.g. CAN_REPICKUP) and any scroll " +
            "whose state cannot be read are kept too. Default ON; OFF = recycle every scroll the game offers to recycle.");
        RecycleGoldenCups = cfg.Bind("Misc", "RecycleGoldenCups", false,
            "Open unlocked Golden Goblet chests and recycle only replacement goblets during manual or timed recycling. Extended level-clear chest reach only applies to local solo runs. Default off. Logged RECYCLE_CUP.");
        ScrollHints = cfg.Bind("Misc", "ScrollHints", true,
            "v0.48.0: 秘卷标注 - read-only labels for total-damage farming: scroll drops on the ESP get ·推荐 / ·封顶无害 / " +
            "·不建议 (the rating table in ScrollAdvisor.cs, model doc §2.4) and the 灵气连接 a scroll would advance (·灵气「X」还差 N); " +
            "while 祸福相依's choose panel, the 行脚商 or a scroll choose panel is open, a box on the left lists the candidates with " +
            "the same words. Reads only (MonsterRelicManager / WarShopManager / the panel's own list). Default ON. Logged SCROLL_HINT.");
        MonsterRelicHints = cfg.Bind("Misc", "MonsterRelicHints", true,
            "v0.48.0: 怪物秘卷标注 - in 祸福相依's choose panel each candidate also shows the monster relic it brings " +
            "(MonsterRelicData: the row whose HeroRelicID is the scroll) as 有利 (灵猫九命 / 救命稻草 / 三重轮回 / 鲜血圣物 …: the " +
            "monster absorbs more counted hits) or 有害 (免伤 / 减伤); enemy ESP labels get ·锁伤 / ·鞭尸 / ·多一命 / ·易伤 / ·利刷 " +
            "/ ·免伤 / ·减伤 for the relics they carry (BloodBarCom.monsterRelicDict). Read-only. Default ON.");
        AutoDiscardScrolls = cfg.Bind("Misc", "AutoDiscardScrolls", false,
            "v0.48.0: 自动丢弃秘卷 - a scroll drop (RELIC / RELIC_CURSE; never blank / mystery / 三选一) that the rules below " +
            "pick is recycled for you, through the same C2GSRecycleDrop message the game's Z hold and the recycle key send " +
            "(one at a time, after it has lain operable Misc/AutoDiscardDelay seconds, only when the game itself offers 回收 - " +
            "HeroCtrlMgr.CheckCanRecovery). Rules, in order: Misc/AutoDiscardKeepIds is never sent; a 已拥有 duplicate the game " +
            "will not let you pick goes with Misc/AutoDiscardOwned; 已拥有普通版 (an upgrade) never goes; Misc/AutoDiscardIds goes; " +
            "with Misc/AutoDiscardBad the 不建议 rating goes; with Misc/AutoDiscardKeepSuit a scroll that advances a 灵气连接 stays. " +
            "Independent of Misc/RecycleEnabled. Default OFF. Logged RECYCLE_AUTO.");
        AutoDiscardBad = cfg.Bind("Misc", "AutoDiscardBad", true,
            "v0.48.0: with Misc/AutoDiscardScrolls, also discard every scroll rated 不建议 (fewer hits / more reloads / fewer element " +
            "procs / slower running - not 'reduces damage': those are harmless once every hit is capped). Default ON.");
        AutoDiscardOwned = cfg.Bind("Misc", "AutoDiscardOwned", true,
            "v0.48.0: with Misc/AutoDiscardScrolls, also discard a scroll the game marks 已拥有 and will not let you pick " +
            "(RelicManager.CheckRelicCanGet false) - it can only be recycled anyway. Default ON.");
        AutoDiscardKeepSuit = cfg.Bind("Misc", "AutoDiscardKeepSuit", true,
            "v0.48.0: with Misc/AutoDiscardScrolls, keep a 不建议 / listed scroll that would advance a 灵气连接 you have started " +
            "(SuitInfoManager: an unmet SUIT_RELIC condition of a suit with a condition met). Default ON.");
        AutoDiscardIds = cfg.Bind("Misc", "AutoDiscardIds", "",
            "v0.48.0: 丢弃名单 - scroll SIDs (comma-separated) Misc/AutoDiscardScrolls always discards (unless owned-normal = an " +
            "upgrade). The panel's 丢弃 button adds to it.");
        AutoDiscardKeepIds = cfg.Bind("Misc", "AutoDiscardKeepIds", "",
            "v0.48.0: 保留名单 - scroll SIDs (comma-separated) Misc/AutoDiscardScrolls never discards. The panel's 保留 button adds to it.");
        AutoDiscardDelay = cfg.Bind("Misc", "AutoDiscardDelay", 1.5f,
            "v0.48.0: seconds a scroll drop must lie operable before Misc/AutoDiscardScrolls sends it (time to see it). 0.5-10.");
        MiscInteractWhileFiring = cfg.Bind("Misc", "InteractWhileFiring", false,
            "v0.37.7: 开火时可互动 - F and the Z hold keep working while you (or the trigger / auto combat) fire: every " +
            "chest, merchant, ground drop (weapons, 秘卷) and the 夜姬丸 cannonball. The game's one trigger check " +
            "(TriggerManager.BeginTriggerTimer) hides every prompt and clears the F target while TriggerManager.isAtkHide " +
            "is set - which it is whenever HeroAttackCtrl.IsFire (a weapon or a skill action firing) - and the hidden item " +
            "panel also breaks a running Z hold (回收). ON = a prefix clears that one bool right before the check, so the " +
            "prompt, the F target and the Z hold stay as when not firing (per-frame clear if the hook cannot be bound). " +
            "Panels / hook rope / aim-down-sights (inHideState) and a skill's explicit interaction ban (FORBID_OPACTION) " +
            "are left alone. OFF / level exit / death: the bool gets the game's own value back (IsFire). Default OFF. " +
            "Logged INTERACT_FIRE_PATCH / INTERACT_FIRE.");
        DemonDropAutoTrigger = cfg.Bind("Misc", "DemonDropAutoTrigger", false,
            "v0.39.0: 自动激活妖气掉落物 - a 妖气掉落物 (OCDrop.OCDropDemon, SID 5518 / 5522) only bursts into 精魄 and items " +
            "when the hero comes within its own radius (6 m, 8 m for a quality item): the game's timer " +
            "(OCDropDemon.CanOPTimerCallBack, every 0.2 s) compares the distance with OCDropDemon.checkDis and then sends " +
            "its own pickup (OP -> C2GSPickUp). ON = a prefix on that check writes checkDis = Misc/DemonDropRadius right " +
            "before the compare, a postfix puts the drop's own value back as soon as it fired; every other condition " +
            "(alive, not paused, pickup rules, sent once) stays the game's. OFF / level exit / death: drops that have " +
            "not fired get their own radius back. A drop that fired only because of the wider radius and is still on " +
            "the map 5 s later (the server did not take it) is re-armed the way the game does on revive and keeps its " +
            "own radius. Default OFF. Logged DEMON_DROP_PATCH / DEMON_DROP / DEMON_DROP_REVERT.");
        DemonDropRadius = cfg.Bind("Misc", "DemonDropRadius", 0f,
            "v0.39.0: 妖气激活距离 (metres, 0-200). 0 = the whole map. A value below a drop's own radius (6 / 8 m) " +
            "changes nothing - the radius is never made smaller than the game's.");
        MiscAutoCannon = cfg.Bind("Misc", "AutoCannon", false,
            "v0.43.0: 自动炮弹 - in a level with a cannon NPC (OCNpc.OCCannonNpc, the 夜姬丸 boss fight), at any distance: " +
            "no cannonball in hand (SubKeyManager.HaveCannonkey false) -> the nearest pickable cannonball " +
            "(OCDrop.OCDropKeyItem, IsCanOP) runs its own OP() - the function the game's F runs (pickup rules -> " +
            "C2GSPickUp); cannonball in hand -> the nearest cannon gets the message its F sends (s2cnpc.C2GSNPCInteract), " +
            "without the client-side reach check (v0.44.1: after 2 far loads with no effect in a level, only once you are " +
            "within the cannon's InteractDis). At most 5 pickup sends per cannonball; 5 far + 5 near loads per cannonball " +
            "in hand; 1.5 s apart. " +
            "Never while paused, unfocused, in a cutscene, with a panel / shop open or the hero dead. No hooks, no game-state " +
            "writes. Default OFF. Logged AUTO_CANNON (<= 200 lines per session).");
        AutoSkillEnabled = cfg.Bind("AutoSkill", "Enabled", false,
            "v0.42.0: 自动技能 - in combat, every ADAPTED skill is cast as soon as the game itself would accept it; a skill " +
            "that is not adapted is never touched. In combat = a live monster (NewPlayerManager.MonsterLst, the game's own " +
            "'fighting' list) within AutoSkill/CombatRange of the hero. The casts go through the game's own key entry points " +
            "(E: PCWarPanelManager.OnStartActiveSkills / OnButtonUpActiveSkills; G: S8Manager.OnDown / OnUp - not the G key " +
            "itself, which would also fire the suit skill and the 秘器 recycle), each after the game's own checks (cooldown, " +
            "energy, forbidden, weapons) so the game never shows a 冷却中 / 能量不足 toast. Never while paused, unfocused, in " +
            "a cutscene, with a panel / shop open or the hero dead. Writes no game state, no hooks. Default OFF. Logged " +
            "AUTO_SKILL / AUTO_SKILL_COMBAT / AUTO_SKILL_PROBE / AUTO_SKILL_CAST / AUTO_SKILL_SKIP.");
        AutoSkillCombatRange = cfg.Bind("AutoSkill", "CombatRange", 40f,
            "v0.42.0: 战斗判定距离 (metres, 0-150). The fight counts as on while a live monster is this close to the hero; " +
            "0 = any live monster of the level.");
        AutoSkillAoWuDualWield = cfg.Bind("AutoSkill", "AoWuDualWield", true,
            "v0.42.0: 獒乌「精英双持」(E, career skill 1301 - any career skill of PerformSubType 2 = CareerPerform_DoubleHold). " +
            "In combat and NOT dual wielding, cast it as soon as it is ready: cooldown over, not in use, both weapon slots " +
            "filled, the weapon can be dual held, not forbidden. If no dual wield starts within 2 s, E is left alone for 8 s. " +
            "Only acts while AutoSkill/Enabled is on.");
        AutoSkillLuWuShield = cfg.Bind("AutoSkill", "LuWuShield", true,
            "v0.42.0: 魂坠「陆吾护盾」(G, third item 1001 / skill 52001). In combat, cast whenever its energy covers the cost " +
            "(attrDict Energy >= EnergyCost) and its cooldowns are over - again and again while the energy lasts, so the " +
            "shields stack. Left to the game when its own auto-release gem is equipped (S8Manager.AutoRelease). Only acts " +
            "while AutoSkill/Enabled is on.");
        BulletTracking = cfg.Bind("Aim", "BulletTracking", false,
            "v0.16.0/v0.34.0: 子弹追踪 - OUR OWN fired bullets home in on the target. v0.34.0 re-hooked it onto the real " +
            "hit path: a prefix on RayCastCartoon.HitTargetCtrl (RVA 0x1910E90, virtual slot 32) re-aims " +
            "m_checkbulletattdir (0x150, the direction the game ray-casts every frame) from the bullet's position, " +
            "and m_showbulletattdir (0x168, the tracer) from the tracer's position, before the game advances them. " +
            "The v0.16.0 ServerUpdateRay hook only ever saw OTHER casters' rays (0 applies in 10 sessions). Each " +
            "bullet is bound on its first frame to the shared target if it lies within Aim/TrackFovDeg of the " +
            "bullet's heading and inside TrackMaxRange; it then turns toward that target (or its intercept, with " +
            "Aim/PredictLead) by at most TrackTurnDegPerSec per second. The camera is never written and the speed is " +
            "untouched. Logged TRACK apply=.. bound=.. rebind=.. / skip reason=..");
        TrackTurnDegPerSec = cfg.Bind("Aim", "TrackTurnDegPerSec", 0f,
            "v0.16.0/v0.34.0: the steering limit of 子弹追踪 in degrees/second (the frame allowance is this * dt). " +
            "0 = no limit (v0.34.0 default): the bullet flies straight at the target every frame. A bullet the game " +
            "checks over its whole distance in one frame (m_extCheck 4) is steered fully or not at all.");
        TrackMaxRange = cfg.Bind("Aim", "TrackMaxRange", 0f,
            "v0.16.0: 子弹追踪 only binds a bullet to a target inside this distance (metres). 0 = use Aim/MaxRange.");
        TrackFovDeg = cfg.Bind("Aim", "TrackFovDeg", 45f,
            "v0.34.0: 追踪FOV范围 (1-180 deg) - a bullet is bound only to a target within this angle of its own " +
            "heading at its first frame (180 = any direction). Also widens target selection while 子弹追踪 is on.");
        TrackRetarget = cfg.Bind("Aim", "TrackRetarget", true,
            "v0.34.0: 目标阵亡改追 - a bullet whose bound target died or vanished mid-flight is re-bound to the current " +
            "target (same FOV rule from its current heading); off = it flies straight on.");
        AutoFireEnable = cfg.Bind("AutoFire", "Enabled", false,
            "v0.6.0 auto trigger: holds the left mouse button (synthesised input, so the game's own ammo/reload/cooldown " +
            "logic applies) while the aim target is within AngleDegrees of the crosshair OR within PixelRadius pixels " +
            "of it. Off by default.");
        AutoFireBind = cfg.Bind("AutoFire", "Bind", "Mouse4",
            "Auto-trigger bind: any UnityEngine.KeyCode name, or a mouse button as Mouse0=left, Mouse1=right, " +
            "Mouse2=middle, Mouse3=X1 side, Mouse4=X2 side (Mouse5/Mouse6 for the rest). Capture it from the panel " +
            "instead of typing.");
        AutoFireTriggerMode = cfg.Bind("AutoFire", "TriggerMode", "Hold",
            "Hold = fire while the bind is held; Toggle = press once to arm, press again to disarm (按住/切换).");
        AutoFireAngle = cfg.Bind("AutoFire", "AngleDegrees", 3f,
            "Fire while the target is within this angle of the crosshair (degrees). v0.6.1 default 3 (was 1.5: the " +
            "v0.6.0 session showed releases at 1.50/1.53/1.62deg - the pull leaves a small residual).");
        AutoFirePixelRadius = cfg.Bind("AutoFire", "PixelRadius", 60f,
            "v0.6.1: also fire when the target is within this many SCREEN pixels of the crosshair (scaled by the UI " +
            "scale) - the player-visible test. The two gates are OR-ed.");
        AutoFireRequireAimBind = cfg.Bind("AutoFire", "RequireAimBind", false,
            "v0.6.1: fire only while the Aim bind is also held (off = the auto-fire bind alone is enough).");
        AutoFireSettleMs = cfg.Bind("AutoFire", "SettleMs", 150f,
            "v0.7.4: the on-target condition must hold CONTINUOUSLY for this long before the first shot (the " +
            "timer resets on any off-target/blocked frame), so a single-shot weapon is not fired before the " +
            "pull has settled. Logged as AUTOFIRE_WAIT settle=ms.");
        AutoFireFireMaxAngle = cfg.Bind("AutoFire", "FireMaxAngle", 1.5f,
            "v0.7.4 fire-time accuracy gate (degrees): the target must be at least this centred to shoot. " +
            "Tighter than AngleDegrees on purpose - AngleDegrees acquires, this one pulls the trigger.");
        AutoFireFirePixelRadius = cfg.Bind("AutoFire", "FirePixelRadius", 25f,
            "v0.7.4 fire-time accuracy gate in SCREEN pixels (scaled by the UI scale), OR-ed with FireMaxAngle.");
        AutoFireRequireVisible = cfg.Bind("AutoFire", "RequireVisibleRay", true,
            "Require a clear line of sight before firing (same ray as the aim: from 0.5 m in front of the " +
            "camera to the aim point, ignoring the hero, treating the target's own collider as visible). " +
            "Blocks through cover and logs AUTOFIRE_BLOCKED losBlockedBy=<collider>/layerN@Dm.");
        AutoFireMaxRange = cfg.Bind("AutoFire", "MaxRange", 60f, "Do not fire at targets farther than this (metres).");
        // v0.24.0 — 狂暴扳机 (rage trigger): the two accuracy gates are skipped, every fail-safe is kept.
        AutoFireRageMode = cfg.Bind("AutoFire", "RageMode", false,
            "v0.24.0: 狂暴扳机 - skips BOTH accuracy gates: the acquire gate (AutoFire/AngleDegrees | PixelRadius) " +
            "and the fire-time gate (FireMaxAngle | FirePixelRadius), so the trigger fires as soon as there is a " +
            "target. Everything that keeps the synthesised click safe still applies: a live aim target " +
            "(aim.Active && TargetId>=0), AutoFire/MaxRange, the optional RequireVisibleRay ray, RequireAimBind, " +
            "the settle delay and every release path (target loss / pause / focus loss / death / level change). " +
            "Default OFF. Logged AUTOFIRE rage=1.");
        AutoFireRageSettleMs = cfg.Bind("AutoFire", "RageSettleMs", 0f,
            "v0.24.0: 狂暴稳定延时 - the on-target time that must hold CONTINUOUSLY before the first shot while " +
            "RageMode is on (ms; 0 = fire immediately). Only read in rage mode; the normal mode keeps " +
            "AutoFire/SettleMs (150 ms). Default 0.");
        AutoFireLinkFire = cfg.Bind("AutoFire", "LinkFire", true,
            "v0.34.0: 联动开火 - when 静默自瞄 would redirect the shot (target inside Aim/SilentAimMaxDeg) or 子弹追踪 " +
            "would carry it (inside Aim/TrackFovDeg and a turn it can make), the trigger fires WITHOUT waiting for the " +
            "crosshair gates and without the settle delay - the same eligibility rule the shot hooks use, so it never " +
            "fires a shot that would not be carried. Range, visibility, the aim-bind requirement and every release " +
            "path still apply. Logged AUTOFIRE press via=silent|track|crosshair|rage.");
        AutoFireDualWield = cfg.Bind("AutoFire", "DualWield", true,
            "v0.37.5: 双持两枪齐射 - while 獒乌 dual wields (精英双持) the game fires ONE gun per key: 开火 (left button) " +
            "and 武器技能 (right button by default) - the 双持开火模式 setting 默认/反转 only swaps which gun each key " +
            "fires. With this on the trigger also holds the right button while it fires and the hero is dual wielding, " +
            "so both guns fire in either mode; it lets go the frame the dual wield ends (outside it the right button " +
            "opens the sight) and on every release path. A right button the player holds is left alone / handed over. " +
            "Only acts while the trigger fires (AutoFire is off by default); 自动战斗 treats it as on. Logged " +
            "AUTOFIRE_DUAL press|release|skip, DUAL_WIELD on|off.");
        AutoCombat = cfg.Bind("Auto", "Enabled", false,
            "v0.35.0: 自动战斗 - the player only steers the view and moves; the mod picks the target and fires. While it is " +
            "on (under General/Enabled) the trigger is armed without its bind, and 360 deg selection, 静默自瞄 + 子弹追踪 " +
            "(both at 180 deg), 联动开火, 无扩散, 无后坐力, 弹道预判, 忽略无敌/空血, 跳过钱龙分身 (v0.36.0), 屏蔽武器吸附 and both line-of-sight gates " +
            "are in force - as an OVERRIDE (Core/Eff.cs): none of their own keys is written, so turning this off puts every " +
            "one of them back to its own value. The camera pull (拉枪) still only runs while its own bind is held. A shot " +
            "is only fired at a target the shot can reach (range / cover / shield rules of the trigger). Default OFF. " +
            "Against Zhulong it prioritizes visible crystal nodes, then the vulnerable core. " +
            "Logged AUTO_COMBAT on|off, AUTOFIRE press, ZHULONG_SCAN and ZHULONG_TARGET.");
        AutoCombatKey = cfg.Bind("Auto", "ToggleKey", "F6",
            "v0.35.0: keyboard key that switches 自动战斗 on/off in game (UnityEngine.KeyCode name, captured from the " +
            "panel; mouse buttons are refused). Empty = no key, the panel switch only. Default F6.");
        RemoveDamageCaps = cfg.Bind("Combat", "RemoveDamageCaps", false,
            "Automatically remove the shared weapon and skill hit limits in solo runs and runs you host, with safe damage readouts. " +
            "Default off. Requires General/Enabled. See DAMAGE_CAPS.");
        // v0.9.0 — the four S-level features (all default OFF; see docs/evidence/feasibility.md §1/§3/§5/§6)
        RecoilOff = cfg.Bind("Aim", "NoRecoil", true,
            "v0.9.0: no recoil. A Harmony prefix on CameraCtrl.Recoil() is skipped, so the camera kick never " +
            "happens - no game state is written at all and the revert is the prefix returning true again. " +
            "v0.21.2: this ONE switch also drives the best-effort RecoilSpeed_X/Y=0 write (originals restored on " +
            "disable/death/level change); the prefix stays the reliable path. Client-side only, but it DOES " +
            "change the shot trajectory. v0.34.0: ON by default (the user's decision for the aim/trigger refactor; " +
            "an existing cfg is switched on once by the 0.34.0 migration, set it back to false to keep the kick).");
        SpreadOff = cfg.Bind("Aim", "NoSpread", true,
            "v0.9.0: no spread. Harmony postfixes on CArgBase/CServerArg.GetSpreadAccuracy force the spread to 0, " +
            "so bullets fly exactly along the crosshair. Changes the trajectory; logged as SPREAD_ZERO (with the " +
            "value we replaced) so a session can prove it fires. v0.34.0: ON by default (the user's decision for the " +
            "aim/trigger refactor; an existing cfg is switched on once by the 0.34.0 migration).");
        FovEnable = cfg.Bind("Fov", "Enabled", false,
            "v0.9.0: custom field of view. Calls CameraManager.SetMainCameraComFOV from the LATE hook (after the " +
            "game's own camera/FOV update - the same single-writer discipline as the pull). The game's own FOV " +
            "setting (SETTING_KEY_CAMERA_FOV) is NEVER written; the original FOV is restored on disable, level " +
            "change or death, and the game's own ADS/snipe zoom automatically wins. Logged as FOV_SET.");
        FovValue = cfg.Bind("Fov", "Value", 90f, "v0.9.0: the custom field of view in degrees (60-140).");
        OutlineEnable = cfg.Bind("Outline", "Enabled", false,
            "v0.9.0: enemy outline. Per-enemy NewPlayerObject.MatCom.MatCtrl.ShowOutLineEffect(colour), reverted " +
            "with RevertOutLineEffect() when an enemy leaves range/view, dies, or the feature is disabled. The game " +
            "may revert the material itself, so the sweep re-asserts at ~4 Hz and only for the current set. Only " +
            "enemy materials are ever touched. Logged as OUTLINE.");
        ColOutline = cfg.Bind("Outline", "Color", "FF3B30", "v0.9.0: outline colour (RRGGBB hex).");
        OutlineRange = cfg.Bind("Outline", "Range", 60f, "v0.9.0: outline only enemies within this distance (metres).");
        OutlineWidth = cfg.Bind("Outline", "Width", 0.03f,
            "v0.18.0/v0.20.1: the _OutlineWidth of the game's own outline pass, in MODEL UNITS (a vertex offset " +
            "along the normal, so it scales with the mesh). The game's resting values are 0.004 (BreakInvisible) " +
            "and 0.02 (OnAppearAniEnd), so anything above ~0.02 is visibly thicker. The original per-material " +
            "value is cached once and restored on revert. v0.20.1: the value actually applied is clamped to the " +
            "panel slider's own range 0.005-0.10 (Extra.OutlineWidthMin/Max), so the rendered width always equals " +
            "the number the panel shows (v0.20.0 clamped to 0.001-0.5 here while the slider stopped at 0.10). " +
            "**Shader-asset evidence (docs/evidence/outline-los-evidence.md): the AUTHORED _OutlineWidth is 0.005 / " +
            "0.015** (bundles data1414 / data3415), i.e. this slider's maximum 0.10 is 6.7x-20x the authored " +
            "value - and 0.10 is the PRIME candidate for the reported 'giant ball' at the edge of cover (the " +
            "expansion is a per-vertex normal offset, so an over-large value balloons with the mesh size). " +
            "Whether the slider RANGE gets capped below 0.10 waits for the live sweep (width 0.100 -> 0.005); " +
            "nothing was changed here yet. Evidence: docs/evidence/aim-esp-api-evidence.md 2.");
        OutlineVisibleOnly = cfg.Bind("Outline", "VisibleOnly", true,
            "v0.9.0: outline only enemies that are actually on screen (inside the camera frustum).");
        OutlineThroughWalls = cfg.Bind("Outline", "ThroughWalls", false,
            "v0.19.0/v0.20.1: 隔墙可见 - the game's OWN see-through outline, so the contour is drawn through " +
            "geometry like an X-ray. It is a SEPARATE shader pass (\"HideOutLine\", keyword ENABLE_HIDE_OUTLINE, " +
            "its own _HideOutlineColor and its own stencil state), switched on per enemy together with the normal " +
            "outline by the game's own plain 透视 route: OCMat.ShowTransParentOutLineByDis(colour,false) and " +
            "nothing else (v0.20.1 removed the extra MaterialCtrl.SetTransparentOutlineSpecialProperty(true) of " +
            "v0.19.0/v0.20.0: that call belongs to the kill-effect route and it rewrote the NORMAL outline pass's " +
            "stencil state, which made the contour thicker and stopped the hidden pass from drawing at all). " +
            "v0.21.1: this is the ONLY route - the 隔墙强度 (Outline/XrayInfluence) and 隔墙路线 " +
            "(Outline/XrayStencil) knobs are gone, so the through-wall contour uses the same colour, width and " +
            "visibility as the unobstructed one, with no separate wall-strength scaling (MaterialCtrl." +
            "OutLineInfluence is left at the game's own value and never written by us). Reverted with OCMat." +
            "HideTransParentOutLineByDis whenever the normal outline is reverted. The revert is SKIPPED while " +
            "OCMat.IsPerspective is set (the game owns the effect then - e.g. the 死亡视角/OCSign perspective - " +
            "and we must not steal it). Evidence: docs/evidence/outline-los-evidence.md 1 + its v0.20.1 Correction. " +
            "Default OFF.");
        // v0.19.0 — 拾取: widen the game's own auto-pick magnet radius. The knob is
        // OCDrop.OCDropBase.AutoPickRange (public float, offset 0x80, api-27663057:2413); DropManager.
        // AutoPickUpUpdate reads it EVERY FRAME, so a write on a live drop takes effect on the next frame, and
        // the value is per drop (the game sets it once at spawn: 10 m big / 5 m small / a per-row value).
        PickupEnabled = cfg.Bind("Pickup", "Enabled", false,
            "Drops eligible for the game's magnet use the configured radius. The original radius is restored on " +
            "disable, level change or death. Off by default. Logged PICKUP / PICKUP_REVERT / PICKUP_PATCH.");
        PickupRange = cfg.Bind("Pickup", "Range", 0f,
            "v0.19.0: 拾取距离 (metres, 0-50). 0 = keep the game's own value for every drop (no read, no write, no " +
            "map) - that is the honest default, because the game's own radius is PER ITEM (10 m for big drops, 5 m " +
            "for small ones, a per-row value otherwise). Any value above 0 is written to every auto-pickable drop " +
            "the game iterates, and the original value is restored on disable / level change / death.");
        // v0.23.1 — 杂项: skip the BOSS transformation cutscene with the game's own skip message.
        MiscAutoSkipBossCG = cfg.Bind("Misc", "AutoSkipBossCG", false,
            "v0.23.1 / v0.36.5: 跳过BOSS过场 (local) - for a cutscene the game offers to skip (on this build only " +
            "BOSS intro / phase cutscenes: TeamWarData.GetCurSkipCGBehaviorID() > 0 and GetCurSkipCGActonID() > 0, " +
            "behaviors 21/25/27/59/64/72/80/83/98/99/100): a phase cutscene (the boss HP panel already up) ends at " +
            "once, an intro cutscene on the first frame the boss HP panel is up (at most 3 s). It sets the " +
            "cutscene's own end timer (CartoonAction<id>00.m_nextCallTime) to due-now, so the game runs its normal " +
            "cutscene end on this client only. It does NOT press the skip key and sends no skip vote (no " +
            "C2GSSkipCG); teammates' cutscenes are untouched. The boss still starts on the game's own schedule. " +
            "Story cutscenes are never touched. Needs General/Enabled; polled at 10 Hz while in a level and alive, " +
            "every frame while a skippable cutscene is up. Off by default. Logged BOSS_CG_API / BOSS_CG start / " +
            "BOSS_CG_LOCAL ended-early trigger=phase|bosshp|timeout / BOSS_CG_SKIP ended by=mod|vote|game|not-ended|" +
            "skip reason= / BOSS_CG_AFTER / BOSS_CG_SKIP_ERR.");
        // v0.10.0 — enemy skeleton (feasibility §2): managed only, bones -> screen lines on the ESP draw list.
        SkeletonEnable = cfg.Bind("Skeleton", "Enabled", false,
            "v0.10.0: draw the enemy skeleton as lines. Reads each enemy's SkinnedMeshRenderer.bones, projects " +
            "them with Camera.WorldToScreenPoint and draws parent->child segments on the ESP draw list. Drawing " +
            "only - no game state is touched, so disabling simply stops drawing. Logged as SKELETON.");
        ColSkeleton = cfg.Bind("Skeleton", "Color", "00E5FF", "v0.10.0: skeleton colour (RRGGBB hex).");
        SkeletonRange = cfg.Bind("Skeleton", "Range", 60f, "v0.10.0: only draw skeletons within this distance (metres).");
        SkeletonVisibleOnly = cfg.Bind("Skeleton", "VisibleOnly", true,
            "v0.10.0: only draw skeletons for enemies that are on screen (inside the camera frustum).");
        SkeletonMaxEnemies = cfg.Bind("Skeleton", "MaxEnemies", 8,
            "v0.10.0: hard cap on skeletons drawn per frame (perf).");
        SkeletonMajorOnly = cfg.Bind("Skeleton", "OnlyMajorBones", true,
            "v0.10.0: skip deep chain levels (fingers/tail tips) to cut cost - the bone depth is precomputed on " +
            "cache rebuild, so the per-frame path stays allocation-free.");
        // v0.11.0 — third person (feasibility §4): the game's own TPS switch, never our own rig.
        TpsEnable = cfg.Bind("ThirdPerson", "Enabled", false,
            "v0.11.0: third person. Calls HeroCameraManager.ChangeToTpsMode(mode, 0f) to enter and " +
            "ChangeToFpsMode(null) (fallback ClearTpsCamera()) to leave, so the GAME keeps owning the camera - " +
            "we never build a rig. Reverted on disable / level change / death. While TPS is active the aim pull " +
            "writes nothing (AIM_SKIP reason=tps) unless AimFollow is on. Logged as TPS on|off.");
        TpsMode = cfg.Bind("ThirdPerson", "Mode", "FREE",
            "v0.11.0: which TpsMode to request (api-27663057:4981): FREE = 0 (generic third-person boom, the " +
            "default), FIXED = 1, LION_FREE = 2, WIN_GOD = 3 (the last three are skill presets).");
        TpsAimFollow = cfg.Bind("ThirdPerson", "AimFollow", false,
            "v0.11.0: allow the aim pull in third person. It needs the WEAPON's fire origin (muzzle / " +
            "OCPreBullet) instead of the camera to avoid the parallax error; that origin is only reachable " +
            "through CArgBase.CrtArgMuzzleTransform(skill) with a CSkillBase we cannot obtain, so while this is " +
            "on the pull logs AIM_TPS unsupported reason=no-origin and still writes nothing (never a wrong pull).");
        TpsAimInTps = cfg.Bind("ThirdPerson", "AimInTps", false,
            "v0.24.0: 第三人称中自瞄 - while ThirdPerson/Enabled is active, the aim pull, 静默自瞄 and the auto " +
            "trigger keep working instead of returning on the TPS interlock (AIM_SKIP reason=tps). The projection " +
            "camera becomes CameraManager.TpsCameraCom when it is available, otherwise the main camera is kept - " +
            "no second camera writer is added. Requires ThirdPerson/Enabled; Default OFF.");
        // v0.24.0/v0.28.0 — 连跳: Always mode presses a SYNTHETIC Space; Hold/Toggle call the game's own jump entry
        // HeroMoveMotor.OnJump(true) (sets the one-shot inputJump flag, see BhopFeature.cs header). No
        // air-acceleration/strafe write. Every key state has a release path.
        BhopEnabled = cfg.Bind("Bhop", "Enabled", false,
            "连跳. Requests one jump per confirmed landing while the game is focused and the hero can move. " +
            "Default off. Logged BHOP / BHOP_JUMP / BHOP_SKIP / BHOP_ERR.");
        BhopBind = cfg.Bind("Bhop", "Bind", "Space",
            "v0.24.0: 连跳启用键 - read ONLY in Hold/Toggle mode (Always ignores it). Any UnityEngine.KeyCode name " +
            "or a Mouse0..Mouse6 token; capture it from the panel instead of typing. While OUR synthetic Space is " +
            "down the bind is NOT re-sampled - otherwise the synthesised key would latch itself (self-feedback). " +
            "Default Space.");
        BhopMode = cfg.Bind("Bhop", "Mode", "Always",
            "v0.24.0: 连跳模式 (始终/按住/切换) - Always (default) = bhop as soon as Bhop/Enabled is on and NO bind " +
            "is read at all (this is also what keeps the synthesised Space out of the bind); Hold = bhop only " +
            "while Bhop/Bind is held; Toggle = each press of the bind latches/unlatches. Default Always.");
        BhopMaxJumpsPerSec = cfg.Bind("Bhop", "MaxJumpsPerSec", 6,
            "v0.24.0: 每秒最大跳跃次数 (1-20, clamped). Two synthetic jumps are at least 1000/this many ms apart; a " +
            "jump that comes due sooner is skipped (BHOP_SKIP reason=rate, at most 1 line/s). This is the " +
            "fail-safe that keeps a stuck landing detector from spamming Space. Default 6.");

        // v0.37.0 — 移速调节: postfix on HeroMoveMotor.GetDesiredHorizontalVelocity; only the returned value changes.
        MoveEnabled = cfg.Bind("Move", "Enabled", false,
            "v0.37.0: 移速调节 - scale the hero's movement speed. A postfix on HeroMoveState.HeroMoveMotor." +
            "GetDesiredHorizontalVelocity (RVA 0x1536520, the one place the motor turns its speed fields into the " +
            "velocity it moves towards) multiplies the RETURNED velocity by Move/Multiplier and then clamps it to " +
            "Move/MaxSpeed. No game field is written, so switching it off gives the game's own speed back on the next " +
            "frame. Only the local hero's motor (CharacterMotionManager.HMMJS) is touched, and skill-forced moves " +
            "(ForceMove) are left alone. Going faster than the game's own speed may be noticed by the server - " +
            "single-player only. Default OFF. Logged MOVE_SPEED_PATCH / MOVE_SPEED.");
        MoveMultiplier = cfg.Bind("Move", "Multiplier", 1f,
            "v0.37.0: 移速倍率 (0.2-3.0, clamped). 1 = the game's own speed, 0.5 = half, 2 = double. Applied before " +
            "Move/MaxSpeed. Default 1.");
        MoveMaxSpeed = cfg.Bind("Move", "MaxSpeed", 0f,
            "v0.37.0: 移速上限 (metres per second, 0-30; 0 = no cap). The scaled speed is clamped to this, so a stack " +
            "of speed buffs (无限轮回) cannot push the hero past it. The heroes' base speed is 5.0-6.0 m/s " +
            "(herodata BaseAttr.MoveSpeed 500-600, divided by 100). Default 0.");

        // NOTE: no ThirdPerson/Distance key - CameraBoomConfig.TargetArmLength (api-27663057:171) is a field on a
        // config whose owning CameraBoom instance is not statically reachable, so there is no safe handle to
        // adjust the boom distance and the key was deliberately skipped (see docs/history/features.md v0.11.0).
        EspEnable = cfg.Bind("ESP", "Enabled", false, "F3: draw the ESP overlay.");
        EspMaxDistance = cfg.Bind("ESP", "MaxDistance", 200f, "F3: skip entities farther than this (metres).");
        // v0.17.0: the four overlay knobs are split into an ENEMY set and an ITEM set (they used to be the
        // single ESP/Boxes|Labels|Lines|ShowDistance group); the v0.17.0 migration below copies the old values
        // into all eight new keys.
        EspEnemyBoxes = cfg.Bind("ESP.Enemy", "Boxes", true, "v0.17.0: draw 2D boxes on enemies.");
        EspEnemyLabels = cfg.Bind("ESP.Enemy", "Labels", true, "v0.17.0: draw name/category labels on enemies.");
        EspEnemyLines = cfg.Bind("ESP.Enemy", "Lines", false, "v0.17.0: draw a line from the screen centre to each enemy.");
        EspEnemyDistance = cfg.Bind("ESP.Enemy", "ShowDistance", true, "v0.17.0: append the distance to enemy labels.");
        EspItemBoxes = cfg.Bind("ESP.Item", "Boxes", true, "v0.17.0: draw 2D boxes on items (chests/drops/portals/npcs/...).");
        EspItemLabels = cfg.Bind("ESP.Item", "Labels", true, "v0.17.0: draw name/category labels on items.");
        EspItemLines = cfg.Bind("ESP.Item", "Lines", false, "v0.17.0: draw a line from the screen centre to each item.");
        EspItemDistance = cfg.Bind("ESP.Item", "ShowDistance", true, "v0.17.0: append the distance to item labels.");
        EspMaxDraw = cfg.Bind("ESP", "MaxDrawPerFrame", 300, "F3: hard cap on entities drawn per frame (perf).");
        EspEnemies = cfg.Bind("ESP.Categories", "Enemies", true, "F3: draw enemies (EspCategory.Enemy).");
        EspChests = cfg.Bind("ESP.Categories", "Chests", true, "F3: draw chests (EspCategory.Chest).");
        EspFilterOpenedChests = cfg.Bind("ESP", "FilterOpenedChests", false,
            "v0.18.0: 过滤开过的宝箱 - do not draw a Chest-classified entity whose NPC interact status is DONE " +
            "(already opened). A chest SURVIVES its own opening (ShowOpEffect only swaps the effect GameObjects), " +
            "so it kept its chest FightType and was drawn forever. Read route + evidence: " +
            "docs/evidence/aim-esp-api-evidence.md 1. Default OFF; a read failure keeps drawing (fail-open).");
        EspDrops = cfg.Bind("ESP.Categories", "Drops", true,
            "F3: 掉落（总开关） - draw ground drops (EspCategory.Drop). v0.23.0: this is the MASTER of the 12 " +
            "ESP.DropGroups/* sub-toggles - off suppresses every drop group, including Unknown.");
        // v0.23.0 — 掉落分类: one sub-toggle per drop group (docs/evidence/drop-categories-evidence.md 3.3). All default
        // TRUE so an upgraded install draws exactly what v0.22.0 drew; the master above stays the kill switch.
        // The classification itself is pure data (EspTables.DropKindOf(fightType, shape)); no migration needed -
        // BepInEx binds the missing keys with these defaults.
        DropWeapons = cfg.Bind("ESP.DropGroups", "Weapons", true,
            "v0.23.0: 武器 - EQUIP / AXE / MAGIC_WAND / WANDCOMP.");
        DropAmmo = cfg.Bind("ESP.DropGroups", "Ammo", true,
            "v0.23.0: 弹药 - DROP_BULLET with any shape except 4508, plus ENCHANTING_BULLET.");
        DropThrowables = cfg.Bind("ESP.DropGroups", "Throwables", true,
            "v0.23.0: 手雷/投掷 - DROP_BULLET (or TRIGGER) with shape 4508 (the 手雷掉落物 model).");
        DropConsumables = cfg.Bind("ESP.DropGroups", "Consumables", true,
            "v0.23.0: 药品/食物 - DRUG + TRIGGER.");
        DropCurrency = cfg.Bind("ESP.DropGroups", "Currency", true,
            "v0.23.0: 金币/精魄 - CASH + GSCASH.");
        DropRelics = cfg.Bind("ESP.DropGroups", "Relics", true,
            "v0.23.0: 秘卷/遗物 - RELIC + RELIC_CURSE / RELIC_BLANK / RELIC_MYSTERY.");
        DropKeys = cfg.Bind("ESP.DropGroups", "Keys", true,
            "v0.23.0: 钥匙/任务 - KEY + KEYITEM.");
        DropMaterials = cfg.Bind("ESP.DropGroups", "Materials", true,
            "v0.23.0: 图纸/材料 - GRAPHPAPER / MAGIC_POWER / INKBEAD / DEVICECOMP / PETEGG / DOG_MEDAL.");
        DropSeason = cfg.Bind("ESP.DropGroups", "Season", true,
            "v0.23.0: 赛季物品 - S6 dice / S7 module+crystal / S8 third item+gem / S9 talisman+seal.");
        DropRevive = cfg.Bind("ESP.DropGroups", "Revive", true,
            "v0.23.0: 复活 - RELIFE (the 狭路相逢 revive bun).");
        DropSpecial = cfg.Bind("ESP.DropGroups", "Special", true,
            "v0.23.0: 宝藏/特殊 - TREASURE_DEAD / DEMON / RAREITEM / FAKEE*.");
        DropUnknown = cfg.Bind("ESP.DropGroups", "Unknown", true,
            "v0.23.0: 未知掉落 - SUMMONSOUL plus any future NWARRIOR_DROP_* member (family fallback).");
        EspPortals = cfg.Bind("ESP.Categories", "Portals", true, "F3: draw portals/doors (EspCategory.Portal).");
        EspOther = cfg.Bind("ESP.Categories", "Other", false, "F3: draw everything else EspTables classifies (EspCategory.Other).");
        ColEnemy = cfg.Bind("ESP.Colors", "Enemy", "FF3B30", "RRGGBB hex.");
        ColChest = cfg.Bind("ESP.Colors", "Chest", "FFD700", "RRGGBB hex.");
        ColDrop = cfg.Bind("ESP.Colors", "Drop", "FFFFFF", "RRGGBB hex.");
        ColPortal = cfg.Bind("ESP.Colors", "Portal", "FF00FF", "RRGGBB hex.");
        ColOther = cfg.Bind("ESP.Colors", "Other", "808080", "RRGGBB hex.");
        // v0.13.0/0.13.3 - 金库 (vault): the door the player must shoot open. The SHAPE is the discriminator
        // (the FightType of a static obstacle is meaningless). v0.18.0: the accepted set is the DOOR set
        // {4406, 4419, 4427, 4430} (Settings.VaultShapeEnabled) - shape 1001 was the local hero's own object and
        // 4107 the ground jars, so both were dropped (docs/evidence/vault-shapes-evidence.md 2.1); there are still no
        // per-shape toggles, only this one category switch plus the ESP_TYPES shape census (the
        // Debug/VaultProbe discovery probe was removed in v0.33.0; ESP_TYPES vaultShapes=[...] still reports new shapes).
        EspVault = cfg.Bind("ESP.Categories", "Vault", true, "v0.13.0: draw the 金库 (vault) category.");
        EspNpcs = cfg.Bind("ESP.Categories", "Npcs", true,
            "v0.22.0/v0.23.0: draw NPC entities (EspCategory.Npc). v0.23.0: EVERY interactive NPC - 行脚商 / " +
            "工匠 / 灵佑使 / 训练大师 / 星光使 / 奇货商 / 妖灵商人 / 令牌商人 / 鸿运商人 / 符石商人 / 魂坠商人 / " +
            "神兵宝库 / 秘卷商店 / 抽奖商人 / 刷新NPC / 刷新事件 / 房间挑战 / S8任务NPC / S9赛季商人. The label " +
            "comes from EspTables.NpcName (Chinese); an NPC that reported InteractStatus==2 (DONE) is hidden for " +
            "the rest of the level (ESP_NPC_DONE).");
        ColNpc = cfg.Bind("ESP.Colors", "Npc", "FF69B4", "v0.22.0: NPC colour (RRGGBB hex, default hot pink).");
        ColVault = cfg.Bind("ESP.Colors", "Vault", "FFA500", "v0.13.0: vault colour (RRGGBB hex, default orange - unused by the other categories).");
        // v0.24.0 — the three read-only recon probes. Each has its OWN line budget, so an enabled probe can never
        // starve the others (the v0.14.3 FIRE_PROBE lesson) and none of them writes anything.
        BhopProbe = cfg.Bind("Debug", "BhopProbe", false,
            "v0.24.0: 连跳探针 (LOG ONLY, default OFF). Logs 'BHOP_PROBE grounded=.. vy=.. canControl=.. hmmjs=0/1 " +
            "jump=0/1' at most 2 lines/s and at most 200 lines per session, so a live session can prove which " +
            "landing route resolves (HeroCtrlMgr.HMMJS -> HeroMoveMotor.IsGrounded vs. the world-y fallback) and " +
            "what the hero's vertical speed was. Read-only: the probe never sends a key.");
        TpsAimProbe = cfg.Bind("Debug", "TpsAimProbe", false,
            "v0.24.0: TPS 相机探针 (LOG ONLY, default OFF). Logs 'TPS_AIM_PROBE cur=<mode> tps=<mode> " +
            "mainPos=(x,y,z) tpsPos=(x,y,z) ray=<dir>' at most 1 line/s and at most 100 lines per session, so a " +
            "live session can prove which camera the projection and the shot must use in third person " +
            "(the evidence behind ThirdPerson/AimInTps). Read-only.");
        Aim360Probe = cfg.Bind("Debug", "Aim360Probe", false,
            "v0.24.0: 全向选目标探针 (LOG ONLY, default OFF). Logs 'AIM360 select=1 cands=<n> best=<id> " +
            "ang=<deg>' at most 1 line/s and at most 100 lines per session, so a live session can prove the 360 " +
            "deg candidate set that Aim/SelectAll produces. Read-only.");

        ParseKeys();
        MenuKey.SettingChanged += (_, __) => ParseKeys();
        MenuKeyFallback.SettingChanged += (_, __) => ParseKeys();

        // Migrations. Read the file as it was BEFORE any Bind (BepInEx writes newly bound keys
        // immediately, so a post-bind check could never see the old schema).
        // Every rule is gated on the version it was introduced for: a plain "schema changed" check would
        // re-apply each rule on every future bump and silently reset a choice the user made afterwards
        // (observed live: the v0.4.3 F1 rule undid an explicit AimAssist.Enabled=true during v0.4.8).
        var prevVer = ReadVersion(preBind);
        if (preBind != null && prevVer != ConfigSchema)
        {
            var acts = new List<string>();
            bool pre060 = CmpVer(prevVer, "0.6.0") < 0;

            // v0.6.0: the old F1 (AimAssist.*) and F2 (ForceAim.*) sections were merged into one "Aim"
            // section. The old values are read straight out of the pre-bind file text and mapped once:
            // the soft-magnet set becomes the Soft profile, the forced-aim set the Hard profile.
            if (pre060)
            {
                AimEnable.Value = OldBool(preBind, "AimAssist", "Enabled", true) || OldBool(preBind, "ForceAim", "Enabled", true);
                AimStrength.Value = (int)OldNum(preBind, "AimAssist", "Strength", 50);
                AimMaxDegPerSec.Value = OldNum(preBind, "AimAssist", "MaxDegPerSec", 40);
                AimConeDegrees.Value = OldNum(preBind, "AimAssist", "ConeDegrees", 20);
                AimHardMaxDegPerSec.Value = OldNum(preBind, "ForceAim", "MaxDegPerSec", 180);
                AimHardConeDegrees.Value = OldNum(preBind, "ForceAim", "ConeDegrees", 45);
                AimMaxRange.Value = OldNum(preBind, "AimAssist", "MaxRange", OldNum(preBind, "ForceAim", "MaxRange", 60));
                AimRequireVisible.Value = OldBool(preBind, "AimAssist", "RequireVisibleRay", false);
                AimBind.Value = OldStr(preBind, "ForceAim", "Bind", OldStr(preBind, "AimAssist", "Bind", "Alt"));
                acts.Add($"Aim section merged from the old F1/F2 values (AimAssist.* -> Soft profile " +
                         $"{AimMaxDegPerSec.Value:F0}deg/s/{AimConeDegrees.Value:F0}deg, ForceAim.* -> Hard profile " +
                         $"{AimHardMaxDegPerSec.Value:F0}deg/s/{AimHardConeDegrees.Value:F0}deg, bind={AimBind.Value}); " +
                         "the old keys are ignored from now on");
            }

            // v0.7.4: AutoFire/RequireVisibleRay became a real, default-ON gate (the ray now runs even when
            // Aim/RequireVisibleRay is off, and blocks are logged as AUTOFIRE_BLOCKED). Existing files carry
            // the old "false" default, which BepInEx never overwrites - flip it once so the new default
            // actually applies. A deliberate later "false" is respected (the rule is version-gated).
            if (CmpVer(prevVer, "0.7.4") < 0 && !OldBool(preBind, "AutoFire", "RequireVisibleRay", false))
            {
                AutoFireRequireVisible.Value = true;
                acts.Add("AutoFire/RequireVisibleRay -> true (v0.7.4 made the line-of-sight gate real; set it " +
                         "back to false in the cfg to shoot through cover)");
            }

            // v0.7.5: item A (lead + slew + velocity-adaptive dead zone) is REVERTED - it made the camera
            // circle an adjacent enemy and miss while jumping. The keys stay (opt-in), but a file written by
            // v0.7.4 carries the aggressive values, so reset them once to the v0.7.3 behaviour.
            if (CmpVer(prevVer, "0.7.5") < 0)
            {
                float oldLead = OldNum(preBind, "Aim", "LeadMs", 0);
                float oldSlew = OldNum(preBind, "Aim", "SlewDegPerSec", 0);
                float oldDz = OldNum(preBind, "Aim", "DzVelGain", 0);
                if (oldLead > 0f || oldSlew > 0f || oldDz > 0f)
                {
                    AimLeadMs.Value = 0f;
                    AimSlewDegPerSec.Value = 0f;
                    AimDzVelGain.Value = 0f;
                    acts.Add($"v0.7.4 motion helpers reverted to the v0.7.3 pull (LeadMs {oldLead:F0}->0, " +
                             $"SlewDegPerSec {oldSlew:F0}->0, DzVelGain {oldDz:F2}->0); raise them again only if " +
                             "you want the opt-in smoothing");
                }
            }

            // v0.17.0/v0.18.0: the 金库 (vault) accepts only the door shape SET (Settings.VaultShapeEnabled) -
            // the old ESP.Vault/Shape* keys have no reader any more, so there is nothing to migrate and they are
            // simply ignored (the vault category itself is still ESP.Categories/Vault).

            // v0.17.0 (A): Aim/RequireVisibleRay became a default-ON gate (it was OFF). Existing files carry
            // the old "false" default, which BepInEx never overwrites - flip it once so the new default
            // actually applies. A deliberate later "false" is respected (the rule is version-gated).
            if (CmpVer(prevVer, "0.17.0") < 0 && !OldBool(preBind, "Aim", "RequireVisibleRay", false))
            {
                AimRequireVisible.Value = true;
                acts.Add("Aim/RequireVisibleRay -> true (v0.17.0 made the line-of-sight gate the default; set it " +
                         "back to false in the cfg to pull through cover)");
            }

            // v0.17.0 (B): the four ESP overlay knobs (ESP/Boxes|Labels|Lines|ShowDistance) were split into an
            // ENEMY set (ESP.Enemy/*) and an ITEM set (ESP.Item/*). BepInEx has just written the eight new
            // defaults, so copy the file's old values into all eight new keys once.
            if (CmpVer(prevVer, "0.17.0") < 0)
            {
                bool oBoxes = OldBool(preBind, "ESP", "Boxes", true);
                bool oLabels = OldBool(preBind, "ESP", "Labels", true);
                bool oLines = OldBool(preBind, "ESP", "Lines", false);
                bool oDist = OldBool(preBind, "ESP", "ShowDistance", true);
                EspEnemyBoxes.Value = oBoxes; EspEnemyLabels.Value = oLabels;
                EspEnemyLines.Value = oLines; EspEnemyDistance.Value = oDist;
                EspItemBoxes.Value = oBoxes; EspItemLabels.Value = oLabels;
                EspItemLines.Value = oLines; EspItemDistance.Value = oDist;
                acts.Add($"ESP overlay split into ESP.Enemy/* and ESP.Item/* (Boxes={oBoxes} Labels={oLabels} " +
                         $"Lines={oLines} ShowDistance={oDist} copied into all eight new keys)");
            }

            // v0.35.0: the weak point is now the centre of the game's own weak-spot collider (it used to be any "head"
            // bone), so an old upward fine adjustment only pushes the point off that collider: reset it to 0 once.
            if (CmpVer(prevVer, "0.35.0") < 0 && Math.Abs(AimWeakOffsetY.Value) > 1e-4f)
            {
                float was = AimWeakOffsetY.Value;
                AimWeakOffsetY.Value = 0f;
                acts.Add($"Aim/WeakOffsetY {was:F2} -> 0 (v0.35.0 aims at the weak-spot collider's own centre)");
            }
            if (CmpVer(prevVer, "0.35.0") < 0 && (OldValue(preBind, "AutoFire", "MaxHoldMs") != null ||
                                                   OldValue(preBind, "AutoFire", "RageMaxHoldMs") != null))
                acts.Add("AutoFire/MaxHoldMs + AutoFire/RageMaxHoldMs (removed in v0.35.0) are ignored from now on");

            // v0.34.1: Aim/SilentOnly (仅静默) was removed - with v0.34.0 the selection no longer needs the pull, so
            // "select without moving the camera" is exactly 拉枪开关 (Aim/Enabled) off. Map an old true onto it once.
            if (CmpVer(prevVer, "0.34.1") < 0 && OldBool(preBind, "Aim", "SilentOnly", false))
            {
                AimEnable.Value = false;
                acts.Add("Aim/SilentOnly (removed) was true -> Aim/Enabled (拉枪开关) = false (same behaviour: targets, " +
                         "trigger, silent aim and tracking keep working, the camera is never pulled)");
            }

            // v0.34.0 (aim/trigger refactor, the user's decision of 2026-10-25): 无后坐力 + 无扩散 are ON by default.
            // An existing file carries the old "false", which BepInEx never overwrites - switch both on ONCE; a
            // deliberate later "false" is respected (the rule is version-gated). 子弹追踪's 180 deg/s turn limit was
            // the default of a hook that never ran on our bullets (evidence §4): an unchanged 180 becomes 0 = no limit.
            if (CmpVer(prevVer, "0.34.0") < 0)
            {
                var flips = new List<string>();
                if (!RecoilOff.Value) { RecoilOff.Value = true; flips.Add("Aim/NoRecoil -> true"); }
                if (!SpreadOff.Value) { SpreadOff.Value = true; flips.Add("Aim/NoSpread -> true"); }
                if (Math.Abs(OldNum(preBind, "Aim", "TrackTurnDegPerSec", 0f) - 180f) < 0.01f)
                {
                    TrackTurnDegPerSec.Value = 0f;
                    flips.Add("Aim/TrackTurnDegPerSec 180 -> 0 (no limit)");
                }
                acts.Add("v0.34.0 defaults: " + (flips.Count > 0 ? string.Join(", ", flips) : "already set") +
                         " (switch them back in the panel or the cfg to keep the old behaviour)");
            }

            ConfigVersion.Value = ConfigSchema;
            Plugin.Heartbeat("CONFIG_MIGRATE",
                $"{prevVer ?? "(none)"} -> {ConfigSchema}: " + (acts.Count > 0 ? string.Join("; ", acts) : "no value changes"));
        }
    }

    /// <summary>Reads a value out of the config text as it was before this build bound its keys.</summary>
    private static string OldValue(string text, string section, string key)
    {
        if (text == null) return null;
        bool inSection = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                inSection = string.Equals(line.Substring(1, line.Length - 2), section, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSection || line.Length == 0 || line[0] == '#') continue;
            int i = line.IndexOf('=');
            if (i <= 0) continue;
            if (string.Equals(line.Substring(0, i).Trim(), key, StringComparison.OrdinalIgnoreCase))
                return line.Substring(i + 1).Trim();
        }
        return null;
    }

    private static float OldNum(string text, string sec, string key, float dflt)
        => float.TryParse(OldValue(text, sec, key), System.Globalization.NumberStyles.Float,
                          System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : dflt;

    private static bool OldBool(string text, string sec, string key, bool dflt)
        => bool.TryParse(OldValue(text, sec, key), out var v) ? v : dflt;

    private static string OldStr(string text, string sec, string key, string dflt)
        => OldValue(text, sec, key) ?? dflt;

    /// <summary>Numeric version compare ("0.4.10" &gt; "0.4.8"), used to gate each migration rule.</summary>
    private static int CmpVer(string a, string b)
    {
        var pa = (a ?? "").Split('.');
        var pb = (b ?? "").Split('.');
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            int x = i < pa.Length && int.TryParse(pa[i], out var xi) ? xi : 0;
            int y = i < pb.Length && int.TryParse(pb[i], out var yi) ? yi : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    /// <summary>Schema version this build writes; a differing (or missing) value triggers the migrations above.</summary>
    private const string ConfigSchema = "0.35.0";

    private static string ReadVersion(string text)
    {
        if (text == null) return null;
        foreach (var raw in text.Split('\n'))
        {
            var t = raw.Trim();
            if (t.StartsWith("ConfigVersion", StringComparison.Ordinal))
            {
                int i = t.IndexOf('=');
                if (i >= 0) return t.Substring(i + 1).Trim();
            }
        }
        return null;
    }

    private static string ReadConfigText(ConfigFile cfg)
    {
        try
        {
            return System.IO.File.Exists(cfg.ConfigFilePath)
                ? System.IO.File.ReadAllText(cfg.ConfigFilePath)
                : null;   // fresh install -> new defaults apply, nothing to migrate
        }
        catch { return null; }
    }

    public static void ParseKeys()
    {
        MenuKeyCode = Parse("MenuKey", MenuKey.Value, MenuKeyCode);
        MenuFallbackCode = Parse("MenuKeyFallback", MenuKeyFallback.Value, MenuFallbackCode);
    }

    /// <summary>
    /// v0.18.0: is this shape a 金库 (vault) DOOR? The accepted set is the door set
    /// {4406, 4419, 4427, 4430}:
    ///   4406 — live-confirmed first-layer door (VAULT_PROBE, docs/evidence/vault-shapes-evidence.md 2.1);
    ///   4419 / 4427 / 4430 — the 秘境 door ids of the two 2023 reference mods (whose PORTAL ids still match
    ///                        today's live data), the best available prior for the other acts [OPEN] and
    ///                        low-risk: a wrong id can only mislabel a prop and the user can untick 金库.
    /// Shape 1001 was REMOVED — it is the local hero's own object (dist=1.7 m for 25 s), and 4107 is the ground
    /// jars, so keeping either painted a 金库 box on the hero / every jar (evidence 2.1). Every other shape
    /// returns false and falls through to the fightType classification. The gate still lives here rather than in
    /// EspTables so that file stays PURE DATA (no config dependency, standalone-compilable - its documented
    /// contract, see docs/evidence/esp-mapping.md).
    /// </summary>
    public static bool VaultShapeEnabled(int shape) =>
        shape == EspTables.SHAPE_VAULT_DOOR_4406 || shape == EspTables.SHAPE_VAULT_DOOR_4419 ||
        shape == EspTables.SHAPE_VAULT_DOOR_4427 || shape == EspTables.SHAPE_VAULT_DOOR_4430;

    /// <summary>
    /// v0.23.0: the per-group drop gate (docs/evidence/drop-categories-evidence.md 5.1). The classification is PURE
    /// DATA (EspTables.DropKindOf); this maps the resulting kind to its ESP.DropGroups/* switch. None (not a
    /// drop) answers false - the caller only asks for EspCategory.Drop entities, so that is unreachable in
    /// practice and fails closed.
    /// </summary>
    public static bool DropKindEnabled(DropKind k)
    {
        switch (k)
        {
            case DropKind.Weapon: return DropWeapons.Value;
            case DropKind.Ammo: return DropAmmo.Value;
            case DropKind.Throwable: return DropThrowables.Value;
            case DropKind.Consumable: return DropConsumables.Value;
            case DropKind.Currency: return DropCurrency.Value;
            case DropKind.Relic: return DropRelics.Value;
            case DropKind.KeyQuest: return DropKeys.Value;
            case DropKind.Material: return DropMaterials.Value;
            case DropKind.Season: return DropSeason.Value;
            case DropKind.Revive: return DropRevive.Value;
            case DropKind.Special: return DropSpecial.Value;
            case DropKind.Unknown: return DropUnknown.Value;
            default: return false;
        }
    }

    private static KeyCode Parse(string which, string value, KeyCode current)
    {
        if (Enum.TryParse<KeyCode>(value, true, out var k)) return k;
        GameApi.Warn($"{which} '{value}' is not a UnityEngine.KeyCode; keeping {current}");
        return current;
    }

    // ---- live reload (T4) ------------------------------------------------------------------

    private static DateTime _cfgStamp;
    private static long _cfgLength = -1;

    /// <summary>
    /// v0.33.0: has <c>gra.assist.cfg</c> changed on disk since the last check? (write time or length). The first
    /// call only records the stamp. Our own panel writes also change the stamp; reloading after them is harmless
    /// (the diff is empty), the point is not to parse an unchanged file every second.
    /// </summary>
    public static bool FileChanged()
    {
        try
        {
            if (File == null) return false;
            var fi = new FileInfo(File.ConfigFilePath);
            if (!fi.Exists) return false;
            DateTime w = fi.LastWriteTimeUtc;
            long n = fi.Length;
            if (_cfgLength < 0) { _cfgStamp = w; _cfgLength = n; return false; }
            if (w == _cfgStamp && n == _cfgLength) return false;
            _cfgStamp = w; _cfgLength = n;
            return true;
        }
        catch { return false; }
    }

    private static string EntryName(ConfigEntryBase e) => e.Definition.Section + "." + e.Definition.Key;

    private static object EntryValue(ConfigEntryBase e)
    {
        try { return e.BoxedValue; } catch { return null; }
    }

    /// <summary>v0.33.0: EVERY bound entry, straight from the ConfigFile. The hand-maintained list this replaced had
    /// drifted (six keys were missing from the CONFIG_RELOAD diff).</summary>
    private static Dictionary<string, object> Snapshot()
    {
        var d = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var kv in File) d[EntryName(kv.Value)] = EntryValue(kv.Value);
        return d;
    }

    /// <summary>
    /// T4 (v0.4.2): re-read <c>gra.assist.cfg</c> from disk so every knob - including the menu key - can be changed
    /// without restarting the game (the recovery path from a bad setting). Returns one
    /// <c>"Section.Key: old -> new"</c> string per changed entry.
    /// </summary>
    public static List<string> Reload()
    {
        var changed = new List<string>();
        if (File == null) return changed;
        var before = Snapshot();
        File.Reload();
        ParseKeys();
        foreach (var kv in File)
        {
            var name = EntryName(kv.Value);
            if (!before.TryGetValue(name, out var old)) continue;
            var now = EntryValue(kv.Value);
            if (!Equals(old, now)) changed.Add($"{name}: {old} -> {now}");
        }
        return changed;
    }

    // v0.33.0 (perf): the colour entries are parsed once per distinct string, not once per entity per frame.
    // Keyed by the entry; the cached raw string is compared by reference first (a ConfigEntry keeps the same
    // string instance until it is set again), so the hit path is one dictionary lookup.
    private static readonly Dictionary<ConfigEntry<string>, (string Raw, Color Col)> _hexCache = new();

    public static Color Hex(ConfigEntry<string> e, Color fallback)
    {
        string raw = e.Value ?? "";
        if (_hexCache.TryGetValue(e, out var c) && (ReferenceEquals(c.Raw, raw) || c.Raw == raw)) return c.Col;
        var col = ParseHex(e, raw, fallback);
        _hexCache[e] = (raw, col);
        return col;
    }

    private static Color ParseHex(ConfigEntry<string> e, string raw, Color fallback)
    {
        var s = raw.Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(s.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(s.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return new Color(r / 255f, g / 255f, b / 255f, 1f);
        GameApi.Warn($"{e.Definition.Section}.{e.Definition.Key}='{raw}' is not RRGGBB; using fallback");
        return fallback;
    }
}

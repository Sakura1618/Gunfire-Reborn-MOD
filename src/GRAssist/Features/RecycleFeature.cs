using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.25.0 — 一键回收 (user: 「地图上掉落的武器有的能回收成铜币（游戏内 Z 长按「回收」）。按设定键把当前地图所有可回收
/// 武器一键回收」). Contract: docs/planning/v025-contract.md §5.
///
/// ROUTE = the game's OWN client→server recycle message. It is called directly (RVA evidence below), so this
/// feature synthesises NO key at all: no Z tap, no interaction-target juggling, nothing that could be blocked by
/// the game's own interact prompt state.
///
/// EVIDENCE (build/dump/dump.cs, this build):
///   * api-27663057:5016  `public class s2cnetwar` (TypeDefIndex 16663) - the C2GS/GS2C message table. The same
///     class already carries `C2GSSkipCG` (RVA 0x6D0EA0), which this plugin calls in production (BossCgSkip.cs),
///     so a static call into it is a proven route.
///   * api-27663057:5171  `public static void C2GSRecycleDrop(int iDrop)` - RVA 0x6D0310.
///     **This is the entry point this file calls**: one int, no position, no extra state.
///   * api-27663057:5172  `public static void C2GSPickUp(int iDrop, int iPos, int pickType = 0)` - RVA 0x6D01D0.
///     Same class, same `iDrop` first parameter, i.e. the two messages address a ground drop the same way.
///   * api-27663057:5107  `GS2CRecycleDropInfo(s2cnetwar_GS2CRecycleDropInfoClass)` and
///     api-27663057:5108  `GS2CRecycleDropResult(s2cnetwar_GS2CRecycleDropResultClass)` - the server answers.
///   * api-27663057:889 `struct s2cnetwar_GS2CRecycleDropInfoClass { List<int> lstDropType; }` - the game tells the
///     client WHICH DROP TYPES are recyclable. We do not read it (it arrives as a net payload with no cached
///     static we can bind); our local filter is "weapon drop" and the server is the authority.
///   * api-27663057:892 `struct s2cnetwar_GS2CRecycleDropResultClass { int iTarget; int iResult; int iCashType;
///     int iPrice; int iHero; }` - the reply names the recycled drop (`iTarget`), the result and the cash type
///     (`RecycleCashType` enum, api-27663057:3117: NONE/GSCASH/CASH/S6_DICE_CURRENCY/DogMedal).
///   * api-27663057:5219  `public static void C2GSRecycleUnDrop(int type, int id)` - the "undrop" variant that takes
///     a TYPE + id; the plain RecycleDrop taking a single int is therefore the drop instance id, not a type.
///
/// [INFERENCE] (stated, not guessed): `iDrop` is the drop entity's <c>NewPlayerObject.ObjectID</c> - the same id
/// namespace `C2GSPickUp` uses and the id this plugin already reads off every drop (EspFeature/PickupRange).
/// We only ever send ids read straight out of <c>NewPlayerManager.PlayerDict</c>, never a constructed value.
/// [OPEN] Whether the SERVER accepts a recycle for a drop outside the player's own interact range is not
/// observable from the dump (the client message carries no position). `ok=1` in the log therefore means "the
/// send call executed without throwing", NOT "the server accepted it"; acceptance is only visible in
/// GS2CRecycleDropResult, which this build does not bind.
///
/// DELIBERATELY NOT USED (traps for the next reader):
///   * api-27663057:635 `ClassPoolManager.RecycleDrop(NewPlayerObject ob)` - RVA 0x2282E50. This returns the
///     GameObject to the OBJECT POOL; calling it on a live ground weapon would despawn it without paying out.
///   * api-27663057:3151 `RecycleWand(int wandID)` / api-27663057:3248 `RecycleWand(MagicWandUnit)` - the 魔法杖 /
///     module UI, not ground weapons.
///   * api-27663057:2045 `RecRecycle(int objID, bool success, int cashType, ...)` - the client-side RECORD of a
///     result, i.e. a consequence of the reply, not the request.
///   * The Z-long-press fallback of the contract is NOT implemented: it needs a way to make a drop the current
///     interact target, and this build exposes no such setter (no `InteractMgr`/`SetInteractObj`/`CurInteractObj`
///     anywhere in dump.cs; the only interaction surface is a per-drop `SetInteractionState(int)` visual state).
///     Since the direct route above HAS an RVA, the fallback is not needed - it stays [OPEN] rather than guessed.
///
/// Safety (contract §5): at most <see cref="MaxItems"/> drops per press, one send every <see cref="GapSeconds"/>
/// (a state machine, the main thread is never blocked), and any of master-off / feature-off / not-in-level /
/// pause / focus loss / death / level change / panel open stops the batch immediately. Every game access is
/// wrapped; a failure logs <c>RECYCLE_ERR</c> (throttled 5 s). Nothing is written while the feature is off.
///
/// v0.36.1 (user: 「按了F8（全图回收）游戏会直接闪退」; 2026-10-26 07:33 the process died with the CoreCLR fail-fast
/// "attempted to call a UnmanagedCallersOnly method from managed code" right after the first send, no stack; the
/// batch had picked 2 "weapon drops" 3 s after a level load while the ESP drew 1 — docs/evidence/recycle-crash-
/// evidence.md):
/// <list type="bullet">
/// <item>only a drop the game itself would let the player recycle now is sent: live proxy, not hidden, and its
/// <c>OCDropBase</c> (NewPlayerObject.DropOPCom 0xD8) has <c>m_IsCanOP</c> (0x48) set and neither <c>IsPickUp</c> (0x72)
/// nor <c>m_StartFly</c> (0x70) - a still-landing, already-picked or flying drop is skipped (direct field reads, no
/// game call); the rule is re-checked right before each send;</item>
/// <item>one drop at a time: the next is sent only once the previous one has left PlayerDict (the server took it) or
/// after <see cref="ConfirmSeconds"/>;</item>
/// <item>a shop / UI panel opening (Plugin.ShopOpen) stops the batch like a pause;</item>
/// <item>the send runs inside HookGuard.BeginGameCall/EndGameCall: our detours do nothing while the game handles it,
/// and the unthrottled <c>RECYCLE_SEND pre/post</c> lines name every detour the game entered during the call.</item>
/// </list>
///
/// v0.40.0 — 秘卷 (user: 「让一键回收支持秘卷回收，但需要识别秘卷属性，是否是已拥有或已拥有普通版，给个开关，避免未拥有和只有普通版的
/// 秘卷被直接回收掉」; docs/evidence/scroll-recycle-evidence.md). The game's own Z-hold on a scroll drop
/// (<c>DropRelicHeadZLogic.OnLongPress</c> → <c>RelicManager.RecycleDropRelic</c>) is a tail jump to the SAME
/// <c>C2GSRecycleDrop(ObjectID)</c> this route sends, so the send path is unchanged. With Misc/RecycleScrolls on, a
/// RELIC / RELIC_CURSE drop that passes <see cref="Recyclable"/> is also sent when <see cref="ScrollCheck"/> agrees:
/// the game's own <c>HeroCtrlMgr.CheckCanRecovery(id)</c> (what shows the panel's 按住回收) and, with
/// Misc/RecycleScrollsOwnedOnly (default on), only the 「已拥有」 state of the game's own panel tip
/// (<c>PCItemBaseTitle.SetOwnTips</c>: owned CurGrade 2, or 1 with a level-1 drop) that the game also refuses to pick
/// (<c>RelicManager.CheckRelicCanGet</c> false). Not owned / 「已拥有普通版」 (a level-2 drop over an owned grade 1) /
/// unreadable are always kept. Blank / mystery / fake scrolls have no owned state and are never sent.
///
/// v0.41.0 — 金爵 (user: 「让金爵也支持自动回收（大后期的金爵界面有的是"替换已有觉醒"，这时候允许自动回收），如果是新增或正常获取金爵
/// （不牺牲其他金爵的情况下获得金爵）则跳过回收」; docs/evidence/golden-cup-evidence.md). The panel says 替换已有觉醒 and shows its 回收
/// button exactly when <c>TalentManager.IsReplace</c>, which <c>TalentManager.AddChoose</c> sets only for an
/// EXCHANGEGOLDENCUP NPC (FightType 33554468). With Misc/RecycleGoldenCups on, such a cup on the map is sent through the game's
/// own <c>s2cnetwar_C2GSRecycleGoldenCup(ObjectID)</c> (the message the 回收 button sends); GOLDENCUP / LIMITGOLDENCUP /
/// RAREGOLDENCUP are never sent (<see cref="CupRecyclable"/>).
/// v0.41.1: a FORBID cup (the game has hidden it) or a DONE one is never sent.
/// v0.42.1 (user: 「按一键回收按键，没有自动打开完成关卡解锁的金爵箱子…我想要在任意距离，只要这个箱子是解锁了的就直接回收金爵」):
/// the level-clear cup does not exist until its box is opened (v0.41.1's "cup above a closed box" never occurs), so the
/// key now opens every unlocked 金爵 box at any distance (<see cref="OpenGoldenCupBoxes"/>, the game's F message without
/// its reach check) and the batch waits for the cups it produces (<see cref="WaitForBoxCups"/>); only replace cups go.
/// v0.43.1 (user: 「金爵宝箱还是不会自动打开」; 17:53–17:59 every 【第四幕】通关金爵宝箱 was `ft=33554436 … reason=box-type-unsupported`):
/// the level-clear box is a PASSBOX (OCPassBoxNpc), not a MAGICBOX. OCPassBoxNpc does not override OP / GetCanOp, so its F is
/// the same OCNpcBase.OP → C2GSNPCInteract(ObjectID, NpcType, SID); both types are opened now, nothing else changes.
/// v0.48.0 — 自动丢弃秘卷 (user: 「自动扔掉一些对我们不适用的秘卷」, 「把1~5全做了」; docs/evidence/farm-assist-evidence.md §3): with
/// Misc/AutoDiscardScrolls on (independent of the recycle key and of Misc/RecycleEnabled), <see cref="AutoScan"/> turns the
/// scroll drops that <see cref="ScrollAdvisor.Verdict"/> and the game's CheckCanRecovery pick into batches of this same state
/// machine and send path (2026-11-01 23:50 live: scroll sends confirmed=1, 回收增益 +1 per scroll).
/// </summary>
internal sealed class RecycleFeature
{
    private const int MaxItems = 50;             // per press (contract)
    private const float GapSeconds = 0.080f;     // >= 80 ms between two drops (contract)
    private const float ConfirmSeconds = 1.5f;   // v0.36.1: wait this long for the server to take a drop before the next
    private const int ItemLineCap = 200;         // RECYCLE item=... lines per session (contract)
    private const int ScrollLineCap = 120;       // v0.40.0: RECYCLE_SCROLL decision lines per session
    private const int CupLineCap = 60;           // v0.41.0: RECYCLE_CUP decision lines per session
    private const int FtExchangeCup = EspTables.FIGHTTYPE_NWARRIOR_NPC_EXCHANGEGOLDENCUP;   // 33554468, 替换金爵
    private const int FtMagicBox = EspTables.FIGHTTYPE_NWARRIOR_NPC_MAGICBOX;   // 33554440, OCMagicBoxNpc (OP folded with OCNpcBase.OP)
    private const int FtPassBox = EspTables.FIGHTTYPE_NWARRIOR_NPC_PASSBOX;     // 33554436, OCPassBoxNpc - the 通关金爵宝箱 (v0.43.1)
    private const int InteractForbid = 16;       // ServerDefine.InteractType.INTERACT_STATUS_FORBID (a cup is hidden in it)
    private const int StatusDone = 2;            // ServerDefine.InteractStatus.INTERACT_STATUS_DONE
    private const int StatusAllow = 32;          // ServerDefine.InteractType.INTERACT_STATUS_ALLOW (an unlocked box)
    private const float BoxWaitSeconds = 4f;     // v0.42.1: after opening 金爵 boxes, look for their cups this long
    private const float RescanSeconds = 0.25f;   // v0.42.1: cup rescan period while waiting
    private const int BoxLineCap = 40;           // v0.42.1: RECYCLE_CUP box lines per session
    // v0.42.1: fightnpc rows named 「…金爵宝箱」 (dump-25979701/assets/fightnpc_3001/3008/3020) - the fallback when the
    // game's own FightNpcData cannot be read. 1029 / 1035 「掉落普通天赋金爵的宝箱」 are left out on purpose: they only ever
    // give a normal (新增) cup, which is never recycled.
    private static readonly HashSet<int> GoldenBoxSids = new() { 1003, 1006, 1031, 1048, 1050, 1055, 6002, 6008, 6009, 6010 };
    private const ushort VkZ = 0x5A;             // only ever RELEASED here (see ForceRelease) - never pressed

    // ---- route (bound once, cached) ----------------------------------------------------------
    private static bool _routeProbed;
    private static MethodInfo _send;             // s2cnetwar.C2GSRecycleDrop(int), RVA 0x6D0310
    private static string _routeText = "?";
    private static bool _cupRouteProbed;
    private static MethodInfo _cupSend;          // v0.41.0: s2cnetwar.s2cnetwar_C2GSRecycleGoldenCup(int)

    // ---- batch state (a coroutine-style state machine, no blocking) --------------------------
    private readonly List<int> _ids = new(MaxItems);
    private readonly List<float> _dist = new(MaxItems);
    private bool _running;
    private int _idx;
    private float _nextAt;
    private int _sent, _failed, _itemLines, _scrollLines, _scrolls;
    private int _cups, _cupLines;                // v0.41.0: replace-type 金爵 in this batch / CUP decision lines this session
    private readonly HashSet<int> _cupIds = new();   // v0.41.0: the batch ids that are 金爵 (sent through CupRoute)
    // v0.42.1: the 金爵 boxes this batch opened (ObjectIDs), the cups already looked at, and the wait for the new cups
    private readonly List<int> _openedBoxes = new();
    private readonly HashSet<int> _seenCups = new();
    private float _boxUntil, _nextRescan, _boxOpenedAt;
    private bool _boxesSettled;                  // every opened box read open on the previous rescan
    private int _newCups, _boxLines;
    private static readonly Dictionary<int, string> _npcNames = new();   // fightnpc sid -> Name ("" = not found)
    private static bool _boxRouteProbed;
    private static MethodInfo _boxSend;          // v0.42.1: s2cnpc.C2GSNPCInteract(int, int, int)
    private int _epoch = int.MinValue;
    private float _startedAt;
    // v0.36.1: the drop sent last, waiting for the server to take it (0 = nothing pending)
    private int _waitId;
    private float _waitUntil;
    private int _confirmed, _unconfirmed, _skippedLate;
    private readonly Dictionary<string, int> _skipWhy = new(StringComparer.Ordinal);

    // ---- v0.48.0: 自动丢弃秘卷 ----------------------------------------------------------------------
    private const float AutoScanSeconds = 0.5f;  // scroll-drop scan period while Misc/AutoDiscardScrolls is on and idle
    private const int AutoBatchMax = 8;          // drops per auto batch
    private const int AutoPerLevelCap = 40;      // auto sends per level
    private const int AutoLineCap = 200;         // RECYCLE_AUTO decision lines per session
    private bool _auto;                          // the running batch is an auto-discard one
    private float _nextAutoScan;
    private int _autoThisLevel, _autoLines;
    private readonly Dictionary<int, float> _autoSeen = new();      // drop id -> first scan it was seen operable
    private readonly Dictionary<int, string> _autoLogged = new();   // drop id -> the verdict last logged for it

    // ---- last error throttle -----------------------------------------------------------------
    private static long _nextErr;

    // ---- public state (panel / stall snapshot) ------------------------------------------------

    /// <summary>True while a recycle batch is running.</summary>
    public bool Running { get { try { return _running; } catch { return false; } } }

    /// <summary>Drops sent in the CURRENT (or last) batch.</summary>
    public int Sent { get { try { return _sent; } catch { return 0; } } }

    /// <summary>The batch size of the current (or last) batch.</summary>
    public int Total { get { try { return _ids.Count; } catch { return 0; } } }

    // ---- lifecycle ---------------------------------------------------------------------------

    /// <summary>
    /// v0.25.0: stop the batch from OUTSIDE the tick (focus loss, pause, restore) and make sure no synthetic key
    /// is left down. This route never presses a key, but the release is kept so a future Z-based route (or a
    /// stale state from an aborted session) can never leave Z held.
    /// </summary>
    public void ForceRelease(string reason)
    {
        try
        {
            if (NativeInput.IsSyntheticKeyDown(VkZ)) NativeInput.KeyHold(VkZ, false);
            if (_running) Stop("forced:" + reason);
        }
        catch { }
    }

    public void Tick()
    {
        try
        {
            float now = Now();

            // a scene/level change must never continue a batch started in the old level
            if (Plugin.LevelEpoch != _epoch)
            {
                _epoch = Plugin.LevelEpoch;
                if (_running) Stop("level-change");
                _autoSeen.Clear(); _autoLogged.Clear(); _autoThisLevel = 0;   // v0.48.0
            }

            // v0.48.0: 自动丢弃秘卷 runs without the recycle key (and without Misc/RecycleEnabled)
            bool manual = Settings.Enabled.Value && Settings.RecycleEnabled.Value;
            bool auto = Settings.Enabled.Value && AutoOn;
            if (!manual && !auto)
            {
                if (_running) Stop("disabled");
                return;
            }

            if (_running) { Step(now); return; }

            // not running: the key press is the only work, so a disabled/idle tick is a single edge test
            if (manual && Pressed())
            {
                if (!Plugin.InLevel) { Skip("not-in-level"); return; }
                if (Time.timeScale <= 0f) { Skip("paused"); return; }
                if (!Plugin.SafeFocused()) { Skip("focus-lost"); return; }
                if (Plugin.MenuOpen) { Skip("menu-open"); return; }
                if (Plugin.ShopOpen) { Skip("shop-open"); return; }   // v0.36.1
                if (Extra.HeroDead) { Skip("hero-dead"); return; }

                Begin(now);
                return;
            }
            if (auto) AutoScan(now);
        }
        catch (Exception e) { Err(e); }
    }

    // ---- collection --------------------------------------------------------------------------

    /// <summary>The configured key, edge-triggered (contract: <see cref="Binds.DownEdge"/>).</summary>
    private static bool Pressed()
    {
        try
        {
            string key = Settings.RecycleKey.Value;
            if (string.IsNullOrEmpty(key) || key.Trim().Length == 0) return false;
            return Binds.DownEdge(key);
        }
        catch { return false; }
    }

    /// <summary>
    /// Snapshot the current map's recyclable WEAPON drops (nearest first, at most <see cref="MaxItems"/>) and log
    /// <c>RECYCLE start</c>. The enumeration is the same one the ESP uses - <c>NewPlayerManager.PlayerDict</c> -
    /// so no new entity source is introduced; the classification is the pure-data
    /// <c>EspTables.DropKindOf(fightType, shape) == DropKind.Weapon</c>.
    /// </summary>
    private void Begin(float now)
    {
        ResetBatch(now);
        var cands = new System.Text.StringBuilder();

        float radius = 0f;
        try { radius = Mathf.Max(0f, Settings.RecycleRadius.Value); } catch { }
        bool scrollsOn = false, cupsOn = false;
        try { scrollsOn = Settings.RecycleScrolls.Value; } catch { }
        try { cupsOn = Settings.RecycleGoldenCups.Value; } catch { }

        bool hasHero = TryHeroPos(out var hero);
        int found = 0, capped = 0;

        try
        {
            var dict = NewPlayerManager.PlayerDict;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    var o = kv.Value;
                    if (o == null) continue;
                    int id = 0, ft = 0, shape = 0;
                    try { id = o.ObjectID; ft = (int)o.FightType; shape = o.Shape; } catch { continue; }
                    if (id == 0) continue;
                    // 武器掉落；v0.40.0: 开了「回收秘卷」时也看秘卷掉落；v0.41.0: 开了「回收替换金爵」时也看金爵
                    bool cup = cupsOn && IsGoldenCupFt(ft);
                    bool scroll = !cup && scrollsOn && IsScrollFt(ft);
                    if (!cup && !scroll && EspTables.DropKindOf(ft, shape) != DropKind.Weapon) continue;
                    string why;
                    if (cup)
                    {
                        // v0.41.0: only the replace-type cup (its panel reads 替换已有觉醒); every other cup is skipped
                        _seenCups.Add(id);
                        bool ok = CupRecyclable(o, ft, out why, out string detail);
                        CupLine(id, detail, ok, why);
                        if (!ok)
                        {
                            _skipWhy.TryGetValue(why, out int sk);
                            _skipWhy[why] = sk + 1;
                            continue;
                        }
                    }
                    // v0.36.1: only a drop the player could recycle right now (see the class notes)
                    else if (!Recyclable(o, out why))
                    {
                        _skipWhy.TryGetValue(why, out int sk);
                        _skipWhy[why] = sk + 1;
                        continue;
                    }

                    float d = -1f;
                    if (radius > 0f)
                    {
                        if (!hasHero) continue;                                        // cannot gate without a hero
                        var tr = Anchor(o);
                        if (tr == null) continue;
                        try { d = Vector3.Distance(hero, tr.position); } catch { continue; }
                        if (d > radius) continue;
                    }

                    // v0.40.0: a scroll goes only when the game would offer 回收 and (owned-only) it shows 「已拥有」
                    if (scroll)
                    {
                        bool send = ScrollCheck(o, out why, out string detail);
                        ScrollLine(id, detail, send, why);
                        if (!send)
                        {
                            _skipWhy.TryGetValue(why, out int sk);
                            _skipWhy[why] = sk + 1;
                            continue;
                        }
                    }

                    found++;
                    if (scroll) _scrolls++;
                    if (cup) _cups++;
                    if (_ids.Count >= MaxItems) { capped++; continue; }
                    _ids.Add(id);
                    _dist.Add(d);
                    if (cup) _cupIds.Add(id);
                    if (_ids.Count <= 8) cands.Append(_ids.Count > 1 ? "," : "").Append(id).Append(':').Append(shape);
                }
            }
        }
        catch (Exception e) { Err(e); }

        // nearest first: a partial batch (an abort halfway) has then already recycled the closest drops
        try { SortByDistance(); } catch { }

        // v0.42.1: a level-clear 金爵 cup only exists once its box is open (2026-11-01 02:46-02:48: found=0 before F, the
        // replace cup appeared after it). Every unlocked 金爵 box is opened now, at any distance; the batch then looks for
        // the new cups (WaitForBoxCups) and recycles the replace ones the same way.
        if (cupsOn)
        {
            try { OpenGoldenCupBoxes(hasHero, hero); } catch (Exception e) { Err(e); }
            if (_openedBoxes.Count > 0) { _boxOpenedAt = now; _boxUntil = now + BoxWaitSeconds; _nextRescan = now + RescanSeconds; }
        }

        Plugin.Heartbeat("RECYCLE",
            $"start n={_ids.Count} found={found} scrolls={_scrolls} cups={_cups} boxes={_openedBoxes.Count} capped={capped} " +
            $"radius={radius:F0} route={_routeText} heroPos={(hasHero ? 1 : 0)} ids=[{cands}] skipped=[{SkipText()}]");

        if (_ids.Count == 0 && _openedBoxes.Count == 0) { Plugin.Heartbeat("RECYCLE", "done n=0 failed=0 reason=no-target"); return; }

        _running = true;
        _nextAt = now;                        // the first drop may go out this very frame
    }

    private void ResetBatch(float now)
    {
        _ids.Clear(); _dist.Clear();
        _sent = 0; _failed = 0; _idx = 0;
        _waitId = 0; _confirmed = 0; _unconfirmed = 0; _skippedLate = 0;
        _scrolls = 0; _cups = 0;
        _cupIds.Clear(); _openedBoxes.Clear(); _seenCups.Clear();
        _newCups = 0; _boxesSettled = false;
        _skipWhy.Clear();
        _startedAt = now;
        _auto = false;
    }

    // ---- v0.48.0: 自动丢弃秘卷 (Misc/AutoDiscardScrolls; docs/evidence/farm-assist-evidence.md §3) --------------------

    private static bool AutoOn
    {
        get { try { return Settings.AutoDiscardScrolls.Value; } catch { return false; } }
    }

    /// <summary>
    /// v0.48.0: every <see cref="AutoScanSeconds"/>, the scroll drops (RELIC / RELIC_CURSE only) that have lain operable for
    /// Misc/AutoDiscardDelay seconds and that <see cref="AutoCheck"/> picks become one batch of the same state machine the
    /// recycle key uses (one drop at a time, the next once the server took it, the same guards). Nothing is pressed.
    /// </summary>
    private void AutoScan(float now)
    {
        if (now < _nextAutoScan) return;
        _nextAutoScan = now + AutoScanSeconds;
        if (!Plugin.InLevel || Time.timeScale <= 0f || !Plugin.SafeFocused() || Plugin.MenuOpen || Plugin.ShopOpen || Extra.HeroDead) return;
        if (_autoThisLevel >= AutoPerLevelCap) return;
        float delay = 1.5f;
        try { delay = Mathf.Clamp(Settings.AutoDiscardDelay.Value, 0.5f, 10f); } catch { }

        ResetBatch(now);
        var cands = new System.Text.StringBuilder();
        try
        {
            var dict = NewPlayerManager.PlayerDict;
            if (dict == null) return;
            foreach (var kv in dict)
            {
                var o = kv.Value;
                if (o == null) continue;
                int id = 0, ft = 0;
                try { id = o.ObjectID; ft = (int)o.FightType; } catch { continue; }
                if (id == 0 || !IsScrollFt(ft)) continue;
                if (!Recyclable(o, out _)) { _autoSeen.Remove(id); continue; }
                if (!_autoSeen.TryGetValue(id, out float since)) { _autoSeen[id] = now; continue; }
                if (now - since < delay) continue;
                bool send = AutoCheck(o, out string why, out string detail);
                AutoLine(id, detail, send, why);
                if (!send) continue;
                _ids.Add(id);
                _dist.Add(-1f);
                if (_ids.Count <= 8) cands.Append(_ids.Count > 1 ? "," : "").Append(id);
                if (_ids.Count >= AutoBatchMax || _autoThisLevel + _ids.Count >= AutoPerLevelCap) break;
            }
        }
        catch (Exception e) { Err(e); }
        if (_ids.Count == 0) return;
        _scrolls = _ids.Count;
        _auto = true;
        Plugin.Heartbeat("RECYCLE", $"start mode=auto n={_ids.Count} route={_routeText} levelSent={_autoThisLevel}/{AutoPerLevelCap} ids=[{cands}]");
        _running = true;
        _nextAt = now;
    }

    /// <summary>v0.48.0: the 自动丢弃 decision for one scroll drop: <see cref="ScrollAdvisor.Verdict"/> (keep list, owned state,
    /// discard list, 不建议, 灵气连接), then the game's own CheckCanRecovery (what shows 按住回收).</summary>
    private static bool AutoCheck(NewPlayerObject o, out string why, out string detail)
    {
        why = null;
        detail = "-";
        try
        {
            var drop = o.DropOPCom;
            int sid = drop.DropFirstItemSID;
            int level = drop.ItemLevel;
            detail = $"sid={sid} name={ScrollAdvisor.Name(sid)} level={level} grade={OwnedGrade(sid)} rate={(int)ScrollAdvisor.HeroKind(sid, out _)}";
            if (!ScrollAdvisor.Verdict(sid, level, out why)) return false;
            if (!global::HeroCtrlMgr.CheckCanRecovery(o.ObjectID)) { why = "no-recovery"; return false; }
            return true;
        }
        catch { why = "unreadable"; return false; }
    }

    /// <summary>The re-check right before an auto send: the switch is still on and the drop still passes AutoCheck.</summary>
    private static bool AutoStillOk(NewPlayerObject o, out string why)
    {
        why = null;
        try
        {
            if (!AutoOn) { why = "auto-off"; return false; }
            if (!IsScrollFt((int)o.FightType)) { why = "not-scroll"; return false; }
            return AutoCheck(o, out why, out _);
        }
        catch { why = "unreadable"; return false; }
    }

    /// <summary>One RECYCLE_AUTO line per drop and verdict (a drop re-checked with the same outcome is not logged again).</summary>
    private void AutoLine(int id, string detail, bool send, string why)
    {
        string key = (send ? "send:" : "keep:") + why;
        if (_autoLogged.TryGetValue(id, out var last) && last == key) return;
        if (_autoLogged.Count > 512) _autoLogged.Clear();
        _autoLogged[id] = key;
        if (_autoLines >= AutoLineCap) return;
        _autoLines++;
        Plugin.Heartbeat("RECYCLE_AUTO", $"id={id} {detail} verdict={(send ? "send" : "keep")} reason={why ?? "ok"} lines={_autoLines}/{AutoLineCap}");
    }

    /// <summary>Nearest-first ordering; the distance list mirrors the id list (-1 when the radius gate is off).</summary>
    private void SortByDistance()
    {
        for (int i = 1; i < _ids.Count; i++)
        {
            int id = _ids[i];
            float d = _dist[i];
            int j = i - 1;
            while (j >= 0 && _dist[j] > d)
            {
                _ids[j + 1] = _ids[j];
                _dist[j + 1] = _dist[j];
                j--;
            }
            _ids[j + 1] = id;
            _dist[j + 1] = d;
        }
    }

    // ---- the state machine -------------------------------------------------------------------

    /// <summary>One step per tick: send the next drop when its 80 ms slot has come, then finish the batch.</summary>
    private void Step(float now)
    {
        // guards that must abort the batch immediately (contract §5)
        if (!Settings.Enabled.Value || (_auto ? !AutoOn : !Settings.RecycleEnabled.Value)) { Stop("disabled"); return; }
        if (!Plugin.InLevel) { Stop("not-in-level"); return; }
        if (Time.timeScale <= 0f) { Stop("paused"); return; }
        if (!Plugin.SafeFocused()) { Stop("focus-lost"); return; }
        if (Extra.HeroDead) { Stop("hero-dead"); return; }
        if (Plugin.MenuOpen) { Stop("menu-open"); return; }
        if (Plugin.ShopOpen) { Stop("shop-open"); return; }   // v0.36.1: a panel the send opened ends the batch

        // v0.36.1: one at a time - the last drop must have left PlayerDict (taken by the server) first
        if (_waitId != 0)
        {
            if (Present(_waitId, out _) && now < _waitUntil) return;
            if (Present(_waitId, out _)) _unconfirmed++; else _confirmed++;
            _waitId = 0;
            _nextAt = Math.Max(_nextAt, now + GapSeconds);
        }

        if (_idx >= _ids.Count)
        {
            if (WaitForBoxCups(now)) return;             // v0.42.1: the opened 金爵 boxes may still produce cups
            Stop("complete");
            return;
        }
        if (now < _nextAt) return;                       // the 80 ms slot has not come yet - no work this frame

        int id = _ids[_idx];
        float d = _dist[_idx];
        _idx++;
        // v0.36.1: re-check right before the send (the drop may have landed / been picked / vanished since Begin)
        string why = "gone";
        bool cup = _cupIds.Contains(id);
        if (!Present(id, out var o) ||
            (cup ? !CupStillOk(o, out why)
                 : !Recyclable(o, out why) || (_auto ? !AutoStillOk(o, out why) : !ScrollStillOk(o, out why))))
        {
            _skippedLate++;
            if (_itemLines < ItemLineCap)
            {
                _itemLines++;
                Plugin.Heartbeat("RECYCLE_SEND", $"skip id={id} reason={why}");
            }
            return;
        }
        bool ok = Send(id, _idx, _ids.Count, d);
        if (ok) { _sent++; _waitId = id; _waitUntil = now + ConfirmSeconds; if (_auto) _autoThisLevel++; }
        else _failed++;
        _nextAt = now + GapSeconds;
    }

    /// <summary>v0.36.1: the drop is still in PlayerDict (and its proxy is alive).</summary>
    private static bool Present(int id, out NewPlayerObject o)
    {
        o = null;
        try
        {
            var dict = NewPlayerManager.PlayerDict;
            if (dict == null || !dict.ContainsKey(id)) return false;
            o = dict[id];
            return o != null && GameApi.Alive(o);
        }
        catch { o = null; return false; }
    }

    /// <summary>
    /// v0.36.1: could the player recycle this drop right now? Live, not hidden, an <c>OCDropBase</c> component
    /// (NewPlayerObject.DropOPCom 0xD8, api-27663057:2385) that is operable (<c>m_IsCanOP</c> 0x48) and neither picked
    /// (<c>IsPickUp</c> 0x72) nor flying (<c>m_StartFly</c> 0x70). Direct field reads of the interop proxy, no game call.
    /// </summary>
    private static bool Recyclable(NewPlayerObject o, out string why)
    {
        why = null;
        try
        {
            if (o == null || !GameApi.Alive(o)) { why = "dead"; return false; }
            if (o.IsHide) { why = "hidden"; return false; }
            var drop = o.DropOPCom;
            if (drop == null || !GameApi.Alive(drop)) { why = "no-dropcom"; return false; }
            if (drop.IsPickUp) { why = "picked"; return false; }
            if (drop.m_StartFly) { why = "flying"; return false; }
            if (!drop.m_IsCanOP) { why = "not-operable"; return false; }
            return true;
        }
        catch { why = "unreadable"; return false; }
    }

    // ---- v0.40.0: 秘卷 ------------------------------------------------------------------------

    /// <summary>A scroll drop with an owned state: RELIC / RELIC_CURSE (blank / mystery / fake have none).</summary>
    private static bool IsScrollFt(int ft) =>
        ft == EspTables.FIGHTTYPE_NWARRIOR_DROP_RELIC || ft == EspTables.FIGHTTYPE_NWARRIOR_DROP_RELIC_CURSE;

    /// <summary>
    /// v0.40.0: may this scroll drop be recycled? The game's own CheckCanRecovery first; then, owned-only, the game's own
    /// panel tip (SetOwnTips) must read 「已拥有」 and CheckRelicCanGet must say a pickup gains nothing. Any read failure keeps
    /// the scroll. <paramref name="detail"/> = "sid= level= grade= tip=" for the RECYCLE_SCROLL line.
    /// </summary>
    private static bool ScrollCheck(NewPlayerObject o, out string why, out string detail)
    {
        why = null;
        detail = "-";
        try
        {
            var drop = o.DropOPCom;
            int sid = drop.DropFirstItemSID;
            int level = drop.ItemLevel;
            int grade = OwnedGrade(sid);
            // SetOwnTips (scroll-recycle-evidence S9): 已拥有 = grade 2, or grade 1 with a level-1 drop;
            // 已拥有普通版 = a level-2 drop over an owned grade 1; nothing = not owned
            string tip = grade < 0 ? "unreadable"
                : grade == 0 ? "unowned"
                : grade == 2 || (grade == 1 && level == 1) ? "owned"
                : grade == 1 && level == 2 ? "normal-only"
                : "other";
            detail = $"sid={sid} level={level} grade={grade} tip={tip}";
            if (sid == 0 || grade < 0) { why = "scroll-unreadable"; return false; }
            if (!global::HeroCtrlMgr.CheckCanRecovery(o.ObjectID)) { why = "scroll-no-recovery"; return false; }
            if (!Settings.RecycleScrollsOwnedOnly.Value) return true;
            if (tip != "owned") { why = "scroll-" + tip; return false; }
            if (global::Relic.RelicManager.CheckRelicCanGet(sid, level)) { why = "scroll-can-get"; return false; }
            return true;
        }
        catch { why = "scroll-unreadable"; return false; }
    }

    /// <summary>The owned grade of a scroll SID: 0 = not owned, 1 = 普通版, 2 = 强化; -1 = unreadable.
    /// The same read as the game's tip: RelicManager.m_EquipRelic[sid].CurGrade.</summary>
    internal static int OwnedGrade(int sid)
    {
        try
        {
            var equip = global::Relic.RelicManager.m_EquipRelic;
            if (equip == null) return -1;
            if (!equip.ContainsKey(sid)) return 0;
            var r = equip[sid];
            return r != null ? r.CurGrade : -1;
        }
        catch { return -1; }
    }

    /// <summary>The re-check right before a send: a scroll must still pass ScrollCheck (and the scroll switch must still
    /// be on); weapons pass through.</summary>
    private static bool ScrollStillOk(NewPlayerObject o, out string why)
    {
        why = null;
        try
        {
            if (!IsScrollFt((int)o.FightType)) return true;
            if (!Settings.RecycleScrolls.Value) { why = "scroll-off"; return false; }
            return ScrollCheck(o, out why, out _);
        }
        catch { why = "scroll-unreadable"; return false; }
    }

    /// <summary>One RECYCLE_SCROLL line per scroll considered (<see cref="ScrollLineCap"/> per session).</summary>
    private void ScrollLine(int id, string detail, bool send, string why)
    {
        if (_scrollLines >= ScrollLineCap) return;
        _scrollLines++;
        Plugin.Heartbeat("RECYCLE_SCROLL", $"id={id} {detail} verdict={(send ? "send" : "keep")} reason={why ?? "ok"} " +
            $"ownedOnly={(Settings.RecycleScrollsOwnedOnly.Value ? 1 : 0)} lines={_scrollLines}");
    }

    // ---- v0.41.0: 金爵 -------------------------------------------------------------------------

    /// <summary>Any 金爵 NPC type (NpcManager.goldenCupTypeLst: GOLDENCUP / EXCHANGEGOLDENCUP / LIMITGOLDENCUP /
    /// RAREGOLDENCUP); all of them are looked at so the non-replace ones are logged as skipped.</summary>
    private static bool IsGoldenCupFt(int ft) =>
        ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_GOLDENCUP || ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_LIMITGOLDENCUP ||
        ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_RAREGOLDENCUP || ft == FtExchangeCup;

    /// <summary>
    /// v0.41.0: only the replace-type 金爵 (EXCHANGEGOLDENCUP): it is the one type whose panel the game opens with
    /// TalentManager.IsReplace (替换已有觉醒 + the 回收 button; golden-cup-evidence G8/G9). Every other cup - a 新增 /
    /// normal pick that sacrifices nothing - is skipped. The NPC type is checked on all three places the game keeps it
    /// (FightType, goprop.stype, NPCOPCom.NpcType), and the game's own no-recycle list must not hold it.
    /// v0.41.1: a cup whose InteractType is FORBID is one the game has hidden (OCAttrScrollNpc.SetInteractionState moves
    /// it away - used / taken), and one whose InteractStatus is DONE is finished: neither is sent.
    /// </summary>
    private static bool CupRecyclable(NewPlayerObject o, int ft, out string why, out string detail)
    {
        why = null;
        detail = "ft=" + ft;
        try
        {
            if (ft != FtExchangeCup) { why = "cup-not-replace"; return false; }
            if (o == null || !GameApi.Alive(o)) { why = "cup-dead"; return false; }
            if (o.IsHide) { why = "cup-hidden"; return false; }
            int stype = -1;
            try { var gp = o.goprop; if (gp != null) stype = (int)gp.stype; } catch { }
            var npc = o.NPCOPCom;
            if (npc == null || !GameApi.Alive(npc)) { why = "cup-unreadable"; return false; }
            int npcType = npc.NpcType, itype = (int)npc.InteractType, istat = (int)npc.InteractStatus;
            detail = $"ft={ft} stype={stype} npcType={npcType} itype={itype} istat={istat}";
            if (npcType != FtExchangeCup || (stype >= 0 && stype != FtExchangeCup)) { why = "cup-type-mismatch"; return false; }
            if (itype == InteractForbid) { why = "cup-forbid"; return false; }
            if (istat == StatusDone) { why = "cup-done"; return false; }
            if (global::NpcManager.IsNotRecycleGoldenCup(npcType)) { why = "cup-no-recycle"; return false; }
            return true;
        }
        catch { why = "cup-unreadable"; return false; }
    }

    /// <summary>The re-check right before a 金爵 send (the cup switch must still be on).</summary>
    private static bool CupStillOk(NewPlayerObject o, out string why)
    {
        why = null;
        try
        {
            if (!Settings.RecycleGoldenCups.Value) { why = "cup-off"; return false; }
            return CupRecyclable(o, (int)o.FightType, out why, out _);
        }
        catch { why = "cup-unreadable"; return false; }
    }

    // ---- v0.42.1: level-clear 金爵 boxes ----------------------------------------------------------

    /// <summary>
    /// v0.42.1 (user: 「按一键回收按键，没有自动打开完成关卡解锁的金爵箱子…我想要在任意距离，只要这个箱子是解锁了的（靠近后可按F打开的）
    /// 就直接回收金爵」): open every unlocked 金爵 box on the map, whatever the distance. A box is a chest NPC whose fightnpc
    /// row is named 「…金爵宝箱」 (not 「掉落普通天赋金爵的宝箱」); it is opened only while it is a PASSBOX or MAGICBOX, unlocked
    /// (InteractType ALLOW - the state in which the game shows its 可开启 effect and the F prompt), not open yet
    /// (InteractStatus != DONE) and its own GetCanOp() agrees. The open is the message the game's F sends
    /// (OCNpcBase.OP → s2cnpc.C2GSNPCInteract(ObjectID, NpcType, SID)) without the client-side reach check.
    /// </summary>
    private void OpenGoldenCupBoxes(bool hasHero, Vector3 hero)
    {
        var dict = NewPlayerManager.PlayerDict;
        if (dict == null) return;
        var toOpen = new List<NewPlayerObject>();
        foreach (var kv in dict)
        {
            var b = kv.Value;
            if (b == null) continue;
            int ft;
            try { ft = (int)b.FightType; } catch { continue; }
            if (!IsBoxFt(ft)) continue;
            bool ok = GoldenBoxCheck(b, ft, hasHero, hero, out string why, out string detail);
            if (why == "box-not-golden") continue;   // ordinary chests are not logged
            BoxLine(detail, ok, why);
            if (ok) toOpen.Add(b);
        }
        foreach (var b in toOpen)
            if (SendBoxOpen(b)) _openedBoxes.Add(b.ObjectID);
    }

    /// <summary>The chest NPC types a level-clear 金爵 box could be logged as (only PASSBOX / MAGICBOX are opened: their F is
    /// OCNpcBase.OP; the other types' F is not verified).</summary>
    private static bool IsBoxFt(int ft) =>
        ft == FtMagicBox || ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_ITEMBOX || ft == FtPassBox ||
        ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_LOCKEDBOX || ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_EVENT ||
        ft == EspTables.FIGHTTYPE_NWARRIOR_NPC_INITBOX;

    private static bool GoldenBoxCheck(NewPlayerObject b, int ft, bool hasHero, Vector3 hero, out string why, out string detail)
    {
        why = null;
        detail = "box=?";
        try
        {
            int sid = b.SID;
            string name = NpcName(sid);
            bool golden = !string.IsNullOrEmpty(name)
                ? name.Contains("金爵宝箱") && !name.Contains("普通天赋")
                : GoldenBoxSids.Contains(sid);
            if (!golden) { why = "box-not-golden"; return false; }
            var bn = b.NPCOPCom;
            if (bn == null || !GameApi.Alive(bn)) { why = "box-unreadable"; detail = $"box={b.ObjectID} sid={sid}"; return false; }
            int itype = (int)bn.InteractType, istat = (int)bn.InteractStatus;
            float dist = -1f;
            try { if (hasHero && b.gameTrans != null) dist = Vector3.Distance(hero, b.gameTrans.position); } catch { }
            detail = $"box={b.ObjectID} sid={sid} name={(string.IsNullOrEmpty(name) ? "?" : name)} ft={ft} itype={itype} " +
                     $"istat={istat} cs={(int)bn.ChallengeState} dist={(dist >= 0f ? dist.ToString("F1") + "m" : "n/a")}";
            if (ft != FtPassBox && ft != FtMagicBox) { why = "box-type-unsupported"; return false; }
            if (istat == StatusDone) { why = "box-open-already"; return false; }
            if (itype != StatusAllow) { why = "box-locked"; return false; }
            if (!bn.GetCanOp()) { why = "box-cannot-op"; return false; }
            return true;
        }
        catch { why = "box-unreadable"; return false; }
    }

    /// <summary>The game's own fightnpc name of an NPC SID (FightNpcData, tables 3001 / 3008 / 3020), cached; "" when it
    /// cannot be read (the static <see cref="GoldenBoxSids"/> list decides then).</summary>
    private static string NpcName(int sid)
    {
        if (_npcNames.TryGetValue(sid, out var n)) return n;
        n = "";
        try
        {
            var data = global::DataHelper.FightNpcData.instance;
            if (data != null)
                foreach (int session in new[] { 3001, 3008, 3020 })
                {
                    var table = data.GetFightNpcSessionData(session);
                    if (table == null || !table.ContainsKey(sid)) continue;
                    var row = table[sid];
                    if (row != null && !string.IsNullOrEmpty(row.Name)) { n = row.Name; break; }
                }
        }
        catch { n = ""; }
        _npcNames[sid] = n;
        return n;
    }

    /// <summary>Send the box's F message (C2GSNPCInteract) inside HookGuard.BeginGameCall; one unthrottled line.</summary>
    private bool SendBoxOpen(NewPlayerObject b)
    {
        var m = BoxRoute();
        if (m == null) return false;
        bool ok = false;
        string hooks = "-";
        int id = 0, npcType = 0, sid = 0;
        HookGuard.BeginGameCall();
        try
        {
            var bn = b.NPCOPCom;
            id = bn.ObjectID; npcType = bn.NpcType; sid = bn.SID;
            GameApi.InvokeGuarded(m, null, new object[] { id, npcType, sid });
            ok = true;
        }
        catch (Exception e) { Err(e); }
        finally { hooks = HookGuard.EndGameCall(); }
        Plugin.Heartbeat("RECYCLE_CUP", $"box-open box={id} type={npcType} sid={sid} ok={(ok ? 1 : 0)} " +
            $"wait<={BoxWaitSeconds:F0}s hooksDuringCall={hooks}");
        return ok;
    }

    /// <summary>Resolve <c>s2cnpc.C2GSNPCInteract(int iNpc, int iType, int iSID)</c> once (exact parameter types).</summary>
    private static MethodInfo BoxRoute()
    {
        if (_boxRouteProbed) return _boxSend;
        _boxRouteProbed = true;
        try
        {
            var t = GameApi.T("s2cnpc");
            var m = t == null ? null : HookGuard.Resolve(t, "C2GSNPCInteract", "Int32,Int32,Int32");
            if (m == null)
            {
                Plugin.Heartbeat("RECYCLE_ROUTE", "box unavailable reason=no-method s2cnpc.C2GSNPCInteract(Int32,Int32,Int32)");
                return null;
            }
            string owner = HookGuard.OwnerOf(m);
            if (owner != null)
            {
                Plugin.Heartbeat("RECYCLE_ROUTE", "box unavailable reason=patched owner=" + owner);
                return null;
            }
            _boxSend = m;
            Plugin.Heartbeat("RECYCLE_ROUTE", "box bound s2cnpc.C2GSNPCInteract(Int32,Int32,Int32) rva=" + HookGuard.RvaText(m));
            return _boxSend;
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("RECYCLE_ROUTE", "box unavailable reason=error " + e.GetType().Name + ": " + e.Message);
            return null;
        }
    }

    /// <summary>The box is still in PlayerDict and not open yet.</summary>
    private static bool BoxStillClosed(int boxId)
    {
        try
        {
            if (!Present(boxId, out var b)) return false;
            var bn = b.NPCOPCom;
            return bn != null && (int)bn.InteractStatus != StatusDone;
        }
        catch { return false; }
    }

    /// <summary>
    /// v0.42.1: after the batch ran out, keep looking (every <see cref="RescanSeconds"/>, at most
    /// <see cref="BoxWaitSeconds"/>) for the cups the opened boxes produce; a replace cup is appended to the batch and
    /// sent like any other. Ends once every opened box reads open (or left PlayerDict) and one more rescan found nothing.
    /// True = keep the batch running.
    /// </summary>
    private bool WaitForBoxCups(float now)
    {
        if (_openedBoxes.Count == 0) return false;
        if (now >= _boxUntil) { EndBoxWait(now, "timeout"); return false; }
        if (now < _nextRescan) return true;
        _nextRescan = now + RescanSeconds;
        int added = RescanCups();
        if (added > 0) { _boxesSettled = false; return true; }
        bool allOpen = true;
        foreach (int b in _openedBoxes) if (BoxStillClosed(b)) { allOpen = false; break; }
        if (!allOpen) return true;
        if (!_boxesSettled) { _boxesSettled = true; return true; }   // one more rescan once the boxes read open
        EndBoxWait(now, "settled");
        return false;
    }

    private void EndBoxWait(float now, string reason)
    {
        int stillClosed = 0;
        foreach (int b in _openedBoxes) if (BoxStillClosed(b)) stillClosed++;
        Plugin.Heartbeat("RECYCLE_CUP", $"box-wait end boxes={_openedBoxes.Count} stillClosed={stillClosed} newCups={_newCups} " +
            $"reason={reason} ms={(now - _boxOpenedAt) * 1000f:F0}");
        _openedBoxes.Clear();
    }

    /// <summary>New 金爵 in PlayerDict since the batch began: each is judged once (RECYCLE_CUP line); a replace cup is
    /// appended to the batch. Returns how many were appended.</summary>
    private int RescanCups()
    {
        int added = 0;
        var dict = NewPlayerManager.PlayerDict;
        if (dict == null) return 0;
        foreach (var kv in dict)
        {
            var o = kv.Value;
            if (o == null) continue;
            int id, ft;
            try { id = o.ObjectID; ft = (int)o.FightType; } catch { continue; }
            if (id == 0 || !IsGoldenCupFt(ft) || !_seenCups.Add(id)) continue;
            _newCups++;
            bool ok = CupRecyclable(o, ft, out string why, out string detail);
            CupLine(id, detail + " new=1", ok, why);
            if (!ok || _ids.Count >= MaxItems) continue;
            _ids.Add(id);
            _dist.Add(-1f);
            _cupIds.Add(id);
            _cups++;
            added++;
        }
        return added;
    }

    private void BoxLine(string detail, bool open, string why)
    {
        if (_boxLines >= BoxLineCap) return;
        _boxLines++;
        Plugin.Heartbeat("RECYCLE_CUP", $"{detail} verdict={(open ? "open" : "skip")} reason={why ?? "ok"} boxLines={_boxLines}");
    }

    /// <summary>One RECYCLE_CUP line per 金爵 considered (<see cref="CupLineCap"/> per session).</summary>
    private void CupLine(int id, string detail, bool send, string why)
    {
        if (_cupLines >= CupLineCap) return;
        _cupLines++;
        Plugin.Heartbeat("RECYCLE_CUP", $"id={id} {detail} verdict={(send ? "send" : "keep")} reason={why ?? "ok"} lines={_cupLines}");
    }

    private string SkipText()
    {
        if (_skipWhy.Count == 0) return "-";
        var sb = new System.Text.StringBuilder();
        foreach (var kv in _skipWhy) sb.Append(sb.Length > 0 ? "," : "").Append(kv.Key).Append(':').Append(kv.Value);
        return sb.ToString();
    }

    /// <summary>Finish (or abort) the batch and log the summary line once.</summary>
    private void Stop(string reason)
    {
        if (!_running) return;
        _running = false;
        float ms = (Now() - _startedAt) * 1000f;
        Plugin.Heartbeat("RECYCLE",
            $"done n={_sent} failed={_failed} total={_ids.Count} confirmed={_confirmed} unconfirmed={_unconfirmed} " +
            $"skippedLate={_skippedLate} reason={reason} ms={ms:F0}" + (_auto ? " mode=auto" : ""));
        _auto = false;
        if (_openedBoxes.Count > 0) EndBoxWait(Now(), "stopped:" + reason);   // v0.42.1: an abort mid-wait is logged too
        _ids.Clear(); _dist.Clear(); _cupIds.Clear(); _seenCups.Clear();
        _idx = 0;
        _waitId = 0;
    }

    // ---- the send ----------------------------------------------------------------------------

    /// <summary>
    /// Send one drop through the game's own message. `true` = the call executed without throwing (see the
    /// [OPEN] note in the header: server acceptance is a separate, unobserved step).
    /// </summary>
    private bool Send(int dropId, int n, int total, float dist)
    {
        bool cup = _cupIds.Contains(dropId);
        var m = cup ? CupRoute() : Route();   // v0.41.0: a 金爵 goes through the game's own C2GSRecycleGoldenCup
        if (m == null) return false;
        // v0.36.1: unthrottled, flushed BEFORE the call - if the process dies inside the send, this is the last line.
        // Bounded by the session's item-line budget (one pre/post pair per send).
        bool log = _itemLines < ItemLineCap;
        if (log)
        {
            _itemLines++;
            Plugin.Heartbeat("RECYCLE_SEND", $"pre id={dropId} n={n}/{total} kind={(cup ? "cup" : "drop")} " +
                $"dist={(dist >= 0f ? dist.ToString("F1") + "m" : "n/a")}");
        }
        bool ok = false;
        string hooks = "-";
        HookGuard.BeginGameCall();
        try
        {
            GameApi.InvokeGuarded(m, null, new object[] { dropId });
            ok = true;
        }
        catch (Exception e) { Err(e); }
        finally { hooks = HookGuard.EndGameCall(); }
        if (log || hooks != "-") Plugin.Heartbeat("RECYCLE_SEND", $"post id={dropId} ok={(ok ? 1 : 0)} hooksDuringCall={hooks}");
        return ok;
    }

    /// <summary>
    /// Resolve <c>s2cnetwar.C2GSRecycleDrop(int)</c> once (name + EXACT parameter types, per the v0.18.1 rule)
    /// and log the binding with its RVA. Any failure is logged once and disables the feature for the session
    /// (the send path then reports ok=0 instead of guessing another API).
    /// </summary>
    private static MethodInfo Route()
    {
        if (_routeProbed) return _send;
        _routeProbed = true;
        try
        {
            var t = GameApi.T("s2cnetwar");
            if (t == null)
            {
                _routeText = "none:no-type";
                Plugin.Heartbeat("RECYCLE_ROUTE", "unavailable reason=no-type s2cnetwar");
                return null;
            }
            var m = HookGuard.Resolve(t, "C2GSRecycleDrop", "Int32");
            if (m == null)
            {
                _routeText = "none:no-method";
                Plugin.Heartbeat("RECYCLE_ROUTE", "unavailable reason=no-method s2cnetwar.C2GSRecycleDrop(Int32)");
                return null;
            }
            string owner = HookGuard.OwnerOf(m);
            if (owner != null)
            {
                _routeText = "none:patched";
                Plugin.Heartbeat("RECYCLE_ROUTE", "unavailable reason=patched owner=" + owner);
                return null;
            }
            _send = m;
            _routeText = "direct rva=" + HookGuard.RvaText(m);
            Plugin.Heartbeat("RECYCLE_ROUTE",
                "bound s2cnetwar.C2GSRecycleDrop(Int32) rva=" + HookGuard.RvaText(m) +
                " (api-27663057:5171, RVA 0x6D0310; the drop id is the one read off PlayerDict)");
            return _send;
        }
        catch (Exception e)
        {
            _routeText = "none:error";
            Plugin.Heartbeat("RECYCLE_ROUTE", "unavailable reason=error " + e.GetType().Name + ": " + e.Message);
            return null;
        }
    }

    /// <summary>
    /// v0.41.0: resolve <c>s2cnetwar.s2cnetwar_C2GSRecycleGoldenCup(int npcID)</c> once (name + EXACT parameter types) -
    /// the message the panel's 回收 button (PCTalentChoose.OnRecycleBtn → TalentManager.RecycleTalent) and the map
    /// interaction (OCAttrScrollNpc.OP, when every talent is owned) both send with the cup's ObjectID.
    /// </summary>
    private static MethodInfo CupRoute()
    {
        if (_cupRouteProbed) return _cupSend;
        _cupRouteProbed = true;
        try
        {
            var t = GameApi.T("s2cnetwar");
            var m = t == null ? null : HookGuard.Resolve(t, "s2cnetwar_C2GSRecycleGoldenCup", "Int32");
            if (m == null)
            {
                Plugin.Heartbeat("RECYCLE_ROUTE", "cup unavailable reason=no-method s2cnetwar.s2cnetwar_C2GSRecycleGoldenCup(Int32)");
                return null;
            }
            string owner = HookGuard.OwnerOf(m);
            if (owner != null)
            {
                Plugin.Heartbeat("RECYCLE_ROUTE", "cup unavailable reason=patched owner=" + owner);
                return null;
            }
            _cupSend = m;
            Plugin.Heartbeat("RECYCLE_ROUTE", "cup bound s2cnetwar.s2cnetwar_C2GSRecycleGoldenCup(Int32) rva=" + HookGuard.RvaText(m));
            return _cupSend;
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("RECYCLE_ROUTE", "cup unavailable reason=error " + e.GetType().Name + ": " + e.Message);
            return null;
        }
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static Transform Anchor(NewPlayerObject o)
    {
        try
        {
            var t = o.centerPointTrans;
            if (t != null) return t;
            return o.gameTrans;
        }
        catch { return null; }
    }

    /// <summary>The hero's world position (the same Transform route the pull/bhop use).</summary>
    private static bool TryHeroPos(out Vector3 pos)
    {
        pos = default;
        try
        {
            var h = GameApi.GetStatic("AimAssistCtrl", "HeroObj");
            if (h == null) h = GameApi.GetStatic("HeroHandSkinCtrl", "HeroObj");
            if (h == null) return false;
            if (!(GameApi.GetInst(h, "gameTrans") is Transform tr) || tr == null) return false;
            pos = tr.position;
            return true;
        }
        catch { return false; }
    }

    private static void Skip(string reason)
    {
        try
        {
            Plugin.HeartbeatThrottled("RECYCLE_SKIP",
                $"reason={reason} inLevel={Plugin.InLevel} dead={Extra.HeroDead} menu={Plugin.MenuOpen}", 1.0);
        }
        catch { }
    }

    private static void Err(Exception e)
    {
        try
        {
            long now = Environment.TickCount64;
            if (now < _nextErr) return;
            _nextErr = now + 5000;
            Plugin.Heartbeat("RECYCLE_ERR", e.GetType().Name + ": " + e.Message);
        }
        catch { }
    }

    private static float Now()
    {
        try { return Time.realtimeSinceStartup; } catch { return 0f; }
    }
}

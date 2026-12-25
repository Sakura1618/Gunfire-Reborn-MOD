using System;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using Panel = UIScript.PCInscriptionShop_logic;
using static GRAssist.UiLanguage;

namespace GRAssist;

internal static class LocalRun
{
    internal static bool Solo()
    {
        try
        {
            if (!Plugin.InLevel || !global::CL_FSNetManager.IsLogicNet()) return false;
            var room = global::StandaloneWorks.FightRoom.Instance;
            return room != null && !room.isMultiPlayer;
        }
        catch { return false; }
    }
}

/// <summary>Observe the original Shift + Upgrade once, then use the same panel entry for every
/// subsequent order. Never write currency, choose a reward or calculate a projected price.</summary>
internal static class SmithUpgrade
{
    private const string Form = "Inscriptionshop";
    private static readonly SmithBatch Batch = new();
    private static bool _bound, _issuing, _accepted;
    private static long _nextCheck, _messageUntil;
    private static int _clickedFrame, _orderLogs;
    private static volatile string _caption = "";
    internal static string Caption => _caption;

    internal static void Patch()
    {
        const string tag = "SMITH_PATCH", owner = "gra.assist.smith";
        try
        {
            var method = HookGuard.Resolve(typeof(global::WarInscriptionManager), "SendRequest", "Int32,Int32");
            string why = method == null ? "missing" : HookGuard.Reject(method, "WarInscriptionManager.SendRequest", tag);
            if (why != null || !HookGuard.Claim(method, owner))
            {
                Plugin.Heartbeat(tag, "0/1 reason=" + (why ?? "already claimed"));
                return;
            }
            var pre = typeof(SmithUpgrade).GetMethod(nameof(BeforeRequest), BindingFlags.NonPublic | BindingFlags.Static);
            new Harmony(owner).Patch(method, prefix: new HarmonyMethod(pre));
            _bound = true;
            Plugin.Heartbeat(tag, "1/1 WarInscriptionManager.SendRequest rva=" + HookGuard.RvaText(method));
        }
        catch (Exception ex) { Plugin.Heartbeat(tag, "0/1 " + ex.Message); }
    }

    private static bool Visible => Plugin.ShopVisible &&
        string.Equals(Plugin.ShopName, Form, StringComparison.OrdinalIgnoreCase);

    // A shop normally has timeScale == 0. Check the real pause panel and focus instead.
    private static bool Ready() => _bound && Settings.Enabled.Value && Settings.SmithUpgradeAll.Value &&
        Visible && Plugin.InLevel && Plugin.SafeFocused() && !Plugin.MenuOpen &&
        !global::PCPauseManager.IsShowPausePanel && !Extra.HeroDead && LocalRun.Solo();

    private static Panel Current()
    {
        var panels = global::UI.CUIManagerInstance.Instance?.DictAllUITransform;
        if (panels == null || !panels.TryGetValue(Plugin.ShopName, out var root) ||
            root == null || !root.gameObject.activeInHierarchy) return null;
        var panel = root.GetComponentInChildren(Il2CppType.Of<Panel>(), false)?.TryCast<Panel>();
        return panel != null && panel.isActiveAndEnabled ? panel : null;
    }

    private static int ItemAt(Panel panel, bool main)
    {
        var slot = main ? panel.MainWeapon : panel.DeuptyWeapon;
        var map = panel.m_ItemToTransform;
        return slot != null && slot.gameObject.activeInHierarchy && map != null &&
               map.TryGetValue(slot, out int id) ? id : 0;
    }

    private static SmithBatch.Target Identify(Panel panel, bool main, int id)
    {
        var item = id > 0 ? global::Item.ItemManager.GetItemByID(id) : null;
        long ptr = item != null && item.ItemID == id ? GameApi.Ptr(item).ToInt64() : 0;
        return new(Plugin.LevelEpoch, GameApi.Ptr(panel).ToInt64(), main, id, ptr);
    }

    private static int Grade(int id)
    {
        // Same cache used by RecordWeaponGradeAndTryPlayAnimator after large upgrade procs.
        var prop = global::ItemPropCache.GetPropByItem(id);
        return prop?.Grade ?? -1;
    }

    // A void observer leaves the user's native click untouched. The game's own Selecting
    // can forward -1 (unavailable); only a successful selection of option zero can arm.
    private static void BeforeRequest(int ItemID, int Choice)
    {
        if (_issuing)
        {
            _accepted = Choice == 0 && Batch.Active && ItemID == Batch.Weapon.ItemId;
            return;
        }
        if (HookGuard.InGameCall) return;
        try
        {
            if (Batch.Active) { Stop("manual"); return; }
            if (Choice != 0 || ItemID <= 0 || !Visible || !Ready() ||
                !(Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))) return;
            var panel = Current();
            if (panel == null) { LogSkip("no-panel"); return; }
            bool main = ItemAt(panel, true) == ItemID;
            if (main == (ItemAt(panel, false) == ItemID)) { LogSkip("ambiguous-slot"); return; }
            var target = Identify(panel, main, ItemID);
            int grade = target.ItemPtr != 0 ? Grade(ItemID) : -1;
            if (target.Panel == 0 || grade < 0) { LogSkip("unknown-weapon"); return; }
            _clickedFrame = Time.frameCount;
            long now = Environment.TickCount64;
            Batch.Start(target, grade, now);
            _nextCheck = now + 35;
            _messageUntil = 0;
            ShowProgress();
            Plugin.Heartbeat("SMITH", $"start side={(main ? "left" : "right")} id={ItemID} grade={grade}");
        }
        catch (Exception ex) { Stop("read-error"); Error(ex); }
    }

    private static void LogSkip(string why)
    {
        if (Plugin.ShouldLog("SMITH", 1)) Plugin.Heartbeat("SMITH", "skip reason=" + why);
    }

    private static SmithBatch.Offer ReadOffer(Panel panel, bool main, int id, int grade)
    {
        int cash = global::HeroCtrlMgr.HeroObj?.playerProp?.WarCash ?? -1;
        int left = global::WarInscriptionManager.WeaponUpGradeNum;
        var offers = panel.m_ItemToInscriptionUnit;
        if (offers == null || !offers.TryGetValue(id, out var unit) || unit == null || unit.m_ObjectID != id)
            return new(grade, cash, -1, left, "no-offer");
        var options = unit.m_Option;
        if (options == null) return new(grade, cash, -1, left, "no-options");
        for (int i = 0; i < options.Count; i++)
        {
            var option = options[i];
            if (option.optionID != 0) continue;
            var button = main ? panel.MainUpgrade : panel.DeputyUpgrade;
            var animation = main ? panel.m_BtnAniMainUpgrade : panel.m_BtnAniDeputyUpgrade;
            string block = option.cashType != 3 ? "not-copper" :
                option.cost < 0 ? "invalid-price" :
                option.optionStatus != 1 || button == null || !button.gameObject.activeInHierarchy ||
                animation == null || !animation.isNormal ? "unavailable" :
                !panel.CheckMoneyFit(option) ? "insufficient" : null;
            return new(grade, cash, option.cost, left, block);
        }
        return new(grade, cash, -1, left, "no-upgrade");
    }

    internal static void Tick()
    {
        try
        {
            if (!Visible || !Settings.Enabled.Value || !Settings.SmithUpgradeAll.Value)
            {
                Stop("closed", true);
                return;
            }
            long now = Environment.TickCount64;
            if (!Batch.Active)
            {
                if (now >= _messageUntil)
                    _caption = !_bound ? T("连续强化不可用", "Repeat upgrade unavailable") :
                        T("Shift + 单击「强化」连续升级所选武器，点击空白处停止", "Shift + click Upgrade to spend copper on one weapon. Click an empty area to stop.");
                return;
            }
            if (Time.frameCount != _clickedFrame && (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) ||
                Input.GetKeyDown(KeyCode.Escape))) { Stop("cancel"); return; }
            if (!Plugin.SafeFocused() || Plugin.MenuOpen || Plugin.LevelEpoch != Batch.Weapon.Epoch)
            { Stop("interrupted"); return; }
            if (now < _nextCheck) return;
            _nextCheck = now + 30;
            if (!Ready()) { Stop("interrupted"); return; }
            var panel = Current();
            if (panel == null) { Stop("closed"); return; }
            bool main = Batch.Weapon.Main;
            int id = ItemAt(panel, main);
            var target = Identify(panel, main, id);
            if (target != Batch.Weapon || ItemAt(panel, !main) == id) { Stop("weapon-changed"); return; }

            int previous = Batch.Grade;
            int grade = Grade(id);
            if (grade < 0) { Stop("unknown-weapon"); return; }
            var offer = ReadOffer(panel, main, id, grade);
            var next = Batch.Poll(target, offer, now);
            if (Batch.Grade != previous)
            {
                ShowProgress();
                if (_orderLogs < 80 && Plugin.ShouldLog("SMITH_BUY", 0.25))
                {
                    _orderLogs++;
                    Plugin.Heartbeat("SMITH_BUY", $"id={id} grade={grade} delta={grade - previous} copper={offer.Copper} next={offer.Cost} left={offer.Left}");
                }
            }
            if (next == SmithBatch.Decision.Stop) { Finish(Batch.Reason); return; }
            if (next != SmithBatch.Decision.Order) return;

            // Pass the very transforms used by this weapon's original Upgrade button.
            _accepted = false;
            _issuing = true;
            HookGuard.BeginGameCall();
            try
            {
                panel.Selecting(main ? panel.MainWeapon : panel.DeuptyWeapon, 0,
                    main ? panel.MainUpgrade : panel.DeputyUpgrade, main);
            }
            finally { _issuing = false; HookGuard.EndGameCall(); }
            if (!_accepted) Stop("rejected");
        }
        catch (Exception ex) { Stop("read-error"); Error(ex); }
    }

    private static void ShowProgress()
    {
        string side = Batch.Weapon.Main ? T("左侧", "Left") : T("右侧", "Right");
        _caption = English ? $"{side}  +{Batch.Grade}   ·   Upgrading   ·   Click an empty area to stop"
                           : $"{side}武器 +{Batch.Grade}   ·   连续强化中   ·   点击空白处停止";
    }

    internal static void Stop(string reason, bool clear = false)
    {
        if (Batch.Active) { Batch.Stop(reason); Finish(reason); }
        if (clear) { _caption = ""; _messageUntil = 0; }
    }

    private static void Finish(string reason)
    {
        string result = reason switch
        {
            "insufficient" => T("铜币不足", "Not enough copper"),
            "no-uses" => T("强化次数用尽", "Upgrade limit reached"),
            "no-confirmation" => T("未确认强化结果，已停止", "No upgrade confirmed. Stopped."),
            "weapon-changed" => T("武器已更换", "Weapon changed"),
            "cancel" or "manual" => T("已取消", "Cancelled"),
            _ => T("已停止", "Stopped")
        };
        _caption = T($"强化 +{Batch.Grade - Batch.StartGrade} 级   ·   ", $"+{Batch.Grade - Batch.StartGrade} levels   ·   ") + result;
        _messageUntil = Environment.TickCount64 + 2600;
        Plugin.Heartbeat("SMITH", $"stop reason={reason} id={Batch.Weapon.ItemId} grade={Batch.StartGrade}->{Batch.Grade} orders={Batch.Orders}");
    }

    private static void Error(Exception ex)
    {
        if (Plugin.ShouldLog("SMITH_ERR", 5)) Plugin.Heartbeat("SMITH_ERR", ex.GetType().Name + ": " + ex.Message);
    }
}

using System;
using System.Reflection;
using HarmonyLib;

namespace GRAssist;

/// <summary>
/// v0.37.7 — 开火时可互动 (user: 「有时候开火不能互动一些箱子或炮弹（夜姬丸关卡的一种掉落物，把它放进火炮里才能打破BOSS的无敌状态），
/// 给模组加个功能始终允许玩家按"F"操作一些东西」, then: 所有箱子、所有商人、所有地面掉落物、炮弹，开火时可互动、不会被开火打断互动
/// （回收秘卷、武器需要长按Z）). Evidence: docs/evidence/interact-while-firing-evidence.md.
///
/// Every F / Z target - drop (cannonball, weapons, 秘卷), build (chests, the cannon), NPC (merchants) - is chosen by ONE
/// method, <c>TriggerManager.BeginTriggerTimer</c> (every 0.2 s while a trigger is in range, and at once on each fire
/// start / stop). It shows the nearest target's prompt and sets <c>curOpType</c> / <c>curOpId</c> only while
/// <c>!inHideState</c> (0x51) and <c>!isAtkHide</c> (0x50) and the hero has no FORBID_OPACTION (1008); otherwise it hides
/// every prompt (DropManager / BuildManager / NpcManager.ShowNewInfo(0)) and clears the target. F release
/// (<c>TriggerManager.OPUp</c>) then has nothing to run, and the hidden item panel's OnDisable breaks a running Z hold
/// (<c>BaseKeybinding.BreakUP</c>). <c>isAtkHide</c> is <c>HeroAttackCtrl.IsFire</c> - a weapon attack skill firing or a
/// skill action that counts as firing - written by AttackSkillBase.SetFire / CSkillBase.AboutInteraction /
/// CActionBase.ForbidInteraction; the field is private and BeginTriggerTimer is its only real reader.
///
/// While enabled, a PREFIX on BeginTriggerTimer clears <c>isAtkHide</c> right before the game reads it, so the prompt,
/// the F target and the item panel (Z hold) stay exactly as when not firing - with no window between the game setting
/// it and us clearing it. If the hook cannot be bound, <see cref="Tick"/> clears it once per frame instead (a timer tick
/// may then still land between SetFire and our frame). Nothing else is written: <c>inHideState</c> (panels / hook rope /
/// aim-down-sights / pause) and FORBID_OPACTION stay the game's. Off / level exit / death / master off: if we wrote it,
/// it gets <c>HeroAttackCtrl.IsFire</c> back - what the game's own SetAtk would hold.
/// </summary>
internal static class InteractFire
{
    private const int OpMaxLines = 60;          // INTERACT_FIRE op lines per session
    private const long SummaryMs = 2000;        // the summary line period while clears happen

    private static bool _patched;
    private static int _epoch = -1;
    private static IntPtr _manager;
    private static bool _on;                    // the gate of the last Tick (the prefix reads it; same main thread)
    private static bool _wrote;                 // we cleared the bool at least once since the gate opened
    private static string _state = "off";       // the last logged gate state
    private static int _clears, _hookCalls;     // in the current summary window
    private static int _opType = -1, _opId = -1;   // the op target last seen while firing
    private static int _opLines;
    private static long _nextLog, _nextErr;

    /// <summary>Bind the prefix: name + EXACT (empty) parameter list on TriggerManager only; RVA logged.</summary>
    public static void Patch()
    {
        const string name = "TriggerManager.BeginTriggerTimer/0";
        try
        {
            var m = HookGuard.Resolve(typeof(global::TriggerManager), "BeginTriggerTimer", "");
            if (m == null) { Plugin.Heartbeat("INTERACT_FIRE_PATCH", "0/1 " + name + " not found (no bind; per-frame fallback)"); return; }
            var why = HookGuard.Reject(m, name, "INTERACT_FIRE_PATCH");
            if (why != null) { Plugin.Heartbeat("INTERACT_FIRE_PATCH", "0/1 " + name + " skipped: " + why + " (per-frame fallback)"); return; }
            if (!HookGuard.Claim(m, "gra.assist.interactfire"))
            {
                Plugin.Heartbeat("INTERACT_FIRE_PATCH", "0/1 " + name + " already patched by " + (HookGuard.OwnerOf(m) ?? "?") + " (per-frame fallback)");
                return;
            }
            var harmony = new Harmony("gra.assist.interactfire");
            var pre = new HarmonyMethod(typeof(InteractFire).GetMethod(nameof(BeginTriggerTimerPre),
                BindingFlags.Static | BindingFlags.NonPublic));
            harmony.Patch(m, prefix: pre);
            _patched = true;
            Plugin.Heartbeat("INTERACT_FIRE_PATCH", "1/1 " + name + "(pre)[rva=" + HookGuard.RvaText(m) + "]");
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("INTERACT_FIRE_PATCH", "err " + e.GetType().Name + ": " + e.Message + " (per-frame fallback)");
        }
    }

    /// <summary>Clears isAtkHide right before BeginTriggerTimer tests it. Only while the gate is on; never throws into
    /// the game (fail-open: the original runs with whatever the field holds).</summary>
    private static void BeginTriggerTimerPre(object __instance)
    {
        if (!_on || _epoch != Plugin.LevelEpoch || !Plugin.InLevel) return;
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("interactfire"); return; }   // v0.36.1 rule: pass-through during our direct game call
        try
        {
            _hookCalls++;
            if (__instance is global::TriggerManager tm && GameApi.Ptr(tm) == _manager &&
                Settings.Enabled.Value && Settings.MiscInteractWhileFiring.Value && !Extra.HeroDead && tm.isAtkHide)
            {
                tm.isAtkHide = false;
                _wrote = true;
                _clears++;
            }
        }
        catch { }
    }

    /// <summary>The once-per-frame gate (called from Plugin.Drive, i.e. only after GameReady; main thread), the
    /// fallback clear when the prefix is not bound, the restore and the evidence lines.</summary>
    public static void Tick()
    {
        global::TriggerManager tm = null;
        try
        {
            if (_epoch != Plugin.LevelEpoch)
            {
                _epoch = Plugin.LevelEpoch;
                _manager = IntPtr.Zero;
                _on = _wrote = false;
                _opType = _opId = -1;
            }
            string reason = null;
            if (!Settings.Enabled.Value) reason = "master-off";
            else if (!Settings.MiscInteractWhileFiring.Value) reason = "off";
            else if (!Plugin.InLevel) reason = "not-in-level";
            else if (Extra.HeroDead) reason = "dead";

            // the static field itself (0x0): TriggerManager.get_instance would construct one. Read only in a level, or to
            // restore what we wrote - never on the menus.
            if (reason == null || _wrote) tm = global::TriggerManager.m_instance;
            var ptr = GameApi.Ptr(tm);
            if (reason == null && ptr == IntPtr.Zero) reason = "no-trigger-manager";
            if (ptr != _manager)
            {
                _wrote = false;
                _opType = _opId = -1;
                _manager = ptr;
            }
            bool on = reason == null;
            if (!on && _wrote) Restore(tm, reason);
            _on = on;
            string state = reason ?? "on";
            if (state != _state)
            {
                _state = state;
                Plugin.Heartbeat("INTERACT_FIRE", on ? "on mode=" + (_patched ? "prefix" : "per-frame") : "off reason=" + reason);
            }
            if (!on) return;

            if (!_patched && tm.isAtkHide)
            {
                tm.isAtkHide = false;
                _wrote = true;
                _clears++;
            }

            bool fire = global::HeroAttackCtrl.IsFire;
            if (fire) OpProbe(tm);
            else _opType = _opId = -1;

            long now = Environment.TickCount64;
            if (_clears == 0 || now < _nextLog) return;
            _nextLog = now + SummaryMs;
            Plugin.Heartbeat("INTERACT_FIRE",
                $"clears={_clears} checks={_hookCalls} fire={(fire ? 1 : 0)} {FireSources()} op={(int)tm.curOpType}:{tm.curOpId} " +
                $"inHide={(tm.inHideState ? 1 : 0)}");
            _clears = 0;
            _hookCalls = 0;
        }
        catch (Exception e)
        {
            if (_on) Restore(tm, "error");
            _on = false;
            long now = Environment.TickCount64;
            if (now >= _nextErr) { _nextErr = now + 5000; Plugin.Heartbeat("INTERACT_FIRE_ERR", e.GetType().Name + ": " + e.Message); }
        }
    }

    internal static void Release()
    {
        _on = false;
        if (!_wrote) return;
        if (_epoch == Plugin.LevelEpoch) Restore(global::TriggerManager.m_instance, "restore");
        _wrote = false;
    }

    /// <summary>Give the bool the game's own value back - only if we ever wrote it since the gate opened.</summary>
    private static void Restore(global::TriggerManager tm, string reason)
    {
        if (!_wrote) return;
        _wrote = false;
        try
        {
            if (_epoch != Plugin.LevelEpoch || _manager == IntPtr.Zero ||
                GameApi.Ptr(tm) != _manager || tm.isAtkHide) return;
            bool fire = global::HeroAttackCtrl.IsFire;
            tm.isAtkHide = fire;
            Plugin.Heartbeat("INTERACT_FIRE", $"restore isAtkHide={(fire ? 1 : 0)} reason={reason}");
        }
        catch (Exception e) { Plugin.Heartbeat("INTERACT_FIRE_ERR", "restore " + e.GetType().Name + ": " + e.Message); }
    }

    /// <summary>INTERACT_FIRE op (log only): the F target changing WHILE the hero fires - the proof that a drop / build / NPC
    /// is offered during the fire. <= <see cref="OpMaxLines"/> per session.</summary>
    private static void OpProbe(global::TriggerManager tm)
    {
        int type = (int)tm.curOpType, id = tm.curOpId;
        if (type == _opType && id == _opId) return;
        int fromType = _opType, fromId = _opId;
        _opType = type; _opId = id;
        if (_opLines >= OpMaxLines) return;
        _opLines++;
        Plugin.Heartbeat("INTERACT_FIRE",
            $"op {fromType}:{fromId} -> {type}:{id} kind={OpKind(type)} sid={SidOf(id)} firing=1 {FireSources()} lines={_opLines}");
    }

    /// <summary>The target's SID for the op line ("-" when there is none or it cannot be read).</summary>
    private static string SidOf(int id)
    {
        if (id == 0) return "-";
        try { var o = global::NewPlayerManager.GetPlayer(id); return o != null ? o.SID.ToString() : "-"; }
        catch { return "-"; }
    }

    /// <summary>The two halves of HeroAttackCtrl.IsFire: attack skills firing (OnFireSkillBase) and skill actions
    /// counted as firing (OnFireActNum). Log lines only; the HashSet lives in Il2CppSystem.Core, which this project does
    /// not reference, so its Count is read by reflection.</summary>
    private static string FireSources()
    {
        int skills = -1, acts = -1;
        try { var l = global::HeroAttackCtrl.OnFireSkillBase; if (l != null) skills = l.Count; } catch { }
        try { var h = GameApi.GetStatic("HeroAttackCtrl", "OnFireActNum"); if (h != null) acts = GameApi.I(GameApi.GetInst(h, "Count")); } catch { }
        return "skills=" + skills + " acts=" + acts;
    }

    /// <summary>CheckTriggerDefine (api-27663057:602).</summary>
    private static string OpKind(int t) => t switch
    {
        0 => "none", 1 => "default", 2 => "npc", 3 => "teamer", 4 => "drop", 5 => "build",
        6 => "servant", 7 => "summon", 8 => "monster", _ => "?",
    };
}

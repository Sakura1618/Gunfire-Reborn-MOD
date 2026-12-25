using System;
using System.Text;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.23.1 — 杂项 → 跳过BOSS过场. v0.36.3: a LOCAL skip. Evidence: docs/evidence/boss-cg-local-skip-evidence.md
/// (build 25979701); history in boss-cg-skip-fix-evidence.md.
///
/// v0.36.2 pressed the game's own skip key (<c>PC_SkipCGPanel_Logic.OnConfirmSkipCG</c>). That is a vote
/// (<c>C2GSSkipCG</c> + <c>AddSkipCGID</c> → <c>Team_SkipCG_Event</c>): in co-op it either ends the CG for every player
/// or does nothing. It also ended the CG ~0.1 s in, before the boss HP panel opens (+1.0..2.5 s), and the fight that
/// followed had no HP bar.
///
/// v0.36.3 never votes. The boss CGs of behaviors 21/25/27/59/64/72/80/83/99/100 end through a one-shot
/// <c>BehaviorTimerCartoon</c> (<c>CartoonAction{behavior}00</c>, Trigger shared at <c>0x2EB0780</c>):
/// <c>DestoryCGCamera</c> → <c>EnableTouchEvent</c> → <c>ShowUI</c> → <c>DelBehaviorNode</c>. Setting that timer's
/// <c>m_nextCallTime</c> to 0 makes the game's own <c>BehaviorTimerCartoon.Update</c> run that natural end on its next
/// pass, on this client only. One field write; no direct game call; no restore needed (the CG ends the way it always
/// ends, only sooner).
///
/// Gate: master switch + toggle + in level + alive + the game offers the skip (<c>GetCurSkipCGBehaviorID() &gt; 0</c>
/// and <c>GetCurSkipCGActonID() &gt; 0</c>: only boss CGs) + the boss HP panel is up (or the CG is
/// <see cref="FallbackAge"/> old). One attempt per CG action ID.
///
/// v0.36.5 (docs/evidence/weapon-switch-bosscg-fast-evidence.md Part B): v0.36.3 lost the race against the player's
/// own skip key in 5 of 6 CGs (its 1.0 s floor and 10 Hz poll). A phase CG (the HP panel already up when it starts)
/// now ends at once, an intro CG on the first frame the HP panel is up (polled every frame while a CG is up),
/// fallback 3 s; behavior 98 (<c>CartoonAction9800</c>) is included. Every CG end logs who ended it (mod / vote / game)
/// and the HP panel 2 s later.
/// </summary>
internal static class BossCgSkip
{
    private const float PollIdle = 0.1f;          // 10 Hz: no skippable CG
    private const float PollCg = 0f;              // every frame: one is up
    private const float FallbackAge = 3.0f;       // end it without the HP panel after this long (census: +1.0..2.5 s)
    private const float SetupGrace = 0.5f;        // CG node / end timer not found yet: retry (not give up) until this old
    private const float EndWatchSeconds = 10f;    // after the timer write: "not-ended" if the CG is still up this long
    private const float AfterDelay = 2f;          // one HUD / HP-panel line this long after a CG end

    // CartoonAction{id}00.Trigger of these behaviors is the CG's natural end: the ten that share 0x2EB0780 (local-skip
    // evidence §2) and 98, whose own Trigger (0x2EB07C0) is the skip key's DelBehaviorNode (v0.36.5 evidence B3).
    private static readonly int[] EndTimerBehaviors = { 21, 25, 27, 59, 64, 72, 80, 83, 98, 99, 100 };

    private static float _nextPoll;
    private static int _cgAction, _cgBehavior;    // the skippable CG being watched (0 = none)
    private static float _cgSeenAt, _bossHpAt;    // _bossHpAt < 0: the boss HP panel not seen during this CG
    private static bool _hpAtStart;               // the HP panel was already up when the CG started (phase CG)
    private static bool _voteSeen;                // someone pressed the game's skip key during this CG
    private static float _voteAt;
    private static int _epoch = -1;
    private static int _doneAction;               // the CG we already handled (ended early, or gave up on)
    private static bool _ended;                   // _doneAction was ended early by us
    private static float _endedAt;
    private static bool _endLogged, _gated;
    private static float _afterAt;                // > 0: write BOSS_CG_AFTER at this time
    private static int _afterBehavior;
    private static string _afterBy = "-";
    private static bool _apiChecked, _apiOk;

    /// <summary>Called from <see cref="Plugin.Drive"/> after <c>Extra.Tick</c> (GameReady has already passed).</summary>
    public static void Tick()
    {
        try
        {
            if (_epoch != Plugin.LevelEpoch)
            {
                _epoch = Plugin.LevelEpoch;
                Forget();
                _nextPoll = 0f;
            }
            if (!Settings.Enabled.Value || !Settings.MiscAutoSkipBossCG.Value) { Forget(); return; }

            float now = Time.realtimeSinceStartup;
            if (now < _nextPoll) return;
            _nextPoll = now + PollIdle;

            // v0.36.2: one line per transition (v0.23.1 repeated it every 5 s outside levels: 599 lines in the logs).
            if (!Plugin.InLevel || Extra.HeroDead)
            {
                if (!_gated) { _gated = true; GateSkip("not-in-level-or-dead"); }
                Forget();
                return;
            }
            _gated = false;
            if (!ApiReady()) return;

            int behaviorId = GameApi.I(GameApi.CallStatic("TeamWarData", "GetCurSkipCGBehaviorID"));
            int actionId = behaviorId > 0 ? GameApi.I(GameApi.CallStatic("TeamWarData", "GetCurSkipCGActonID")) : 0;
            if (behaviorId <= 0 || actionId <= 0)
            {
                // ClearSkipCGIDList (DestoryCGCamera) zeroes both ids: the watched CG is over.
                if (_cgAction != 0) Ended(now, "cleared");
                if (_afterAt > 0f && now >= _afterAt) After();
                return;
            }
            _nextPoll = now + PollCg;

            if (actionId != _cgAction || behaviorId != _cgBehavior)
            {
                if (_cgAction != 0) Ended(now, "replaced");
                Begin(now, behaviorId, actionId);
            }
            if (_bossHpAt < 0f && BossHpPanel() == "active") _bossHpAt = now;
            if (!_voteSeen)
            {
                int votes;
                try { votes = SkipVotes(); } catch { votes = -1; }
                if (votes > 0) { _voteSeen = true; _voteAt = now; }
            }

            if (_doneAction == actionId)
            {
                if (_ended && !_endLogged && now - _endedAt > EndWatchSeconds)
                {
                    _endLogged = true;
                    Plugin.Heartbeat("BOSS_CG_SKIP", $"not-ended behavior={behaviorId} action={actionId} " +
                        $"afterSkipMs={(int)((now - _endedAt) * 1000f)} (the CG is still up)");
                }
                return;
            }

            // v0.36.5: no age floor - a phase CG ends at once, an intro CG on the first frame of the HP panel.
            if (_bossHpAt < 0f && now - _cgSeenAt < FallbackAge) return;
            EndEarly(now, behaviorId, actionId, _hpAtStart ? "phase" : _bossHpAt >= 0f ? "bosshp" : "timeout");
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("BOSS_CG_SKIP_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>
    /// The game-typed part, in its own method: if an interop type were ever missing, the load failure is thrown at
    /// this call inside <see cref="Tick"/>'s try instead of failing Tick itself.
    /// </summary>
    private static void EndEarly(float now, int behaviorId, int actionId, string trigger)
    {
        _doneAction = actionId;   // one attempt per CG (only a young CG's missing node / timer is retried, below)
        if (Array.IndexOf(EndTimerBehaviors, behaviorId) < 0)
        {
            GiveUp($"unknown-behavior behavior={behaviorId} action={actionId}");
            return;
        }
        // v0.36.5: a phase CG is tried on the frame it is first seen; a node / timer not attached yet is retried for
        // SetupGrace instead of spending the one attempt.
        bool young = now - _cgSeenAt < SetupGrace;
        var dict = BoltBehavior.BehaviorMannager.GetBehaviorNodeDict;
        if (dict == null || !dict.ContainsKey(actionId))
        {
            if (young) { _doneAction = 0; return; }
            GiveUp($"no-node behavior={behaviorId} action={actionId}");
            return;
        }
        var node = dict[actionId];
        if (node == null || node.BehaviorID != behaviorId)
        {
            GiveUp($"node-mismatch behavior={behaviorId} action={actionId} node={(node == null ? -1 : node.BehaviorID)}");
            return;
        }

        string want = "CartoonAction" + behaviorId + "00";
        var seen = new StringBuilder();
        var timer = FindTimer(node.BehaviorCartoons, want, seen) ?? FindTimer(node.AddBehaviorCartoons, want, seen);
        if (timer == null)
        {
            if (young) { _doneAction = 0; return; }
            GiveUp($"no-end-timer behavior={behaviorId} action={actionId} want={want} cartoons=[{seen}]");
            return;
        }
        float interval = timer.m_interval;
        if (interval != 0f)
        {
            GiveUp($"end-timer-repeats behavior={behaviorId} action={actionId} interval={interval:0.###}");
            return;
        }

        int type = (int)timer.m_Type;
        string left = type == 0 ? ((int)((timer.m_nextCallTime - Time.time) * 1000f)).ToString() : "?";
        timer.m_nextCallTime = 0f;   // BehaviorTimerCartoon.Update: m_nextCallTime <= now -> Trigger (the natural end)
        _ended = true;
        _endedAt = now;
        string hpAt = _bossHpAt >= 0f ? ((int)((_bossHpAt - _cgSeenAt) * 1000f)).ToString() : "-";
        Plugin.Heartbeat("BOSS_CG_LOCAL", $"ended-early behavior={behaviorId} action={actionId} timer={want} type={type} " +
            $"leftMs={left} trigger={trigger} ageMs={(int)((now - _cgSeenAt) * 1000f)} bosshpAtMs={hpAt} " +
            $"canvas={Canvases()} inCG={InCg()} (no vote; the game's own CG end runs on its next update, this client only)");
    }

    private static BoltBehavior.BehaviorTimerCartoon FindTimer(
        Il2CppSystem.Collections.Generic.List<BoltBehavior.BehaviorCartoon> list, string want, StringBuilder seen)
    {
        if (list == null) return null;
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            if (c == null) continue;
            string name = ClassName(c.Pointer);
            if (seen.Length < 200) seen.Append(seen.Length == 0 ? "" : ",").Append(name);
            if (name == want) return c.TryCast<BoltBehavior.BehaviorTimerCartoon>();
        }
        return null;
    }

    internal static string ClassName(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return "?";
        IntPtr k = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(obj);
        if (k == IntPtr.Zero) return "?";
        return System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name(k)) ?? "?";
    }

    /// <summary>A new skippable CG: one evidence line with its owner (the hero, see boss-cg-skip-fix-evidence.md §1).</summary>
    private static void Begin(float now, int behaviorId, int actionId)
    {
        _cgAction = actionId;
        _cgBehavior = behaviorId;
        _cgSeenAt = now;
        _ended = _endLogged = false;   // _ended belongs to the previous CG
        _voteSeen = false;
        string hp = BossHpPanel();
        _hpAtStart = hp == "active";   // v0.36.5: a phase CG, the HP bar already exists
        _bossHpAt = _hpAtStart ? now : -1f;
        int own = 0;
        bool isMonster = false;
        try
        {
            var dict = GameApi.GetStatic("BehaviorMannager", "GetBehaviorNodeDict");
            var node = dict == null ? null : GameApi.CallInst(dict, "get_Item", actionId);
            if (node != null)
            {
                own = GameApi.I(GameApi.GetInst(node, "OwnID"));      // BehaviorNode.OwnID (+0x54)
                isMonster = GameApi.Bool(GameApi.CallStatic("NewPlayerManager", "IsMonster", own));
            }
        }
        catch { }
        Plugin.Heartbeat("BOSS_CG", $"start behavior={behaviorId} action={actionId} owner={own} isMonster={(isMonster ? 1 : 0)} " +
            $"bosshp={hp} canvas={Canvases()}");
    }

    /// <summary>
    /// The watched CG is gone; says who ended it. v0.36.5: <c>by=mod</c> (our timer write), <c>vote</c> (someone pressed
    /// the game's skip key: the vote list was non-empty during the CG) or <c>game</c> (its own timer), and
    /// <see cref="After"/> follows every end, so a manual skip shows whether the HP bar survived it too.
    /// </summary>
    private static void Ended(float now, string how)
    {
        bool ours = _ended && _doneAction == _cgAction;
        string by = ours ? "mod" : _voteSeen ? "vote" : "game";
        string after = ours ? "afterSkipMs=" + (int)((now - _endedAt) * 1000f)
                     : _voteSeen ? "skipped=0 voteAtMs=" + (int)((_voteAt - _cgSeenAt) * 1000f) : "skipped=0";
        Plugin.Heartbeat("BOSS_CG_SKIP", $"ended behavior={_cgBehavior} action={_cgAction} how={how} by={by} {after} " +
            $"cgMs={(int)((now - _cgSeenAt) * 1000f)}");
        _afterAt = now + AfterDelay;
        _afterBehavior = _cgBehavior;
        _afterBy = by;
        _cgAction = _cgBehavior = _doneAction = 0;
    }

    /// <summary>One line after a CG end: did the HUD come back and is the boss HP panel up?</summary>
    private static void After()
    {
        _afterAt = 0f;
        Plugin.Heartbeat("BOSS_CG_AFTER", $"behavior={_afterBehavior} by={_afterBy} afterMs={(int)(AfterDelay * 1000f)} " +
            $"bosshp={BossHpPanel()} canvas={Canvases()} inCG={InCg()}");
    }

    /// <summary>
    /// v0.36.5 evidence only: <c>TeamWarData.GetSkipCGIDList().Count</c>, the heroes that pressed the game's skip key
    /// for the current CG (<c>OnConfirmSkipCG</c> → <c>AddSkipCGID</c>, boss-cg-skip-fix-evidence.md §3). Read only.
    /// </summary>
    private static int SkipVotes()
    {
        var list = global::TeamWarData.GetSkipCGIDList();
        return list == null ? 0 : list.Count;
    }

    /// <summary>
    /// "active" / "inactive" / "none": the boss HP panel in the game's enabled-form registry (BaseUIForm.OnEnable /
    /// OnDisable keep it, docs/evidence/shop-registry-evidence.md). HideUI only disables canvases, so the panel still
    /// registers while a CG is up. Read fresh each time; no Unity object is kept.
    /// </summary>
    private static string BossHpPanel()
    {
        var manager = UI.CUIManagerInstance.Instance;
        var panels = manager != null ? manager.DictAllUITransform : null;
        if (panels == null) return "?";
        string state = "none";
        foreach (var entry in panels)
        {
            if ((entry.Key ?? "").IndexOf("bosshp", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var t = entry.Value;
            if (t != null && t.gameObject.activeInHierarchy) return "active";
            state = "inactive";
        }
        return state;
    }

    /// <summary>CUIManager.MainStateCanvas / MonsterHPCanvas enabled (HideUI turns them off, ShowUI back on).</summary>
    private static string Canvases()
    {
        try
        {
            var manager = UI.CUIManagerInstance.Instance;
            if (manager == null) return "?";
            return "state:" + On(GameApi.GetInst(manager, "MainStateCanvas")) +
                   ",hp:" + On(GameApi.GetInst(manager, "MonsterHPCanvas"));
        }
        catch { return "?"; }
    }

    private static string On(object canvas) => canvas is Behaviour b ? (b.enabled ? "1" : "0") : "?";

    private static string InCg()
    {
        try { return GameApi.Bool(GameApi.GetStatic("HeroCameraName.HeroCameraManager", "InCG")) ? "1" : "0"; }
        catch { return "?"; }
    }

    /// <summary>One-shot availability proof: every type the route needs must exist in the interop assembly.</summary>
    private static bool ApiReady()
    {
        if (_apiChecked) return _apiOk;
        _apiChecked = true;
        try
        {
            bool tw = GameApi.T("TeamWarData") != null;
            bool bm = GameApi.T("BoltBehavior.BehaviorMannager") != null;
            bool timer = GameApi.T("BoltBehavior.BehaviorTimerCartoon") != null;
            _apiOk = tw && bm && timer;
            Plugin.Heartbeat("BOSS_CG_API", _apiOk
                ? "bound TeamWarData + BehaviorMannager + BehaviorTimerCartoon (local route: the CG's own end timer)"
                : "unavailable tw=" + tw + " bm=" + bm + " timer=" + timer + " -> auto-skip inert (toggle has no effect)");
        }
        catch (Exception e)
        {
            _apiOk = false;
            Plugin.Heartbeat("BOSS_CG_API", "unavailable reason=" + e.GetType().Name + ": " + e.Message);
        }
        return _apiOk;
    }

    private static void Forget()
    {
        _cgAction = _cgBehavior = 0;
        _doneAction = 0;
        _ended = false;
        _voteSeen = _hpAtStart = false;
        _afterAt = 0f;
    }

    /// <summary>The CG is left to play out; one line per CG.</summary>
    private static void GiveUp(string reason) => Plugin.Heartbeat("BOSS_CG_SKIP", "skip reason=" + reason + " (CG plays out)");

    private static void GateSkip(string reason)
    {
        try { Plugin.HeartbeatThrottled("BOSS_CG_SKIP", "skip reason=" + reason, 5.0); } catch { }
    }
}

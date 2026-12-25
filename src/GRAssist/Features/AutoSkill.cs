using System;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.42.0 — 自动技能 (the panel's 技能 page, <c>AutoSkill/*</c>), docs/evidence/auto-skill-evidence.md. In combat, every
/// ADAPTED skill is cast as soon as the game itself would accept it; anything not adapted is never touched.
///
/// Two slots, each with its own adapter table (the user: 「这个要对每个英雄和魂坠技能做适配」 - new heroes / 魂坠 are new rows):
/// <list type="bullet">
/// <item><description><b>E (职业技能)</b> — the keyboard E handler's own entry, <c>PCWarPanelManager.OnStartActiveSkills()</c>
/// (evidence C8) and, two frames later, <c>OnButtonUpActiveSkills()</c> (C9). Adapted: 獒乌「精英双持」 = a career skill of
/// <c>PerformSubType == 2</c> (<c>CareerPerform_DoubleHold</c>, T2), cast only while NOT dual wielding.</description></item>
/// <item><description><b>G (魂坠)</b> — <c>S8Manager.Instance.OnDown()</c> / <c>OnUp()</c>, the 魂坠 part of the G handler. The key
/// itself is NOT synthesised: <c>PCWP_Hotkey_logic.OnUseItemKeyDown</c> goes on to the suit skill and the 秘器 recycle
/// after the 魂坠 (C1, B1). Adapted: 陆吾护盾 = third item SID 1001 (T3), cast whenever its energy covers the cost.</description></item>
/// </list>
///
/// "Can be cast" is the game's own test, read before the call so the game never shows its 冷却中 / 能量不足 / 双持不可用
/// toasts: 魂坠 = C3-C7 (PerformCD, GetCtrlCD, GetCD, forbid, attrDict Energy &gt;= EnergyCost, states 39997 / 39965, the
/// game's own auto-release gem), E = C8-C13 (HeroSkillReady, m_activeinUse, m_activeEnergyEnough, forbid, both weapon
/// slots, WeaponCanDoubleHold, CurPos != 10403). "In combat" = the game's FPSBigData rule (C14): a live monster in
/// <c>NewPlayerManager.MonsterLst</c>, here within <c>AutoSkill/CombatRange</c> of the hero.
///
/// Writes no game state and patches nothing: it calls the same entry points a key press reaches. Every "down" gets its
/// "up" (2 frames / 50 ms later, or at once when a guard fails); a level change drops it without touching the old
/// objects. Both adapted "up"s are no-ops in the game (C6, ASDoubleHold has no OnUp override), so dropping one is safe.
/// Probes (log only): AUTO_SKILL, AUTO_SKILL_COMBAT, AUTO_SKILL_PROBE, AUTO_SKILL_CAST, AUTO_SKILL_SKIP, AUTO_SKILL_ERR.
/// </summary>
internal static class AutoSkill
{
    // ---- game ids (docs/evidence/auto-skill-evidence.md) --------------------------------------------------------------
    private const int SubDoubleHold = 2;         // ServerDefine.CareerPerform_DoubleHold - 獒乌 精英双持 (T2, D10)
    private const int StateDoubleHold = 32004;   // StateDefine.DoubleHoldID - already dual wielding (C11)
    private const int PosNoDual = 10403;         // HeroEquipWeapon.CurPos the dual wield refuses (C12)
    private const int PerformDoubleClick = 1317; // the one career skill NeedCheckCD skips (C10)
    private const int SeasonS8 = 8;              // WarCache.SeasonNum of a 魂坠 run (C1)
    private const int S8LuWuShield = 1001;       // 魂坠 陆吾护盾 (skill 52001, T3)
    private const int StateS8Swap = 39997;       // S8Manager.OnDown casts skill 1772 instead (C3)
    private const int StateS8Free = 39965;       // S8Manager.OnDown skips the energy test (C3)

    // ---- timing -------------------------------------------------------------------------------------------------------
    private const float CombatEvalS = 0.1f;      // MonsterLst walk
    private const int MonsterScanMax = 256;
    private const int UpFrames = 2;              // a "down" is followed by its "up" this many frames later ...
    private const float UpSeconds = 0.05f;       // ... and at least this long after
    private const float S8GapS = 0.5f;           // between two 魂坠 casts (the server's energy update)
    private const float S8RetryS = 2f;           // OnDown did not cast (LastAttTime unchanged)
    private const float CareerVerifyS = 2f;      // the dual wield must start within this
    private const float CareerBackoffS = 8f;     // ... or E is left alone this long
    private const int ProbeMax = 40, CastLogMax = 400;

    // ---- one adapted skill per row ------------------------------------------------------------------------------------
    /// <summary>An adapted career (E) skill: which one it is, its switch, its own extra conditions, and its effect.</summary>
    private sealed class CareerRule
    {
        public string Id;                                          // log id
        public Func<global::AttackSkillBase, bool> Match;
        public Func<bool> On;
        public Func<global::AttackSkillBase, string> Block;        // null = may cast (besides the shared E conditions)
        public Func<bool> Done;                                    // the effect a cast should produce
    }

    /// <summary>An adapted 魂坠 (G) skill, matched by the equipped third item's SID.</summary>
    private sealed class S8Rule
    {
        public string Id;
        public int ItemSid;
        public Func<bool> On;
        public Func<global::S8ThirdUnit, string> Block;            // null = may cast (besides the shared 魂坠 conditions)
    }

    private static readonly CareerRule[] CareerRules =
    {
        // 獒乌「精英双持」(1301): only while NOT dual wielding; IsSkillsStart's subtype-2 checks (C12, C13).
        new CareerRule
        {
            Id = "aowu-dualwield",
            Match = s => s.PerformSubType == SubDoubleHold,
            On = () => Settings.AutoSkillAoWuDualWield.Value,
            Block = s =>
            {
                if (DualWield.Active) return "dual-wielding";
                if (global::StateManager.HasStateSID(HeroId(), StateDoubleHold)) return "dual-state";
                if (global::Item.ItemManager.IsEquipFull() != 0) return "need-two-weapons";
                var prop = s.Prop;
                if (prop == null || !prop.WeaponCanDoubleHold) return "weapon-cannot-dual";
                if (global::HeroEquipWeapon.CurPos == PosNoDual) return "weapon-pos-10403";
                return null;
            },
            Done = () => DualWield.Active,
        },
    };

    private static readonly S8Rule[] S8Rules =
    {
        // 陆吾护盾: 「只要能释放就释放」 - nothing beyond the game's own test.
        new S8Rule { Id = "luwu-shield", ItemSid = S8LuWuShield, On = () => Settings.AutoSkillLuWuShield.Value, Block = _ => null },
    };

    // ---- state --------------------------------------------------------------------------------------------------------
    private static bool _on;
    private static int _epoch = int.MinValue;
    private static bool _combat;
    private static float _combatNextAt, _nextCastCheck;

    private enum Slot { Career, S8 }
    private struct Pending { public bool Down; public int Frame; public float At; public int Epoch; }
    private static Pending _upCareer, _upS8;

    private static float _careerBackoffUntil, _careerVerifyUntil;
    private static string _careerVerifyRule;
    private static float _careerCastAt;
    private static float _s8NextAt;

    private static string _skipCareer, _skipS8;      // last SKIP reason per slot (a line only when it changes)
    private static int _probeEpochCareer = int.MinValue, _probeEpochS8 = int.MinValue, _probes, _castLogs;
    private static int _casts;

    /// <summary>Casts issued this session (both slots).</summary>
    public static int Casts => _casts;

    /// <summary>In combat at the last evaluation (false while the feature is off).</summary>
    public static bool InCombat => _on && _combat;

    // ---- tick ---------------------------------------------------------------------------------------------------------

    public static void Tick()
    {
        try
        {
            float now = Time.realtimeSinceStartup;
            int frame = Time.frameCount;

            if (Plugin.LevelEpoch != _epoch)
            {
                _epoch = Plugin.LevelEpoch;
                Drop(ref _upCareer); Drop(ref _upS8);   // the old level's objects are gone: forget, never call
                _combat = false; _combatNextAt = _nextCastCheck = 0f;
                _careerBackoffUntil = _careerVerifyUntil = 0f; _careerVerifyRule = null;
                _s8NextAt = 0f;
                _skipCareer = _skipS8 = null;
            }

            string why = Gate();
            if (why != null) { Off(why); return; }
            if (!_on) { _on = true; Plugin.Heartbeat("AUTO_SKILL", "on (" + Rules() + ")"); }

            // the "up" half of a cast, before anything can return early
            if (Due(_upCareer, frame, now)) Up(Slot.Career, "tap");
            if (Due(_upS8, frame, now)) Up(Slot.S8, "tap");

            EvalCombat(now);
            VerifyCareer(now);
            if (!_combat || now < _nextCastCheck) return;
            // Input releases still run each frame. Read cooldowns and energy at most 20 Hz.
            _nextCastCheck = now + 0.05f;
            if (!_upCareer.Down && Settings.AutoSkillAoWuDualWield.Value) TickCareer(now, frame);
            if (!_upS8.Down && Settings.AutoSkillLuWuShield.Value && now >= _s8NextAt) TickS8(now, frame);
        }
        catch (Exception e)
        {
            UpAll("error");
            Plugin.HeartbeatThrottled("AUTO_SKILL_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>Restore path (RestoreAll / leaving the level): forget a pending "up" - both adapted ones are no-ops in
    /// the game (C6), and RestoreAll can run at quit, when the game's objects may already be torn down.</summary>
    public static void ForceRelease(string reason)
    {
        try
        {
            if (_upCareer.Down || _upS8.Down) Plugin.Heartbeat("AUTO_SKILL", "release reason=" + reason + " (pending up dropped)");
            Drop(ref _upCareer); Drop(ref _upS8);
        }
        catch { }
    }

    private static string Gate()
    {
        if (!Settings.Enabled.Value) return "master-off";
        if (!Settings.AutoSkillEnabled.Value) return "disabled";
        if (!Settings.AutoSkillAoWuDualWield.Value && !Settings.AutoSkillLuWuShield.Value) return "no-rules";
        if (!Plugin.InLevel) return "not-in-level";
        if (Time.timeScale <= 0f) return "paused";
        if (!Plugin.SafeFocused()) return "focus-lost";
        if (Plugin.MenuOpen) return "menu-open";
        if (Plugin.ShopOpen) return "shop-open";
        if (Extra.HeroDead) return "hero-dead";
        if (!global::HeroCtrlMgr.HeroLive()) return "hero-dead";
        if (global::HeroCameraName.HeroCameraManager.InCG) return "cutscene";
        return null;
    }

    private static void Off(string reason)
    {
        UpAll(reason);
        if (_combat) { _combat = false; LogCombat(false, 0, 0, -1f, reason); }
        if (_on) Plugin.Heartbeat("AUTO_SKILL", "off reason=" + reason);
        _on = false;
        _skipCareer = _skipS8 = null;
    }

    private static string Rules()
    {
        return "aowu-dualwield=" + (Settings.AutoSkillAoWuDualWield.Value ? 1 : 0) +
               " luwu-shield=" + (Settings.AutoSkillLuWuShield.Value ? 1 : 0) +
               " range=" + Settings.AutoSkillCombatRange.Value.ToString("F0");
    }

    // ---- combat -------------------------------------------------------------------------------------------------------

    /// <summary>C14: the game's own "fighting" is MonsterLst.Count &gt; 0; here a LIVE monster within the range.</summary>
    private static void EvalCombat(float now)
    {
        if (now < _combatNextAt) return;
        _combatNextAt = now + CombatEvalS;

        int live = 0, listed = 0;
        float nearest = -1f;
        float range = Settings.AutoSkillCombatRange.Value;
        bool haveHero = HeroPos(out Vector3 hero) && Ballistics.Finite(hero);
        bool canMeasure = float.IsFinite(range) && range >= 0f && (range == 0f || haveHero);
        var lst = canMeasure ? global::NewPlayerManager.MonsterLst : null;
        if (lst != null)
        {
            listed = lst.Count;
            int n = Math.Min(listed, MonsterScanMax);
            for (int i = 0; i < n; i++)
            {
                try
                {
                    var o = lst[i];
                    var p = o?.playerProp;
                    if (p == null || p.Dead != 0 || p.HP <= 0) continue;
                    float d = -1f;
                    if (haveHero)
                    {
                        var t = o.centerPointTrans;
                        if (t == null) t = o.gameTrans;
                        if (t != null) d = Vector3.Distance(t.position, hero);
                        if (range > 0f && (!float.IsFinite(d) || d < 0f || d > range)) continue;
                    }
                    live++;
                    if (d >= 0f && (nearest < 0f || d < nearest)) nearest = d;
                }
                catch { }
            }
        }
        bool combat = live > 0;
        if (combat == _combat) return;
        _combat = combat;
        LogCombat(combat, live, listed, nearest, null);
        if (!combat) UpAll("combat-end");
    }

    private static void LogCombat(bool on, int live, int listed, float nearest, string reason)
    {
        Plugin.Heartbeat("AUTO_SKILL_COMBAT", (on ? "on" : "off") + " live=" + live + " listed=" + listed +
            " nearest=" + (nearest >= 0f ? nearest.ToString("F1") + "m" : "-") +
            " range=" + Settings.AutoSkillCombatRange.Value.ToString("F0") + (reason != null ? " reason=" + reason : ""));
    }

    // ---- E (career skill) ---------------------------------------------------------------------------------------------

    private static void TickCareer(float now, int frame)
    {
        var s = global::HeroCtrlMgr.HeroObj?.PlayerCom?.PlayerSkillAttInfo;
        if (s == null) { SkipCareer("no-career-skill"); return; }
        CareerRule rule = null;
        foreach (var r in CareerRules) if (r.Match(s)) { rule = r; break; }
        ProbeCareer(s, rule);
        if (rule == null) { SkipCareer("unadapted"); return; }
        if (!rule.On()) { SkipCareer(rule.Id + "-off"); return; }
        if (_careerVerifyRule != null) return;                                  // the last cast is still being confirmed
        if (now < _careerBackoffUntil) { SkipCareer("backoff"); return; }

        var wpm = global::WarPanelManager.instance;
        if (wpm == null) { SkipCareer("no-war-panel"); return; }
        string why = rule.Block(s) ?? CareerShared(s, wpm);
        if (why != null) { SkipCareer(why); return; }

        _skipCareer = null;
        wpm.OnStartActiveSkills();                                              // C8: the keyboard E path
        _upCareer = new Pending { Down = true, Frame = frame, At = now, Epoch = _epoch };
        _casts++;
        _careerCastAt = now;
        _careerVerifyRule = rule.Id;
        _careerVerifyUntil = now + CareerVerifyS;
        LogCast("career " + rule.Id + " sid=" + s.PerformSID + " sub=" + s.PerformSubType + " -> OnStartActiveSkills");
    }

    /// <summary>C8-C10: what PCWarPanelManager.OnStartActiveSkills and ASDoubleHold.OnClick test before casting.</summary>
    private static string CareerShared(global::AttackSkillBase s, global::PCWarPanelManager wpm)
    {
        if (s.PerformSID != PerformDoubleClick)
        {
            var cd = global::CoolDownManager.Get;
            if (cd == null || !cd.HeroSkillReady()) return "cd";
            if (wpm.m_activeinUse) return "in-use";
        }
        if (!wpm.m_activeEnergyEnough) return "energy";
        if (global::ForbidManager.IsForbidBySkill(s.OwnerID, s.PerformSID, s.PerformID)) return "forbid";
        return null;
    }

    /// <summary>The cast must show its effect (獒乌: the dual wield starts) within CareerVerifyS, else E backs off.</summary>
    private static void VerifyCareer(float now)
    {
        if (_careerVerifyRule == null) return;
        CareerRule rule = null;
        foreach (var r in CareerRules) if (r.Id == _careerVerifyRule) { rule = r; break; }
        bool done = false;
        try { done = rule != null && rule.Done(); } catch { }
        if (!done && now < _careerVerifyUntil) return;
        LogCast("career-result " + _careerVerifyRule + (done ? " ok" : " no-effect backoff=" + CareerBackoffS.ToString("F0") + "s") +
                " after=" + ((now - _careerCastAt) * 1000f).ToString("F0") + "ms");
        if (!done) _careerBackoffUntil = now + CareerBackoffS;
        _careerVerifyRule = null;
    }

    private static void ProbeCareer(global::AttackSkillBase s, CareerRule rule)
    {
        if (_probeEpochCareer == _epoch || _probes >= ProbeMax) return;
        _probeEpochCareer = _epoch;
        _probes++;
        string cls = "?";
        try { cls = BossCgSkip.ClassName(s.Pointer); } catch { }
        Plugin.Heartbeat("AUTO_SKILL_PROBE", "career cls=" + cls + " sid=" + s.PerformSID + " id=" + s.PerformID +
            " sub=" + s.PerformSubType + " owner=" + s.OwnerID + " rule=" + (rule?.Id ?? "-") +
            " dual=" + (DualWield.Active ? 1 : 0) + " n=" + _probes + "/" + ProbeMax);
    }

    // ---- G (魂坠) ------------------------------------------------------------------------------------------------------

    private static void TickS8(float now, int frame)
    {
        // C1: the G handler reaches S8Manager.OnDown only in a season-8 run (WarCache.SeasonNum, static 0xF0) - the
        // singleton can still hold a 魂坠 skill from an earlier S8 run.
        if (global::WarCache.SeasonNum != SeasonS8) { SkipS8("not-s8-run"); return; }
        var mgr = global::S8Manager.Instance;
        if (mgr == null) { SkipS8("no-s8"); return; }
        var skill = mgr.BaseSkill;
        if (skill == null) { SkipS8("no-s8-skill"); return; }
        var unit = mgr.GetCurSkillUnit();
        if (unit == null) { SkipS8("no-pendant"); return; }
        S8Rule rule = null;
        foreach (var r in S8Rules) if (r.ItemSid == unit.sid) { rule = r; break; }
        ProbeS8(mgr, skill, unit, rule);
        if (rule == null) { SkipS8("unadapted"); return; }
        if (!rule.On()) { SkipS8(rule.Id + "-off"); return; }
        if (mgr.AutoRelease) { SkipS8("game-auto-release"); return; }   // C4/C5: the game refuses a manual cast then
        if (now < _s8NextAt) return;

        string why = S8Shared(skill, unit, out int energy, out int cost) ?? rule.Block(unit);
        if (why != null) { SkipS8(why); return; }

        _skipS8 = null;
        float before = skill.LastAttTime;
        mgr.OnDown();                                                           // C3 -> ASS8Skill.OnDown -> TriggerSkill
        float after = skill.LastAttTime;
        bool cast = after != before;                                            // C5: LastAttTime = Time.time on a cast
        _upS8 = new Pending { Down = true, Frame = frame, At = now, Epoch = _epoch };
        _s8NextAt = now + (cast ? S8GapS : S8RetryS);
        if (cast) _casts++;
        LogCast("s8 " + rule.Id + " item=" + unit.sid + " skill=" + skill.PerformSID + " energy=" + energy + "/" + cost +
                " cd=" + skill.PerformCD.ToString("F2") + " last=" + before.ToString("F2") + "->" + after.ToString("F2") +
                (cast ? " cast" : " no-cast retry=" + S8RetryS.ToString("F0") + "s"));
    }

    /// <summary>C3-C7: the game's own 魂坠 test (ASS8Skill.UpdateCondition / S8Manager.OnDown / TriggerSkill).</summary>
    private static string S8Shared(global::ASS8Skill skill, global::S8ThirdUnit unit, out int energy, out int cost)
    {
        energy = cost = -1;
        int hero = HeroId();
        if (global::StateManager.HasStateSID(hero, StateS8Swap)) return "state-" + StateS8Swap;
        if (!(Time.time - skill.LastAttTime > skill.PerformCD)) return "perform-cd";
        var cd = global::CoolDownManager.Get;
        if (cd == null) return "no-cd-manager";
        if (cd.GetCtrlCD(skill.PerformSID, 0) > 0f) return "ctrl-cd";
        if (cd.GetCD(hero, skill.PerformSID, 0) > 0f) return "cd";
        if (global::ForbidManager.IsForbidBySkill(skill.OwnerID, skill.PerformSID, skill.PerformID)) return "forbid";
        var attr = unit.attrDict;
        if (attr == null || !attr.TryGetValue("Energy", out energy) || !attr.TryGetValue("EnergyCost", out cost))
            return "energy-unknown";
        if (energy < cost && !global::StateManager.HasStateSID(hero, StateS8Free)) return "energy";
        return null;
    }

    private static void ProbeS8(global::S8Manager mgr, global::ASS8Skill skill, global::S8ThirdUnit unit, S8Rule rule)
    {
        if (_probeEpochS8 == _epoch || _probes >= ProbeMax) return;
        _probeEpochS8 = _epoch;
        _probes++;
        int e = -1, c = -1;
        try { var a = unit.attrDict; if (a != null) { a.TryGetValue("Energy", out e); a.TryGetValue("EnergyCost", out c); } } catch { }
        Plugin.Heartbeat("AUTO_SKILL_PROBE", "s8 item=" + unit.sid + " unitId=" + unit.id + " skill=" + skill.PerformSID +
            " pf=" + skill.PerformID + " cd=" + skill.PerformCD.ToString("F2") + " energy=" + e + "/" + c +
            " gameAuto=" + (mgr.AutoRelease ? 1 : 0) + " unitAuto=" + (unit.AutoSkill ? 1 : 0) +
            " rule=" + (rule?.Id ?? "-") + " n=" + _probes + "/" + ProbeMax);
    }

    // ---- the "up" half ------------------------------------------------------------------------------------------------

    private static bool Due(Pending p, int frame, float now) => p.Down && frame - p.Frame >= UpFrames && now - p.At >= UpSeconds;

    private static void UpAll(string reason)
    {
        if (_upCareer.Down) Up(Slot.Career, reason);
        if (_upS8.Down) Up(Slot.S8, reason);
    }

    /// <summary>The key-up path of a cast (C9 / C2). Same level only; a stale one is dropped.</summary>
    private static void Up(Slot slot, string reason)
    {
        Pending p = slot == Slot.Career ? _upCareer : _upS8;
        if (slot == Slot.Career) Drop(ref _upCareer); else Drop(ref _upS8);
        if (!p.Down || p.Epoch != Plugin.LevelEpoch || !Plugin.InLevel) return;
        try
        {
            if (slot == Slot.Career) global::WarPanelManager.instance?.OnButtonUpActiveSkills();
            else global::S8Manager.Instance?.OnUp();
            if (reason != "tap") Plugin.Heartbeat("AUTO_SKILL", "up slot=" + slot + " reason=" + reason);
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("AUTO_SKILL_ERR", "up " + slot + " " + e.GetType().Name + ": " + e.Message, 5.0); }
    }

    private static void Drop(ref Pending p) { p = default; }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static int HeroId()
    {
        try { return global::HeroCtrlMgr.GetHeroID(); } catch { return 0; }
    }

    private static bool HeroPos(out Vector3 pos)
    {
        pos = default;
        try
        {
            var t = global::HeroCtrlMgr.HeroObj?.gameTrans;
            if (t == null) return false;
            pos = t.position;
            return true;
        }
        catch { return false; }
    }

    private static void SkipCareer(string why) => Skip(ref _skipCareer, "career", why);
    private static void SkipS8(string why) => Skip(ref _skipS8, "s8", why);

    /// <summary>Why a slot does not cast - one line when the reason changes (the tag's 6/s cap counts the rest).</summary>
    private static void Skip(ref string last, string slot, string why)
    {
        if (last == why) return;
        last = why;
        Plugin.Heartbeat("AUTO_SKILL_SKIP", slot + " " + why);
    }

    private static void LogCast(string text)
    {
        if (_castLogs >= CastLogMax) return;
        _castLogs++;
        Plugin.Heartbeat("AUTO_SKILL_CAST", text + " n=" + _castLogs + "/" + CastLogMax);
    }
}

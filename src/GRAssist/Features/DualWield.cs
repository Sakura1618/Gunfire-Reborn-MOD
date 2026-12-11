using System;
using System.Collections.Generic;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.37.5 — 獒乌「精英双持」 (career skill 1301), docs/evidence/dual-wield-evidence.md. Read-only.
///
/// While dual wielding the game fires ONE gun per key: 开火 (left button) and 武器技能 (right button by default) each
/// fire one of the two guns, and the 双持开火模式 setting (默认 / 反转) only swaps which key fires which gun
/// (WeaponShotBaseLogic.SingleStartFire / SingleStartSecondaryFire, evidence D9-D12). Outside the dual wield the right
/// button opens the sight / runs the weapon skill (D10). The one predicate both key handlers test is
/// <c>OCPlayerBase.DeputyWeaponID != 0</c> (D8, D10), read here the same way the game does:
/// <c>HeroCtrlMgr.HeroObj</c> (static 0x38; 0x30 in 25979701) → <c>NewPlayerObject.PlayerCom</c> (0x130) → <c>DeputyWeaponID</c> (0x44) /
/// <c>DeputyWeaponSID</c> (0x48). <c>DeputyWeaponID</c> is an ITEM id (D14), the numbering <c>CSkillBase.Weapon</c> uses.
///
/// Probes (log only): <c>DUAL_WIELD on|off</c> on every change (with <c>HeroEquipWeapon.IsDoubleShoot</c> as the
/// cross-check), <c>DUAL_SHOT</c> for the first shot of each weapon of each dual wield (session cap
/// <see cref="ShotLogMax"/>).
/// </summary>
internal static class DualWield
{
    private const int ShotLogMax = 20;

    private static int _frame = -1;
    private static bool _active;
    private static int _depId, _depSid;
    private static int _logged = -1;                 // the state the last DUAL_WIELD line reported (-1: none yet)
    private static int _shotLogs;
    private static readonly HashSet<int> _shotItems = new();   // weapons already logged in this dual wield

    /// <summary>The hero is dual wielding (<c>DeputyWeaponID != 0</c>), sampled once per frame; false outside a level.</summary>
    public static bool Active { get { Sample(); return _active; } }

    /// <summary>The off-hand gun's item id (0 when not dual wielding).</summary>
    public static int DeputyId { get { Sample(); return _depId; } }

    /// <summary>Sample now and log a change; the trigger calls it every tick so the on/off lines are timely.</summary>
    public static void Tick() => Sample();

    private static void Sample()
    {
        int f = Time.frameCount;
        if (f == _frame) return;
        _frame = f;
        bool on = false;
        int id = 0, sid = 0;
        try
        {
            if (Plugin.InLevel)
            {
                var pc = global::HeroCtrlMgr.HeroObj?.PlayerCom;
                if (pc != null)
                {
                    id = pc.DeputyWeaponID;
                    sid = pc.DeputyWeaponSID;
                    on = id != 0;
                }
            }
        }
        catch { on = false; id = 0; sid = 0; }
        _active = on;
        _depId = id;
        _depSid = sid;
        int state = on ? 1 : 0;
        if (state == _logged) return;
        bool first = _logged < 0;
        _logged = state;
        _shotItems.Clear();
        if (first && !on) return;   // the initial "not dual wielding" is not a change
        LogChange(on, id, sid);
    }

    private static void LogChange(bool on, int id, int sid)
    {
        try
        {
            int curId = 0, curSid = 0;
            string shoot = "?";
            try
            {
                var pc = global::HeroCtrlMgr.HeroObj?.PlayerCom;
                if (pc != null) { curId = pc.CurWeaponID; curSid = pc.CurWeaponSID; }
            }
            catch { }
            try { shoot = global::HeroEquipWeapon.IsDoubleShoot ? "1" : "0"; } catch { }
            Plugin.Heartbeat("DUAL_WIELD", (on ? "on" : "off") + " dep=" + id + " depSid=" + sid + " curId=" + curId +
                " curSid=" + curSid + " isDoubleShoot=" + shoot + (on && sid != 0 && sid == curSid ? " sameSid=1" : ""));
        }
        catch { }
    }

    /// <summary>
    /// The first shot of each weapon during one dual wield (<c>DUAL_SHOT</c>, session cap <see cref="ShotLogMax"/>):
    /// which item the cast carries (<c>CSkillBase.Weapon</c>), which hand that is, and the bullet speed 静默自瞄 used.
    /// Confirms evidence G5 / [OPEN] 4 (the off-hand cast carries <c>DeputyWeaponID</c>).
    /// </summary>
    public static void NoteShot(int item, int mainItem, float speed, string route)
    {
        try
        {
            if (_shotLogs >= ShotLogMax || !Active || !_shotItems.Add(item)) return;
            _shotLogs++;
            string hand = item == _depId ? "deputy" : item == mainItem ? "main" : "other";
            Plugin.Heartbeat("DUAL_SHOT", "weapon=" + item + " hand=" + hand + " dep=" + _depId + " main=" + mainItem +
                " speed=" + speed.ToString("F1") + " route=" + (route ?? "-") + " n=" + _shotLogs + "/" + ShotLogMax);
        }
        catch { }
    }
}

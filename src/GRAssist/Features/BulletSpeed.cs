using System;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.18.0 — the bullet-speed source for the PREDICTIVE lead (authority: docs/evidence/aim-esp-api-evidence.md
/// §3.1/§3.2). Two ranked routes, both read-only, every value sanity-checked and every read in try/catch so a
/// NaN/Inf can never reach the lead maths:
///
/// * **R1 (primary, exact)** — the speed of OUR OWN fired rays, cached by the <c>RayCastCartoon.EnableCtrl</c>
///   prefix in the (removed) direction probe (the 16-param overload takes the speed as its 7th argument,
///   `api-27663057:4815`, RVA 0x190FF10; it is the number the ray is advanced with at `CCartoonBase.m_speed`
///   +0x10C). v0.37.5: kept per weapon item, so a weapon switch needs no invalidation (see below); a weapon
///   that has not fired yet is answered by R2.
/// * **R2 (fallback / cross-check, weapon table)** — `HeroEquipWeapon.HeroObj` → `.PlayerCom` (0x130,
///   `OCPlayerBase`) → `.CurWeaponID` (**property**, its own list arithmetic is never re-implemented) →
///   `ItemManager.GetItemByID(id)` (RVA 0x11B8160) → `.SIProp` (0x28) → `.BulletSpeed` (property), plus
///   `Trajectory`/`BulletVerticalAcc` for the parabolic-weapon note (§3.3). Cached per weapon id and
///   re-read at most once a second.
///
/// **`HeroEquipWeapon.CurWeaponSid` is a SID and is NEVER fed to `GetItemByID`** — the `ItemDict` key is
/// `CurWeaponID`. Sanity rule (same as the evidence note): `0 &lt; v &lt; 1000` m/s; anything else is
/// "unknown" ⇒ 0 ⇒ the fixed `Aim/LeadMs` behaviour (today's). R1's speed is the live ray's own number, so
/// R2 is only a fallback/cross-check.
///
/// v0.37.5 (獒乌 精英双持, docs/evidence/dual-wield-evidence.md G3/G4): R1 is kept PER WEAPON ITEM
/// (<c>CSkillBase.Weapon</c>, the same item-id numbering as <c>CurWeaponID</c> / <c>DeputyWeaponID</c>). With one R1
/// keyed by the current SID, the two guns of a dual wield overwrote each other's speed. <see cref="ForItem"/> answers
/// any weapon item (the off-hand gun's shots in 静默自瞄).
/// </summary>
internal static class BulletSpeed
{
    private const float MinSpeed = 0f;      // strictly greater than this
    private const float MaxSpeed = 1000f;   // m/s sanity ceiling
    private const int ItemsMax = 16;        // a run holds a handful of weapons; cleared when this many are seen

    // ---- R1: our own fired rays (v0.27.0: the EnableCtrl prefix is gone; v0.34.0: fed again by 子弹追踪's
    // RayCastCartoon.HitTargetCtrl prefix - the live ray's own CCartoonBase.m_speed 0x10C, read on a new shot) ------
    // v0.37.5: one entry per weapon item (main thread only: the HitTargetCtrl prefix and the tick).
    private static readonly System.Collections.Generic.Dictionary<int, float> _r1 = new();
    private static int _epoch = -1, _itemFrame = -1, _currentItem;

    private static void CheckEpoch()
    {
        if (_epoch == Plugin.LevelEpoch) return;
        _epoch = Plugin.LevelEpoch;
        _itemFrame = -1;
        _currentItem = 0;
        _r1.Clear();
        _table.Clear();
        _r2Key = int.MinValue;
        _r2Next = _r2Speed = _r2Traj = _r2Vacc = 0f;
        _r2Item = -1;
    }

    /// <summary>
    /// v0.34.0 — R1 from the HitTargetCtrl prefix (BulletTracking): the speed our own ray is ACTUALLY advanced with
    /// (<c>HitTargetCtrl</c>: <c>pos += dir * m_speed * dt</c>). The caller already proved the cast is ours
    /// (NoSpreadGate.IsLocal), so no owner test is repeated. Read only.
    /// v0.37.5: recorded under the ray's own weapon item (<c>CSkillBase.Weapon</c> 0xB0); a cast without a weapon
    /// (item 0) is not a weapon speed and is ignored.
    /// </summary>
    public static void NoteLocalRay(object skill, float speed)
    {
        try
        {
            CheckEpoch();
            if (!Known(speed)) return;
            int item = ItemOf(skill);
            if (item <= 0) return;
            bool fresh = !_r1.ContainsKey(item);
            if (fresh && _r1.Count >= ItemsMax) _r1.Clear();
            _r1[item] = speed;
            if (fresh && _itemLogs < ItemLogMax)
            {
                _itemLogs++;
                // v0.37.5 probe: proves the cast's item id is the numbering CurWeaponID / DeputyWeaponID use (main=, dep=)
                Plugin.Heartbeat("SHOT_ITEM", "item=" + item + " speed=" + speed.ToString("F1") + " main=" + MainItem +
                    " dep=" + DualWield.DeputyId + " n=" + _itemLogs + "/" + ItemLogMax);
            }
        }
        catch { }
    }

    private const int ItemLogMax = 20;
    private static int _itemLogs;

    /// <summary>v0.37.5: the weapon item a cast belongs to (<c>CSkillBase.Weapon</c> 0xB0, api-27663057:4598), 0 when
    /// unknown.</summary>
    internal static int ItemOf(object skill)
    {
        try { return skill is global::SkillBolt.CSkillBase s ? s.Weapon : 0; } catch { return 0; }
    }

    /// <summary>v0.37.5: the current weapon item R2 last resolved (0 before the first resolve / no weapon).</summary>
    internal static int MainItem => CurrentWeaponId();

    // ---- v0.37.5: any weapon item (the off-hand gun of a dual wield) ------------------------------------------------
    private static readonly System.Collections.Generic.Dictionary<int, (float speed, float next)> _table = new();

    /// <summary>
    /// v0.37.5 — the bullet speed of weapon item <paramref name="item"/>: R1 (its own last ray) when known, else the
    /// weapon table (<c>ItemManager.GetItemByID(item).SIProp.BulletSpeed</c>, cached per item, re-read at most once a
    /// second). 0 = unknown; <paramref name="route"/> is "r1", "r2" or "-".
    /// </summary>
    public static float ForItem(int item, out string route)
    {
        route = "-";
        try
        {
            CheckEpoch();
            if (item <= 0) return 0f;
            if (_r1.TryGetValue(item, out float v) && Known(v)) { route = "r1"; return v; }
            float now = Time.realtimeSinceStartup;
            if (!_table.TryGetValue(item, out var e) || now >= e.next)
            {
                float t = 0f;
                var prop = global::Item.ItemManager.GetItemByID(item)?.SIProp;
                if (prop != null) t = prop.BulletSpeed;
                if (!Known(t)) t = 0f;
                if (_table.Count >= ItemsMax && !_table.ContainsKey(item)) _table.Clear();
                e = (t, now + 1f);
                _table[item] = e;
            }
            if (Known(e.speed)) route = "r2";
            return e.speed;
        }
        catch { return 0f; }
    }

    // ---- R2: the weapon-table lookup, cached per weapon id -------------------------------------------
    private static int _r2Key = int.MinValue;
    private static float _r2Speed, _r2Traj, _r2Vacc, _r2Next;
    private static int _r2Item;

    /// <summary>The sanity rule of the evidence note: a finite speed inside (0, 1000) m/s.</summary>
    public static bool Known(float v) =>
        !float.IsNaN(v) && !float.IsInfinity(v) && v > MinSpeed && v < MaxSpeed;

    /// <summary>
    /// v0.18.0 — resolve the bullet speed: R1 (live, exact) then R2 (weapon table).
    /// <paramref name="route"/> names the route that ANSWERED ("r1"/"r2"); when both fail it is "r2" (the last
    /// route tried) and the speed is 0 — the caller then keeps the fixed `Aim/LeadMs` behaviour.
    /// The weapon table is consulted on EVERY resolve (it is cached per weapon id and re-read at most once a
    /// second) because it also supplies the parabolic-weapon flags, which must be known even when R1 answers
    /// the speed, and because its value is the R1-vs-R2 cross-check of the `AIM_LEAD` line.
    /// </summary>
    public static float Resolve(out string route, out int weaponSid, out int itemId, out float traj,
                                out float vacc, out float table)
    {
        route = "r2";
        itemId = -1;
        traj = 0f;
        vacc = 0f;
        table = 0f;
        weaponSid = -1;
        try
        {
            CheckEpoch();
            weaponSid = CurrentSid();
            table = R2(out itemId, out traj, out vacc);
            // v0.37.5: the current weapon's OWN R1 (per item) - another gun's rays (dual wield, a weapon switch) never
            // answer for it.
            if (_r1.TryGetValue(MainItem, out float v) && Known(v)) { route = "r1"; return v; }
            if (Known(table)) return table;
            itemId = -1; traj = 0f; vacc = 0f;
            return 0f;
        }
        catch
        {
            itemId = -1; traj = 0f; vacc = 0f; table = 0f;
            return 0f;
        }
    }

    // ---- routes ---------------------------------------------------------------------------------------

    /// <summary>`HeroEquipWeapon.CurWeaponSid` (static int, api-27663057:1418) — the weapon-change key.</summary>
    private static int CurrentSid()
    {
        try { return global::HeroEquipWeapon.CurWeaponSid; } catch { return -1; }
    }

    /// <summary>
    /// `HeroCtrlMgr.HeroObj` → `.PlayerCom` (0x130, `OCPlayerBase`) → `.CurWeaponID` (property,
    /// `api-27663057:2679` / RVA 0x175E680). The property is CALLED; its `PlayerProp.CurWeapon` list arithmetic is
    /// deliberately not re-implemented (the evidence note could not reduce it either).
    /// </summary>
    internal static int CurrentWeaponId()
    {
        CheckEpoch();
        int frame = Time.frameCount;
        if (frame == _itemFrame) return _currentItem;
        _itemFrame = frame;
        try { _currentItem = global::HeroCtrlMgr.HeroObj?.PlayerCom?.CurWeaponID ?? 0; }
        catch { _currentItem = 0; }
        return _currentItem;
    }

    /// <summary>
    /// R2 — `ItemManager.GetItemByID(weaponId)` → `ItemObject.SIProp` (0x28) → `NewItemProp.BulletSpeed`.
    /// Cached per weapon id and re-checked at most once a second (a weapon's prop object is mutated in place,
    /// so the cache is short-lived on purpose).
    /// </summary>
    private static float R2(out int itemId, out float traj, out float vacc)
    {
        itemId = -1; traj = 0f; vacc = 0f;
        try
        {
            float now = Time.realtimeSinceStartup;
            int wid = CurrentWeaponId();
            if (wid > 0 && wid == _r2Key && now < _r2Next)
            {
                itemId = _r2Item; traj = _r2Traj; vacc = _r2Vacc;
                return _r2Speed;
            }

            float v = 0f;
            if (wid > 0)
            {
                var prop = global::Item.ItemManager.GetItemByID(wid)?.SIProp;
                if (prop != null)
                {
                    v = prop.BulletSpeed;
                    traj = prop.Trajectory;
                    vacc = prop.BulletVerticalAcc;
                    itemId = wid;
                }
            }
            if (!Known(v)) { v = 0f; traj = 0f; vacc = 0f; itemId = -1; }

            _r2Key = wid; _r2Speed = v; _r2Traj = traj; _r2Vacc = vacc; _r2Item = itemId; _r2Next = now + 1f;
            return v;
        }
        catch { return 0f; }
    }
}

using System;
using UnityEngine;

namespace GRAssist;

/// <summary>The two attackable crystal shapes from the Zhulong encounter, build 27663057.
/// See docs/evidence/zhulong-targets-evidence.md. Does not reclassify the broader
/// obstacle or summon families and never turns an ordinary pillar into a target.</summary>
internal static class ZhuLongTargets
{
    internal const string Arena = "1050101";
    internal const int AttackPoint = 7066, Core = 7065;
    private const int PillarSid = 1243;

    internal enum Kind : byte { None, Core, Point }
    internal static bool Active => Eff.Auto && Plugin.InLevel && Plugin.FrameScene() == Arena;
    internal static bool Matches(NewPlayerObject obj, Kind expected)
    {
        if (expected == Kind.None) return true;
        return Classify(obj) == expected;
    }

    internal static bool Shape(int shape) => shape == AttackPoint || shape == Core;

    internal static bool IsPillar(NewPlayerObject obj) => obj.SID == PillarSid;

    // Keep scan counts separate from shot logs. This is a value type so no collection
    // or string is allocated per scan. Failures are reported by the first failed gate.
    internal struct Scan
    {
        internal int Buildings, Crystals, Stale, Immune, NoOwner, Inactive, NoPoint, Outside, Eligible, Blocked, Budget;
        internal string FirstSkip;

        internal void Skip(string reason)
        {
            FirstSkip ??= reason;
            switch (reason)
            {
                case "stale": Stale++; break;
                case "locked": case "protected": case "immune": Immune++; break;
                case "owner": NoOwner++; break;
                case "aim": NoPoint++; break;
                case "range": case "cone": Outside++; break;
                default: Inactive++; break;
            }
        }
    }

    internal static Kind Classify(NewPlayerObject obj) => Classify(obj, out _);

    // A valid point beats the core, which beats a regular monster. The dictionary
    // identifies the current instance even when the build list still holds an old one.
    internal static Kind Classify(NewPlayerObject obj, out string rejected)
    {
        rejected = "stale";
        try
        {
            if (!Active || obj == null || !GameApi.Alive(obj) || !Shape(obj.Shape)) return Kind.None;
            int id = obj.ObjectID;
            var dict = NewPlayerManager.PlayerDict;
            if (id <= 0 || dict == null || !dict.TryGetValue(id, out var current) ||
                current == null || GameApi.Ptr(current) != GameApi.Ptr(obj)) return Kind.None;
            rejected = "inactive";
            if (obj.IsHide || obj.goprop == null || !obj.goprop.IsLive) return Kind.None;
            var prop = obj.playerProp;
            var root = obj.gameTrans;
            if (prop == null || prop.Dead != 0 || root == null || !root.gameObject.activeInHierarchy)
                return Kind.None;
            rejected = "immune";
            if ((prop.FightMark & 1) != 0) return Kind.None;
            rejected = "locked";
            if (!ZhuLongBossManager.IsCoreEnergyTarget(obj) || NewPlayerManager.IsLockBlocked(id))
                return Kind.None;
            rejected = "hp";
            if (obj.Shape == Core)
            {
                if (prop.HP <= 0) return Kind.None;
                rejected = "protected";
                if (NewPlayerManager.GetCoreEnergyAttackPointCountByOwner(id) > 0) return Kind.None;
                rejected = null;
                return Kind.Core;
            }

            // CountAliveAttackPoints uses IsLive and Owner. A live hit counter can
            // legitimately have no monster health bar.
            if (prop.HPMax > 0 && prop.HP <= 0) return Kind.None;
            rejected = "owner";
            int owner = prop.Owner;
            if (owner <= 0 || owner == id || !dict.TryGetValue(owner, out var pillar) ||
                pillar == null || !GameApi.Alive(pillar) || pillar.ObjectID != owner ||
                (!IsPillar(pillar) && pillar.Shape != Core) || pillar.goprop == null || !pillar.goprop.IsLive)
                return Kind.None;
            rejected = null;
            return Kind.Point;
        }
        catch { rejected = "unreadable"; return Kind.None; }
    }

    // Use the active shot collider, not the support column or the beam to the pillar.
    internal static bool AimAt(NewPlayerObject obj, Kind kind, float now, out Vector3 point,
                                out AimAnchor anchor, out string part)
    {
        point = default;
        anchor = default;
        part = "-";
        if (kind == Kind.None) return false;
        try
        {
            var root = obj.gameTrans;
            if (root == null) return false;
            var zones = HitZones.Get(root, now);
            if (zones != null && TryCollider(zones.Weak, out point, out anchor))
            { part = "weak-crystal"; return true; }
            if (zones != null && TryCollider(zones.Body, out point, out anchor))
            { part = "crystal-body"; return true; }

            // The two visible variants are selected by the encounter at spawn. Never
            // use the long beam transform as the point or assume a humanoid head height.
            Transform aim = null;
            if (kind == Kind.Point)
            {
                try
                {
                    var node = root.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<global::ZhuLongAttackPoint>())
                        ?.TryCast<global::ZhuLongAttackPoint>();
                    if (node != null)
                    {
                        var a = node.m_weakness01;
                        var b = node.m_weakness02;
                        if (a != null && a.gameObject.activeInHierarchy) aim = a;
                        else if (b != null && b.gameObject.activeInHierarchy) aim = b;
                    }
                }
                catch { } // An unavailable optional model component still permits the entity centre.
            }
            if (aim == null) aim = obj.centerPointTrans;
            if (aim == null || !aim.gameObject.activeInHierarchy) aim = root;
            if (aim == null || !aim.gameObject.activeInHierarchy) return false;
            point = aim.position;
            anchor = AimAnchor.At(aim, Vector3.zero);
            part = "crystal-center";
            return Ballistics.Finite(point) && anchor.Has;
        }
        catch { return false; }
    }

    private static bool TryCollider(System.Collections.Generic.List<Collider> list,
                                    out Vector3 point, out AimAnchor anchor)
    {
        point = default;
        anchor = default;
        for (int i = 0; i < list.Count; i++)
        {
            var col = list[i];
            if (!HitZones.Live(col)) continue;
            var tr = col.transform;
            var center = col.bounds.center;
            if (tr == null || !Ballistics.Finite(center)) continue;
            var local = tr.InverseTransformPoint(center);
            if (!Ballistics.Finite(local)) continue;
            point = center;
            anchor = AimAnchor.Offset(tr, local, Vector3.zero);
            return true;
        }
        return false;
    }
}

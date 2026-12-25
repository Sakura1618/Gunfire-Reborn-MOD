using System;
using System.Collections.Generic;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.35.0 — the bullet-hittable colliders of one enemy, split by what a hit on them is worth
/// (<see cref="HitZoneTags"/>). Evidence: docs/evidence/absorb-weakspot-shield-evidence.md §3.4 / §4.
///
/// Why: the game classifies a hit by the TAG of the collider the bullet met (<c>CTCalHitInfo</c> → <c>IsWeakHit</c>),
/// while the aim used <c>OCBodyPart.GetWeakTrans</c> (one tag only, <c>centerPointTrans</c> when absent) and then any
/// bone named "head" - wrong for a boss whose weak collider is elsewhere or tagged differently. A held shield is a
/// collider of the same monster, which the line of sight used to count as "the target" (the user's
/// 「自瞄会强锁怪的弱点，但实际上子弹只能打到盾牌上」).
///
/// Cost discipline (v0.34.1 lesson: every game-heap allocation feeds the game's GC): an entity is re-scanned at most
/// every <see cref="ScanTtl"/> (one IL2CPP array per scan). Re-check tags on each scan, including when a
/// phase change reuses an existing collider. Standalone ray hits use the same bounded time window.
/// </summary>
internal static class HitZones
{
    /// <summary><c>Layer.Mask.RayCastCartoonMask</c> (api-27663057:1688) - the layers our bullets can hit.</summary>
    private const int BulletMask = unchecked((int)0xC0011801);
    private const float ScanTtl = 1.5f;
    private const int MaxPer = 6, MaxEntries = 96, MaxZones = 4096;

    internal sealed class Entry
    {
        public IntPtr RootPtr;
        public float Next;
        /// <summary>Weak colliders, first-choice (<see cref="HitZone.Weak"/>) before second-choice.</summary>
        public readonly List<Collider> Weak = new(MaxPer);
        public readonly List<HitZone> WeakZone = new(MaxPer);
        /// <summary>Plain body colliders (shield / hard excluded) - the exposed-part fallback.</summary>
        public readonly List<Collider> Body = new(MaxPer);
        /// <summary>Every bullet-hittable collider of the entity at the last scan (exact ownership test).</summary>
        public readonly HashSet<IntPtr> All = new();
        public int Shields;
    }

    private readonly struct ZoneInfo
    {
        public readonly HitZone Zone;
        public readonly string Tag;
        public readonly float Next;
        public ZoneInfo(HitZone z, string tag, float next) { Zone = z; Tag = tag; Next = next; }
    }

    private static readonly Dictionary<IntPtr, Entry> _entries = new();
    private static readonly Dictionary<IntPtr, ZoneInfo> _zones = new();
    private static int _epoch = -1;
    private static int _scans, _tagReads;

    /// <summary>Scans performed / tag strings read since load (AIM_COST evidence).</summary>
    internal static int Scans => _scans;
    internal static int TagReads => _tagReads;

    private static void EpochCheck()
    {
        if (_epoch == Plugin.LevelEpoch) return;
        _epoch = Plugin.LevelEpoch;
        _entries.Clear();
        _zones.Clear();
    }

    /// <summary>The entity's zones, re-scanned when older than <see cref="ScanTtl"/>. Null when the root is gone.</summary>
    public static Entry Get(Transform root, float now)
    {
        EpochCheck();
        IntPtr rp = GameApi.Ptr(root);
        if (rp == IntPtr.Zero || !GameApi.Alive(root)) return null;
        if (_entries.TryGetValue(rp, out var e) && now < e.Next) return e;
        if (e == null)
        {
            if (_entries.Count >= MaxEntries) _entries.Clear();
            e = new Entry { RootPtr = rp };
            _entries[rp] = e;
        }
        Scan(root, e, now);
        e.Next = now + ScanTtl;
        return e;
    }

    /// <summary>The cached zones of a root without scanning (the LOS ray's ownership test). Null = not scanned.</summary>
    public static Entry Peek(Transform root)
    {
        EpochCheck();
        IntPtr rp = GameApi.Ptr(root);
        return rp != IntPtr.Zero && _entries.TryGetValue(rp, out var e) ? e : null;
    }

    private static void Scan(Transform root, Entry e, float now)
    {
        using var timing = CombatPerf.Measure(CombatPerf.Area.ZoneScan);
        _scans++;
        e.Weak.Clear(); e.WeakZone.Clear(); e.Body.Clear(); e.All.Clear(); e.Shields = 0;
        try
        {
            var cols = root.GetComponentsInChildren<Collider>();
            if (cols == null) return;
            int alt = 0;   // second-choice weak colliders are appended after every first-choice one
            for (int i = 0; i < cols.Length; i++)
            {
                var c = cols[i];
                if (c == null) continue;
                try
                {
                    if (!c.enabled) continue;
                    var go = c.gameObject;
                    if (go == null || (BulletMask & (1 << go.layer)) == 0) continue;
                    IntPtr cp = c.Pointer;
                    e.All.Add(cp);
                    switch (ReadZone(c, cp, now))
                    {
                        case HitZone.Weak:
                            if (e.Weak.Count - alt < MaxPer) { e.Weak.Insert(e.Weak.Count - alt, c); e.WeakZone.Insert(e.WeakZone.Count - alt, HitZone.Weak); }
                            break;
                        case HitZone.WeakAlt:
                            if (alt < MaxPer) { e.Weak.Add(c); e.WeakZone.Add(HitZone.WeakAlt); alt++; }
                            break;
                        case HitZone.Shield:
                            e.Shields++;
                            break;
                        case HitZone.Body:
                            if (e.Body.Count < MaxPer) e.Body.Add(c);
                            break;
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>The zone of any collider (enemy or world), refreshing its tag on expiry.</summary>
    public static HitZone ZoneOf(Collider c)
    {
        if (c == null) return HitZone.Body;
        EpochCheck();
        try
        {
            var ptr = c.Pointer;
            float now = Time.realtimeSinceStartup;
            return _zones.TryGetValue(ptr, out var z) && now < z.Next ? z.Zone : ReadZone(c, ptr, now);
        }
        catch { return HitZone.Body; }
    }

    /// <summary>The tag behind <see cref="ZoneOf"/> (log text; "?" when the collider was never classified).</summary>
    public static string TagOf(Collider c)
    {
        try { return c != null && _zones.TryGetValue(c.Pointer, out var z) ? z.Tag : "?"; } catch { return "?"; }
    }

    private static HitZone ReadZone(Collider c, IntPtr cp, float now)
    {
        string tag = null;
        try { tag = c.tag; } catch { }
        _tagReads++;
        var zone = HitZoneTags.Of(tag);
        if (_zones.Count >= MaxZones) _zones.Clear();
        _zones[cp] = new ZoneInfo(zone, tag ?? "?", now + ScanTtl);
        return zone;
    }

    /// <summary>The collider is still a live, enabled, active hit box (cheap per-use check of a cached entry).</summary>
    public static bool Live(Collider c)
    {
        try { return c != null && GameApi.Alive(c) && c.enabled && c.gameObject.activeInHierarchy; }
        catch { return false; }
    }
}

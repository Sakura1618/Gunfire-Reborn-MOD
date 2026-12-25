using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.19.0 — 掉落物吸取范围 (user: 「增加一个掉落物吸取范围…游戏本身有吸取，改它的范围，GUI 提供可调整的距离」).
///
/// The knob is <c>OCDrop.OCDropBase.AutoPickRange</c> (public float, offset 0x80, api-27663057:2413), the radius
/// the game's own magnet loop compares against (<c>Vector3.Distance(player, drop) &lt;= AutoPickRange</c>).
/// <c>DropManager.AutoPickUpUpdate</c> (0xC2D550) reads the radius each pass, after updating guidance.
/// The original radius is set at spawn. A config value of 0 keeps the game's value for each drop.
///
/// The iteration is supplied by the game: the postfix rides <c>OCDrop.OCDropBase.UpdateGuidanceEffect(Transform)</c>
/// (RVA 0xFEA980, unique). Build 27663057 calls it from the merged <c>AutoPickUpUpdate</c> loop.
/// The guidance argument can be a summon transform. The distance sample uses the local hero's position.
/// See docs/evidence/build-27663057-evidence.md.
///
/// The game's rule that WEAPONS are never auto-picked stays intact by construction: only <c>OCDropNormal</c>
/// (+ its subclasses) ever registers with <c>DropManager.AddAutoPickItem</c> (0xC2CE30, one call site, guarded
/// by <c>IsAutoOP</c>), so <c>OCDropEquip</c>/<c>OCDropMagicWand</c> can never reach the distance test - a wider
/// radius cannot change that.
///
/// Revert: every drop's ORIGINAL radius is captured the first time we see it and restored on feature off /
/// level change (<see cref="Plugin.LevelEpoch"/>) / hero death (<see cref="Extra.HeroDead"/>) / eviction from
/// our own map, and NEVER written back while the drop's <c>gameTrans</c> is null (it was picked up/destroyed).
/// </summary>
internal static class PickupRange
{
    private const int Cap = 512;             // our own map's bound (one entry per live drop)
    private const float MinWrite = 0.01f;    // only write when the value actually differs
    private const float MaxRange = 50f;      // the config's slider bound

    private sealed class Drop
    {
        public global::OCDrop.OCDropBase Inst;   // the OCDropBase proxy we wrote through
        public int Id, LastFrame;
        public float Orig, LastWrite;
        public bool Written;                   // the game's own value, captured before our first write
    }

    private static bool _patched;
    private static volatile bool _on;        // cached gate (refreshed once per frame by Tick)
    private static float _want;              // the wanted radius in metres (0 = feature inactive)
    private static int _epoch = -1;
    private static bool _applyLogged;

    private static readonly Dictionary<int, Drop> _drops = new();
    private static readonly Queue<Drop> _fifo = new();
    private static readonly List<int> _retired = new();   // eviction order for the Cap

    private static int _measureFrame = -1;   // the ONE frame per second we sample distances on
    private static readonly HashSet<int> _sampled = new();   // the ids already sampled in that frame
    private static Vector3? _measureOrigin;
    private static int _widened;             // drops beyond their own radius but inside ours (last sample)
    private static float _readback;          // the last value we read back off a drop
    private static int _seen, _writes;       // per-second counters
    private static long _nextState;
    private static long _nextErr;

    /// <summary>
    /// v0.19.0: bind the postfix. Name + EXACT parameter types (<c>Transform</c>) so no overload and no folded
    /// stub address can be detoured (HookGuard, v0.18.1 rule); the resolved RVA is logged as evidence.
    /// </summary>
    public static void Patch()
    {
        try
        {
            var t = GameApi.T("OCDrop.OCDropBase");
            var m = HookGuard.Resolve(t, "UpdateGuidanceEffect", "Transform");
            if (m == null)
            {
                Plugin.Heartbeat("PICKUP_PATCH", "0/1 OCDrop.OCDropBase.UpdateGuidanceEffect/1 not found (no bind)");
                return;
            }
            var why = HookGuard.Reject(m, "OCDrop.OCDropBase.UpdateGuidanceEffect/1", "PICKUP_PATCH");
            if (why != null)
            {
                Plugin.Heartbeat("PICKUP_PATCH", "0/1 OCDrop.OCDropBase.UpdateGuidanceEffect/1 skipped: " + why);
                return;
            }
            if (!HookGuard.Claim(m, "gra.assist.pickup"))
            {
                _patched = false;
                Plugin.Heartbeat("PICKUP_PATCH", "0/1 OCDrop.OCDropBase.UpdateGuidanceEffect/1 already patched by " +
                    (HookGuard.OwnerOf(m) ?? "?"));
                return;
            }
            var harmony = new Harmony("gra.assist.pickup");
            var post = new HarmonyMethod(typeof(PickupRange).GetMethod(nameof(UpdateGuidanceEffectPost),
                BindingFlags.Static | BindingFlags.NonPublic));
            harmony.Patch(m, postfix: post);
            _patched = true;
            Plugin.Heartbeat("PICKUP_PATCH",
                "1/1 OCDrop.OCDropBase.UpdateGuidanceEffect/1(post)[rva=" + HookGuard.RvaText(m) + "]");
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("PICKUP_PATCH", "err " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>
    /// v0.19.0: the once-per-frame gate + revert + the 1/s evidence line (called from Plugin.Drive, i.e. only
    /// after GameReady). The per-drop body below therefore only has to test one cached bool.
    /// </summary>
    public static void Tick()
    {
        try
        {
            float want = 0f;
            string reason = "off";
            if (!Settings.Enabled.Value) reason = "master-off";
            else if (!Settings.PickupEnabled.Value) reason = "off";
            else if (!Plugin.InLevel) reason = "not-in-level";
            else if (Extra.HeroDead) reason = "dead";
            else
            {
                want = Mathf.Clamp(Settings.PickupRange.Value, 0f, MaxRange);
                if (!float.IsFinite(want) || want <= 0f) { want = 0f; reason = "zero"; }   // 0 = keep the game's own per-item value
            }

            // a scene/level change (or the first frame) invalidates every drop we track
            if (Plugin.LevelEpoch != _epoch)
            {
                if (_epoch >= 0) ClearState(); // Never write through an old scene's pooled objects.
                _epoch = Plugin.LevelEpoch;
            }

            if (want <= 0f)
            {
                if (_drops.Count > 0) RevertAll(reason);
                _on = false;
                _want = 0f;
                return;
            }

            _want = want;
            _on = true;

            long now = Environment.TickCount64;
            if (now < _nextState) return;
            _nextState = now + 1000;
            Plugin.Heartbeat("PICKUP", "readback=" + _readback.ToString("F1") + " widened=" + _widened +
                " want=" + want.ToString("F1") + " seen=" + _seen + " wrote=" + _writes +
                " tracked=" + _drops.Count);
            _widened = 0; _seen = 0; _writes = 0;
            _sampled.Clear();
            _measureOrigin = null;
            _measureFrame = Time.frameCount + 1;   // sample the distances on exactly one frame per second
            SweepDead();
        }
        catch (Exception e) { Err(e); }
    }

    /// <summary>
    /// The per-drop, per-frame body. Cheap by construction: one cached bool when the feature is off, then one
    /// interop read of <c>AutoPickRange</c> and a write only when it differs from the wanted value.
    /// </summary>
    private static void UpdateGuidanceEffectPost(object __instance)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("pickup"); return; }   // v0.36.1: pass-through during our direct game call
        try
        {
            if (!_patched || !_on || _epoch != Plugin.LevelEpoch || !Plugin.InLevel ||
                !Settings.Enabled.Value || __instance == null) return;
            float want = _want;
            if (want <= 0f) return;
            // Typed interop access in the game's per-drop loop.
            if (__instance is not global::OCDrop.OCDropBase drop) return;

            int id = drop.ObjectID;
            if (id == 0) return;
            _seen++;

            float cur = drop.AutoPickRange;
            if (!float.IsFinite(cur)) return;
            int frame = Time.frameCount;
            if (!_drops.TryGetValue(id, out var d) ||
                (!ReferenceEquals(d.Inst, drop) && GameApi.Ptr(d.Inst) != GameApi.Ptr(drop)))
            {
                // A reused id can refer to a different component in this same room.
                // Leave the old component untouched. A stale queue entry cannot evict its replacement.
                if (d != null) _drops.Remove(id);
                while (_drops.Count >= Cap && _fifo.Count > 0)
                {
                    var old = _fifo.Dequeue();
                    if (!_drops.TryGetValue(old.Id, out var current) || !ReferenceEquals(old, current)) continue;
                    Restore(old);
                    _drops.Remove(old.Id);
                }
                d = new Drop { Inst = drop, Id = id, Orig = cur };
                _drops[id] = d;
                _fifo.Enqueue(d);
            }
            else if (d.Written && cur != d.LastWrite)
            {
                // The game refreshed the item. Remember its latest value for the next revert.
                d.Orig = cur;
                d.Written = false;
            }
            d.LastFrame = frame;
            _readback = cur;
            if (Math.Abs(cur - want) > MinWrite)
            {
                drop.AutoPickRange = want;
                d.LastWrite = want;
                d.Written = true;
                _writes++;
                if (!_applyLogged)
                {
                    // the first WRITE of an activation (not merely the first drop we met)
                    _applyLogged = true;
                    Plugin.Heartbeat("PICKUP", "apply want=" + want.ToString("F1") + " first_orig=" +
                        d.Orig.ToString("F1") + " shape=" + drop.Shape +
                        " obj=" + id + " mode=per-drop");
                }
            }

            // Sample once per ObjectID. Resolve the player's position on the first visit of the sample frame.
            if (frame == _measureFrame && _sampled.Add(id))
            {
                if (_sampled.Count == 1)
                {
                    var hero = global::HeroCtrlMgr.HeroObj?.gameTrans;
                    if (hero != null) _measureOrigin = hero.position;
                }
                if (_measureOrigin is not Vector3 origin) return;
                var dt = drop.gameTrans;
                if (dt == null) return;
                float dist = Vector3.Distance(origin, dt.position);
                if (dist > d.Orig && dist <= want) _widened++;
            }
        }
        catch (Exception e) { Err(e); }
    }

    /// <summary>Put one drop's original radius back - never written while its transform is gone.</summary>
    private static bool Restore(Drop d)
    {
        try
        {
            if (d == null || !d.Written || !GameApi.Alive(d.Inst) || d.Inst.ObjectID != d.Id ||
                d.Inst.gameTrans == null || d.Inst.AutoPickRange != d.LastWrite) return false;   // picked up / destroyed: nothing to restore
            d.Inst.AutoPickRange = d.Orig;
            return true;
        }
        catch (Exception e) { Err(e); return false; }
    }

    private static void RevertAll(string reason)
    {
        int restored = 0;
        foreach (var kv in _drops) if (Restore(kv.Value)) restored++;
        int n = _drops.Count;
        ClearState();
        Plugin.Heartbeat("PICKUP_REVERT", "restored=" + restored + "/" + n + " want=" + _want.ToString("F1") +
            " reason=" + reason);
    }

    private static void ClearState()
    {
        _drops.Clear();
        _fifo.Clear();
        _sampled.Clear();
        _measureFrame = -1;
        _measureOrigin = null;
        _applyLogged = false;
        _readback = 0f; _widened = 0; _seen = 0; _writes = 0;
    }

    // The game pools drop components. A non-null gameTrans does not prove the
    // original entity still exists. Retire inactive entries without touching old scenes.
    private static void SweepDead()
    {
        if (_drops.Count == 0) return;
        _retired.Clear();
        int frame = Time.frameCount;
        var dict = NewPlayerManager.PlayerDict;
        foreach (var kv in _drops)
        {
            var d = kv.Value;
            if (frame - d.LastFrame <= 2) continue;
            try
            {
                if (!GameApi.Alive(d.Inst) || d.Inst.ObjectID != d.Id || d.Inst.gameTrans == null ||
                    (dict != null && (!dict.TryGetValue(d.Id, out var entity) || entity == null ||
                     GameApi.Ptr(entity.DropOPCom) != GameApi.Ptr(d.Inst))))
                    _retired.Add(kv.Key);
            }
            catch { _retired.Add(kv.Key); }
        }
        foreach (int id in _retired) _drops.Remove(id);
        if (_fifo.Count > _drops.Count + 32)
        {
            int count = _fifo.Count;
            while (count-- > 0)
            {
                var d = _fifo.Dequeue();
                if (_drops.TryGetValue(d.Id, out var active) && ReferenceEquals(d, active)) _fifo.Enqueue(d);
            }
        }
    }

    private static void Err(Exception e)
    {
        try
        {
            long now = Environment.TickCount64;
            if (now < _nextErr) return;
            _nextErr = now + 5000;
            Plugin.Heartbeat("PICKUP_ERR", e.GetType().Name + ": " + e.Message);
        }
        catch { }
    }
}

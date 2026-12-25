using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.39.0 — 自动激活妖气掉落物 (user: 「给模组加个功能，自动激活所有妖气掉落物（玩家走到附近才会触发，然后爆出来精魄和别的物品）」).
/// Evidence: docs/evidence/demon-drop-evidence.md.
///
/// A 妖气掉落物 (FightType 16777229, SID 5518 / 5522) is an <c>OCDrop.OCDropDemon</c>. Once it has landed
/// (<c>SetQuality</c>: <c>checkDis</c> = 8 m for a quality item, 6 m otherwise) the game's own timer calls
/// <c>CanOPTimerCallBack</c> every 0.2 s: hero alive, not paused, then <c>Vector3.Distance(drop, hero)</c>; at
/// <c>distance &lt; checkDis</c> it runs the game's own pickup (<c>OP()</c> → <c>SendToServer()</c> →
/// <c>s2cnetwar.C2GSPickUp(ObjectID, 0, 0)</c>), stops the timer and sets <c>sendOP</c> - the server then bursts it into
/// 精魄 and items. <c>checkDis</c> (0x178) is read by that one compare only.
///
/// While enabled, a PREFIX on <c>CanOPTimerCallBack</c> (the game's own detection, so we never enumerate entities and only
/// ever touch a drop the game is checking right now) writes <c>checkDis</c> = Misc/DemonDropRadius (0 = the whole map);
/// the compare, the pickup, the one-shot rule, the death / pause checks all stay the game's. The POSTFIX sees the
/// game return false (it fired) and puts the drop's own value back at once. Off / level change / death / master off:
/// every drop we widened that has not fired gets its own value back.
///
/// [OPEN] (evidence §5) whether the server takes a pickup from far away. If it does not, the drop would stay
/// "sent, no longer checking" (only a hero revive re-arms it). So a drop that fired ONLY because of our radius and is
/// still in <c>NewPlayerManager.PlayerDict</c> with <c>sendOP</c> set after <see cref="RearmSeconds"/> is re-armed the
/// way the game does on revive (<c>HeroPropChange</c>: <c>sendOP = 0</c>, <c>StartShow()</c>) and never widened again
/// this level - walking into its own 6 / 8 m triggers it as usual. The DEMON_DROP fire / taken / rearm lines answer it.
/// </summary>
internal static class DemonDrop
{
    private const float WholeMap = 100000f;  // checkDis for radius 0 (the whole map)
    private const float MaxRadius = 200f;    // the config's slider bound
    private const float RearmSeconds = 5f;   // fired by our radius, still present after this -> re-arm
    private const float SweepSeconds = 0.5f; // outcome / liveness sweep period
    private const int Cap = 256;             // our own map's bound (one entry per drop the game checked)
    private const int LineCap = 300;         // fire / taken / rearm lines per session
    private const long SummaryMs = 2000;     // the summary line period while something happens

    private sealed class Entry
    {
        public global::OCDrop.OCDropDemon Inst;   // the proxy we wrote through
        public int Id;                            // its ObjectID when we met it (a pooled reuse is never written)
        public float Orig;
        public float WrittenRadius;   // most recent value set by the mod
        public bool Wrote;                        // checkDis holds our value
        public bool Fired;                        // the game sent its pickup because of our radius; outcome pending
        public float FiredAt;
        public float Dist;
        public bool NoWiden;                      // re-armed once by us: never widened again
    }

    private static bool _patched;
    private static bool _on;                 // the gate of the last Tick (the hooks read it; same main thread)
    private static float _want;              // the checkDis we write
    private static int _epoch = -1;
    private static string _state = "off";
    private static float _nextSweep;
    private static bool _capLogged;

    private static readonly Dictionary<int, Entry> _drops = new();
    private static readonly List<int> _tmp = new();

    private static int _lines;
    private static int _checks, _writes, _fired, _taken, _rearmed;   // in the current summary window
    private static long _nextLog, _nextErr;

    /// <summary>Bind prefix + postfix: name + EXACT (empty) parameter list on OCDropDemon only; RVA logged.</summary>
    public static void Patch()
    {
        const string name = "OCDrop.OCDropDemon.CanOPTimerCallBack/0";
        try
        {
            var m = HookGuard.Resolve(typeof(global::OCDrop.OCDropDemon), "CanOPTimerCallBack", "");
            if (m == null) { Plugin.Heartbeat("DEMON_DROP_PATCH", "0/1 " + name + " not found (feature unavailable)"); return; }
            var why = HookGuard.Reject(m, name, "DEMON_DROP_PATCH");
            if (why != null) { Plugin.Heartbeat("DEMON_DROP_PATCH", "0/1 " + name + " skipped: " + why); return; }
            if (!HookGuard.Claim(m, "gra.assist.demondrop"))
            {
                Plugin.Heartbeat("DEMON_DROP_PATCH", "0/1 " + name + " already patched by " + (HookGuard.OwnerOf(m) ?? "?"));
                return;
            }
            var harmony = new Harmony("gra.assist.demondrop");
            var pre = new HarmonyMethod(typeof(DemonDrop).GetMethod(nameof(CanOPPre), BindingFlags.Static | BindingFlags.NonPublic));
            var post = new HarmonyMethod(typeof(DemonDrop).GetMethod(nameof(CanOPPost), BindingFlags.Static | BindingFlags.NonPublic));
            harmony.Patch(m, prefix: pre, postfix: post);
            _patched = true;
            Plugin.Heartbeat("DEMON_DROP_PATCH", "1/1 " + name + "(pre+post)[rva=" + HookGuard.RvaText(m) + "]");
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("DEMON_DROP_PATCH", "err " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>Widen checkDis right before the game compares it. <paramref name="__state"/> = we widened this call.</summary>
    private static void CanOPPre(object __instance, ref bool __state)
    {
        __state = false;
        if (!_on || !Plugin.InLevel || _epoch != Plugin.LevelEpoch || !Settings.Enabled.Value) return;
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("demondrop"); return; }   // v0.36.1 rule
        try
        {
            if (__instance is not global::OCDrop.OCDropDemon d) return;
            int id = d.ObjectID;
            if (id == 0) return;
            _checks++;
            if (!_drops.TryGetValue(id, out var e) || GameApi.Ptr(e.Inst) != GameApi.Ptr(d))
            {
                if (e != null) _drops.Remove(id);
                if (_drops.Count >= Cap)
                {
                    if (!_capLogged) { _capLogged = true; Plugin.Heartbeat("DEMON_DROP", "cap=" + Cap + " reached: further drops keep the game's radius"); }
                    return;
                }
                e = new Entry { Inst = d, Id = id, Orig = d.checkDis };
                _drops[id] = e;
            }
            if (e.NoWiden || e.Fired) return;
            float original = d.checkDis;
            if (!float.IsFinite(original)) return;
            if (!e.Wrote || original != e.WrittenRadius) e.Orig = original;
            float want = _want;
            if (want <= e.Orig) { if (e.Wrote) Restore(e); return; }
            if (original != want) { d.checkDis = want; _writes++; }
            e.WrittenRadius = want;
            e.Wrote = true;
            __state = true;
        }
        catch (Exception ex) { Err(ex); }
    }

    /// <summary>
    /// The game returned false = it ran OP() and stopped its timer (the only false path). Put the drop's own radius back
    /// at once; a drop that fired only because of our radius is kept for the outcome sweep.
    /// </summary>
    private static void CanOPPost(object __instance, bool __result, bool __state)
    {
        if (!__state) return;
        try
        {
            if (__instance is not global::OCDrop.OCDropDemon d) return;
            int id = d.ObjectID;
            if (!_drops.TryGetValue(id, out var e) || GameApi.Ptr(e.Inst) != GameApi.Ptr(d)) return;
            // Only the original distance comparison needs the temporary value.
            Restore(e);
            if (__result) return;
            float dist = Dist(d);
            bool widened = dist < 0f || dist >= e.Orig;
            _fired++;
            Line($"fire id={id} sid={Sid(id)} dist={(dist >= 0f ? dist.ToString("F1") : "?")}m orig={e.Orig:F1}m want={Want()} " +
                 $"widened={(widened ? 1 : 0)} sendOP={(d.sendOP ? 1 : 0)}");
            if (widened && d.sendOP)
            {
                e.Fired = true;
                e.FiredAt = Now();
                e.Dist = dist;
            }
            else _drops.Remove(id);   // fired inside the game's own radius: the game's business
        }
        catch (Exception ex) { Err(ex); }
    }

    /// <summary>The once-per-frame gate (called from Plugin.Drive, i.e. only after GameReady; main thread), the revert,
    /// the outcome sweep and the summary line.</summary>
    public static void Tick()
    {
        try
        {
            string reason = null;
            if (!Settings.Enabled.Value) reason = "master-off";
            else if (!Settings.DemonDropAutoTrigger.Value) reason = "off";
            else if (!_patched) reason = "no-hook";
            else if (!Plugin.InLevel) reason = "not-in-level";
            else if (Extra.HeroDead) reason = "dead";

            // a scene / level change: every drop we tracked is gone with it
            if (Plugin.LevelEpoch != _epoch)
            {
                _drops.Clear();
                _capLogged = false;
                _epoch = Plugin.LevelEpoch;
            }

            float r = Settings.DemonDropRadius.Value;
            if (!float.IsFinite(r) || r < 0f) reason = "invalid-range";
            _want = r == 0f ? WholeMap : Mathf.Clamp(r, 1f, MaxRadius);

            bool on = reason == null;
            if (!on && _on) RevertAll(reason);
            _on = on;
            string state = reason ?? "on";
            if (state != _state)
            {
                _state = state;
                Plugin.Heartbeat("DEMON_DROP", on ? "on radius=" + Want() : "off reason=" + reason);
            }

            // the outcome sweep keeps running while the feature is off (a drop we made fire must not stay stuck), but not
            // on the menus or while dead (the game re-arms its own drops on revive)
            if (_drops.Count > 0 && Plugin.InLevel && !Extra.HeroDead)
            {
                float now = Now();
                if (now >= _nextSweep)
                {
                    _nextSweep = now + SweepSeconds;
                    Sweep(now);
                }
            }

            long ms = Environment.TickCount64;
            if (_checks + _fired + _taken + _rearmed == 0 || ms < _nextLog) return;
            _nextLog = ms + SummaryMs;
            Plugin.Heartbeat("DEMON_DROP", $"checks={_checks} wrote={_writes} fired={_fired} taken={_taken} rearmed={_rearmed} " +
                $"tracked={_drops.Count} radius={Want()}");
            _checks = 0; _writes = 0; _fired = 0; _taken = 0; _rearmed = 0;
        }
        catch (Exception e) { Err(e); }
    }

    /// <summary>Fired drops: gone from PlayerDict = the server took it; still there with sendOP after RearmSeconds = re-arm.
    /// Unfired entries whose drop is gone are dropped (no write).</summary>
    private static void Sweep(float now)
    {
        _tmp.Clear();
        foreach (var kv in _drops)
        {
            var e = kv.Value;
            bool present = Present(e);
            if (!e.Fired)
            {
                if (!present) _tmp.Add(kv.Key);
                continue;
            }
            if (!present)
            {
                _taken++;
                Line($"taken id={e.Id} after={(now - e.FiredAt) * 1000f:F0}ms dist={e.Dist:F1}m");
                _tmp.Add(kv.Key);
                continue;
            }
            if (now - e.FiredAt < RearmSeconds) continue;
            Rearm(e, now);
        }
        foreach (var id in _tmp) _drops.Remove(id);
    }

    /// <summary>The game's own revive re-arm (HeroPropChange): sendOP = 0, StartShow(). Its radius is already the game's.</summary>
    private static void Rearm(Entry e, float now)
    {
        e.Fired = false;
        e.NoWiden = true;
        var d = e.Inst;
        try
        {
            if (!d.sendOP)
            {
                Line($"rearm skipped id={e.Id} reason=game-rearmed");
                return;
            }
            bool ok = false;
            string hooks = "-";
            HookGuard.BeginGameCall();
            try
            {
                d.sendOP = false;
                d.StartShow();
                ok = true;
            }
            catch (Exception ex) { Err(ex); }
            finally { hooks = HookGuard.EndGameCall(); }
            _rearmed++;
            Line($"rearm id={e.Id} ok={(ok ? 1 : 0)} after={(now - e.FiredAt) * 1000f:F0}ms dist={e.Dist:F1}m orig={e.Orig:F1}m " +
                 $"checkDis={d.checkDis:F1} hooksDuringCall={hooks} (server kept it: no more widening for this drop)");
        }
        catch (Exception ex) { Err(ex); }
    }

    /// <summary>Put the game's own radius back on every drop we widened that has not fired. <paramref name="all"/> also
    /// forgets the fired / re-armed ones (scene change: they are gone).</summary>
    private static void RevertAll(string reason)
    {
        int restored = 0, n = 0;
        _tmp.Clear();
        foreach (var kv in _drops)
        {
            var e = kv.Value;
            if (e.Wrote)
            {
                n++;
                if (Restore(e)) restored++;
            }
            if (!e.Fired) _tmp.Add(kv.Key);
        }
        foreach (var id in _tmp) _drops.Remove(id);
        _capLogged = false;
        Plugin.Heartbeat("DEMON_DROP_REVERT", $"restored={restored}/{n} kept={_drops.Count} reason={reason}");
    }

    /// <summary>One drop's own radius back - only while it is still the same live drop.</summary>
    private static bool Restore(Entry e)
    {
        e.Wrote = false;
        try
        {
            var d = e.Inst;
            if (!GameApi.Alive(d) || d.gameTrans == null || d.ObjectID != e.Id ||
                d.checkDis != e.WrittenRadius) return false;
            d.checkDis = e.Orig;
            return true;
        }
        catch (Exception ex) { Err(ex); return false; }
    }

    /// <summary>Still the same drop and still in NewPlayerManager.PlayerDict.</summary>
    private static bool Present(Entry e)
    {
        try
        {
            if (!GameApi.Alive(e.Inst) || e.Inst.ObjectID != e.Id) return false;
            var dict = global::NewPlayerManager.PlayerDict;
            return dict != null && dict.TryGetValue(e.Id, out var o) && GameApi.Alive(o) &&
                GameApi.Ptr(o.DropOPCom) == GameApi.Ptr(e.Inst);
        }
        catch { return false; }
    }

    /// <summary>Hero ↔ drop distance for the log line (the same two transforms the game measures), -1 when unreadable.</summary>
    private static float Dist(global::OCDrop.OCDropDemon d)
    {
        try
        {
            var ht = global::HeroCtrlMgr.HeroObj?.gameTrans;
            var dt = d.gameTrans;
            if (ht == null || dt == null) return -1f;
            return Vector3.Distance(dt.position, ht.position);
        }
        catch { return -1f; }
    }

    private static string Sid(int id)
    {
        try { var o = global::NewPlayerManager.GetPlayer(id); return o != null ? o.SID.ToString() : "-"; }
        catch { return "-"; }
    }

    private static string Want() => _want >= WholeMap ? "map" : _want.ToString("F0") + "m";

    private static void Line(string text)
    {
        if (_lines >= LineCap) return;
        _lines++;
        Plugin.Heartbeat("DEMON_DROP", text + " lines=" + _lines);
    }

    private static float Now()
    {
        try { return Time.realtimeSinceStartup; } catch { return 0f; }
    }

    private static void Err(Exception e)
    {
        try
        {
            long now = Environment.TickCount64;
            if (now < _nextErr) return;
            _nextErr = now + 5000;
            Plugin.Heartbeat("DEMON_DROP_ERR", e.GetType().Name + ": " + e.Message);
        }
        catch { }
    }
}

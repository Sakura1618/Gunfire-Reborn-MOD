using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.43.0 — 自动炮弹 (user: 「自动拾取 Yoruhime-Maru BOSS 关卡的炮弹并自动填充到炮台发射」).
/// Evidence: docs/evidence/cannon-shell-evidence.md.
///
/// The 夜姬丸 cannonball is an <c>OCDrop.OCDropKeyItem</c> (keyitemdata 6001 「炮弹」). Its F is the game's own
/// <c>OCDropKeyItem.OP()</c> (pickup rule → <c>SendToServer()</c> = <c>C2GSPickUp(ObjectID, 0, 0)</c>); the server's answer
/// sets <c>SubKeyManager.HaveCannonkey</c>, which also flips the cannon NPC (<c>OCNpc.OCCannonNpc</c>) to InteractType ALLOW.
/// The cannon's F (<c>OCCannonNpc.OP</c>) runs <c>OCNpcBase.OP</c> only while HaveCannonkey is set: CheckInteractDis, then
/// <c>s2cnpc.C2GSNPCInteract(ObjectID, NpcType, SID)</c>.
///
/// While enabled (every <see cref="ScanSeconds"/>, only in a level with a cannon NPC on the map): no cannonball in hand →
/// call the nearest pickable cannonball's own OP(); cannonball in hand → send the cannon's F message, without the
/// client-side reach check. No hooks, no game-state writes, so there is nothing to revert when it is turned off.
/// Each target gets <see cref="MaxTries"/> sends at most, <see cref="RetrySeconds"/> apart.
/// v0.44.1 (user: 「有时候不会开炮，还得我手动按F」): the cannon is no longer skipped once it reports INTERACT_STATUS_DONE,
/// its budget restarts with every cannonball, and after <see cref="RemoteFailCap"/> far loads with no effect
/// (one at 28.5 m did nothing; 6.4 m loaded at once) it loads as soon as you are within the cannon's InteractDis.
/// </summary>
internal static class AutoCannon
{
    private const float ScanSeconds = 0.25f;
    private const float RetrySeconds = 1.5f;   // the game's own SendToServer re-arms IsCanOP after 1.0 s
    private const float OutcomeSeconds = 2f;   // no HaveCannonkey change after this = no-effect line
    private const int MaxTries = 5;
    private const int LineCap = 200;
    private const int SeenCap = 64;
    private const int RemoteFailCap = 2;       // v0.44.1: far no-effects per level before loading only within reach
    private const float FallbackReach = 4f;    // [INFERENCE] used only if InteractDis reads 0

    private sealed class Pending
    {
        public string Kind;      // "pick" | "fire"
        public int Id;
        public bool HaveBefore;
        public float At;
        public float Dist;
        public bool Far;         // fire sent beyond the cannon's InteractDis
    }

    private static bool _on;
    private static string _state = "off";
    private static int _epoch = -1;
    private static float _nextScan;
    private static Pending _pending;

    private static readonly Dictionary<int, int> _tries = new();      // target ObjectID -> sends this level
    private static readonly Dictionary<int, float> _lastSend = new();
    private static readonly HashSet<int> _seen = new();
    private static readonly HashSet<int> _gaveUp = new();

    // v0.44.1: the cannon's budget is per cannonball in hand (reset when HaveCannonkey turns true), not per cannon.
    private static bool _lastHave;
    private static int _farTries, _nearTries, _remoteFails;
    private static float _fireLast = -999f;
    private static bool _waitLogged, _fireGaveUp;

    private static bool _routeProbed;
    private static MethodInfo _interact;    // s2cnpc.C2GSNPCInteract(int, int, int)

    private static int _lines;
    private static long _nextErr;

    /// <summary>The once-per-frame driver (Plugin.Drive, main thread, only after GameReady).</summary>
    public static void Tick()
    {
        try
        {
            if (Plugin.LevelEpoch != _epoch)
            {
                _epoch = Plugin.LevelEpoch;
                _tries.Clear(); _lastSend.Clear(); _seen.Clear(); _gaveUp.Clear();
                _pending = null;
                _lastHave = false; _farTries = 0; _nearTries = 0; _remoteFails = 0; _fireLast = -999f;
                _waitLogged = false; _fireGaveUp = false;
            }

            string reason = Gate();
            bool on = reason == null;
            string state = reason ?? "on";
            if (state != _state)
            {
                _state = state;
                if (on || _on) Plugin.Heartbeat("AUTO_CANNON", on ? "on" : "off reason=" + reason);
            }
            _on = on;
            if (!on) return;

            float now = Time.realtimeSinceStartup;
            if (now < _nextScan) return;
            _nextScan = now + ScanSeconds;
            Scan(now);
        }
        catch (Exception e) { Err(e); }
    }

    private static string Gate()
    {
        if (!Settings.Enabled.Value) return "master-off";
        if (!Settings.MiscAutoCannon.Value) return "disabled";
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

    private static void Scan(float now)
    {
        var dict = global::NewPlayerManager.PlayerDict;
        if (dict == null) return;
        bool hasHero = HeroPos(out var hero);

        global::NewPlayerObject cannon = null, shell = null;
        float cannonDist = float.MaxValue, shellDist = float.MaxValue;
        int cannons = 0, shells = 0;
        foreach (var kv in dict)
        {
            var o = kv.Value;
            if (o == null) continue;
            var bn = o.NPCOPCom;
            if (bn != null && bn.TryCast<global::OCNpc.OCCannonNpc>() != null)
            {
                float d = hasHero ? Dist(o, hero) : -1f;
                cannons++;
                if (_seen.Count < SeenCap && !_seen.Contains(o.ObjectID))
                    Seen(o, "cannon", d, $"itype={(int)bn.InteractType} istat={(int)bn.InteractStatus} type={bn.NpcType} reach={Fmt(Reach(bn))}");
                // v0.44.1: no InteractType / InteractStatus / GetCanOp filter - OCCannonNpc.OP gates on HaveCannonkey
                // alone (C11), and the cannon sits at INTERACT_STATUS_DONE (2) after its first shot.
                if (cannon == null || (d >= 0f && d < cannonDist)) { cannon = o; cannonDist = d; }
                continue;
            }
            var dr = o.DropOPCom;
            if (dr != null && dr.TryCast<global::OCDrop.OCDropKeyItem>() != null)
            {
                float d = hasHero ? Dist(o, hero) : -1f;
                shells++;
                if (_seen.Count < SeenCap && !_seen.Contains(o.ObjectID))
                    Seen(o, "shell", d, $"canOp={(dr.IsCanOP ? 1 : 0)} picked={(dr.IsPickUp ? 1 : 0)}");
                if (_gaveUp.Contains(o.ObjectID) || !dr.IsCanOP || dr.IsPickUp) continue;
                if (shell == null || (d >= 0f && d < shellDist)) { shell = o; shellDist = d; }
            }
        }
        if (cannons == 0) { _pending = null; return; }   // not a cannon level: key items elsewhere are left alone

        bool have = global::SubKeyManager.HaveCannonkey;
        if (have && !_lastHave) { _farTries = 0; _nearTries = 0; _waitLogged = false; _fireGaveUp = false; }   // new cannonball
        _lastHave = have;
        if (_pending != null && Outcome(now, have)) return;

        if (!have && shell != null) Pick(shell, shellDist, now);
        else if (have && cannon != null) Fire(cannon, cannonDist, now);
    }

    /// <summary>The cannonball's own OP() - the function the game's F runs on it (PCWarPanelManager.OPDropItem).</summary>
    private static void Pick(global::NewPlayerObject o, float dist, float now)
    {
        int id = o.ObjectID;
        if (!MayTry(id, now)) return;
        bool ok = false;
        string hooks = "-";
        HookGuard.BeginGameCall();
        try
        {
            var k = o.DropOPCom?.TryCast<global::OCDrop.OCDropKeyItem>();
            if (k != null) { k.OP(); ok = true; }
        }
        catch (Exception e) { Err(e); }
        finally { hooks = HookGuard.EndGameCall(); }
        Sent("pick", id, o.SID, dist, ok, hooks, now, false);
    }

    /// <summary>The cannon's F message (OCNpcBase.OP → C2GSNPCInteract) without CheckInteractDis.
    /// v0.44.1: beyond the cannon's own InteractDis ("far") only while far sends still work this level
    /// (<see cref="RemoteFailCap"/> far no-effects turn them off); within it ("near") like the player's own F.
    /// Each cannonball gets <see cref="MaxTries"/> far and <see cref="MaxTries"/> near sends.</summary>
    private static void Fire(global::NewPlayerObject o, float dist, float now)
    {
        int id = o.ObjectID;
        var bn = o.NPCOPCom;
        if (bn == null) return;
        float reach = Reach(bn);
        bool far = !(dist >= 0f && dist <= reach);
        if (far && _remoteFails >= RemoteFailCap)
        {
            if (!_waitLogged) { _waitLogged = true; Line($"wait-near id={id} dist={Fmt(dist)} reach={Fmt(reach)}"); }
            return;
        }
        if (now - _fireLast < RetrySeconds) return;
        int tries = far ? _farTries : _nearTries;
        if (tries >= MaxTries)
        {
            if (!_fireGaveUp) { _fireGaveUp = true; Line($"give-up id={id} far={(far ? 1 : 0)} tries={tries}"); }
            return;
        }
        var m = Route();
        if (m == null) return;
        if (far) _farTries++; else _nearTries++;
        _fireLast = now;
        bool ok = false;
        string hooks = "-";
        HookGuard.BeginGameCall();
        try
        {
            GameApi.InvokeGuarded(m, null, new object[] { bn.ObjectID, bn.NpcType, bn.SID });
            ok = true;
        }
        catch (Exception e) { Err(e); }
        finally { hooks = HookGuard.EndGameCall(); }
        string state = "?";
        try { state = $"itype={(int)bn.InteractType} istat={(int)bn.InteractStatus}"; } catch { }
        Line($"fire id={id} sid={o.SID} dist={Fmt(dist)} reach={Fmt(reach)} far={(far ? 1 : 0)} try={tries + 1}/{MaxTries} " +
             $"{state} ok={(ok ? 1 : 0)} hooksDuringCall={hooks}");
        _pending = ok ? new Pending { Kind = "fire", Id = id, HaveBefore = true, At = now, Dist = dist, Far = far } : null;
    }

    /// <summary>The cannon's own F reach (OCNpcBase.InteractDis, +0x90, the value CheckInteractDis compares with);
    /// <see cref="FallbackReach"/> when it reads as 0 or fails.</summary>
    private static float Reach(global::OCNpc.OCNpcBase bn)
    {
        try { float r = bn.InteractDis; return r > 0f && r < 100f ? r : FallbackReach; }
        catch { return FallbackReach; }
    }

    private static bool MayTry(int id, float now)
    {
        if (_lastSend.TryGetValue(id, out var t) && now - t < RetrySeconds) return false;
        _tries.TryGetValue(id, out int n);
        if (n >= MaxTries)
        {
            if (_gaveUp.Add(id)) Line($"give-up id={id} tries={n}");
            return false;
        }
        _tries[id] = n + 1;
        _lastSend[id] = now;
        return true;
    }

    private static void Sent(string kind, int id, int sid, float dist, bool ok, string hooks, float now, bool have)
    {
        _tries.TryGetValue(id, out int n);
        Line($"{kind} id={id} sid={sid} dist={Fmt(dist)} try={n}/{MaxTries} ok={(ok ? 1 : 0)} hooksDuringCall={hooks}");
        _pending = ok ? new Pending { Kind = kind, Id = id, HaveBefore = have, At = now, Dist = dist } : null;
    }

    /// <summary>HaveCannonkey changed (or the cannonball left PlayerDict) = done; nothing after OutcomeSeconds = no-effect.
    /// True = still waiting (no new send this scan).</summary>
    private static bool Outcome(float now, bool have)
    {
        var p = _pending;
        bool gone = p.Kind == "pick" && !Present(p.Id);
        if (have != p.HaveBefore || gone)
        {
            Line($"{(p.Kind == "pick" ? "taken" : "loaded")} id={p.Id} after={(now - p.At) * 1000f:F0}ms dist={Fmt(p.Dist)} " +
                 $"haveCannonkey={(have ? 1 : 0)} gone={(gone ? 1 : 0)}");
            _pending = null;
            if (p.Kind == "fire" && p.Far && _remoteFails > 0) { _remoteFails = 0; Line("remote-ok (far send loaded)"); }
            return false;
        }
        if (now - p.At < OutcomeSeconds) return true;
        Line($"{p.Kind} no-effect id={p.Id} after={(now - p.At) * 1000f:F0}ms dist={Fmt(p.Dist)} far={(p.Far ? 1 : 0)} " +
             $"haveCannonkey={(have ? 1 : 0)}");
        _pending = null;
        if (p.Kind == "fire" && p.Far && ++_remoteFails == RemoteFailCap)
            Line($"remote-off fails={_remoteFails} (from now on this level: load only within the cannon's reach)");
        return false;
    }

    /// <summary>Resolve <c>s2cnpc.C2GSNPCInteract(int iNpc, int iType, int iSID)</c> once (exact parameter types).</summary>
    private static MethodInfo Route()
    {
        if (_routeProbed) return _interact;
        _routeProbed = true;
        try
        {
            var t = GameApi.T("s2cnpc");
            var m = t == null ? null : HookGuard.Resolve(t, "C2GSNPCInteract", "Int32,Int32,Int32");
            if (m == null) { Line("route unavailable reason=no-method s2cnpc.C2GSNPCInteract(Int32,Int32,Int32)"); return null; }
            string owner = HookGuard.OwnerOf(m);
            if (owner != null) { Line("route unavailable reason=patched owner=" + owner); return null; }
            _interact = m;
            Line("route bound s2cnpc.C2GSNPCInteract(Int32,Int32,Int32) rva=" + HookGuard.RvaText(m));
            return m;
        }
        catch (Exception e)
        {
            Line("route unavailable reason=error " + e.GetType().Name + ": " + e.Message);
            return null;
        }
    }

    /// <summary>One line per cannon / cannonball per level (SID, shape, runtime state) - answers the [OPEN] SID / shape.</summary>
    private static void Seen(global::NewPlayerObject o, string kind, float dist, string extra)
    {
        int id = o.ObjectID;
        if (_seen.Count >= SeenCap || !_seen.Add(id)) return;
        int ft = 0;
        try { ft = (int)o.FightType; } catch { }
        string cls = "?";
        try { cls = BossCgSkip.ClassName(kind == "cannon" ? o.NPCOPCom.Pointer : o.DropOPCom.Pointer); } catch { }
        Line($"seen kind={kind} id={id} sid={o.SID} shape={o.Shape} ft={ft} cls={cls} dist={Fmt(dist)} {extra} " +
             $"haveCannonkey={(SafeHave() ? 1 : 0)}");
    }

    private static bool Present(int id)
    {
        try
        {
            var dict = global::NewPlayerManager.PlayerDict;
            return dict != null && dict.ContainsKey(id) && dict[id] != null;
        }
        catch { return false; }
    }

    private static bool SafeHave()
    {
        try { return global::SubKeyManager.HaveCannonkey; } catch { return false; }
    }

    private static bool HeroPos(out Vector3 p)
    {
        p = default;
        try
        {
            var t = global::HeroCtrlMgr.HeroObj?.gameTrans;
            if (t == null) return false;
            p = t.position;
            return true;
        }
        catch { return false; }
    }

    private static float Dist(global::NewPlayerObject o, Vector3 hero)
    {
        try { return o.gameTrans != null ? Vector3.Distance(o.gameTrans.position, hero) : -1f; }
        catch { return -1f; }
    }

    private static string Fmt(float d) => d >= 0f && d < float.MaxValue ? d.ToString("F1") + "m" : "n/a";

    private static void Line(string text)
    {
        if (_lines >= LineCap) return;
        _lines++;
        Plugin.Heartbeat("AUTO_CANNON", text + " lines=" + _lines);
    }

    private static void Err(Exception e)
    {
        try
        {
            long now = Environment.TickCount64;
            if (now < _nextErr) return;
            _nextErr = now + 5000;
            Plugin.Heartbeat("AUTO_CANNON_ERR", e.GetType().Name + ": " + e.Message);
        }
        catch { }
    }
}

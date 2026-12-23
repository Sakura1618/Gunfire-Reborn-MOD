using System;
using System.Reflection;
using HarmonyLib;

namespace GRAssist;

/// <summary>Local battle authority and display-only protection. See damage-caps-evidence.md.</summary>
internal static class DamageCaps
{
    private const long DisplayMax = 999_999_999_999_999L; // <= nine digits in the game's million-unit format
    private static volatile bool _protectText;
    private static bool _tried, _bound;
    private static string _lastGate = "off", _lastStatus = "off";

    private static void PatchText()
    {
        _tried = true;
        const string tag = "DAMAGE_CAPS_PATCH", owner = "gra.assist.damagecaps";
        const string name = "ItemUIFunction.CreateDamageText";
        var method = HookGuard.Resolve(typeof(global::UIFunction.ItemUIFunction), "CreateDamageText",
            "Int64,String&,Int64,Boolean");
        string why = method == null ? "missing" : HookGuard.Reject(method, name, tag);
        if (why != null || !HookGuard.Claim(method, owner))
        {
            Plugin.Heartbeat(tag, "0/1 " + name + " " + (why ?? "already claimed"));
            return;
        }
        var pre = typeof(DamageCaps).GetMethod(nameof(BeforeText), BindingFlags.NonPublic | BindingFlags.Static);
        new Harmony(owner).Patch(method, prefix: new HarmonyMethod(pre));
        _bound = true;
        Plugin.Heartbeat(tag, "1/1 " + name + " rva=" + HookGuard.RvaText(method));
    }

    // Harmony changes only the formatter's by-value argument. Never touch the hit packet.
    private static void BeforeText(ref long damage)
    {
        try { damage = Display(damage); }
        catch { } // Keep the game's original display value on failure.
    }

    internal static long Display(long damage) => _protectText && damage > DisplayMax ? DisplayMax : damage;

    internal static long AddForHud(double total, long delta)
    {
        // A floating-point total can round up past Int64.MaxValue before the cast.
        long basis = !(total > 0) ? 0 : total >= long.MaxValue ? long.MaxValue : (long)total;
        return delta <= 0 ? basis : basis + Math.Min(long.MaxValue - basis, delta);
    }

    private static string Gate()
    {
        if (!Settings.Enabled.Value || !Settings.RemoveDamageCaps.Value) return "off";
        if (!Plugin.InLevel) return "outside";
        if (Extra.HeroDead) return "dead";
        if (!global::CL_FSNetManager.IsLogicNet()) return "remote";
        var room = global::StandaloneWorks.FightRoom.Instance;
        if (room == null) return "no-room";
        if (!room.isMultiPlayer) return "solo";
        return room.IsMaster() ? "host" : "guest";
    }

    internal static void Tick()
    {
        try
        {
            string gate = Gate();
            bool local = gate == "solo" || gate == "host";
            if (local && !_tried) PatchText();
            // Keep protecting the results page of this run. Never enable the combat change
            // when the display binding failed or a remote peer owns the simulation.
            _protectText = _bound && (local || (_protectText && gate == "outside"));
            LogicDamageLimits.Request(local && _bound ? Plugin.LevelEpoch + 1 : 0);
            string status = LogicDamageLimits.Status;
            if (gate == _lastGate && status == _lastStatus) return;
            _lastGate = gate;
            _lastStatus = status;
            Plugin.Heartbeat("DAMAGE_CAPS", $"gate={gate} logic={status} display={_protectText}");
        }
        catch (Exception e)
        {
            Restore();
            Plugin.HeartbeatThrottled("DAMAGE_CAPS_ERR", e.GetType().Name + ": " + e.Message, 5);
        }
    }

    internal static void Restore()
    {
        _protectText = false;
        LogicDamageLimits.Request(0);
    }
}

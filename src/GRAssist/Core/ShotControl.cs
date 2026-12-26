using System;
using UnityEngine;

namespace GRAssist;

/// <summary>Game thread only. An already flying round can outlive the aim solution or the active window.</summary>
internal static class ShotControl
{
    internal const int ProjectileMask = unchecked((int)0xC0111811); // Layer.Mask.RayCastCartoonMaskWithPower

    internal static bool Allowed() => BlockReason() == null;

    // The trigger (including RageMode) and the shot hooks must agree on the same blockers.
    internal static string BlockReason()
    {
        try
        {
            if (!Settings.Enabled.Value) return "master-off";
            if (!Plugin.InLevel) return "not-in-level";
            if (Plugin.MenuOpen) return "menu-open";
            if (Plugin.ShopOpen) return "shop-open";
            if (Plugin.CapturedInput) return "capture";
            if (!Plugin.SafeFocused()) return "focus-lost";
            if (Plugin.PauseVisible) return "pause-panel";
            float clock = Time.timeScale;
            if (!(clock > 0f) || !float.IsFinite(clock)) return "paused";
            if (global::HeroCameraName.HeroCameraManager.InCG) return "cutscene";
            if (Extra.HeroDead) return "dead";
            return null;
        }
        catch { return "guard-unreadable"; }
    }

    // A target may leave the registry between selection and shot creation.
    internal static bool Registered(AimSolution sol)
    {
        try
        {
            if (sol.ObjPtr == IntPtr.Zero || GameApi.Ptr(sol.Obj) != sol.ObjPtr ||
                GameApi.Ptr(global::NewPlayerManager.GetPlayer(sol.TargetId)) != sol.ObjPtr ||
                sol.Obj.ObjectID != sol.TargetId) return false;
            var props = sol.Obj.playerProp;
            return props == null || props.Dead == 0;
        }
        catch { return false; }
    }
}

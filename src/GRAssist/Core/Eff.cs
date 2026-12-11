using System;

namespace GRAssist;

/// <summary>
/// v0.35.0 — the EFFECTIVE value of every switch 自动战斗 (<c>Auto/Enabled</c>) takes over. The user: "我想要一个只需要
/// 玩家操控视角和移动的功能，目标选择和开火（包括无扩散、无后座、子弹追踪）全都交给模组来实现".
///
/// 自动战斗 is an OVERRIDE, not a writer: it never touches the keys below (the removed 一键狂暴 wrote nine of them and
/// needed a 一键还原 to put them back). Every feature reads its switch through here, so turning 自动战斗 off returns
/// each one to its own value on the next read - the revert is structural. With 自动战斗 off every property is exactly
/// its own key.
///
/// Thread rule: only <c>ConfigEntry.Value</c> reads and System.Math - the status HUD reads <see cref="Auto"/> on the
/// RENDER thread (no Unity / IL2CPP call may happen here).
/// </summary>
internal static class Eff
{
    /// <summary>The FOV 自动战斗 uses for 静默自瞄 and 子弹追踪: any direction (the camera is the player's).</summary>
    public const float AutoFov = 180f;

    /// <summary>自动战斗 is on (under the master switch).</summary>
    public static bool Auto
    {
        get { try { return Settings.Enabled.Value && Settings.AutoCombat.Value; } catch { return false; } }
    }

    public static bool NoRecoil => Get(Settings.RecoilOff);
    public static bool NoSpread => Get(Settings.SpreadOff);
    public static bool NoAdsSnap => Get(Settings.AimNoAdsSnap);
    public static bool Silent => Get(Settings.SilentAim);
    public static bool Track => Get(Settings.BulletTracking);
    public static bool SelectAll => Get(Settings.AimSelectAll);
    public static bool LinkFire => Get(Settings.AutoFireLinkFire);
    /// <summary>v0.37.5: 双持两枪齐射 (AutoFire/DualWield) - the trigger also holds the right button while 獒乌 dual wields.</summary>
    public static bool DualFire => Get(Settings.AutoFireDualWield);
    public static bool Predict => Get(Settings.AimPredictLead);
    public static bool IgnoreInvincible => Get(Settings.AimIgnoreInvincible);
    /// <summary>v0.36.0: skip the 钱龙 decoys (Aim/SkipDecoys, default on).</summary>
    public static bool SkipDecoys => Get(Settings.AimSkipDecoys);
    /// <summary>The selection's visible-ray gate (Aim/RequireVisibleRay).</summary>
    public static bool AimVisible => Get(Settings.AimRequireVisible);
    /// <summary>The trigger's own fail-closed line of sight (AutoFire/RequireVisibleRay).</summary>
    public static bool FireVisible => Get(Settings.AutoFireRequireVisible);

    /// <summary>静默需按瞄准键 never applies under 自动战斗 (no key is held).</summary>
    public static bool SilentNeedBind
    {
        get { try { return !Auto && Settings.SilentNeedBind.Value; } catch { return false; } }
    }

    /// <summary>需按住瞄准键 (AutoFire/RequireAimBind) never applies under 自动战斗.</summary>
    public static bool FireNeedAimBind
    {
        get { try { return !Auto && Settings.AutoFireRequireAimBind.Value; } catch { return false; } }
    }

    public static float SilentFov
    {
        get { try { return Auto ? AutoFov : Math.Clamp(Settings.SilentAimMaxDeg.Value, 0.1f, 180f); } catch { return 15f; } }
    }

    public static float TrackFov
    {
        get { try { return Auto ? AutoFov : Math.Clamp(Settings.TrackFovDeg.Value, 1f, 180f); } catch { return 45f; } }
    }

    /// <summary>The trigger's range: under 自动战斗 the shared selection range (Aim/MaxRange) - one number, the mod's.</summary>
    public static float FireRange
    {
        get { try { return Auto ? Settings.AimMaxRange.Value : Settings.AutoFireMaxRange.Value; } catch { return 60f; } }
    }

    private static bool Get(BepInEx.Configuration.ConfigEntry<bool> e)
    {
        try { return e.Value || Auto; } catch { return false; }
    }
}

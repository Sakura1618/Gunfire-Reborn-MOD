using System;

namespace GRAssist;

/// <summary>
/// v0.35.0 — 自动战斗 (<c>Auto/Enabled</c>): the player steers the view and moves; the mod picks the target and fires
/// (the user: 「我想要一个只需要玩家操控视角和移动的功能，目标选择和开火（包括无扩散、无后座、子弹追踪）全都交给模组来实现」).
///
/// The behaviour itself is NOT here: it is the <see cref="Eff"/> override every feature reads (the trigger is armed
/// without its bind, 360 deg selection, 静默自瞄 + 子弹追踪 at 180 deg, 联动开火, 无扩散, 无后坐力, 弹道预判, 忽略无敌/空血,
/// 屏蔽武器吸附, both line-of-sight gates). This class only owns the in-game toggle key (<c>Auto/ToggleKey</c>, keyboard
/// only) and the <c>AUTO_COMBAT on|off</c> evidence line. Writes nothing but our own config entry.
/// </summary>
internal static class AutoCombat
{
    private static bool _last;

    public static void Tick()
    {
        try
        {
            if (Settings.Enabled.Value && Plugin.SafeFocused() && !Plugin.CapturedInput && !Plugin.MenuOpen && !Plugin.ShopOpen)
            {
                string key = Settings.AutoCombatKey.Value;
                if (!string.IsNullOrWhiteSpace(key) && !Binds.IsMouseToken(key) && Binds.DownEdge(key))
                {
                    bool v = !Settings.AutoCombat.Value;
                    Settings.AutoCombat.Value = v;
                    Plugin.Heartbeat("AUTO_COMBAT", "toggle key=" + key + " -> " + (v ? "on" : "off"));
                }
            }
            bool on = Eff.Auto;
            if (on == _last) return;
            _last = on;
            Plugin.Heartbeat("AUTO_COMBAT", on
                ? "on (trigger armed without bind; select=360 silent+track fov=180 linkFire noSpread noRecoil predict " +
                  "ignoreInvincible skipDecoys noAdsSnap visible gates; own keys untouched)"
                : "off (every switch back to its own value)");
        }
        catch (Exception e) { Plugin.HeartbeatThrottled("AUTO_COMBAT_ERR", e.GetType().Name + ": " + e.Message, 5.0); }
    }
}

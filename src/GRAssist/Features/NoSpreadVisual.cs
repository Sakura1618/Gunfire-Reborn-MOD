using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.23.1 — the VISUAL half of 无扩散 (<c>Aim/NoSpread</c>): hold the crosshair at its start size while a
/// shot's recoil budget is being spent. The shot itself is already centred by v0.22.0's <c>SPREAD_AIM</c>
/// prefix on <c>CArgBase.GetScreenRayEndPos</c>; this file only stops the HUD bloom.
///
/// Evidence: docs/evidence/nospread-visual-boss-skip-evidence.md §3 (build 25979701).
/// <list type="bullet">
/// <item><c>Sight_logic.Recoil()</c> RVA <c>0x11A9A90</c> (unique, 1 caller = <c>Update</c>): grows
/// <c>SightData.CurPosDis</c> (+0x18) out of the per-shot budget <c>CurRecoilSave</c> (+0x10), which
/// <c>Fire</c> re-seeds from <c>RecoilDis</c> on every shot. Zeroing the budget and skipping the method
/// stops the arms from opening.</item>
/// <item><c>Sight_logic.UpdateBulletTrack()</c> RVA <c>0x11AABE0</c> (unique, 1 caller = <c>Update</c>):
/// the separate bullet-track ring driven by <c>BulletRecoilNum</c> (+0x1C). Zeroing it lets the original
/// run its own recover branch, so the ring shrinks back instead of growing.</item>
/// <item><c>Sight_logic.BulletRecoil</c> (RVA 0x11A64C0) has <b>0</b> call sites in this build — not patched.</item>
/// </list>
///
/// Discipline: both prefixes are inert unless <c>General/Enabled &amp;&amp; Aim/NoSpread</c> and a live hero is
/// in a level; the only writes are the two per-shot animation budgets, whose natural rest value is 0, so
/// there is nothing to restore — turning the toggle off lets the game resume on the next shot.
/// <c>m_bulletTrackRadius</c> (the shot spread radius) is NOT touched.
/// </summary>
internal static class NoSpreadVisual
{
    private static bool _recoil, _track;
    private static int _applies, _recoilZero, _trackZero;
    private static float _lastLog, _lastSkipLog;

    // One cached SightData proxy per Sight_logic instance (the lookup is a dictionary read inside
    // get_SightData). Re-resolved whenever the instance pointer changes.
    private static object _sd;
    private static IntPtr _sdOwner;

    /// <summary>Install both prefixes. Called from <see cref="Plugin.Load"/> right after
    /// <c>Extra.PatchSpread()</c> (no game API is touched here - metadata + Harmony only).</summary>
    public static void Patch()
    {
        try
        {
            var t = GameApi.T("Sight_logic");
            var harmony = new Harmony("gra.assist.nospread");
            var pre = new HarmonyMethod(typeof(NoSpreadVisual).GetMethod(nameof(RecoilVisualPre),
                BindingFlags.Static | BindingFlags.NonPublic));
            var preTrack = new HarmonyMethod(typeof(NoSpreadVisual).GetMethod(nameof(BulletTrackVisualPre),
                BindingFlags.Static | BindingFlags.NonPublic));

            var m = HookGuard.Resolve(t, "Recoil", "");
            if (m != null && HookGuard.Reject(m, "Sight_logic.Recoil/0", "SPREAD_VISUAL_PATCH") == null &&
                HookGuard.Claim(m, "gra.assist.nospread"))
            {
                harmony.Patch(m, prefix: pre);
                _recoil = true;
            }

            var mt = HookGuard.Resolve(t, "UpdateBulletTrack", "");
            if (mt != null && HookGuard.Reject(mt, "Sight_logic.UpdateBulletTrack/0", "SPREAD_VISUAL_PATCH") == null &&
                HookGuard.Claim(mt, "gra.assist.nospread"))
            {
                harmony.Patch(mt, prefix: preTrack);
                _track = true;
            }
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("SPREAD_VISUAL_PATCH", "0/2 bind failed: " + e.GetType().Name + ": " + e.Message);
            return;
        }

        int n = (_recoil ? 1 : 0) + (_track ? 1 : 0);
        Plugin.Heartbeat("SPREAD_VISUAL_PATCH", n == 2
            ? "2/2 Sight_logic.Recoil/0 (RVA 0x11A9A90) + Sight_logic.UpdateBulletTrack/0 (RVA 0x11AABE0) -> bloom hold (Aim/NoSpread)"
            : n == 1
                ? "1/2 Sight_logic." + (_recoil ? "Recoil/0 (RVA 0x11A9A90)" : "UpdateBulletTrack/0 (RVA 0x11AABE0)") +
                  " bound; the other prefix did NOT bind - the crosshair bloom is only partly held (Aim/NoSpread)"
                : "0/2 no Sight_logic bloom prefix bound - 无扩散 keeps the shot-only SPREAD_AIM route");
    }

    /// <summary>True while the visual hold may run. Pure config/state read, no game API.</summary>
    private static bool Active
    {
        get
        {
            try { return Settings.Enabled.Value && Eff.NoSpread && Plugin.InLevel && !Extra.HeroDead; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Prefix on <c>Sight_logic.Recoil()</c>: zero the remaining recoil budget and skip the growth step, so
    /// <c>Move()</c> never enlarges <c>CurPosDis</c>. Returning false also skips this frame's
    /// <c>AdjustMaxDis</c>; the <c>Update</c> recover branch re-runs it with the same max while shrinking.
    /// </summary>
    private static bool RecoilVisualPre(object __instance)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("spread-visual-recoil"); return true; }   // v0.36.1: pass-through during our direct game call
        try
        {
            if (!Active) { SkipGate(); return true; }
            var sd = SightDataOf(__instance);
            if (sd == null) { Skip("no-sightdata"); return true; }
            if (GameApi.F(GameApi.GetInst(sd, "CurRecoilSave")) != 0f)
            {
                GameApi.SetInst(sd, "CurRecoilSave", 0f);      // -> set_CurRecoilSave (RVA 0x8CA280)
                _recoilZero++;
            }
            _applies++;
            VisualLog();
            return false;                                       // skip the bloom growth
        }
        catch (Exception e) { VisualErr(e); return true; }
    }

    /// <summary>
    /// Prefix on <c>Sight_logic.UpdateBulletTrack()</c>: zero the bullet-track budget and let the original run
    /// its own recover branch, so the ring shrinks instead of growing.
    /// </summary>
    private static bool BulletTrackVisualPre(object __instance)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("spread-visual-track"); return true; }   // v0.36.1: pass-through during our direct game call
        try
        {
            if (!Active) { Skip(Reason()); return true; }
            var sd = SightDataOf(__instance);
            if (sd == null) { Skip("no-sightdata"); return true; }
            if (GameApi.F(GameApi.GetInst(sd, "BulletRecoilNum")) != 0f)
            {
                GameApi.SetInst(sd, "BulletRecoilNum", 0f);    // -> set_BulletRecoilNum (RVA 0x8948E0)
                _trackZero++;
            }
            return true;                                        // original -> BulletRecover branch
        }
        catch (Exception e) { VisualErr(e); return true; }
    }

    private static object SightDataOf(object instance)
    {
        IntPtr p = GameApi.Ptr(instance);
        if (_sd != null && p == _sdOwner && p != IntPtr.Zero && GameApi.Alive(_sd)) return _sd;
        _sd = GameApi.GetInst(instance, "SightData");
        _sdOwner = p;
        return _sd;
    }

    private static string Reason()
    {
        try
        {
            if (!Settings.Enabled.Value) return "master-off";
            if (!Eff.NoSpread) return "off";
            if (!Plugin.InLevel) return "not-in-level";
            if (Extra.HeroDead) return "dead";
        }
        catch { }
        return "off";
    }

    private static void VisualLog()
    {
        float now = Time.realtimeSinceStartup;
        if (now - _lastLog < 2f) return;
        _lastLog = now;
        Plugin.Heartbeat("SPREAD_VISUAL", "apply=" + _applies + " recoilZero=" + _recoilZero +
            " trackZero=" + _trackZero + " (crosshair held at start; shot centred by SPREAD_AIM)");
    }

    private static void Skip(string reason)
    {
        if (!SkipDue()) return;
        Plugin.Heartbeat("SPREAD_VISUAL", "skip reason=" + reason);
    }

    /// <summary>Gate skip: the reason is computed only after the 5 s throttle passed, never per frame.</summary>
    private static void SkipGate()
    {
        if (!SkipDue()) return;
        Plugin.Heartbeat("SPREAD_VISUAL", "skip reason=" + Reason());
    }

    private static bool SkipDue()
    {
        try
        {
            float now = Time.realtimeSinceStartup;
            if (now - _lastSkipLog < 5f) return false;
            _lastSkipLog = now;
            return true;
        }
        catch { return false; }
    }

    private static void VisualErr(Exception e)
    {
        try { Plugin.HeartbeatThrottled("SPREAD_VISUAL_ERR", e.GetType().Name + ": " + e.Message, 5.0); } catch { }
    }
}

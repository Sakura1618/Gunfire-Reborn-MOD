using System;
using UnityEngine;
using HeroCamera = global::HeroCameraName.HeroCameraManager;

namespace GRAssist;

/// <summary>Only undo a third-person request we issued. Read the game's actual camera
/// and destination through the public interop properties. See review-052-evidence.md.</summary>
internal static class ThirdPersonView
{
    private static int _epoch = -1, _tries;
    private static bool _owned, _leaving;
    private static TpsMode _applied;
    private static float _retry, _deadline;
    private static AnimationCurve _immediate;

    internal static bool Active
    {
        get { try { return CameraManager.CurCameraMode == CameraMode.TPS; } catch { return false; } }
    }

    private static TpsMode Requested(string mode)
    {
        if (string.Equals(mode, "FIXED", StringComparison.OrdinalIgnoreCase)) return TpsMode.FIXED;
        if (string.Equals(mode, "LION_FREE", StringComparison.OrdinalIgnoreCase)) return TpsMode.LION_FREE;
        if (string.Equals(mode, "WIN_GOD", StringComparison.OrdinalIgnoreCase)) return TpsMode.WIN_GOD;
        return TpsMode.FREE;
    }

    private static bool Changing()
    {
        var state = HeroCamera.CSObject?.TryCast<global::HeroCameraName.NormalCS>();
        return state != null && state.isChanging;
    }

    private static bool ResetComplete() =>
        CameraManager.CurCameraMode != CameraMode.TPS && HeroCamera.TarCamMode != CameraMode.TPS;

    private static void Forget()
    {
        _owned = _leaving = false;
        _tries = 0;
        _retry = _deadline = 0f;
    }

    private static void Exit(float now, string why)
    {
        if (!_leaving)
        {
            _leaving = true;
            _tries = 0;
            _deadline = now + 4f;
            _retry = 0f;
        }
        if (ResetComplete()) { Forget(); return; }
        if (now >= _deadline)
        {
            if (Plugin.ShouldLog("TPS_EXIT_ERR", 5))
                Plugin.Heartbeat("TPS_EXIT_ERR", $"exit unconfirmed attempts={_tries} target={HeroCamera.TarCamMode}");
            Forget();
            return;
        }
        if (now < _retry || Changing()) return;
        _retry = now + 0.5f;
        _tries++;
        // The manager dereferences the curve. Never pass null or change CurCameraMode.
        if (_immediate == null) _immediate = AnimationCurve.Linear(0f, 0f, 0f, 0f);
        HeroCamera.ChangeToFpsMode(_immediate);
        if (_tries > 1 && !ResetComplete() && !Changing())
            HeroCamera.CSObject?.TryCast<global::HeroCameraName.NormalCS>()?.ChangeToFpsMode(0f);
        bool done = ResetComplete();
        Plugin.Heartbeat("TPS", $"off reason={why} ok={(done ? 1 : 0)} attempt={_tries} target={HeroCamera.TarCamMode}");
        if (done) Forget();
    }

    internal static void Tick()
    {
        try
        {
            if (_epoch != Plugin.LevelEpoch)
            {
                _epoch = Plugin.LevelEpoch;
                Forget();
            }
            if (!Plugin.InLevel) { Forget(); return; }
            bool enabled = Settings.Enabled.Value && Settings.TpsEnable.Value;
            if (!enabled && !_owned && !_leaving) return;
            if (HeroCamera.InCG) return;
            float now = Time.realtimeSinceStartup;
            bool want = enabled && !Extra.HeroDead && global::HeroCtrlMgr.HeroLive();
            var requested = Requested(Settings.TpsMode.Value?.Trim());
            if (_leaving || (_owned && (!want || _applied != requested)))
            {
                Exit(now, want ? "mode-change" : "disabled-or-dead");
                // Enter on a later tick using the current settings. If the user
                // disables or changes the preset during exit, no stale request runs.
                return;
            }
            if (!want || now < _retry || Changing()) return;
            if (CameraManager.CurCameraMode == CameraMode.TPS || HeroCamera.TarCamMode == CameraMode.TPS)
                return; // includes a skill's own camera
            if (HeroCamera.CSObject == null) return;
            _retry = now + 0.5f;
            HeroCamera.ChangeToTpsMode(requested, 0f);
            _owned = true;
            _applied = requested;
            if (Plugin.ShouldLog("TPS_ENTER", 1))
                Plugin.Heartbeat("TPS", $"on mode={requested} cur={CameraManager.CurCameraMode} target={HeroCamera.TarCamMode}");
        }
        catch (Exception ex)
        {
            _retry = Time.realtimeSinceStartup + 0.5f;
            if (Plugin.ShouldLog("TPS_ERR", 5)) Plugin.Heartbeat("TPS_ERR", ex.GetType().Name + ": " + ex.Message);
        }
    }
}

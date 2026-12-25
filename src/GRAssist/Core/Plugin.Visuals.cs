using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GRAssist;

// CameraBoom is the TPS follow rig, separate from ThirdPersonCamera. This hook never
// applies aim or FOV. See docs/evidence/assist-051-evidence.md.
public partial class Plugin
{
    private static int _boomFrame = -2, _projectedFrame = -2, _projectedEpoch = -1;
    private static bool _boomBound;
    private static string _visualRoute;

    private static void PatchWorldProjection()
    {
        const string tag = "ESP_CAMERA_PATCH", owner = "gra.assist.worldprojection";
        try
        {
            var method = HookGuard.Resolve(typeof(global::CameraBoom), "LateUpdate", "");
            var reason = method == null ? "missing" : HookGuard.Reject(method, "CameraBoom.LateUpdate", tag);
            if (reason != null || !HookGuard.Claim(method, owner))
            {
                Heartbeat(tag, "0/1 reason=" + (reason ?? "already claimed"));
                return;
            }
            var post = typeof(Plugin).GetMethod(nameof(AfterCameraBoom), BindingFlags.Static | BindingFlags.NonPublic);
            new Harmony(owner).Patch(method, postfix: new HarmonyMethod(post));
            _boomBound = true;
            Heartbeat(tag, "1/1 CameraBoom.LateUpdate rva=" + HookGuard.RvaText(method));
        }
        catch (Exception ex) { Heartbeat(tag, "0/1 " + ex.Message); }
    }

    private static void AfterCameraBoom()
    {
        if (!_gameReady || !InLevel || !ImGuiBackend.Active || HookGuard.InGameCall) return;
        try
        {
            int frame = Time.frameCount;
            if (frame != _lastDriveFrame || _boomFrame == frame || CameraManager.CurCameraMode != CameraMode.TPS)
                return;
            _boomFrame = frame;
            using var timing = CombatPerf.Measure(CombatPerf.Area.UiTick);
            PublishView(frame, "tps-boom");
        }
        catch (Exception ex)
        {
            Esp.ClearWorld();
            if (ShouldLog("ESP_CAMERA_ERR", 5)) Heartbeat("ESP_CAMERA_ERR", ex.Message);
        }
    }

    private static void WorldTick()
    {
        int frame = Time.frameCount;
        if (!Settings.Enabled.Value || ShopVisible)
        {
            Esp.ClearWorld();
            _projectedFrame = -2;
            return;
        }
        bool third = InLevel && CameraManager.CurCameraMode == CameraMode.TPS;
        // Defer while the actual TPS callback is arriving. During a transition or if a
        // character uses a different rig, keep drawing with the game's current camera.
        if (third && _boomBound && _boomFrame == frame - 1 && _projectedFrame == frame - 1 &&
            _projectedEpoch == LevelEpoch) return;
        PublishView(frame, third ? "tps-fallback" : "main");
    }

    private static void PublishView(int frame, string route)
    {
        if (!Settings.Enabled.Value || ShopVisible) { Esp.ClearWorld(); return; }
        var camera = EspFeature.ViewCamera();
        if (camera == null || Screen.width <= 0 || Screen.height <= 0)
        {
            Esp.ClearWorld();
            return;
        }
        Esp.CollectWorld(camera);
        _projectedEpoch = LevelEpoch;
        _projectedFrame = frame;
        if (_visualRoute != route && ShouldLog("ESP_CAMERA", 0.5))
        {
            _visualRoute = route;
            Heartbeat("ESP_CAMERA", $"route={route} frame={frame} mode={CameraManager.CurCameraMode} camera={camera.name} fov={camera.fieldOfView:F1}");
        }
    }
}

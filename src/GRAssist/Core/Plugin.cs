using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace GRAssist;

// RULE (v0.18.1, every Harmony patch on a game/IL2CPP method - see HookGuard.cs and dgw2_crash.log of
// 2026-10-12): bind by name + EXACT parameter types (never by parameter count) and call HookGuard.Reject()
// before Patch(). The IL2CPP Harmony backend detours the method's NATIVE address and marshals the raw
// arguments into managed objects from the PATCHED method's own parameter list, so patching a folded (ICF
// shared) address feeds the trampoline another method's argument layout; a non-null garbage "object pointer"
// there is a hard AccessViolation, not a managed exception. A null object argument is safe
// (Il2CppObjectPool.Get<T> returns null for IntPtr.Zero), a wrong one is fatal. Declaring a hook parameter as
// IntPtr does NOT help: the marshalling is generated from the patched method, not from the hook.

/// <summary>
/// Plugin entry point and lifecycle (load-time binding, the tick/late-hook detours, the injected behaviour).
/// The class is split by responsibility:
/// <list type="bullet">
/// <item><description><c>Plugin.cs</c> — Load(), Harmony binding, tick + late hooks, behaviour, RestoreAll.</description></item>
/// <item><description><c>Plugin.Loop.cs</c> — GameReady gate, Drive(), PERF/COST probes, watchdog.</description></item>
/// <item><description><c>Plugin.Input.cs</c> — menu toggle, ImGui tick, focus/pause/shop guard, bind capture, config reload.</description></item>
/// <item><description><c>Plugin.Log.cs</c> — the heartbeat writer.</description></item>
/// </list>
/// </summary>
[BepInPlugin("gra.assist", "GRAssist", BuildInfo.Version)]
public partial class Plugin : BasePlugin
{
    internal static ManualLogSource PluginLog;
    internal static string HeartbeatPath;
    internal static Plugin Instance;

    // Concrete game Update() methods proven to fire (six at the menu, three more in-level).
    // MonoBehaviour itself declares no Update — see docs/dev/game-loop.md.
    private static readonly string[] TickTargets =
    {
        "InControlManager", "MainManager", "GameManager", "CameraCtrl", "CameraMoveRotate",
        "FontManager", "CoolDownManager", "CommonNotifyManager",
        "LoadingPanelNew_logic", "LoginPanel_logic", "LoadingNoticePanel_Logic"
    };

    private static readonly AimFeature Aim = new();
    private static readonly AutoFireFeature AutoFire = new(Aim);
    private static readonly EspFeature Esp = new();
    // v0.24.0 — 连跳: the synthetic-Space auto-bhop. Owns no hook and no game state; it only presses Space.
    private static readonly BhopFeature Bhop = new();
    // v0.25.0 — 一键回收: iterates the map's recyclable dropped weapons and recycles them one by one.
    private static readonly RecycleFeature Recycle = new();

    private static GRAssistBehaviour _behaviour;
    private static int _lastDriveFrame = -1;
    private static volatile bool _menuOpen;

    // ---- ImGui backend state (read from the render thread) -----------------------------------
    internal static bool MenuOpen => _menuOpen;
    internal static string Capturing => _capture;
    // v0.35.0: only the HUD's snapshots are left - the panel shows no live status any more (the 调试 page's raw block,
    // the 子弹 page's counters, the trigger settle / route, the bhop / third-person status rows are gone with their pages).
    internal static volatile bool AimActiveSnapshot;
    internal static volatile int AimTargetSnapshot = -1;
    internal static volatile float AimDistSnapshot;                 // v0.18.0: the HUD's target distance (m)
    internal static volatile bool AutoFireFiringSnapshot;
    internal static volatile bool FlightActiveSnapshot, InstantActiveSnapshot;
    private static bool _imguiActiveLogged;
    private static double _lastStatusRefresh;
    private static bool _cursorHiddenByUs;

    /// <summary>
    /// Render-thread readable flag: true only while the ImGui panel is open, the game window is focused and
    /// <c>GUI/HideGameCursor</c> is on — i.e. while we have hidden the game cursor and must draw our own.
    /// </summary>
    internal static volatile bool HideCursorActive;

    public override void Load()
    {
        PluginLog = base.Log;
        Instance = this;
        PluginLog.LogInfo("GRAssist loaded");

        string pluginDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
        if (string.IsNullOrEmpty(pluginDir)) pluginDir = Paths.PluginPath;
        string diagnosticsDir = ResolveDiagnosticsDirectory(pluginDir);
        HeartbeatPath = Path.Combine(diagnosticsDir, "plugin-heartbeat.log");
        try { Directory.CreateDirectory(diagnosticsDir); } catch { }
        // v0.20.3: archive the PREVIOUS session's logs before the first write of this one. File IO only -
        // no game API here (the native imgui log is rotated before NativeLibrary.Load in ImGuiBackend.Init).
        foreach (var note in LogArchive.Startup(diagnosticsDir))
            Heartbeat("LOG_RETENTION", note);
        Heartbeat("LOAD", "GRAssist loaded v" + BuildInfo.Version + " (verified against game build " + BuildInfo.GameBuildId + ")");

        string buildCheck = HookGuard.BuildCheck();
        Heartbeat("HOOK_BUILD", buildCheck);
        if (!HookGuard.VerifiedBuild)
        {
            PluginLog.LogWarning(buildCheck);
            return;
        }

        GameApi.Log = PluginLog;
        GameApi.Index();

        try { Settings.Bind(Config); Heartbeat("CONFIG", $"bound ({Config.ConfigFilePath})"); }
        catch (Exception e)
        {
            PluginLog.LogError("[config] bind failed: " + e);
            Heartbeat("CONFIG_ERR", e.Message);
            return; // Never start feature hooks with a partially bound configuration.
        }

        // T2(b): prove once, at startup, which keys the menu actually listens for.
        Heartbeat("MENU_KEY",
            $"primary='{Settings.MenuKey.Value}' -> {Settings.MenuKeyCode} | fallback='{Settings.MenuKeyFallback.Value}' -> {Settings.MenuFallbackCode}");
        Heartbeat("BIND", $"aim='{Settings.AimBind.Value}' -> {Binds.Label(Settings.AimBind.Value)} mode={Settings.AimTriggerMode.Value} lock={Settings.AimLockMode.Value} " +
                          $"| autofire='{Settings.AutoFireBind.Value}' -> {Binds.Label(Settings.AutoFireBind.Value)} mode={Settings.AutoFireTriggerMode.Value}");

        CheckLegacyDuplicate();

        // The Dear ImGui backend (native cimgui.dll: imgui_impl_dx11/win32 + the IDXGISwapChain::Present hook) is the
        // ONLY user interface since v0.33.0 - the Unity-IMGUI fallback menu/ESP was removed. A failure is logged and
        // the plugin keeps running headless (config file + hot reload still work).
        try
        {
            ImGuiBackend.Init(pluginDir, Path.Combine(diagnosticsDir, "graassist-imgui.log"));
            Heartbeat("IMGUI_LOAD", $"dir='{pluginDir}' {ImGuiBackend.LoadNote}");
            if (!ImGuiBackend.Loaded)
                Heartbeat("IMGUI_UNAVAILABLE", "no panel/ESP/HUD this session (cimgui.dll missing or failed to load); " +
                    "edit BepInEx\\config\\gra.assist.cfg instead - it is hot-reloaded once per second");
        }
        catch (Exception e)
        {
            Heartbeat("IMGUI_LOAD_ERR", e.GetType().Name + ": " + e.Message);
        }

        PatchTickSources();
        PatchLateHooks();
        PatchWorldProjection();
        SmithUpgrade.Patch();
        Extra.PatchRecoil();    // v0.9.0 §5: prefix on CameraCtrl.Recoil (skipped while the toggle is on)
        Extra.PatchSpread();    // v0.9.0 §6: postfix CArgBase.GetSpreadAccuracy + prefix VectorShiftForAttDir
        NoSpreadVisual.Patch(); // v0.23.1: Sight_logic.Recoil/UpdateBulletTrack prefixes -> hold the crosshair bloom
        NoticeSkip.Patch();     // v0.21.0: true skip - MainProcess.Init*Notice.Start + LoadingNoticePanel_Logic.ShowNotice
        PickupRange.Patch();    // v0.19.0: postfix on OCDrop.OCDropBase.UpdateGuidanceEffect (drop pickup range)
        Flight.Patch();
        MoveSpeed.Patch();      // v0.37.0: 移速调节 - postfix on HeroMoveMotor.GetDesiredHorizontalVelocity (only while enabled)
        InteractFire.Patch();   // v0.37.7: 开火时可互动 - prefix on TriggerManager.BeginTriggerTimer (only while enabled)
        DemonDrop.Patch();      // v0.39.0: 自动激活妖气掉落物 - pre+post on OCDrop.OCDropDemon.CanOPTimerCallBack (only while enabled)
        DpsMeter.Patch();       // v0.38.0: 秒伤统计 - prefix on s2cnetwar.GS2CWStatusHP + pre/post on MainManager.RecWarReport (read-only)
        SilentAim.Patch();      // v0.15.0: 静默自瞄 - postfix on CArgBase.GetScreenRayEndPos (only while enabled)
        BulletTracking.Patch(); // 子弹追踪 - prefix on RayCastCartoon.HitTargetCtrl (only while enabled)
        InstantHit.PatchTrace(); // Separate native homing projectile path, before its acceleration update.
        InstantHit.PatchSteps();
        InstantHit.PatchStreams();
        InstantHit.PatchBeam();
        InstantHit.PatchPhysical();
        // v0.20.2: one line that proves the single-detour invariant (total == unique, duplicates == 0).
        Heartbeat("PATCH_OWNERS", HookGuard.Summary());
        // NOTE: no game-API call may happen here (v0.4.0 SettingManager incident). Every game type access is gated
        // behind GameReady() (see Plugin.Loop.cs).

        // T1: register the injected type now, but create the GameObject lazily on the first patched game tick.
        try
        {
            ClassInjector.RegisterTypeInIl2Cpp<GRAssistBehaviour>();
            Heartbeat("INJECT_REG", "GRAssistBehaviour registered (instance deferred to first tick)");
        }
        catch (Exception e)
        {
            PluginLog.LogError("[inject] RegisterTypeInIl2Cpp failed: " + e);
            Heartbeat("INJECT_ERR", e.Message);
        }
    }

    private static string ResolveDiagnosticsDirectory(string pluginDir)
    {
        string locationFile = Path.Combine(pluginDir, "GRAssist.workspace");
        if (File.Exists(locationFile))
        {
            try
            {
                string directory = File.ReadAllText(locationFile).Trim();
                if (Path.IsPathFullyQualified(directory) && Directory.Exists(directory)) return directory;
                PluginLog.LogWarning($"[diagnostics] Workspace directory is unavailable: '{directory}'");
            }
            catch (IOException e)
            {
                PluginLog.LogWarning($"[diagnostics] {e.Message}");
            }
            catch (UnauthorizedAccessException e)
            {
                PluginLog.LogWarning($"[diagnostics] {e.Message}");
            }
        }
        return Path.Combine(Paths.BepInExRootPath, "cache", "GRAssist");
    }

    /// <summary>
    /// Deterministic guard for the pre-0.4.0 flat layout: BepInEx enumerates root-level *.dll
    /// before subfolders, so a leftover BepInEx\plugins\GRAssist.dll (v0.3.0, same GUID
    /// "gra.assist") can shadow this build. Warn loudly and record where THIS assembly loaded from.
    /// </summary>
    private void CheckLegacyDuplicate()
    {
        try
        {
            var legacy = Path.Combine(Paths.PluginPath, "GRAssist.dll");
            if (File.Exists(legacy))
            {
                var msg = $"LEGACY DUPLICATE PLUGIN PRESENT: {legacy} (pre-0.4.0 flat layout, GUID gra.assist). " +
                          "BepInEx will load both; only one can win and root-level *.dll enumerate first, so v0.3.0 may " +
                          "shadow this build. DELETE THAT FILE.";
                PluginLog.LogError("[duplicate] " + msg);
                Heartbeat("DUPLICATE_LEGACY", msg);
            }
            else
            {
                Heartbeat("DUPLICATE_LEGACY", "none - ok");
            }

            var asm = typeof(Plugin).Assembly;
            Heartbeat("ASSEMBLY", $"this build: version={asm.GetName().Version} location='{asm.Location}' pluginPath={Paths.PluginPath}");
        }
        catch (Exception e) { Heartbeat("DUPLICATE_CHECK_ERR", e.GetType().Name + ": " + e.Message); }
    }

    // ---- ticking ---------------------------------------------------------------------------

    private static void PatchTickSources()
    {
        var harmony = new Harmony("gra.assist.tick");
        var post = new HarmonyMethod(typeof(Plugin).GetMethod(nameof(TickPostfix), BindingFlags.Static | BindingFlags.NonPublic));
        int patched = 0;
        foreach (var name in TickTargets)
        {
            try
            {
                var t = GameApi.T(name);
                if (t == null) { PluginLog.LogWarning($"[tick] target {name} not found"); continue; }
                var m = HookGuard.Resolve(t, "Update", "");
                if (m == null) { PluginLog.LogWarning($"[tick] {name}.Update not found"); continue; }
                // v0.18.1: a 0-parameter lookup is already exact; every candidate still passes HookGuard so no
                // folded stub address can ever be detoured (the RVA is logged for the audit trail).
                var why = HookGuard.Reject(m, name + ".Update/0", "TICK_PATCH");
                if (why != null) { PluginLog.LogWarning($"[tick] {name}.Update skipped: {why}"); continue; }
                if (!HookGuard.Claim(m, "gra.assist.tick"))
                {
                    PluginLog.LogWarning($"[tick] {name}.Update already patched by {HookGuard.OwnerOf(m)}");
                    continue;
                }
                harmony.Patch(m, postfix: post);
                patched++;
                PluginLog.LogInfo($"[tick] patched {t.FullName}.Update (rva={HookGuard.RvaText(m)})");
            }
            catch (Exception e) { PluginLog.LogWarning($"[tick] patch {name} failed: {e.Message}"); }
        }
        Heartbeat("TICK_PATCH", $"patched {patched}/{TickTargets.Length}");
    }

    // ---- v0.4.9 late hooks -------------------------------------------------------------------

    /// <summary>
    /// Game <c>LateUpdate</c>s that run after the camera controller has written the camera rotation.
    /// The pull re-asserts its pending rotation from a postfix on whichever of these fires last in the
    /// frame (bounded by the same per-frame cap). Logged as <c>LATE_PATCH</c>; the applied hook is named in
    /// each <c>*_PULL</c> line.
    /// </summary>
    private static readonly string[] LateHookTargets = { "ThirdPersonCamera", "MainManager", "GameManager" };

    private static void PatchLateHooks()
    {
        var harmony = new Harmony("gra.assist.latehooks");
        var post = new HarmonyMethod(typeof(Plugin).GetMethod(nameof(LateHookPostfix), BindingFlags.Static | BindingFlags.NonPublic));
        int ok = 0;
        foreach (var name in LateHookTargets)
        {
            try
            {
                var t = GameApi.T(name);
                if (t == null) { PluginLog.LogWarning($"[late] target {name} not found"); continue; }
                var m = HookGuard.Resolve(t, "LateUpdate", "");
                if (m == null) { PluginLog.LogWarning($"[late] {name}.LateUpdate not found"); continue; }
                var why = HookGuard.Reject(m, name + ".LateUpdate/0", "LATE_PATCH");
                if (why != null) { PluginLog.LogWarning($"[late] {name}.LateUpdate skipped: {why}"); continue; }
                if (!HookGuard.Claim(m, "gra.assist.latehooks"))
                {
                    PluginLog.LogWarning($"[late] {name}.LateUpdate already patched by {HookGuard.OwnerOf(m)}");
                    continue;
                }
                harmony.Patch(m, postfix: post);
                ok++;
                PluginLog.LogInfo($"[late] patched {t.FullName}.LateUpdate (rva={HookGuard.RvaText(m)})");
            }
            catch (Exception e) { PluginLog.LogWarning($"[late] patch {name} failed: {e.Message}"); }
        }
        Heartbeat("LATE_PATCH", $"patched {ok}/{LateHookTargets.Length} LateUpdate hook(s): {string.Join(",", LateHookTargets)}");
    }

    private static void LateHookPostfix(MethodBase __originalMethod)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("late"); return; }   // v0.36.1: pass-through during our direct game call
        try
        {
            // Late hooks must never advance the boot stability counter.
            if (!_gameReady || _lastDriveFrame != Time.frameCount || IsLoadingScene(FrameScene())) return;
            string hook = __originalMethod?.DeclaringType?.Name ?? "late";
            Aim.LateApply(hook);
            Extra.LateApply(hook);   // v0.9.0 §3: the FOV write rides the same late hook (after the game's camera update)
        }
        catch { }
    }

    private static void TickPostfix(MethodBase __originalMethod)
    {
        if (HookGuard.InGameCall) { HookGuard.NoteHookInCall("tick"); return; }   // v0.36.1: pass-through during our direct game call
        try
        {
            if (_behaviour == null) EnsureBehaviour(__originalMethod);

            int frame = Time.frameCount;
            if (frame == _lastDriveFrame) return;   // many Update()s fire per frame -> drive once
            _lastDriveFrame = frame;
            Drive();
        }
        catch (Exception e)
        {
            HeartbeatThrottled("TICK_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    private static int _createAttempts;

    private static void EnsureBehaviour(MethodBase firstTick)
    {
        if (_behaviour != null) return;
        if (_createAttempts >= 3) return;   // never hammer creation/logging every frame
        _createAttempts++;
        try
        {
            var go = new GameObject("GRAssist");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _behaviour = go.AddComponent<GRAssistBehaviour>();
            Heartbeat("BEHAVIOUR_CREATE",
                $"lazy on first tick ({firstTick.DeclaringType?.Name}.{firstTick.Name}) frame={Time.frameCount} " +
                $"compNull={_behaviour == null} dontDestroy=true attempt={_createAttempts}");
        }
        catch (Exception e)
        {
            PluginLog.LogError("[behaviour] lazy create failed: " + e);
            Heartbeat("BEHAVIOUR_ERR", $"attempt={_createAttempts} " + e.Message);
        }
    }

    private static readonly HashSet<string> _loggedMessages = new(StringComparer.Ordinal);

    internal static void OnBehaviourMessage(string which)
    {
        if (!_loggedMessages.Add(which)) return;   // Update fires every frame - log the first only
        Heartbeat("BEHAVIOUR_" + which.ToUpperInvariant(), which + " fired (first)");
    }

    /// <summary>Stop everything that holds input or hides the cursor (panel button and quit). Feature reverts
    /// (FOV / outline / recoil / pickup / TPS) run from their own ticks on disable.</summary>
    internal static void RestoreAll()
    {
        FlightActiveSnapshot = InstantActiveSnapshot = false;
        try { Flight.Restore("restore"); } catch { }
        try { InteractFire.Release(); } catch { }
        try { DamageCaps.Restore(); } catch { }
        try { SmithUpgrade.Stop("restore", true); } catch { }
        try { Esp.ClearWorld(); } catch { }
        try { Aim.Restore(); } catch { }
        try { AutoFire.ForceRelease("restore"); } catch { }
        try { Bhop.ForceRelease("restore"); } catch { }      // never leave a synthetic Space down
        try { Recycle.ForceRelease("restore"); } catch { }   // never leave the recycle key down
        try { AutoSkill.ForceRelease("restore"); } catch { } // v0.42.0: forget a pending skill "up" (a no-op in the game)
        try
        {
            if (_cursorHiddenByUs || HideCursorActive)
            {
                Cursor.visible = true;
                _cursorHiddenByUs = false;
                HideCursorActive = false;
                Heartbeat("GUI_CURSOR", "restored gameCursorVisible=True");
            }
        }
        catch { }
        Heartbeat("RESTORE_ALL", "aim pull stopped, synthetic input released, cursor restored; no settings file touched");
    }

    // ---- read-only accessors for the shot hooks (SilentAim / BulletTracking) ---------------------
    // v0.34.0: the hooks read the ONE shared solution (Features/AimSolution.cs) - identity, generation, live anchor,
    // velocity, LOS - instead of five loose values of the pull. Game thread only (the hooks run in the game's update).
    internal static AimSolution AimSolutionNow { get { try { return Aim.Solution; } catch { return null; } } }
    internal static bool AimBindHeld { get { try { return Aim.BindHeld; } catch { return false; } } }
}

/// <summary>
/// Injected component, created lazily on the first patched game tick with DontDestroyOnLoad. Its only job since
/// v0.33.0 is the quit-time restore (the IMGUI OnGUI draw hook was removed together with the fallback menu).
/// </summary>
public class GRAssistBehaviour : MonoBehaviour
{
    public GRAssistBehaviour(IntPtr ptr) : base(ptr) { }

    private void Awake() { Plugin.OnBehaviourMessage("Awake"); }
    private void Start() { Plugin.OnBehaviourMessage("Start"); }
    private void OnApplicationQuit() { Plugin.RestoreAll(); }
}

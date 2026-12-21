using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using ImGuiNET;

namespace GRAssist;

/// <summary>
/// v0.7.0 — managed side of the native Dear ImGui backend.
///
/// The native DLL (<c>cimgui.dll</c>, built by <c>GRMod\tools\build_graassist_native.ps1</c>) hosts the
/// official <c>imgui_impl_dx11</c> + <c>imgui_impl_win32</c> backends, hooks
/// <c>IDXGISwapChain::Present</c>/<c>Present1</c>/<c>ResizeBuffers</c>, and exports the cimgui C API plus a
/// tiny <c>GrImGui_*</c> control API. This class loads it, points <see cref="ImGui"/>'s
/// <c>[DllImport("cimgui")]</c> at that file, and supplies the two callbacks the native side invokes on the
/// game's render thread:
/// <list type="bullet">
/// <item><description><b>config</b> — once, after the ImGui context exists and <i>before</i> the first
/// backend NewFrame (the font atlas is built there, so fonts must be added here);</description></item>
/// <item><description><b>frame</b> — every frame, between <c>ImGui::NewFrame()</c> and
/// <c>ImGui::Render()</c>: draws the ESP (foreground draw list) and the menu.</description></item>
/// </list>
///
/// Everything here runs on the <b>render thread</b> (Present). It therefore never touches a Unity or game
/// API: the ESP geometry is computed on the main thread by <see cref="EspFeature"/> and only drawn here, and
/// every settings write the menu performs is queued for the main thread (<see cref="ImGuiUi.PostSet"/>).
/// </summary>
internal static class ImGuiBackend
{
    public const string NativeName = "cimgui.dll";

    /// <summary>Native DLL loaded.</summary>
    public static bool Loaded { get; private set; }

    /// <summary>Native side reached its first rendered frame — the ImGui menu/ESP are the live UI.</summary>
    public static bool Active { get; private set; }

    public static int BbWidth { get; private set; }
    public static int BbHeight { get; private set; }
    public static long FrameCount { get; private set; }
    public static double LastFrameMs { get; private set; }
    public static int StatusBits { get; private set; }

    public static string LoadNote { get; private set; } = "not attempted";
    public static string FontNote { get; private set; } = "not probed";
    public static bool FontHasCjk { get; private set; }
    public static float RasterSize { get; private set; }

    // ---- native ABI (GRMod\src\GRAssist\native\graassist_imgui.cpp) ----
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GrCallback();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GrSetCallback(GrCallback fn);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GrSetLogPath(IntPtr path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GrInt();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long GrLong();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate double GrDouble();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GrSetInt(int value);

    private static IntPtr _lib;
    private static GrSetCallback _setConfigCb, _setFrameCb;
    private static GrSetLogPath _setLogPath;
    private static GrInt _status, _bbW, _bbH, _mouseDownMask;
    private static GrSetInt _setMousePassthrough;
    // v0.7.6 (item D4)
    private static GrInt _mouseForwarded, _mouseSwallowed, _lastMouseMsg;
    private static GrInt _physicalLeftDown;   // v0.32.0 (review #9)
    private static GrInt _physicalRightDown;  // v0.37.5 (dual-wield trigger)
    private static GrSetInt _setPaused;
    private static GrLong _frameCount;
    private static GrDouble _lastMs;
    // v0.36.4: on-demand glyphs (optional - an older cimgui.dll keeps the baked set, see FontGlyphs)
    private static GrSetCallback _setFontCb;
    private static GrCallback _requestFontRebuild;
    private static GrInt _fontRebuilds;
    private static Action _requestRebuildAction;
    private static GrCallback _configCb, _frameCb, _fontCb;      // must stay rooted: native holds raw pointers

    /// <summary>v0.36.4: font atlas rebuilds the native side performed since load (-1 = native too old).</summary>
    public static int FontRebuilds { get; private set; } = -1;

    private static float _appliedScale;
    private static bool _inFrame;
    private static long _lastFrames = -1;
    private static long _lastFrameChangeMs;

    /// <summary>Native side stopped presenting (or never got there). Since v0.33.0 there is no fallback UI: while
    /// stalled the ESP is simply not collected (Plugin.ImGuiTick gates on <see cref="Active"/>).</summary>
    public static bool Stalled { get; private set; }

    /// <summary>Load the native DLL and hand it our callbacks. Never throws; returns a note for the log.</summary>
    public static void Init(string pluginDir, string logPath)
    {
        try
        {
            string path = Path.Combine(pluginDir, NativeName);
            if (!File.Exists(path)) { LoadNote = "native-missing:" + path; return; }

            // ImGui.NET declares [DllImport("cimgui")]; resolve that name to our file before the first use.
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(ImGui).Assembly, (name, asm, searchPath) =>
                    string.Equals(name, "cimgui", StringComparison.OrdinalIgnoreCase)
                        ? NativeLibrary.Load(path)
                        : IntPtr.Zero);
            }
            catch (InvalidOperationException) { /* a resolver is already installed for this assembly */ }

            // DllMain logs before the native control functions can be bound.
            const string logPathVariable = "GRASSIST_IMGUI_LOG_PATH";
            string previousLogPath = Environment.GetEnvironmentVariable(logPathVariable);
            try
            {
                Environment.SetEnvironmentVariable(logPathVariable, logPath);
                _lib = NativeLibrary.Load(path);
            }
            finally
            {
                Environment.SetEnvironmentVariable(logPathVariable, previousLogPath);
            }
            _setConfigCb = Bind<GrSetCallback>("GrImGui_SetConfigCallback");
            _setFrameCb = Bind<GrSetCallback>("GrImGui_SetFrameCallback");
            _setLogPath = Bind<GrSetLogPath>("GrImGui_SetLogPath");
            _status = Bind<GrInt>("GrImGui_Status");
            _bbW = Bind<GrInt>("GrImGui_BackbufferWidth");
            _bbH = Bind<GrInt>("GrImGui_BackbufferHeight");
            _frameCount = Bind<GrLong>("GrImGui_FrameCount");
            _lastMs = Bind<GrDouble>("GrImGui_LastFrameMillis");
            // v0.7.1: optional - a stale native DLL must not stop the plugin from loading.
            _setMousePassthrough = TryBind<GrSetInt>("GrImGui_SetMousePassthrough");
            _mouseDownMask = TryBind<GrInt>("GrImGui_MouseDownMask");
            // v0.7.6 (item D4): the paused swallow gate + the mouse-message accounting (also optional).
            _setPaused = TryBind<GrSetInt>("GrImGui_SetPaused");
            _mouseForwarded = TryBind<GrInt>("GrImGui_MouseForwarded");
            _mouseSwallowed = TryBind<GrInt>("GrImGui_MouseSwallowed");
            _lastMouseMsg = TryBind<GrInt>("GrImGui_LastMouseMsg");
            // v0.32.0 (review #9): optional - an older cimgui.dll simply reports "unknown" (-1).
            _physicalLeftDown = TryBind<GrInt>("GrImGui_PhysicalLeftDown");
            // v0.37.5: optional - without it the dual-wield trigger never synthesises the right button.
            _physicalRightDown = TryBind<GrInt>("GrImGui_PhysicalRightDown");
            // v0.36.4: optional - without them the atlas keeps the baked set (UI + game-name characters).
            _setFontCb = TryBind<GrSetCallback>("GrImGui_SetFontCallback");
            _requestFontRebuild = TryBind<GrCallback>("GrImGui_RequestFontRebuild");
            _fontRebuilds = TryBind<GrInt>("GrImGui_FontRebuilds");

            _configCb = OnConfig;
            _frameCb = OnFrame;
            _fontCb = OnFontRebuild;
            if (_requestFontRebuild != null && _setFontCb != null) _requestRebuildAction = () => _requestFontRebuild();
            if (_setLogPath != null && logPath != null)
            {
                IntPtr nativePath = Marshal.StringToHGlobalAnsi(logPath);
                try { _setLogPath(nativePath); }
                finally { Marshal.FreeHGlobal(nativePath); }
            }
            _setConfigCb?.Invoke(_configCb);
            _setFrameCb?.Invoke(_frameCb);
            _setFontCb?.Invoke(_fontCb);

            Loaded = true;
            LoadNote = "ok handle=0x" + _lib.ToInt64().ToString("X");
        }
        catch (Exception e)
        {
            LoadNote = e.GetType().Name + ": " + e.Message;
            Loaded = false;
        }
    }

    private static T Bind<T>(string name) where T : Delegate
    {
        try { return Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_lib, name)); }
        catch (Exception e) { throw new MissingMethodException($"native export '{name}' unavailable: {e.Message}"); }
    }

    private static T TryBind<T>(string name) where T : Delegate
    {
        try { return Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_lib, name)); }
        catch { return null; }
    }

    /// <summary>
    /// v0.7.1 — while the managed side is capturing a bind, tell the native WndProc to stop swallowing mouse
    /// messages so the click reaches Unity's Input (which is what the capture reads). No-op when the native
    /// DLL or the export is unavailable.
    /// </summary>
    public static void SetMousePassthrough(bool on)
    {
        try { _setMousePassthrough?.Invoke(on ? 1 : 0); } catch { }
    }

    /// <summary>v0.7.1: ImGui's own mouse-button state (bit i = button i down) as a secondary capture source.</summary>
    public static int MouseDownMask()
    {
        try { return _mouseDownMask?.Invoke() ?? 0; } catch { return 0; }
    }

    /// <summary>v0.7.6 (item D4): while the game is paused/unfocused the WndProc must never swallow a mouse
    /// message - the click that resumes it is exactly what we must not eat.</summary>
    public static void SetPaused(bool paused)
    {
        try { _setPaused?.Invoke(paused ? 1 : 0); } catch { }
    }

    /// <summary>v0.7.6 (item D4): mouse messages the native WndProc forwarded / swallowed since load.</summary>
    public static int MouseForwarded() { try { return _mouseForwarded?.Invoke() ?? -1; } catch { return -1; } }
    public static int MouseSwallowed() { try { return _mouseSwallowed?.Invoke() ?? -1; } catch { return -1; } }
    /// <summary>v0.7.6 (item D4): Win32 message id of the last mouse message the WndProc saw (0 = none).</summary>
    public static int LastMouseMsg() { try { return _lastMouseMsg?.Invoke() ?? 0; } catch { return 0; } }

    /// <summary>v0.32.0 (review #9): 1 = the PLAYER physically holds the left button (an untagged WM_LBUTTONDOWN
    /// reached the game window, see GR_INPUT_TAG in graassist_imgui.cpp), 0 = not held, -1 = unknown (native DLL
    /// missing or older than v0.32.0 - the caller keeps the old behaviour).</summary>
    public static int PhysicalLeftDown()
    {
        try { return _physicalLeftDown?.Invoke() ?? -1; } catch { return -1; }
    }

    /// <summary>v0.37.5: the same for the RIGHT button (untagged WM_RBUTTON*): 1 = the player holds it, 0 = not held,
    /// -1 = unknown (native DLL older than v0.37.5 - the dual-wield trigger then never synthesises the right button).</summary>
    public static int PhysicalRightDown()
    {
        try { return _physicalRightDown?.Invoke() ?? -1; } catch { return -1; }
    }

    /// <summary>Main-thread poll: refresh the counters/state the rest of the plugin reads.</summary>
    public static void Tick()
    {
        if (!Loaded) return;
        try
        {
            StatusBits = _status?.Invoke() ?? 0;
            BbWidth = _bbW?.Invoke() ?? 0;
            BbHeight = _bbH?.Invoke() ?? 0;
            FontRebuilds = _fontRebuilds?.Invoke() ?? -1;
            long frames = _frameCount?.Invoke() ?? 0;
            LastFrameMs = _lastMs?.Invoke() ?? 0.0;

            // Liveness: the native side must reach its first rendered frame (bit3) AND keep presenting. If it
            // stalls (device reset, hook lost, overlay disabled after a failure) Active drops after 3 s.
            long nowMs = Environment.TickCount64;
            if (frames != _lastFrames)
            {
                _lastFrames = frames;
                _lastFrameChangeMs = nowMs;
                Stalled = false;
            }
            else if (_lastFrameChangeMs > 0 && nowMs - _lastFrameChangeMs > 3000)
            {
                Stalled = true;
            }
            FrameCount = frames;
            Active = (StatusBits & 8) != 0 && !Stalled;
        }
        catch { }
    }

    public static string StatusText =>
        $"loaded={Loaded} active={Active} stalled={Stalled} bits={StatusBits} bb={BbWidth}x{BbHeight} frames={FrameCount} " +
        $"costMs={LastFrameMs:F3} font={(FontHasCjk ? "cjk" : "latin")} raster={RasterSize:F0} " +
        $"glyphs=+{FontGlyphs.Extra} rebuilds={FontRebuilds}";

    // ---- render-thread callbacks -------------------------------------------------------------

    /// <summary>Called once by the native side, after the ImGui context + backends exist and before the
    /// first backend NewFrame — i.e. the only moment at which fonts may still be added to the atlas.</summary>
    private static void OnConfig()
    {
        try
        {
            var io = ImGui.GetIO();
            io.ConfigFlags |= ImGuiConfigFlags.NoMouseCursorChange;
            // Exactly one cursor on screen: the software cursor is OFF unless the panel also hides the game's
            // cursor (Plugin.HideCursorActive, GUI/HideGameCursor). Two cursors was the v0.7.0 defect.
            io.MouseDrawCursor = false;

            float scale = UiScale.Value;
            if (scale < 0.5f) scale = 1f;
            // The font atlas is built on this frame, so this is the only chance to raster the glyphs. The
            // tick that resolves UiScale has not necessarily run yet (GameReady gates it on t>=5s), but the
            // swapchain size is known, and the UI.Scale auto rule is a pure function of the screen size —
            // use it so the glyphs are rasterised at (or above) the size they will be drawn at.
            float guess = scale;
            try
            {
                int bw = _bbW?.Invoke() ?? 0, bh = _bbH?.Invoke() ?? 0;
                if (bw > 0 && bh > 0)
                {
                    float auto = Math.Min(bw / 1920f, bh / 1080f);
                    guess = auto < 0.75f ? 0.75f : (auto > 3f ? 3f : auto);
                }
            }
            catch { }
            if (guess < scale) guess = scale;
            RasterSize = Math.Max(24f, Math.Min(48f, 16f * guess));

            var atlas = io.Fonts;
            // v0.36.4: the primary font + a merged fallback, with the growing glyph table (FontGlyphs).
            FontHasCjk = AddFonts(atlas, out string path, out _);
            FontGlyphs.Enabled = FontHasCjk;
            if (!FontHasCjk)
            {
                atlas.AddFontDefault();
                FontNote += " -> ImGui default font (ASCII only)";
            }

            ImGui.GetStyle().ScaleAllSizes(scale);
            _appliedScale = scale;
            io.FontGlobalScale = (16f * scale) / RasterSize;

            Plugin.Heartbeat("IMGUI_FONT",
                $"path='{path ?? "(none)"}' raster={RasterSize:F0}px fontScale={io.FontGlobalScale:F3} uiScale={scale:F2} note='{FontNote}' " +
                $"base={FontGlyphs.BaseChars} onDemand={(_requestRebuildAction != null ? "on" : "off(native too old)")}");
        }
        catch (Exception e)
        {
            try { ImGui.GetIO().Fonts.AddFontDefault(); } catch { }
            FontNote = "config-error " + e.GetType().Name + ": " + e.Message;
            Plugin.Heartbeat("IMGUI_CFG_ERR", FontNote);
        }
    }

    /// <summary>
    /// v0.36.4: add the CJK font and its merged fallback to <paramref name="atlas"/> with the current glyph table
    /// (<see cref="FontGlyphs.Ranges"/>, which also takes the pending on-demand characters). Render thread: the config
    /// callback (first build) and <see cref="OnFontRebuild"/> (the native side cleared the atlas just before). The
    /// fallback is merged (ImFontConfig.MergeMode): ImGui only rasterises from it the glyphs the primary font lacks.
    /// </summary>
    private static bool AddFonts(ImFontAtlasPtr atlas, out string path, out string added)
    {
        added = "";
        path = FontProbe.Find(out string note);
        FontNote = note;
        if (path == null) return false;
        IntPtr ranges = FontGlyphs.Ranges(out added);
        var f = atlas.AddFontFromFileTTF(path, RasterSize, default(ImFontConfigPtr), ranges);
        bool ok;
        unsafe { ok = f.NativePtr != null; }
        if (!ok) { FontNote += " -> AddFontFromFileTTF returned null"; return false; }

        string fb = FontProbe.Fallback(path);
        if (fb != null)
        {
            ImFontConfigPtr cfg;
            unsafe { cfg = new ImFontConfigPtr(ImGuiNative.ImFontConfig_ImFontConfig()); }
            try
            {
                cfg.MergeMode = true;   // ImGui copies the config; ours is destroyed right after
                var m = atlas.AddFontFromFileTTF(fb, RasterSize, cfg, ranges);
                bool mok;
                unsafe { mok = m.NativePtr != null; }
                FontNote += (mok ? " + merge '" : " + merge-failed '") + Path.GetFileName(fb) + "'";
            }
            finally { cfg.Destroy(); }
        }
        return true;
    }

    /// <summary>
    /// v0.36.4: the native font callback - the atlas was just cleared between two frames (graassist_imgui.cpp
    /// RebuildFontsIfRequested); add the fonts again with the grown table. Render thread. Nothing else may change here:
    /// the style scale and FontGlobalScale stay as OnConfig set them (same RasterSize).
    /// </summary>
    private static void OnFontRebuild()
    {
        try
        {
            var atlas = ImGui.GetIO().Fonts;
            string added = "";
            bool ok = FontHasCjk && AddFonts(atlas, out _, out added);
            if (!ok)
            {
                // the font file became unreadable: ASCII from here on, and T() switches the panel to its fallback text
                FontHasCjk = false;
                FontGlyphs.Enabled = false;
                atlas.AddFontDefault();
                Plugin.Heartbeat("FONT_GLYPHS", "rebuild failed note='" + FontNote + "' -> ImGui default font (ASCII only)");
                return;
            }
            FontGlyphs.LogRebuild(added);
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("FONT_GLYPHS_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
    }

    /// <summary>Called every frame by the native side, between NewFrame and Render, on the render thread.</summary>
    private static void OnFrame()
    {
        if (_inFrame) return;                 // never re-enter (e.g. a Present from inside our own callback)
        _inFrame = true;
        try
        {
            // v0.36.4: characters drawn last frame that the atlas lacks -> rebuild before the next frame (batched)
            UiLanguage.BeginFrame(Settings.Language?.Value, FontHasCjk);
            FontGlyphs.MaybeRequest(_requestRebuildAction);
            var io = ImGui.GetIO();
            io.MouseDrawCursor = Plugin.HideCursorActive;   // true only while we also hid the game's cursor

            // UI.Scale can change at runtime (tick). ScaleAllSizes is cumulative, so re-scale by the ratio.
            float scale = UiScale.Value;
            if (scale < 0.5f) scale = 1f;
            if (_appliedScale > 0f && Math.Abs(scale - _appliedScale) > 0.01f)
            {
                ImGui.GetStyle().ScaleAllSizes(scale / _appliedScale);
                _appliedScale = scale;
                if (RasterSize > 0f) io.FontGlobalScale = (16f * scale) / RasterSize;
            }

            // v0.18.0: the fixed top-right status HUD - drawn first so it sits under the ESP primitives, and
            // with the panel closed too.
            ImGuiUi.DrawStatusHud(ImGui.GetForegroundDrawList());
            ImGuiUi.DrawScrollCandidates(ImGui.GetForegroundDrawList());   // v0.48.0: 秘卷候选 box
            // v0.17.0: the FOV-range circle.
            ImGuiUi.DrawAimFovCircle(ImGui.GetForegroundDrawList());
            ImGuiUi.DrawEsp(ImGui.GetForegroundDrawList());
            ImGuiUi.DrawBones(ImGui.GetForegroundDrawList());   // v0.10.0: enemy skeleton segments
            // v0.14.1 (A): a shop/merchant panel needs every click; while one is up our window is suppressed
            // entirely (the native passthrough is also forced ON), so the overlay can never eat its input.
            // v0.33.2: an unavailable query blocks aim input but cannot masquerade as a visible shop and hide
            // the user's diagnostic menu. Only a confirmed enabled shop suppresses the window.
            if (Plugin.MenuOpen && !Plugin.ShopVisible) ImGuiUi.DrawMenu();
        }
        catch (Exception e)
        {
            Plugin.HeartbeatThrottled("IMGUI_FRAME_ERR", e.GetType().Name + ": " + e.Message, 5.0);
        }
        finally { _inFrame = false; }
    }
}

/// <summary>
/// Finds a CJK-capable TTF/OTF for ImGui (ImGui rasterises from a file; <c>Font.CreateDynamicFontFromOSFont</c>
/// is stripped in this build). Order: plugin folder -> the game's own loose font files -> Windows fonts.
/// </summary>
internal static class FontProbe
{
    private static readonly string[] WindowsCandidates =
    {
        "NotoSerifSC-VF.ttf", "NotoSansSC-VF.ttf", "msyh.ttc", "Deng.ttf", "simhei.ttf", "simsun.ttc", "simkai.ttf",
    };

    private static string _cached;

    public static string Find(out string note)
    {
        if (_cached != null) { note = _note; return _cached; }
        var tried = new List<string>();

        // 1. a font shipped next to the plugin (BepInEx\plugins\GRAssist\fonts\*)
        try
        {
            string dir = Path.Combine(Paths.PluginPath, "GRAssist", "fonts");
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext == ".ttf" || ext == ".otf" || ext == ".ttc")
                    {
                        _cached = f; _note = "plugin-folder '" + Path.GetFileName(f) + "'"; note = _note; return f;
                    }
                }
            tried.Add("plugin-folder(empty)");
        }
        catch (Exception e) { tried.Add("plugin-folder:" + e.GetType().Name); }

        // 2. a loose font file shipped with the game
        try
        {
            string root = Paths.GameRootPath;
            foreach (var sub in new[] { "Gunfire Reborn_Data", Path.Combine("Gunfire Reborn_Data", "StreamingAssets"), "Resources" })
            {
                string d = Path.Combine(root, sub);
                if (!Directory.Exists(d)) continue;
                foreach (var f in Directory.GetFiles(d, "*.ttf", SearchOption.TopDirectoryOnly))
                { _cached = f; _note = "game '" + Path.GetFileName(f) + "'"; note = _note; return f; }
                foreach (var f in Directory.GetFiles(d, "*.otf", SearchOption.TopDirectoryOnly))
                { _cached = f; _note = "game '" + Path.GetFileName(f) + "'"; note = _note; return f; }
            }
            tried.Add("game(none)");
        }
        catch (Exception e) { tried.Add("game:" + e.GetType().Name); }

        // 3. Windows fonts
        try
        {
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (string.IsNullOrEmpty(win)) win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
            foreach (var name in WindowsCandidates)
            {
                var p = Path.Combine(win, name);
                if (File.Exists(p)) { _cached = p; _note = "windows '" + name + "'"; note = _note; return p; }
            }
            tried.Add("windows(none of " + string.Join("/", WindowsCandidates) + ")");
        }
        catch (Exception e) { tried.Add("windows:" + e.GetType().Name); }

        _note = "no CJK font: " + string.Join(" ", tried);
        note = _note;
        return null;
    }

    private static string _note = "";

    /// <summary>v0.36.4: system CJK fonts merged UNDER the primary (only the glyphs it lacks are taken from them).
    /// Microsoft YaHei first - it ships with every Chinese Windows and covers GBK plus the common symbol blocks.</summary>
    private static readonly string[] FallbackCandidates = { "msyh.ttc", "simhei.ttf", "simsun.ttc", "Deng.ttf" };

    /// <summary>v0.36.4: the first Windows CJK font that is not <paramref name="primary"/> itself, else null.</summary>
    public static string Fallback(string primary)
    {
        try
        {
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (string.IsNullOrEmpty(win)) win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
            foreach (var name in FallbackCandidates)
            {
                var p = Path.Combine(win, name);
                if (File.Exists(p) && !string.Equals(Path.GetFullPath(p), Path.GetFullPath(primary), StringComparison.OrdinalIgnoreCase))
                    return p;
            }
        }
        catch { }
        return null;
    }
}

/// <summary>
/// v0.36.4 — the font atlas's character set, grown on demand ("彻底修好字体问题").
/// ImGui 1.91 bakes the atlas once (1.92's dynamic fonts would need a new ImGui.NET), so a character outside the baked
/// ranges renders as the fallback '?': the v0.36.3 chest label "?虹" was weapon 穹虹 with 穹 missing. The baked BASE set
/// is the fixed symbol ranges + ImGui's 2500 common simplified characters + every CJK character of the panel
/// (<see cref="ImGuiUi.UiChars"/> / <see cref="ImGuiUi.CjkStrings"/>) + every CJK character of the game's own name
/// tables (<see cref="GameGlyphs.Chars"/>, generated by tools\gen_game_glyphs.mjs). On top of it, every string the
/// overlay draws goes through <see cref="Want"/>: a character the atlas lacks is queued, and the render thread asks the
/// native side to rebuild the atlas between two frames (graassist_imgui.cpp RebuildFontsIfRequested), which calls
/// <c>ImGuiBackend.OnFontRebuild</c> -> <see cref="Ranges"/> with the grown table. A queued character is covered from
/// then on even if the font has no glyph for it, so nothing can loop. Bounded: a rebuild waits
/// <see cref="BatchMs"/> to batch a whole level's new labels, at most one per <see cref="MinGapMs"/>, at most
/// <see cref="MaxRebuilds"/> per session (FONT_GLYPHS capped). Logged FONT_GLYPHS rebuild added=.. (managed) and
/// FONT_REBUILD ms=.. (native, graassist-imgui.log).
/// </summary>
internal static class FontGlyphs
{
    private const int MaxRebuilds = 40;
    private const long BatchMs = 150, MinGapMs = 1000;

    private static readonly object _lock = new();
    private static readonly bool[] _covered = new bool[0x10000];   // in the atlas's ranges right now
    private static readonly HashSet<char> _pending = new();         // wanted, not yet in the atlas
    private static readonly SortedSet<char> _extra = new();         // every on-demand character, kept across rebuilds
    private static List<ushort> _base;
    private static GCHandle _pin;
    private static long _firstPendingMs, _lastRequestMs;
    private static int _requests;
    private static bool _cappedLogged;

    /// <summary>False until a CJK font is in the atlas (a rebuild cannot help the ASCII-only default font).</summary>
    public static volatile bool Enabled;

    /// <summary>Distinct characters of the baked base set (beyond the fixed ranges and the common table).</summary>
    public static int BaseChars { get; private set; }

    /// <summary>On-demand characters added so far.</summary>
    public static int Extra { get { lock (_lock) return _extra.Count; } }

    /// <summary>Queue every character of <paramref name="s"/> the atlas does not cover. Any thread; the common case
    /// (everything covered) takes no lock and allocates nothing.</summary>
    public static void Want(string s)
    {
        if (!Enabled || string.IsNullOrEmpty(s)) return;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            // < U+0100 is baked; a surrogate cannot be drawn (16-bit ImWchar build)
            if (c < 0x100 || _covered[c] || char.IsSurrogate(c)) continue;
            lock (_lock)
            {
                if (_covered[c] || !_pending.Add(c)) continue;
                if (_pending.Count == 1) _firstPendingMs = Environment.TickCount64;
            }
        }
    }

    /// <summary>Render thread, inside a frame: ask the native side for a rebuild once the batch window has passed.
    /// <paramref name="request"/> is null when the native DLL predates v0.36.4 (the baked set is all there is).</summary>
    public static void MaybeRequest(Action request)
    {
        if (request == null) return;
        int n;
        lock (_lock) n = _pending.Count;
        if (n == 0) return;
        long now = Environment.TickCount64;
        if (now - _firstPendingMs < BatchMs || now - _lastRequestMs < MinGapMs) return;
        if (_requests >= MaxRebuilds)
        {
            if (!_cappedLogged)
            {
                _cappedLogged = true;
                Plugin.Heartbeat("FONT_GLYPHS", "capped requests=" + _requests + " pending=" + n + " (these render as '?')");
            }
            return;
        }
        _requests++;
        _lastRequestMs = now;
        request();
    }

    /// <summary>One FONT_GLYPHS line per rebuild: what was added (the characters, capped at 60) and the totals.</summary>
    public static void LogRebuild(string added)
    {
        string shown = added.Length > 60 ? added.Substring(0, 60) + "…" : added;
        Plugin.Heartbeat("FONT_GLYPHS", "rebuild request=" + _requests + " added=" + added.Length + " chars='" + shown +
            "' extra=" + Extra + " base=" + BaseChars + " (native FONT_REBUILD in graassist-imgui.log has the ms)");
    }

    /// <summary>
    /// The range table for <c>AddFontFromFileTTF</c>: the base set + every on-demand character (the pending ones are
    /// taken now and returned in <paramref name="added"/>). Render thread, from the config callback or the rebuild
    /// callback. The array stays pinned until the next call - by then the native side has Clear()ed the atlas, so
    /// nothing references the previous one any more.
    /// </summary>
    public static IntPtr Ranges(out string added)
    {
        lock (_lock)
        {
            _base ??= BuildBase();
            var sb = new System.Text.StringBuilder();
            foreach (var c in _pending) if (_extra.Add(c)) sb.Append(c);
            _pending.Clear();
            added = sb.ToString();

            var list = new List<ushort>(_base.Count + _extra.Count * 2 + 2);
            list.AddRange(_base);
            int runA = -1, runB = -1;   // consecutive characters collapse into one range
            foreach (char c in _extra)
            {
                if (runA >= 0 && c == runB + 1) { runB = c; continue; }
                if (runA >= 0) { list.Add((ushort)runA); list.Add((ushort)runB); }
                runA = runB = c;
            }
            if (runA >= 0) { list.Add((ushort)runA); list.Add((ushort)runB); }
            for (int i = 0; i + 1 < list.Count; i += 2)
                for (int c = list[i]; c <= list[i + 1]; c++) _covered[c] = true;
            list.Add(0);
            list.Add(0);

            var arr = list.ToArray();
            if (_pin.IsAllocated) _pin.Free();
            _pin = GCHandle.Alloc(arr, GCHandleType.Pinned);
            return _pin.AddrOfPinnedObject();
        }
    }

    /// <summary>The baked base table (built once): fixed symbol ranges, ImGui's common simplified table copied out of
    /// the DLL, then each panel / game-name CJK character once.</summary>
    private static List<ushort> BuildBase()
    {
        var list = new List<ushort>(8192);
        void R(int a, int b) { list.Add((ushort)a); list.Add((ushort)b); }

        R(0x0020, 0x00FF);   // ASCII + Latin-1 (includes the ● ▼ arrows below only if present there)
        R(0x2000, 0x206F);   // general punctuation (… – —)
        R(0x2190, 0x21FF);   // arrows (▼ is 0x25BC, ● is 0x25CF)
        R(0x2500, 0x257F);   // box drawing
        R(0x25A0, 0x25FF);   // geometric shapes ● ▼
        R(0x3000, 0x303F);   // CJK punctuation
        R(0x30A0, 0x30FF);   // katakana
        R(0xFF00, 0xFFEF);   // fullwidth forms

        try
        {
            IntPtr common = ImGui.GetIO().Fonts.GetGlyphRangesChineseSimplifiedCommon();
            for (int i = 0; i < 8192; i++)
            {
                int a = (ushort)Marshal.ReadInt16(common, i * 4);
                int b = (ushort)Marshal.ReadInt16(common, i * 4 + 2);
                if (a == 0 && b == 0) break;
                R(a, b);
            }
        }
        catch { /* the extended ranges below still cover the panel */ }

        // v0.33.0: each extra character ONCE (the label set repeats characters thousands of times).
        // v0.36.4: plus the game's own name characters (weapons / relics / items / monsters / NPCs ...).
        var seen = new HashSet<char>();
        void Add(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            foreach (var ch in s)
                if (ch > 0x2E7F && ch < 0xFF00 && !char.IsSurrogate(ch) && seen.Add(ch)) R(ch, ch);   // only the CJK extras
        }
        foreach (var s in ImGuiUi.CjkStrings) Add(s);
        Add(ImGuiUi.UiChars);
        Add(GameGlyphs.Chars);
        BaseChars = seen.Count;
        return list;
    }
}

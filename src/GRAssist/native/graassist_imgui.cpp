// GRAssist native Dear ImGui host -> cimgui.dll
//
// Hosts Dear ImGui v1.91.6 (official imgui_impl_dx11 + imgui_impl_win32 backends) over Gunfire
// Reborn (Unity 2018.4.36f1 IL2CPP x64, D3D11) and exports the cimgui C API (compiled from
// cimgui 1.91.6) so the managed side (ImGui.NET 1.91.6.1, [DllImport("cimgui")]) can drive it.
//
// Structure is copied from GRMod\src\GuiSpike\native\guispike_native.cpp (proven in this game):
//  * Hooks IDXGISwapChain::Present (vtable idx 8), IDXGISwapChain1::Present1 (idx 22) and
//    IDXGISwapChain::ResizeBuffers (idx 13) by patching the vtable of a throw-away device/swapchain
//    created on a worker thread (VirtualProtect). That vtable is shared process-wide, so the game's
//    own swapchain is hooked even though it was created before this DLL was loaded.
//  * Present() runs on Unity's render thread. The window procedure runs on Unity's main thread.
//    ImGui's input queue is NOT thread safe, so the WndProc only *queues raw messages*; the render
//    thread replays them through ImGui_ImplWin32_WndProcHandlerEx() right before NewFrame().
//  * Mouse coordinates are in client pixels; the render target is the swapchain backbuffer. Those can
//    differ (DPI virtualisation: the game reports 3840x2160 while the desktop is 2560x1440 @150%), so
//    every mouse message is rescaled by backbuffer/client at replay time and io.DisplaySize is forced
//    to the backbuffer size.
//  * Nothing may escape into the game's render thread: every step is guarded, failures are logged
//    once and then the overlay permanently disables itself (the Present hook stays pass-through).
//
// Exported Gr* API (see GRAssist contract):
//   GrImGui_SetConfigCallback / GrImGui_SetFrameCallback / GrImGui_SetFont / GrImGui_SetLogPath /
//   GrImGui_Status / GrImGui_BackbufferWidth / GrImGui_BackbufferHeight / GrImGui_FrameCount /
//   GrImGui_LastFrameMillis / (v0.36.4) GrImGui_SetFontCallback / GrImGui_RequestFontRebuild / GrImGui_FontRebuilds
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <windowsx.h>
#include <d3d11.h>
#include <dxgi.h>
#include <dxgi1_2.h>
#include <cstdio>
#include <cstdarg>
#include <cstring>
#include <cstdint>

#include "imgui.h"
#include "imgui_impl_win32.h"
#include "imgui_impl_dx11.h"

// Declared in imgui_impl_win32.cpp only (the public header exposes the non-Ex variant).
extern IMGUI_IMPL_API LRESULT ImGui_ImplWin32_WndProcHandlerEx(HWND hWnd, UINT msg, WPARAM wParam, LPARAM lParam, ImGuiIO& io);

// ---------------------------------------------------------------------------- logging
static CRITICAL_SECTION g_logCs;
static FILE*            g_log = nullptr;
static char             g_logPath[MAX_PATH] = { 0 };

static void EnsureLogFileLocked()
{
    if (g_log || g_logPath[0] == 0) return;
    char dir[MAX_PATH];
    snprintf(dir, sizeof(dir), "%s", g_logPath);
    char* slash = strrchr(dir, '\\');
    if (slash) { *slash = 0; CreateDirectoryA(dir, nullptr); }
    g_log = fopen(g_logPath, "a");
}

static void Log(const char* fmt, ...)
{
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    EnterCriticalSection(&g_logCs);
    EnsureLogFileLocked();
    if (g_log)
    {
        SYSTEMTIME st;
        GetLocalTime(&st);
        fprintf(g_log, "[%02d:%02d:%02d.%03d] %s\n", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, buf);
        fflush(g_log);
    }
    LeaveCriticalSection(&g_logCs);
    OutputDebugStringA(buf);
    OutputDebugStringA("\n");
}

// ---------------------------------------------------------------------------- state
typedef HRESULT(STDMETHODCALLTYPE* PresentFn)(IDXGISwapChain*, UINT, UINT);
typedef HRESULT(STDMETHODCALLTYPE* Present1Fn)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
typedef HRESULT(STDMETHODCALLTYPE* ResizeBuffersFn)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);

typedef void (*GrCallback)(void);

static HMODULE         g_hSelf = nullptr;
static PresentFn       g_origPresent = nullptr;
static Present1Fn      g_origPresent1 = nullptr;
static ResizeBuffersFn g_origResizeBuffers = nullptr;
static WNDPROC         g_origWndProc = nullptr;

static HWND                    g_hwnd = nullptr;
static ID3D11Device*           g_device = nullptr;
static ID3D11DeviceContext*    g_context = nullptr;
static ID3D11RenderTargetView* g_rtv = nullptr;
static UINT                    g_bbW = 0, g_bbH = 0;
// v0.33.0: separate X/Y client->backbuffer scales (a non-uniform stretch used to map Y with the X ratio).
static float                   g_scaleX = 1.0f, g_scaleY = 1.0f;
static bool                    g_init = false;          // render-thread only
static bool                    g_rtvNeedsRecreate = false;
static DWORD                   g_renderThread = 0;
static long long               g_frame = 0;
static bool                    g_inFrame = false;
static bool                    g_reinitUsed = false;
static int                     g_initFails = 0;
static bool                    g_initFailLogged = false;
static bool                    g_rtvFailLogged = false;
static bool                    g_hookInstalled = false;
static double                  g_lastFrameMs = 0.0;
static double                  g_msSum = 0.0, g_msMax = 0.0;
static long long               g_msCount = 0;
static LARGE_INTEGER           g_qpcFreq = {};

// status bits (GrImGui_Status)
#define ST_CTX      1   // context created
#define ST_BACKENDS 2   // backends initialised
#define ST_HOOK     4   // hook installed
#define ST_FRAME    8   // first frame rendered
static volatile LONG g_status = 0;

// overlay kill switch (init failure / device loss): hook stays installed but is pass-through
static volatile LONG g_disabled = 0;
// cached io.WantCaptureMouse, read by the WndProc on the main thread (see IsMouseMsg)
static volatile LONG g_wantsMouse = 0;
// v0.7.1 bind-capture passthrough: while the managed side is capturing a bind, mouse messages must reach
// Unity (whose Input.GetMouseButtonDown is what the capture reads), so the WndProc stops swallowing them.
// Mouse messages are still queued for ImGui so its own state stays consistent.
static volatile LONG g_mousePassthrough = 0;
// v0.7.6 (item D4): set by the managed side while Time.timeScale <= 0. A paused/unfocused game must NEVER
// have a mouse message swallowed - the click that resumes it is exactly what we must not eat.
static volatile LONG g_paused = 0;
// v0.7.6 (item D4): mouse-message accounting for the freeze diagnosis (forwarded vs swallowed + the last
// message id), exposed through GrImGui_MouseForwarded/MouseSwallowed/LastMouseMsg.
static volatile LONG g_mouseForwarded = 0;
static volatile LONG g_mouseSwallowed = 0;
static volatile LONG g_lastMouseMsg = 0;
// v0.7.1: cached ImGui mouse-button state (bit i = io.MouseDown[i]), read by GrImGui_MouseDownMask on the
// main thread as the secondary capture source when a click never reaches Unity.
static volatile LONG g_mouseMask = 0;
// v0.32.0 (review #9): the PLAYER's physical left button. The managed side tags every event it synthesises with
// dwExtraInfo = GR_INPUT_TAG (NativeInput.InputTag); inside the WndProc GetMessageExtraInfo() returns the extra
// info of the message being dispatched, so an untagged WM_LBUTTON* is a physical one. Cleared on every focus
// loss, so a release the window never saw cannot leave it stuck "held" (the managed side would then never send
// its own LEFTUP - fail direction: stuck fire). Read by GrImGui_PhysicalLeftDown.
#define GR_INPUT_TAG ((LPARAM)0x47524153)
static volatile LONG g_physLeft = 0;
// v0.37.5 (獒乌 精英双持): the same for the RIGHT button. While dual wielding the trigger also holds the right button
// (the game's 武器技能 key fires the other gun); the managed side reads this so its own Mouse1 binds keep following the
// PLAYER's button, and so a right button the player holds is handed over instead of cancelled. Read by
// GrImGui_PhysicalRightDown.
static volatile LONG g_physRight = 0;
// Set when a WM_MOUSEMOVE was replayed this frame (then the backend's position is authoritative and the
// live-cursor fallback must not override it - that is what lets a synthetic click be tested).
static bool            g_pumpedMousePos = false;
// Last position ImGui had (backbuffer pixels), used to restore it after a WM_MOUSELEAVE while the cursor is
// still inside the window - without this the panel is unclickable whenever the game window is not focused.
// Updated from every replayed WM_MOUSEMOVE (see PumpMessages), never from the previous frame's io.MousePos:
// the OS can post WM_MOUSELEAVE in the same frame as a move, which would make that read stale.
static float           g_lastMouseX = 0.0f;
static float           g_lastMouseY = 0.0f;
static bool            g_haveLastPos = false;

static GrCallback g_configCb = nullptr;
static GrCallback g_frameCb = nullptr;

static CRITICAL_SECTION g_msgCs;
static CRITICAL_SECTION g_stateCs;
static CRITICAL_SECTION g_cfgCs;

// message queue (main thread -> render thread); fixed array, no allocation
struct RawMsg { UINT msg; WPARAM wParam; LPARAM lParam; };
static const int kMaxMsgs = 1024;
static RawMsg g_msgs[kMaxMsgs];
static int    g_msgCount = 0;
static bool   g_msgOverflow = false;

// queued font request
static char  g_pendingFontPath[MAX_PATH] = { 0 };
static float g_pendingFontSize = 0.0f;
static int   g_pendingFontNo = 0;
static bool  g_pendingFont = false;

// v0.36.4: on-demand glyphs. ImGui 1.91 bakes the font atlas once, so a character outside the baked ranges renders as
// '?' (the v0.36.3 chest label "?<U+8679>" = weapon <U+7A79 U+8679>). The managed side collects every character it is about to draw and asks for
// a rebuild (GrImGui_RequestFontRebuild); the rebuild runs in FrameBody BETWEEN two frames - the atlas is locked from
// ImGui::NewFrame() to EndFrame() - by clearing the atlas, letting the managed font callback add the fonts again with
// the grown range table, rasterising, and dropping the backend's device objects so the next ImGui_ImplDX11_NewFrame()
// uploads the new texture.
static GrCallback    g_fontCb = nullptr;
static volatile LONG g_fontRebuildReq = 0;
static volatile LONG g_fontRebuilds = 0;

static bool IsInputMsg(UINT m)
{
    switch (m)
    {
    case WM_MOUSEMOVE: case WM_MOUSELEAVE:
    case WM_LBUTTONDOWN: case WM_LBUTTONUP: case WM_LBUTTONDBLCLK:
    case WM_RBUTTONDOWN: case WM_RBUTTONUP: case WM_RBUTTONDBLCLK:
    case WM_MBUTTONDOWN: case WM_MBUTTONUP: case WM_MBUTTONDBLCLK:
    case WM_XBUTTONDOWN: case WM_XBUTTONUP: case WM_XBUTTONDBLCLK:
    case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL:
    case WM_KEYDOWN: case WM_KEYUP: case WM_SYSKEYDOWN: case WM_SYSKEYUP: case WM_CHAR:
        return true;
    default:
        return false;
    }
}

// Messages the overlay may *swallow* when ImGui owns the mouse.
// Keyboard messages are never swallowed: the game's own Unity input (menu toggle key) is read on the
// main thread and must keep receiving them, otherwise the menu could not be closed again.
static bool IsMouseMsg(UINT m)
{
    switch (m)
    {
    case WM_MOUSEMOVE:
    case WM_LBUTTONDOWN: case WM_LBUTTONUP: case WM_LBUTTONDBLCLK:
    case WM_RBUTTONDOWN: case WM_RBUTTONUP: case WM_RBUTTONDBLCLK:
    case WM_MBUTTONDOWN: case WM_MBUTTONUP: case WM_MBUTTONDBLCLK:
    case WM_XBUTTONDOWN: case WM_XBUTTONUP: case WM_XBUTTONDBLCLK:
    case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL:
        return true;
    default:
        return false;
    }
}

static bool HasClientCoords(UINT m)
{
    switch (m)
    {
    case WM_MOUSEMOVE:
    case WM_LBUTTONDOWN: case WM_LBUTTONUP: case WM_LBUTTONDBLCLK:
    case WM_RBUTTONDOWN: case WM_RBUTTONUP: case WM_RBUTTONDBLCLK:
    case WM_MBUTTONDOWN: case WM_MBUTTONUP: case WM_MBUTTONDBLCLK:
    case WM_XBUTTONDOWN: case WM_XBUTTONUP: case WM_XBUTTONDBLCLK:
        return true;
    default:
        return false;
    }
}

// ---------------------------------------------------------------------------- wndproc
static LRESULT CALLBACK HkWndProc(HWND h, UINT msg, WPARAM w, LPARAM l)
{
    // v0.32.0 (review #9): physical vs synthetic left button (see g_physLeft). Classified BEFORE any swallow.
    switch (msg)
    {
    case WM_LBUTTONDOWN: case WM_LBUTTONDBLCLK: case WM_LBUTTONUP:
    {
        bool tagged = GetMessageExtraInfo() == GR_INPUT_TAG;
        static volatile LONG tagLogged = 0, physLogged = 0;
        if (tagged)
        {
            if (InterlockedIncrement(&tagLogged) == 1) Log("INPUT_TAG first synthetic WM_LBUTTON* recognised (tag=0x%llX)", (unsigned long long)GR_INPUT_TAG);
        }
        else
        {
            InterlockedExchange(&g_physLeft, msg == WM_LBUTTONUP ? 0 : 1);
            if (InterlockedIncrement(&physLogged) == 1) Log("INPUT_TAG first physical WM_LBUTTON* recognised msg=0x%04X", msg);
        }
        break;
    }
    case WM_RBUTTONDOWN: case WM_RBUTTONDBLCLK: case WM_RBUTTONUP:
    {
        // v0.37.5: physical vs synthetic right button (see g_physRight).
        bool tagged = GetMessageExtraInfo() == GR_INPUT_TAG;
        static volatile LONG rTagLogged = 0, rPhysLogged = 0;
        if (tagged)
        {
            if (InterlockedIncrement(&rTagLogged) == 1) Log("INPUT_TAG first synthetic WM_RBUTTON* recognised (tag=0x%llX)", (unsigned long long)GR_INPUT_TAG);
        }
        else
        {
            InterlockedExchange(&g_physRight, msg == WM_RBUTTONUP ? 0 : 1);
            if (InterlockedIncrement(&rPhysLogged) == 1) Log("INPUT_TAG first physical WM_RBUTTON* recognised msg=0x%04X", msg);
        }
        break;
    }
    case WM_KILLFOCUS:
        InterlockedExchange(&g_physLeft, 0);
        InterlockedExchange(&g_physRight, 0);
        break;
    case WM_ACTIVATEAPP:
        if (!w) { InterlockedExchange(&g_physLeft, 0); InterlockedExchange(&g_physRight, 0); }
        break;
    default:
        break;
    }

    // Evidence for the v0.7.0 "two cursors"/click-mapping investigation: proves whether posted mouse
    // messages actually reach this subclass (one line for the first mouse message, one per button event).
    if (IsMouseMsg(msg))
    {
        static volatile LONG seenMouse = 0;
        if (InterlockedIncrement(&seenMouse) == 1)
            Log("WNDPROC_MOUSE_FIRST msg=0x%04X x=%d y=%d", msg, GET_X_LPARAM(l), GET_Y_LPARAM(l));
        if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP)
        {
            // Bounded: during gameplay the trigger fires constantly, so only log while ImGui owns the mouse
            // (menu open) or for the first few events ever.
            static volatile LONG lbtnSeen = 0;
            LONG n = InterlockedIncrement(&lbtnSeen);
            if (g_wantsMouse != 0 || n <= 12)
                Log("WNDPROC_LBTN %s x=%d y=%d wantsMouse=%ld",
                    msg == WM_LBUTTONDOWN ? "down" : "up", GET_X_LPARAM(l), GET_Y_LPARAM(l), g_wantsMouse);
        }
    }

    if (IsInputMsg(msg))
    {
        EnterCriticalSection(&g_msgCs);
        if (g_msgCount < kMaxMsgs)
        {
            g_msgs[g_msgCount].msg = msg;
            g_msgs[g_msgCount].wParam = w;
            g_msgs[g_msgCount].lParam = l;
            g_msgCount++;
        }
        else
        {
            g_msgOverflow = true;
        }
        LeaveCriticalSection(&g_msgCs);

        // ImGui owns the mouse this frame: swallow mouse input so the game never sees it - UNLESS the
        // managed side is capturing a bind (v0.7.1) or the game is paused/unfocused (v0.7.6: while
        // Time.timeScale <= 0 the click that resumes the game must always reach it).
        // Keyboard input is always forwarded (the game's menu toggle key lives there).
        if (IsMouseMsg(msg))
        {
            InterlockedIncrement(&g_mouseForwarded);
            InterlockedExchange(&g_lastMouseMsg, (LONG)msg);
            if (g_wantsMouse && g_mousePassthrough == 0 && g_paused == 0)
            {
                InterlockedIncrement(&g_mouseSwallowed);
                return 1;
            }
        }
    }
    return CallWindowProcW(g_origWndProc ? g_origWndProc : DefWindowProcW, h, msg, w, l);
}

static void PumpMessages()
{
    // static (not stack): 1024 entries is a lot of stack on Unity's render thread; still no heap.
    static RawMsg s_local[kMaxMsgs];
    int n = 0;
    bool overflow = false;
    g_pumpedMousePos = false;
    EnterCriticalSection(&g_msgCs);
    n = g_msgCount;
    if (n > 0) { memcpy(s_local, g_msgs, sizeof(RawMsg) * (size_t)n); g_msgCount = 0; }
    overflow = g_msgOverflow;
    g_msgOverflow = false;
    LeaveCriticalSection(&g_msgCs);
    if (overflow) Log("MSG_QUEUE_OVERFLOW dropped");
    if (n == 0) return;

    ImGuiIO& io = ImGui::GetIO();
    for (int i = 0; i < n; i++)
    {
        if (s_local[i].msg == WM_LBUTTONDOWN || s_local[i].msg == WM_LBUTTONUP)
        {
            static volatile LONG replaySeen = 0;
            LONG n2 = InterlockedIncrement(&replaySeen);
            if (g_wantsMouse != 0 || n2 <= 12)
                Log("MSG_REPLAY %s x=%d y=%d scale=%.4f",
                    s_local[i].msg == WM_LBUTTONDOWN ? "down" : "up",
                    GET_X_LPARAM(s_local[i].lParam), GET_Y_LPARAM(s_local[i].lParam), g_scaleX);
        }
        LPARAM lp = s_local[i].lParam;
        if (HasClientCoords(s_local[i].msg))
        {
            int x = GET_X_LPARAM(lp);
            int y = GET_Y_LPARAM(lp);
            x = (int)((float)x * g_scaleX + 0.5f);
            y = (int)((float)y * g_scaleY + 0.5f);
            lp = MAKELPARAM(x, y);
            if (s_local[i].msg == WM_MOUSEMOVE)
            {
                g_pumpedMousePos = true;
                // Remember it here, not from the next frame's io.MousePos: the OS posts WM_MOUSELEAVE
                // immediately after a move that it does not consider "inside" (the real cursor can be over
                // another window), which would clear the position again in the same frame.
                g_lastMouseX = (float)x;
                g_lastMouseY = (float)y;
                g_haveLastPos = true;
            }
        }
        ImGui_ImplWin32_WndProcHandlerEx(g_hwnd, s_local[i].msg, s_local[i].wParam, lp, io);
    }
}

// ---------------------------------------------------------------------------- init / teardown
static void LogInitFail(const char* why)
{
    if (!g_initFailLogged)
    {
        g_initFailLogged = true;
        Log("INIT_FAIL reason=%s attempt=%d", why, g_initFails + 1);
    }
}

static void Teardown();   // forward: TryInit() unwinds a half-finished init with it

static void ApplyPendingFont()
{
    char path[MAX_PATH] = { 0 };
    float size = 0.0f;
    int no = 0;
    bool have = false;
    EnterCriticalSection(&g_cfgCs);
    if (g_pendingFont)
    {
        memcpy(path, g_pendingFontPath, sizeof(path));
        size = g_pendingFontSize;
        no = g_pendingFontNo;
        g_pendingFont = false;
        have = true;
    }
    LeaveCriticalSection(&g_cfgCs);
    if (!have) return;

    if (g_frame > 0)
    {
        // The font atlas is already baked into a GPU texture; adding fonts now is not safe.
        Log("FONT path='%s' size=%.1f no=%d result=(too late, ignored)", path, size, no);
        return;
    }
    ImFont* font = nullptr;
    if (size <= 0.0f)
    {
        Log("FONT path='%s' size=%.1f no=%d result=(invalid size)", path, size, no);
        return;
    }
    ImFontConfig cfg;
    cfg.FontNo = no;
    font = ImGui::GetIO().Fonts->AddFontFromFileTTF(path, size, &cfg);
    Log("FONT path='%s' size=%.1f no=%d result=%p", path, size, no, (void*)font);
    // on failure ImGui keeps the built-in default font
}

// v0.36.4: see g_fontRebuildReq. Render thread, called only between frames (before ImGui_ImplDX11_NewFrame).
static void RebuildFontsIfRequested()
{
    if (InterlockedExchange(&g_fontRebuildReq, 0) == 0) return;
    GrCallback cb = g_fontCb;
    if (!cb) { Log("FONT_REBUILD skipped (no font callback)"); return; }
    LARGE_INTEGER t0, t1;
    QueryPerformanceCounter(&t0);
    ImGuiIO& io = ImGui::GetIO();
    // Releases the old font texture (and the other backend objects); ImGui_ImplDX11_NewFrame recreates all of them.
    ImGui_ImplDX11_InvalidateDeviceObjects();
    io.Fonts->Clear();
    cb();   // managed: AddFontFromFileTTF(primary + merged fallback) with the grown range table
    bool ok = io.Fonts->Fonts.Size > 0 && io.Fonts->Build();
    if (!ok)
    {
        // never leave the atlas empty: ImGui::NewFrame needs a built atlas with at least one font
        io.Fonts->Clear();
        io.Fonts->AddFontDefault();
        io.Fonts->Build();
    }
    QueryPerformanceCounter(&t1);
    double ms = g_qpcFreq.QuadPart ? (double)(t1.QuadPart - t0.QuadPart) * 1000.0 / (double)g_qpcFreq.QuadPart : 0.0;
    LONG n = InterlockedIncrement(&g_fontRebuilds);
    Log("FONT_REBUILD n=%ld ok=%d fonts=%d sources=%d tex=%dx%d ms=%.1f", n, ok ? 1 : 0, io.Fonts->Fonts.Size,
        io.Fonts->ConfigData.Size, io.Fonts->TexWidth, io.Fonts->TexHeight, ms);
}

static bool TryInit(IDXGISwapChain* sc)
{
    ID3D11Device* dev = nullptr;
    if (FAILED(sc->GetDevice(__uuidof(ID3D11Device), (void**)&dev)) || !dev)
    {
        LogInitFail("GETDEVICE");
        return false;
    }

    DXGI_SWAP_CHAIN_DESC desc = {};
    if (FAILED(sc->GetDesc(&desc)))
    {
        dev->Release();
        LogInitFail("GETDESC");
        return false;
    }
    HWND hwnd = desc.OutputWindow;
    // Publish the backbuffer size BEFORE the config callback: the managed side needs it there to pick the
    // font raster size (the UI.Scale tick has not necessarily run yet at that point).
    g_bbW = desc.BufferDesc.Width;
    g_bbH = desc.BufferDesc.Height;
    Log("INIT swapchain %ux%u fmt=%u windowed=%d buffers=%u hwnd=0x%llX",
        desc.BufferDesc.Width, desc.BufferDesc.Height, (unsigned)desc.BufferDesc.Format,
        (int)desc.Windowed, desc.BufferCount, (unsigned long long)(uintptr_t)hwnd);
    if (!hwnd || !IsWindow(hwnd))
    {
        dev->Release();
        LogInitFail("NO_HWND");
        return false;
    }

    ID3D11DeviceContext* ctx = nullptr;
    dev->GetImmediateContext(&ctx);
    if (!ctx)
    {
        dev->Release();
        LogInitFail("NO_CONTEXT");
        return false;
    }

    g_device = dev;
    g_context = ctx;
    g_hwnd = hwnd;

    IMGUI_CHECKVERSION();
    ImGui::CreateContext();
    InterlockedOr(&g_status, ST_CTX);
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.LogFilename = nullptr;
    io.ConfigFlags |= ImGuiConfigFlags_NoMouseCursorChange;
    // The software cursor is owned by the MANAGED side (io.MouseDrawCursor is set every frame in
    // ImGuiBackend.OnFrame): drawing it while the game/OS cursor is visible shows two cursors, which is
    // the v0.7.0 defect "有两层鼠标". Default here is off.
    io.MouseDrawCursor = false;
    ImGui::StyleColorsDark();

    // Fonts must be registered before the atlas is built (first ImGui_ImplDX11_NewFrame).
    ApplyPendingFont();

    if (!ImGui_ImplWin32_Init(g_hwnd))
    {
        LogInitFail("WIN32_INIT");
        Teardown();          // leave a clean slate so the next attempt can retry
        return false;
    }
    if (!ImGui_ImplDX11_Init(g_device, g_context))
    {
        LogInitFail("DX11_INIT");
        Teardown();
        return false;
    }
    InterlockedOr(&g_status, ST_BACKENDS);

    // Config phase: after CreateContext + backend Init, before the first DX11 NewFrame.
    GrCallback cb = g_configCb;
    if (cb)
    {
        Log("CONFIG_CALLBACK invoke=%p", (void*)cb);
        cb();
        Log("CONFIG_CALLBACK done");
    }

    SetLastError(0);
    g_origWndProc = (WNDPROC)SetWindowLongPtrW(g_hwnd, GWLP_WNDPROC, (LONG_PTR)HkWndProc);
    Log("WNDPROC_INSTALLED orig=%p err=%lu", (void*)g_origWndProc, GetLastError());

    if (g_qpcFreq.QuadPart == 0) QueryPerformanceFrequency(&g_qpcFreq);

    g_init = true;
    g_initFails = 0;
    g_initFailLogged = false;
    Log("IMGUI_INIT imgui=%s dev=%p ctx=%p hwnd=0x%llX", IMGUI_VERSION, (void*)g_device, (void*)g_context,
        (unsigned long long)(uintptr_t)g_hwnd);
    return true;
}

static void Teardown()
{
    EnterCriticalSection(&g_stateCs);
    if (g_rtv) { g_rtv->Release(); g_rtv = nullptr; }
    g_rtvNeedsRecreate = false;
    LeaveCriticalSection(&g_stateCs);

    if (g_hwnd && g_origWndProc && IsWindow(g_hwnd))
    {
        if ((WNDPROC)GetWindowLongPtrW(g_hwnd, GWLP_WNDPROC) == HkWndProc)
            SetWindowLongPtrW(g_hwnd, GWLP_WNDPROC, (LONG_PTR)g_origWndProc);
    }
    g_origWndProc = nullptr;

    if (g_status & ST_BACKENDS)
    {
        ImGui_ImplDX11_Shutdown();
        ImGui_ImplWin32_Shutdown();
        InterlockedAnd(&g_status, ~(LONG)ST_BACKENDS);
    }
    if (g_status & ST_CTX)
    {
        ImGui::DestroyContext();
        InterlockedAnd(&g_status, ~(LONG)(ST_CTX | ST_FRAME));
    }
    if (g_context) { g_context->Release(); g_context = nullptr; }
    if (g_device) { g_device->Release(); g_device = nullptr; }

    g_hwnd = nullptr;
    g_bbW = g_bbH = 0;
    g_init = false;
    g_wantsMouse = 0;   // stop swallowing mouse input while we are not drawing
}

static void DisableOverlay(const char* why)
{
    g_wantsMouse = 0;
    if (InterlockedExchange(&g_disabled, 1) == 0)
        Log("OVERLAY_DISABLED reason=%s", why);
}

// ---------------------------------------------------------------------------- frame
static void FrameBody(IDXGISwapChain* sc)
{
    LARGE_INTEGER tStart;
    if (g_qpcFreq.QuadPart == 0) QueryPerformanceFrequency(&g_qpcFreq);
    QueryPerformanceCounter(&tStart);

    if (!g_init)
    {
        if (!TryInit(sc))
        {
            g_initFails++;
            if (g_initFails >= 3)
                DisableOverlay("init_failed");
            return;
        }
    }

    // Window can be destroyed/recreated by the engine: drop everything and re-init once we notice.
    if ((g_frame % 60) == 0)
    {
        if (!g_hwnd || !IsWindow(g_hwnd))
        {
            Log("WINDOW_GONE reinit");
            Teardown();
            return;
        }
    }

    ID3D11Texture2D* bb = nullptr;
    if (FAILED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb)) || !bb)
    {
        if (!g_rtvFailLogged) { g_rtvFailLogged = true; Log("RT_GETBUFFER_FAIL"); }
        g_wantsMouse = 0;   // we are not drawing: never keep the game's mouse hostage
        return;
    }
    D3D11_TEXTURE2D_DESC td;
    bb->GetDesc(&td);

    EnterCriticalSection(&g_stateCs);
    if (!g_rtv || g_rtvNeedsRecreate || td.Width != g_bbW || td.Height != g_bbH)
    {
        if (g_rtv) { g_rtv->Release(); g_rtv = nullptr; }
        ID3D11RenderTargetView* rtv = nullptr;
        if (SUCCEEDED(g_device->CreateRenderTargetView(bb, nullptr, &rtv)) && rtv)
        {
            g_rtv = rtv;
            g_bbW = td.Width;
            g_bbH = td.Height;
            Log("RT_SIZE %ux%u", g_bbW, g_bbH);
        }
        else
        {
            g_rtv = nullptr;
            if (!g_rtvFailLogged) { g_rtvFailLogged = true; Log("RT_CREATE_FAIL"); }
        }
        g_rtvNeedsRecreate = false;
    }
    LeaveCriticalSection(&g_stateCs);
    bb->Release();
    if (!g_rtv) { g_wantsMouse = 0; return; }

    RECT cr = { 0, 0, 0, 0 };
    GetClientRect(g_hwnd, &cr);
    int cwi = (int)(cr.right - cr.left);
    int chi = (int)(cr.bottom - cr.top);
    g_scaleX = (cwi > 0) ? ((float)g_bbW / (float)cwi) : 1.0f;
    g_scaleY = (chi > 0) ? ((float)g_bbH / (float)chi) : 1.0f;
    if (!(g_scaleX > 0.0f)) g_scaleX = 1.0f;
    if (!(g_scaleY > 0.0f)) g_scaleY = 1.0f;
    {
        static int lastCw = -1, lastCh = -1;
        if (cwi != lastCw || chi != lastCh)
        {
            lastCw = cwi; lastCh = chi;
            Log("CLIENT %dx%d bb=%ux%u scale=%.4fx%.4f hwnd=0x%llX", cwi, chi, g_bbW, g_bbH, g_scaleX, g_scaleY,
                (unsigned long long)(uintptr_t)g_hwnd);
            // One-shot coordinate-space evidence: the WndProc mouse coordinates (client pixels) are
            // multiplied by `scale` to land in the same space as io.DisplaySize / the swapchain RTV.
            int dpiX = 0;
            HDC screen = GetDC(nullptr);
            if (screen) { dpiX = GetDeviceCaps(screen, LOGPIXELSX); ReleaseDC(nullptr, screen); }
            Log("IMGUI_INIT display=%dx%d client=%dx%d render=%ux%u scale=%.4f dpiAware=%d dpiX=%d hwnd=0x%llX",
                GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN), cwi, chi, g_bbW, g_bbH,
                g_scaleX, IsProcessDPIAware() ? 1 : 0, dpiX, (unsigned long long)(uintptr_t)g_hwnd);
        }
    }

    PumpMessages();

    if (g_frame == 0)
        ApplyPendingFont();   // picks up a font queued after the context was created
    else
        RebuildFontsIfRequested();   // v0.36.4: between frames only (the atlas is locked inside NewFrame..Render)

    ImGui_ImplDX11_NewFrame();
    ImGui_ImplWin32_NewFrame();
    ImGuiIO& io = ImGui::GetIO();
    io.DisplaySize = ImVec2((float)g_bbW, (float)g_bbH);   // backbuffer pixels, not DPI-virtual client pixels
    // io.MouseDrawCursor is deliberately NOT touched here - the managed frame callback sets it (see
    // ImGuiBackend.OnFrame / Plugin.HideCursorActive) so exactly one cursor is ever on screen.

    // The game window is usually NOT focused (the user works in another window). imgui_impl_win32 only fills
    // io.MousePos while the window is focused, and WM_MOUSELEAVE (armed by the first mouse move) resets it to
    // -FLT_MAX as soon as the cursor is not tracked - which leaves the panel hover-less and unclickable.
    // If no mouse-position event arrived this frame AND ImGui lost the position, restore the last position it
    // had whenever the cursor is still inside the client area; otherwise leave it invalid.
    if (!g_pumpedMousePos && (io.MousePos.x == -FLT_MAX || io.MousePos.y == -FLT_MAX))
    {
        POINT mp;
        if (::GetCursorPos(&mp) && ::ScreenToClient(g_hwnd, &mp) &&
            mp.x >= 0 && mp.y >= 0 && mp.x < cwi && mp.y < chi)
        {
            if (g_haveLastPos)
                io.AddMousePosEvent(g_lastMouseX, g_lastMouseY);
            else
                io.AddMousePosEvent((float)mp.x * g_scaleX, (float)mp.y * g_scaleY);
        }
    }

    ImGui::NewFrame();

    GrCallback fcb = g_frameCb;
    if (fcb)
        fcb();

    ImGui::Render();

    EnterCriticalSection(&g_stateCs);
    ID3D11RenderTargetView* rtv = g_rtv;
    if (rtv)
    {
        ID3D11RenderTargetView* rtvs[1] = { rtv };
        g_context->OMSetRenderTargets(1, rtvs, nullptr);
        D3D11_VIEWPORT vp = { 0.0f, 0.0f, (float)g_bbW, (float)g_bbH, 0.0f, 1.0f };
        g_context->RSSetViewports(1, &vp);
        ImGui_ImplDX11_RenderDrawData(ImGui::GetDrawData());
    }
    LeaveCriticalSection(&g_stateCs);

    // Mouse ownership for the *next* WndProc call (main thread reads this flag).
    // Keyboard is deliberately NOT cached: WM_KEY* must always reach Unity.
    g_wantsMouse = io.WantCaptureMouse ? 1 : 0;
    // v0.7.1: cache the ImGui mouse-button state for GrImGui_MouseDownMask (same pattern as g_wantsMouse).
    {
        LONG mask = 0;
        for (int i = 0; i < 5; i++) if (io.MouseDown[i]) mask |= (1 << i);
        InterlockedExchange(&g_mouseMask, mask);
    }

    g_frame++;

    LARGE_INTEGER tEnd;
    QueryPerformanceCounter(&tEnd);
    double ms = (double)(tEnd.QuadPart - tStart.QuadPart) * 1000.0 / (double)g_qpcFreq.QuadPart;
    g_lastFrameMs = ms;
    g_msSum += ms;
    g_msCount++;
    if (ms > g_msMax) g_msMax = ms;

    if (g_frame == 1)
    {
        InterlockedOr(&g_status, ST_FRAME);
        Log("FIRST_FRAME_RENDERED");
    }
    else if ((g_frame % 600) == 0)
    {
        Log("PERF frames=%lld avg_ms=%.3f max_ms=%.3f", g_frame, g_msSum / (double)g_msCount, g_msMax);
    }

    // Unity re-subclasses its window on some events; re-assert cheaply.
    if ((g_frame % 120) == 0)
    {
        if ((WNDPROC)GetWindowLongPtrW(g_hwnd, GWLP_WNDPROC) != HkWndProc)
        {
            SetLastError(0);
            WNDPROC prev = (WNDPROC)SetWindowLongPtrW(g_hwnd, GWLP_WNDPROC, (LONG_PTR)HkWndProc);
            Log("WNDPROC_REASSERT prev=%p err=%lu", (void*)prev, GetLastError());
        }
    }
}

// v0.33.0: which exceptions the Present-hook guard may swallow. FrameBody calls back into MANAGED code (the frame
// callback); a CLR exception (0xE0434352) or a C++ exception (0xE06D7363) unwinding through here must reach its own
// handler - catching it with EXCEPTION_EXECUTE_HANDLER would unwind managed frames behind the runtime. The managed
// callback catches everything itself, so these never arrive in practice; hardware faults in OUR native code
// (access violations etc.) are still contained and disable the overlay.
static int FrameExceptionFilter(DWORD code)
{
    if (code == 0xE0434352u || code == 0xE06D7363u) return EXCEPTION_CONTINUE_SEARCH;
    return EXCEPTION_EXECUTE_HANDLER;
}

static void RenderFrame(IDXGISwapChain* sc)
{
    if (g_disabled) return;
    DWORD tid = GetCurrentThreadId();
    if (g_renderThread == 0) g_renderThread = tid;
    else if (g_renderThread != tid) return;   // ImGui is single threaded
    if (g_inFrame) return;
    g_inFrame = true;
    __try
    {
        FrameBody(sc);
    }
    __except (FrameExceptionFilter(GetExceptionCode()))
    {
        DisableOverlay("frame_exception");
    }
    g_inFrame = false;
}

static void OnDeviceLost(HRESULT hr)
{
    Log("DEVICE_LOST hr=0x%08X reinit_used=%d", (unsigned)hr, (int)g_reinitUsed);
    Teardown();
    if (g_reinitUsed)
    {
        DisableOverlay("device_lost_again");
        return;
    }
    g_reinitUsed = true;
    // next Present re-runs TryInit()
}

static HRESULT STDMETHODCALLTYPE HkPresent(IDXGISwapChain* sc, UINT sync, UINT flags)
{
    RenderFrame(sc);
    if (!g_origPresent) return S_OK;
    HRESULT hr = g_origPresent(sc, sync, flags);
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
        OnDeviceLost(hr);
    return hr;
}

static HRESULT STDMETHODCALLTYPE HkPresent1(IDXGISwapChain1* sc, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* params)
{
    RenderFrame((IDXGISwapChain*)sc);
    if (!g_origPresent1) return S_OK;
    HRESULT hr = g_origPresent1(sc, sync, flags, params);
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
        OnDeviceLost(hr);
    return hr;
}

static HRESULT STDMETHODCALLTYPE HkResizeBuffers(IDXGISwapChain* sc, UINT bufferCount, UINT width, UINT height, DXGI_FORMAT fmt, UINT flags)
{
    Log("HOOK_RESIZEBUFFERS %ux%u buffers=%u fmt=%u", width, height, bufferCount, (unsigned)fmt);
    // The backbuffer must not be referenced by anybody while ResizeBuffers runs.
    EnterCriticalSection(&g_stateCs);
    if (g_rtv) { g_rtv->Release(); g_rtv = nullptr; }
    g_rtvNeedsRecreate = true;
    LeaveCriticalSection(&g_stateCs);

    if (!g_origResizeBuffers) return E_FAIL;
    HRESULT hr = g_origResizeBuffers(sc, bufferCount, width, height, fmt, flags);
    if (FAILED(hr)) Log("RESIZEBUFFERS_FAIL hr=0x%08X", (unsigned)hr);
    return hr;
}

// ---------------------------------------------------------------------------- hook install
static bool InstallHook()
{
    static const wchar_t* kClass = L"GRAssistDummyWndClass";
    WNDCLASSEXW wc = { sizeof(WNDCLASSEXW) };
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = g_hSelf;
    wc.lpszClassName = kClass;
    RegisterClassExW(&wc);

    HWND h = CreateWindowExW(0, kClass, L"graassist", WS_OVERLAPPEDWINDOW, 0, 0, 64, 64, nullptr, nullptr, g_hSelf, nullptr);
    if (!h) { Log("DUMMY_WINDOW_FAIL err=%lu", GetLastError()); return false; }

    DXGI_SWAP_CHAIN_DESC sd = {};
    sd.BufferCount = 1;
    sd.BufferDesc.Width = 8;
    sd.BufferDesc.Height = 8;
    sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sd.OutputWindow = h;
    sd.SampleDesc.Count = 1;
    sd.Windowed = TRUE;
    sd.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;

    IDXGISwapChain* sc = nullptr;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    HRESULT hr = D3D11CreateDeviceAndSwapChain(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0,
        D3D11_SDK_VERSION, &sd, &sc, &dev, &fl, &ctx);
    if (FAILED(hr) || !sc) { Log("DUMMY_D3D_FAIL hr=0x%08X", (unsigned)hr); return false; }

    void** vt = *reinterpret_cast<void***>(sc);
    DWORD oldProt = 0;
    if (!VirtualProtect(&vt[8], sizeof(void*), PAGE_READWRITE, &oldProt)) { Log("VPROTECT_FAIL err=%lu", GetLastError()); return false; }
    g_origPresent = reinterpret_cast<PresentFn>(vt[8]);
    vt[8] = reinterpret_cast<void*>(&HkPresent);
    VirtualProtect(&vt[8], sizeof(void*), oldProt, &oldProt);
    Log("HOOK_PRESENT installed orig=%p new=%p", (void*)g_origPresent, (void*)&HkPresent);

    // ResizeBuffers (IDXGISwapChain idx 13) shares the same vtable.
    DWORD oldProt2 = 0;
    if (VirtualProtect(&vt[13], sizeof(void*), PAGE_READWRITE, &oldProt2))
    {
        g_origResizeBuffers = reinterpret_cast<ResizeBuffersFn>(vt[13]);
        vt[13] = reinterpret_cast<void*>(&HkResizeBuffers);
        VirtualProtect(&vt[13], sizeof(void*), oldProt2, &oldProt2);
        Log("HOOK_RESIZEBUFFERS installed orig=%p new=%p", (void*)g_origResizeBuffers, (void*)&HkResizeBuffers);
    }
    else
    {
        Log("HOOK_RESIZEBUFFERS vprotect_fail err=%lu", GetLastError());
    }

    IDXGISwapChain1* sc1 = nullptr;
    if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain1), (void**)&sc1)) && sc1)
    {
        void** vt1 = *reinterpret_cast<void***>(sc1);
        DWORD op2 = 0;
        if (VirtualProtect(&vt1[22], sizeof(void*), PAGE_READWRITE, &op2))
        {
            g_origPresent1 = reinterpret_cast<Present1Fn>(vt1[22]);
            vt1[22] = reinterpret_cast<void*>(&HkPresent1);
            VirtualProtect(&vt1[22], sizeof(void*), op2, &op2);
            Log("HOOK_PRESENT1 installed orig=%p new=%p", (void*)g_origPresent1, (void*)&HkPresent1);
        }
        else
        {
            Log("HOOK_PRESENT1 vprotect_fail err=%lu", GetLastError());
        }
        sc1->Release();
    }
    else
    {
        Log("HOOK_PRESENT1 no_swapchain1");
    }

    // keep dev/sc/ctx alive on purpose: the vtable we patched belongs to them and must stay mapped.
    Log("HOOK_INSTALL_DONE");
    g_hookInstalled = true;
    InterlockedOr(&g_status, ST_HOOK);
    return true;
}

static DWORD WINAPI HookThread(LPVOID)
{
    for (int i = 0; i < 10; i++)
    {
        if (InstallHook()) return 0;
        Sleep(1000);
    }
    Log("HOOK_INSTALL_GAVE_UP");
    return 0;
}

// ---------------------------------------------------------------------------- cimgui-side C API
extern "C" {

__declspec(dllexport) void GrImGui_SetConfigCallback(GrCallback fn)
{
    g_configCb = fn;
    Log("SET_CONFIG_CALLBACK fn=%p", (void*)fn);
}

__declspec(dllexport) void GrImGui_SetFrameCallback(GrCallback fn)
{
    g_frameCb = fn;
    Log("SET_FRAME_CALLBACK fn=%p", (void*)fn);
}

__declspec(dllexport) void GrImGui_SetFont(const char* filePath, float sizePx, int fontNo)
{
    if (!filePath || !*filePath)
    {
        Log("SET_FONT ignored (null path)");
        return;
    }
    EnterCriticalSection(&g_cfgCs);
    snprintf(g_pendingFontPath, sizeof(g_pendingFontPath), "%s", filePath);
    g_pendingFontSize = sizePx;
    g_pendingFontNo = fontNo;
    g_pendingFont = true;
    LeaveCriticalSection(&g_cfgCs);
    Log("SET_FONT queued path='%s' size=%.1f no=%d", filePath, sizePx, fontNo);
}

__declspec(dllexport) void GrImGui_SetLogPath(const char* path)
{
    if (!path || !*path) return;
    EnterCriticalSection(&g_logCs);
    snprintf(g_logPath, sizeof(g_logPath), "%s", path);
    if (g_log) { fclose(g_log); g_log = nullptr; }
    EnsureLogFileLocked();
    LeaveCriticalSection(&g_logCs);
    Log("LOGPATH path='%s'", path);
}

__declspec(dllexport) int GrImGui_Status()
{
    return (int)g_status;
}

__declspec(dllexport) int GrImGui_BackbufferWidth()
{
    int v = 0;
    EnterCriticalSection(&g_stateCs);
    v = (int)g_bbW;
    LeaveCriticalSection(&g_stateCs);
    return v;
}

__declspec(dllexport) int GrImGui_BackbufferHeight()
{
    int v = 0;
    EnterCriticalSection(&g_stateCs);
    v = (int)g_bbH;
    LeaveCriticalSection(&g_stateCs);
    return v;
}

__declspec(dllexport) long long GrImGui_FrameCount()
{
    return g_frame;
}

__declspec(dllexport) double GrImGui_LastFrameMillis()
{
    return g_lastFrameMs;
}

// v0.7.1: bind-capture support.
//   GrImGui_SetMousePassthrough(1) - the managed side is capturing a bind: stop swallowing mouse messages
//                                    so the click reaches Unity's Input; (0) restores normal behaviour.
//   GrImGui_MouseDownMask()        - bit i set = ImGui sees mouse button i down (secondary capture source).
__declspec(dllexport) void GrImGui_SetMousePassthrough(int on)
{
    InterlockedExchange(&g_mousePassthrough, on ? 1 : 0);
    Log("MOUSE_PASSTHROUGH %s", on ? "on (mouse reaches Unity)" : "off (ImGui owns the mouse)");
}

__declspec(dllexport) int GrImGui_MouseDownMask()
{
    return (int)InterlockedCompareExchange(&g_mouseMask, 0, 0);
}

// v0.7.6 (item D4): freeze diagnosis + the paused swallow gate.
//   GrImGui_SetPaused(1)          - the managed side sees Time.timeScale <= 0: never swallow mouse messages.
//   GrImGui_MouseForwarded()      - mouse messages the WndProc let through since load.
//   GrImGui_MouseSwallowed()      - mouse messages the WndProc ate since load.
//   GrImGui_LastMouseMsg()        - the Win32 message id of the last mouse message seen.
__declspec(dllexport) void GrImGui_SetPaused(int on)
{
    LONG was = InterlockedExchange(&g_paused, on ? 1 : 0);
    if ((was != 0) != (on != 0))
        Log("MOUSE_SWALLOW_GATE paused=%d (paused -> never swallow)", on ? 1 : 0);
}

__declspec(dllexport) int GrImGui_MouseForwarded()
{
    return (int)InterlockedCompareExchange(&g_mouseForwarded, 0, 0);
}

__declspec(dllexport) int GrImGui_MouseSwallowed()
{
    return (int)InterlockedCompareExchange(&g_mouseSwallowed, 0, 0);
}

__declspec(dllexport) int GrImGui_LastMouseMsg()
{
    return (int)InterlockedCompareExchange(&g_lastMouseMsg, 0, 0);
}

// v0.32.0 (review #9): 1 while the PLAYER physically holds the left button (an untagged WM_LBUTTONDOWN reached the
// game window and no untagged WM_LBUTTONUP / focus loss followed), else 0.
__declspec(dllexport) int GrImGui_PhysicalLeftDown()
{
    return (int)InterlockedCompareExchange(&g_physLeft, 0, 0);
}

// v0.37.5: 1 while the PLAYER physically holds the right button (an untagged WM_RBUTTONDOWN reached the game window and
// no untagged WM_RBUTTONUP / focus loss followed), else 0.
__declspec(dllexport) int GrImGui_PhysicalRightDown()
{
    return (int)InterlockedCompareExchange(&g_physRight, 0, 0);
}

// v0.36.4: on-demand glyphs (see g_fontRebuildReq).
//   GrImGui_SetFontCallback(fn)   - fn re-adds the fonts to the (cleared) atlas; called on the render thread between frames.
//   GrImGui_RequestFontRebuild()  - rebuild before the next frame (any thread; several requests collapse into one).
//   GrImGui_FontRebuilds()        - rebuilds performed since load.
__declspec(dllexport) void GrImGui_SetFontCallback(GrCallback fn)
{
    g_fontCb = fn;
    Log("SET_FONT_CALLBACK fn=%p", (void*)fn);
}

__declspec(dllexport) void GrImGui_RequestFontRebuild()
{
    InterlockedExchange(&g_fontRebuildReq, 1);
}

__declspec(dllexport) int GrImGui_FontRebuilds()
{
    return (int)InterlockedCompareExchange(&g_fontRebuilds, 0, 0);
}

} // extern "C"

// ---------------------------------------------------------------------------- entry
BOOL WINAPI DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hSelf = hModule;
        DisableThreadLibraryCalls(hModule);
        InitializeCriticalSection(&g_logCs);
        InitializeCriticalSection(&g_msgCs);
        InitializeCriticalSection(&g_stateCs);
        InitializeCriticalSection(&g_cfgCs);
        DWORD logPathLength = GetEnvironmentVariableA("GRASSIST_IMGUI_LOG_PATH", g_logPath, MAX_PATH);
        if (logPathLength == 0 || logPathLength >= MAX_PATH) g_logPath[0] = '\0';
        Log("NATIVE_LOAD pid=%lu dll=%p ptr=%d imgui=%s log='%s'",
            GetCurrentProcessId(), (void*)hModule, (int)sizeof(void*), IMGUI_VERSION, g_logPath);
        HANDLE t = CreateThread(nullptr, 0, HookThread, nullptr, 0, nullptr);
        if (t) CloseHandle(t);
        else Log("THREAD_FAIL err=%lu", GetLastError());
    }
    return TRUE;
}

using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.21.0 — 跳过更新公告, TRUE skip (user: 「改为真跳过，直接让程序跳过这一步，不再使用检测公告、1帧点击关闭」).
///
/// v0.19.0–v0.20.x let the notice appear, detected it from <c>LoadingNoticePanel_Logic.Update</c>, hid
/// <c>noticeObj</c> and called the panel's <c>OnClick()</c> one tick later. That is gone. The login state machine's
/// notice STEP is now completed by the game's own step API, and the panel is never asked to show anything:
///
/// Evidence (notice-probe decomp, docs/evidence/launch-pickup-evidence.md §1.2/§1.3):
///  * <c>MainProcess.InitSteamNotice.Start</c> (RVA 0x6E1C40, unique) is the Steam flow's notice step. It
///    fires <c>ExecEvent("ShowEANotice", json)</c> (whose only consumer is
///    <c>LoadingNoticePanel_Logic.ShowNotice(object[])</c>, RVA 0xC9BAB0, unique) and then simply waits.
///  * <c>InitSteamNotice.EventPush</c> (0x6E1BE0): <c>if (name == "ClickLogin") this->vtable[0x178](this)</c>.
///    Vtable offset 0x178 = slot 5 = <c>OnePObjectBase.Finish()</c> (RVA 0x6FDD70). The 确认 button's only effect
///    on the login flow is therefore "call Finish() on the notice step".
///  * <c>MainProcess.SteamLogin.Start</c> (0x6FE9F0) ends with the very same <c>vtable[0x178]</c> call, i.e. a step
///    finishing itself synchronously from inside its own <c>Start()</c> is a pattern the game already uses.
///  * <c>InitWegameNotice</c> / <c>InitZhanMengNotice</c> have the identical <c>EventPush</c> and are handled the
///    same way.
///
/// What we do (one Harmony instance, one detour per method):
///  (1) prefix on <c>Init*Notice.Start</c>: arm "inside the notice step";
///  (2) prefix on <c>LoadingNoticePanel_Logic.ShowNotice</c>: while armed, return false — the original never runs,
///      so <c>noticeObj</c> is never activated, no text is set, nothing is drawn (not even for one frame);
///  (3) postfix on <c>Init*Notice.Start</c>: if (2) actually suppressed the notice during this Start, call the
///      step's own <c>Finish()</c> — exactly what <c>ClickLogin</c> would have done, but zero frames later.
/// The suppression is tied to (3): the notice is only swallowed while we are inside a patched Start whose postfix
/// will finish the step. If <c>Finish()</c> ever fails, the fallback re-activates <c>noticeObj</c> so the
/// 确认 button is reachable and the login can never dead-end. Off = every hook returns immediately.
/// </summary>
internal static class NoticeSkip
{
    private const string HarmonyId = "gra.assist.noticeskip";
    private static readonly string[] StepTypes =
        { "MainProcess.InitSteamNotice", "MainProcess.InitWegameNotice", "MainProcess.InitZhanMengNotice" };

    private static bool _showPatched;       // the ShowNotice prefix is bound
    private static int _stepsPatched;       // how many Init*Notice.Start got the prefix/postfix pair
    private static MethodInfo _finish;      // MainProcess.OnePObjectBase.Finish() (slot 5, RVA 0x6FDD70)

    [ThreadStatic] private static int _depth;          // inside a patched Init*Notice.Start
    [ThreadStatic] private static bool _suppressed;    // ShowNotice was swallowed during it
    [ThreadStatic] private static object _panel;       // the panel whose ShowNotice we swallowed (fallback only)

    private static bool On()
    {
        try { return Settings.Enabled.Value && Settings.NoticeSkipAnnouncement.Value; }
        catch { return false; }
    }

    public static void Patch()
    {
        try
        {
            var harmony = new Harmony(HarmonyId);

            // Finish() must be resolvable, otherwise suppressing the notice could dead-end the login.
            var baseT = GameApi.T("MainProcess.OnePObjectBase");
            _finish = HookGuard.Resolve(baseT, "Finish", "");
            if (_finish == null)
            {
                Plugin.Heartbeat("NOTICE_SKIP_PATCH", "0/4 OnePObjectBase.Finish/0 not found - feature inert (no bind)");
                return;
            }

            // (1)+(3) the notice step(s)
            var pre = new HarmonyMethod(typeof(NoticeSkip).GetMethod(nameof(StartPrefix), BindingFlags.Static | BindingFlags.NonPublic));
            var post = new HarmonyMethod(typeof(NoticeSkip).GetMethod(nameof(StartPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            var sb = new System.Text.StringBuilder();
            foreach (var name in StepTypes)
            {
                string label = name + ".Start/0";
                var m = HookGuard.Resolve(GameApi.T(name), "Start", "");
                if (m == null) { sb.Append(' ').Append(label).Append("=missing"); continue; }
                if (HookGuard.Reject(m, label, "NOTICE_SKIP_PATCH") != null) { sb.Append(' ').Append(label).Append("=rejected"); continue; }
                if (!HookGuard.Claim(m, HarmonyId)) { sb.Append(' ').Append(label).Append("=owned:").Append(HookGuard.OwnerOf(m)); continue; }
                harmony.Patch(m, prefix: pre, postfix: post);
                _stepsPatched++;
                sb.Append(' ').Append(label).Append("[rva=").Append(HookGuard.RvaText(m)).Append(']');
            }

            // (2) the panel's ShowNotice — only bound when at least one step can finish itself
            if (_stepsPatched > 0)
            {
                const string label = "LoadingNoticePanel_Logic.ShowNotice/1";
                var m = HookGuard.Resolve(GameApi.T("LoadingNoticePanel_Logic"), "ShowNotice", "Il2CppReferenceArray`1");
                if (m == null) sb.Append(' ').Append(label).Append("=missing");
                else if (HookGuard.Reject(m, label, "NOTICE_SKIP_PATCH") != null) sb.Append(' ').Append(label).Append("=rejected");
                else if (!HookGuard.Claim(m, HarmonyId)) sb.Append(' ').Append(label).Append("=owned:").Append(HookGuard.OwnerOf(m));
                else
                {
                    harmony.Patch(m, prefix: new HarmonyMethod(typeof(NoticeSkip).GetMethod(nameof(ShowNoticePrefix),
                        BindingFlags.Static | BindingFlags.NonPublic)));
                    _showPatched = true;
                    sb.Append(' ').Append(label).Append("[rva=").Append(HookGuard.RvaText(m)).Append(']');
                }
            }

            Plugin.Heartbeat("NOTICE_SKIP_PATCH", "steps=" + _stepsPatched + "/" + StepTypes.Length +
                " show=" + (_showPatched ? "1" : "0") + " finish=" + HookGuard.RvaText(_finish) + " |" + sb +
                (_showPatched ? " (true skip: the notice step finishes itself, the panel never shows)" : " - feature inert"));
        }
        catch (Exception e)
        {
            Plugin.Heartbeat("NOTICE_SKIP_PATCH", "err " + e.GetType().Name + ": " + e.Message);
        }
    }

    // (1)
    private static void StartPrefix()
    {
        try
        {
            if (!_showPatched || !On()) return;
            if (_depth++ == 0) { _suppressed = false; _panel = null; }
        }
        catch { }
    }

    // (2)
    private static bool ShowNoticePrefix(object __instance)
    {
        try
        {
            if (_depth <= 0 || !_showPatched || !On()) return true;   // outside our step: the game shows it normally
            _suppressed = true;
            _panel = __instance;
            return false;                                               // never show the notice
        }
        catch { return true; }
    }

    // (3)
    private static void StartPostfix(object __instance, MethodBase __originalMethod)
    {
        if (_depth <= 0) return;
        if (--_depth > 0) return;
        bool suppressed = _suppressed;
        object panel = _panel;
        _suppressed = false; _panel = null;
        string step = __originalMethod?.DeclaringType?.Name ?? "?";
        if (!suppressed)
        {
            Plugin.Heartbeat("NOTICE_SKIP", "step=" + step + " no ShowEANotice during Start - left to the game");
            return;
        }
        try
        {
            GameApi.InvokeGuarded(_finish, __instance, Array.Empty<object>());
            Plugin.Heartbeat("NOTICE_SKIP", "step=" + step + " scene=" + Plugin.SafeScene() +
                " notice suppressed, step finished (OnePObjectBase.Finish, = ClickLogin) - announcement skipped");
        }
        catch (Exception e)
        {
            var u = e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
            Plugin.Heartbeat("NOTICE_SKIP", "step=" + step + " Finish FAILED " + u.GetType().Name + ": " + u.Message +
                " - fallback: showing the notice object so 确认 is reachable");
            try { (GameApi.GetInst(panel, "noticeObj") as GameObject)?.SetActive(true); } catch { }
        }
    }
}

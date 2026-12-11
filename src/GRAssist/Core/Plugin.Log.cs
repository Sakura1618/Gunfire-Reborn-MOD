using System;
using System.Collections.Generic;
using System.IO;

namespace GRAssist;

/// <summary>
/// Plugin logging: the heartbeat writer (<c>plugin-heartbeat.log</c>, one line per event:
/// <c>ISO-time TAB TAG TAB key=value…</c>). Part of the Plugin partial class (see Core/Plugin.cs).
///
/// Rules for callers:
/// <list type="bullet">
/// <item><description>per-frame paths use <see cref="HeartbeatThrottled"/>, or — when the message is costly to
/// build — gate the whole build with <see cref="ShouldLog"/> first (the throttled overload still evaluates its
/// interpolated string every call);</description></item>
/// <item><description>every method here is safe from any thread (render thread, watchdog thread).</description></item>
/// </list>
/// </summary>
public partial class Plugin
{
    private static readonly Dictionary<string, DateTime> _lastBeat = new(StringComparer.Ordinal);

    /// <summary>
    /// Rate-limited heartbeat: at most one line per <paramref name="minSeconds"/> per tag.
    /// Per-frame code paths must use this, never raw <see cref="Heartbeat"/>.
    /// </summary>
    public static void HeartbeatThrottled(string tag, string msg, double minSeconds = 1.0)
    {
        try
        {
            // v0.32.0 (review #2): this is also called from the RENDER thread (ImGuiBackend.OnFrame / ImGuiUi), and a
            // Dictionary written by two threads at once can corrupt its buckets and spin forever. The throttle map
            // shares _heartbeatLock with Heartbeat() (Monitor is re-entrant, so the nested Heartbeat call is fine).
            lock (_heartbeatLock)
            {
                var now = DateTime.UtcNow;
                if (_lastBeat.TryGetValue(tag, out var last) && (now - last).TotalSeconds < minSeconds) return;
                _lastBeat[tag] = now;
                Heartbeat(tag, msg);
            }
        }
        catch { }
    }

    /// <summary>
    /// v0.33.0 (perf): check-and-claim the throttle slot of <paramref name="tag"/> WITHOUT a message, so a hot path
    /// builds its (often expensive) line only when it will actually be written:
    /// <code>if (Plugin.ShouldLog("ESP_DRAWN", 2.0)) Plugin.Heartbeat("ESP_DRAWN", $"…");</code>
    /// Shares the per-tag clock with <see cref="HeartbeatThrottled"/>.
    /// </summary>
    public static bool ShouldLog(string tag, double minSeconds)
    {
        try
        {
            lock (_heartbeatLock)
            {
                var now = DateTime.UtcNow;
                if (_lastBeat.TryGetValue(tag, out var last) && (now - last).TotalSeconds < minSeconds) return false;
                _lastBeat[tag] = now;
                return true;
            }
        }
        catch { return false; }
    }

    // v0.20.5: the watchdog thread writes ALIVE lines while the main thread writes its own, so every heartbeat
    // takes this lock.
    private static readonly object _heartbeatLock = new();

    // v0.30.0 — ONE persistent append handle + a per-tag rate limit (RatePerTagPerSec). A throttled tag is dropped
    // (counted) and its next allowed line carries `dropped=N`, so nothing is silently lost. Critical tags bypass
    // the limit: LOAD / ALIVE / FROZEN / PAUSE_RECOVER / LOG_ROTATE / *_ERR.
    private const int RatePerTagPerSec = 6;
    private static readonly Dictionary<string, long> _hbNextMs = new();
    private static readonly Dictionary<string, int> _hbDropped = new();
    private static StreamWriter _hbWriter;
    private static long _hbOpenFailUntil;

    // v0.33.0 (review: the live log was unbounded within a session - LogArchive only rotates at startup): once the
    // live file passes LiveCapBytes it is moved into logs\ (heartbeat-<time>-live.log, same retention as
    // the startup archive) and a fresh file is started; the first line of the new file says so.
    private const long LiveCapBytes = 64L * 1024 * 1024;
    private static long _hbBytes = -1;
    private static long _hbCap = LiveCapBytes;   // raised by one cap after a failed rotation (no retry storm)

    // v0.36.1: RECYCLE_SEND too (bounded by RecycleFeature's own line budget) - its pre/post pair brackets a direct
    // game call and must never be throttled away (the 2026-10-26 F8 crash left no line after `RECYCLE_ROUTE bound`).
    // v0.36.3: BOSS_CG_LOCAL likewise (one line per CG ended early; v0.36.2's BOSS_CG_SEND is gone).
    // v0.42.1: RECYCLE (start / done per key press), RECYCLE_CUP and RECYCLE_SCROLL (session-capped at 60+40 / 120) too -
    // a 金爵 the server takes at once ends the batch < 166 ms after `start`, and the `done` line was being dropped.
    private static bool HrBypass(string tag) =>
        tag == "LOAD" || tag == "ALIVE" || tag == "FROZEN" || tag == "PAUSE_RECOVER" ||
        tag == "LOG_ROTATE" || tag == "RECYCLE_SEND" || tag == "BOSS_CG_LOCAL" ||
        tag == "RECYCLE" || tag == "RECYCLE_CUP" || tag == "RECYCLE_SCROLL" ||
        tag == "AUTOFIRE_SWITCH" ||   // v0.36.5: <= 5 lines per weapon switch the player makes
        tag == "AUTO_CANNON" ||       // v0.44.1: session-capped at 200 lines; pick / taken / fire came < 166 ms apart
        tag == "DMG_PROBE" ||         // v0.46.1: session-capped (v0.47.0: 1200 lines); a summary is ~22 lines written at once
        tag == "BUILD_PROBE" ||       // v0.47.0: session-capped at 600 lines; a build change is ~13 lines written at once
        tag.EndsWith("_ERR", StringComparison.Ordinal);

    public static void Heartbeat(string tag, string msg)
    {
        try
        {
            lock (_heartbeatLock)
            {
                long nowMs = Environment.TickCount64;
                if (!HrBypass(tag))
                {
                    if (_hbNextMs.TryGetValue(tag, out long next) && nowMs < next)
                    {
                        _hbDropped.TryGetValue(tag, out int d);
                        _hbDropped[tag] = d + 1;
                        return;
                    }
                    _hbNextMs[tag] = nowMs + (1000 / RatePerTagPerSec);
                    if (_hbDropped.TryGetValue(tag, out int drop) && drop > 0)
                    {
                        msg += " dropped=" + drop;
                        _hbDropped[tag] = 0;
                    }
                }
                string line = $"{DateTime.Now:o}\t{tag}\t{msg}\n";
                if (_hbWriter == null && nowMs >= _hbOpenFailUntil) OpenWriter(nowMs);
                if (_hbWriter != null)
                {
                    try { _hbWriter.Write(line); }
                    catch
                    {
                        // a broken handle must not stay broken for the rest of the session: drop it, reopen next line
                        try { _hbWriter.Dispose(); } catch { }
                        _hbWriter = null;
                        _hbOpenFailUntil = nowMs + 1000;
                        return;
                    }
                    _hbBytes += line.Length;   // chars ~ bytes for this ASCII-dominated log; only a cap, not accounting
                    if (_hbBytes > _hbCap) RotateLive();
                }
                else File.AppendAllText(HeartbeatPath, line);
            }
        }
        catch { }
    }

    private static void OpenWriter(long nowMs)
    {
        try
        {
            var fs = new FileStream(HeartbeatPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _hbWriter = new StreamWriter(fs) { AutoFlush = true };
            _hbBytes = fs.Length;
        }
        catch { _hbWriter = null; _hbOpenFailUntil = nowMs + 5000; }
    }

    /// <summary>Called under <see cref="_heartbeatLock"/>.</summary>
    private static void RotateLive()
    {
        long size = _hbBytes;
        try { _hbWriter.Dispose(); } catch { }
        _hbWriter = null;
        string note = LogArchive.RotateLive(HeartbeatPath, "heartbeat");
        OpenWriter(Environment.TickCount64);
        _hbCap = note.StartsWith("rotate-failed", StringComparison.Ordinal) ? _hbBytes + LiveCapBytes : LiveCapBytes;
        if (_hbWriter != null)
            _hbWriter.Write($"{DateTime.Now:o}\tLOG_ROTATE\tlive file passed {size / (1024 * 1024)}MB -> {note}\n");
    }
}

using System;
using System.Diagnostics;
using System.Text;

namespace GRAssist;

/// <summary>Read-only, bounded combat timing. Main-thread managed bodies only; parent timings are inclusive.
/// No game calls, new detours, target limits, ray-budget changes or per-shot allocations.</summary>
internal static class CombatPerf
{
    internal enum Area { AimTick, Acquire, Los, ZoneScan, Silent, CenterRay, Spread, Tracking, LateAim, UiTick, Count }
    private static readonly string[] Names = { "aim", "acquire", "los", "zones", "silent", "center", "spread", "track", "late", "ui" };
    private static readonly long[] Calls = new long[(int)Area.Count], Ticks = new long[(int)Area.Count], Max = new long[(int)Area.Count];
    private static readonly long[] WindowCalls = new long[(int)Area.Count], WindowTicks = new long[(int)Area.Count], WindowMax = new long[(int)Area.Count];
    private static int _owner, _frame, _windowFrames, _spikes, _summaries;
    private static long _start, _windowStart, _lastSpike, _allocated, _windowAllocated;
    private static int _gc0, _gc1, _gc2, _windowGc0, _windowGc1, _windowGc2;
    private static double _windowFrameMax;
    private static int _candidates = -1, _eligible = -1, _rays, _overlaps;
    private static int _windowCandidates = -1, _windowEligible = -1, _windowRays, _windowOverlaps;
    private static bool _disabled;
    // v0.34.1: the GAME heap (IL2CPP / Boehm) collection counter. Wired by Plugin once the game is ready
    // (Il2CppSystem.GC.CollectionCount, System.GC$CollectionCount RVA 0x1EBD5B0 - a read, never hooked); null in
    // the isolated regression. A COMBAT_PERF spike with gameGc>=1 is a game GC pause landing in that frame.
    internal static Func<int> GameGcCount;
    private static int _ggc = -1, _windowGgc = -1;
    private const int SpikeLimit = 120, SummaryLimit = 240;
    private static bool Finished => _disabled || (_spikes >= SpikeLimit && _summaries >= SummaryLimit);

    internal readonly struct Scope : IDisposable
    {
        private readonly Area _area;
        private readonly long _begin;
        internal Scope(Area area)
        {
            _area = area;
            _begin = _owner != 0 && !Finished && Environment.CurrentManagedThreadId == _owner
                ? Stopwatch.GetTimestamp() : 0;
        }
        public void Dispose()
        {
            if (_begin == 0) return;
            long elapsed = Stopwatch.GetTimestamp() - _begin;
            int i = (int)_area;
            Calls[i]++;
            Ticks[i] += elapsed;
            if (elapsed > Max[i]) Max[i] = elapsed;
        }
    }

    internal static Scope Measure(Area area) => new(area);

    internal static void Candidates(int candidates, int eligible, int rays, int overlaps)
    {
        if (_owner == 0 || Finished || Environment.CurrentManagedThreadId != _owner) return;
        _candidates = candidates; _eligible = eligible; _rays = rays; _overlaps = overlaps;
    }

    /// <summary>Called once per ready main-thread Drive. Frame duration includes the intervening game work.</summary>
    internal static void Frame(int frame)
    {
        if (Finished) return;
        try
        {
            if (_owner == 0) _owner = Environment.CurrentManagedThreadId;
            int ggc = -1;
            var g = GameGcCount;
            if (g != null) { try { ggc = g(); } catch { GameGcCount = null; } }
            Advance(frame, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread(),
                GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), ggc);
        }
        catch { _disabled = true; } // diagnostics must never abort the gameplay Drive
    }

    // Separate sampled inputs from aggregation so limits and boundary accounting can be tested without Unity.
    internal static void Advance(int frame, long now, long allocated, int gc0, int gc1, int gc2) =>
        Advance(frame, now, allocated, gc0, gc1, gc2, -1);

    internal static void Advance(int frame, long now, long allocated, int gc0, int gc1, int gc2, int gameGc)
    {
        if (Finished) return;
        if (_start != 0)
        {
            double ms = (now - _start) * 1000.0 / Stopwatch.Frequency;
            _windowFrames++;
            if (ms > _windowFrameMax) _windowFrameMax = ms;
            _windowCandidates = Math.Max(_windowCandidates, _candidates);
            _windowEligible = Math.Max(_windowEligible, _eligible);
            _windowRays += _rays; _windowOverlaps += _overlaps;
            bool busy = false;
            for (int i = 0; i < Calls.Length; i++)
            {
                // UI alone is not evidence of combat. Keep summaries available for the late run.
                if (i != (int)Area.UiTick && i != (int)Area.AimTick && Calls[i] > 0) busy = true;
                WindowCalls[i] += Calls[i];
                WindowTicks[i] += Ticks[i];
                if (Max[i] > WindowMax[i]) WindowMax[i] = Max[i];
            }
            if (busy && ms >= 25 && _spikes < SpikeLimit &&
                (_lastSpike == 0 || now - _lastSpike >= Stopwatch.Frequency))
            {
                _spikes++;
                _lastSpike = now;
                Emit("spike", _frame, 1, ms, ms, allocated - _allocated,
                    gc0 - _gc0, gc1 - _gc1, gc2 - _gc2, Delta(gameGc, _ggc), Calls, Ticks, Max,
                    _candidates, _eligible, _rays, _overlaps);
            }
            if (now - _windowStart >= 15L * Stopwatch.Frequency)
            {
                bool combatWindow = false;
                for (int i = 0; i < WindowCalls.Length; i++)
                    if (i != (int)Area.UiTick && i != (int)Area.AimTick && WindowCalls[i] > 0) combatWindow = true;
                if (combatWindow && _summaries < SummaryLimit)
                {
                    _summaries++;
                    Emit("summary", _frame, _windowFrames, (now - _windowStart) * 1000.0 / Stopwatch.Frequency,
                        _windowFrameMax, allocated - _windowAllocated,
                        gc0 - _windowGc0, gc1 - _windowGc1, gc2 - _windowGc2, Delta(gameGc, _windowGgc), WindowCalls, WindowTicks, WindowMax,
                        _windowCandidates, _windowEligible, _windowRays, _windowOverlaps);
                }
                Array.Clear(WindowCalls, 0, WindowCalls.Length);
                Array.Clear(WindowTicks, 0, WindowTicks.Length);
                Array.Clear(WindowMax, 0, WindowMax.Length);
                _windowFrames = 0;
                _windowFrameMax = 0;
                _windowCandidates = _windowEligible = -1;
                _windowRays = _windowOverlaps = 0;
                _windowStart = now;
                _windowAllocated = allocated;
                _windowGc0 = gc0; _windowGc1 = gc1; _windowGc2 = gc2; _windowGgc = gameGc;
            }
        }
        else
        {
            _windowStart = now;
            _windowAllocated = allocated;
            _windowGc0 = gc0; _windowGc1 = gc1; _windowGc2 = gc2; _windowGgc = gameGc;
        }
        Array.Clear(Calls, 0, Calls.Length);
        Array.Clear(Ticks, 0, Ticks.Length);
        Array.Clear(Max, 0, Max.Length);
        _start = now; _frame = frame; _allocated = allocated;
        _candidates = _eligible = -1; _rays = _overlaps = 0;
        _gc0 = gc0; _gc1 = gc1; _gc2 = gc2; _ggc = gameGc;
    }

    private static int Delta(int now, int before) => now >= 0 && before >= 0 ? now - before : -1;

    private static void Emit(string mode, int frame, int frames, double spanMs, double frameMax, long allocated,
        int gc0, int gc1, int gc2, int gameGc, long[] calls, long[] ticks, long[] max,
        int candidates, int eligible, int rays, int overlaps)
    {
        var s = new StringBuilder(512);
        s.Append("mode=").Append(mode).Append(" frame=").Append(frame).Append(" frames=").Append(frames)
            .Append(" spanMs=").Append(spanMs.ToString("F2")).Append(" frameMaxMs=").Append(frameMax.ToString("F2"))
            .Append(" clrAllocBytes=").Append(allocated).Append(" clrGc=").Append(gc0).Append('/').Append(gc1).Append('/').Append(gc2)
            .Append(" gameGc=").Append(gameGc >= 0 ? gameGc.ToString() : "?")
            .Append(" cands=").Append(candidates).Append(" eligible=").Append(eligible)
            .Append(" rays=").Append(rays).Append(" overlaps=").Append(overlaps)
            .Append(" inclusive=1 mainThreadBodies=1");
        for (int i = 0; i < calls.Length; i++)
        {
            if (calls[i] == 0) continue;
            s.Append(' ').Append(Names[i]).Append("[n=").Append(calls[i])
                .Append(" ms=").Append((ticks[i] * 1000.0 / Stopwatch.Frequency).ToString("F3"))
                .Append(" max=").Append((max[i] * 1000.0 / Stopwatch.Frequency).ToString("F3")).Append(']');
        }
        Plugin.Heartbeat("COMBAT_PERF", s.ToString());
    }
}

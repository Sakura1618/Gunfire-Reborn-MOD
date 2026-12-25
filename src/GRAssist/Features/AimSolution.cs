using System;
using UnityEngine;

namespace GRAssist;

// v0.34.0 — the shared aim contract (docs/evidence/silent-tracking-evidence.md §6, GRMod/reference/docs/README.md §6).
//
// Up to v0.33.x every consumer re-derived "the target" on its own: the pull aimed at a lead/slew point computed only in
// its late write, the trigger measured the RAW point with the tick's angle, 静默自瞄 read the raw point and 子弹追踪 read
// it again from a hook that never saw our bullets. They could each be "right" and still disagree on a moving target.
// Now PullEngine publishes ONE AimSolution per tick and every consumer reads it, re-evaluating the point from the live
// anchor transform at its own moment (late write / trigger decision / shot creation / bullet frame).
//
// Game thread only: the hooks that read it (GetScreenRayEndPos, HitTargetCtrl) run inside the game's own update on the
// main thread, the same thread as Drive(). Nothing here is touched by the render thread.

/// <summary>
/// v0.34.0 — the live source of an aim point: a Transform plus either a local offset (<c>TransformPoint</c>) or its
/// position, plus a world-space offset (<c>Aim/WeakOffsetY</c>, or the half-height of the <c>gameTrans</c> fallback).
/// <see cref="TryEval"/> re-reads it now; a destroyed or re-created transform (native pointer changed) is a miss and
/// the caller falls back to the sampled point.
/// </summary>
internal struct AimAnchor
{
    public Transform T;
    public IntPtr Ptr;
    public Vector3 Local;
    public Vector3 WorldOff;
    public bool UseLocal;

    public static AimAnchor At(Transform t, Vector3 worldOff) =>
        new() { T = t, Ptr = GameApi.Ptr(t), WorldOff = worldOff, UseLocal = false };

    public static AimAnchor Offset(Transform t, Vector3 local, Vector3 worldOff) =>
        new() { T = t, Ptr = GameApi.Ptr(t), Local = local, WorldOff = worldOff, UseLocal = true };

    public bool Has => !ReferenceEquals(T, null);

    public bool TryEval(out Vector3 p)
    {
        p = default;
        if (ReferenceEquals(T, null)) return false;
        try
        {
            if (!GameApi.Alive(T) || GameApi.Ptr(T) != Ptr) return false;
            p = (UseLocal ? T.TransformPoint(Local) : T.position) + WorldOff;
            return Ballistics.Finite(p);
        }
        catch { return false; }
    }
}

/// <summary>
/// v0.34.0 — α–β filter on the target ENTITY's anchor (the position the ESP boxes follow, not the bone that flips
/// between head and body). World-space velocity: the bullet does not inherit the shooter's motion
/// (<c>HitTargetCtrl</c>: <c>pos += dir * m_speed * dt</c>, evidence §2.2/§2.3), so no camera/hero velocity is
/// subtracted anywhere. Teleports (&gt;3 m residual), gaps (&gt;0.5 s) and target switches restart the filter.
/// </summary>
internal struct AbTrack
{
    // Benedict–Bordner pair: beta = alpha^2 / (2 - alpha). alpha 0.5 follows a strafe within ~3 frames.
    private const float Alpha = 0.5f, Beta = 0.1667f, MaxSpeed = 40f, Teleport2 = 9f;
    public Vector3 X, V;
    public float T;
    public int Samples;

    public bool Ok => Samples >= 4;

    public void Reset() { Samples = 0; V = Vector3.zero; }

    public void Update(Vector3 z, float t)
    {
        if (!Ballistics.Finite(z)) return;
        if (Samples == 0) { X = z; V = Vector3.zero; T = t; Samples = 1; return; }
        float dt = t - T;
        if (dt < 0.0005f) return;                                        // same frame: nothing new
        if (dt > 0.5f) { X = z; V = Vector3.zero; T = t; Samples = 1; return; }
        Vector3 pred = X + V * dt;
        Vector3 r = z - pred;
        if (r.sqrMagnitude > Teleport2) { X = z; V = Vector3.zero; T = t; Samples = 1; return; }
        X = pred + Alpha * r;
        V += (Beta / dt) * r;
        float m = V.magnitude;
        if (m > MaxSpeed) V *= MaxSpeed / m;
        if (!Ballistics.Finite(V)) V = Vector3.zero;
        T = t;
        Samples++;
    }
}

/// <summary>v0.34.0 — pure maths (no Unity object, no game API): the no-drag, no-gravity intercept.</summary>
internal static class Ballistics
{
    /// <summary>
    /// Smallest <c>t &gt; 0</c> with <c>|d + v·t| = s·t</c> (d = target − origin, v = target world velocity, s = bullet
    /// speed): <c>(v·v − s²)t² + 2(d·v)t + d·d = 0</c>. False when the target outruns the bullet.
    /// </summary>
    public static bool Intercept(Vector3 d, Vector3 v, float s, out float t)
    {
        t = 0f;
        if (!(s > 0f) || float.IsInfinity(s)) return false;
        double dx = d.x, dy = d.y, dz = d.z, vx = v.x, vy = v.y, vz = v.z;
        double c = dx * dx + dy * dy + dz * dz;
        if (c < 1e-10) return true;                                     // already there
        double a = vx * vx + vy * vy + vz * vz - (double)s * s;
        double b = 2.0 * (dx * vx + dy * vy + dz * vz);
        double r;
        if (Math.Abs(a) < 1e-9)
        {
            if (b >= 0.0) return false;                                  // |v| == s and moving away
            r = -c / b;
        }
        else
        {
            double disc = b * b - 4.0 * a * c;
            if (disc < 0.0) return false;
            double sq = Math.Sqrt(disc);
            double q = -0.5 * (b + (b >= 0.0 ? sq : -sq));               // stable form, q != 0 because c > 0
            double r1 = q / a, r2 = c / q;
            r = double.MaxValue;
            if (r1 > 0.0 && r1 < r) r = r1;
            if (r2 > 0.0 && r2 < r) r = r2;
            if (r == double.MaxValue) return false;
        }
        if (double.IsNaN(r) || double.IsInfinity(r) || r <= 0.0) return false;
        t = (float)r;
        return true;
    }

    /// <summary>Rotate <paramref name="want"/> (a point) about <paramref name="pivot"/> so that its angle from
    /// <paramref name="basePoint"/> is at most <paramref name="maxDeg"/>; magnitude around the pivot is kept.</summary>
    public static Vector3 ClampAngle(Vector3 pivot, Vector3 basePoint, Vector3 want, float maxDeg, out float deg, out bool clamped)
    {
        clamped = false;
        deg = 0f;
        Vector3 b = basePoint - pivot, w = want - pivot;
        if (b.sqrMagnitude < 1e-8f || w.sqrMagnitude < 1e-8f) return want;
        deg = Vector3.Angle(b, w);
        if (maxDeg <= 0f || deg <= maxDeg) return want;
        clamped = true;
        return pivot + Vector3.RotateTowards(b.normalized * w.magnitude, w, maxDeg * Mathf.Deg2Rad, 0f);
    }

    public static bool Finite(Vector3 v) =>
        !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z) &&
        !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);

    public static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
}

/// <summary>
/// v0.34.0 — the ONE published target solution. Written by <see cref="PullEngine"/> once per tick, read by the pull's
/// late write, <see cref="AutoFireFeature"/>, <see cref="SilentAim"/> and <see cref="BulletTracking"/>.
/// Identity = <see cref="TargetId"/> + <see cref="ObjPtr"/> + <see cref="Epoch"/>; <see cref="Generation"/> changes on
/// a target switch AND on an aim-part switch (weak ↔ body), so a trigger settle timer bound to it can never be
/// inherited across either.
/// </summary>
internal sealed class AimSolution
{
    /// <summary>A solution older than this is not "fresh": no consumer may act on it (fail closed).</summary>
    public const float Ttl = 0.25f;
    /// <summary>The flight-time ceiling of the intercept (a longer solution is treated as "no lead").</summary>
    public const float MaxFlight = 1.0f;

    public bool Valid;
    public ZhuLongTargets.Kind Objective;
    public int TargetId = -1;
    public NewPlayerObject Obj;
    public IntPtr ObjPtr;
    public int Epoch = -1;
    public int Generation;
    public string Part = "-";
    public AimAnchor Anchor;
    public Vector3 Point;
    public Vector3 Velocity;
    public bool VelocityOk;
    public float SampleTime = -99f;
    public int SampleFrame = -1;
    public float Distance;
    /// <summary>Angle between the camera forward and <see cref="Point"/> at the sample (selection metric).</summary>
    public float AngleDeg;
    /// <summary>The selection-time line of sight (Aim/RequireVisibleRay; true when that gate is off).</summary>
    public bool Visible = true;
    /// <summary>The trigger's own strict, fail-closed line of sight (AutoFire/RequireVisibleRay).</summary>
    public bool LosClear = true;
    public string LosBlock;
    public float Speed;
    public string SpeedRoute = "-";
    public int WeaponKey;
    public bool Predict;
    public float LeadMs;
    public float MaxLeadDeg;

    public bool Fresh(float now) => Valid && TargetId >= 0 && now >= SampleTime && now - SampleTime <= Ttl &&
        Epoch == Plugin.LevelEpoch && (Objective == ZhuLongTargets.Kind.None || Eff.Auto);

    public void Clear()
    {
        Valid = false;
        Objective = ZhuLongTargets.Kind.None;
        TargetId = -1;
        Obj = null;
        ObjPtr = IntPtr.Zero;
        Anchor = default;
        VelocityOk = false;
        Velocity = Vector3.zero;
        Part = "-";
        LosClear = true;
        LosBlock = null;
    }

    /// <summary>The aim point NOW: the live anchor, else the sample extrapolated by the velocity (bounded by Ttl).</summary>
    public Vector3 Live(float now)
    {
        if (Anchor.TryEval(out var p)) return p;
        float dt = Mathf.Clamp(now - SampleTime, 0f, Ttl);
        return VelocityOk ? Point + Velocity * dt : Point;
    }

    /// <summary>
    /// Where a shot from <paramref name="origin"/> should go. Prediction only when <see cref="Predict"/> is on and a
    /// bullet speed is known (<paramref name="speed"/> &gt; 0 overrides the weapon speed — the tracking path passes the
    /// live ray's own <c>m_speed</c>): the intercept, clamped to <see cref="MaxLeadDeg"/> around the live point
    /// (0 = no lead at all, the key's documented meaning). Fallback: the fixed <c>Aim/LeadMs</c>, else the live point.
    /// </summary>
    public Vector3 AimFrom(Vector3 origin, float now, float speed, out Lead lead)
    {
        Vector3 p = Live(now);
        lead = new Lead { Route = "none" };
        if (!VelocityOk) { lead.Route = "no-vel"; return p; }
        float s = speed > 0f ? speed : Speed;
        Vector3 aim = p;
        if (Predict && s > 0f)
        {
            if (Ballistics.Intercept(p - origin, Velocity, s, out float t) && t <= MaxFlight)
            {
                aim = p + Velocity * t;
                lead.T = t;
                lead.Route = "intercept";
            }
            else lead.Route = "no-intercept";
        }
        else if (LeadMs > 0f)
        {
            lead.T = Mathf.Min(LeadMs, 500f) / 1000f;
            aim = p + Velocity * lead.T;
            lead.Route = "fixed";
        }
        if (lead.T > 0f)
        {
            if (MaxLeadDeg <= 0f) { lead.Route = "cap0"; lead.T = 0f; return p; }   // Aim/MaxLeadDeg 0 = no lead
            aim = Ballistics.ClampAngle(origin, p, aim, MaxLeadDeg, out lead.Deg, out lead.Clamped);
            if (!Ballistics.Finite(aim)) { lead = new Lead { Route = "nan" }; return p; }
        }
        lead.Speed = s;
        return aim;
    }

    /// <summary>The numbers of one <see cref="AimFrom"/> evaluation, for the log lines.</summary>
    internal struct Lead
    {
        public float T, Deg, Speed;
        public bool Clamped;
        public string Route;
    }
}

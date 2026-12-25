using System;

namespace GRAssist;

// Never catch up missed intervals after a pause or a lengthy batch.
internal sealed class RecycleClock
{
    private float _next, _period;
    internal void Reset() { _next = _period = 0f; }
    internal static float Seconds(float configured) =>
        float.IsFinite(configured) ? Math.Clamp(configured, 1f, 60f) : 3f;

    internal bool Due(float now, float configured)
    {
        float seconds = Seconds(configured);
        if (_period != seconds || _next - now > seconds)
        {
            _period = seconds;
            _next = now + seconds;
            return false;
        }
        if (now < _next) return false;
        _next = now + seconds;
        return true;
    }
}

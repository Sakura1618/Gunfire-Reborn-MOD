using UnityEngine;

namespace GRAssist;

/// <summary>
/// v0.4.5 — one global UI scale for everything GRAssist draws (panel + ESP + HUD).
///
/// The user plays at 2560x1440, where the old fixed pixel sizes were unreadable (tiny fonts, a clipped
/// menu). <c>UI.Scale = 0</c> means auto: <c>clamp(min(Screen.width/1920, Screen.height/1080), 0.75, 3.0)</c>
/// — 1.00 at 1080p, 1.33 at 1440p, 2.00 at 4K. A manual value (0.5-4.0) overrides it. Every literal pixel
/// size in the drawing code goes through <see cref="S"/>, so a resolution or config
/// change rescales the whole UI. The resolved value is logged once per change as <c>UI_SCALE</c>.
/// </summary>
internal static class UiScale
{
    public static float Value { get; private set; } = 1f;

    /// <summary>Scaled pixels (float).</summary>
    public static float S(float px) => px * Value;

    private static int _lastW, _lastH;
    private static float _lastManual = float.NaN;

    /// <summary>Resolve the scale for this frame; called once per tick (before the ESP/HUD are collected).</summary>
    public static void Tick()
    {
        try
        {
            float manual = Settings.UiScale?.Value ?? 0f;
            float auto = Mathf.Clamp(Mathf.Min(Screen.width / 1920f, Screen.height / 1080f), 0.75f, 3.0f);
            Value = manual > 0f ? Mathf.Clamp(manual, 0.5f, 4f) : auto;

            if (Screen.width != _lastW || Screen.height != _lastH || !Mathf.Approximately(manual, _lastManual))
            {
                _lastW = Screen.width; _lastH = Screen.height; _lastManual = manual;
                Plugin.Heartbeat("UI_SCALE",
                    $"resolved={Value:F2} screen={Screen.width}x{Screen.height} mode={(manual > 0f ? "manual" : "auto")}");
            }
        }
        catch { }
    }
}

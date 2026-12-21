using System;
using System.Globalization;

namespace GRAssist;

/// <summary>Sample the setting once per frame. Snapshot producers also use the effective language.
/// This never changes the game's locale or writes a fallback to the config file.</summary>
internal static class UiLanguage
{
    private static volatile bool _english;
    internal static bool English => _english;
    internal static string Code => English ? "en" : "zh";

    internal static void BeginFrame(string language, bool hasCjk)
    {
        _english = !hasCjk || string.Equals(language?.Trim(), "en", StringComparison.OrdinalIgnoreCase);
    }

    internal static string T(string zh, string en) => English ? en : zh;

    // Use the game's familiar Chinese units or decimal English suffixes in displayed statistics.
    private static readonly string[] Suffix = { "", "K", "M", "B", "T", "Q", "Qi" };
    internal static string Number(long value) => English ? EnglishNumber(value) : DpsMeter.Cn(value);

    internal static string EnglishNumber(long value)
    {
        double n = Math.Abs((double)value);
        int i = 0;
        while (n >= 999.5 && i < Suffix.Length - 1) { n /= 1000; i++; }
        string format = i == 0 || n >= 100 ? "0" : n >= 10 ? "0.#" : "0.##";
        return (value < 0 ? "-" : "") + n.ToString(format, CultureInfo.InvariantCulture) + Suffix[i];
    }
}

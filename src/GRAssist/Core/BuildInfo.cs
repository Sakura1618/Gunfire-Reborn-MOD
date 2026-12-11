namespace GRAssist;

/// <summary>
/// The ONE place the mod version lives. <c>[BepInPlugin]</c>, the <c>LOAD</c> heartbeat line, the panel header and
/// the assembly version (GRAssist.csproj reads <see cref="Version"/> out of this file with a regex) all come from
/// here, so a release bumps exactly one line. <c>tools\build_plugin.ps1</c> refuses to build when the csproj and
/// this file disagree.
/// </summary>
internal static class BuildInfo
{
    public const string Version = "0.48.6";

    /// <summary>The Steam build (appid 1217060) every RVA, offset and dump line reference in this source tree is
    /// verified against. HookGuard compares the running GameAssembly.dll with <see cref="FoldedStubs"/>' fingerprint,
    /// which is generated from this build's script.json.</summary>
    public const int GameBuildId = 27305904;
}

namespace GRAssist;

/// <summary>v0.35.0: what a bullet that meets a collider of an enemy actually hits, by the collider's tag.</summary>
internal enum HitZone : byte
{
    /// <summary>Any other tag (Untagged, Monster_UpperBody, …): normal damage.</summary>
    Body = 0,
    /// <summary>A weak spot the game pays as one (<c>SkillFunction.IsWeakHit</c>).</summary>
    Weak = 1,
    /// <summary>A weak-spot tag the game uses but IsWeakHit does not list - second choice only.</summary>
    WeakAlt = 2,
    /// <summary>A shield: the bullet stops there.</summary>
    Shield = 3,
    /// <summary>An armoured part (Monster_Hardness): never preferred, never a blocker.</summary>
    Hard = 4,
}

/// <summary>
/// v0.35.0 — the tag → <see cref="HitZone"/> table. PURE DATA (no Unity / IL2CPP reference), compiled standalone by
/// <c>tools/test_combat_perf.ps1</c>. Evidence: docs/evidence/absorb-weakspot-shield-evidence.md §3–§4.
/// <list type="bullet">
/// <item>Weak = <c>Mon_Hit_Part.HPDict[2|17|22|23]</c>, the four tags <c>SkillFunction.IsWeakHit</c> (RVA 0x144E2A0)
/// accepts; the game takes <c>hitpart</c> from the hit collider's tag (<c>CTCalHitInfo</c>, RVA 0x14490B0).</item>
/// <item>WeakAlt = <c>Monster_SpecialWeakness</c> (<c>OCBodyPart.GetWeakTrans</c>'s TAT-boss tag) and
/// <c>Monster_SwitchColliderWeakness</c> (a <c>Tag</c> constant) - <c>[OPEN]</c> whether the server pays them.</item>
/// <item>Shield = <c>HitMetalDefine.ShieldTagLst</c> (.cctor RVA 0x902290) + the HPDict energy / challenge shields
/// (24–26) + <c>Barriar</c> (HPDict 21, metal "shield"; <c>[INFERENCE]</c>).</item>
/// <item>Hard = HPDict 13 / 19.</item>
/// </list>
/// Tags are compared ordinally (Unity tags are case-sensitive).
/// </summary>
internal static class HitZoneTags
{
    public static HitZone Of(string tag)
    {
        switch (tag)
        {
            case "Monster_Weakness":
            case "Monster_PartWeakness":
            case "Flaw":
            case "Weakness_Flaw":
                return HitZone.Weak;
            case "Monster_SpecialWeakness":
            case "Monster_SwitchColliderWeakness":
                return HitZone.WeakAlt;
            case "Monster_Shield":
            case "bronze_shield":
            case "stone_shield":
            case "JellyfishShield":
            case "EnergyShieldLeft":
            case "EnergyShieldRight":
            case "S6ChallangePfShield":
            case "Barriar":
                return HitZone.Shield;
            case "Monster_Hardness":
            case "Monster_PartHardness":
                return HitZone.Hard;
            default:
                return HitZone.Body;
        }
    }

    public static bool IsWeak(HitZone z) => z == HitZone.Weak || z == HitZone.WeakAlt;
}

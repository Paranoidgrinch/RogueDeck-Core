using RogueDeck.Core.Combat;

namespace RogueDeck.Core.Tests;

// A FLAT hit skips the dealer's own damage modifiers and keeps the target's (playtest 4, 2026-12-14: "relics deal flat
// damage, without the hero's modifiers, but with the enemy's").
public class FlatDamageTests
{
    private static readonly CombatantId Hero = new("hero_001");
    private static readonly CombatantId Goblin = new("goblin_001");

    private static int DamageTaken(bool flat, bool vulnerable)
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var resolver = new CombatEffectResolver();
        resolver.Resolve(combat, registry, new ApplyStatusEffectRequest(
            TargetCombatantId: Hero, StatusDefinitionId: StandardCombatIds.StrengthStatus, SourceCombatantId: Hero, Stacks: 3));
        if (vulnerable)
            resolver.Resolve(combat, registry, new ApplyStatusEffectRequest(
                TargetCombatantId: Goblin, StatusDefinitionId: StandardCombatIds.VulnerableStatus, SourceCombatantId: Hero,
                DurationTurns: 2));
        var before = combat.GetCombatant(Goblin).Health.Current;
        resolver.Resolve(combat, registry, new DealDamageEffectRequest(Goblin, 6, SourceCombatantId: Hero, Flat: flat));
        return before - combat.GetCombatant(Goblin).Health.Current;
    }

    [Fact]
    public void A_flat_hit_ignores_the_dealers_strength()
    {
        Assert.Equal(9, DamageTaken(flat: false, vulnerable: false));   // 6 + 3 Strength
        Assert.Equal(6, DamageTaken(flat: true, vulnerable: false));    // as printed
    }

    [Fact]
    public void A_flat_hit_still_meets_the_targets_vulnerability()
    {
        Assert.Equal(9, DamageTaken(flat: true, vulnerable: true));     // 6 × 1.5, no Strength
    }
}

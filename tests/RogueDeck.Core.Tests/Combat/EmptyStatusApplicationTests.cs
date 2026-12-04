using RogueDeck.Core.Combat;

namespace RogueDeck.Core.Tests;

// A stacking status applied with nothing (no stacks, no duration, no charges) is no application: "double its
// Paperwork" on an enemy with none must not leave a 0-stack status behind. A status that does not count stacks
// is still applied with 0 and stays a flag.
public class EmptyStatusApplicationTests
{
    private static readonly CombatantId GoblinId = new("goblin_001");
    private static readonly PackageId Pkg = new("empty.test");

    private static StatusDefinition Status(string id, bool usesStacks) =>
        new(new StatusDefinitionId(id), Pkg, $"status.{id}.name", $"status.{id}.desc", usesStacks: usesStacks);

    private static (CombatState Combat, CombatDefinitionRegistry Registry) Fight(params StatusDefinition[] statuses)
    {
        var builder = CombatTestFactory.CreateStandardBuilder();
        foreach (var status in statuses)
            builder.RegisterStatus(status);
        return (CombatTestFactory.CreateCombatWithHeroAndGoblin(), builder.Build());
    }

    private static void Apply(CombatState combat, CombatDefinitionRegistry registry, StatusDefinitionId id, int stacks)
    {
        combat.EnqueueEffect(new ApplyStatusEffectRequest(TargetCombatantId: GoblinId, StatusDefinitionId: id, Stacks: stacks));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
    }

    [Fact]
    public void Zero_stacks_of_a_stacking_status_apply_nothing()
    {
        var counted = Status("counted", usesStacks: true);
        var (combat, registry) = Fight(counted);
        Apply(combat, registry, counted.Id, 0);
        Assert.DoesNotContain(combat.GetCombatant(GoblinId).Statuses, s => s.DefinitionId == counted.Id);

        Apply(combat, registry, counted.Id, 2);
        Assert.Contains(combat.GetCombatant(GoblinId).Statuses, s => s.DefinitionId == counted.Id && s.Stacks == 2);
    }

    [Fact]
    public void A_flag_status_is_still_applied_with_zero_stacks()
    {
        var flag = Status("flag", usesStacks: false);
        var (combat, registry) = Fight(flag);
        Apply(combat, registry, flag.Id, 0);
        Assert.Contains(combat.GetCombatant(GoblinId).Statuses, s => s.DefinitionId == flag.Id);
    }
}

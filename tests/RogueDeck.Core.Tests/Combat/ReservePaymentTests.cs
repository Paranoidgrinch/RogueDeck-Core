using RogueDeck.Core.Combat;

namespace RogueDeck.Core.Tests;

// A RESERVE (a status tagged StandardCombatIds.ReserveTag) pays only what the pool cannot, and the part it paid is
// written to ReservePaidCounter on the payer before the card's program runs.
public class ReservePaymentTests
{
    private static readonly CombatantId HeroId = new("hero_001");
    private static readonly CombatantId GoblinId = new("goblin_001");
    private static readonly CardDefinitionId CardId = new("reserve.costly");
    private static readonly StatusDefinitionId HeldId = new("reserve.held");

    // A 2-cost card that deals damage equal to what the reserve just paid for it.
    private static CombatDefinitionRegistry Registry()
    {
        var builder = CombatTestFactory.CreateStandardBuilder();
        builder.RegisterCard(new CardDefinitionBuilder(CardId, new PackageId("test"), "c.n", "c.d")
        {
            Costs = { new ResourceCost(StandardCombatIds.EnergyResource, 2) },
            Program = new EffectProgram<CardPlayContext>(new DealDamageNode<CardPlayContext>(
                CombatantTargetSelectors.EventTarget,
                new CombatantCounterExpression<CardPlayContext>(
                    CombatantTargetSelectors.Source, StandardCombatIds.ReservePaidCounter))),
        });
        return builder.Build();
    }

    private static CombatState Setup(int energy, int held)
    {
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var hero = combat.GetCombatant(HeroId);
        hero.AddResource(StandardCombatIds.EnergyResource, new ValuePoolState(current: energy, max: 3));
        if (held > 0)
            hero.AddStatus(new StatusInstance(
                combat.CreateNextStatusInstanceId(), HeldId, HeroId, stacks: held,
                initialTags: [StandardCombatIds.ReserveTag(StandardCombatIds.EnergyResource)]));
        for (var i = 0; i < 3; i++)
            combat.GetCardZones(HeroId).AddCard(
                new CardInstance(combat.CreateNextCardInstanceId(), CardId, HeroId, CardZone.Hand));
        return combat;
    }

    private static bool Play(CombatState combat, CombatDefinitionRegistry registry)
    {
        var card = combat.GetCardZones(HeroId).Hand.First();
        var slot = new PlayCardOutcomeSlot();
        combat.EnqueueEffect(new PlayCardEffectRequest(HeroId, card.Id, GoblinId, slot));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        return slot.Value!.WasPlayed;
    }

    private static int Held(CombatState combat) =>
        combat.GetCombatant(HeroId).Statuses.Where(s => s.DefinitionId == HeldId).Sum(s => s.Stacks);

    [Fact]
    public void The_pool_pays_first_and_the_reserve_only_the_rest()
    {
        var registry = Registry();
        var combat = Setup(energy: 3, held: 3);
        var goblinHp = combat.GetCombatant(GoblinId).Health.Current;

        Assert.True(Play(combat, registry));                       // 2 of the pool's 3: the reserve untouched
        Assert.Equal(3, Held(combat));
        Assert.Equal(0, combat.GetCombatant(HeroId).GetCounter(StandardCombatIds.ReservePaidCounter));
        Assert.Equal(goblinHp, combat.GetCombatant(GoblinId).Health.Current);

        Assert.True(Play(combat, registry));                       // 1 from the pool, 1 from the reserve
        Assert.Equal(2, Held(combat));
        Assert.Equal(1, combat.GetCombatant(HeroId).GetCounter(StandardCombatIds.ReservePaidCounter));
        Assert.Equal(goblinHp - 1, combat.GetCombatant(GoblinId).Health.Current);   // read before the card ran
    }

    [Fact]
    public void A_payer_whose_reserve_never_paid_carries_no_counter()
    {
        var registry = Registry();
        var combat = Setup(energy: 3, held: 0);
        Assert.True(Play(combat, registry));
        Assert.DoesNotContain(StandardCombatIds.ReservePaidCounter, combat.GetCombatant(HeroId).Counters.Keys);
    }
}

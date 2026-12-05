using RogueDeck.Core.Combat;

namespace RogueDeck.Core.Tests.Combat;

// Segmented health (Wê's bats): one HP pool read as N equal segments by a status tagged health_segments. A blow takes
// at most one segment after Block; a price paid in HP is not a blow; the draw follows the living segments.
public sealed class HealthSegmentsTests
{
    private static readonly CombatantId HeroId = new("hero_001");
    private static readonly CombatantId GoblinId = new("goblin_001");
    private static readonly StatusDefinitionId Bats = new("test.bats");
    private static readonly StatusDefinitionId Wing = new("test.on_the_wing");
    private static readonly StatusDefinitionId WideBats = new("test.wide_bats");

    // ── the arithmetic ──────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(70, 70, 5, 5, 14)]
    [InlineData(56, 70, 5, 4, 14)]
    [InlineData(57, 70, 5, 5, 1)]
    [InlineData(1, 70, 5, 1, 1)]
    [InlineData(0, 70, 5, 0, 0)]
    [InlineData(75, 75, 5, 5, 15)]
    [InlineData(31, 73, 5, 3, 2)]   // bounds 0, 14, 29, 43, 58, 73: 31 is two into the third segment
    public void Segments_tile_the_pool(int health, int max, int count, int living, int front)
    {
        Assert.Equal(living, HealthSegments.Living(health, max, count));
        if (living > 0)
            Assert.Equal(front, HealthSegments.FrontHealth(health, max, count));
    }

    [Fact]
    public void Bounds_cover_the_maximum_exactly()
    {
        Assert.Equal(0, HealthSegments.Bound(0, 73, 5));
        Assert.Equal(73, HealthSegments.Bound(5, 73, 5));
        Assert.Equal(28, HealthSegments.Limit(70, 70, 5, segmentsPerHit: 2));
        Assert.Equal(14, HealthSegments.Limit(70, 70, 5));
        Assert.Equal(1, HealthSegments.Limit(57, 70, 5));
    }

    // ── the limit ───────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_blow_takes_at_most_one_segment()
    {
        var (combat, registry) = Swarm(health: 70);

        Hit(combat, registry, 45);
        Assert.Equal(56, Hero(combat).Health.Current);

        // A small blow leaves the front segment hurt; the next big one only takes what is left in it.
        Hit(combat, registry, 3);
        Hit(combat, registry, 45);
        Assert.Equal(42, Hero(combat).Health.Current);
    }

    [Fact]
    public void Block_is_spent_first_then_the_limit()
    {
        var (combat, registry) = Swarm(health: 70);
        GainBlock(combat, registry, 14);

        // 14 of 45 blocked; the other 31 still take a whole segment.
        Hit(combat, registry, 45);
        Assert.Equal(56, Hero(combat).Health.Current);
        Assert.Equal(0, Hero(combat).DefensivePools[StandardCombatIds.BlockDefensivePool].Current);

        // Block that covers the whole blow keeps every segment.
        GainBlock(combat, registry, 45);
        Hit(combat, registry, 45);
        Assert.Equal(56, Hero(combat).Health.Current);
    }

    [Fact]
    public void A_tick_meets_the_limit_too()
    {
        var (combat, registry) = Swarm(health: 70);
        combat.EnqueueEffect(new DealDamageEffectRequest(HeroId, 40, HeroId,
            Kind: DamageKind.DamageOverTime, IgnoresBlock: true));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Assert.Equal(56, Hero(combat).Health.Current);
    }

    [Fact]
    public void A_price_paid_in_hp_is_not_a_blow()
    {
        var (combat, registry) = Swarm(health: 70);
        combat.EnqueueEffect(new DealDamageEffectRequest(HeroId, 30, HeroId, Kind: DamageKind.Cost, IgnoresBlock: true));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Assert.Equal(40, Hero(combat).Health.Current);
    }

    [Fact]
    public void A_ceiling_of_zero_holds_every_blow_but_not_a_price()
    {
        var (combat, registry) = Swarm(health: 70);
        Apply(combat, registry, Wing, 1);

        Hit(combat, registry, 45);
        Assert.Equal(70, Hero(combat).Health.Current);

        combat.EnqueueEffect(new DealDamageEffectRequest(HeroId, 5, HeroId, Kind: DamageKind.Cost, IgnoresBlock: true));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Assert.Equal(65, Hero(combat).Health.Current);
    }

    [Fact]
    public void A_wider_limit_takes_two_segments()
    {
        var (combat, registry) = Swarm(health: 70, batsStatus: WideBats);
        Hit(combat, registry, 45);
        Assert.Equal(42, Hero(combat).Health.Current);
    }

    [Fact]
    public void Without_segments_nothing_changes()
    {
        var registry = Registry();
        var combat = Combat(70);
        Hit(combat, registry, 45);
        Assert.Equal(25, Hero(combat).Health.Current);
    }

    [Fact]
    public void A_price_paid_in_hp_is_neither_damage_dealt_nor_a_hit()
    {
        var (combat, registry) = Swarm(health: 70);
        combat.EnqueueEffect(new DealDamageEffectRequest(HeroId, 5, HeroId, Kind: DamageKind.Cost, IgnoresBlock: true));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Assert.Equal(0, combat.GetCardPlayTurnStats(HeroId).DamageDealtThisTurn);
        Assert.Equal(0, combat.GetCardPlayTurnStats(HeroId).HitsThisTurn);
    }

    // ── the draw ────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Dead_segments_can_count_for_the_draw()
    {
        var (combat, registry) = Swarm(health: 30);
        Assert.Equal(2, new SegmentMissingMagnitude().Evaluate(combat, Hero(combat)));
    }

    [Theory]
    [InlineData(70, 5)]
    [InlineData(57, 5)]
    [InlineData(56, 4)]
    [InlineData(30, 3)]
    [InlineData(10, 2)]  // one living segment, but never fewer than two cards
    public void The_draw_is_one_card_per_living_segment(int health, int drawn)
    {
        var (combat, registry) = Swarm(health);
        Assert.Equal(drawn, DeclarativePassiveModifierEngine.Apply(
            combat, registry, Hero(combat), PassiveModifierPipeline.TurnStartDraw, damageKind: null, 5));
    }

    // ── the events ──────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Losing_and_regaining_segments_is_announced()
    {
        var (combat, registry) = Swarm(health: 70);
        var moments = new List<SegmentMomentCombatEvent>();
        registry = WithListener(registry, moments);

        Hit(combat, registry, 45);
        Assert.Single(moments);
        Assert.Equal(SegmentMoment.Lost, moments[0].Moment);
        Assert.Equal(1, moments[0].Amount);
        Assert.Equal(4, moments[0].LivingAfter);

        // A heal that refills the front segment brings nothing back; one that crosses the bound does.
        combat.EnqueueEffect(new HealEffectRequest(HeroId, 20));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Assert.Equal(2, moments.Count);
        Assert.Equal(SegmentMoment.Restored, moments[1].Moment);
        Assert.Equal(1, moments[1].Amount);
    }

    [Fact]
    public void A_price_that_crosses_two_bounds_loses_two_segments()
    {
        var (combat, registry) = Swarm(health: 70);
        var moments = new List<SegmentMomentCombatEvent>();
        registry = WithListener(registry, moments);

        combat.EnqueueEffect(new DealDamageEffectRequest(HeroId, 30, HeroId, Kind: DamageKind.Cost, IgnoresBlock: true));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Assert.Single(moments);
        Assert.Equal(2, moments[0].Amount);
    }

    [Fact]
    public void Raising_the_maximum_first_keeps_every_segment()
    {
        var (combat, registry) = Swarm(health: 70);
        var moments = new List<SegmentMomentCombatEvent>();
        registry = WithListener(registry, moments);

        // A bat gained: the maximum grows by one bat, it is filled, then the count rises — nothing died or came back.
        combat.EnqueueEffect(new ModifyMaxHealthEffectRequest(HeroId, 14));
        combat.EnqueueEffect(new HealEffectRequest(HeroId, 14));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Apply(combat, registry, Bats, 1);
        Assert.Empty(moments);
        Assert.Equal(6, HealthSegments.Living(Hero(combat).Health.Current, Hero(combat).Health.Max,
            HealthSegments.Count(registry, Hero(combat))));
    }

    // Hive of Night at partial health: 64 of 70 (five bats, the front one at 8). The maximum and the current HP rise
    // together by one bat, then the count rises — the front bat is where it was and nothing died or came back.
    [Fact]
    public void A_bat_gained_while_hurt_arrives_full_without_a_moment()
    {
        var (combat, registry) = Swarm(health: 64);
        var moments = new List<SegmentMomentCombatEvent>();
        registry = WithListener(registry, moments);

        combat.EnqueueEffect(new ModifyMaxHealthEffectRequest(HeroId, 14, RaiseCurrent: true));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
        Apply(combat, registry, Bats, 1);

        Assert.Empty(moments);
        Assert.Equal(78, Hero(combat).Health.Current);
        Assert.Equal(84, Hero(combat).Health.Max);
        Assert.Equal(6, HealthSegments.Living(78, 84, HealthSegments.Count(registry, Hero(combat))));
        Assert.Equal(8, HealthSegments.FrontHealth(78, 84, 6));
    }

    // A plain raise of the maximum while hurt makes every bat a little larger; the split moves, but no bat died.
    [Fact]
    public void A_plain_raise_of_the_maximum_is_no_bat_lost()
    {
        var (combat, registry) = Swarm(health: 57);
        var moments = new List<SegmentMomentCombatEvent>();
        registry = WithListener(registry, moments);

        combat.EnqueueEffect(new ModifyMaxHealthEffectRequest(HeroId, 5));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Empty(moments);
        Assert.Equal(57, Hero(combat).Health.Current);
    }

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────────────────

    private static (CombatState, CombatDefinitionRegistry) Swarm(int health, StatusDefinitionId? batsStatus = null)
    {
        var registry = Registry();
        var combat = Combat(health);
        Apply(combat, registry, batsStatus ?? Bats, 5);
        return (combat, registry);
    }

    private static CombatDefinitionRegistry Registry(Action<CombatDefinitionRegistryBuilder>? extra = null)
    {
        var builder = CombatTestFactory.CreateStandardBuilder();
        builder.RegisterStatus(BatsDefinition(Bats, 1));
        builder.RegisterStatus(BatsDefinition(WideBats, 2));
        builder.RegisterStatus(new StatusDefinition(
            Wing, new PackageId("test"), "status.wing.name", "status.wing.desc",
            passiveModifiers:
            [
                new PassiveModifierSpec(PassiveModifierPipeline.HealthLoss, PassiveModifierOperation.ClampMax, 0,
                    RestrictDamageKind: null),
            ]));
        extra?.Invoke(builder);
        return builder.Build();
    }

    private static StatusDefinition BatsDefinition(StatusDefinitionId id, int segmentsPerHit)
    {
        var status = new StatusDefinition(
            id, new PackageId("test"), "status.bats.name", "status.bats.desc",
            usesStacks: true, stackingBehavior: StatusStackingBehavior.MergeWithExistingInstance,
            passiveModifiers:
            [
                new PassiveModifierSpec(PassiveModifierPipeline.HealthLoss, PassiveModifierOperation.ClampMax, segmentsPerHit,
                    RestrictDamageKind: null, MagnitudeExpression: new SegmentLimitMagnitude(segmentsPerHit)),
                new PassiveModifierSpec(PassiveModifierPipeline.TurnStartDraw, PassiveModifierOperation.AddFlat, 5,
                    Priority: 0, MagnitudeExpression: new SegmentDrawMagnitude(5)),
                new PassiveModifierSpec(PassiveModifierPipeline.TurnStartDraw, PassiveModifierOperation.ClampMin, 2,
                    Priority: 1),
            ]);
        status.Tags.Add(StandardCombatIds.HealthSegmentsTag);
        return status;
    }

    private static CombatDefinitionRegistry WithListener(CombatDefinitionRegistry _, List<SegmentMomentCombatEvent> heard) =>
        Registry(builder => builder.RegisterCombatEventHandler(new Listener(heard)));

    private sealed class Listener(List<SegmentMomentCombatEvent> heard) : CombatEventHandler<SegmentMomentCombatEvent>
    {
        protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, SegmentMomentCombatEvent e) =>
            heard.Add(e);
    }

    private static CombatState Combat(int health)
    {
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var hero = combat.GetCombatant(HeroId);
        hero.Health.SetMax(70);
        hero.Health.SetCurrent(health);
        return combat;
    }

    private static CombatantState Hero(CombatState combat) => combat.GetCombatant(HeroId);

    private static void Apply(CombatState combat, CombatDefinitionRegistry registry, StatusDefinitionId status, int stacks)
    {
        combat.EnqueueEffect(new ApplyStatusEffectRequest(HeroId, status, Stacks: stacks));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
    }

    private static void Hit(CombatState combat, CombatDefinitionRegistry registry, int amount)
    {
        combat.EnqueueEffect(new DealDamageEffectRequest(HeroId, amount, SourceCombatantId: GoblinId));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
    }

    private static void GainBlock(CombatState combat, CombatDefinitionRegistry registry, int amount)
    {
        combat.EnqueueEffect(new GainBlockEffectRequest(HeroId, amount));
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);
    }
}

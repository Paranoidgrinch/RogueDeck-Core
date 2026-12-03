using RogueDeck.Core.Combat;

namespace RogueDeck.Core.Tests;

// In-combat card targeting (Tier-2 card domain), slice 1: CardInZoneExpression selects a card by position from a
// zone of the acting combatant, so a card operation can point at a card living in hand/draw/discard — not only a
// contextually-known card. Proven by feeding it into the existing MoveCardToZone operation to realise real card
// mechanics ("exhaust the first card in your hand", "put the top of your draw on top of hand").
public class CardInZoneExpressionTests
{
    private static readonly CombatantId HeroId = new("hero_001");
    private static readonly CombatantId GoblinId = new("goblin_001");

    private sealed record Ctx;

    private static EffectExecutionContext<Ctx> MakeContext(CombatState combat) =>
        new(new Ctx(),
            new TriggeredEffectActionBuildContext(
                new CombatantTargetSelectionContext(
                    Combat: combat,
                    Source: combat.GetCombatant(HeroId),
                    EventTargetId: GoblinId),
                new TriggeredEffectActionSource(SourceCombatantId: HeroId)));

    private static CardInstanceId AddCard(CombatState combat, string id, CardZone zone, string definition = "test.card")
    {
        var instanceId = new CardInstanceId(id);
        combat.GetCardZones(HeroId).AddCard(
            new CardInstance(instanceId, new CardDefinitionId(definition), HeroId, zone));
        return instanceId;
    }

    [Fact]
    public void Exhausts_the_first_card_in_the_source_combatants_hand()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var first = AddCard(combat, "h1", CardZone.Hand);
        var second = AddCard(combat, "h2", CardZone.Hand);

        var moveKey = new EffectResultKey<MoveCardToZoneOutcome>("move");
        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new CardInZoneExpression<Ctx>(CardZone.Hand, index: 0),
            CardZone.ExhaustPile,
            resultKey: moveKey));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        var zones = combat.GetCardZones(HeroId);
        Assert.Equal(new[] { second }, zones.Hand.Select(c => c.Id));     // the first hand card left
        Assert.Equal(new[] { first }, zones.ExhaustPile.Select(c => c.Id)); // it landed in exhaust
    }

    [Fact]
    public void Selects_a_card_by_index_within_the_zone()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "d1", CardZone.DrawPile);
        var top2 = AddCard(combat, "d2", CardZone.DrawPile); // index 1
        AddCard(combat, "d3", CardZone.DrawPile);

        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new CardInZoneExpression<Ctx>(CardZone.DrawPile, index: 1),
            CardZone.Hand));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Equal(new[] { top2 }, combat.GetCardZones(HeroId).Hand.Select(c => c.Id));
        Assert.Equal(2, combat.GetCardZones(HeroId).DrawPile.Count);
    }

    // A deterministic test chooser that always picks the candidate with the given instance id.
    private sealed class PicksCard : ICombatCardChooser
    {
        private readonly string _id;
        public PicksCard(string id) => _id = id;
        public IReadOnlyList<CardInstanceId> ChooseCards(
            IReadOnlyList<CardInstance> candidates, int count, string purpose) =>
            candidates.Where(c => c.Id.value == _id).Take(count).Select(c => c.Id).ToArray();
    }

    [Fact]
    public void A_chosen_card_lets_the_player_pick_which_card_in_hand()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "h1", CardZone.Hand);
        var picked = AddCard(combat, "h2", CardZone.Hand);
        AddCard(combat, "h3", CardZone.Hand);
        combat.SetCardChooser(new PicksCard("h2"));

        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new ChosenCardInZoneExpression<Ctx>(CardZone.Hand, "upgrade a card"),
            CardZone.ExhaustPile));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Equal(new[] { picked }, combat.GetCardZones(HeroId).ExhaustPile.Select(c => c.Id)); // the player's pick
        Assert.Equal(2, combat.GetCardZones(HeroId).Hand.Count);
    }

    // The card being played is still in its owner's hand while its own program runs, so "discard a card"
    // offers the card doing the asking. For anything that then reads what was chosen — pays with it, copies
    // it — that is a trap and not a decision, so a choice may say what it will not offer.
    [Fact]
    public void A_chosen_card_can_refuse_to_offer_a_kind_of_card()
    {
        var builder = CombatTestFactory.CreateStandardBuilder();
        builder.RegisterCard(new CardDefinitionBuilder(
            new CardDefinitionId("the_asking_card"), new PackageId("test"), "asking.n", "asking.d")
        {
            Tags = { new TagId("asking") },
        });
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        combat.DefinitionRegistry = builder.Build();
        AddCard(combat, "asking", CardZone.Hand, "the_asking_card");
        var other = AddCard(combat, "h2", CardZone.Hand);
        combat.SetCardChooser(new PicksFirst());

        var chosen = new ChosenCardInZoneExpression<Ctx>(
            CardZone.Hand, "offer a card", excludeTag: new TagId("asking"));

        Assert.Equal(other, chosen.Evaluate(MakeContext(combat), combat));
    }

    // Dispatch (bnb, 2026-12-03): "return a Deed from your discard pile" offered every kind of card that was not
    // a Working, Junk and an unplayed Rite included. A choice may also say the one kind it offers.
    [Fact]
    public void A_chosen_card_can_offer_only_one_kind_of_card()
    {
        var builder = CombatTestFactory.CreateStandardBuilder();
        builder.RegisterCard(new CardDefinitionBuilder(
            new CardDefinitionId("a_deed"), new PackageId("test"), "deed.n", "deed.d")
        {
            Tags = { new TagId("deed") },
        });
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        combat.DefinitionRegistry = builder.Build();
        AddCard(combat, "junk", CardZone.DiscardPile);
        var deed = AddCard(combat, "deed", CardZone.DiscardPile, "a_deed");
        combat.SetCardChooser(new PicksFirst());

        var chosen = new ChosenCardInZoneExpression<Ctx>(
            CardZone.DiscardPile, "return a Deed", requireTag: new TagId("deed"));

        Assert.Equal(deed, chosen.Evaluate(MakeContext(combat), combat));
        combat.GetCardZones(HeroId).MoveCardToZone(deed, CardZone.Hand);
        Assert.Null(chosen.Evaluate(MakeContext(combat), combat));
    }

    // Borrowed Candle (bnb, 2026-11-02): "put a card from your hand on top of your draw pile" offered the Candle
    // itself, and the Candle put back was never exhausted.
    [Fact]
    public void A_chosen_card_never_offers_the_card_being_played()
    {
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var playing = AddCard(combat, "candle", CardZone.Hand);
        var other = AddCard(combat, "h2", CardZone.Hand);
        combat.SetCardChooser(new PicksFirst());
        var context = new EffectExecutionContext<CardPlayContext>(
            new CardPlayContext(null!, playing),
            new TriggeredEffectActionBuildContext(
                new CombatantTargetSelectionContext(Combat: combat, Source: combat.GetCombatant(HeroId), EventTargetId: GoblinId),
                new TriggeredEffectActionSource(SourceCombatantId: HeroId)));

        Assert.Equal(other, new ChosenCardInZoneExpression<CardPlayContext>(CardZone.Hand, "put a card back").Evaluate(context, combat));
    }

    private sealed class PicksFirst : ICombatCardChooser
    {
        public IReadOnlyList<CardInstanceId> ChooseCards(
            IReadOnlyList<CardInstance> candidates, int count, string purpose) =>
            candidates.Take(count).Select(c => c.Id).ToArray();
    }

    [Fact]
    public void A_chosen_card_falls_back_to_the_first_candidate_with_no_chooser()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var first = AddCard(combat, "h1", CardZone.Hand);
        AddCard(combat, "h2", CardZone.Hand);
        // no chooser set → headless default

        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new ChosenCardInZoneExpression<Ctx>(CardZone.Hand),
            CardZone.ExhaustPile));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Equal(new[] { first }, combat.GetCardZones(HeroId).ExhaustPile.Select(c => c.Id));
    }

    [Fact]
    public void A_random_card_pick_is_deterministic_by_seed()
    {
        static CardInstanceId? Exhausted()
        {
            var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin(); // fixed seed inside the factory
            for (var i = 0; i < 5; i++)
                combat.GetCardZones(HeroId).AddCard(
                    new CardInstance(new CardInstanceId($"h{i}"), new CardDefinitionId("test.card"), HeroId, CardZone.Hand));

            var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
                CombatantTargetSelectors.Source,
                new RandomCardInZoneExpression<Ctx>(CardZone.Hand),
                CardZone.ExhaustPile));
            EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
            new CombatQueueProcessor().ResolvePendingQueues(combat, CombatTestFactory.CreateStandardRegistry());
            return combat.GetCardZones(HeroId).ExhaustPile.SingleOrDefault()?.Id;
        }

        Assert.NotNull(Exhausted());
        Assert.Equal(Exhausted(), Exhausted());   // same seed ⇒ same pick, reproducibly
    }

    [Fact]
    public void Transforms_a_chosen_card_into_a_different_definition()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var target = AddCard(combat, "h1", CardZone.Hand); // definition "test.card"

        var upgraded = new CardDefinitionId("test.card.plus");
        var key = new EffectResultKey<TransformCardOutcome>("xf");
        var program = new EffectProgram<Ctx>(new TransformCardNode<Ctx>(
            CombatantTargetSelectors.Source,
            new ChosenCardInZoneExpression<Ctx>(CardZone.Hand),
            upgraded,
            resultKey: key));

        var ctx = MakeContext(combat);
        EffectProgramExecutor.Execute(program, ctx, combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        // The instance keeps its id + zone but now plays as the upgraded definition.
        Assert.Equal(upgraded, combat.GetCardZones(HeroId).GetCard(target).DefinitionId);
        Assert.True(ctx.TryGet(key, out var outcome));
        Assert.True(outcome!.WasTransformed);
        Assert.Equal(new CardDefinitionId("test.card"), outcome.PreviousDefinition);
        Assert.Equal(upgraded, outcome.CurrentDefinition);
    }

    [Fact]
    public void Transforming_to_the_same_definition_is_a_no_op()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "h1", CardZone.Hand);

        var key = new EffectResultKey<TransformCardOutcome>("xf");
        var program = new EffectProgram<Ctx>(new TransformCardNode<Ctx>(
            CombatantTargetSelectors.Source,
            new CardInZoneExpression<Ctx>(CardZone.Hand, 0),
            new CardDefinitionId("test.card"), // same as current
            resultKey: key));

        var ctx = MakeContext(combat);
        EffectProgramExecutor.Execute(program, ctx, combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.True(ctx.TryGet(key, out var outcome));
        Assert.False(outcome!.WasTransformed);
    }

    [Fact]
    public void An_out_of_range_index_selects_no_card_and_moves_nothing()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "h1", CardZone.Hand);

        var moveKey = new EffectResultKey<MoveCardToZoneOutcome>("move");
        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new CardInZoneExpression<Ctx>(CardZone.Hand, index: 5), // past the end
            CardZone.ExhaustPile,
            resultKey: moveKey));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Single(combat.GetCardZones(HeroId).Hand);          // nothing moved
        Assert.Empty(combat.GetCardZones(HeroId).ExhaustPile);
    }

    // Deck ordering: a move can place the card on TOP of the destination zone (a tutor), so it is drawn first;
    // the default appends it to the BOTTOM. Proven end-to-end through the node → executor → request → zones path.
    [Fact]
    public void Moving_a_card_onto_the_top_of_the_draw_pile_makes_it_drawn_first()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "d1", CardZone.DrawPile);
        AddCard(combat, "d2", CardZone.DrawPile);
        var tutored = AddCard(combat, "h1", CardZone.Hand);

        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new ChosenCardInZoneExpression<Ctx>(CardZone.Hand), // no chooser ⇒ first hand card (h1)
            CardZone.DrawPile,
            placement: ZonePlacement.Top));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Equal(tutored, combat.GetCardZones(HeroId).DrawPile[0].Id); // placed on top, ahead of d1/d2
    }

    [Fact]
    public void The_default_placement_appends_to_the_bottom_of_the_zone()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "d1", CardZone.DrawPile);
        var appended = AddCard(combat, "h1", CardZone.Hand);

        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new ChosenCardInZoneExpression<Ctx>(CardZone.Hand),
            CardZone.DrawPile)); // default Bottom

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        var draw = combat.GetCardZones(HeroId).DrawPile;
        Assert.Equal(appended, draw[^1].Id); // appended after d1
    }

    // "Look at the top cards of your draw pile, put any on the bottom": a draw-pile card sent to the draw pile's
    // Bottom changes place, not zone — repositioned, answered as not moved, and no CardMovedToZone raised (the
    // same as a Top reposition), so a rule that hears cards moving between zones does not hear a reshuffle.
    [Theory]
    [InlineData(ZonePlacement.Bottom, 0, new[] { "d2", "d3", "d1" })]
    [InlineData(ZonePlacement.Top, 2, new[] { "d3", "d1", "d2" })]
    public void A_placement_within_the_same_zone_repositions_the_card_without_a_move_event(
        ZonePlacement placement, int index, string[] expected)
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "d1", CardZone.DrawPile);
        AddCard(combat, "d2", CardZone.DrawPile);
        AddCard(combat, "d3", CardZone.DrawPile);

        var moveKey = new EffectResultKey<MoveCardToZoneOutcome>("move");
        var program = new EffectProgram<Ctx>(new MoveCardToZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            new CardInZoneExpression<Ctx>(CardZone.DrawPile, index),
            CardZone.DrawPile,
            resultKey: moveKey,
            placement: placement));

        var context = MakeContext(combat);
        EffectProgramExecutor.Execute(program, context, combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Equal(expected, combat.GetCardZones(HeroId).DrawPile.Select(c => c.Id.value));
        Assert.True(context.TryGet(moveKey, out var outcome));
        Assert.False(outcome!.WasMoved);
        Assert.DoesNotContain(combat.CombatLog, e => e.Type == StandardCombatLogTypes.CardMovedToZone);
    }

    // Multi-card selection: ForEachCardInZone runs its body once per card in a zone. With a definition filter it
    // touches only matching cards (Armaments+ "upgrade every Strike in hand"), leaving the rest alone; the body
    // targets the current card via IteratedCardExpression.
    [Fact]
    public void ForEachCardInZone_upgrades_every_matching_card_and_leaves_others_untouched()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var s1 = AddCard(combat, "s1", CardZone.Hand, "strike");
        var defend = AddCard(combat, "d1", CardZone.Hand, "defend");
        var s2 = AddCard(combat, "s2", CardZone.Hand, "strike");

        var program = new EffectProgram<Ctx>(new ForEachCardInZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            CardZone.Hand,
            new TransformCardNode<Ctx>(
                CombatantTargetSelectors.Source,
                new IteratedCardExpression<Ctx>(),
                new CardDefinitionId("strike.plus")),
            definitionFilter: new CardDefinitionId("strike")));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        var zones = combat.GetCardZones(HeroId);
        Assert.Equal(new CardDefinitionId("strike.plus"), zones.GetCard(s1).DefinitionId); // every Strike upgraded
        Assert.Equal(new CardDefinitionId("strike.plus"), zones.GetCard(s2).DefinitionId);
        Assert.Equal(new CardDefinitionId("defend"), zones.GetCard(defend).DefinitionId);  // the non-Strike left alone
    }

    // A MARK is what a card was done to — Misfiled, Referenced, Redacted — and it lives on the copy rather
    // than on the kind. Marking one was already possible; finding the marked ones is what a rule that answers a
    // mark needs, and a definition tag cannot stand in: two copies of one card can differ.
    [Fact]
    public void ForEachCardInZone_finds_the_marked_copies_and_not_their_unmarked_twins()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        var misfiled = AddCard(combat, "m1", CardZone.Hand, "strike");
        var clean = AddCard(combat, "c1", CardZone.Hand, "strike");
        combat.GetCardZones(HeroId).GetCard(misfiled).AddMark(new TagId("misfiled"));

        var program = new EffectProgram<Ctx>(new ForEachCardInZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            CardZone.Hand,
            new MoveCardToZoneNode<Ctx>(
                CombatantTargetSelectors.Source,
                new IteratedCardExpression<Ctx>(),
                CardZone.DiscardPile),
            markFilter: new TagId("misfiled")));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Equal([clean], combat.GetCardZones(HeroId).Hand.Select(c => c.Id));
        Assert.Equal([misfiled], combat.GetCardZones(HeroId).DiscardPile.Select(c => c.Id));
    }

    // "Two consecutive cards of the same Base Cost", "another card with the same Base Cost and type" — content
    // compares cards by what they COST as printed, so it needs the number off the definition. A discount this
    // fight put on one copy must not change the answer: the cost class is a fact about the card, not about the
    // bargain the player happens to have on it.
    [Fact]
    public void A_cards_base_cost_is_what_is_printed_on_it()
    {
        var builder = CombatTestFactory.CreateStandardBuilder();
        builder.RegisterCard(new CardDefinitionBuilder(
            new CardDefinitionId("costly"), new PackageId("test"), "costly.n", "costly.d")
        {
            Costs = { new ResourceCost(StandardCombatIds.EnergyResource, 2) },
        });
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        combat.DefinitionRegistry = builder.Build();
        var card = AddCard(combat, "c1", CardZone.Hand, "costly");
        combat.GetCardZones(HeroId).GetCard(card)
            .SetMarkCounter(StandardCombatIds.CardCostDeltaCounter, -1); // a discount on this copy

        var printed = new CardInstanceBaseCostExpression<Ctx>(
            new ExplicitCardInstanceExpression<Ctx>(card), StandardCombatIds.EnergyResource);

        Assert.Equal(2, printed.Evaluate(MakeContext(combat), combat)); // what is printed, discount or not
    }

    [Fact]
    public void A_card_that_is_nowhere_costs_nothing()
    {
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();

        var printed = new CardInstanceBaseCostExpression<Ctx>(
            new ExplicitCardInstanceExpression<Ctx>(new CardInstanceId("ghost")),
            StandardCombatIds.EnergyResource);

        Assert.Equal(0, printed.Evaluate(MakeContext(combat), combat));
    }

    // With no filter the body runs for every card in the zone — "exhaust your whole hand".
    [Fact]
    public void ForEachCardInZone_applies_the_body_to_all_cards_when_unfiltered()
    {
        var registry = CombatTestFactory.CreateStandardRegistry();
        var combat = CombatTestFactory.CreateCombatWithHeroAndGoblin();
        AddCard(combat, "h1", CardZone.Hand);
        AddCard(combat, "h2", CardZone.Hand);
        AddCard(combat, "h3", CardZone.Hand);

        var program = new EffectProgram<Ctx>(new ForEachCardInZoneNode<Ctx>(
            CombatantTargetSelectors.Source,
            CardZone.Hand,
            new MoveCardToZoneNode<Ctx>(
                CombatantTargetSelectors.Source,
                new IteratedCardExpression<Ctx>(),
                CardZone.ExhaustPile)));

        EffectProgramExecutor.Execute(program, MakeContext(combat), combat);
        new CombatQueueProcessor().ResolvePendingQueues(combat, registry);

        Assert.Empty(combat.GetCardZones(HeroId).Hand);
        Assert.Equal(3, combat.GetCardZones(HeroId).ExhaustPile.Count);
    }
}

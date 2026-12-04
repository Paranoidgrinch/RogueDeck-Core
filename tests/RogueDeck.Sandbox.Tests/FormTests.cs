using System.Text.Json;
using RogueDeck.Core.Combat;
using RogueDeck.Run;
using RogueDeck.Sandbox.Composition;
using RogueDeck.Scenario.Authoring;

namespace RogueDeck.Sandbox.Tests;

// THE DESK (bnb-content bureaucrat_master.md §2): forms wait in their own pile, two come to the desk on turn one and
// one more every turn after; cards stamp today's boxes in order (a Queued one when it resolves, an effect's exhaust an
// exhaust box, an opponent's status a status box); the last stamp Approves the form once the card behind it has
// finished — what listens first, then the form's own reward — and an unfinished form goes back into the pile.
// Driven through the real host path.
public class FormTests
{
    private static readonly StatusDefinitionId Keeper = new("keeper");
    private static readonly TagId Deed = new("deed");
    private static readonly TagId Working = new("working");

    private static FormRules Rules => new()
    {
        Keeper = Keeper,
        Bends =
        [
            new FormBend(new StatusDefinitionId("stamp_any"), FormBendKind.FirstCardStampsAny),
            new FormBend(new StatusDefinitionId("carry"), FormBendKind.CarryFirstStamp),
            new FormBend(new StatusDefinitionId("fewer"), FormBendKind.FewerBoxes),
            new FormBend(new StatusDefinitionId("keep"), FormBendKind.KeepStamps),
            new FormBend(new StatusDefinitionId("hide"), FormBendKind.HideTomorrow),
        ],
    };

    private static CardData Card(string id, int cost, TagId? tag, params CombatNodeModel[] program) => new()
    {
        Id = id,
        NameKey = id,
        Costs = cost == 0 ? [] : [new ResourceCost(StandardCombatIds.EnergyResource, cost)],
        Tags = tag is { } t ? [t] : [],
        Program = program.Length == 0
            ? null
            : CombatProgramModel.Build<CardPlayContext>(program.Length == 1 ? program[0] : CombatNodeModel.CausalSequence(program)),
    };

    private static CardData Form(string id, FormBox[] boxes, bool returns = false, params CombatNodeModel[] reward) =>
        Card(id, 0, null, reward) with { Form = new FormSheet { Boxes = boxes, Returns = returns } };

    private static FormBox D => new(FormBoxKind.Played, Tag: Deed);
    private static FormBox W => new(FormBoxKind.Played, Tag: Working);
    private static FormBox Any => new(FormBoxKind.Any);
    private static FormBox Ex => new(FormBoxKind.Exhausted);
    private static FormBox Seal => new(FormBoxKind.OpponentStatus, Status: new StatusDefinitionId("ratified"));

    private static CombatNodeModel Block(int amount) => new("gainBlock", "source", CombatAmountSpec.FromConst(amount));
    private static CombatNodeModel Move(FormMove move) => new("form", "source", FormMove: move.ToString());

    // The keeper's duel: a 200-HP dummy that bites for 1, a keeper with his deck and his forms.
    private static RunBlueprint Clerk(string[] deck, string[] forms, IEnumerable<string>? heroStatuses = null,
        int heroStatusStacks = 1)
    {
        var nip = new EnemyActionData
        {
            Id = "nip",
            NameKey = "Nip",
            Intent = new ActionIntent("Nip", IntentKind.Attack),
            Program = CombatProgramModel.Build<EnemyActionContext>(
                new CombatNodeModel("dealDamage", "eventTarget", CombatAmountSpec.FromConst(1))),
        };
        var duel = new EncounterDefinition(new EncounterId("duel"),
            [new EncounterEnemy("dummy", 200, [new EnemyActionDefinitionId("nip")], DisplayName: "Dummy")],
            [new ResourceSpec(StandardCombatIds.EnergyResource, 9, 9)]);
        CardData[] cards =
        [
            Card("cut", 1, Deed, new CombatNodeModel("dealDamage", "eventTarget", CombatAmountSpec.FromConst(6))),
            Card("desk", 1, Working, Block(5)),
            Card("rite", 0, new TagId("rite"), Block(1)),
            Card("pw", 1, Deed, new CombatNodeModel("applyStatus", "eventTarget", CombatAmountSpec.FromConst(4), StatusId: "pw")),
            Card("queued", 1, Working, Block(7)) with { QueueOnPlay = true },
            Card("spike", 0, Working, new CombatNodeModel("moveCardToZone", "source",
                Card: new CombatCardSpec("chosen", CardZone.DiscardPile), ToZone: CardZone.ExhaustPile)),
            Card("burn", 0, Working, Block(1)) with { PlayedCardDestinationZone = CardZone.ExhaustPile },
            Card("mark", 0, Working, new CombatNodeModel("applyStatus", "eventTarget", CombatAmountSpec.FromConst(1), StatusId: "ratified")),
            // The desk's moves on cards of no type, so they stamp nothing by being played.
            Card("stampnext", 0, null, Move(FormMove.StampNext)),
            Card("approve", 0, null, Move(FormMove.ApproveToday)),
            Card("swap", 0, null, Move(FormMove.Swap)),
            Card("advance", 0, null, Move(FormMove.AdvanceNow)),
            Card("count", 0, Working, new CombatNodeModel("gainBlock", "source",
                new CombatAmountSpec("formValue", ReadId: nameof(FormField.StampedThisTurn)))),
            Form("f_dw", [D, W], false, Block(7)),
            Form("f_wd", [W, D], false, Block(7)),
            Form("f_dd", [D, D], false,
                CombatNodeModel.ForEach("allEnemies", new CombatNodeModel("applyStatus", "iterationTarget",
                    CombatAmountSpec.FromConst(2), StatusId: "pw"))),
            Form("f_any", [Any, Any], false, Block(2)),
            Form("f_ex", [Ex, D], false, Block(4)),
            Form("f_seal", [Seal, D], false, Block(6)),
            Form("f_ret", [W], true, Block(3)),
            Form("f_long", [W, W, W, W], false, Block(9)),
            Form("f_dwd", [D, W, D], false, Block(1)),
        ];
        // What answers an Approval: every enemy loses HP equal to its "pw" — the Paperwork of the canon.
        var hit = CombatProgramModel.Build<FormMomentTriggeredEffectContext>(CombatNodeModel.ForEach("allEnemies",
            new CombatNodeModel("dealDamage", "iterationTarget",
                new CombatAmountSpec("statusStacks", SelectorKey: "iterationTarget", ReadId: "pw"))));
        return new RunBlueprint(
            [.. deck.Concat(forms).Select(id => new CardDefinitionId(id))],
            new Dictionary<string, EventScript>(),
            [duel],
            cards,
            [nip],
            new RunMap([new Node(new NodeId("duel"), StandardRunIds.CombatNode, new EncounterRef(new EncounterId("duel")))]))
        {
            Start = new RunStart
            {
                HeroName = "Clerk",
                MaxHealth = 70,
                StartingHealth = 70,
                CombatStatuses =
                [
                    new StartingStatusSpec(Keeper, 1),
                    .. (heroStatuses ?? []).Select(id => new StartingStatusSpec(new StatusDefinitionId(id), heroStatusStacks)),
                ],
            },
            Statuses =
            [
                new StatusData
                {
                    Id = Keeper.value, NameKey = "Desk", UsesStacks = true,
                    Triggers = [new(nameof(TriggerEvent.FormApproved),
                        JsonSerializer.SerializeToElement(hit, CombatJson.CreateOptions<FormMomentTriggeredEffectContext>()))],
                },
                new StatusData { Id = "pw", NameKey = "Paperwork", UsesStacks = true, Polarity = StatusPolarity.Debuff, StackingBehavior = StatusStackingBehavior.MergeWithExistingInstance },
                new StatusData { Id = "ratified", NameKey = "Ratified", UsesStacks = true, Polarity = StatusPolarity.Debuff, StackingBehavior = StatusStackingBehavior.MergeWithExistingInstance },
                .. new[] { "stamp_any", "carry", "fewer", "keep", "hide" }.Select(id =>
                    new StatusData { Id = id, NameKey = id, UsesStacks = true, StackingBehavior = StatusStackingBehavior.MergeWithExistingInstance }),
            ],
            Forms = Rules,
        };
    }

    private static RunPlayback Start(RunBlueprint blueprint)
    {
        var play = new RunPlayback(() => { });
        play.Start(blueprint, seed: 1, interactive: true);
        Assert.Null(play.Error);
        while (play.Session!.IsAwaitingInterlude)
            play.Session.Continue();
        Assert.NotNull(play.CombatDriver?.Current);
        return play;
    }

    private static CombatState State(RunPlayback play) => play.CombatDriver!.Current!.State;
    private static CombatantId Hero(RunPlayback play) => play.CombatDriver!.Current!.HeroId;
    private static DeskState Desk(RunPlayback play) => State(play).GetDesk(Hero(play))!;
    private static CombatantCardZones Zones(RunPlayback play) => State(play).GetCardZones(Hero(play));
    private static CombatantId Dummy(RunPlayback play) =>
        State(play).Combatants.First(c => c.TeamId == StandardCombatIds.EnemyTeam).Id;
    private static int DummyHp(RunPlayback play) => State(play).GetCombatant(Dummy(play)).Health.Current;
    private static int HeroBlock(RunPlayback play) =>
        State(play).GetCombatant(Hero(play)).DefensivePools.TryGetValue(StandardCombatIds.BlockDefensivePool, out var p) ? p.Current : 0;
    private static int Stacks(RunPlayback play, string status) =>
        State(play).GetCombatant(Dummy(play)).Statuses.Where(s => s.DefinitionId.value == status).Sum(s => s.Stacks);
    private static string? TodayDefinition(RunPlayback play) =>
        Desk(play).TodayId is { } id ? Zones(play).GetCard(id).DefinitionId.value : null;

    private static void Play(RunPlayback play, string card)
    {
        var driver = play.CombatDriver!;
        var instance = driver.Current!.Hand.First(c => c.DefinitionId.value == card);
        driver.PlayCard(instance.Id, Dummy(play));
        // A card that asks for a card is answered with the first one offered.
        if (driver.PendingCardChoice is { Count: > 0 } offered)
            driver.SupplyCardChoice([offered[0].Id]);
        Assert.Null(play.Session!.Error);
    }

    private static void EndTurn(RunPlayback play)
    {
        play.CombatDriver!.EndTurn();
        Assert.Null(play.Session!.Error);
    }

    [Fact]
    public void The_form_rules_and_sheets_survive_the_document_and_a_game_without_them_says_nothing()
    {
        var options = RunJson.CreateOptions();
        var blueprint = Clerk(["cut"], ["f_seal"]);
        var restored = RunJson.FromJson<RunBlueprint>(RunJson.ToJson(blueprint, options), options);
        Assert.Equal(Keeper, restored.Forms!.Keeper);
        Assert.Equal(5, restored.Forms.Bends.Count);
        var sheet = restored.Cards.Single(c => c.Id == "f_seal").Form!;
        Assert.Equal([FormBoxKind.OpponentStatus, FormBoxKind.Played], sheet.Boxes.Select(b => b.Kind));
        Assert.Equal(new StatusDefinitionId("ratified"), sheet.Boxes[0].Status);
        Assert.Equal(Deed, sheet.Boxes[1].Tag);
        Assert.True(restored.Cards.Single(c => c.Id == "f_ret").Form!.Returns);

        var plain = new RunBlueprint([], new Dictionary<string, EventScript>(), [], [], [], new RunMap([]));
        Assert.DoesNotContain("\"Forms\"", RunJson.ToJson(plain, options), StringComparison.Ordinal);
        // An ordinary card writes no sheet.
        var cut = RunJson.ToJson(blueprint.Cards.Single(c => c.Id == "cut"), options);
        Assert.DoesNotContain("\"Form\"", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void Forms_wait_in_their_own_pile_and_two_come_to_the_desk_on_turn_one()
    {
        using var play = Start(Clerk(["cut", "cut", "desk", "desk", "desk"], ["f_dw", "f_dd", "f_any"]));
        var zones = Zones(play);
        Assert.Equal(5, zones.Hand.Count);
        Assert.DoesNotContain(zones.Hand.Concat(zones.DrawPile), c => c.DefinitionId.value.StartsWith("f_", StringComparison.Ordinal));
        Assert.Equal(2, zones.Desk.Count);
        Assert.Single(zones.FormPile);
        var desk = Desk(play);
        Assert.NotNull(desk.TodayId);
        Assert.NotNull(desk.TomorrowId);
        Assert.NotEqual(desk.TodayId, desk.TomorrowId);
        Assert.Equal(0, desk.Stamps);
    }

    [Fact]
    public void Cards_stamp_in_order_and_the_last_stamp_approves_and_files_the_form()
    {
        using var play = Start(Clerk(["cut", "cut", "desk", "desk", "desk"], ["f_dw"]));
        Assert.Equal("f_dw", TodayDefinition(play));
        Assert.Null(Desk(play).TomorrowId);

        Play(play, "desk");                     // a Working, but the first box asks for a Deed
        Assert.Equal(0, Desk(play).Stamps);
        Assert.Equal(0, State(play).GetCombatant(Hero(play)).GetCounter(DeskView.PlayStampedCounter));
        Play(play, "cut");
        Assert.Equal(1, Desk(play).Stamps);
        // What a "Stamp:" line reads: this play stamped a box.
        Assert.Equal(1, State(play).GetCombatant(Hero(play)).GetCounter(DeskView.PlayStampedCounter));
        Assert.True(DeskView.Stamped(Zones(play).DiscardPile.Last(c => c.DefinitionId.value == "cut")));
        Assert.False(DeskView.Stamped(Zones(play).DiscardPile.First(c => c.DefinitionId.value == "desk")));
        Play(play, "desk");
        // Approved: the reward (7 Block) on top of two Under-the-Desks; filed; no form for the rest of the turn.
        Assert.Equal(17, HeroBlock(play));
        Assert.Null(Desk(play).TodayId);
        Assert.Equal(1, Desk(play).Approved);
        Assert.Single(Zones(play).FiledForms);
        Play(play, "cut");
        Assert.Equal(0, Desk(play).Stamps);
    }

    // The card that stamped the last box finishes first (its 4 Paperwork land), then what listens to the Approval
    // answers (the Paperwork hits: 8), then the form's own reward (2 more Paperwork) — so the hit is 8, not 10.
    [Fact]
    public void An_approval_waits_for_the_card_and_what_listens_answers_before_the_reward()
    {
        using var play = Start(Clerk(["pw", "pw", "desk", "desk", "desk"], ["f_dd"]));
        Play(play, "pw");
        Assert.Equal(200, DummyHp(play));
        Play(play, "pw");
        Assert.Equal(192, DummyHp(play));
        Assert.Equal(10, Stacks(play, "pw"));
        Assert.Equal(1, Desk(play).Approved);
    }

    [Fact]
    public void An_unfinished_form_goes_back_into_the_pile_and_loses_its_stamps()
    {
        using var play = Start(Clerk(["cut", "cut", "desk", "desk", "desk"], ["f_dwd"]));
        Play(play, "cut");
        Assert.Equal(1, Desk(play).Stamps);
        EndTurn(play);
        // Turn two: tomorrow's (none) moved up, and the pile — holding only the form sent back — gave tomorrow's.
        Assert.Null(Desk(play).TodayId);
        Assert.NotNull(Desk(play).TomorrowId);
        Assert.Equal(0, Desk(play).Stamps);
        Assert.Equal(0, Zones(play).GetCard(Desk(play).TomorrowId!.Value).GetMarkCounter(new CounterId("form_kept_stamps")));
    }

    [Fact]
    public void A_queued_card_stamps_when_it_resolves_not_when_it_is_queued()
    {
        using var play = Start(Clerk(["queued", "cut", "cut", "cut", "cut"], ["f_wd", "f_wd"]));
        Play(play, "queued");
        Assert.Equal(0, Desk(play).Stamps);
        EndTurn(play);
        // Turn two: the other copy is today's; the Queued Working resolved before the draw and stamped its first box.
        Assert.Equal("f_wd", TodayDefinition(play));
        Assert.Equal(1, Desk(play).Stamps);
    }

    [Fact]
    public void An_effect_exhaust_stamps_an_exhaust_box_and_a_played_exhaust_card_does_not()
    {
        using var play = Start(Clerk(["burn", "spike", "cut", "desk", "desk"], ["f_ex"]));
        Play(play, "burn");                     // goes to the Exhaust pile as a played card: no stamp
        Assert.Equal(0, Desk(play).Stamps);
        Play(play, "desk");                     // into the discard pile, for the spike to take
        Play(play, "spike");                    // an effect exhausts it: the exhaust box
        Assert.Equal(1, Desk(play).Stamps);
        Play(play, "cut");
        Assert.Equal(1, Desk(play).Approved);
    }

    [Fact]
    public void An_opponent_status_box_is_stamped_the_moment_it_is_next_while_an_enemy_has_the_status()
    {
        using var play = Start(Clerk(["mark", "cut", "cut", "desk", "desk"], ["f_seal"]));
        Assert.Equal(0, Desk(play).Stamps);
        Play(play, "mark");
        Assert.Equal(1, Desk(play).Stamps);
        Play(play, "cut");
        Assert.Equal(1, Desk(play).Approved);
        Assert.Equal(1, Stacks(play, "ratified"));  // the box asked for it, it did not use it up
    }

    [Fact]
    public void A_returning_form_goes_back_into_the_pile_instead_of_being_filed()
    {
        using var play = Start(Clerk(["desk", "desk", "desk", "cut", "cut"], ["f_ret"]));
        Play(play, "desk");
        Assert.Equal(1, Desk(play).Approved);
        Assert.Empty(Zones(play).FiledForms);
        Assert.Single(Zones(play).FormPile);
        Assert.Equal(8, HeroBlock(play));
    }

    [Fact]
    public void The_first_card_bend_stamps_whatever_the_box_asks()
    {
        using var play = Start(Clerk(["desk", "cut", "cut", "desk", "desk"], ["f_dd"], heroStatuses: ["stamp_any"]));
        Play(play, "desk");
        Assert.Equal(1, Desk(play).Stamps);
        Play(play, "desk");                     // only the first card of the turn
        Assert.Equal(1, Desk(play).Stamps);
        Play(play, "cut");
        Assert.Equal(1, Desk(play).Approved);
    }

    [Fact]
    public void Fewer_boxes_drops_the_last_ones()
    {
        using var play = Start(Clerk(["desk", "desk", "desk", "cut", "cut"], ["f_long"], heroStatuses: ["fewer"], heroStatusStacks: 2));
        Assert.Equal(2, DeskView.Boxes(State(play), null, Hero(play), new CardDefinitionId("f_long")).Count);
        Play(play, "desk");
        Play(play, "desk");
        Assert.Equal(1, Desk(play).Approved);
    }

    [Fact]
    public void A_carried_stamp_waits_for_the_next_form()
    {
        using var play = Start(Clerk(["cut", "desk", "cut", "desk", "desk"], ["f_dw", "f_dw"], heroStatuses: ["carry"]));
        Play(play, "cut");
        Play(play, "desk");
        Assert.Equal(1, Desk(play).Approved);
        Assert.True(Desk(play).CarryStamp);
        EndTurn(play);
        Assert.Equal("f_dw", TodayDefinition(play));
        Assert.Equal(1, Desk(play).Stamps);
        Assert.False(Desk(play).CarryStamp);
    }

    [Fact]
    public void Swap_trades_today_for_tomorrow_and_keeps_stamps_only_under_the_bend()
    {
        using (var plain = Start(Clerk(["cut", "swap", "swap", "desk", "desk"], ["f_dwd", "f_long"])))
        {
            if (TodayDefinition(plain) != "f_dwd")
                Play(plain, "swap");
            Play(plain, "cut");
            Assert.Equal(1, Desk(plain).Stamps);
            Play(plain, "swap");
            Assert.Equal("f_long", TodayDefinition(plain));
            Assert.Equal(0, Desk(plain).Stamps);
        }
        using var kept = Start(Clerk(["cut", "swap", "swap", "swap", "desk"], ["f_dwd", "f_long"], heroStatuses: ["keep"]));
        if (TodayDefinition(kept) != "f_dwd")
            Play(kept, "swap");
        Play(kept, "cut");
        Play(kept, "swap");
        Play(kept, "swap");
        Assert.Equal("f_dwd", TodayDefinition(kept));
        Assert.Equal(1, Desk(kept).Stamps);
    }

    [Fact]
    public void Stamp_next_approve_today_and_advance_now_move_the_desk()
    {
        using var play = Start(Clerk(["stampnext", "approve", "advance", "count", "cut"], ["f_long", "f_dw", "f_dd"]));
        var first = Desk(play).TodayId;
        Play(play, "stampnext");                // whatever the box asks: Working or Deed alike
        Assert.Equal(1, Desk(play).Stamps);
        Play(play, "approve");
        Assert.Equal(1, Desk(play).Approved);
        Assert.Null(Desk(play).TodayId);
        var tomorrow = Desk(play).TomorrowId;
        Play(play, "advance");                  // tomorrow's form becomes today's now
        Assert.Equal(tomorrow, Desk(play).TodayId);
        Assert.NotEqual(first, Desk(play).TodayId);
        var block = HeroBlock(play);
        var stamped = Desk(play).StampedThisTurn;
        Assert.True(stamped >= 2);
        // Block equal to the boxes stamped this turn — its own stamp included, since a card stamps before it acts.
        Play(play, "count");
        Assert.Equal(block + Desk(play).StampedThisTurn, HeroBlock(play));
    }

    [Fact]
    public void Hide_tomorrow_is_read_by_the_screen()
    {
        using var hidden = Start(Clerk(["cut", "cut", "cut", "cut", "cut"], ["f_dw", "f_dd"], heroStatuses: ["hide"]));
        Assert.True(DeskView.HideTomorrow(State(hidden), null, Hero(hidden)));
        using var open = Start(Clerk(["cut", "cut", "cut", "cut", "cut"], ["f_dw", "f_dd"]));
        Assert.False(DeskView.HideTomorrow(State(open), null, Hero(open)));
    }

    [Fact]
    public void The_desk_survives_a_snapshot()
    {
        using var play = Start(Clerk(["cut", "cut", "desk", "desk", "desk"], ["f_dwd", "f_long", "f_dd"]));
        Play(play, "cut");
        var before = CombatStateSnapshotter.CreateSnapshot(State(play));
        var restored = CombatState.Restore(before, play.CombatDriver!.Current!.Registry);
        var after = CombatStateSnapshotter.CreateSnapshot(restored);
        Assert.Equal(CombatStateHasher.ComputeHash(before), CombatStateHasher.ComputeHash(after));
        var desk = restored.GetDesk(Hero(play))!;
        Assert.Equal(Desk(play).TodayId, desk.TodayId);
        Assert.Equal(Desk(play).TomorrowId, desk.TomorrowId);
        Assert.Equal(Desk(play).Stamps, desk.Stamps);
        Assert.Equal(Zones(play).FormPile.Count, restored.GetCardZones(Hero(play)).FormPile.Count);
        Assert.Equal(Zones(play).Desk.Count, restored.GetCardZones(Hero(play)).Desk.Count);
    }

    // A rule can tell a card an effect moved from one that went where a played card goes.
    [Fact]
    public void A_card_moved_as_played_says_so_and_one_moved_by_an_effect_does_not()
    {
        var watch = new StatusData
        {
            Id = "watch",
            NameKey = "Watch",
            UsesStacks = true,
            Triggers = [new(nameof(TriggerEvent.CardMovedToZone), JsonSerializer.SerializeToElement(
                new EffectProgram<CardMovedToZoneTriggeredEffectContext>(new ConditionalEffectNode<CardMovedToZoneTriggeredEffectContext>(
                    new TriggerEventCardMovedAsPlayedExpression<CardMovedToZoneTriggeredEffectContext>(),
                    new GainBlockNode<CardMovedToZoneTriggeredEffectContext>(CombatantTargetSelectors.Source,
                        new ConstantExpression<CardMovedToZoneTriggeredEffectContext>(100)),
                    new GainBlockNode<CardMovedToZoneTriggeredEffectContext>(CombatantTargetSelectors.Source,
                        new ConstantExpression<CardMovedToZoneTriggeredEffectContext>(1)))),
                CombatJson.CreateOptions<CardMovedToZoneTriggeredEffectContext>()))],
        };
        var blueprint = Clerk(["burn", "spike", "cut", "desk", "desk"], ["f_long"], heroStatuses: ["watch"]);
        blueprint = blueprint with { Statuses = [.. blueprint.Statuses, watch] };
        using var play = Start(blueprint);
        Play(play, "desk");                     // played: into the discard pile as played (+100), and its 5 Block
        Assert.Equal(105, HeroBlock(play));
        Play(play, "spike");                    // an effect moves the desk to the Exhaust pile (+1), spike as played (+100)
        Assert.Equal(206, HeroBlock(play));
    }
}

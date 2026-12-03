using System.Text.Json;
using RogueDeck.Core.Combat;
using RogueDeck.Run;
using RogueDeck.Sandbox.Composition;
using RogueDeck.Scenario.Authoring;

namespace RogueDeck.Sandbox.Tests;

// THE LINE OF BROOMS (bnb-content zauberlehrling_master.md §2.1): brooms sweep at the end of their bearer's turn, his
// Block stands in buckets that a hit drains front to back and breaks where it overflows them, the Old Broom is never
// lost, and the water rises to an Overflow. Driven through the real host path.
public class BroomTests
{
    private static readonly StatusDefinitionId Bearer = new("broom_bearer");

    private static BroomRules Rules => new()
    {
        Bearer = Bearer,
        Doused = new StatusDefinitionId("doused"),
        Sweepings = new StatusDefinitionId("sweepings"),
    };

    private static CardData Card(string id, int cost, params CombatNodeModel[] program) => new()
    {
        Id = id,
        NameKey = id,
        Costs = cost == 0 ? [] : [new ResourceCost(StandardCombatIds.EnergyResource, cost)],
        Program = CombatProgramModel.Build<CardPlayContext>(
            program.Length == 1 ? program[0] : CombatNodeModel.CausalSequence(program)),
    };

    private static CombatNodeModel Broom(BroomMove move, int amount = 0, int times = 1) =>
        new("broom", "source", CombatAmountSpec.FromConst(amount), BroomMove: move.ToString(), Times: times);

    private static CombatNodeModel Block(int amount) => new("gainBlock", "source", CombatAmountSpec.FromConst(amount));

    // The apprentice's duel: a 200-HP dummy that bites for `bite`, a hero with a line of brooms and nine of each card.
    private static RunBlueprint Apprentice(string[] deck, int bite = 1, IEnumerable<StatusData>? statuses = null,
        IEnumerable<string>? heroStatuses = null, BroomRules? rules = null)
    {
        var nip = new EnemyActionData
        {
            Id = "nip",
            NameKey = "Nip",
            Intent = new ActionIntent("Nip", IntentKind.Attack),
            Program = CombatProgramModel.Build<EnemyActionContext>(
                new CombatNodeModel("dealDamage", "eventTarget", CombatAmountSpec.FromConst(bite))),
        };
        var duel = new EncounterDefinition(new EncounterId("duel"),
            [new EncounterEnemy("dummy", 200, [new EnemyActionDefinitionId("nip")], DisplayName: "Dummy")],
            [new ResourceSpec(StandardCombatIds.EnergyResource, 9, 9)]);
        CardData[] cards =
        [
            Card("shoo", 1, Broom(BroomMove.Strike, 3)),
            Card("pail", 1, Block(5)),
            Card("walle", 1, Broom(BroomMove.Animate)),
            Card("beat", 1, Broom(BroomMove.Strike, 0, times: 2)),
            Card("soap", 0, Broom(BroomMove.SoakFront)),
            Card("flood", 0, Broom(BroomMove.Puddles, 9)),
            Card("wring", 1, Broom(BroomMove.RemoveAllPuddles),
                new CombatNodeModel("dealDamage", "allEnemies", new CombatAmountSpec("broomValue", ReadId: "PuddlesRemoved"))),
            Card("slosh", 1, Broom(BroomMove.TipOutFront),
                new CombatNodeModel("dealDamage", "eventTarget", new CombatAmountSpec("broomValue", ReadId: "WaterTipped"))),
            Card("douse", 0, new CombatNodeModel("applyStatus", "eventTarget", CombatAmountSpec.FromConst(1), StatusId: "doused")),
            Card("stand", 1, Broom(BroomMove.BucketEvery)),
            Card("pile", 0, new CombatNodeModel("applyStatus", "eventTarget", CombatAmountSpec.FromConst(97), StatusId: "sweepings")),
            Card("dust", 0, new CombatNodeModel("applyStatus", "eventTarget", CombatAmountSpec.FromConst(60), StatusId: "sweepings")),
            Card("hatchet", 0, Broom(BroomMove.SplitHalf)),
            Card("wehe", 0, Broom(BroomMove.SplitFull)),
            Card("heavy", 0, Broom(BroomMove.StrikeMultiplied, 3)),
            Card("give", 0, Broom(BroomMove.GiveFront, 2)),
            Card("strong", 0, Broom(BroomMove.MoveStrongestFront)),
            Card("line", 0, Broom(BroomMove.BucketFront, 4, times: 2)),
            Card("fill", 0, Broom(BroomMove.AnimateFill)),
            Card("hurt", 0, new CombatNodeModel("dealDamage", "source", CombatAmountSpec.FromConst(20))),
            Card("pour", 0, Broom(BroomMove.TipOutEvery),
                new CombatNodeModel("dealDamage", "allEnemies", new CombatAmountSpec("broomValue", ReadId: "WaterTipped"))),
            Card("storm", 0, Broom(BroomMove.DustStorm, 2)),
            Card("door", 0, Broom(BroomMove.SweepOut, 2)),
            Card("ashes", 0, Broom(BroomMove.DamageBySweepings)),
            Card("count", 0, CombatNodeModel.Conditional(
                new CombatConditionSpec("compare", "source", "broomValue", ComparisonOperator.GreaterOrEqual, 2, "Brooms"),
                Block(9))),
        ];
        return new RunBlueprint(
            [.. deck.Select(id => new CardDefinitionId(id))],
            new Dictionary<string, EventScript>(),
            [duel],
            cards,
            [nip],
            new RunMap([new Node(new NodeId("duel"), StandardRunIds.CombatNode, new EncounterRef(new EncounterId("duel")))]))
        {
            Start = new RunStart
            {
                HeroName = "Apprentice",
                MaxHealth = 72,
                StartingHealth = 72,
                CombatStatuses =
                [
                    new StartingStatusSpec(Bearer, 1),
                    .. (heroStatuses ?? []).Select(id => new StartingStatusSpec(new StatusDefinitionId(id), 1)),
                ],
            },
            Statuses =
            [
                new StatusData { Id = Bearer.value, NameKey = "Brooms", UsesStacks = true },
                new StatusData { Id = "doused", NameKey = "Doused", UsesStacks = true, Polarity = StatusPolarity.Debuff, StackingBehavior = StatusStackingBehavior.MergeWithExistingInstance },
                new StatusData { Id = "sweepings", NameKey = "Sweepings", UsesStacks = true, Polarity = StatusPolarity.Debuff, StackingBehavior = StatusStackingBehavior.MergeWithExistingInstance },
                .. statuses ?? [],
            ],
            Brooms = rules ?? Rules,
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
    private static BroomLineState Line(RunPlayback play) => State(play).GetBroomLine(Hero(play))!;
    private static CombatantId Dummy(RunPlayback play) =>
        State(play).Combatants.First(c => c.TeamId == StandardCombatIds.EnemyTeam).Id;
    private static int DummyHp(RunPlayback play) => State(play).GetCombatant(Dummy(play)).Health.Current;
    private static int HeroHp(RunPlayback play) => State(play).GetCombatant(Hero(play)).Health.Current;
    private static int HeroBlock(RunPlayback play) =>
        State(play).GetCombatant(Hero(play)).DefensivePools.TryGetValue(StandardCombatIds.BlockDefensivePool, out var p) ? p.Current : 0;

    private static void Play(RunPlayback play, string card)
    {
        var driver = play.CombatDriver!;
        var instance = driver.Current!.Hand.First(c => c.DefinitionId.value == card);
        driver.PlayCard(instance.Id, Dummy(play));
        Assert.Null(play.Session!.Error);
    }

    private static string[] Nine(params string[] cards) => [.. cards.SelectMany(c => Enumerable.Repeat(c, 9))];

    [Fact]
    public void The_broom_rules_survive_the_document_and_a_game_without_them_says_nothing()
    {
        var options = RunJson.CreateOptions();
        var blueprint = Apprentice(["shoo"], rules: Rules with { OverflowAt = 15, OverflowDamage = 15 });
        var restored = RunJson.FromJson<RunBlueprint>(RunJson.ToJson(blueprint, options), options);
        Assert.Equal(Bearer, restored.Brooms!.Bearer);
        Assert.Equal((15, 15), (restored.Brooms.OverflowAt, restored.Brooms.OverflowDamage));
        Assert.Equal(new StatusDefinitionId("doused"), restored.Brooms.Doused);

        var plain = new RunBlueprint([], new Dictionary<string, EventScript>(), [], [], [], new RunMap([]));
        Assert.DoesNotContain("\"Brooms\"", RunJson.ToJson(plain, options), StringComparison.Ordinal);
    }

    // Canon §2.6, turn one: Walle! Walle! (a second broom, Momentum 2), Shoo! (the Old Broom hits for 3 + 3), Hold the
    // Pail (the Old Broom becomes a bucket holding 3 + 5). At the end of the turn the new broom sweeps for 2, fetches a
    // Puddle and speeds up to 3; the bucket neither sweeps nor grows.
    [Fact]
    public void Turn_one_of_the_canon_strikes_buckets_and_sweeps()
    {
        using var play = Start(Apprentice(["walle", "shoo", "pail", "pail", "pail"], bite: 4));
        var line = Line(play);
        Assert.Single(line.Figures);
        Assert.True(line.Figures[0].IsOld);
        Assert.Equal(3, line.Figures[0].Momentum);

        Play(play, "walle");
        Play(play, "shoo");
        Assert.Equal(194, DummyHp(play));
        Play(play, "pail");
        line = Line(play);
        Assert.True(line.Figures[0].IsBucket);
        Assert.Equal(8, line.Figures[0].Water);
        Assert.Equal(8, HeroBlock(play));

        play.CombatDriver!.EndTurn();
        Assert.Null(play.Session!.Error);
        line = Line(play);
        // The sweep: 2 damage; the nip (4) drained the bucket to 4 without breaking it; HP untouched.
        Assert.Equal(192, DummyHp(play));
        Assert.Equal(72, HeroHp(play));
        Assert.Equal(1, line.Puddles);
        Assert.Equal(2, line.Count);
        Assert.Equal((3, 3), (line.Figures[0].Momentum, line.Figures[1].Momentum));
        // The new turn tipped the bucket out: two brooms, no Block.
        Assert.All(line.Figures, f => Assert.False(f.IsBucket));
        Assert.Equal(0, HeroBlock(play));
    }

    // A bucket hit for more than it holds breaks; the rest of the hit reaches him; the Old Broom is back next turn
    // with Momentum 1, at the front.
    [Fact]
    public void A_bucket_hit_for_more_than_it_holds_breaks_and_the_old_broom_stands_up_again()
    {
        using var play = Start(Apprentice(["walle", "pail", "pail", "pail", "pail"], bite: 10));
        Play(play, "walle");
        Play(play, "pail");
        Assert.Equal(8, HeroBlock(play));

        play.CombatDriver!.EndTurn();
        var line = Line(play);
        Assert.Equal(70, HeroHp(play));
        Assert.Equal(2, line.Count);
        Assert.True(line.Figures[0].IsOld);
        Assert.Equal(1, line.Figures[0].Momentum);
        Assert.Equal(3, line.Figures[1].Momentum);
        Assert.Equal(0, line.BroomsLost);
    }

    // The Old Broom's bucket broken during his own turn, then the line filled to 5: it never makes a sixth broom. It
    // waits, still down, for a turn start with room (audit 2026-12-03).
    [Fact]
    public void The_old_broom_waits_for_room_and_never_makes_a_sixth_broom()
    {
        using var play = Start(Apprentice(["pail", "hurt", "fill", "shoo", "shoo"]));
        Play(play, "pail");
        Play(play, "hurt");
        var line = Line(play);
        Assert.True(line.OldBroomDown);
        Assert.Empty(line.Figures);
        Play(play, "fill");
        Assert.Equal(5, Line(play).Count);

        play.CombatDriver!.EndTurn();
        Assert.Null(play.Session!.Error);
        line = Line(play);
        Assert.Equal(5, line.Count);
        Assert.DoesNotContain(line.Figures, f => f.IsOld);
        Assert.True(line.OldBroomDown);
    }

    // An exact hit empties a bucket but does not break it; the empty bucket still stands up at his turn start.
    [Fact]
    public void A_hit_exactly_the_size_of_the_bucket_empties_it_without_breaking()
    {
        using var play = Start(Apprentice(Nine("pail"), bite: 8));
        Play(play, "pail");
        play.CombatDriver!.EndTurn();
        var line = Line(play);
        Assert.Equal(72, HeroHp(play));
        Assert.Single(line.Figures);
        Assert.Equal(3, line.Figures[0].Momentum);
        // Emptied to nothing, it still tips out at his turn start and stands up as a broom (audit 2026-12-03:
        // with no Block left to clear, the empty bucket used to stay a bucket for good).
        Assert.False(line.Figures[0].IsBucket);
    }

    // Every broom standing still: two buckets; a hit drains the front one, breaks it, and pours the rest into the next.
    [Fact]
    public void Hits_go_through_the_buckets_front_to_back()
    {
        using var play = Start(Apprentice(["walle", "stand", "stand", "stand", "stand"], bite: 4));
        Play(play, "walle");
        Play(play, "stand");
        var line = Line(play);
        Assert.Equal((3, 2), (line.Figures[0].Water, line.Figures[1].Water));
        Assert.Equal(5, HeroBlock(play));

        play.CombatDriver!.EndTurn();
        line = Line(play);
        // 4 into the 3-bucket: it breaks, 1 goes on into the 2-bucket. No sweep (both were buckets), no Puddle.
        Assert.Equal(72, HeroHp(play));
        Assert.Equal(0, line.Puddles);
        Assert.Equal(200, DummyHp(play));
        Assert.Equal(2, line.Count);
        Assert.Equal((1, 2), (line.Figures[0].Momentum, line.Figures[1].Momentum));
    }

    [Fact]
    public void A_soaked_broom_strikes_double_once()
    {
        using var play = Start(Apprentice(["soap", "beat", "beat", "beat", "beat"]));
        Play(play, "soap");
        Play(play, "beat");
        Assert.Equal(200 - 6 - 3, DummyHp(play));
        Assert.False(Line(play).Figures[0].Soaked);
    }

    // Ten Puddles: the Overflow hits every enemy (double on the Doused, who are dry after) and him, past Block.
    [Fact]
    public void The_overflow_hits_everyone_past_block_and_doubles_on_the_doused()
    {
        using var play = Start(Apprentice(["flood", "douse", "pail", "douse", "douse"]));
        Play(play, "douse");
        Play(play, "pail");
        Play(play, "flood");
        Assert.Equal(9, Line(play).Puddles);
        play.CombatDriver!.EndTurn();
        // The Old Broom stood as a bucket: nothing swept, so no tenth Puddle yet.
        Assert.Equal(9, Line(play).Puddles);

        Play(play, "douse");
        play.CombatDriver!.EndTurn();
        // The Old Broom swept for 3 and fetched the tenth Puddle: 20 to the Doused dummy, 10 to him.
        Assert.Equal(200 - 3 - 20, DummyHp(play));
        Assert.Equal(72 - 10 - 1, HeroHp(play));
        Assert.Equal(0, Line(play).Puddles);
        Assert.Equal(1, Line(play).Overflows);
        Assert.DoesNotContain(State(play).GetCombatant(Dummy(play)).Statuses, s => s.DefinitionId.value == "doused");
    }

    [Fact]
    public void Wring_out_and_slosh_read_what_their_move_left()
    {
        using var play = Start(Apprentice(["flood", "wring", "pail", "slosh", "slosh"]));
        Play(play, "flood");
        Play(play, "wring");
        Assert.Equal(191, DummyHp(play));
        Assert.Equal(0, Line(play).Puddles);

        Play(play, "pail");
        Play(play, "slosh");
        Assert.Equal(191 - 8, DummyHp(play));
        Assert.Equal(0, HeroBlock(play));
        Assert.False(Line(play).Figures[0].IsBucket);
    }

    // A status that keeps Block across turns (Standing Stones) keeps the buckets standing too.
    [Fact]
    public void Kept_block_keeps_the_buckets()
    {
        var keep = new StatusData
        {
            Id = "standing_stones",
            NameKey = "Standing Stones",
            UsesStacks = true,
            Tags = [StandardCombatIds.RetainBlockTag.value],
        };
        using var play = Start(Apprentice(Nine("pail"), bite: 1, statuses: [keep], heroStatuses: ["standing_stones"]));
        Play(play, "pail");
        play.CombatDriver!.EndTurn();
        var line = Line(play);
        Assert.True(line.Figures[0].IsBucket);
        Assert.Equal(7, line.Figures[0].Water);
        Assert.Equal(7, HeroBlock(play));
    }

    [Fact]
    public void The_line_survives_a_snapshot()
    {
        using var play = Start(Apprentice(["walle", "pail", "soap", "flood", "flood"]));
        Play(play, "walle");
        Play(play, "soap");
        Play(play, "pail");
        Play(play, "flood");
        var before = CombatStateSnapshotter.CreateSnapshot(State(play));
        var restored = CombatState.Restore(before, play.CombatDriver!.Current!.Registry);
        var after = CombatStateSnapshotter.CreateSnapshot(restored);
        Assert.Equal(CombatStateHasher.ComputeHash(before), CombatStateHasher.ComputeHash(after));
        var line = restored.GetBroomLine(Hero(play))!;
        Assert.Equal(9, line.Puddles);
        Assert.True(line.Figures[0].IsBucket && line.Figures[0].Soaked && line.Figures[0].IsOld);
    }

    // Sweepings: a pile that sweeps its wearer out once its HP is at or below it — when the pile grows past the HP,
    // and when a hit brings the HP down under the pile.
    [Fact]
    public void An_enemy_is_swept_out_when_its_hp_meets_its_sweepings()
    {
        using var play = Start(Apprentice(["pile", "pile", "shoo", "shoo", "shoo"]));
        Play(play, "pile");
        Assert.Equal(200, DummyHp(play));
        Play(play, "shoo");
        Assert.Equal(194, DummyHp(play));
        Assert.True(State(play).GetCombatant(Dummy(play)).IsAlive);
        // 194 HP under a pile of 194: swept out.
        var driver = play.CombatDriver!;
        driver.PlayCard(driver.Current!.Hand.First(c => c.DefinitionId.value == "pile").Id, Dummy(play));
        // The only enemy is gone, so the fight is won and over (the hero still stands at full health).
        Assert.Null(play.Session!.Error);
        Assert.Null(driver.Current);
    }


    // ── what the full card pool asks of the line (zauberlehrling_master.md v0.4) ─────────────────────────

    private static StatusData BendStatus(string id) =>
        new() { Id = id, NameKey = id, UsesStacks = true, StackingBehavior = StatusStackingBehavior.MergeWithExistingInstance };

    private static RunBlueprint Bent(string[] deck, int bite, params (string Status, BroomBendKind Kind, int PerStack)[] bends) =>
        Apprentice(deck, bite,
            statuses: bends.Select(b => b.Status).Distinct().Select(BendStatus),
            heroStatuses: bends.Select(b => b.Status).Distinct(),
            rules: Rules with { Bends = [.. bends.Select(b => new BroomBend(new StatusDefinitionId(b.Status), b.Kind, b.PerStack))] });

    [Fact]
    public void The_hatchet_halves_the_front_broom_and_wehe_keeps_both_whole()
    {
        using var play = Start(Apprentice(["soap", "hatchet", "wehe", "shoo", "shoo"]));
        Play(play, "soap");
        Play(play, "hatchet");
        var line = Line(play);
        // 3 split: the front keeps 2, the new half (right behind it) has 1 and is Soaked too.
        Assert.Equal((2, 1), (line.Figures[0].Momentum, line.Figures[1].Momentum));
        Assert.True(line.Figures[1].Soaked);
        Assert.False(line.Figures[1].IsOld);
        Play(play, "wehe");
        line = Line(play);
        Assert.Equal([2, 2, 1], line.Figures.Select(f => f.Momentum));
    }

    [Fact]
    public void Strikes_can_be_multiplied_chained_and_reach_every_enemy_with_sweepings()
    {
        using var play = Start(Apprentice(["heavy", "walle", "storm", "ashes", "shoo"]));
        Play(play, "heavy");
        Assert.Equal(200 - 9, DummyHp(play));
        Play(play, "walle");
        Play(play, "storm");
        // The Old Broom (3) and the new one (2) each struck, each strike applying 2 Sweepings.
        Assert.Equal(200 - 9 - 5, DummyHp(play));
        Assert.Equal(4, State(play).GetCombatant(Dummy(play)).Statuses.Where(st => st.DefinitionId.value == "sweepings").Sum(st => st.Stacks));
        Play(play, "ashes");
        Assert.Equal(200 - 9 - 5 - 4, DummyHp(play));
    }

    [Fact]
    public void Momentum_moves_forward_and_the_strongest_broom_steps_up()
    {
        using var play = Start(Apprentice(["walle", "walle", "give", "strong", "fill"]));
        Play(play, "walle");
        Play(play, "walle");
        Play(play, "give");
        var line = Line(play);
        // Each of the two new brooms (2) gives 2 to the Old Broom (3).
        Assert.Equal([7, 0, 0], line.Figures.Select(f => f.Momentum));
        Play(play, "fill");
        Assert.Equal(5, Line(play).Count);
        Play(play, "strong");
        Assert.Equal(7, Line(play).Front!.Momentum);
    }

    [Fact]
    public void Two_front_buckets_tipped_out_together_throw_their_water()
    {
        using var play = Start(Apprentice(["walle", "line", "pour", "count", "count"]));
        Play(play, "walle");
        Play(play, "line");
        var line = Line(play);
        Assert.Equal((7, 6), (line.Figures[0].Water, line.Figures[1].Water));
        Assert.Equal(13, HeroBlock(play));
        Play(play, "pour");
        Assert.Equal(200 - 13, DummyHp(play));
        Assert.Equal(0, HeroBlock(play));
        Assert.All(Line(play).Figures, f => Assert.False(f.IsBucket));
        // "With 2 or more brooms": the condition reads the line.
        Play(play, "count");
        Assert.Equal(9 + 3, HeroBlock(play));
    }

    [Fact]
    public void Out_the_door_sweeps_out_at_twice_the_pile()
    {
        using var play = Start(Apprentice(["dust", "door", "shoo", "shoo", "shoo"]));
        Play(play, "dust");
        Play(play, "shoo");
        Play(play, "shoo");
        Play(play, "shoo");
        Assert.Equal(200 - 18, DummyHp(play));
        // 182 HP is more than twice a pile of 60: it stands.
        Play(play, "door");
        Assert.NotNull(play.CombatDriver!.Current);
    }

    [Fact]
    public void Out_the_door_sweeps_out_an_enemy_at_most_twice_its_pile()
    {
        using var play = Start(Apprentice(["pile", "door", "shoo", "shoo", "shoo"]));
        Play(play, "pile");
        Play(play, "shoo");
        // 194 HP, 97 Sweepings: at most twice the pile.
        Play(play, "door");
        Assert.Null(play.CombatDriver!.Current);
    }

    [Fact]
    public void Bends_change_new_brooms_sweeps_and_the_overflow()
    {
        using var play = Start(Bent(["walle", "flood", "pail", "pail", "pail"], bite: 1,
            ("bristles", BroomBendKind.AnimateMomentum, 2),
            ("pump", BroomBendKind.SweepMomentum, 1),
            ("barrel", BroomBendKind.OverflowAt, 5),
            ("deluge", BroomBendKind.OverflowEnemyFactor, 1)));
        Play(play, "walle");
        Assert.Equal(4, Line(play).Figures[1].Momentum);
        Play(play, "flood");
        play.CombatDriver!.EndTurn();
        var line = Line(play);
        // Two sweeps: 3 + 4 damage, each broom up by 2; 11 Puddles is below the bent threshold of 15.
        Assert.Equal(200 - 7, DummyHp(play));
        Assert.Equal((5, 6), (line.Figures[0].Momentum, line.Figures[1].Momentum));
        Assert.Equal(11, line.Puddles);
        Assert.Equal(0, line.Overflows);
    }

    [Fact]
    public void An_iron_bound_bucket_that_breaks_stops_the_whole_hit()
    {
        using var play = Start(Bent(Nine("pail"), bite: 30, ("iron", BroomBendKind.BreakStopsHit, 1)));
        Play(play, "pail");
        play.CombatDriver!.EndTurn();
        Assert.Equal(72, HeroHp(play));
        Assert.True(Line(play).Figures[0].IsOld);
    }

    [Fact]
    public void Hooped_buckets_empty_instead_of_breaking_and_lead_adds_puddles()
    {
        using var play = Start(Bent(Nine("pail"), bite: 10, ("lead", BroomBendKind.EmptyAddsPuddles, 3)));
        Play(play, "pail");
        play.CombatDriver!.EndTurn();
        var line = Line(play);
        Assert.Equal(70, HeroHp(play));
        Assert.Equal(0, line.BroomsLost);
        Assert.Single(line.Figures);
        Assert.Equal(3, line.Figures[0].Momentum);
        Assert.Equal(3, line.Puddles);
    }

    [Fact]
    public void Copper_bottoms_pour_block_into_every_bucket()
    {
        using var play = Start(Bent(["walle", "stand", "pail", "pail", "pail"], bite: 1,
            ("copper", BroomBendKind.BlockIntoEveryBucket, 1)));
        Play(play, "walle");
        Play(play, "stand");
        Play(play, "pail");
        var line = Line(play);
        Assert.Equal((3 + 5, 2 + 5), (line.Figures[0].Water, line.Figures[1].Water));
        Assert.Equal(15, HeroBlock(play));
    }

    [Fact]
    public void Relics_set_the_opening_line()
    {
        using var play = Start(Bent(Nine("shoo"), bite: 1,
            ("binding", BroomBendKind.OldBroomMomentum, 2), ("binding", BroomBendKind.OldBroomRestless, 1),
            ("copper", BroomBendKind.StartBrooms, 2), ("copper", BroomBendKind.StartPuddles, 5)));
        var line = Line(play);
        Assert.Equal(3, line.Count);
        // 3 + 2, Restless: it already swept once as the first turn started (+1 Momentum, +1 Puddle).
        Assert.Equal(6, line.Figures[0].Momentum);
        Assert.True(line.Figures[0].Restless);
        Assert.Equal(5 + 1, line.Puddles);
    }

    // A rule that hears the line: "whenever a broom strikes, apply 1 Sweepings to the enemy struck".
    [Fact]
    public void A_status_hears_every_strike_and_the_overflow()
    {
        var program = new EffectProgram<BroomMomentTriggeredEffectContext>(
            new ApplyStatusNode<BroomMomentTriggeredEffectContext>(
                CombatantTargetSelectors.EventTarget, new StatusDefinitionId("sweepings"),
                new ConstantExpression<BroomMomentTriggeredEffectContext>(1)));
        var heal = new EffectProgram<BroomMomentTriggeredEffectContext>(
            new HealNode<BroomMomentTriggeredEffectContext>(
                CombatantTargetSelectors.Source, new EventAmountExpression<BroomMomentTriggeredEffectContext>()));
        var dustpan = BendStatus("dustpan") with
        {
            Triggers =
            [
                new(nameof(TriggerEvent.BroomStruck), JsonSerializer.SerializeToElement(program, CombatJson.CreateOptions<BroomMomentTriggeredEffectContext>())),
                new(nameof(TriggerEvent.Overflow), JsonSerializer.SerializeToElement(heal, CombatJson.CreateOptions<BroomMomentTriggeredEffectContext>())),
            ],
        };
        using var play = Start(Apprentice(["walle", "beat", "flood", "flood", "flood"], bite: 1,
            statuses: [dustpan], heroStatuses: ["dustpan"]));
        Play(play, "walle");
        Play(play, "beat");
        int Pile() => State(play).GetCombatant(Dummy(play)).Statuses.Where(st => st.DefinitionId.value == "sweepings").Sum(st => st.Stacks);
        Assert.Equal(2, Pile());
        Play(play, "flood");
        play.CombatDriver!.EndTurn();
        // Two sweeps (two more strikes); the second Puddle brought the Overflow: 10 to him, healed back by the rule.
        Assert.Equal(4, Pile());
        Assert.Equal(1, Line(play).Overflows);
        Assert.Equal(72 - 1, HeroHp(play));
    }
}

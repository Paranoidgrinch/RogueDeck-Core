using RogueDeck.Core.Combat;
using RogueDeck.Run;
using RogueDeck.Sandbox.Composition;
using RogueDeck.Scenario.Authoring;
using RogueDeck.Scenario.Scripting;

namespace RogueDeck.Sandbox.Tests;

// ACTIONS A STATUS LENDS (CardDefinition.GrantedBy) and HOW OFTEN AN ACTION MAY BE USED (UsesPerCombat, UsesPerTurn).
// A relic that says "once a fight, you may…" puts its status on the hero, and the status lends the hero an action:
// the hero has it while the status is worn, uses it like any action (not a card play), and is refused once the
// fight's or the turn's allowance is spent. Driven through the real host path, save and all.
public class StatusLentActionTests
{
    private static readonly CardDefinitionId Cup = new("cup_sip");
    private static readonly CardDefinitionId Gate = new("gate_work");

    private static RunBlueprint Blueprint(bool wearsTheCup = true)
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
            [new ResourceSpec(StandardCombatIds.EnergyResource, 3, 3)]);

        return new RunBlueprint(
            [.. Enumerable.Repeat(new CardDefinitionId("jab"), 10)],
            new Dictionary<string, EventScript>(),
            [duel],
            [
                new CardData
                {
                    Id = "jab",
                    NameKey = "Jab",
                    Costs = [new ResourceCost(StandardCombatIds.EnergyResource, 1)],
                    Program = CombatProgramModel.Build<CardPlayContext>(
                        new CombatNodeModel("dealDamage", "eventTarget", CombatAmountSpec.FromConst(2))),
                },
                // "Once a fight, you may gain 7 Block." Free.
                new CardData
                {
                    Id = Cup.value,
                    NameKey = "Sip",
                    IsAction = true,
                    GrantedBy = "the_cup",
                    UsesPerCombat = 1,
                    Program = CombatProgramModel.Build<CardPlayContext>(
                        new CombatNodeModel("gainBlock", "source", CombatAmountSpec.FromConst(7))),
                },
                // "Once a turn, you may spend 1 Energy to gain 5 Block."
                new CardData
                {
                    Id = Gate.value,
                    NameKey = "Work the gate",
                    IsAction = true,
                    GrantedBy = "the_cup",
                    UsesPerTurn = 1,
                    Costs = [new ResourceCost(StandardCombatIds.EnergyResource, 1)],
                    Program = CombatProgramModel.Build<CardPlayContext>(
                        new CombatNodeModel("gainBlock", "source", CombatAmountSpec.FromConst(5))),
                },
            ],
            [nip],
            new RunMap([new Node(new NodeId("duel"), StandardRunIds.CombatNode, new EncounterRef(new EncounterId("duel")))]))
        {
            Start = new RunStart
            {
                HeroName = "Clerk",
                MaxHealth = 50,
                StartingHealth = 50,
                CombatStatuses = wearsTheCup ? [new StartingStatusSpec(new StatusDefinitionId("the_cup"), 1)] : null,
            },
            Statuses = [new StatusData { Id = "the_cup", NameKey = "The Cup", UsesStacks = true }],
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

    [Fact]
    public void A_status_lends_its_actions_and_a_fight_allowance_is_spent_for_good()
    {
        using var play = Start(Blueprint());
        var combat = play.CombatDriver!.Current!;
        Assert.Equal([Cup.value, Gate.value], combat.Actions.Select(a => a.value));
        Assert.True(combat.CanUse(Cup));
        Assert.Equal(1, ((ICombatView)combat).ActionUsesLeft(Cup));

        play.CombatDriver.UseAction(Cup, null);
        combat = play.CombatDriver.Current!;
        Assert.Equal(7, combat.HeroGuard);
        Assert.Equal(3, combat.HeroEnergy);
        Assert.DoesNotContain(combat.Steps, step => step.HasProblems);
        // Used, not played.
        Assert.Equal(0, combat.State.GetCardPlayTurnStats(combat.HeroId).CardsPlayedThisTurn);
        Assert.False(combat.CanUse(Cup));
        Assert.Equal(0, ((ICombatView)combat).ActionUsesLeft(Cup));

        // A second use is refused and changes nothing.
        play.CombatDriver.UseAction(Cup, null);
        combat = play.CombatDriver.Current!;
        Assert.Equal(7, combat.HeroGuard);
        Assert.True(combat.Steps[^1].HasProblems);

        // Still spent next turn: the allowance was the fight's.
        play.CombatDriver.EndTurn();
        combat = play.CombatDriver.Current!;
        Assert.True(combat.IsHeroTurn);
        Assert.False(combat.CanUse(Cup));
    }

    [Fact]
    public void A_turn_allowance_comes_back_the_next_turn_and_the_action_pays_its_cost()
    {
        using var play = Start(Blueprint());
        play.CombatDriver!.UseAction(Gate, null);
        var combat = play.CombatDriver.Current!;
        Assert.Equal(5, combat.HeroGuard);
        Assert.Equal(2, combat.HeroEnergy);
        Assert.False(combat.CanUse(Gate));
        Assert.Equal(0, ((ICombatView)combat).ActionUsesLeft(Gate));

        play.CombatDriver.EndTurn();
        combat = play.CombatDriver.Current!;
        Assert.True(combat.CanUse(Gate));
        Assert.Equal(1, ((ICombatView)combat).ActionUsesLeft(Gate));
    }

    [Fact]
    public void Without_the_status_the_action_is_not_the_heros()
    {
        using var play = Start(Blueprint(wearsTheCup: false));
        var combat = play.CombatDriver!.Current!;
        Assert.Empty(combat.Actions);
        Assert.False(combat.CanUse(Cup));
        play.CombatDriver.UseAction(Cup, null);
        Assert.Equal(0, play.CombatDriver.Current!.HeroGuard);
    }

    [Fact]
    public void A_spent_allowance_comes_back_from_a_save_still_spent()
    {
        var blueprint = Blueprint();
        string save;
        using (var play = Start(blueprint))
        {
            play.CombatDriver!.UseAction(Cup, null);
            save = play.SaveJson()!;
        }

        using var resumed = new RunPlayback(() => { });
        resumed.Resume(blueprint, RunSaveJson.FromJson(save), interactive: true);
        Assert.Null(resumed.Error);
        var back = resumed.CombatDriver!.Current!;
        Assert.Equal([Cup.value, Gate.value], back.Actions.Select(a => a.value));
        Assert.False(back.CanUse(Cup));
        Assert.True(back.CanUse(Gate));
    }

    [Fact]
    public void The_lent_action_and_its_limits_round_trip_through_the_card_data()
    {
        var card = Blueprint().Cards.Single(c => c.Id == Gate.value);
        var definition = card.ToBlueprint().Compile().Build();
        Assert.Equal(new StatusDefinitionId("the_cup"), definition.GrantedBy);
        Assert.Equal(1, definition.UsesPerTurn);
        Assert.Equal(0, definition.UsesPerCombat);
        var back = CardData.From(card.ToBlueprint());
        Assert.Equal("the_cup", back.GrantedBy);
        Assert.Equal(1, back.UsesPerTurn);
    }
}

using RogueDeck.Core.Combat;
using RogueDeck.Scenario.Authoring;

namespace RogueDeck.Scenario.Scripting;

// Builds a fresh CombatState from a CompiledScenario the same way for both the (one-shot) ScenarioRunner
// and the (stepwise) InteractiveCombat: add the hero + enemies, deal the hero's deck into the draw pile,
// and apply starting statuses through the real effect pipeline.
internal static class ScenarioCombatFactory
{
    public static CombatState Build(CompiledScenario compiled, string combatId, int randomSeed)
    {
        var combat = new CombatState(new CombatId(combatId), randomSeed)
        {
            CellExclusive = compiled.CellExclusive,
            SimultaneousTeamTurns = compiled.SimultaneousTeamTurns,
        };

        AddCombatant(combat, compiled.Hero, StandardCombatIds.PlayerTeam);
        // Fielded player-board units act right after the hero; enemies follow (positional combat P5c).
        foreach (var ally in compiled.Allies)
            AddCombatant(combat, ally, StandardCombatIds.PlayerTeam);
        foreach (var enemy in compiled.Enemies)
            AddCombatant(combat, enemy, StandardCombatIds.EnemyTeam);

        combat.SetActiveCombatant(compiled.Hero.CombatantId);

        // Deal each player-team combatant's own deck into its draw pile; the per-combatant turn-start automation
        // draws it into that combatant's hand (party deckbuilding A1). The hero and any fielded ally/party member
        // each play from their own deck; a deckless combatant (auto-acting board unit) simply gets no cards.
        DealDeck(combat, compiled.Hero);
        foreach (var ally in compiled.Allies)
            DealDeck(combat, ally);

        // A form (a card with a FormSheet) is never drawn: it waits in its keeper's form pile for the desk.
        RouteForms(combat, compiled.Registry, compiled.Hero.CombatantId);
        foreach (var ally in compiled.Allies)
            RouteForms(combat, compiled.Registry, ally.CombatantId);

        // Shuffle each player draw pile at combat start (opt-in; the run layer turns it on for real fights)
        // so the opening hand is randomized like a real deckbuilder, not the authored deck order. Seeded by
        // the combat's random seed, so replays reproduce the same shuffle.
        if (compiled.ShuffleDrawPileOnStart)
        {
            ShuffleDrawPile(combat, compiled.Hero.CombatantId);
            foreach (var ally in compiled.Allies)
                ShuffleDrawPile(combat, ally.CombatantId);
            // The form pile after the draw pile, so a fight without forms shuffles exactly as before.
            ShuffleFormPile(combat, compiled.Hero.CombatantId);
            foreach (var ally in compiled.Allies)
                ShuffleFormPile(combat, ally.CombatantId);
        }

        // Innate cards start in the opening hand: pull them to the top of each player deck's draw pile (the
        // opening draw takes from the top), preserving their relative order — AFTER any shuffle above.
        MoveInnateCardsToTop(combat, compiled.Registry, compiled.Hero.CombatantId);
        foreach (var ally in compiled.Allies)
            MoveInnateCardsToTop(combat, compiled.Registry, ally.CombatantId);

        // Apply starting statuses through the real pipeline so merge/stacking semantics are honoured.
        var queues = new CombatQueueProcessor();
        ApplyStartingStatuses(combat, compiled.Registry, queues, compiled.Hero);
        foreach (var ally in compiled.Allies)
            ApplyStartingStatuses(combat, compiled.Registry, queues, ally);
        foreach (var enemy in compiled.Enemies)
            ApplyStartingStatuses(combat, compiled.Registry, queues, enemy);

        // Install the hero's opening temporary rules (e.g. a consumable's "next combat starts with 20 block"): a
        // OneShot turnStarted program fires once at the hero's first turn start — after block's turn-start clear.
        InstallOpeningTemporaryRules(combat, compiled.Registry, queues, compiled.Hero);
        foreach (var ally in compiled.Allies)
            InstallOpeningTemporaryRules(combat, compiled.Registry, queues, ally);

        return combat;
    }

    // Deal a combatant's own deck into its draw pile (copy-by-copy). Deckless combatants add nothing.
    private static void DealDeck(CombatState combat, CombatantBlueprint blueprint)
    {
        if (blueprint.Deck.Count == 0)
            return;
        var zones = combat.GetCardZones(blueprint.CombatantId);
        foreach (var entry in blueprint.Deck)
            for (var copy = 0; copy < entry.Count; copy++)
                zones.AddCard(new CardInstance(
                    combat.CreateNextCardInstanceId(), entry.Card, blueprint.CombatantId, CardZone.DrawPile,
                    initialMarks: entry.Marks));
    }

    // Deterministically shuffle a combatant's draw pile (Fisher–Yates seeded by the combat's random seed),
    // advancing the random step so later draws differ. No-op for a 0/1-card pile.
    private static void ShuffleDrawPile(CombatState combat, CombatantId combatantId)
    {
        var zones = combat.GetCardZones(combatantId);
        if (zones.DrawPile.Count <= 1)
            return;
        var order = CombatRandom.CreateShuffledIndexes(zones.DrawPile.Count, combat.RandomSeed, combat.RandomStep);
        zones.ReorderDrawPile(order);
        combat.AdvanceRandomStep();
    }

    private static void RouteForms(CombatState combat, CombatDefinitionRegistry registry, CombatantId combatantId)
    {
        var zones = combat.GetCardZones(combatantId);
        var forms = zones.DrawPile
            .Where(card => registry.TryGetCard(card.DefinitionId, out var definition) && definition!.Form is not null)
            .Select(card => card.Id)
            .ToList();
        foreach (var form in forms)
            zones.MoveCardToZone(form, CardZone.FormPile);
    }

    // The form pile is shuffled like the draw pile (Fisher–Yates seeded by the combat's seed), advancing the step.
    private static void ShuffleFormPile(CombatState combat, CombatantId combatantId)
    {
        var zones = combat.GetCardZones(combatantId);
        if (zones.FormPile.Count <= 1)
            return;
        var order = CombatRandom.CreateShuffledIndexes(zones.FormPile.Count, combat.RandomSeed, combat.RandomStep);
        var cards = zones.FormPile.Select(c => c.Id).ToList();
        foreach (var index in order)
            zones.MoveCardToZone(cards[index], CardZone.FormPile);
        combat.AdvanceRandomStep();
    }

    // Reorder a combatant's draw pile so its innate-tagged cards sit on top, in their original relative order, so the
    // opening draw always includes them. Moving from last to first lands the first innate card at index 0.
    private static void MoveInnateCardsToTop(CombatState combat, CombatDefinitionRegistry registry, CombatantId combatantId)
    {
        var zones = combat.GetCardZones(combatantId);
        var innate = zones.DrawPile
            .Where(card => registry.TryGetCard(card.DefinitionId, out var definition)
                && definition!.Tags.Contains(StandardCombatIds.InnateTag))
            .Select(card => card.Id)
            .ToList();

        for (var i = innate.Count - 1; i >= 0; i--)
            zones.MoveCardToZone(innate[i], CardZone.DrawPile, ZonePlacement.Top);
    }

    private static void AddCombatant(CombatState combat, CombatantBlueprint blueprint, TeamId team)
    {
        // A null CurrentHealth means "full"; the run layer passes a value to carry a wounded hero's HP in.
        var startingHealth = Math.Clamp(
            blueprint.CurrentHealth ?? blueprint.MaxHealth, 1, blueprint.MaxHealth);

        combat.AddCombatant(new CombatantState(
            blueprint.CombatantId,
            new CombatantDefinitionId(blueprint.DefinitionId ?? blueprint.Id),
            blueprint.NameKey,
            team,
            new HealthState(startingHealth, blueprint.MaxHealth)));

        var combatant = combat.GetCombatant(blueprint.CombatantId);
        foreach (var resource in blueprint.Resources)
            combatant.AddResource(resource.Resource,
                new ValuePoolState(resource.Current, max: resource.Max, canExceedMax: resource.CanExceedMax));

        // Optional grid placement — null leaves the combatant unplaced (flat arena, unchanged behavior).
        if (blueprint.Position is { } position)
            combatant.SetPosition(position);
    }

    private static void InstallOpeningTemporaryRules(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CombatQueueProcessor queues,
        CombatantBlueprint hero)
    {
        if (hero.OpeningTemporaryRules.Count == 0)
            return;

        foreach (var spec in hero.OpeningTemporaryRules)
            combat.EnqueueEffect(new InstallTemporaryRuleEffectRequest(spec.Rule, spec.Lifetime));

        queues.ResolvePendingQueues(combat, registry);
    }

    private static void ApplyStartingStatuses(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CombatQueueProcessor queues,
        CombatantBlueprint blueprint)
    {
        if (blueprint.StartingStatuses.Count == 0)
            return;

        foreach (var status in blueprint.StartingStatuses)
            combat.EnqueueEffect(new ApplyStatusEffectRequest(
                blueprint.CombatantId,
                status.Status,
                Stacks: status.Stacks,
                DurationTurns: status.DurationTurns,
                Charges: status.Charges));

        queues.ResolvePendingQueues(combat, registry);
    }
}

// Collects every trace event into a list so a caller can slice [before..after] per step/action.
internal sealed class CollectingTraceListener : ICombatTraceListener
{
    public List<CombatTraceEvent> Events { get; } = new();

    public void OnTrace(CombatTraceEvent evt) => Events.Add(evt);
}

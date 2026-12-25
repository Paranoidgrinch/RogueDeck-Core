using System.Runtime.ExceptionServices;
namespace RogueDeck.Run;

// Builds the initial RunState a blueprint describes: health + resources from its RunStart, and the starting deck.
// Centralises what the sandbox previously did inline (and duplicated between interactive play and headless
// balancing) with a hard-coded HealthState(30, 40) and an empty inventory — the opening is now data (RunStart).
public static class RunSetup
{
    // characterId selects a starting character from the blueprint's roster (character selection); null / an unknown
    // id / no roster falls back to the first roster character or the single Start, so existing single-character
    // callers are unchanged. The caller resolves the pick (a UI presents blueprint.Characters and passes the id).
    //
    // party: the characters in seat order (multiplayer). More than one builds the party from the roster
    // (RunBlueprint.PartyStart) and the first seat is the run's character; null or one seat is a solo run.
    public static RunState CreateInitialRun(
        this RunBlueprint blueprint, RunId id, int randomSeed = 1, string? characterId = null,
        string? mapGenerator = null, IReadOnlyList<string>? party = null,
        Func<int, IReadOnlyList<RunActPlan>>? actPlan = null)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        if (party is { Count: > 0 })
            characterId = party[0];
        var start = party is { Count: > 1 } ? blueprint.PartyStart(party) : blueprint.ResolveStart(characterId);

        // When the blueprint declares generation rules, build a fresh map per run from those rules + the seed +
        // the starting loadout strength (so difficulty tracks the deck); otherwise use the authored map. The loadout
        // is persisted on the run so Resume rebuilds the identical map.
        var startingLoadout = new BalanceCalculator(blueprint.Balance, blueprint.Encounters)
            .LoadoutStrength(start, blueprint.Deck, characterId);
        // `actPlan` lets a caller that builds the same run again and again (the replay session) hand in the plan it
        // kept, by loadout: the generation is deterministic in (seed, loadout, generator), and a run never changes a
        // map in place.
        var acts = actPlan?.Invoke(startingLoadout) ?? blueprint.BuildActPlan(randomSeed, startingLoadout, mapGenerator);

        var run = new RunState(
            id, new Core.Combat.HealthState(start.StartingHealth, start.MaxHealth), acts[0].Map, randomSeed);
        run.SetActPlan(acts);
        if (blueprint.MapGeneration is not null)
            run.SetGeneratedMapLoadout(startingLoadout);

        // WHICH GENERATOR THIS RUN BELONGS TO, for as long as it lives. A BnB map is regenerated on every resume
        // rather than saved, so a choice that lived only in the menu would hand a resumed run a different map
        // (plan §4b). Recorded only when something was actually chosen, so a run on the default re-saves exactly
        // as it always did.
        if (mapGenerator is not null)
            run.SetGeneratedMapGenerator(mapGenerator);

        // THE CHARACTER PLAYED, by the same fallback ResolveStart uses: the pick when it is on the roster, the
        // roster's first otherwise, none when there is no roster at all.
        run.SetCharacter(blueprint.Characters.FirstOrDefault(c => c.Id == characterId)?.Id
            ?? blueprint.Characters.FirstOrDefault()?.Id);

        // The chosen character's own deck, or the blueprint's shared deck when the character declares none.
        var deck = start.Deck.Count > 0 ? start.Deck : blueprint.Deck;
        foreach (var card in deck)
            run.AddDeckCard(card);

        foreach (var (resource, amount) in start.Resources)
            run.SetResource(new RunResourceId(resource), amount);

        run.SetStartingRelics(start.StartingRelics);
        run.SetCombatActions(start.CombatActions);
        run.SetCombatStatuses(start.CombatStatuses);
        run.SetStartingConsumables(start.StartingConsumables);

        // Seed the persistent board roster (P5c). Absent ⇒ a single-hero run, exactly as before.
        foreach (var unit in start.StartingUnits)
            run.AddUnit(unit);

        // Seed additional party members besides the hero (party deckbuilding B1c) — each with its own HP, deck, and
        // resources. Absent (the default) ⇒ a single-hero run.
        foreach (var data in start.StartingParty)
        {
            var member = run.AddPartyMember(
                new Core.Combat.HealthState(data.StartingHealth ?? data.MaxHealth, data.MaxHealth),
                data.DisplayNameKey, new Core.Combat.CombatantDefinitionId(data.DefinitionId));
            member.SetCharacter(data.CharacterId, data.CombatActions, data.CombatStatuses);
            foreach (var card in data.Deck)
                run.AddDeckCardTo(member, new Core.Combat.CardDefinitionId(card));
            foreach (var (resource, amount) in data.Resources)
                member.SetResource(new RunResourceId(resource), amount);
            // Starting relics/consumables are granted per member by the runner once content is attached (B3b).
            member.SetStartingContent(data.StartingRelics, data.StartingConsumables);
        }

        return run;
    }

    // The map a run uses: a freshly generated one when the blueprint declares MapGeneration (per-run variety, its
    // per-path minimums guaranteed and its fights balanced against `startingLoadout`), else the authored Map as-is.
    // Deterministic from `seed` + `startingLoadout`, so Resume rebuilds the identical map (RunPlayback.Resume passes
    // the saved seed + RunSaveData.MapGenerationLoadout). Non-combat nodes are realized from MapGenerationSpec.NodeRefs.
    public static RunMap BuildRunMap(
        this RunBlueprint blueprint, int seed, int startingLoadout, string? mapGenerator = null) =>
        Generate(
            blueprint, blueprint.MapGeneration, blueprint.StrategicMapGeneration, blueprint.Map, seed,
            startingLoadout, mapGenerator);

    // The whole run's acts, laid out at once. Doing it up front rather than act by act is what keeps a resumed
    // run identical: every act's map is a pure function of the seed and the starting loadout, both of which the
    // save carries, so act four is as reproducible as act one.
    //
    // No acts declared ⇒ one unnamed act around the blueprint's own map, which is every blueprint written
    // before acts existed.
    public static IReadOnlyList<RunActPlan> BuildActPlan(
        this RunBlueprint blueprint, int seed, int startingLoadout, string? mapGenerator = null)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        if (blueprint.Acts is not { Count: > 0 } acts)
            return [new RunActPlan(string.Empty, blueprint.BuildRunMap(seed, startingLoadout, mapGenerator))];

        // THE ACTS ARE DRAWN SIDE BY SIDE: each has its own seed and nothing it writes to is shared, so the plan is
        // the same whoever finishes first — and starting a run waits for the slowest act instead of for all of them.
        // A failed act is reported as it would be one after another: the first one's own exception.
        var plan = new RunActPlan[acts.Count];
        var failed = new ExceptionDispatchInfo?[acts.Count];
        if (OperatingSystem.IsBrowser() || acts.Count == 1)
            for (var index = 0; index < acts.Count; index++)
                Draw(index);
        else
            Parallel.For(0, acts.Count, Draw);
        foreach (var failure in failed)
            failure?.Throw();
        return plan;

        void Draw(int index)
        {
            try
            {
                plan[index] = DrawAct(blueprint, acts[index], index, seed, startingLoadout, mapGenerator);
            }
            catch (Exception ex)
            {
                failed[index] = ExceptionDispatchInfo.Capture(ex);
            }
        }
    }

    private static RunActPlan DrawAct(
        RunBlueprint blueprint, RunAct act, int index, int seed, int startingLoadout, string? mapGenerator)
    {
        // THE TWO SPECS ARE ONE ACT'S DESCRIPTION AND THEY FALL BACK TOGETHER. An act that brings its own
        // map rules brings BOTH halves of them or neither: taking the content from the act and the shape
        // from the blueprint pairs one act's rooms with another act's length, which is how a gauntlet of
        // three bosses came to be generated as a twenty-three-row city and then asked for a treasure it has
        // no treasure room for. Only an act that declares no rules at all reads the blueprint's.
        var content = act.MapGeneration ?? blueprint.MapGeneration;
        var strategic = act.MapGeneration is null
            ? blueprint.StrategicMapGeneration
            : act.StrategicMapGeneration;

        return new RunActPlan(act.Id, Generate(
            blueprint,
            content,
            strategic,
            act.Map ?? blueprint.Map,
            // Each act draws from its own seed, so two acts that share one generation spec are still two
            // different maps rather than the same walk twice.
            seed + index * ActSeedStride,
            startingLoadout,
            mapGenerator), act.Opening);
    }

    private const int ActSeedStride = 7919;

    // WHICH GENERATOR DRAWS THIS ACT. The rule-based one unless the run was started on the strategic one AND the
    // act actually has strategic rules to be drawn by: a game that never authored them keeps working, and a run
    // started on a generator an act cannot honour gets the act it can have rather than an exception in the middle
    // of a playthrough. Either way the CONTENT comes from the same MapGenerationSpec, which is why a strategic
    // act without one is not a thing that can exist (see RunAct).
    private static RunMap Generate(
        RunBlueprint blueprint,
        MapGenerationSpec? spec,
        StrategicActSpec? strategic,
        RunMap authored,
        int seed,
        int startingLoadout,
        string? mapGenerator)
    {
        if (spec is null)
            return authored;

        var balance = new BalanceCalculator(blueprint.Balance, blueprint.Encounters);
        NodeContent Realize(MapNodeKind kind, MapCoord _, EncounterId? encounter, string? nodeRef) =>
            MapNodeRealizer.Realize(spec, kind, encounter, nodeRef);

        if (MapGenerators.IsStrategic(mapGenerator) && strategic is not null)
        {
            var act = StrategicMapGenerator.Generate(strategic, seed);
            return StrategicMapRealizer.Realize(act, spec, startingLoadout, balance, Realize).Map;
        }

        return RuleBasedMapGenerator.Generate(spec, seed, startingLoadout, balance, Realize).Map;
    }
}

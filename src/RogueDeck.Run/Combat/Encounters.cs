using System.Text.Json;
using RogueDeck.Core.Combat;
using RogueDeck.Scenario.Authoring;
using RogueDeck.Scenario.Scripting;

namespace RogueDeck.Run;

// A cross-combatant triggered effect scoped to ONE encounter: an event name + a serialized effect program.
// Registered into that encounter's combat registry only (unlike status triggers, which are global-but-bearer-
// gated). This is how an enemy passive reacts to a PLAYER action (e.g. "when you play a card, the Scribe gains
// block") — the program self-gates and targets via selectors; there is no bearer-has-status filter. The program
// is stored as CombatJson (same shape as StatusTriggerData.Program) and rebuilt at content-build time.
public sealed record EncounterTriggerData(string Event, JsonElement Program);

// Data-defined combats (R7b). A combat node can carry an EncounterRef (pure data) instead of a hand-authored
// Func<RunState, Playthrough>. The shared combat definitions (cards, enemy actions, statuses) are authored
// ONCE in a CombatContentLibrary; an EncounterDefinition then just names a roster of enemies (by referencing
// those definitions) and the hero's combat resources. The bridge assembles the fight from library + encounter
// + run projection (deck/relics/modifiers), so the run designer composes fights from ids, not code.

// A combat node payload that references an encounter by id (resolved via the resolver's EncounterCatalog).
// Optionally carries the fight's victory reward AS DATA (reward.fixed / reward.pool) — offered by the
// combat resolver on a win exactly like CombatNodePayload's, so data-authored games get post-fight
// gold/card/relic rewards without a code payload.
public sealed record EncounterRef(
    EncounterId Id,
    IRewardSource? VictoryReward = null,
    RewardId? VictoryRewardId = null,
    int VictoryRewardPickCount = 1,
    // Every offer of the victory reward is GRANTED, not offered: "the spoils" are no question — the purse is paid
    // and the card and relic rewards inside them ask their own (playtest feedback 2, C1: one screen fewer after
    // every fight). Default false stays out of the wire format.
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool VictoryRewardGranted = false) : IRunNodePayload;

// The shared, authored-once combat content: the definitions every encounter draws its cards / enemy actions /
// statuses from. This is the one place combat behaviour (EffectPrograms) is authored; encounters reference it.
public sealed class CombatContentLibrary
{
    public IReadOnlyList<CardBlueprint> Cards { get; }
    public IReadOnlyList<EnemyActionBlueprint> EnemyActions { get; }
    public IReadOnlyList<StatusBlueprint> Statuses { get; }

    // Triggered-effect programs (e.g. a custom status' triggers) to register into every fight so they fire.
    public IReadOnlyList<ITriggeredEffectDefinition> TriggeredPrograms { get; }

    // Status interceptors (death-prevention, debuff-block) to register into every fight.
    public IReadOnlyList<IPreDownInterceptor> PreDownInterceptors { get; }
    public IReadOnlyList<IStatusApplicationInterceptor> StatusApplicationInterceptors { get; }

    // Run-global hero combat resources (energy-like pools) and their per-turn refills, added to every fight's hero
    // (unless an encounter already defines that resource id). Empty for runs with no custom combat resources.
    public IReadOnlyList<ResourceSpec> HeroResources { get; }
    public IReadOnlyList<ResourceRefillSpec> HeroResourceRefills { get; }

    // The wand rules every fight is built with; null ⇒ no wands in this game.
    public WandRules? Wand { get; init; }

    // The broom rules every fight is built with; null ⇒ no brooms in this game.
    public BroomRules? Brooms { get; init; }

    // The desk rules every fight is built with; null ⇒ no forms in this game.
    public FormRules? Forms { get; init; }

    public CombatContentLibrary(
        IReadOnlyList<CardBlueprint>? cards = null,
        IReadOnlyList<EnemyActionBlueprint>? enemyActions = null,
        IReadOnlyList<StatusBlueprint>? statuses = null,
        IReadOnlyList<ITriggeredEffectDefinition>? triggeredPrograms = null,
        IReadOnlyList<IPreDownInterceptor>? preDownInterceptors = null,
        IReadOnlyList<IStatusApplicationInterceptor>? statusApplicationInterceptors = null,
        IReadOnlyList<ResourceSpec>? heroResources = null,
        IReadOnlyList<ResourceRefillSpec>? heroResourceRefills = null)
    {
        Cards = cards ?? Array.Empty<CardBlueprint>();
        EnemyActions = enemyActions ?? Array.Empty<EnemyActionBlueprint>();
        Statuses = statuses ?? Array.Empty<StatusBlueprint>();
        TriggeredPrograms = triggeredPrograms ?? Array.Empty<ITriggeredEffectDefinition>();
        PreDownInterceptors = preDownInterceptors ?? Array.Empty<IPreDownInterceptor>();
        StatusApplicationInterceptors = statusApplicationInterceptors ?? Array.Empty<IStatusApplicationInterceptor>();
        HeroResources = heroResources ?? Array.Empty<ResourceSpec>();
        HeroResourceRefills = heroResourceRefills ?? Array.Empty<ResourceRefillSpec>();
    }
}

// One enemy in an encounter — data referencing action definitions from the library. DisplayName is an optional
// human-readable label for UIs/logs; Id remains the stable slug the fight is keyed on.
public sealed record EncounterEnemy(
    string Id,
    int MaxHealth,
    IReadOnlyList<EnemyActionDefinitionId> Actions,
    IReadOnlyList<StartingStatusSpec>? StartingStatuses = null,
    string? DisplayName = null,
    // Optional starting cell on the 2D combat grid; null = unplaced (flat arena). Round-trips via RunJson.
    CombatPosition? Position = null,
    // State-conditional intent rules (#1). Empty/null ⇒ the enemy cycles Actions by round, as before.
    IReadOnlyList<EnemyIntentRule>? IntentRules = null);

// A combat as data: the enemy roster plus the hero's combat resources / starting statuses. The hero's HP and
// deck come from the run (projected by the bridge), so an encounter is reusable across runs.
public sealed class EncounterDefinition
{
    public EncounterId Id { get; }
    public IReadOnlyList<EncounterEnemy> Enemies { get; }
    public IReadOnlyList<ResourceSpec> HeroResources { get; }
    public IReadOnlyList<StartingStatusSpec> HeroStartingStatuses { get; }

    // Optional human-readable name for the hero in this fight (UIs/logs); the combat identity stays "hero".
    public string? HeroDisplayName { get; }

    // Cards each player-side combatant draws at its turn start in this fight; null = the engine default (5).
    public int? CardsDrawnPerTurn { get; }

    // Cross-combatant triggered effects active only in this encounter's combat — the substrate for enemy
    // passives that react to PLAYER actions (see EncounterTriggerData). Serialized as data; rebuilt into live
    // triggered-effect definitions at content-build time and registered by EncounterCatalog.Build.
    public IReadOnlyList<EncounterTriggerData> TriggeredEffects { get; }

    public EncounterDefinition(
        EncounterId id,
        IReadOnlyList<EncounterEnemy> enemies,
        IReadOnlyList<ResourceSpec>? heroResources = null,
        IReadOnlyList<StartingStatusSpec>? heroStartingStatuses = null,
        string? heroDisplayName = null,
        int? cardsDrawnPerTurn = null,
        IReadOnlyList<EncounterTriggerData>? triggeredEffects = null)
    {
        if (enemies is null || enemies.Count == 0)
            throw new ArgumentException("An encounter needs at least one enemy.", nameof(enemies));
        if (cardsDrawnPerTurn is < 0)
            throw new ArgumentOutOfRangeException(nameof(cardsDrawnPerTurn), "Cards drawn per turn cannot be negative.");
        Id = id;
        Enemies = enemies;
        HeroResources = heroResources ?? Array.Empty<ResourceSpec>();
        HeroStartingStatuses = heroStartingStatuses ?? Array.Empty<StartingStatusSpec>();
        HeroDisplayName = heroDisplayName;
        CardsDrawnPerTurn = cardsDrawnPerTurn;
        TriggeredEffects = triggeredEffects ?? Array.Empty<EncounterTriggerData>();
    }
}

// Resolves an EncounterId to a Playthrough by assembling the library definitions, the encounter roster, and
// the run's hero projection. The deck, relic combat contributions and pending modifiers are applied afterwards
// by the resolver's ApplyRunProjection.
public sealed class EncounterCatalog
{
    private readonly CombatContentLibrary _library;
    private readonly IReadOnlyDictionary<EncounterId, EncounterDefinition> _encounters;
    private readonly HashSet<CardDefinitionId> _cardIds;
    // Live per-encounter triggered effects (rebuilt from EncounterDefinition.TriggeredEffects by the content
    // builder). Keyed by encounter id; registered into that encounter's combat in Build. Empty when unused.
    private readonly IReadOnlyDictionary<EncounterId, IReadOnlyList<ITriggeredEffectDefinition>> _encounterTriggers;

    // The shared content compiled ONCE and handed to every fight this catalog builds (see
    // CompiledCombatLibrary). Keyed by the per-turn draw count, because that number is baked into the standard
    // package's draw handler and an encounter may set its own; in practice a game uses one or two.
    private readonly Dictionary<int, CompiledCombatLibrary> _compiledLibraries = new();
    private readonly object _compileGate = new();

    // How a party's fights scale (BalanceManifest.PartyEnemyHealthPerExtraMember); null leaves them as authored.
    private readonly BalanceManifest? _balance;

    public EncounterCatalog(
        CombatContentLibrary library,
        IEnumerable<EncounterDefinition> encounters,
        IReadOnlyDictionary<EncounterId, IReadOnlyList<ITriggeredEffectDefinition>>? encounterTriggers = null,
        BalanceManifest? balance = null)
    {
        _balance = balance;
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(encounters);
        _library = library;
        _encounters = encounters.ToDictionary(encounter => encounter.Id);
        _cardIds = library.Cards.Select(card => new CardDefinitionId(card.Id)).ToHashSet();
        _encounterTriggers = encounterTriggers
            ?? new Dictionary<EncounterId, IReadOnlyList<ITriggeredEffectDefinition>>();
    }

    public bool Contains(EncounterId id) => _encounters.ContainsKey(id);

    // Whether the shared library defines this card — the deck projection asks this to decide if an upgraded
    // copy has a real "<id>+" combat definition to fight as.
    public bool HasCard(CardDefinitionId id) => _cardIds.Contains(id);

    public IEnumerable<EncounterId> Ids => _encounters.Keys;

    public Playthrough Build(EncounterId id, RunState run, int randomSeed)
    {
        if (!_encounters.TryGetValue(id, out var encounter))
            throw new InvalidOperationException($"No encounter registered with id '{id}'.");

        var blueprint = new ScenarioBlueprint();
        if (_balance?.PartyEnemyTargeting is { } aim
            && Enum.TryParse<PartyEnemyTargeting>(aim, ignoreCase: true, out var targeting))
            blueprint.PartyTargeting = targeting;
        // The encounter's authored per-turn draw count (null keeps the blueprint's engine default).
        if (encounter.CardsDrawnPerTurn is { } cardsDrawnPerTurn)
            blueprint.CardsDrawnPerTurn = cardsDrawnPerTurn;
        // The shared definitions are not copied onto this blueprint and compiled again for this one fight:
        // they are compiled once per catalog and named here. What stays on the blueprint below is what is
        // genuinely this fight's own. (The instances were shared across fights before this too — the library
        // is read-only during Compile — so what changed is the repetition, not the sharing.)
        blueprint.Library = CompiledLibrary(blueprint.CardsDrawnPerTurn);
        // Encounter-scoped cross-combatant triggers (enemy passives reacting to player actions), this fight only.
        if (_encounterTriggers.TryGetValue(id, out var encounterTriggers))
            foreach (var trigger in encounterTriggers) blueprint.TriggeredPrograms.Add(trigger);

        // Hero shell: HP from the run; resources / starting statuses from the encounter; deck projected later.
        blueprint.Hero = new HeroBlueprint("hero")
        {
            MaxHealth = run.Health.Max,
            CurrentHealth = run.Health.Current,
        };
        foreach (var resource in encounter.HeroResources) blueprint.Hero.Resources.Add(resource);
        blueprint.Hero.Actions.AddRange(run.CombatActions);
        foreach (var status in encounter.HeroStartingStatuses) blueprint.Hero.StartingStatuses.Add(status);
        // …and the character's own, which it brings into every fight.
        foreach (var status in run.CombatStatuses) blueprint.Hero.StartingStatuses.Add(status);

        // Run-global combat resources: add each to the hero unless the encounter already defines that id, and
        // install its per-turn refill (energy-like). This is how a designer's custom combat resource reaches every fight.
        var heroResourceIds = encounter.HeroResources.Select(r => r.Resource).ToHashSet();
        foreach (var resource in _library.HeroResources)
            if (heroResourceIds.Add(resource.Resource))
                blueprint.Hero.Resources.Add(resource);

        foreach (var spec in encounter.Enemies)
        {
            var health = _balance?.PartyEnemyHealth(spec.MaxHealth, run.Party.Count) ?? spec.MaxHealth;
            var enemy = new EnemyBlueprint(spec.Id) { MaxHealth = health, Position = spec.Position };
            foreach (var action in spec.Actions) enemy.Actions.Add(action);
            if (spec.StartingStatuses is { } statuses)
                foreach (var status in statuses) enemy.StartingStatuses.Add(status);
            if (spec.IntentRules is { } rules)
                foreach (var rule in rules) enemy.IntentRules.Add(rule);
            blueprint.Enemies.Add(enemy);
        }

        return new Playthrough(blueprint, new ScenarioScript().Build(), combatId: id.Value, randomSeed: randomSeed);
    }

    // Compile the shared content the first time a fight with this draw count asks for it, then hand the same
    // library to every later fight. Nothing run-dependent goes in here — no deck, no relic, no hero — so there
    // is no key to get wrong: this is the AUTHORED content, which is the same in every fight of the game.
    private CompiledCombatLibrary CompiledLibrary(int cardsDrawnPerTurn)
    {
        lock (_compileGate)
        {
            if (_compiledLibraries.TryGetValue(cardsDrawnPerTurn, out var compiled))
                return compiled;

            compiled = CompiledCombatLibrary.Compile(
                cardsDrawnPerTurn,
                statuses: _library.Statuses,
                cards: _library.Cards,
                enemyActions: _library.EnemyActions,
                triggeredPrograms: _library.TriggeredPrograms,
                preDownInterceptors: _library.PreDownInterceptors,
                statusApplicationInterceptors: _library.StatusApplicationInterceptors,
                turnStartResourceRefills: _library.HeroResourceRefills,
                wand: _library.Wand,
                brooms: _library.Brooms,
                forms: _library.Forms);
            _compiledLibraries[cardsDrawnPerTurn] = compiled;
            return compiled;
        }
    }
}

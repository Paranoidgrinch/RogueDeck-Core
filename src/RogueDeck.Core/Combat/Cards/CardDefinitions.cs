using System.Collections.Immutable;

namespace RogueDeck.Core.Combat;

public sealed record ResourceCost(
    ResourceId ResourceId,
    int Amount);

// Immutable runtime card definition. Construct one through CardDefinitionBuilder and call
// Build(); combat code only ever sees the sealed, read-only result.
public sealed class CardDefinition
{
    public CardDefinitionId Id { get; }
    public PackageId PackageId { get; }
    public string DisplayNameKey { get; }
    public string DescriptionKey { get; }

    public IReadOnlyList<ResourceCost> Costs { get; }
    public IReadOnlyList<ICombatEffectRecipe<CardPlayContext>> Effects { get; }
    public IReadOnlyList<TagId> Tags { get; }

    public EffectProgram<CardPlayContext>? Program { get; }

    // Per-card LIFECYCLE programs (fire while the card sits in a zone, e.g. TurnEndInHand for Burn/Decay) — distinct
    // from the on-play Program. Empty for an ordinary card.
    public IReadOnlyDictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>> LifecyclePrograms { get; }

    public bool RetainInHandOnTurnEnd { get; }

    public CardZone TurnEndHandDestinationZone { get; }

    public CardZone PlayedCardDestinationZone { get; }

    // A QUEUED card is played now and resolves later: playing it pays its cost, locks its target and counts as
    // a play for everything watching, but its program does not run — the card waits in the Queue until a
    // resolution window comes round. False for every ordinary card.
    public bool QueueOnPlay { get; }

    // AN ACTION, NOT A CARD: a character's own move that is used rather than played (a cauldron's BREW, "put a
    // card in the pot"). It never sits in a zone — it is used by definition — and using it is not playing a card:
    // no CardPlayed, no CardCostPaid, nothing that counts cards played. Cost, target and program work exactly as
    // a card's. False for every card.
    public bool IsAction { get; init; }

    // AN ACTION LENT BY A STATUS (a relic's "once a fight, you may…"): its user may use it only while wearing this
    // status, and it is that user's action without being one of the character's own. Null for every card and for
    // a character's own actions.
    public StatusDefinitionId? GrantedBy { get; init; }

    // HOW OFTEN AN ACTION MAY BE USED: in one fight, and in one turn (ActionUses). 0 = no limit, which is every card
    // and every action written before the limits existed.
    public int UsesPerCombat { get; init; }
    public int UsesPerTurn { get; init; }

    // WHEN IT MAY BE PLAYED OR USED at all ("only while the pot is full"). Evaluated against the play's own
    // context before anything is paid; null ⇒ always.
    public ICombatExpression<CardPlayContext, bool>? PlayCondition { get; init; }

    // WHAT THIS CARD DOES IN A WAND (WandImprint) — its second mode, read when a wand holding it is cast. Null for
    // every card that cannot be inscribed.
    public WandImprint? Wand { get; init; }

    // A FORM (FormSheet): filled in at its keeper's desk rather than played. The fight deals it into the form pile,
    // never the draw pile. Null for every ordinary card.
    public FormSheet? Form { get; init; }

    internal CardDefinition(
        CardDefinitionId id,
        PackageId packageId,
        string displayNameKey,
        string descriptionKey,
        ImmutableArray<ResourceCost> costs,
        ImmutableArray<ICombatEffectRecipe<CardPlayContext>> effects,
        ImmutableArray<TagId> tags,
        EffectProgram<CardPlayContext>? program,
        bool retainInHandOnTurnEnd,
        CardZone turnEndHandDestinationZone,
        CardZone playedCardDestinationZone,
        IReadOnlyDictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>>? lifecyclePrograms = null,
        bool queueOnPlay = false)
    {
        Id = id;
        PackageId = packageId;
        DisplayNameKey = displayNameKey;
        DescriptionKey = descriptionKey;
        Costs = costs;
        Effects = effects;
        Tags = tags;
        Program = program;
        LifecyclePrograms = lifecyclePrograms
            ?? ImmutableDictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>>.Empty;
        RetainInHandOnTurnEnd = retainInHandOnTurnEnd;
        TurnEndHandDestinationZone = turnEndHandDestinationZone;
        PlayedCardDestinationZone = playedCardDestinationZone;
        QueueOnPlay = queueOnPlay;
    }
}

// Mutable construction surface for a card definition. Populate the lists/properties, then call
// Build() to validate and produce an immutable CardDefinition. Build() is idempotent: the first
// call validates and caches the result, later calls return the same instance.
public sealed class CardDefinitionBuilder
{
    private CardDefinition? _built;

    public CardDefinitionId Id { get; }
    public PackageId PackageId { get; }
    public string DisplayNameKey { get; }
    public string DescriptionKey { get; }

    public List<ResourceCost> Costs { get; } = new();
    public List<ICombatEffectRecipe<CardPlayContext>> Effects { get; } = new();
    public List<TagId> Tags { get; } = new();

    public EffectProgram<CardPlayContext>? Program { get; set; }

    // Per-card lifecycle programs (e.g. TurnEndInHand). Populate before Build(); empty for an ordinary card.
    public Dictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>> LifecyclePrograms { get; } = new();

    public bool RetainInHandOnTurnEnd { get; set; } = false;

    public CardZone TurnEndHandDestinationZone { get; set; } = CardZone.DiscardPile;

    public CardZone PlayedCardDestinationZone { get; set; } = CardZone.DiscardPile;

    // "Queue: …" — the card is played now and resolves at the next resolution window.
    public bool QueueOnPlay { get; set; } = false;

    // A character action rather than a card (see CardDefinition.IsAction), and when it may be played/used.
    public bool IsAction { get; set; }
    public StatusDefinitionId? GrantedBy { get; set; }
    public int UsesPerCombat { get; set; }
    public int UsesPerTurn { get; set; }
    public ICombatExpression<CardPlayContext, bool>? PlayCondition { get; set; }
    public WandImprint? Wand { get; set; }
    public FormSheet? Form { get; set; }

    public CardDefinitionBuilder(
        CardDefinitionId id,
        PackageId packageId,
        string displayNameKey,
        string descriptionKey)
    {
        Id = id;
        PackageId = packageId;
        DisplayNameKey = displayNameKey;
        DescriptionKey = descriptionKey;
    }

    public CardDefinition Build()
    {
        if (_built is not null)
            return _built;

        if (string.IsNullOrEmpty(Id.value))
            throw new InvalidOperationException("Card definition ID cannot be empty.");

        for (var i = 0; i < Effects.Count; i++)
        {
            if (Effects[i] is null)
                throw new InvalidOperationException(
                    $"Card definition '{Id}' has a null recipe at Effects[{i}].");
        }

        var program = Program;
        if (program is { } p && p.Id.Value == "(unnamed)")
            program = p.WithId(new EffectProgramId($"card:{Id.value}:on-play"));

        _built = new CardDefinition(
            Id,
            PackageId,
            DisplayNameKey,
            DescriptionKey,
            Costs.ToImmutableArray(),
            Effects.ToImmutableArray(),
            Tags.ToImmutableArray(),
            program,
            RetainInHandOnTurnEnd,
            TurnEndHandDestinationZone,
            PlayedCardDestinationZone,
            LifecyclePrograms.Count == 0
                ? null
                : LifecyclePrograms.ToImmutableDictionary(),
            QueueOnPlay)
        {
            IsAction = IsAction,
            GrantedBy = GrantedBy,
            UsesPerCombat = UsesPerCombat,
            UsesPerTurn = UsesPerTurn,
            PlayCondition = PlayCondition,
            Wand = Wand,
            Form = Form,
        };

        return _built;
    }
}

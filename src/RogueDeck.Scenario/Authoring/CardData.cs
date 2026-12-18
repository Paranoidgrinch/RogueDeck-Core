using RogueDeck.Core.Combat;

namespace RogueDeck.Scenario.Authoring;

// The serializable authoring shape of a card — the combat counterpart of the run engine's RunBlueprint. It is a
// flat record of init-only properties (which System.Text.Json round-trips cleanly, unlike CardBlueprint's
// fluent get-only collections). Its on-play Program serializes through the CardPlayContext converters and its
// LifecyclePrograms through the CardLifecycleContext converters — both are registered by RunJson.CreateOptions (the
// production path for a card carried by a run blueprint); the single-context CombatJson.CreateOptions<CardPlayContext>
// covers only lifecycle-free cards. Map to/from the authoring CardBlueprint with From/ToBlueprint.
public sealed record CardData
{
    public required string Id { get; init; }
    public string PackageId { get; init; } = "scenario";
    public string? NameKey { get; init; }
    public string? DescriptionKey { get; init; }
    public IReadOnlyList<ResourceCost> Costs { get; init; } = [];
    public IReadOnlyList<TagId> Tags { get; init; } = [];
    public EffectProgram<CardPlayContext>? Program { get; init; }

    // Per-card lifecycle programs (e.g. TurnEndInHand for a burn/curse). Serializes through the same CombatJson
    // context converters as Program (registered for CardLifecycleContext). Empty for an ordinary card.
    public IReadOnlyDictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>> LifecyclePrograms { get; init; }
        = new Dictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>>();

    public bool RetainInHandOnTurnEnd { get; init; }
    public CardZone TurnEndHandDestinationZone { get; init; } = CardZone.DiscardPile;
    public CardZone PlayedCardDestinationZone { get; init; } = CardZone.DiscardPile;

    // "Queue: …" — playing the card pays its cost and locks its target now, but its effect waits in the Queue
    // until the next resolution window. False for every ordinary card, and false is kept out of the wire
    // format so documents written before the Queue existed round-trip byte-identically.
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool QueueOnPlay { get; init; }

    // A character ACTION rather than a card (CardDefinition.IsAction), and when it may be played/used. Both kept
    // out of the wire format when unset, so every document written before them round-trips byte-identically.
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAction { get; init; }

    // An action a status lends its wearer (CardDefinition.GrantedBy), and how often an action may be used in a
    // fight and in a turn (0 = no limit). All three kept out of the wire format when unset.
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GrantedBy { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int UsesPerCombat { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int UsesPerTurn { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ICombatExpression<CardPlayContext, bool>? PlayCondition { get; init; }

    // What the card does in a wand (CardDefinition.Wand). Absent from the wire when unset, so every card without one
    // round-trips byte-identically.
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WandImprint? Wand { get; init; }

    // A form's sheet (CardDefinition.Form). Absent from the wire when unset, so every other card round-trips
    // byte-identically.
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FormSheet? Form { get; init; }

    public static CardData From(CardBlueprint card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return new CardData
        {
            Id = card.Id,
            PackageId = card.PackageId,
            NameKey = card.NameKey,
            DescriptionKey = card.DescriptionKey,
            Costs = card.Costs.ToArray(),
            Tags = card.Tags.ToArray(),
            Program = card.Program,
            LifecyclePrograms = new Dictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>>(card.LifecyclePrograms),
            RetainInHandOnTurnEnd = card.RetainInHandOnTurnEnd,
            TurnEndHandDestinationZone = card.TurnEndHandDestinationZone,
            PlayedCardDestinationZone = card.PlayedCardDestinationZone,
            QueueOnPlay = card.QueueOnPlay,
            IsAction = card.IsAction,
            GrantedBy = card.GrantedBy,
            UsesPerCombat = card.UsesPerCombat,
            UsesPerTurn = card.UsesPerTurn,
            PlayCondition = card.PlayCondition,
            Wand = card.Wand,
            Form = card.Form,
        };
    }

    public CardBlueprint ToBlueprint()
    {
        var card = new CardBlueprint(Id)
        {
            PackageId = PackageId,
            NameKey = NameKey ?? $"card.{Id}.name",
            DescriptionKey = DescriptionKey ?? $"card.{Id}.desc",
            Program = Program,
            LifecyclePrograms = new Dictionary<CardLifecycleTrigger, EffectProgram<CardLifecycleContext>>(LifecyclePrograms),
            RetainInHandOnTurnEnd = RetainInHandOnTurnEnd,
            TurnEndHandDestinationZone = TurnEndHandDestinationZone,
            PlayedCardDestinationZone = PlayedCardDestinationZone,
            QueueOnPlay = QueueOnPlay,
            IsAction = IsAction,
            GrantedBy = GrantedBy,
            UsesPerCombat = UsesPerCombat,
            UsesPerTurn = UsesPerTurn,
            PlayCondition = PlayCondition,
            Wand = Wand,
            Form = Form,
        };
        card.Costs.AddRange(Costs);
        card.Tags.AddRange(Tags);
        return card;
    }
}

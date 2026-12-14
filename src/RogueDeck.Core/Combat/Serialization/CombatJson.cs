using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace RogueDeck.Core.Combat;

// JSON (de)serialization for the combat effect tree — the counterpart of the run engine's RunJson, but the
// combat tree is GENERIC over TContext (CardPlayContext / EnemyActionContext / TriggeredEffectContext). So the
// kind registry maps a stable string to the OPEN generic type definition (e.g. AddExpression<>), and a
// per-context converter closes it on the concrete context. Every node serializes as {"kind":"…","value":{…}}
// and recurses through the converters registered in the options. Func-backed nodes (ContextValueExpression,
// predicate outcome expressions) have no kind and fail with a clear NotSupportedException.
//
// C-S1 registers the arithmetic/logic value + condition expressions (those that only nest expressions).
// Selector-reading expressions, nodes and target selectors land in later slices.
public sealed class CombatJsonRegistry
{
    private readonly Dictionary<string, Type> _byKind = new();
    private readonly Dictionary<Type, string> _byType = new();

    // `type` may be an open generic definition (closed on the context at read time) or a concrete type.
    public CombatJsonRegistry Register(string kind, Type type)
    {
        if (!_byKind.TryAdd(kind, type))
            throw new InvalidOperationException($"Combat json kind '{kind}' is already registered.");
        if (!_byType.TryAdd(type, kind))
            throw new InvalidOperationException($"Type '{type.Name}' is already registered for combat json.");
        return this;
    }

    public string KindOf(Type runtimeType)
    {
        var key = runtimeType.IsGenericType ? runtimeType.GetGenericTypeDefinition() : runtimeType;
        return _byType.TryGetValue(key, out var kind)
            ? kind
            : throw new NotSupportedException(
                $"'{runtimeType.Name}' has no combat serialization kind — it is an escape / non-data node.");
    }

    public Type Resolve(string kind, Type contextType)
    {
        if (!_byKind.TryGetValue(kind, out var type))
            throw new JsonException($"Unknown combat json kind '{kind}'.");
        return type.IsGenericTypeDefinition ? type.MakeGenericType(contextType) : type;
    }
}

// One converter per closed polymorphic base (e.g. ICombatExpression<CardPlayContext,int>). Writes the
// discriminator envelope; reads it back and deserializes the inner value as the registered type closed on the
// context, whose own polymorphic properties recurse through their converters.
public sealed class CombatPolymorphicConverter<TBase> : JsonConverter<TBase>
    where TBase : class
{
    private readonly CombatJsonRegistry _registry;
    private readonly Type _contextType;

    public CombatPolymorphicConverter(CombatJsonRegistry registry, Type contextType)
    {
        _registry = registry;
        _contextType = contextType;
    }

    // Reads the envelope straight off the reader. It used to parse the node into a JsonDocument, copy its value
    // out as a string and deserialize that string — once per nesting level, so a deep program was re-parsed as
    // many times as it was deep, and loading a run's ~1500 status triggers spent most of a second doing it.
    // A converter is always handed its whole value buffered, so a COPY of the reader can look ahead for the
    // kind first: the envelope stays order-free, as it was with the document.
    public override TBase Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Combat json node must be an object.");
        var type = _registry.Resolve(ReadKind(reader), _contextType);

        TBase? value = null;
        var sawValue = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isValue = reader.ValueTextEquals("value");
            reader.Read();
            if (isValue)
            {
                value = (TBase?)JsonSerializer.Deserialize(ref reader, type, options);
                sawValue = true;
            }
            else
            {
                reader.Skip();
            }
        }
        return sawValue
            ? value!
            : throw new JsonException("Combat json node is missing its 'value'.");
    }

    private static string ReadKind(Utf8JsonReader probe)
    {
        while (probe.Read() && probe.TokenType != JsonTokenType.EndObject)
        {
            var isKind = probe.ValueTextEquals("kind");
            probe.Read();
            if (isKind)
                return probe.GetString() ?? throw new JsonException("Combat json node is missing its 'kind'.");
            probe.Skip();
        }
        throw new JsonException("Combat json node is missing its 'kind'.");
    }

    public override void Write(Utf8JsonWriter writer, TBase value, JsonSerializerOptions options)
    {
        var type = value.GetType();
        writer.WriteStartObject();
        writer.WriteString("kind", _registry.KindOf(type));
        writer.WritePropertyName("value");
        JsonSerializer.Serialize(writer, value, type, options);
        writer.WriteEndObject();
    }
}

public static class CombatJson
{
    public static CombatJsonRegistry DefaultRegistry()
    {
        var registry = new CombatJsonRegistry();
        RegisterExpressions(registry);
        RegisterSelectors(registry);
        RegisterNodes(registry);
        return registry;
    }

    // Options for authoring/serializing effect trees of a specific context (e.g. CardPlayContext for cards).
    //
    // ⚠ WITHOUT A REGISTRY THIS HANDS OUT ONE SHARED, READ-ONLY INSTANCE PER CONTEXT. System.Text.Json keeps
    // its type metadata on the options instance, so a fresh one per call re-reflects every node type it meets.
    // Building a run's content deserializes ~1500 status trigger programs, each through new options, and that
    // warm-up was 1.6 of the 1.7 seconds every fight start cost. The converters only read their registry, so
    // the instance is safe to share across threads; it is frozen so a caller that tries to add to it fails
    // loudly instead of changing everyone else's options.
    public static JsonSerializerOptions CreateOptions<TContext>(CombatJsonRegistry? registry = null)
        where TContext : class =>
        registry is null ? SharedOptions<TContext>.Instance : BuildOptions<TContext>(registry);

    private static class SharedOptions<TContext>
        where TContext : class
    {
        public static readonly JsonSerializerOptions Instance = Frozen();

        private static JsonSerializerOptions Frozen()
        {
            var options = BuildOptions<TContext>(DefaultRegistry());
            options.MakeReadOnly();
            return options;
        }
    }

    private static JsonSerializerOptions BuildOptions<TContext>(CombatJsonRegistry registry)
        where TContext : class
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        WriteChildrenOnlyWhereTheyAreRead(options);
        AddSelectorConverter(options, registry);
        AddContextConverters<TContext>(options, registry);
        return options;
    }

    // Every effect node exposes `Children` so the tree can be WALKED — a conditional's is [Then, Else], a
    // loop's is [Body]. On the sequence nodes it is the payload itself, and their constructor reads it back;
    // everywhere else it is a second view of children the node already names.
    //
    // Serializing that view as well writes each subtree TWICE per level, which squares with depth: a nested
    // conditional 12 deep serializes 4096 copies of its leaves. One authored boss rule reached 311,624 nodes
    // and 15 MB that way — the tree itself is about forty nodes. So `Children` is written only by the types
    // whose constructor takes it; on the others the walkable view stays a runtime concept.
    //
    // Reading is unaffected in both directions: the property is read-only on those types, so a document that
    // still carries the duplicates loads exactly as before.
    public static void WriteChildrenOnlyWhereTheyAreRead(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.TypeInfoResolver = (options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
            .WithAddedModifier(static info =>
            {
                if (info.Kind != JsonTypeInfoKind.Object || !typeof(IEffectNode).IsAssignableFrom(info.Type))
                    return;
                if (info.Type.GetConstructors().Any(c => c.GetParameters()
                        .Any(p => string.Equals(p.Name, "children", StringComparison.OrdinalIgnoreCase))))
                    return;

                for (var i = info.Properties.Count - 1; i >= 0; i--)
                    if (string.Equals(info.Properties[i].Name, "Children", StringComparison.Ordinal))
                        info.Properties.RemoveAt(i);
            });
    }

    // Target selectors are context-independent (non-generic); add this converter once per options.
    public static void AddSelectorConverter(JsonSerializerOptions options, CombatJsonRegistry registry) =>
        options.Converters.Add(new CombatPolymorphicConverter<ICombatantTargetSelector>(registry, typeof(object)));

    // Adds the expression + node converters for one context to an existing options — lets a host (e.g. RunJson)
    // serialize effect programs of several contexts (CardPlayContext + EnemyActionContext) in the same document.
    public static void AddContextConverters<TContext>(JsonSerializerOptions options, CombatJsonRegistry registry)
        where TContext : class
    {
        options.Converters.Add(new CombatPolymorphicConverter<ICombatExpression<TContext, int>>(registry, typeof(TContext)));
        options.Converters.Add(new CombatPolymorphicConverter<ICombatExpression<TContext, bool>>(registry, typeof(TContext)));
        options.Converters.Add(new CombatPolymorphicConverter<ICardInstanceExpression<TContext>>(registry, typeof(TContext)));
        options.Converters.Add(new CombatPolymorphicConverter<IEffectNode<TContext>>(registry, typeof(TContext)));
    }

    public static string ToJson<T>(T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(value, options);

    public static T FromJson<T>(string json, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(json, options)
        ?? throw new JsonException($"Deserialized null for '{typeof(T).Name}'.");

    private static void RegisterExpressions(CombatJsonRegistry r)
    {
        // int value expressions that only nest expressions (no selector / Func).
        r.Register("const", typeof(ConstantExpression<>))
         .Register("abs", typeof(AbsExpression<>))
         .Register("negate", typeof(NegateExpression<>))
         .Register("sign", typeof(SignExpression<>))
         .Register("add", typeof(AddExpression<>))
         .Register("subtract", typeof(SubtractExpression<>))
         .Register("multiply", typeof(MultiplyExpression<>))
         .Register("min", typeof(MinExpression<>))
         .Register("max", typeof(MaxExpression<>))
         .Register("divide", typeof(DivideExpression<>))
         .Register("remainder", typeof(RemainderExpression<>))
         .Register("clamp", typeof(ClampExpression<>))
         .Register("roundNumber", typeof(RoundNumberExpression<>))
         .Register("turnNumber", typeof(TurnNumberExpression<>))
         .Register("iterationIndex", typeof(IterationIndexExpression<>))
         // Combat-state value reads (hold a target selector).
         .Register("combatantCurrentHealth", typeof(CombatantCurrentHealthExpression<>))
         .Register("combatantMaxHealth", typeof(CombatantMaxHealthExpression<>))
         .Register("combatantMissingHealth", typeof(CombatantMissingHealthExpression<>))
         .Register("combatantHealthPercentage", typeof(CombatantHealthPercentageExpression<>))
         .Register("combatantCurrentResource", typeof(CombatantCurrentResourceExpression<>))
         .Register("combatantCounter", typeof(CombatantCounterExpression<>))
         .Register("wandValue", typeof(WandValueExpression<>))
         .Register("broomValue", typeof(BroomValueExpression<>))
         .Register("formValue", typeof(FormValueExpression<>))
         .Register("segmentsValue", typeof(SegmentsValueExpression<>))
         .Register("wandCan", typeof(WandCanExpression<>))
         .Register("combatantMaxResource", typeof(CombatantMaxResourceExpression<>))
         .Register("combatantMissingResource", typeof(CombatantMissingResourceExpression<>))
         .Register("combatantDefensivePool", typeof(CombatantDefensivePoolExpression<>))
         .Register("combatantZoneCardCount", typeof(CombatantZoneCardCountExpression<>))
         .Register("combatantStatusStacks", typeof(CombatantStatusStacksExpression<>))
         .Register("combatantStatusStacksFromSource", typeof(CombatantStatusStacksFromSourceExpression<>))
         .Register("combatantStatusDuration", typeof(CombatantStatusDurationExpression<>))
         .Register("combatantStatusCharges", typeof(CombatantStatusChargesExpression<>))
         .Register("combatantStacksByPolarity", typeof(CombatantStacksByPolarityExpression<>))
         // Positional reads (P3) — inert (0) in a flat combat.
         .Register("combatantCoord", typeof(CombatantCoordExpression<>))
         .Register("gridDistance", typeof(GridDistanceExpression<>))
         // Aggregates over a selector (1i Step B siblings of gridDistance — these two were missing, so a card
         // authored with them in the Studio could not be saved: ToJson threw mid-edit).
         .Register("countTargets", typeof(CountTargetsExpression<>))
         .Register("sumOverTargets", typeof(SumOverTargetsExpression<>))
         .Register("cardsPlayedThisTurn", typeof(CardsPlayedThisTurnExpression<>))
         .Register("cardPlaysThisCombat", typeof(CardPlaysThisCombatExpression<>))
         .Register("announcedRuleIs", typeof(AnnouncedRuleIsExpression<>))
         .Register("cardDrawsThisTurn", typeof(CardDrawsThisTurnExpression<>))
         .Register("cardsPlayedThisTurnWithTag", typeof(CardsPlayedThisTurnWithTagExpression<>))
         .Register("cardsPlayedLastTurn", typeof(CardsPlayedLastTurnExpression<>))
         .Register("cardsPlayedLastTurnWithTag", typeof(CardsPlayedLastTurnWithTagExpression<>))
         .Register("damageDealtThisTurn", typeof(DamageDealtThisTurnExpression<>))
         .Register("hitsThisTurn", typeof(HitsThisTurnExpression<>))
         .Register("resourceGainedThisTurn", typeof(ResourceGainedThisTurnExpression<>))
         .Register("resourceSpentThisTurn", typeof(ResourceSpentThisTurnExpression<>))
         .Register("cardCost", typeof(CardCostExpression<>))
         .Register("cardCurrentCost", typeof(CardCurrentCostExpression<>))
         .Register("cardInstanceMarkCounter", typeof(CardInstanceMarkCounterExpression<>))
         .Register("iterationTargetStatusStacks", typeof(IterationTargetStatusStacksExpression<>))
         .Register("eventAmount", typeof(EventAmountExpression<>))
         .Register("eventBlockedAmount", typeof(EventBlockedAmountExpression<>))
         .Register("eventRequestedAmount", typeof(EventRequestedAmountExpression<>));

        // bool condition expressions.
        r.Register("compare", typeof(ComparisonExpression<>))
         .Register("and", typeof(AndExpression<>))
         .Register("or", typeof(OrExpression<>))
         .Register("not", typeof(NotExpression<>))
         .Register("targetHasStatus", typeof(TargetHasStatusExpression<>))
         .Register("targetIsAlive", typeof(TargetIsAliveExpression<>))
         .Register("targetDowned", typeof(TargetDownedExpression<>))
         .Register("targetExists", typeof(TargetExistsExpression<>))
         .Register("cardInstanceHasMark", typeof(CardInstanceHasMarkExpression<>))
         .Register("cardInstanceHasTag", typeof(CardInstanceHasTagExpression<>))
         .Register("cardInstanceBaseCost", typeof(CardInstanceBaseCostExpression<>))
         .Register("firstCardPlayedHasTag", typeof(FirstCardPlayedThisTurnHasTagExpression<>))
         .Register("eventSourceCardHasTag", typeof(TriggerEventSourceCardHasTagExpression<>))
         .Register("eventStatusIs", typeof(TriggerEventStatusIsExpression<>))
         .Register("eventStatusPolarityIs", typeof(TriggerEventStatusPolarityIsExpression<>))
         .Register("eventAmplifierIs", typeof(TriggerEventAmplifierIsExpression<>))
         .Register("eventPreventerIs", typeof(TriggerEventPreventerIsExpression<>))
         .Register("eventIsReplicated", typeof(TriggerEventIsReplicatedExpression<>))
         .Register("eventPaidCost", typeof(TriggerEventPaidCostExpression<>))
         .Register("eventCardZone", typeof(TriggerEventCardZoneExpression<>))
         .Register("eventCardMovedAsPlayed", typeof(TriggerEventCardMovedAsPlayedExpression<>))
         .Register("claimOnceThisAction", typeof(ClaimOnceThisActionExpression<>))
         .Register("claimLatch", typeof(ClaimLatchExpression<>))
         .Register("intends", typeof(TargetIntendsExpression<>))
         .Register("actionDealtDamage", typeof(ActionDealtDamageExpression<>))
         .Register("iterationTargetHasStatus", typeof(IterationTargetHasStatusExpression<>));

        // Card-instance expressions (resolve a specific card instance to act on).
        r.Register("cardInstance.explicit", typeof(ExplicitCardInstanceExpression<>))
         .Register("cardInstance.createdOutcome", typeof(CreateCardOutcomeExpression<>))
         .Register("cardInstance.drawnOutcome", typeof(DrawCardOutcomeExpression<>))
         .Register("cardInstance.played", typeof(PlayedCardInstanceExpression<>))
         .Register("cardInstance.triggerEvent", typeof(TriggerEventCardInstanceExpression<>))
         .Register("cardInstance.inZone", typeof(CardInZoneExpression<>))
         .Register("cardInstance.inOwnerZone", typeof(CardInOwnerZoneExpression<>))
         .Register("cardInstance.firstMarkedInOwnerZone", typeof(FirstMarkedCardInOwnerZoneExpression<>))
         .Register("cardInstance.chosenInZone", typeof(ChosenCardInZoneExpression<>))
         .Register("cardInstance.randomInZone", typeof(RandomCardInZoneExpression<>))
         .Register("randomBelow", typeof(RandomBelowExpression<>))
         .Register("cardInstance.randomInOwnerZone", typeof(RandomCardInOwnerZoneExpression<>))
         .Register("cardInstance.iterated", typeof(IteratedCardExpression<>));
    }

    // Combatant target selectors (context-independent, non-generic). Registered as concrete types.
    private static void RegisterSelectors(CombatJsonRegistry r)
    {
        r.Register("sel.source", typeof(SourceCombatantTargetSelector))
         .Register("sel.sourceIncludingDowned", typeof(SourceIncludingDownedCombatantTargetSelector))
         .Register("sel.eventTarget", typeof(EventTargetCombatantTargetSelector))
         .Register("sel.eventTargetIncludingDowned", typeof(EventTargetIncludingDownedCombatantTargetSelector))
         .Register("sel.allAllies", typeof(AllAlliesOfSourceCombatantTargetSelector))
         .Register("sel.allEnemies", typeof(AllEnemiesOfSourceCombatantTargetSelector))
         .Register("sel.otherEnemies", typeof(OtherEnemiesOfSourceCombatantTargetSelector))
         .Register("sel.enemiesOfEventTarget", typeof(AllEnemiesOfEventTargetCombatantTargetSelector))
         .Register("sel.allDamagedAllies", typeof(AllDamagedAlliesOfSourceCombatantTargetSelector))
         .Register("sel.iterationTarget", typeof(IterationTargetCombatantTargetSelector))
         .Register("sel.lowestHealthEnemy", typeof(LowestHealthEnemyOfSourceCombatantTargetSelector))
         .Register("sel.highestHealthEnemy", typeof(HighestHealthEnemyOfSourceCombatantTargetSelector))
         .Register("sel.lowestHealthAlly", typeof(LowestHealthAllyOfSourceCombatantTargetSelector))
         .Register("sel.highestHealthAlly", typeof(HighestHealthAllyOfSourceCombatantTargetSelector))
         .Register("sel.allCombatants", typeof(AllCombatantsTargetSelector))
         .Register("sel.withStatus", typeof(CombatantsWithStatusTargetSelector))
         .Register("sel.alliesWithStatus", typeof(AllAlliesOfSourceWithStatusCombatantTargetSelector))
         .Register("sel.enemiesWithStatus", typeof(AllEnemiesOfSourceWithStatusCombatantTargetSelector))
         .Register("sel.union", typeof(UnionCombatantTargetSelector))
         // Wrapping selectors — the ones that narrow another selector's result. They were buildable in code
         // long before they were writable in a document, which meant a serialized program could not say "the
         // enemy that carries this mark" at all: every scalar read needs an at-most-one selector, and `first`
         // is the only sanctioned way to get one out of a list.
         .Register("sel.first", typeof(FirstCombatantTargetSelector))
         .Register("sel.except", typeof(ExceptCombatantTargetSelector))
         .Register("sel.withoutStatus", typeof(CombatantsWithoutStatusTargetSelector))
         .Register("sel.damaged", typeof(DamagedCombatantsTargetSelector))
         .Register("sel.downed", typeof(DownedCombatantsTargetSelector))
         .Register("sel.lowestHealth", typeof(LowestHealthCombatantTargetSelector))
         .Register("sel.highestHealth", typeof(HighestHealthCombatantTargetSelector))
         .Register("sel.lowestStatusStacks", typeof(LowestStatusStacksCombatantTargetSelector))
         .Register("sel.highestStatusStacks", typeof(HighestStatusStacksCombatantTargetSelector))
         .Register("sel.lowestHealthPercentage", typeof(LowestHealthPercentageCombatantTargetSelector))
         .Register("sel.highestHealthPercentage", typeof(HighestHealthPercentageCombatantTargetSelector))
         // Positional (2D-grid) selectors (P1) — additive; resolve empty in a flat (position-less) combat.
         .Register("sel.adjacent", typeof(AdjacentToSourceCombatantTargetSelector))
         .Register("sel.sameColumn", typeof(SameColumnAsSourceCombatantTargetSelector))
         .Register("sel.sameRow", typeof(SameRowAsSourceCombatantTargetSelector))
         .Register("sel.allInColumn", typeof(AllInSourceColumnCombatantTargetSelector))
         .Register("sel.allInRow", typeof(AllInSourceRowCombatantTargetSelector))
         .Register("sel.frontmostEnemy", typeof(FrontmostEnemyOfSourceCombatantTargetSelector))
         .Register("sel.backmostEnemy", typeof(BackmostEnemyOfSourceCombatantTargetSelector))
         .Register("sel.nearestEnemy", typeof(NearestEnemyOfSourceCombatantTargetSelector))
         .Register("sel.opposingInColumn", typeof(OpposingInColumnCombatantTargetSelector));
    }

    // Leaf native operation nodes (they hold a selector + expressions, no child nodes) plus the composite/
    // control-flow nodes. A node's EffectResultKey (a plain record over a fixed outcome type) round-trips too;
    // only the Func-backed result CONSUMER expressions (PreviousOutcome*) remain non-serializable escapes.
    private static void RegisterNodes(CombatJsonRegistry r)
    {
        r.Register("node.resolveQueuedCards", typeof(ResolveQueuedCardsNode<>))
         .Register("node.chooseOptions", typeof(ChooseOptionsNode<>))
         .Register("node.queueCard", typeof(QueueCardNode<>))
         .Register("node.dealDamage", typeof(DealDamageNode<>))
         .Register("node.heal", typeof(HealNode<>))
         .Register("node.modifyMaxHealth", typeof(ModifyMaxHealthNode<>))
         .Register("node.setHealth", typeof(SetHealthNode<>))
         .Register("node.gainBlock", typeof(GainBlockNode<>))
         .Register("node.modifyDefensivePool", typeof(ModifyDefensivePoolNode<>))
         .Register("node.gainResource", typeof(GainResourceNode<>))
         .Register("node.loseResource", typeof(LoseResourceNode<>))
         .Register("node.refillResource", typeof(RefillResourceNode<>))
         .Register("node.modifyResource", typeof(ModifyResourceNode<>))
         .Register("node.applyStatus", typeof(ApplyStatusNode<>))
         .Register("node.removeStatus", typeof(RemoveStatusNode<>))
         .Register("node.applyTriggerEventStatus", typeof(ApplyTriggerEventStatusNode<>))
         .Register("node.removeStatusesByPolarity", typeof(RemoveStatusesByPolarityNode<>))
         .Register("node.removeSelectedStatus", typeof(RemoveSelectedStatusNode<>))
         .Register("node.modifySelectedStatusStacks", typeof(ModifySelectedStatusStacksNode<>))
         .Register("node.modifySelectedResource", typeof(ModifySelectedResourceNode<>))
         .Register("node.stealSelectedStatus", typeof(StealSelectedStatusNode<>))
         .Register("node.setCombatantCounter", typeof(SetCombatantCounterNode<>))
         .Register("node.wand", typeof(WandNode<>))
         .Register("node.broom", typeof(BroomNode<>))
         .Register("node.form", typeof(FormNode<>))
         .Register("node.announceRule", typeof(AnnounceRuleNode<>))
         .Register("node.markCardInstance", typeof(MarkCardInstanceNode<>))
         .Register("node.setCardInstanceMarkCounter", typeof(SetCardInstanceMarkCounterNode<>))
         .Register("node.modifyStatusStacks", typeof(ModifyStatusStacksNode<>))
         .Register("node.modifyStatusDuration", typeof(ModifyStatusDurationNode<>))
         .Register("node.modifyStatusCharges", typeof(ModifyStatusChargesNode<>))
         .Register("node.drawCards", typeof(DrawCardsNode<>))
         .Register("node.moveAllCardsFromZone", typeof(MoveAllCardsFromZoneNode<>))
         .Register("node.createCardInstance", typeof(CreateCardInstanceNode<>))
         .Register("node.summonCombatant", typeof(SummonCombatantNode<>))
         // Positional movement nodes (P2).
         .Register("node.moveCombatant", typeof(MoveCombatantNode<>))
         .Register("node.swapPositions", typeof(SwapPositionsNode<>))
         .Register("node.setCombatantLifecycleState", typeof(SetCombatantLifecycleStateNode<>))
         .Register("node.changeCombatantTeam", typeof(ChangeCombatantTeamNode<>))
         .Register("node.setCombatResult", typeof(SetCombatResultNode<>))
         .Register("node.removeTemporaryRule", typeof(RemoveTemporaryRuleNode<>))
         // Card-instance nodes (act on a resolved card instance).
         .Register("node.moveCardToZone", typeof(MoveCardToZoneNode<>))
         .Register("node.transformCard", typeof(TransformCardNode<>))
         .Register("node.createCardCopy", typeof(CreateCardCopyNode<>))
         .Register("node.replayCardProgram", typeof(ReplayCardProgramNode<>))
         .Register("node.playCard", typeof(PlayCardNode<>))
         // Composite / control-flow nodes (nest child nodes).
         .Register("node.sequence", typeof(SequenceEffectNode<>))
         .Register("node.causalSequence", typeof(CausalSequenceEffectNode<>))
         .Register("node.conditional", typeof(ConditionalEffectNode<>))
         .Register("node.forEachTarget", typeof(ForEachTargetEffectNode<>))
         .Register("node.forEachCardInZone", typeof(ForEachCardInZoneNode<>))
         .Register("node.repeat", typeof(RepeatEffectNode<>))
         .Register("node.repeatUntil", typeof(RepeatUntilEffectNode<>))
         .Register("node.randomTargets", typeof(RandomTargetSelectionNode<>))
         .Register("node.noOp", typeof(NoOpEffectNode<>));
    }
}

namespace RogueDeck.Core.Combat;

// ── Declarative passive modifiers ──────────────────────────────────────────────
//
// A passive modifier is a status that shapes damage/block/cost math. Historically each such status
// needed a bespoke C# IDamageAmountModifier/IBlockAmountModifier/ICardCostModifier class that read its
// own status id. This declarative mechanism replaces that: a StatusDefinition carries zero or more
// PassiveModifierSpec entries, and a single generic modifier per pipeline folds every matching spec
// found on the relevant combatant's statuses onto the running amount. No bespoke class required.
//
// The raw-C# modifier interfaces remain as the escape hatch for the exotic ~5 % (effects whose
// magnitude is an arbitrary expression of live state, etc.).

// Which math pipeline a spec shapes. The pipeline also fixes which combatant the spec is read from:
// DamageDealt/CardCost read the acting source; DamageReceived/BlockGain read the affected combatant.
public enum PassiveModifierPipeline
{
    DamageDealt,    // outgoing damage, read from the source combatant (Source stage)
    DamageReceived, // incoming damage, read from the target combatant (Target stage)
    BlockGain,      // block being gained, read from the gaining combatant
    CardCost,       // resource cost of a card, read from the playing combatant

    // Stacks of an outgoing status application, read from the *applying* (source) combatant.
    // Honours the spec's AppliesToStatusId filter so e.g. Catalyst can double only Poison applications.
    OutgoingStatusApplicationStacks,

    // Cards drawn at the wearer's own turn start, read from the drawing combatant. AddPerStack -1 is the
    // classic "panicked: draw fewer cards" debuff; the result is clamped at zero, never negative.
    TurnStartDraw,

    // HP a blow may still take once every defensive pool has had its share, read from the target. Only
    // ceilings make sense here: a body split into segments loses at most one a hit (SegmentLimitMagnitude),
    // "until your next turn nothing harms you" is ClampMax 0. A price the target pays itself (DamageKind.Cost)
    // never meets this pipeline. Specs here gate on no damage kind: every blow and every tick meets them.
    HealthLoss
}

// How a spec transforms the running amount.
public enum PassiveModifierOperation
{
    AddPerStack,  // amount += Magnitude * total stacks of the status
    AddFlat,      // amount += Magnitude once if the status is present
    ScalePercent, // amount = amount * Magnitude / 100 once if present (150 = +50 %, 75 = -25 %)

    // amount = min(amount, Magnitude) once if present — a CEILING, which neither adding nor scaling can
    // say. "No single blow shall exceed twenty" is not 20 less damage and not damage halved; it is a
    // number no amount may pass, whoever threw it and however large it was going to be. Magnitude 0 is a
    // legal ceiling and means the amount is annulled.
    ClampMax,

    // amount += Magnitude % of it for each stack, rounded down but at least 1 a stack — "every stack makes the
    // blow a quarter heavier" without small blows slipping through untouched. A zero amount stays zero.
    AddPercentPerStack,

    // amount = max(amount, Magnitude) once if present — a FLOOR, ClampMax's mirror. "Never fewer than two cards"
    // after a count that may have fallen below it. A zero amount stays zero (the fold leaves non-positive
    // amounts alone), so a floor never conjures something out of nothing.
    ClampMin
}

// A magnitude computed at evaluation time from the live state of the combatant the spec is read from.
// When a spec carries one, it overrides the constant Magnitude — letting a status scale its effect by
// live state (e.g. Bloodlust: +damage per missing HP) without a bespoke C# modifier. Implementations
// must be pure (deterministic for a given state) so replays match.
public interface IPassiveModifierMagnitude
{
    int Evaluate(CombatState combat, CombatantState combatant);
}

// Magnitude = the combatant's missing health (Max − Current) divided by a divisor (floored). The
// canonical "scale by how hurt you are" magnitude (Bloodlust). Divisor must be positive.
public sealed class MissingHealthMagnitude : IPassiveModifierMagnitude
{
    private readonly int _divisor;

    public MissingHealthMagnitude(int divisor = 1)
    {
        if (divisor <= 0)
            throw new ArgumentOutOfRangeException(nameof(divisor), "Divisor must be greater than zero.");
        _divisor = divisor;
    }

    public int Evaluate(CombatState combat, CombatantState combatant)
    {
        ArgumentNullException.ThrowIfNull(combatant);
        return Math.Max(0, combatant.Health.Max - combatant.Health.Current) / _divisor;
    }
}

// Magnitude = the stacks of one status on the combatant the spec is read from — normally the status that carries
// the spec, so its number IS its stack count. "This round you can take at most N more" is a ClampMax whose N is
// spent as blows land: the status counts down and the ceiling follows it.
public sealed class StatusStacksMagnitude(StatusDefinitionId status) : IPassiveModifierMagnitude
{
    public StatusDefinitionId Status { get; } = status;

    public int Evaluate(CombatState combat, CombatantState combatant)
    {
        ArgumentNullException.ThrowIfNull(combatant);
        return combatant.Statuses.Where(s => s.DefinitionId == Status).Sum(s => s.Stacks);
    }
}

// Magnitude = how much HP the combatant may still lose to one blow when its health is split into segments
// (HealthSegments): what lies above the bound `SegmentsPerHit` segments down from its HP. A combatant without
// segments has no such ceiling (int.MaxValue).
public sealed class SegmentLimitMagnitude(int segmentsPerHit = 1) : IPassiveModifierMagnitude
{
    public int SegmentsPerHit { get; } = Math.Max(1, segmentsPerHit);

    public int Evaluate(CombatState combat, CombatantState combatant)
    {
        ArgumentNullException.ThrowIfNull(combatant);
        if (combat.DefinitionRegistry is not { } registry)
            return int.MaxValue;
        var count = HealthSegments.Count(registry, combatant);
        return count <= 0
            ? int.MaxValue
            : HealthSegments.Limit(combatant.Health.Current, combatant.Health.Max, count, SegmentsPerHit);
    }
}

// Magnitude = living segments − BaseDraw: added to the turn-start draw, it makes the draw one card per living
// segment ("bats are the hand"). A combatant without segments adds nothing.
public sealed class SegmentDrawMagnitude(int baseDraw) : IPassiveModifierMagnitude
{
    public int BaseDraw { get; } = baseDraw;

    public int Evaluate(CombatState combat, CombatantState combatant)
    {
        ArgumentNullException.ThrowIfNull(combatant);
        if (combat.DefinitionRegistry is not { } registry)
            return 0;
        var count = HealthSegments.Count(registry, combatant);
        return count <= 0
            ? 0
            : HealthSegments.Living(combatant.Health.Current, combatant.Health.Max, count) - BaseDraw;
    }
}

// Magnitude = dead segments: added to the turn-start draw it makes the dead count as well ("dead bats still count
// for your draw"). A combatant without segments adds nothing.
public sealed class SegmentMissingMagnitude : IPassiveModifierMagnitude
{
    public int Evaluate(CombatState combat, CombatantState combatant)
    {
        ArgumentNullException.ThrowIfNull(combatant);
        if (combat.DefinitionRegistry is not { } registry)
            return 0;
        var count = HealthSegments.Count(registry, combatant);
        return count <= 0
            ? 0
            : count - HealthSegments.Living(combatant.Health.Current, combatant.Health.Max, count);
    }
}

// A declarative passive-modifier rule carried on a StatusDefinition.
//
// Determinism: within one pipeline all applicable specs (across every status on the combatant) are
// folded in (Priority, status-id, spec-index) order, so percentage and additive ops compose stably
// regardless of status application order.
public sealed record PassiveModifierSpec(
    PassiveModifierPipeline Pipeline,
    PassiveModifierOperation Operation,
    int Magnitude,
    int Priority = 100,
    // Damage pipelines only: when set, the spec applies only to that DamageKind (default: Direct,
    // matching the legacy bespoke modifiers). Ignored for the block and cost pipelines.
    DamageKind? RestrictDamageKind = DamageKind.Direct,
    // OutgoingStatusApplicationStacks only: when set, the spec applies only to applications of that
    // status (e.g. Catalyst → Poison). Null means it applies to every outgoing status application.
    StatusDefinitionId? AppliesToStatusId = null,
    // When set, the effective magnitude is computed from live state instead of the constant Magnitude
    // (e.g. Bloodlust scaling by missing HP). Evaluated against the combatant the spec is read from.
    IPassiveModifierMagnitude? MagnitudeExpression = null,
    // Damage pipelines only: when set, the spec applies only to damage of this element (fire/ice/…). This
    // is how a status expresses elemental resistance (ScalePercent 50 for Fire) or weakness (ScalePercent
    // 200). Null (default) = element-agnostic, so existing specs apply to all damage incl. untyped.
    ElementId? RestrictElement = null,
    // Damage pipelines only: when set, the spec applies only to damage whose SOURCE CARD carries this tag —
    // "I take 4 less from attacks", "spells hurt me more". Damage from an enemy action or from a card without
    // the tag is untouched. Null (default) = card-agnostic, so existing specs are unaffected.
    TagId? RestrictSourceCardTag = null,
    // Damage pipelines only: when true the spec contributes at most ONCE per action — one card play or one
    // enemy action — instead of once per hit. This is what "+N total damage" means on a card or relic: a
    // three-hit Deed and a Deed that repeats itself both collect the bonus a single time. Outside an action
    // (a status tick, a turn-boundary program) such a spec never applies, because there is no action to be
    // "once" within.
    bool OncePerAction = false,
    // The wider sibling of OncePerAction: the spec contributes at most ONCE per the read-from combatant's
    // turn, however many actions that turn contains. "The first blow each turn falls upon nothing" cannot be
    // said per action (every card is its own action) and must survive from one action to the next, so the
    // claim is kept where a turn's memory is kept — in the combatant's card-play turn stats, which are reset
    // at the turn start and captured in the snapshot, so a restored fight remembers what it has already spent.
    bool OncePerTurn = false);

// Shared fold used by every generic declarative modifier.
internal static class DeclarativePassiveModifierEngine
{
    private static bool SourceCardHasTag(
        CombatDefinitionRegistry registry, CardDefinitionId? sourceCardId, TagId tag) =>
        sourceCardId is { } cardId
        && registry.CardDefinitions.TryGetValue(cardId, out var card)
        && card.Tags.Contains(tag);

    public static int Apply(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CombatantState combatant,
        PassiveModifierPipeline pipeline,
        DamageKind? damageKind,
        int amount,
        StatusDefinitionId? appliesToStatusId = null,
        ElementId? damageElement = null,
        CardDefinitionId? damageSourceCardId = null,
        bool onlyCardTagged = false)
    {
        // Legacy bespoke modifiers all no-op at non-positive amounts; preserve that.
        if (amount <= 0)
            return amount;

        List<(int priority, string statusId, int specIndex, PassiveModifierSpec spec, int stacks)> applicable = [];

        foreach (var group in combatant.Statuses.GroupBy(s => s.DefinitionId))
        {
            if (!registry.StatusDefinitions.TryGetValue(group.Key, out var def) ||
                def.PassiveModifiers.Count == 0)
                continue;

            var totalStacks = group.Sum(s => s.Stacks);
            for (var i = 0; i < def.PassiveModifiers.Count; i++)
            {
                var spec = def.PassiveModifiers[i];
                if (spec.Pipeline != pipeline)
                    continue;
                // Damage-kind gate applies only to the damage pipelines.
                if (damageKind is { } kind && spec.RestrictDamageKind is { } restrict && restrict != kind)
                    continue;
                // Status-application gate: a spec scoped to a specific status only augments that one.
                if (appliesToStatusId is { } applied && spec.AppliesToStatusId is { } specStatus && specStatus != applied)
                    continue;
                // Element gate: an element-restricted spec applies only to damage of that element (so untyped
                // damage, or another element, is never scaled by a resistance/weakness meant for this one).
                if (spec.RestrictElement is { } specElement && specElement != damageElement)
                    continue;
                // Source-card gate: only damage dealt by — or, in the cost pipeline, the price OF — a card
                // carrying that tag counts. No card (an enemy action, a status tick) never matches, which is
                // what "from attacks" means; in the cost pipeline it is what "the first Deed you play each
                // turn costs 1 less" means.
                if (spec.RestrictSourceCardTag is { } specTag && !SourceCardHasTag(registry, damageSourceCardId, specTag))
                    continue;
                if (onlyCardTagged && spec.RestrictSourceCardTag is null)
                    continue;
                applicable.Add((spec.Priority, group.Key.value, i, spec, totalStacks));
            }
        }

        if (applicable.Count == 0)
            return amount;

        applicable.Sort((a, b) =>
        {
            var c = a.priority.CompareTo(b.priority);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.statusId, b.statusId);
            return c != 0 ? c : a.specIndex.CompareTo(b.specIndex);
        });

        var current = amount;
        foreach (var entry in applicable)
        {
            // A once-per-action spec is claimed the first time it is reached inside the current action and
            // skipped for every later hit of it. Claiming happens here, after every other gate, so a spec that
            // would not have applied anyway does not burn its one use.
            if (entry.spec.OncePerAction &&
                !combat.TryClaimOnceThisAction($"{pipeline}|{entry.statusId}|{entry.specIndex}|{combatant.Id.value}"))
                continue;

            // The same claim, one scope wider. Claimed after every other gate for the same reason.
            if (entry.spec.OncePerTurn &&
                !combat.GetCardPlayTurnStats(combatant.Id)
                       .TryClaimOnceThisTurn($"{pipeline}|{entry.statusId}|{entry.specIndex}"))
                continue;

            // An expression magnitude scales by live state (evaluated against the read-from combatant);
            // otherwise the constant Magnitude is used.
            var magnitude = entry.spec.MagnitudeExpression?.Evaluate(combat, combatant) ?? entry.spec.Magnitude;
            current = entry.spec.Operation switch
            {
                PassiveModifierOperation.AddPerStack => current + magnitude * entry.stacks,
                PassiveModifierOperation.AddFlat => current + magnitude,
                PassiveModifierOperation.ScalePercent => current * magnitude / 100,
                PassiveModifierOperation.ClampMax => Math.Min(current, Math.Max(0, magnitude)),
                PassiveModifierOperation.ClampMin => Math.Max(current, magnitude),
                PassiveModifierOperation.AddPercentPerStack when current > 0 =>
                    current + Math.Max(entry.stacks, current * magnitude * entry.stacks / 100),
                _ => current
            };
        }

        return Math.Max(0, current);
    }
}

// One generic damage modifier per stage. DamageDealt specs are read from the source (Source stage);
// DamageReceived specs from the target (Target stage). Reported as a single aggregated trace step.
public sealed class DeclarativePassiveDamageModifier : IDamageAmountModifier
{
    private readonly PassiveModifierPipeline _pipeline;

    public DeclarativePassiveDamageModifier(DamageModifierStage stage)
    {
        Stage = stage;
        _pipeline = stage == DamageModifierStage.Source
            ? PassiveModifierPipeline.DamageDealt
            : PassiveModifierPipeline.DamageReceived;
        ModifierId = stage == DamageModifierStage.Source
            ? "standard.declarative_damage_dealt"
            : "standard.declarative_damage_received";
    }

    public string ModifierId { get; }
    // Runs after the legacy bespoke damage modifiers (Priority 100-300) within its stage.
    public int Priority => 1000;
    public DamageModifierStage Stage { get; }

    public int ModifyDamageAmount(DamageAmountModificationContext context, int currentAmount)
    {
        ArgumentNullException.ThrowIfNull(context);
        var combatant = _pipeline == PassiveModifierPipeline.DamageDealt
            ? context.SourceCombatant
            : context.TargetCombatant;
        if (combatant is null)
            return currentAmount;

        return DeclarativePassiveModifierEngine.Apply(
            context.Combat, context.Registry, combatant, _pipeline, context.Kind, currentAmount,
            damageElement: context.Element, damageSourceCardId: context.SourceCardId);
    }
}

public sealed class DeclarativePassiveBlockModifier : IBlockAmountModifier
{
    public string ModifierId => "standard.declarative_block_gain";
    public int Priority => 1000;

    public int ModifyBlockAmount(BlockAmountModificationContext context, int currentAmount)
    {
        ArgumentNullException.ThrowIfNull(context);
        return DeclarativePassiveModifierEngine.Apply(
            context.Combat, context.Registry, context.TargetCombatant, PassiveModifierPipeline.BlockGain,
            damageKind: null, currentAmount);
    }
}

public sealed class DeclarativePassiveCostModifier : ICardCostModifier
{
    public string ModifierId => "standard.declarative_card_cost";
    public int Priority => 1000;

    // …but for an action only the specs restricted to a card tag apply: "the first ingredient each turn costs
    // nothing" names the action's tag; "every card you play costs 1 more" names no tag and means cards.
    public bool PricesActions => true;

    public int ModifyCostAmount(CardCostModificationContext context, int currentAmount)
    {
        ArgumentNullException.ThrowIfNull(context);
        // The card being priced is the "source card" here, so a spec restricted to a card tag prices only
        // cards of that kind — "the first Deed you play each turn costs 1 less".
        return DeclarativePassiveModifierEngine.Apply(
            context.Combat, context.Registry, context.Source, PassiveModifierPipeline.CardCost,
            damageKind: null, currentAmount, damageSourceCardId: context.Card.Id,
            onlyCardTagged: context.Card.IsAction);
    }
}

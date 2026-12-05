namespace RogueDeck.Core.Combat;

// One health pool read as N equal SEGMENTS — Wê's bats. N is the stacks of the bearer's statuses tagged
// StandardCombatIds.HealthSegmentsTag; the pool, its maximum and every heal and blow stay the engine's own.
// Segment k of n holds the HP from (k−1)·M/n (exclusive) to k·M/n (inclusive), bounds rounded down, so a maximum
// that does not divide evenly still splits into n parts that tile it exactly. A segment lives while any HP is in
// it; the highest living one is the FRONT segment, the one a blow meets first.
//
// Nothing here is state: the segments are a reading of HP, max HP and a stack count, so snapshots, restores and
// hashes are untouched.
public static class HealthSegments
{
    public static int Count(CombatDefinitionRegistry registry, CombatantState combatant)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(combatant);
        var total = 0;
        foreach (var status in combatant.Statuses)
            if (registry.StatusDefinitions.TryGetValue(status.DefinitionId, out var definition)
                && definition.Tags.Contains(StandardCombatIds.HealthSegmentsTag))
                total += status.Stacks;
        return total;
    }

    // The HP at the top of segment k (0 ≤ k ≤ count): ⌊k·max/count⌋.
    public static int Bound(int k, int max, int count) =>
        count <= 0 ? 0 : (int)((long)Math.Clamp(k, 0, count) * max / count);

    // How many segments hold any HP: ⌈health·count/max⌉, at most count.
    public static int Living(int health, int max, int count) =>
        count <= 0 || max <= 0 || health <= 0
            ? 0
            : (int)Math.Min(count, ((long)health * count + max - 1) / max);

    // The HP in the front segment.
    public static int FrontHealth(int health, int max, int count) =>
        health - Bound(Living(health, max, count) - 1, max, count);

    // How much HP one blow may take: everything above the bound `segmentsPerHit` segments down. One segment a hit is
    // the front segment's HP.
    public static int Limit(int health, int max, int count, int segmentsPerHit = 1) =>
        Math.Max(0, health - Bound(Living(health, max, count) - Math.Max(1, segmentsPerHit), max, count));

    // After a write to HP or max HP: tells the rules how many segments died or came back. Called by every effect
    // that changes either (damage, heal, max HP, set HP) with the values from before the write.
    internal static void NoteChange(
        CombatState combat, CombatDefinitionRegistry registry, CombatantState combatant, int healthBefore, int maxBefore)
    {
        var count = Count(registry, combatant);
        if (count <= 0)
            return;
        var before = Living(healthBefore, maxBefore, count);
        var after = Living(combatant.Health.Current, combatant.Health.Max, count);
        if (after == before)
            return;
        var moment = after < before ? SegmentMoment.Lost : SegmentMoment.Restored;
        var amount = Math.Abs(after - before);
        combat.AddLogEntry(StandardCombatLogTypes.SegmentsChanged,
            $"'{combatant.Id}' {(moment == SegmentMoment.Lost ? "lost" : "got back")} {amount} segment(s); {after} of {count} living.");
        combat.EnqueueEvent(new SegmentMomentCombatEvent(combatant.Id, moment, amount, after));
    }
}

// What happened to a segmented body, for the rules that listen (TriggerEvent.SegmentLost / SegmentRestored).
public enum SegmentMoment
{
    // Segments died. Amount: how many.
    Lost,
    // Segments came back (healing, a raised maximum). Amount: how many.
    Restored,
}

public sealed record SegmentMomentCombatEvent(CombatantId BearerId, SegmentMoment Moment, int Amount, int LivingAfter)
    : ICombatEvent;

// A segment moment heard by a rule: "whenever a bat dies, gain 5 Block". The event target is the bearer; the event
// amount is how many segments died or came back.
public sealed record SegmentMomentTriggeredEffectContext(
    CombatState Combat,
    CombatDefinitionRegistry Registry,
    SegmentMomentCombatEvent CombatEvent,
    CombatantState BearerCombatant);

public sealed record SegmentMomentIsTriggerFilter(SegmentMoment Moment)
    : ITriggeredProgramFilter<SegmentMomentTriggeredEffectContext>
{
    public bool Matches(SegmentMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.CombatEvent.Moment == Moment;
    }
}

public sealed record SegmentBearerHasStatusTriggerFilter(StatusDefinitionId StatusDefinitionId)
    : ITriggeredProgramFilter<SegmentMomentTriggeredEffectContext>
{
    public bool Matches(SegmentMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.BearerCombatant.Statuses.Any(status => status.DefinitionId == StatusDefinitionId);
    }
}

public static class SegmentMomentTriggeredEffectTargetResolver
{
    public static TriggeredEffectActionBuildContext CreateActionBuildContext(SegmentMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new TriggeredEffectActionBuildContext(
            new CombatantTargetSelectionContext(context.Combat, context.BearerCombatant, context.CombatEvent.BearerId),
            new TriggeredEffectActionSource(context.CombatEvent.BearerId));
    }
}

// Reads the program source's segments: "deal 2 damage once for each bat", "if no bat is missing".
public enum SegmentField
{
    Living,
    Missing,
    Count,
    FrontHealth,
}

public sealed class SegmentsValueExpression<TContext> : ICombatExpression<TContext, int>
    where TContext : class
{
    public SegmentField Field { get; }

    public SegmentsValueExpression(SegmentField field) => Field = field;

    public int Evaluate(EffectExecutionContext<TContext> context, CombatState combat)
    {
        if (context.BuildContext.Source.SourceCombatantId is not { } bearerId || combat.DefinitionRegistry is not { } registry
            || !combat.TryGetCombatant(bearerId, out var bearer) || bearer is null)
            return 0;
        var count = HealthSegments.Count(registry, bearer);
        if (count <= 0)
            return 0;
        var living = HealthSegments.Living(bearer.Health.Current, bearer.Health.Max, count);
        return Field switch
        {
            SegmentField.Living => living,
            SegmentField.Missing => count - living,
            SegmentField.Count => count,
            SegmentField.FrontHealth => HealthSegments.FrontHealth(bearer.Health.Current, bearer.Health.Max, count),
            _ => 0,
        };
    }
}

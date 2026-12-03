namespace RogueDeck.Core.Combat;

// A moment of a broom line (BroomMomentCombatEvent) heard by a rule: "whenever a broom strikes, apply 1 Sweepings",
// "after each Overflow, heal 4 HP". The event target is the enemy the moment is about (the one struck, the one swept
// out), or the bearer when it is about nobody; the event amount is the moment's number.
public sealed record BroomMomentTriggeredEffectContext(
    CombatState Combat,
    CombatDefinitionRegistry Registry,
    BroomMomentCombatEvent CombatEvent,
    CombatantState BearerCombatant);

public sealed record BroomMomentIsTriggerFilter(BroomMoment Moment)
    : ITriggeredProgramFilter<BroomMomentTriggeredEffectContext>
{
    public bool Matches(BroomMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.CombatEvent.Moment == Moment;
    }
}

public sealed record BroomBearerHasStatusTriggerFilter(StatusDefinitionId StatusDefinitionId)
    : ITriggeredProgramFilter<BroomMomentTriggeredEffectContext>
{
    public bool Matches(BroomMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.BearerCombatant.Statuses.Any(status => status.DefinitionId == StatusDefinitionId);
    }
}

public static class BroomMomentTriggeredEffectTargetResolver
{
    public static TriggeredEffectActionBuildContext CreateActionBuildContext(BroomMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new TriggeredEffectActionBuildContext(
            new CombatantTargetSelectionContext(
                context.Combat, context.BearerCombatant, context.CombatEvent.TargetId ?? context.CombatEvent.BearerId),
            new TriggeredEffectActionSource(context.CombatEvent.BearerId));
    }
}

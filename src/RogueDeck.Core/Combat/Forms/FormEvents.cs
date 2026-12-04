namespace RogueDeck.Core.Combat;

// What the desk did, for the rules that listen (TriggerEvent.FormBoxStamped / FormApproved) and for the screen.
public enum FormMoment
{
    // A box of today's form was stamped. Amount: how many of its boxes are stamped now.
    BoxStamped,
    // Today's form was Approved. Amount: how many boxes it had.
    Approved,
}

public sealed record FormMomentCombatEvent(
    CombatantId KeeperId, FormMoment Moment, int Amount = 0, CardInstanceId? FormInstanceId = null,
    CardDefinitionId? FormDefinitionId = null)
    : ICombatEvent;

// A desk moment heard by a rule: "whenever a form is Approved, gain 4 Block". The event target is the keeper; the
// event amount is the moment's number.
public sealed record FormMomentTriggeredEffectContext(
    CombatState Combat,
    CombatDefinitionRegistry Registry,
    FormMomentCombatEvent CombatEvent,
    CombatantState KeeperCombatant);

public sealed record FormMomentIsTriggerFilter(FormMoment Moment)
    : ITriggeredProgramFilter<FormMomentTriggeredEffectContext>
{
    public bool Matches(FormMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.CombatEvent.Moment == Moment;
    }
}

public sealed record FormKeeperHasStatusTriggerFilter(StatusDefinitionId StatusDefinitionId)
    : ITriggeredProgramFilter<FormMomentTriggeredEffectContext>
{
    public bool Matches(FormMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.KeeperCombatant.Statuses.Any(status => status.DefinitionId == StatusDefinitionId);
    }
}

public static class FormMomentTriggeredEffectTargetResolver
{
    public static TriggeredEffectActionBuildContext CreateActionBuildContext(FormMomentTriggeredEffectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new TriggeredEffectActionBuildContext(
            new CombatantTargetSelectionContext(context.Combat, context.KeeperCombatant, context.CombatEvent.KeeperId),
            new TriggeredEffectActionSource(context.CombatEvent.KeeperId));
    }
}

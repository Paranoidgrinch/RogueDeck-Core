namespace RogueDeck.Core.Combat;

// What a program can do to its source's desk (bnb-content bureaucrat_master.md §5).
public enum FormMove
{
    // Today's next box is stamped, whatever it asks for (a Ratify, "stamp the next box").
    StampNext,
    // Every box left on today's form is stamped: it is Approved.
    ApproveToday,
    // Today's form and tomorrow's change places.
    Swap,
    // Tomorrow's form becomes today's now; a new one is drawn as tomorrow's.
    AdvanceNow,
}

public interface IFormNodeCore : IEffectNode
{
    FormMove Move { get; }
    ICombatantTargetSelector? Keeper { get; }
}

// Keeper: whose desk (null ⇒ the program's source). A rule run from an enemy's seat — its Seal becoming Ratified at
// the player's desk — names the keeper instead.
public sealed class FormNode<TContext> : IFormNodeCore, IEffectNode<TContext>
    where TContext : class
{
    public FormMove Move { get; }
    public ICombatantTargetSelector? Keeper { get; }

    public IReadOnlyList<IEffectNode<TContext>> Children => [];

    public FormNode(FormMove move, ICombatantTargetSelector? keeper = null)
    {
        Move = move;
        Keeper = keeper;
    }

    public IEnumerable<IResultKeyConsumer> GetExpressionConsumers() => [];
}

internal sealed class FormNodeExecutor : IEffectNodeExecutor
{
    public void Execute(IEffectNode node, IEffectExecutionContextCore ctx, CombatState combat,
        Action<CombatState>? onComplete, Action<IEffectNode, CombatState, Action<CombatState>?> dispatch)
    {
        var formNode = (IFormNodeCore)node;
        var keepers = formNode.Keeper is { } selector
            ? selector.ResolveTargetsTraced(ctx, combat).ToList()
            : ctx.BuildContext.Source.SourceCombatantId is { } source ? [source] : [];
        if (combat.DefinitionRegistry is { } registry)
            foreach (var keeper in keepers)
                switch (formNode.Move)
                {
                    case FormMove.StampNext:
                        FormEngine.StampNext(combat, registry, keeper);
                        break;
                    case FormMove.ApproveToday:
                        FormEngine.ApproveToday(combat, registry, keeper);
                        break;
                    case FormMove.Swap:
                        FormEngine.Swap(combat, registry, keeper);
                        break;
                    case FormMove.AdvanceNow:
                        FormEngine.AdvanceNow(combat, registry, keeper);
                        break;
                }
        if (onComplete is not null)
            combat.EnqueueContinuation(onComplete);
    }
}

// What the desk of the program's source looks like right now — for card texts and conditions.
public enum FormField
{
    // Boxes stamped this turn, on any form.
    StampedThisTurn,
    // Boxes of today's form stamped / still open / in all (0 with no form).
    Stamps,
    BoxesLeft,
    Boxes,
    // Forms still in the form pile / filed this fight / Approved this fight.
    FormsLeft,
    FormsFiled,
    Approved,
}

public sealed class FormValueExpression<TContext> : ICombatExpression<TContext, int>
    where TContext : class
{
    public FormField Field { get; }

    public FormValueExpression(FormField field) => Field = field;

    public int Evaluate(EffectExecutionContext<TContext> context, CombatState combat)
    {
        if (context.BuildContext.Source.SourceCombatantId is not { } keeper || combat.DefinitionRegistry is not { } registry
            || FormEngine.RulesFor(registry, combat, keeper) is not { } rules)
            return 0;
        var zones = combat.GetCardZones(keeper);
        var desk = combat.GetDesk(keeper);
        var boxes = desk is not null && FormEngine.Today(combat, registry, rules, keeper, desk) is { } today
            ? today.Boxes.Count
            : 0;
        return Field switch
        {
            FormField.StampedThisTurn => desk?.StampedThisTurn ?? 0,
            FormField.Stamps => boxes == 0 ? 0 : desk!.Stamps,
            FormField.BoxesLeft => boxes == 0 ? 0 : Math.Max(0, boxes - desk!.Stamps),
            FormField.Boxes => boxes,
            FormField.FormsLeft => zones.FormPile.Count,
            FormField.FormsFiled => zones.FiledForms.Count,
            FormField.Approved => desk?.Approved ?? 0,
            _ => 0,
        };
    }
}

// "Was that card moved by an effect, or did it go where a played card goes?" — true when the card-move event that
// fired this trigger was a played (or resolved) card being routed (CardMovedToZoneCombatEvent.AsPlayed), false for a
// card an effect moved, and false wherever there is no single-card move event.
public sealed class TriggerEventCardMovedAsPlayedExpression<TContext> : ICombatExpression<TContext, bool>
    where TContext : class
{
    public bool Evaluate(EffectExecutionContext<TContext> context, CombatState combat) =>
        context.SourceContext is CardMovedToZoneTriggeredEffectContext moved && moved.CombatEvent.AsPlayed;
}

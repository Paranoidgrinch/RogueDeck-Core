namespace RogueDeck.Core.Combat;

// What a program can do to its source's line of brooms (bnb-content zauberlehrling_master.md §2.2). Amount is the
// move's number (a strike's bonus, a Momentum gain, Puddles in or out, an animated broom's extra Momentum, a new
// bucket's extra water); Times how often (strikes, brooms animated).
public enum BroomMove
{
    // The front broom strikes the card's target (the front enemy once that one is gone), Times times, Amount more.
    Strike,
    // Every broom, buckets too, strikes the card's target Times times, Amount more each.
    StrikeEvery,
    // The front broom strikes every enemy, Times times each, Amount more.
    StrikeAll,
    // Every broom that is not a bucket sweeps now (strike the front enemy, fetch water, speed up).
    Sweep,
    // Times new brooms at the back, each with the new-broom Momentum + Amount.
    Animate,
    // Momentum + Amount: the front broom / every broom / every broom but the front one.
    MomentumFront,
    MomentumEvery,
    MomentumOthers,
    // The front broom is Soaked (its next strike deals double) / Restless (it sweeps at its bearer's turn start too).
    SoakFront,
    RestlessFront,
    // Every broom becomes a bucket holding its Momentum + Amount.
    BucketEvery,
    // Puddles + Amount (negative removes; how many were removed is kept for the text after it).
    Puddles,
    // Every Puddle removed (and how many, kept).
    RemoveAllPuddles,
    // The front bucket tips out: its water leaves the Block (how much, kept) and it stands up as a broom.
    TipOutFront,
    // The Overflow comes now.
    Overflow,
    // The front broom splits in two: halves (the front keeps the larger) / both keeping its full Momentum.
    SplitHalf,
    SplitFull,
    // Every broom is Soaked.
    SoakEvery,
    // The broom with the most Momentum moves to the front (the first of equals).
    MoveStrongestFront,
    // The front broom strikes the card's target for its Momentum times Amount (at least 1), Times times.
    StrikeMultiplied,
    // Every broom but the front one gives up to Amount Momentum to the front broom.
    GiveFront,
    // The Times front brooms become buckets, each holding Amount more.
    BucketFront,
    // New brooms until the line is full, each with the new-broom Momentum + Amount.
    AnimateFill,
    // Every bucket tips out (their water together kept, as TipOutFront keeps one).
    TipOutEvery,
    // The front broom strikes the card's target, Amount more; a kill sends the strike on to the next enemy, and so on.
    StrikeChain,
    // Every broom strikes every enemy, and each strike applies Amount Sweepings.
    DustStorm,
    // The card's target is swept out if its HP is at most Amount times its Sweepings.
    SweepOut,
    // Every enemy takes damage equal to its own Sweepings.
    DamageBySweepings,
}

public interface IBroomNodeCore : IEffectNode
{
    BroomMove Move { get; }
    int Times { get; }
    int EvaluateAmount(IEffectExecutionContextCore ctx, CombatState combat);
}

public sealed class BroomNode<TContext> : IBroomNodeCore, IEffectNode<TContext>
    where TContext : class
{
    public BroomMove Move { get; }
    public ICombatExpression<TContext, int>? Amount { get; }
    public int Times { get; }

    public IReadOnlyList<IEffectNode<TContext>> Children => [];

    public BroomNode(BroomMove move, ICombatExpression<TContext, int>? amount = null, int times = 1)
    {
        Move = move;
        Amount = amount;
        Times = Math.Max(1, times);
    }

    public IEnumerable<IResultKeyConsumer> GetExpressionConsumers() => Amount?.GetAllConsumers() ?? [];

    int IBroomNodeCore.EvaluateAmount(IEffectExecutionContextCore ctx, CombatState combat) =>
        Amount?.Evaluate((EffectExecutionContext<TContext>)ctx, combat) ?? 0;
}

internal sealed class BroomNodeExecutor : IEffectNodeExecutor
{
    public void Execute(IEffectNode node, IEffectExecutionContextCore ctx, CombatState combat,
        Action<CombatState>? onComplete, Action<IEffectNode, CombatState, Action<CombatState>?> dispatch)
    {
        var broomNode = (IBroomNodeCore)node;
        var amount = broomNode.EvaluateAmount(ctx, combat);
        var times = broomNode.Times;
        var registry = combat.DefinitionRegistry;
        var source = ctx.BuildContext.Source;
        void Done(CombatState c)
        {
            if (onComplete is not null)
                c.EnqueueContinuation(onComplete);
        }
        if (source.SourceCombatantId is not { } bearer || BroomEngine.RulesFor(registry, combat, bearer) is not { } rules
            || BroomEngine.LineOf(combat, registry, bearer) is not { } line)
        {
            Done(combat);
            return;
        }
        var aim = ctx.BuildContext.TargetSelectionContext.EventTargetId;
        var card = source.SourceCardId;

        switch (broomNode.Move)
        {
            case BroomMove.Strike when line.Front is { } front:
                BroomEngine.Swings(combat, rules, bearer,
                    [.. Enumerable.Repeat(new BroomEngine.Swing(front.Id, aim, amount, false), times)],
                    card, ctx.EffectChain, Done);
                return;
            case BroomMove.StrikeEvery:
                BroomEngine.Swings(combat, rules, bearer,
                    [.. line.Figures.SelectMany(f => Enumerable.Repeat(new BroomEngine.Swing(f.Id, aim, amount, false), times))],
                    card, ctx.EffectChain, Done);
                return;
            case BroomMove.StrikeAll when line.Front is { } front:
                BroomEngine.Swings(combat, rules, bearer,
                    [.. Enumerable.Repeat(new BroomEngine.Swing(front.Id, null, amount, false, All: true), times)],
                    card, ctx.EffectChain, Done);
                return;
            case BroomMove.StrikeMultiplied when line.Front is { } front:
                BroomEngine.Swings(combat, rules, bearer,
                    [.. Enumerable.Repeat(new BroomEngine.Swing(front.Id, aim, 0, false, Factor: Math.Max(1, amount)), times)],
                    card, ctx.EffectChain, Done);
                return;
            case BroomMove.StrikeChain when line.Front is { } front:
                BroomEngine.Swings(combat, rules, bearer,
                    [.. Enumerable.Repeat(new BroomEngine.Swing(front.Id, aim, amount, false, Chain: true), times)],
                    card, ctx.EffectChain, Done);
                return;
            case BroomMove.DustStorm:
                BroomEngine.Swings(combat, rules, bearer,
                    [.. line.Figures.SelectMany(f => Enumerable.Repeat(
                        new BroomEngine.Swing(f.Id, null, 0, false, All: true, Sweepings: Math.Max(0, amount)), times))],
                    card, ctx.EffectChain, Done);
                return;
            case BroomMove.Sweep:
                BroomEngine.SweepAll(combat, rules, bearer, line, onlyRestless: false, ctx.EffectChain, Done);
                return;
            case BroomMove.Animate:
                for (var i = 0; i < times; i++)
                    BroomEngine.Animate(combat, rules, bearer, line, amount);
                break;
            case BroomMove.AnimateFill:
                while (line.Count < rules.MaxBrooms)
                    BroomEngine.Animate(combat, rules, bearer, line, amount);
                break;
            case BroomMove.SplitHalf:
            case BroomMove.SplitFull:
                for (var i = 0; i < times; i++)
                    BroomEngine.Split(combat, rules, bearer, line, broomNode.Move == BroomMove.SplitFull);
                break;
            case BroomMove.SoakEvery:
                foreach (var f in line.Figures)
                    f.Soaked = true;
                break;
            case BroomMove.MoveStrongestFront when line.Count > 0:
                line.MoveToFront(line.Figures.OrderByDescending(f => f.Momentum).First());
                break;
            case BroomMove.GiveFront when line.Front is { } front:
                foreach (var f in line.Figures.Skip(1))
                {
                    var given = Math.Min(Math.Max(0, amount), f.Momentum);
                    f.Momentum -= given;
                    front.Momentum += given;
                }
                break;
            case BroomMove.BucketFront:
                foreach (var f in line.Figures.Take(times).ToList())
                    BroomEngine.MakeBucket(combat, rules, bearer, f, amount);
                break;
            case BroomMove.TipOutEvery:
                BroomEngine.TipOut(combat, bearer, line, [.. line.Figures.Where(f => f.IsBucket)]);
                break;
            case BroomMove.SweepOut when aim is { } swept:
                BroomSweepings.Check(combat, registry!, swept, Math.Max(1, amount));
                break;
            case BroomMove.DamageBySweepings when rules.Sweepings is { } sweepings:
                foreach (var enemy in BroomEngine.Opponents(combat, bearer).ToList())
                {
                    var pile = enemy.Statuses.Where(st => st.DefinitionId == sweepings).Sum(st => st.Stacks);
                    if (pile > 0)
                        combat.EnqueueEffect(new DealDamageEffectRequest(enemy.Id, pile, bearer, card));
                }
                break;
            case BroomMove.MomentumFront when line.Front is { } front:
                front.Momentum = Math.Max(0, front.Momentum + amount);
                break;
            case BroomMove.MomentumEvery:
                foreach (var f in line.Figures)
                    f.Momentum = Math.Max(0, f.Momentum + amount);
                break;
            case BroomMove.MomentumOthers:
                foreach (var f in line.Figures.Skip(1))
                    f.Momentum = Math.Max(0, f.Momentum + amount);
                break;
            case BroomMove.SoakFront when line.Front is { } front:
                front.Soaked = true;
                break;
            case BroomMove.RestlessFront when line.Front is { } front:
                front.Restless = true;
                break;
            case BroomMove.BucketEvery:
                foreach (var f in line.Figures)
                    BroomEngine.MakeBucket(combat, rules, bearer, f, amount);
                break;
            case BroomMove.Puddles:
                BroomEngine.AddPuddles(combat, rules, bearer, line, amount);
                break;
            case BroomMove.RemoveAllPuddles:
                BroomEngine.RemoveAllPuddles(combat, bearer, line);
                break;
            case BroomMove.TipOutFront:
                BroomEngine.TipOut(combat, bearer, line, line.FrontBucket is { } bucket ? [bucket] : []);
                break;
            case BroomMove.Overflow:
                BroomEngine.Overflow(combat, rules, bearer, line);
                break;
        }
        Done(combat);
    }
}

// What the line of brooms of the program's source looks like right now — for card texts and conditions.
public enum BroomField
{
    // Figures in the line, buckets included.
    Brooms,
    Buckets,
    Puddles,
    FrontMomentum,
    // The water in the front bucket (0 with none).
    FrontWater,
    // What the last Puddles removal took / the last tip-out poured.
    PuddlesRemoved,
    WaterTipped,
    Overflows,
}

public sealed class BroomValueExpression<TContext> : ICombatExpression<TContext, int>
    where TContext : class
{
    public BroomField Field { get; }

    public BroomValueExpression(BroomField field) => Field = field;

    public int Evaluate(EffectExecutionContext<TContext> context, CombatState combat)
    {
        if (context.BuildContext.Source.SourceCombatantId is not { } bearer)
            return 0;
        if (combat.GetBroomLine(bearer) is not { } line)
        {
            // Before the line is made (a preview ahead of the first turn): the Old Broom alone.
            if (BroomEngine.RulesFor(combat.DefinitionRegistry, combat, bearer) is not { } rules)
                return 0;
            return Field switch
            {
                BroomField.Brooms => 1,
                BroomField.FrontMomentum => rules.OldBroomMomentum,
                _ => 0,
            };
        }
        return Field switch
        {
            BroomField.Brooms => line.Count,
            BroomField.Buckets => line.Figures.Count(f => f.IsBucket),
            BroomField.Puddles => line.Puddles,
            BroomField.FrontMomentum => line.Front?.Momentum ?? 0,
            BroomField.FrontWater => line.FrontBucket?.Water ?? 0,
            BroomField.PuddlesRemoved => line.PuddlesRemoved,
            BroomField.WaterTipped => line.WaterTipped,
            BroomField.Overflows => line.Overflows,
            _ => 0,
        };
    }
}

namespace RogueDeck.Core.Combat;

// THE BROOMS' RULEBOOK, as content writes it (bnb-content zauberlehrling_master.md §2). Whoever wears the Bearer
// status fights with a line of brooms in front of him: they sweep at the end of his turn, his Block stands in front
// of him as buckets, and the water they fetch rises to an Overflow. One per game, carried by the run blueprint into
// every fight's registry (CombatDefinitionRegistry.Brooms); a game without it has no brooms, and nothing here runs.
//
// Every number is the design's balance draft.
public sealed record BroomRules
{
    // Whoever wears this status fights with a broom line.
    public required StatusDefinitionId Bearer { get; init; }

    // The Old Broom he starts every fight with, and every broom animated after it.
    public int OldBroomMomentum { get; init; } = 3;
    public int NewBroomMomentum { get; init; } = 2;
    // Brooms and buckets together. A broom that has no room gives its Momentum to the back broom instead.
    public int MaxBrooms { get; init; } = 5;

    // What a sweep adds: Momentum to the broom that swept, Puddles to its bearer.
    public int SweepMomentum { get; init; } = 1;
    public int SweepPuddles { get; init; } = 1;

    // The Overflow: at OverflowAt Puddles, OverflowDamage to every enemy and to the bearer, past Block; then the
    // Puddles go back to 0.
    public int OverflowAt { get; init; } = 10;
    public int OverflowDamage { get; init; } = 10;

    // The Old Broom is never lost: a broken Old Broom stands up again at its bearer's next turn with this Momentum.
    public int OldBroomReturnMomentum { get; init; } = 1;

    // An enemy wearing this takes double from the next Overflow, which then takes it off.
    public StatusDefinitionId? Doused { get; init; }

    // A pile on an enemy that never decays: when its HP is at or below its stacks, it is swept out (BroomSweepings).
    // Checked by the engine, not by the status, because a status never hears its own application.
    public StatusDefinitionId? Sweepings { get; init; }

    // How rites and relics bend these rules: each bend is carried by a status on the bearer (a rite's, or the hidden
    // one a relic hands out when the fight opens) and counts that status's stacks, times PerStack. A flag bend is on
    // while its sum is above 0. Read live, so a rite played mid-fight bends the rest of it.
    public IReadOnlyList<BroomBend> Bends { get; init; } = [];
}

public sealed record BroomBend(StatusDefinitionId Status, BroomBendKind Kind, int PerStack = 1);

public enum BroomBendKind
{
    // Brooms that are animated / made by a split start with this much more Momentum (a split: both halves).
    AnimateMomentum,
    SplitMomentum,
    // A sweep gives this much more Momentum / Puddles. NoSweepMomentum (flag): a sweep gives no Momentum at all.
    SweepMomentum,
    NoSweepMomentum,
    SweepPuddles,
    // Every new bucket holds this much more water.
    BucketWater,
    // Flags on a bucket that a hit overflows: it empties and stays (its broom is not lost); EmptyAddsPuddles adds that
    // many Puddles as it does; a bucket that breaks stops the rest of the hit.
    BucketsEmpty,
    EmptyAddsPuddles,
    BreakStopsHit,
    // Flags: buckets sweep too; Block goes into every bucket, not only the front one.
    BucketsSweep,
    BlockIntoEveryBucket,
    // Buckets gain this much Momentum at the end of the bearer's turn.
    BucketMomentum,
    // The Overflow: this much more damage to enemies per stack as a multiple (1 = double), and its threshold and
    // damage moved by this much.
    OverflowEnemyFactor,
    OverflowAt,
    OverflowDamage,
    // Flags: sweeps hit the enemy with the lowest HP, not the front one; the front broom's strikes hit every enemy;
    // every broom is Restless.
    SweepLowestHealth,
    FrontStrikesAll,
    AllRestless,
    // At the end of the bearer's turn, if no broom swept, this many Puddles are removed.
    DryTurnDrain,
    // Enemies are swept out at this many more times their Sweepings (1 = twice).
    SweepOutFactor,
    // The fight's opening line: the Old Broom with this much more Momentum, Restless (flag); this many more brooms;
    // this many Puddles.
    OldBroomMomentum,
    OldBroomRestless,
    StartBrooms,
    StartPuddles,
}

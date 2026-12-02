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
}

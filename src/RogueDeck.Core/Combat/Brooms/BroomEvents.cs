namespace RogueDeck.Core.Combat;

// What the line of brooms did, for the rules that listen (rites and relics) and for the screen.

// A broom swept: struck, fetched water, sped up.
public sealed record BroomSweptCombatEvent(CombatantId BearerId, int FigureId) : ICombatEvent;

// A bucket was hit for more than it held and broke. WasOld: the Old Broom, which stands up again next turn.
public sealed record BucketBrokenCombatEvent(CombatantId BearerId, int FigureId, bool WasOld) : ICombatEvent;

// A new broom joined the line.
public sealed record BroomAnimatedCombatEvent(CombatantId BearerId, int FigureId) : ICombatEvent;

// The Overflow came (its damage is on its way as hits of its own).
public sealed record OverflowResolvedCombatEvent(CombatantId BearerId, int Damage) : ICombatEvent;

// An enemy's HP met its Sweepings: it was swept out (the lethal hit is on its way).
public sealed record SweptOutCombatEvent(CombatantId TargetCombatantId, int Sweepings) : ICombatEvent;

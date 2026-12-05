namespace RogueDeck.Core.Combat;

public enum CombatResult
{
    Ongoing,
    Victory,
    Defeat,
    Draw,
    Aborted
}

public enum CombatTurnPhase
{
    WaitingToStartTurn,
    TurnInProgress
}

public enum DamageKind
{
    Direct,
    DamageOverTime,
    Reflected,
    // A price the target pays itself ("lose 3 HP" on its own card): not a blow, so the HP-loss ceilings
    // (PassiveModifierPipeline.HealthLoss — segmented health, "nothing harms you until your next turn") let it
    // through whole. Like DamageOverTime it is untouched by modifiers restricted to Direct.
    Cost
}

public enum CombatantLifecycleState
{
    Alive,
    Downed,
    Dead,
    Removed,
    Escaped,
    Banished
}

public enum StatusVisibility
{
    Visible,
    Hidden,
    DebugOnly
}

public enum StatusPolarity
{
    Buff,
    Debuff,
    Neutral
}

public enum StatusStackingBehavior
{
    CreateSeparateInstance,
    MergeWithExistingInstance
}

// A combatant's cell on the optional 2D combat grid. Absent (null Position) means the combatant is not placed —
// the default, in which the engine behaves exactly as the flat team arena it always has. When present, X is the
// column/lane and Y the depth/row; selectors interpret "front/back" team-relative. Cells are non-exclusive (a
// coordinate is a label; several combatants may share one). Purely opt-in: no engine code reads Position until the
// positional selectors/effects (added additively in later phases) are used by content.
public readonly record struct CombatPosition(int X, int Y);

// How a positional movement node (P2) computes its destination for each moved combatant. ToAbsolute reads two
// coordinate expressions (X, Y); the other modes step a distance along the depth (Y) axis: TowardEnemies /
// AwayFromEnemies use the mover's team-relative forward direction, PushFromSource / PullToSource use the
// source→mover depth direction (push = away from the source, pull = toward it). All are opt-in and no-op for an
// unplaced mover.
public enum MovementMode
{
    ToAbsolute,
    TowardEnemies,
    AwayFromEnemies,
    PushFromSource,
    PullToSource,
}

// A grid axis for positional reads (P3): X = column/lane, Y = depth/row.
public enum GridAxis
{
    X,
    Y,
}

public interface IEffectRequest
{
}

public interface ICombatEvent
{
}

public sealed record CombatLogEntry(
    int Round,
    int Turn,
    string Type,
    string Message
);

public sealed class HealthState
{
    public int Current { get; private set; }
    public int Max { get; private set; }

    public HealthState(int current, int max)
    {
        if (max <= 0)
            throw new ArgumentOutOfRangeException(nameof(max), "Max HP must be greater than 0.");

        if (current < 0)
            throw new ArgumentOutOfRangeException(nameof(current), "Current HP cannot be negative.");

        if (current > max)
            throw new ArgumentOutOfRangeException(nameof(current), "Current HP cannot exceed Max HP.");

        Current = current;
        Max = max;
    }

    public void SetCurrent(int value)
    {
        if (value < 0)
            throw new ArgumentOutOfRangeException(nameof(value), "Current HP cannot be negative.");

        if (value > Max)
            throw new ArgumentOutOfRangeException(nameof(value), "Current HP cannot exceed Max HP.");

        Current = value;
    }

    public void SetMax(int value)
    {
        if (value <= 0)
            throw new ArgumentOutOfRangeException(nameof(value), "Max HP must be greater than 0.");

        Max = value;

        if (Current > Max)
            Current = Max;
    }
}

public sealed class ValuePoolState
{
    public int Current { get; private set; }
    public int? Max { get; private set; }
    public bool CanExceedMax { get; }

    public ValuePoolState(int current, int? max = null, bool canExceedMax = false)
    {
        if (current < 0)
            throw new ArgumentOutOfRangeException(nameof(current), "Pool value cannot be negative.");

        if (max is < 0)
            throw new ArgumentOutOfRangeException(nameof(max), "Pool max cannot be negative.");

        if (max.HasValue && current > max.Value && !canExceedMax)
            throw new ArgumentOutOfRangeException(nameof(current), "Pool value cannot exceed max.");

        Current = current;
        Max = max;
        CanExceedMax = canExceedMax;
    }

    // Rebuilding a pool from a snapshot. A snapshot is a FACT — the engine produced that state and wrote it
    // down — so restoring it is not a request that may be refused. The ordinary constructor rejects a value
    // above the ceiling, which is right for anything asking to create one and wrong for anything reading one
    // back: a pool deliberately overfilled (energy carried into tomorrow by decree) would be unrestorable,
    // and the fight would simply stop the next time the replay moved its baseline.
    public static ValuePoolState Restored(int current, int? max, bool canExceedMax)
    {
        var pool = new ValuePoolState(0, max, canExceedMax);
        pool.SetCurrent(Math.Max(0, current), allowExceedingMax: true);
        return pool;
    }

    public void SetCurrent(int value) => SetCurrent(value, allowExceedingMax: false);

    // allowExceedingMax is the deliberate overfill: a caller that KNOWS it is suspending the ceiling rather
    // than ignoring it. Energy that carries from one turn to the next is the case it exists for — a pool that
    // refills to its max cannot also keep what was left in it without briefly standing above that max. The
    // ceiling is not changed and reasserts itself at the next ordinary refill.
    //
    // ⚠⚠ A POOL THAT IS ALREADY OVER ITS CEILING MAY STILL BE SPENT FROM. The guard refuses a write that
    // RAISES the value above the ceiling; it must not refuse one that LOWERS an overfilled pool, because such
    // a write does not create the overfill — it is paying it down, toward the ceiling the guard is protecting.
    // Without this the deliberate overfill above is a trap: the decree "what is unspent passes into tomorrow"
    // hands the player 6 energy over a ceiling of 3, and the next card they play writes back 5 through the
    // ordinary overload and THROWS — the card is lost, the fight reports a problem, and nothing in the rule
    // the player can see says why. Found by the run simulator against Enlil, Voice of the Unalterable Decree
    // (act V), where it read as a fault in whichever card happened to be played first that turn.
    public void SetCurrent(int value, bool allowExceedingMax)
    {
        if (value < 0)
            throw new ArgumentOutOfRangeException(nameof(value), "Pool value cannot be negative.");

        var raisesAboveMax = Max.HasValue && value > Max.Value && value > Current;
        if (raisesAboveMax && !CanExceedMax && !allowExceedingMax)
            throw new ArgumentOutOfRangeException(nameof(value), "Pool value cannot exceed max.");

        Current = value;
    }

    public void SetMax(int? value)
    {
        if (value is < 0)
            throw new ArgumentOutOfRangeException(nameof(value), "Pool max cannot be negative.");

        Max = value;

        if (Max.HasValue && Current > Max.Value && !CanExceedMax)
            Current = Max.Value;
    }
}


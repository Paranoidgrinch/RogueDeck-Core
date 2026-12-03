namespace RogueDeck.Core.Combat;

// What the line of brooms did, for the rules that listen (rites and relics: TriggerEvent.Broom*, Overflow, SweptOut,
// Puddles*) and for the screen. One event for every moment, so one trigger context serves them all.
public enum BroomMoment
{
    // A broom swept: struck, fetched water, sped up.
    Swept,
    // A bucket was hit for more than it held and broke. Amount 1: the Old Broom, which stands up again next turn.
    BucketBroken,
    // A new broom joined the line.
    Animated,
    // A broom struck an enemy (Target) for Amount, a sweep's strike included.
    Struck,
    // The Overflow came (Amount: its damage, on its way as hits of its own).
    Overflow,
    // An enemy (Target) was swept out by its Sweepings (Amount: the pile). Told to every broom bearer opposing it.
    SweptOut,
    // Puddles came in / went out (Amount: how many). The Overflow taking them back to 0 is neither.
    PuddlesAdded,
    PuddlesRemoved,
}

public sealed record BroomMomentCombatEvent(
    CombatantId BearerId, BroomMoment Moment, int Amount = 0, CombatantId? TargetId = null, int FigureId = 0)
    : ICombatEvent;

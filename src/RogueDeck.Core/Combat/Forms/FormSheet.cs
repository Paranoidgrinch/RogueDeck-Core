using System.Text.Json.Serialization;

namespace RogueDeck.Core.Combat;

// ── A FORM ───────────────────────────────────────────────────────────────────────────────────────────────
// A card that is not played but FILLED IN (bnb-content bureaucrat_master.md §2): it waits in its own pile, comes to
// its keeper's desk, and asks for a row of boxes in a fixed order. Stamping the last box Approves it — its program
// runs then, as its reward. A card with a sheet is a form wherever it is: the fight deals it into the form pile, never
// into the draw pile, so it is never drawn into a hand and never played.

// What one box asks for. The engine knows four kinds; content names them (a Deed box is Played with the deed tag).
public enum FormBoxKind
{
    // A card with Tag is played (or a Queued one resolves).
    Played,
    // Any card is played (or a Queued one resolves).
    Any,
    // A card of the keeper's is moved to the Exhaust pile by an effect (not by being played).
    Exhausted,
    // Some living opponent of the keeper has Status (at least one stack) while this is the next box.
    OpponentStatus,
}

public sealed record FormBox(
    FormBoxKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TagId? Tag = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StatusDefinitionId? Status = null);

public sealed record FormSheet
{
    // The boxes, in the order they must be stamped.
    public IReadOnlyList<FormBox> Boxes { get; init; } = [];

    // An Approved form normally goes to the filed forms for the rest of the fight; this one goes back into the form
    // pile instead, to come round again.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Returns { get; init; }
}

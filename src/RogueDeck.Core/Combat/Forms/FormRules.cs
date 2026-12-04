namespace RogueDeck.Core.Combat;

// THE DESK'S RULEBOOK, as content writes it (bnb-content bureaucrat_master.md §2). Whoever wears the Keeper status
// keeps a desk: his forms (cards with a FormSheet) wait in the form pile; turn 1 brings two to the desk, today's and
// tomorrow's, and every later turn tomorrow's moves up and a new one is drawn. Cards stamp today's boxes in order;
// the last stamp Approves the form. One per game, carried by the run blueprint into every fight's registry
// (CombatDefinitionRegistry.Forms); a game without it has no desk, and nothing here runs.
public sealed record FormRules
{
    // Whoever wears this status keeps a desk.
    public required StatusDefinitionId Keeper { get; init; }

    // Forms drawn when the keeper's first turn starts: today's and tomorrow's.
    public int FirstDraw { get; init; } = 2;

    // How rites and relics bend these rules: each bend is carried by a status on the keeper (a rite's, or the hidden
    // one a relic hands out) and counts that status's stacks, times PerStack. A flag bend is on while its sum is above
    // 0. Read live, so a rite played mid-fight bends the rest of it.
    public IReadOnlyList<FormBend> Bends { get; init; } = [];
}

public sealed record FormBend(StatusDefinitionId Status, FormBendKind Kind, int PerStack = 1);

public enum FormBendKind
{
    // Flag: the keeper's first card each turn (played, or a Queued one resolving) stamps the next box, whatever it asks.
    FirstCardStampsAny,
    // Flag: when a form is Approved, the next form to become today's starts with its first box stamped.
    CarryFirstStamp,
    // Forms have this many boxes fewer (never fewer than one), the last ones dropped.
    FewerBoxes,
    // Flag: an unfinished form keeps its stamps when it leaves today's place, and has them again when it comes back.
    KeepStamps,
    // Flag: the keeper cannot see tomorrow's form (read by the screen only).
    HideTomorrow,
}

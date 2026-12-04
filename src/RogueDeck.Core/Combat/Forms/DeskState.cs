namespace RogueDeck.Core.Combat;

// ── THE DESK ─────────────────────────────────────────────────────────────────────────────────────────────
// What lies on a keeper's desk (FormRules): today's form and tomorrow's — card instances in CardZone.Desk — and how
// far today's has been stamped. The form pile (CardZone.FormPile) holds the forms still to come, the filed forms
// (CardZone.FiledForms) those Approved this fight. All of it is fight state: captured in the snapshot, hashed,
// restored.
public sealed class DeskState
{
    public CardInstanceId? TodayId { get; internal set; }
    public CardInstanceId? TomorrowId { get; internal set; }

    // Boxes of today's form stamped so far (from the front).
    public int Stamps { get; internal set; }

    // Boxes stamped this turn, on any form ("for each box stamped this turn").
    public int StampedThisTurn { get; internal set; }

    // The keeper has played (or resolved) a card this turn — the first-card bend is spent.
    public bool FirstCardSeen { get; internal set; }

    // The next form to become today's starts with its first box stamped (a bend, set by an Approval).
    public bool CarryStamp { get; internal set; }

    // Today's form is complete and waits for the action that stamped its last box to finish.
    public bool PendingApproval { get; internal set; }

    // The first draw of the fight has been made.
    public bool Opened { get; internal set; }

    // Forms Approved this fight.
    public int Approved { get; internal set; }

    public DeskSnapshot Capture(CombatantId owner) => new(
        owner, TodayId, TomorrowId, Stamps, StampedThisTurn, FirstCardSeen, CarryStamp, PendingApproval, Opened, Approved);

    public static DeskState Restore(DeskSnapshot s) => new()
    {
        TodayId = s.TodayId,
        TomorrowId = s.TomorrowId,
        Stamps = s.Stamps,
        StampedThisTurn = s.StampedThisTurn,
        FirstCardSeen = s.FirstCardSeen,
        CarryStamp = s.CarryStamp,
        PendingApproval = s.PendingApproval,
        Opened = s.Opened,
        Approved = s.Approved,
    };
}

public sealed record DeskSnapshot(
    CombatantId Owner,
    CardInstanceId? TodayId,
    CardInstanceId? TomorrowId,
    int Stamps,
    int StampedThisTurn,
    bool FirstCardSeen,
    bool CarryStamp,
    bool PendingApproval,
    bool Opened,
    int Approved);

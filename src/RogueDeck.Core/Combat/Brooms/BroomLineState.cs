using System.Collections.Immutable;

namespace RogueDeck.Core.Combat;

// ── THE LINE OF BROOMS ───────────────────────────────────────────────────────────────────────────────────
// What stands in front of a broom bearer (BroomRules): an ordered line of figures, front first. Every figure is a
// broom or, while it stands still, a bucket. A broom sweeps at the end of its bearer's turn; a bucket holds water,
// and the water of all the buckets together IS the bearer's Block — the Block pool stays an ordinary pool on the
// bearer, and the buckets only say how it is split (BroomEngine keeps the two equal). So everything the rest of the
// game does with Block works for the bearer unchanged, and enemies, which only ever aim at combatants, never aim at a
// broom: the figures are not combatants.
//
// Next to the figures the line keeps the bearer's Puddles (the rising water) and what card texts read right after a
// move (how many Puddles were removed, how much water was tipped out). All of it is fight state: captured in the
// snapshot, hashed, restored.
public sealed class BroomFigure
{
    public BroomFigure(int id, int momentum, bool isOld = false)
    {
        Id = id;
        Momentum = Math.Max(0, momentum);
        IsOld = isOld;
    }

    // Unique within its line for the whole fight, so a figure keeps its identity through moves and splits.
    public int Id { get; }
    public int Momentum { get; internal set; }
    public bool IsBucket { get; internal set; }
    // The share of the bearer's Block this bucket holds. Always 0 on a broom.
    public int Water { get; internal set; }
    // Sweeps again at the start of its bearer's turn.
    public bool Restless { get; internal set; }
    // Its next strike deals double.
    public bool Soaked { get; internal set; }
    // The broom the bearer started the fight with: never lost for good.
    public bool IsOld { get; }

    internal BroomFigureSnapshot Capture() => new(Id, Momentum, IsBucket, Water, Restless, Soaked, IsOld);

    internal static BroomFigure Restore(BroomFigureSnapshot s) =>
        new(s.Id, s.Momentum, s.IsOld) { IsBucket = s.IsBucket, Water = s.Water, Restless = s.Restless, Soaked = s.Soaked };
}

public sealed class BroomLineState
{
    private readonly List<BroomFigure> _figures = new();

    public IReadOnlyList<BroomFigure> Figures => _figures;
    public int Puddles { get; internal set; }

    // The Old Broom broke and stands up again at the bearer's next turn.
    public bool OldBroomDown { get; internal set; }
    // The fight's opening bends (relics handed out as the first turn starts) have been laid on the line.
    public bool Opened { get; internal set; }
    public int NextFigureId { get; internal set; } = 1;

    // What the last move left for the card text after it ("deal that much damage").
    public int PuddlesRemoved { get; internal set; }
    public int WaterTipped { get; internal set; }

    // This combat: Overflows that came, brooms lost for good (the Old Broom's breaks not counted).
    public int Overflows { get; internal set; }
    public int BroomsLost { get; internal set; }

    public int Count => _figures.Count;
    public int TotalWater => _figures.Sum(f => f.Water);
    public BroomFigure? Front => _figures.Count > 0 ? _figures[0] : null;
    public BroomFigure? FrontBucket => _figures.FirstOrDefault(f => f.IsBucket);
    public BroomFigure? FrontBroom => _figures.FirstOrDefault(f => !f.IsBucket);

    internal BroomFigure Add(int momentum, bool isOld = false, int? at = null)
    {
        var figure = new BroomFigure(NextFigureId++, momentum, isOld);
        if (at is { } index)
            _figures.Insert(Math.Clamp(index, 0, _figures.Count), figure);
        else
            _figures.Add(figure);
        return figure;
    }

    internal void Remove(BroomFigure figure) => _figures.Remove(figure);

    internal void MoveToFront(BroomFigure figure)
    {
        if (_figures.Remove(figure))
            _figures.Insert(0, figure);
    }

    public BroomLineSnapshot Capture(CombatantId owner) => new(
        owner,
        [.. _figures.Select(f => f.Capture())],
        Puddles, OldBroomDown, NextFigureId, PuddlesRemoved, WaterTipped, Overflows, BroomsLost, Opened);

    public static BroomLineState Restore(BroomLineSnapshot s)
    {
        var line = new BroomLineState
        {
            Puddles = s.Puddles,
            OldBroomDown = s.OldBroomDown,
            NextFigureId = s.NextFigureId,
            PuddlesRemoved = s.PuddlesRemoved,
            WaterTipped = s.WaterTipped,
            Overflows = s.Overflows,
            BroomsLost = s.BroomsLost,
            Opened = s.Opened,
        };
        if (!s.Figures.IsDefault)
            foreach (var figure in s.Figures)
                line._figures.Add(BroomFigure.Restore(figure));
        return line;
    }
}

public sealed record BroomFigureSnapshot(
    int Id, int Momentum, bool IsBucket, int Water, bool Restless, bool Soaked, bool IsOld);

public sealed record BroomLineSnapshot(
    CombatantId Owner,
    ImmutableArray<BroomFigureSnapshot> Figures,
    int Puddles,
    bool OldBroomDown,
    int NextFigureId,
    int PuddlesRemoved,
    int WaterTipped,
    int Overflows,
    int BroomsLost,
    bool Opened = false);

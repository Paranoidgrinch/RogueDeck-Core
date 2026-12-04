using System.Diagnostics;
using RogueDeck.Core.Combat;
using RogueDeck.Run;
using RogueDeck.Sandbox.Composition;
using RogueDeck.Sandbox.Run;
using RogueDeck.Scenario.Scripting;

namespace RogueDeck.Bot;

// How a walk ends when the runner itself calls it off — a turn that will not end, a fight that will not
// finish, an answer budget spent. Under the replay seat these were `break`s out of a poll loop; a seat the
// engine calls has no loop to break out of, so it unwinds the runner instead. Caught by whoever started the
// walk, and never by the run.
internal sealed class BotStopException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

// ── WHAT THE RUNNER THINKS, WITH NO SEAT UNDER IT ────────────────────────────────────────────────────────
// Every decision the bot makes and every number it reports lives here, and NOTHING about how the decision
// reaches the engine does. There are two seats:
//
//   the REPLAY seat (RunBot.Play)     — polls a parked InteractiveRunSession and hands each answer back
//                                       through the same methods the mouse uses;
//   the DIRECT seat (BotSeat)         — IS the collaborator the engine asks, and answers inline.
//
// Both ask this object the same questions in the same order, so the two walks draw the same numbers out of
// the same Random and end in the same room. That equality is the gate on R5, and it is also the strongest
// statement the project has ever made that replay and direct play are the same game.
//
// ⚠⚠ THE ORDER THE RANDOM IS DRAWN IN IS PART OF THE CONTRACT. A card is chosen before its target, and a
// target is drawn ONLY when a card was chosen. Move one draw — even into a branch that looks equivalent —
// and the two seats stop playing the same game from the same seed.
//
// ⚠ IT IS THE DICE PLAYER AND NOTHING ELSE. Balance is measured fight by fight (FightPlanner), not by a
// runner walking whole runs; what this one is for is COVERAGE — a batch that touches content a careful
// player would never reach — and the golden set, which is recorded through exactly these draws.
internal sealed class BotMind
{
    private readonly RunPlayback _play;
    private readonly BotOptions _options;
    private readonly IBotLog _log;
    private readonly Random _rng;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public BotMind(RunPlayback play, BotOptions options, IBotLog log)
    {
        _play = play ?? throw new ArgumentNullException(nameof(play));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _rng = new Random(options.Seed);
    }

    // ── What the report is made of ───────────────────────────────────────────────────────────────────────
    public int Step;
    public string Reason = "the run finished";
    public string Crash = "";
    public bool Stopped;
    public int Problems;
    public int Fights;
    public int Acts = 1;
    public int DamageTaken;
    public int Healed;
    public double Seconds => _clock.Elapsed.TotalSeconds;
    public readonly List<string> Rooms = [];
    public readonly BenchTally Bench = new();

    // The wand's Exhaustion when this turn was first seen, so its end can say what the turn's casts added.
    private int? _exhaustionAtTurnStart;

    // Every room entered as "<act>:<node id>", in order. Rooms says what KIND of room each one was, which is
    // what a report reads; this says WHICH ROOM, which is what the map oracle needs to find the walk again on
    // the map it surveyed. Two lists because the first is a contract golden.sh diffs and the second is not.
    public readonly List<string> Walked = [];

    public readonly Dictionary<int, int> HealthAtActBoss = [];
    public readonly Dictionary<int, int> DamageAtActBoss = [];

    // WHERE THE RUN WAS STANDING, in the words the log uses. A run that dies has one thing worth knowing
    // about it beyond the fact — the room it died in — and by the time anyone asks, the run is over and the
    // map is gone. So it is kept as it goes past.
    public string Where = "—";
    public string WhereRole = "—";

    private int _loggedNarration;
    private string? _lastRoom;
    private int _hpBeforeRoom;
    private int _hpLastSeen;

    // ── The guards ───────────────────────────────────────────────────────────────────────────────────────
    // Never re-offer a play the engine refused; never repeat a play that moved nothing on the table (a card
    // may put a copy of itself back in hand for ever); give both the turn and the fight a ceiling.
    private bool _inFight;
    private int _turn;
    private int _playsThisTurn;
    private readonly HashSet<CardInstanceId> _refused = [];
    private readonly HashSet<string> _barren = new(StringComparer.Ordinal);
    private string? _lastPlayed;
    private string _tableBeforeThePlay = "";

    private void NewTurn()
    {
        _exhaustionAtTurnStart = null;
        _playsThisTurn = 0;
        _lastPlayed = null;
        _refused.Clear();
        _barren.Clear();
    }

    // The header line: who is walking, from what number, with what.
    public void Opening(RunState run)
    {
        ArgumentNullException.ThrowIfNull(run);
        _hpLastSeen = run.Health.Current;
        _log.Line($"sim: policy=random seed={_options.Seed} maps={_options.Maps} "
            + $"character={_options.Character ?? "—"} "
            + $"hp={run.Health.Current}/{run.Health.Max} deck={run.Deck.Count} "
            + $"relics={string.Join(",", run.Relics.Select(r => r.Id.Value))}");
    }

    // ── EVERYTHING THAT IS NOTICED RATHER THAN DECIDED ───────────────────────────────────────────────────
    // Run once per answer, before the answer, by both seats: the engine's own narration since last time
    // (Narrate is its own method only because the replay seat reads its session's Error between the two),
    // what the health did, whether the walk has entered a new room, whether a fight has just ended. The
    // order matters — the log is read as a story, and a room line after the fight line inside it is a lie.
    public void Narrate(RunState run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var narration = run.Log;
        // ⚠ A RESTORED RUN'S LOG STARTS AGAIN. The replay seat moves its baseline by rebuilding the run from
        // a snapshot, and the rebuilt run carries a SHORTER log — so a mark kept from before it would sit
        // past the end and silently swallow everything the run said next, until the log grew back past it.
        // What was printed stays printed; the mark simply cannot stand beyond what there is to read.
        if (_loggedNarration > narration.Count)
            _loggedNarration = narration.Count;
        for (; _loggedNarration < narration.Count; _loggedNarration++)
            _log.Line($"    | {narration[_loggedNarration].Message}");
    }

    public void Observe(RunState run, bool fighting)
    {
        ArgumentNullException.ThrowIfNull(run);

        var hpNow = run.Health.Current;
        if (hpNow < _hpLastSeen)
            DamageTaken += _hpLastSeen - hpNow;
        else if (hpNow > _hpLastSeen)
            Healed += hpNow - _hpLastSeen;
        _hpLastSeen = hpNow;

        if (run.CurrentNodeId?.Value is { } here && here != _lastRoom)
        {
            _lastRoom = here;
            var node = run.Map.Nodes.FirstOrDefault(n => n.Id.Value == here);
            var role = node is null ? "?" : MapRole.Of(node);
            Where = RunBot.Where(run);
            WhereRole = role;
            Rooms.Add($"{run.ActNumber}:{role}");
            Walked.Add($"{run.ActNumber}:{here}");
            Acts = Math.Max(Acts, run.ActNumber);
            var spent = _hpBeforeRoom == 0 ? 0 : _hpBeforeRoom - run.Health.Current;
            _hpBeforeRoom = run.Health.Current;
            if (node is not null && node.HasTag(MapNodeTags.Boss))
            {
                HealthAtActBoss[run.ActNumber] = run.Health.Current;
                DamageAtActBoss[run.ActNumber] = DamageTaken;
            }
            _log.Line($"[{_clock.Elapsed.TotalSeconds,6:0.0}s {Step,5}] ROOM {RunBot.Where(run)} {role} "
                + $"cost={spent} hp={run.Health.Current}/{run.Health.Max} "
                + $"gold={run.GetResource(StandardRunIds.Gold)} "
                + $"deck={run.Deck.Count} relics={run.Relics.Count}");
        }

        if (!fighting && _inFight)
        {
            _inFight = false;
            Bench.FightsEnded++;
            Bench.FightTurns += _turn + 1;
            if (run.Health.Current > 0)
                Bench.FightsWon++;
            _log.Line($"  fight ends: hp={run.Health.Current}/{run.Health.Max} after {_turn} turns");
            _turn = 0;
            NewTurn();
        }
    }

    // The answer budget, checked exactly where the replay seat's `for` checked it: before an answer, never
    // after one.
    public void CheckBudget(RunState run)
    {
        if (Step < _options.Budget)
            return;
        Reason = $"the step budget ran out at {RunBot.Where(run)}";
        Stopped = true;
        throw new BotStopException(Reason);
    }

    // The first sight of a fight, named by who is in it.
    public void FightStarts(RunState run, InteractiveCombat combat)
    {
        ArgumentNullException.ThrowIfNull(combat);
        if (_inFight)
            return;
        _inFight = true;
        Fights++;
        var enemies = combat.State.Combatants
            .Where(c => c.Id != combat.HeroId)
            .Select(c => $"{c.Id.value}({c.Health.Current})");
        _log.Line($"  FIGHT {RunBot.Where(run)} vs {string.Join(" ", enemies)}");
    }

    // ── The decisions ────────────────────────────────────────────────────────────────────────────────────

    public IReadOnlyList<int> OptionPicks(IReadOnlyList<string> options, int count)
    {
        ArgumentNullException.ThrowIfNull(options);
        var picks = RunBot.Pick(_rng, options.Count, count);
        _log.Line($"    option {string.Join(",", picks)} of {options.Count}");
        return picks;
    }

    public IReadOnlyList<int> CardChoicePicks(IReadOnlyList<CardInstance> cards, int count)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var picks = RunBot.Pick(_rng, cards.Count, count);
        _log.Line($"    card-choice {string.Join(",", picks.Select(i => cards[i].DefinitionId.value))}");
        return picks;
    }

    // What to do with the turn: a card and who at, or nothing — which means end it.
    public CardPlay? ChoosePlay(InteractiveCombat combat)
    {
        ArgumentNullException.ThrowIfNull(combat);

        // A play only counts as barren once it has fully resolved, which is the answer AFTER it was made.
        if (_lastPlayed is { } finished)
        {
            if (RunBot.TableState(combat) == _tableBeforeThePlay)
                _barren.Add(finished);
            _lastPlayed = null;
        }

        var hero = combat.State.GetCombatant(combat.HeroId);
        _exhaustionAtTurnStart ??= combat.State.GetWand(combat.HeroId)?.Exhaustion;
        var playable = combat.Hand
            .Where(c => !_refused.Contains(c.Id) && !_barren.Contains(c.DefinitionId.value)
                && RunBot.CanPay(_play, hero, c.DefinitionId.value))
            .ToList();
        var living = combat.State.Combatants
            .Where(c => c.Id != combat.HeroId && c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)
            .ToList();
        // A keeper of a desk (FormRules) plays to today's form when he can: among the cards that stamp its next box,
        // if there are any. The same draws from the dice either way, so nobody else's walk moves.
        if (DeskView.NextBox(combat.State, combat.Registry, combat.HeroId) is { } box)
        {
            var fitting = playable.Where(c => box.Kind == FormBoxKind.Any
                || (box.Kind == FormBoxKind.Played && box.Tag is { } tag
                    && combat.Registry.CardDefinitions.TryGetValue(c.DefinitionId, out var definition)
                    && !definition.QueueOnPlay && definition.Tags.Contains(tag))).ToList();
            if (fitting.Count > 0)
                playable = fitting;
        }
        // A random player ends the turn early sometimes — the same hand played to the last point every time
        // never shows what a held card does on the enemy's turn.
        var card = playable.Count > 0 && _rng.NextDouble() > 0.12
            ? playable[_rng.Next(playable.Count)]
            : null;
        if (card is null)
            return null;

        var target = living.Count == 0 ? (CombatantId?)null : living[_rng.Next(living.Count)].Id;
        _tableBeforeThePlay = RunBot.TableState(combat);
        _lastPlayed = card.DefinitionId.value;
        _log.Line($"    play {card.DefinitionId.value} -> {target?.value ?? "—"} "
            + $"(hp {hero.Health.Current}, hand {combat.Hand.Count})");
        return new CardPlay(card, target, combat.Steps.Count);
    }

    // What the fight recorded about the play that was just made — and whether the turn has now gone on longer
    // than any turn goes on.
    public void AfterPlay(RunState run, InteractiveCombat? combat, CardPlay play)
    {
        ArgumentNullException.ThrowIfNull(play);
        foreach (var bad in (combat?.Steps ?? []).Skip(play.StepsBefore).Where(s => s.HasProblems))
        {
            // Two of these are the engine working, not failing: a card the rules REFUSE (a random player
            // will try a curse) and a card that PARKS to ask its own question (the replay seat reports the
            // park as a throw, and the prompt the bot answers next arrives right behind it — the direct seat
            // never raises one at all, because nothing parks there). Everything else is a finding.
            var text = string.Join(" | ", bad.Problems);
            var expected = text.Contains("was not played", StringComparison.Ordinal)
                || text.Contains("ReplayParked", StringComparison.Ordinal);
            if (expected)
            {
                _log.Line($"    (refused/asked: {play.Card.DefinitionId.value})");
                continue;
            }
            Problems++;
            _log.Line($"    !! PROBLEM playing {play.Card.DefinitionId.value} at {RunBot.Where(run)}: {text}");
        }
        if (RunBot.Refused(combat, play.StepsBefore))
            _refused.Add(play.Card.Id);
        else
            Bench.CardsPlayed++;
        if (++_playsThisTurn >= RunBot.PlaysInATurnNobodyMakes)
        {
            Reason = $"a turn at {RunBot.Where(run)} played {_playsThisTurn} cards without ending — "
                + $"last '{play.Card.DefinitionId.value}'";
            Stopped = true;
        }
    }

    // One of the hero's own actions was taken (a wand's, a cauldron's) — by either seat, with no draw of the dice.
    public void AfterAction() => Bench.ActionsUsed++;

    public void EndingTurn(InteractiveCombat combat)
    {
        ArgumentNullException.ThrowIfNull(combat);
        var hero = combat.State.GetCombatant(combat.HeroId);
        Bench.HeroTurns++;
        if (combat.State.GetWand(combat.HeroId) is { } wand)
        {
            Bench.WandTurns++;
            Bench.Casts += wand.CastsThisTurn;
            Bench.Inscriptions += wand.InscribedThisTurn;
            if (wand.BurnOutUsedThisTurn)
                Bench.BurnOuts++;
            if (wand.CastsThisTurn == 0 && wand.Occupied > 0)
                Bench.IdleWandTurns++;
            Bench.FocusLeft += wand.Focus;
            Bench.SlotsFilled += wand.Occupied;
            Bench.SlotsHeld += wand.Capacity;
            if (wand.Capacity >= 5)
            {
                Bench.BigWandTurns++;
                Bench.BigWandSlotsFilled += wand.Occupied;
                Bench.BigWandSlotsHeld += wand.Capacity;
            }
            if (wand.CastsThisTurn > 0 && _exhaustionAtTurnStart is { } before)
                Bench.ExhaustionGained += wand.Exhaustion - before;
        }
        _log.Line($"    end turn {_turn + 1} (hp {hero.Health.Current}, hand {combat.Hand.Count})");
    }

    public void AfterEndTurn(RunState run)
    {
        NewTurn();
        if (++_turn >= RunBot.TurnsAFightShouldNotNeed)
        {
            Reason = $"the fight at {RunBot.Where(run)} did not end in {_turn} turns";
            Stopped = true;
        }
    }

    public void EnemyTurnWall(RunState run)
    {
        Reason = $"the fight at {RunBot.Where(run)} parked on the enemy's turn";
        Stopped = true;
    }

    // ── A PARTY FIGHT ────────────────────────────────────────────────────────────────────────────────────
    // The same dice for every member of a simultaneous phase: the replay seat walks the members in roster
    // order, each plays what it draws until it draws nothing, then ends. A party fight has no step trace, so a
    // play that moved nothing on that member's table counts as barren — that covers the refusals too.
    private CombatantId? _lastPlayedBy;

    public void PartyFightStarts(RunState run, PartyCombat combat)
    {
        ArgumentNullException.ThrowIfNull(combat);
        if (_inFight)
            return;
        _inFight = true;
        Fights++;
        var enemies = combat.State.Combatants
            .Where(c => c.TeamId == StandardCombatIds.EnemyTeam)
            .Select(c => $"{c.Id.value}({c.Health.Current})");
        _log.Line($"  FIGHT {RunBot.Where(run)} party of {combat.ActiveMembers().Count} "
            + $"vs {string.Join(" ", enemies)}");
    }

    public CardPlay? ChoosePartyPlay(PartyCombat combat, CombatantId member)
    {
        ArgumentNullException.ThrowIfNull(combat);

        if (_lastPlayed is { } finished && _lastPlayedBy is { } by)
        {
            if (RunBot.TableState(combat, by) == _tableBeforeThePlay)
                _barren.Add($"{by.value}/{finished}");
            _lastPlayed = null;
            _lastPlayedBy = null;
        }

        var payer = combat.State.GetCombatant(member);
        var hand = combat.HandOf(member);
        var playable = hand
            .Where(c => !_barren.Contains($"{member.value}/{c.DefinitionId.value}")
                && RunBot.CanPay(_play, payer, c.DefinitionId.value))
            .ToList();
        var living = combat.State.Combatants
            .Where(c => c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)
            .ToList();
        var card = playable.Count > 0 && _rng.NextDouble() > 0.12
            ? playable[_rng.Next(playable.Count)]
            : null;
        if (card is null)
            return null;

        var target = living.Count == 0 ? (CombatantId?)null : living[_rng.Next(living.Count)].Id;
        _tableBeforeThePlay = RunBot.TableState(combat, member);
        _lastPlayed = card.DefinitionId.value;
        _lastPlayedBy = member;
        _log.Line($"    {member.value} play {card.DefinitionId.value} -> {target?.value ?? "—"} "
            + $"(hp {payer.Health.Current}, hand {hand.Count})");
        return new CardPlay(card, target, 0);
    }

    // The phase's ceiling is the solo turn's, once per member: four heroes may play four turns' worth.
    public void AfterPartyPlay(RunState run, PartyCombat combat, CardPlay play)
    {
        ArgumentNullException.ThrowIfNull(play);
        var members = Math.Max(1, combat.State.GetLivingCombatantsOnTeam(StandardCombatIds.PlayerTeam).Count);
        if (++_playsThisTurn >= RunBot.PlaysInATurnNobodyMakes * members)
        {
            Reason = $"a party phase at {RunBot.Where(run)} played {_playsThisTurn} cards without ending — "
                + $"last '{play.Card.DefinitionId.value}'";
            Stopped = true;
        }
    }

    public void EndingMemberTurn(PartyCombat combat, CombatantId member)
    {
        ArgumentNullException.ThrowIfNull(combat);
        var payer = combat.State.GetCombatant(member);
        _log.Line($"    {member.value} ends turn {_turn + 1} (hp {payer.Health.Current}, hand {combat.HandOf(member).Count})");
    }

    public Node Fork(IReadOnlyList<Node> forks)
    {
        ArgumentNullException.ThrowIfNull(forks);
        var pick = forks[_rng.Next(forks.Count)];
        _log.Line($"  fork -> {pick.Id.Value} {MapRole.Of(pick)} "
            + $"(of {string.Join(" ", forks.Select(MapRole.Of))})");
        return pick;
    }

    // ── WHAT IT TAKES ────────────────────────────────────────────────────────────────────────────────────
    // A reward, a relic, a card off a shelf — offered by name, and answered by index.
    //
    // ⚠ THE DRAWS ARE FROZEN — the golden set is recorded through them: the skip roll first, then the picks.
    // A removal that may be called off (the shop's) is never called off here, and asks no die about it: the
    // golden set was recorded when no removal could be declined.
    public IReadOnlyList<int> EntityPicks(
        IReadOnlyList<string> displays, int count, bool allowSkip, string purpose,
        RunChoiceIntent intent = RunChoiceIntent.Keep)
    {
        ArgumentNullException.ThrowIfNull(displays);
        var rolled = allowSkip && intent != RunChoiceIntent.Remove && _rng.NextDouble() < 0.2
            ? [] : RunBot.Pick(_rng, displays.Count, count);
        _log.Line($"  pick [{purpose}{(intent == RunChoiceIntent.Remove ? ", giving up" : "")}] -> "
            + (rolled.Count == 0 ? "skipped" : string.Join(", ", rolled.Select(i => displays[i])))
            + $" (of {displays.Count})");
        return rolled;
    }

    public EventChoice Choose(EventSituation situation, IReadOnlyList<EventChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(situation);
        ArgumentNullException.ThrowIfNull(choices);
        var choice = choices[_rng.Next(choices.Count)];
        _log.Line($"  choice [{situation.Id}] -> {choice.Id} "
            + $"(of {string.Join(" ", choices.Select(c => c.Id))})");
        return choice;
    }

    public void Crashed(RunState? run, Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        Crash = ex.ToString();
        Reason = $"an exception escaped at {(run is null ? "—" : RunBot.Where(run))}";
        _log.Line($"!! CRASH {Crash}");
    }

    public BotResult Finish(RunState? run, string? error, bool complete)
    {
        // The fight the run ended in never saw its end observed: it is counted here, as the one it was lost in
        // (or, for a walk called off, the one it stood in).
        if (_inFight)
        {
            _inFight = false;
            Bench.FightsEnded++;
            Bench.FightTurns += _turn + 1;
        }
        return Result(run, error, complete);
    }

    private BotResult Result(RunState? run, string? error, bool complete) => new()
    {
        Character = _options.Character,
        Bench = Bench,
        Seed = _options.Seed,
        Maps = _options.Maps,
        Result = run?.Result.ToString() ?? "",
        Acts = Acts,
        Fights = Fights,
        Health = run?.Health.Current ?? 0,
        MaxHealth = run?.Health.Max ?? 0,
        Problems = Problems,
        Error = error ?? "none",
        Seconds = _clock.Elapsed.TotalSeconds,
        Reason = Reason,
        Crash = Crash,
        Rooms = Rooms,
        Walked = Walked,
        DamageTaken = DamageTaken,
        Healed = Healed,
        DamageAtActBoss = DamageAtActBoss,
        HealthAtActBoss = HealthAtActBoss,
        Complete = complete,
        Where = Where,
        WhereRole = WhereRole,
    };
}

// A card the mind has decided to play, at whom, and how long the fight's step list was before it went in —
// which is how the seat finds out afterwards what the engine made of it.
internal sealed record CardPlay(CardInstance Card, CombatantId? Target, int StepsBefore);

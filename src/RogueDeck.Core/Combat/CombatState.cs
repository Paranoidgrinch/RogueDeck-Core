namespace RogueDeck.Core.Combat;

public sealed class CombatState
{
    private readonly Queue<IEffectRequest> _pendingEffects = new();
    private readonly Queue<CombatEffectChainContext> _pendingEffectChains = new();
    private readonly Queue<EffectProgramExecutionId?> _pendingEffectOwners = new();
    private readonly Queue<ICombatEvent> _pendingEvents = new();
    private readonly Queue<CombatEffectChainContext> _pendingEventChains = new();
    private readonly Queue<Action<CombatState>> _pendingContinuations = new();
    private readonly List<IEffectProgramExecutionFrame> _activeProgramFrames = new();
    private long _nextEffectChainNumber = 1;
    private long _nextProgramExecutionId = 1;

    public CombatId Id { get; }

    // Internal allocation counters exposed for snapshot/replay purposes only.
    public long NextEffectChainNumber => _nextEffectChainNumber;
    public long NextProgramExecutionId => _nextProgramExecutionId;

    public int CurrentRound { get; private set; }

    public int CurrentTurn { get; private set; }

    public CombatTurnPhase TurnPhase { get; private set; }

    public CombatantId? ActiveCombatantId { get; private set; }

    public CombatResult Result { get; private set; }

    public int RandomSeed { get; }

    public int MaximumTriggerDepth { get; }

    // Opt-in board rule: when true, at most one living combatant may stand on a grid cell — movement or summoning
    // into an occupied cell is rejected. Default false ⇒ cells are non-exclusive, so flat and positional combats
    // behave exactly as before (not part of the state hash/snapshot; it is immutable rule config, not gameplay state).
    public bool CellExclusive { get; init; }

    // Opt-in party rule (party deckbuilding A2): when true, a team's members take their turn SIMULTANEOUSLY — the
    // whole team gets TurnStarted at once and each member ends independently, driven by SimultaneousTurnProcessor
    // instead of the round-robin CombatTurnProcessor. Default false ⇒ today's one-active-combatant round-robin, so
    // existing combats are byte-for-byte unchanged (not part of the hash/snapshot; it is immutable rule config).
    public bool SimultaneousTeamTurns { get; init; }

    // The team whose phase is currently active under SimultaneousTeamTurns (null in round-robin mode).
    public TeamId? CurrentPhaseTeam { get; private set; }

    private readonly HashSet<CombatantId> _endedThisPhase = new();
    public IReadOnlyCollection<CombatantId> EndedThisPhase => _endedThisPhase;

    public int RandomStep { get; private set; }

    // The definition registry this combat is running against. Bound when queue processing begins so
    // expressions can read static definition data (e.g. a card's resource cost). Not part of the
    // snapshot/hash — it is immutable shared content, not gameplay state.
    public CombatDefinitionRegistry? DefinitionRegistry { get; internal set; }

    // The player-input collaborator for in-combat card selection (ChosenCardInZone expressions) — the combat
    // analog of the run's IRunEntityChooser. Set once by the driver; absent ⇒ headless play, where a chosen-card
    // selection falls back to a deterministic default (the first candidate). Not part of the snapshot/hash — it is
    // an input collaborator, not gameplay state, and must be deterministic for a given combat so replays reproduce.
    public ICombatCardChooser? CardChooser { get; private set; }

    public void SetCardChooser(ICombatCardChooser? chooser) => CardChooser = chooser;

    // The player-input collaborator for in-combat option prompts ("choose one: …"). Same contract as the card
    // chooser: set once by the driver, deterministic, absent ⇒ the first options are taken.
    public ICombatOptionChooser? OptionChooser { get; private set; }

    public void SetOptionChooser(ICombatOptionChooser? chooser) => OptionChooser = chooser;

    // What a combatant is ABOUT to do, as a kind name ("Attack", "Defend", …) — the telegraph, readable from
    // inside a combat program so a card can say "if the target intends to Attack".
    //
    // A projection, not state: which action an enemy will take is recomputed from the live state every time it
    // is asked, and the rules that decide it live a layer up (they are content, not engine). The driver that
    // owns those rules installs this; without one the answer is simply unknown, which is the honest answer in
    // a script-driven scenario where the enemy's action is dictated rather than chosen. Must be deterministic
    // for a given state so replays reproduce. Not part of the snapshot or the state hash.
    public Func<CombatState, CombatantId, string?>? UpcomingIntentKind { get; private set; }

    public void SetUpcomingIntentKind(Func<CombatState, CombatantId, string?>? projection) =>
        UpcomingIntentKind = projection;

    // Action scope: a claim ledger for rules that must fire once per ACTION rather than once per hit. An
    // action is one card play or one enemy action; both open a fresh scope around their whole program, so a
    // claim inside succeeds exactly once and every later hit of the same action — including the ones the
    // program's own repeats produce — finds the key taken. That is what "+N TOTAL damage" means, and what
    // "a multi-hit attack spends only one stack" means.
    //
    // Outside an action no scope is open and every claim fails, so a once-per-action rule cannot leak into a
    // status tick or a turn-boundary program. Nested, because an action's program can start another action:
    // the inner one gets its own ledger and closing it hands the outer its ledger back. Transient bookkeeping
    // within one action, so it is deliberately not part of the snapshot or the state hash.
    private readonly Stack<ActionScope> _actionScopes = new();

    // Each open action keeps its own ledger of once-per-action claims, and remembers whether it has yet
    // struck an opponent — which is the whole question the Citation status asks of a resolved action.
    private sealed class ActionScope
    {
        public readonly HashSet<string> Claims = new(StringComparer.Ordinal);
        public bool DealtDamage;
    }

    internal void BeginActionScope() => _actionScopes.Push(new ActionScope());

    // Closes the action and reports what it was: an ACTOR and whether it struck an opponent. Callers raise the
    // event, so the engine says nothing about an action whose actor has meanwhile left the fight.
    internal bool EndActionScope(out bool dealtDamage)
    {
        dealtDamage = false;
        if (_actionScopes.Count == 0)
            return false;
        dealtDamage = _actionScopes.Pop().DealtDamage;
        return true;
    }

    internal void EndActionScope() => EndActionScope(out _);

    // Whether some action is still running (a card's play, a Queued card's resolution, a form's reward).
    internal bool HasOpenActionScope => _actionScopes.Count > 0;

    public bool TryClaimOnceThisAction(string key) =>
        _actionScopes.Count > 0 && _actionScopes.Peek().Claims.Add(key);

    // Recorded by the damage handler for ordinary hits an action lands on the other side. Block absorbing the
    // hit does not make the action non-damaging — the design is explicit that it still counts — and a status
    // ticking is not the doing of whichever action applied that status, which is why only damage raised
    // INSIDE an open action scope is recorded at all.
    internal void NoteActionDealtDamage()
    {
        if (_actionScopes.Count > 0)
            _actionScopes.Peek().DealtDamage = true;
    }

    // A queued card is still IN the Queue while its own program runs — it leaves only once that program has
    // finished (QueueResolution.Finish). So a resolution window opened from inside that program would find the
    // very card that is running and start it again, and again: Night Docket resolves the oldest Queued card,
    // and anything that queues a card from hand (Skeleton Staff, Priority Docket) can put Night Docket itself
    // in the Queue. That is a stack overflow, which no combat can survive and no rule should be able to cause.
    // A card resolves once per window: while it is running it is not a candidate for another one.
    private readonly HashSet<CardInstanceId> _resolvingQueuedCards = new();

    internal void BeginQueuedCardResolution(CardInstanceId cardId) => _resolvingQueuedCards.Add(cardId);

    internal void EndQueuedCardResolution(CardInstanceId cardId) => _resolvingQueuedCards.Remove(cardId);

    // True while this card's queued resolution is still running. Public because the Queue's own rules are the
    // only reader, and they live in another file.
    public bool IsResolvingQueuedCard(CardInstanceId cardId) => _resolvingQueuedCards.Contains(cardId);

    public int NextStatusInstanceNumber { get; private set; } = 1;

    public int NextCardInstanceNumber { get; private set; } = 1;

    private readonly List<CombatantState> _combatants = new();
    private readonly List<CombatantId> _turnOrder = new();
    private readonly List<StatusInstance> _globalStatuses = new();
    private readonly Dictionary<CombatantId, CombatantCardZones> _cardZonesByCombatant = new();
    private readonly Dictionary<CombatantId, CombatantCardPlayTurnStats> _cardPlayTurnStatsByCombatant = new();
    private readonly Dictionary<CombatantId, WandState> _wandsByCombatant = new();
    private readonly Dictionary<CombatantId, BroomLineState> _broomLinesByCombatant = new();
    private readonly Dictionary<CombatantId, DeskState> _desksByCombatant = new();
    private readonly List<CombatLogEntry> _combatLog = new();
    private readonly List<TemporaryTriggeredProgram> _temporaryTriggeredPrograms = new();

    public IReadOnlyList<CombatantState> Combatants => _combatants;
    public IReadOnlyList<CombatantId> TurnOrder => _turnOrder;
    public IReadOnlyList<StatusInstance> GlobalStatuses => _globalStatuses;
    public IReadOnlyDictionary<CombatantId, CombatantCardZones> CardZonesByCombatant => _cardZonesByCombatant;

    // The wands in this fight (WandState), by bearer. A combatant without one has no entry.
    public IReadOnlyDictionary<CombatantId, WandState> WandsByCombatant => _wandsByCombatant;

    public WandState? GetWand(CombatantId combatantId) => _wandsByCombatant.GetValueOrDefault(combatantId);

    // Give a combatant its wand (or replace it): done once, when a bearer's fight opens, and by a restore.
    public void SetWand(CombatantId combatantId, WandState wand)
    {
        ArgumentNullException.ThrowIfNull(wand);
        if (!TryGetCombatant(combatantId, out _))
            throw new InvalidOperationException($"Combatant with id '{combatantId}' does not exist.");
        _wandsByCombatant[combatantId] = wand;
    }

    // The broom lines in this fight (BroomLineState), by bearer. A combatant without one has no entry.
    public IReadOnlyDictionary<CombatantId, BroomLineState> BroomLinesByCombatant => _broomLinesByCombatant;

    public BroomLineState? GetBroomLine(CombatantId combatantId) => _broomLinesByCombatant.GetValueOrDefault(combatantId);

    // Give a combatant its broom line (or replace it): done once, when a bearer's fight opens, and by a restore.
    public void SetBroomLine(CombatantId combatantId, BroomLineState line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!TryGetCombatant(combatantId, out _))
            throw new InvalidOperationException($"Combatant with id '{combatantId}' does not exist.");
        _broomLinesByCombatant[combatantId] = line;
    }

    // The desks in this fight (DeskState), by keeper. A combatant without one has no entry.
    public IReadOnlyDictionary<CombatantId, DeskState> DesksByCombatant => _desksByCombatant;

    public DeskState? GetDesk(CombatantId combatantId) => _desksByCombatant.GetValueOrDefault(combatantId);

    // Give a keeper its desk (or replace it): done once, the first time it is asked for in a fight, and by a restore.
    public void SetDesk(CombatantId combatantId, DeskState desk)
    {
        ArgumentNullException.ThrowIfNull(desk);
        if (!TryGetCombatant(combatantId, out _))
            throw new InvalidOperationException($"Combatant with id '{combatantId}' does not exist.");
        _desksByCombatant[combatantId] = desk;
    }

    public IReadOnlyCollection<IEffectRequest> PendingEffects => _pendingEffects;

    public IReadOnlyCollection<ICombatEvent> PendingEvents => _pendingEvents;

    public CombatEffectChainContext? CurrentEffectChain { get; private set; }

    public IReadOnlyList<CombatLogEntry> CombatLog => _combatLog;

    // Put a fight's log back on a RESTORED state. The log is pure observation — no rule reads it — so it is
    // deliberately not part of the snapshot: a save file has no business carrying the whole history of the
    // fight it was taken in. But a fight rebuilt IN PROCESS (the replay moving its baseline forward inside a
    // long fight) is the same fight still being watched, and dropping what it had already said would blind
    // every observer to everything before the last turn boundary.
    public void RestoreCombatLog(IEnumerable<CombatLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _combatLog.InsertRange(0, entries);
    }

    // Temporary triggered programs installed at runtime (not part of the immutable
    // registry). They react to events alongside registered triggers and expire by
    // activation budget or round.
    public IReadOnlyList<TemporaryTriggeredProgram> TemporaryTriggeredPrograms =>
        _temporaryTriggeredPrograms;

    public bool HasPendingEffects => _pendingEffects.Count > 0;

    public int PendingEffectCount => _pendingEffects.Count;

    public bool HasPendingEvents => _pendingEvents.Count > 0;

    public int PendingEventCount => _pendingEvents.Count;

    public bool HasPendingContinuations => _pendingContinuations.Count > 0;

    public CombatState(
        CombatId id,
        int randomSeed,
        int maximumTriggerDepth =
            CombatEffectChainContext.DefaultMaximumTriggerDepth)
    {
        if (maximumTriggerDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumTriggerDepth),
                "Maximum trigger depth must be greater than zero.");
        }

        Id = id;
        RandomSeed = randomSeed;
        MaximumTriggerDepth = maximumTriggerDepth;
        CurrentRound = 1;
        CurrentTurn = 1;
        TurnPhase = CombatTurnPhase.WaitingToStartTurn;
        Result = CombatResult.Ongoing;
    }

    public void AddCombatant(CombatantState combatant)
    {
        ArgumentNullException.ThrowIfNull(combatant);

        if (_combatants.Any(existing => existing.Id == combatant.Id))
            throw new InvalidOperationException($"Combatant with id '{combatant.Id}' already exists.");

        _combatants.Add(combatant);
        _turnOrder.Add(combatant.Id);
        _cardZonesByCombatant.Add(combatant.Id, new CombatantCardZones());
        _cardPlayTurnStatsByCombatant.Add(combatant.Id, new CombatantCardPlayTurnStats());

        if (ActiveCombatantId is null)
            ActiveCombatantId = combatant.Id;
    }

    public CombatantState GetCombatant(CombatantId id)
    {
        return Combatants.First(combatant => combatant.Id == id);
    }

    public bool TryGetCombatant(CombatantId id, out CombatantState? combatant)
    {
        combatant = Combatants.FirstOrDefault(existing => existing.Id == id);

        return combatant is not null;
    }

    // True when a living combatant (other than `excluding`) already occupies `cell`. Drives the opt-in
    // cell-exclusivity rule: movement/summoning that would double-occupy a cell is rejected. Always false when
    // CellExclusive is off, so callers can guard on the flag first.
    public bool IsCellOccupied(CombatPosition cell, CombatantId? excluding = null) =>
        _combatants.Any(c => c.IsAlive && c.Position == cell && (excluding is null || c.Id != excluding.Value));

    public CombatantCardZones GetCardZones(CombatantId combatantId)
    {
        if (!TryGetCombatant(combatantId, out _))
            throw new InvalidOperationException($"Combatant with id '{combatantId}' does not exist.");

        return CardZonesByCombatant[combatantId];
    }
    public CombatantCardPlayTurnStats GetCardPlayTurnStats(CombatantId combatantId)
    {
        if (!TryGetCombatant(combatantId, out _))
            throw new InvalidOperationException($"Combatant with id '{combatantId}' does not exist.");

        if (!_cardPlayTurnStatsByCombatant.TryGetValue(combatantId, out var stats))
        {
            stats = new CombatantCardPlayTurnStats();
            _cardPlayTurnStatsByCombatant.Add(combatantId, stats);
        }

        return stats;
    }


    public IReadOnlyCollection<CombatantState> GetLivingCombatantsOnTeam(TeamId teamId)
    {
        return Combatants
            .Where(combatant => combatant.TeamId == teamId && combatant.IsAlive)
            .ToArray();
    }

    public bool HasLivingCombatantsOnTeam(TeamId teamId)
    {
        return Combatants.Any(combatant => combatant.TeamId == teamId && combatant.IsAlive);
    }

    // ── Simultaneous team phase (party deckbuilding A2) ───────────────────────────

    // Open a team's phase: it becomes the current phase team and no member has ended yet.
    internal void BeginTeamPhase(TeamId teamId)
    {
        CurrentPhaseTeam = teamId;
        _endedThisPhase.Clear();
    }

    internal void MarkMemberEnded(CombatantId combatantId) => _endedThisPhase.Add(combatantId);

    public bool HasMemberEnded(CombatantId combatantId) => _endedThisPhase.Contains(combatantId);

    // Living members of the current phase team that have not yet ended their turn — the ones still able to act.
    public IReadOnlyList<CombatantState> ActivePhaseMembers() =>
        CurrentPhaseTeam is { } team
            ? Combatants.Where(c => c.TeamId == team && c.IsAlive && !_endedThisPhase.Contains(c.Id)).ToArray()
            : [];

    // True once every living member of the current phase team has ended (the phase is complete).
    public bool AllPhaseMembersEnded() =>
        CurrentPhaseTeam is { } team
        && Combatants.Where(c => c.TeamId == team && c.IsAlive).All(c => _endedThisPhase.Contains(c.Id));

    public void SetActiveCombatant(CombatantId combatantId)
    {
        if (!Combatants.Any(combatant => combatant.Id == combatantId))
            throw new InvalidOperationException($"Combatant with id '{combatantId}' does not exist.");

        ActiveCombatantId = combatantId;
    }

    public void MarkTurnStarted()
    {
        if (TurnPhase != CombatTurnPhase.WaitingToStartTurn)
            throw new InvalidOperationException("Cannot start the current turn because a turn is already in progress.");

        TurnPhase = CombatTurnPhase.TurnInProgress;
    }

    public void MarkTurnEnded()
    {
        if (TurnPhase != CombatTurnPhase.TurnInProgress)
            throw new InvalidOperationException("Cannot end the current turn because no turn is currently in progress.");

        TurnPhase = CombatTurnPhase.WaitingToStartTurn;
    }

    public void SetResult(CombatResult result)
    {
        var wasOngoing = Result == CombatResult.Ongoing;
        var previous = Result;
        Result = result;

        // Observable (non-triggerable) combat-result transition: surface it via the log and trace
        // listener. It is deliberately NOT enqueued on the event queue — both queue loops stop once
        // the result is terminal, so triggers can't run; reacting to combat end is done through the
        // underlying event. See docs/combat-trigger-event-matrix.md.
        if (previous != result)
        {
            AddLogEntry(
                StandardCombatLogTypes.CombatResultChanged,
                $"Combat result changed from {previous} to {result}.");
            Trace(new CombatResultChangedTraceEvent(CurrentRound, CurrentTurn, previous, result));
        }

        // Combat reached a terminal result: cancel every in-flight program frame so each
        // reaches exactly one terminal state instead of being silently abandoned when the
        // queue drain loop stops on the non-Ongoing result.
        if (wasOngoing && result != CombatResult.Ongoing && _activeProgramFrames.Count > 0)
        {
            foreach (var frame in _activeProgramFrames.ToArray())
                frame.CancelDueToCombatEnd();
            _activeProgramFrames.Clear();
        }
    }

    internal void RegisterActiveProgramFrame(IEffectProgramExecutionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _activeProgramFrames.Add(frame);
    }

    internal void UnregisterActiveProgramFrame(IEffectProgramExecutionFrame frame) =>
        _activeProgramFrames.Remove(frame);

    // The programs running right now — what something that must wait for "everything this started" compares against.
    internal HashSet<EffectProgramExecutionId> ActiveProgramExecutionIds() =>
        [.. _activeProgramFrames.Select(f => f.ExecutionId)];

    public void EnqueueEffect(IEffectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var chain = CurrentEffectChain ?? CreateRootEffectChain();
        Trace(new EffectEnqueuedTraceEvent(
            CurrentRound, CurrentTurn,
            request.GetType().Name,
            chain.Id.Value,
            chain.TriggeredEffectDefinitionIds.Count > 0 ? chain.TriggeredEffectDefinitionIds[^1].value : null));
        EnqueueEffect(request, chain);
    }

    internal void EnqueueEffect(
        IEffectRequest request,
        CombatEffectChainContext effectChain)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(effectChain);

        _pendingEffects.Enqueue(request);
        _pendingEffectChains.Enqueue(effectChain);
        _effectsEnqueued++;
        // Tag the effect with the program frame (if any) executing at enqueue time, so a
        // queue-time handler fault can be bound back to the owning frame.
        _pendingEffectOwners.Enqueue(CurrentOwningProgramExecutionId);
    }

    // HOW OFTEN EACH TRIGGER HAS DONE SOMETHING in this state's lifetime: a trigger counts when its program ran
    // AND enqueued at least one effect — so a "first card each turn" rule that fires on every card but pays only
    // once counts once. A host reads it to show a rule ACTING (a relic's frame flashing when it fires); nothing
    // in the rules reads it, and it is deliberately not part of a snapshot: a restored state starts counting
    // again, and a reader compares against what it last saw.
    private readonly Dictionary<TriggeredEffectDefinitionId, int> _triggerActivity = [];
    private long _effectsEnqueued;

    public IReadOnlyDictionary<TriggeredEffectDefinitionId, int> TriggerActivity => _triggerActivity;

    internal long EffectsEnqueued => _effectsEnqueued;

    internal void NoteTriggerActivity(TriggeredEffectDefinitionId id) =>
        _triggerActivity[id] = _triggerActivity.GetValueOrDefault(id) + 1;

    public IEffectRequest DequeueNextEffect()
    {
        return DequeueNextEffectEntry().Request;
    }

    internal PendingEffectQueueEntry DequeueNextEffectEntry()
    {
        EnsureEffectQueueMetadataAligned();

        if (_pendingEffects.Count == 0)
            throw new InvalidOperationException("Cannot dequeue an effect because there are no pending effects.");

        return new PendingEffectQueueEntry(
            _pendingEffects.Dequeue(),
            _pendingEffectChains.Dequeue(),
            _pendingEffectOwners.Dequeue());
    }

    // Put an entry taken off the queue back at its end, untouched — chain, owner and all. For a pass that only
    // resolves SOME of what is waiting (the bookkeeping after a fight is decided) and leaves the rest as it was.
    internal void RequeueEffectEntry(PendingEffectQueueEntry entry)
    {
        _pendingEffects.Enqueue(entry.Request);
        _pendingEffectChains.Enqueue(entry.EffectChain);
        _pendingEffectOwners.Enqueue(entry.OwningProgramExecutionId);
    }

    public void EnqueueEvent(ICombatEvent combatEvent)
    {
        ArgumentNullException.ThrowIfNull(combatEvent);

        var chain = CurrentEffectChain ?? CreateRootEffectChain();
        Trace(new CombatEventEnqueuedTraceEvent(
            CurrentRound, CurrentTurn,
            combatEvent.GetType().Name,
            chain.Id.Value));
        EnqueueEvent(combatEvent, chain);
    }

    internal void EnqueueEvent(
        ICombatEvent combatEvent,
        CombatEffectChainContext effectChain)
    {
        ArgumentNullException.ThrowIfNull(combatEvent);
        ArgumentNullException.ThrowIfNull(effectChain);

        _pendingEvents.Enqueue(combatEvent);
        _pendingEventChains.Enqueue(effectChain);
    }

    public void EnqueueContinuation(Action<CombatState> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);

        _pendingContinuations.Enqueue(continuation);
    }

    internal bool TryDequeueContinuation(out Action<CombatState>? continuation) =>
        _pendingContinuations.TryDequeue(out continuation);

    public ICombatEvent DequeueNextEvent()
    {
        return DequeueNextEventEntry().CombatEvent;
    }

    internal PendingEventQueueEntry DequeueNextEventEntry()
    {
        EnsureEventQueueMetadataAligned();

        if (_pendingEvents.Count == 0)
            throw new InvalidOperationException("Cannot dequeue an event because there are no pending events.");

        return new PendingEventQueueEntry(
            _pendingEvents.Dequeue(),
            _pendingEventChains.Dequeue());
    }

    internal CombatEffectChainContext CreateTriggeredEffectChain(
        TriggeredEffectDefinitionId definitionId)
    {
        var parentChain = CurrentEffectChain ?? CreateRootEffectChain();

        return parentChain.AppendTriggeredEffectDefinition(definitionId);
    }

    internal IDisposable EnterEffectChain(
        CombatEffectChainContext effectChain)
    {
        ArgumentNullException.ThrowIfNull(effectChain);

        var previousEffectChain = CurrentEffectChain;
        CurrentEffectChain = effectChain;

        return new EffectChainScope(
            this,
            previousEffectChain);
    }

    public EffectProgramExecutionId AllocateProgramExecutionId()
    {
        var id = new EffectProgramExecutionId(_nextProgramExecutionId);
        _nextProgramExecutionId++;
        return id;
    }

    // Ambient owning program frame while a node executor runs. Effects enqueued during
    // node execution are tagged with this id so a queue-time handler fault can be bound
    // back to the owning frame. Set/restored by EffectProgramExecutor.ExecuteNode.
    internal EffectProgramExecutionId? CurrentOwningProgramExecutionId { get; private set; }

    internal void SetCurrentOwningProgramExecutionId(EffectProgramExecutionId? executionId) =>
        CurrentOwningProgramExecutionId = executionId;

    internal bool TryGetActiveProgramFrame(
        EffectProgramExecutionId executionId,
        out IEffectProgramExecutionFrame? frame)
    {
        foreach (var active in _activeProgramFrames)
        {
            if (active.ExecutionId == executionId)
            {
                frame = active;
                return true;
            }
        }

        frame = null;
        return false;
    }

    internal CombatEffectChainContext CreateRootEffectChain()
    {
        var effectChain = new CombatEffectChainContext(
            new CombatEffectChainId(_nextEffectChainNumber),
            Array.Empty<TriggeredEffectDefinitionId>(),
            MaximumTriggerDepth);

        _nextEffectChainNumber++;

        return effectChain;
    }

    private void EnsureEffectQueueMetadataAligned()
    {
        if (_pendingEffects.Count != _pendingEffectChains.Count
            || _pendingEffects.Count != _pendingEffectOwners.Count)
            throw new InvalidOperationException(
                "Pending effect requests and their effect-chain metadata are out of sync.");
    }

    private void EnsureEventQueueMetadataAligned()
    {
        if (_pendingEvents.Count != _pendingEventChains.Count)
            throw new InvalidOperationException(
                "Pending combat events and their effect-chain metadata are out of sync.");
    }

    public void AdvanceTurn()
    {
        CurrentTurn++;

        foreach (var program in _temporaryTriggeredPrograms)
            program.MarkExpiredIfPastTurn(CurrentRound, CurrentTurn);
        RemoveExpiredTemporaryTriggeredPrograms();
    }

    public void AdvanceRound()
    {
        CurrentRound++;
        CurrentTurn = 1;

        foreach (var program in _temporaryTriggeredPrograms)
        {
            program.MarkExpiredIfPastRound(CurrentRound);
            program.MarkExpiredIfPastTurn(CurrentRound, CurrentTurn);
        }
        RemoveExpiredTemporaryTriggeredPrograms();
    }

    // Installs a temporary triggered program on this combat. The id must be unique
    // among currently-installed temporary programs.
    public TemporaryTriggeredProgram AddTemporaryTriggeredProgram(
        ITriggeredEffectDefinition definition,
        TemporaryRuleLifetime lifetime,
        CombatantId? ownerCombatantId = null,
        IReadOnlyList<IEffectRequest>? expiryEffects = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(lifetime);

        if (_temporaryTriggeredPrograms.Any(existing => existing.Id == definition.Id))
            throw new InvalidOperationException(
                $"A temporary triggered program with id '{definition.Id}' is already installed.");

        var instance = new TemporaryTriggeredProgram(
            definition, lifetime, CurrentRound, CurrentTurn, ownerCombatantId, expiryEffects);
        _temporaryTriggeredPrograms.Add(instance);
        return instance;
    }

    // Restore path (CombatState.Restore): re-installs a temporary rule with its CAPTURED install round/turn and
    // lifecycle, rather than stamping the current round/turn as AddTemporaryTriggeredProgram does. The definition
    // (program body) is re-linked from the registry by id; expiry effects are not restored (guarded by the caller).
    internal TemporaryTriggeredProgram RestoreTemporaryTriggeredProgram(
        ITriggeredEffectDefinition definition,
        TemporaryRuleLifetime lifetime,
        int installedRound,
        int installedTurn,
        CombatantId? ownerCombatantId)
    {
        var instance = new TemporaryTriggeredProgram(
            definition, lifetime, installedRound, installedTurn, ownerCombatantId);
        _temporaryTriggeredPrograms.Add(instance);
        return instance;
    }

    // Expires any owner-bound temporary programs whose owner is the given combatant (e.g. on down).
    internal void ExpireTemporaryTriggeredProgramsOwnedBy(CombatantId ownerCombatantId)
    {
        foreach (var program in _temporaryTriggeredPrograms)
            program.MarkExpiredIfOwnerRemoved(ownerCombatantId);
        RemoveExpiredTemporaryTriggeredPrograms();
    }

    // Explicitly removes an installed temporary triggered program by id. Returns true if a live
    // program was removed. Idempotent: removing an unknown/expired id returns false.
    public bool RemoveTemporaryTriggeredProgram(TriggeredEffectDefinitionId id)
    {
        var instance = _temporaryTriggeredPrograms.FirstOrDefault(t => t.Id == id && !t.IsExpired);
        if (instance is null)
            return false;
        instance.MarkRemoved();
        RemoveExpiredTemporaryTriggeredPrograms();
        return true;
    }

    // Live (non-expired) temporary programs for an event type, in installation order.
    // Ordering across registered and temporary triggers is applied by the handler.
    // Materialized so the result is unaffected by later installs/prunes.
    public IReadOnlyList<TemporaryTriggeredProgram> GetTemporaryTriggeredPrograms(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        return _temporaryTriggeredPrograms
            .Where(program => !program.IsExpired && program.EventType == eventType)
            .ToArray();
    }

    internal void RemoveExpiredTemporaryTriggeredPrograms()
    {
        // Fire the expiry payload for rules that ended by their own lifetime (not explicit removal),
        // exactly once — they are removed in the same call. Enqueued effects drain on the next queue
        // resolution (the boundary/event processing that prunes always resolves the queue afterwards).
        foreach (var program in _temporaryTriggeredPrograms)
            if (program.IsExpired && program.ExpiredByLifetime)
                foreach (var effect in program.ExpiryEffects)
                    EnqueueEffect(effect);

        _temporaryTriggeredPrograms.RemoveAll(program => program.IsExpired);
    }

    public void AdvanceRandomStep()
    {
        RandomStep++;
    }

    public StatusInstanceId CreateNextStatusInstanceId()
    {
        var id = new StatusInstanceId($"status_{NextStatusInstanceNumber:000000}");

        NextStatusInstanceNumber++;

        return id;
    }

    public CardInstanceId CreateNextCardInstanceId()
    {
        var id = new CardInstanceId($"card_{NextCardInstanceNumber:000000}");

        NextCardInstanceNumber++;

        return id;
    }

    public int NextSummonedCombatantNumber { get; private set; } = 1;

    // Deterministic id for a combatant summoned at runtime (monotonic, so replays match).
    public CombatantId CreateNextSummonedCombatantId()
    {
        var id = new CombatantId($"summoned_{NextSummonedCombatantNumber:000000}");

        NextSummonedCombatantNumber++;

        return id;
    }

    public ICombatTraceListener? TraceListener { get; set; }

    public void Trace(CombatTraceEvent evt) => TraceListener?.OnTrace(evt);

    public CombatStateSnapshot CreateSnapshot() =>
        CombatStateSnapshotter.CreateSnapshot(this);

    // Rebuild a live combat from a snapshot — the resume half of mid-combat save (the snapshot is the capture half).
    // A save is taken at a QUIESCENT point (no in-flight effect queue / program frames — those are output, not input
    // state, and aren't in the snapshot). Temporary triggered rules are by-REFERENCE content whose body the snapshot
    // does not value-capture, so Restore refuses a snapshot that has any rather than resurrecting a rule with no body.
    // Combatant/status tags+counters are never written in practice (always empty) and status source / applied round
    // are not captured, so they come back at their defaults — faithful to the snapshot (which omits them), which is
    // exactly what CombatStateHasher compares. The registry / chooser / trace listener are collaborators the driver
    // rebinds after restore.
    // Restore WITHOUT a registry: refuses any active temporary rule, since their program bodies are not
    // value-captured. Pass the combat definition registry (the overload below) to re-link registered rules by id.
    public static CombatState Restore(CombatStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.TemporaryRules.Length > 0)
            throw new InvalidOperationException(
                "This combat has active temporary rules; restore it with Restore(snapshot, registry) so their "
                + "program bodies can be re-linked by id, or save at a point with no temporary rules.");

        return RestoreCore(snapshot);
    }

    // Restore that re-links each active temporary triggered rule's program BODY by looking its definition up in
    // the registry by id (bodies aren't value-captured; only the rule's identity + lifecycle are). Refuses a rule
    // whose definition is not registered, or which carried ad-hoc expiry effects (those are not captured).
    public static CombatState Restore(CombatStateSnapshot snapshot, CombatDefinitionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(registry);

        var combat = RestoreCore(snapshot);
        // THE RESTORED FIGHT KEEPS ITS DICTIONARY. Everything a running combat reads by DEFINITION rather
        // than by instance goes through this — a status's display name, a card's tags, an enemy action's
        // body — and a restored state without it is not obviously broken: it runs, and it answers every
        // definition question with "nothing". The mid-combat checkpoint made that reachable in ordinary play,
        // and the first thing it cost was every status chip in the game, which after one turn read as a
        // humanised id ("Nisaba line guard counted nothing") instead of its authored name. The quieter half
        // is worse: a tag-filtered card count returns 0 with no registry, so "for each Junk in your hand"
        // silently becomes zero in a resumed fight.
        combat.DefinitionRegistry = registry;
        foreach (var rule in snapshot.TemporaryRules)
            RestoreTemporaryRule(combat, registry, rule);
        return combat;
    }

    private static void RestoreTemporaryRule(
        CombatState combat, CombatDefinitionRegistry registry, TemporaryTriggeredProgramSnapshot rule)
    {
        if (rule.IsExpired)
            throw new InvalidOperationException(
                $"Temporary rule '{rule.Id}' is marked expired; a clean save prunes dead rules before snapshotting.");
        if (rule.HasExpiryEffects)
            throw new InvalidOperationException(
                $"Temporary rule '{rule.Id}' carries expiry effects the snapshot does not capture; cannot restore it faithfully.");
        if (!registry.TryGetTemporaryRuleDefinition(new TriggeredEffectDefinitionId(rule.Id), out var definition)
            || definition is null)
            throw new InvalidOperationException(
                $"Temporary rule '{rule.Id}' has no registered definition to re-link its program body on restore. "
                + "Register it with RegisterTemporaryRuleDefinition so saved combats carrying it can resume.");

        var lifetime = new TemporaryRuleLifetime(
            rule.RemainingActivations, rule.ExpiresAfterRound, rule.ExpiresAfterTurn, rule.ExpiresWhenOwnerRemoved);
        var owner = rule.OwnerCombatantId is { } o ? new CombatantId(o) : (CombatantId?)null;
        combat.RestoreTemporaryTriggeredProgram(definition, lifetime, rule.InstalledRound, rule.InstalledTurn, owner);
    }

    private static CombatState RestoreCore(CombatStateSnapshot snapshot)
    {
        var combat = new CombatState(snapshot.Id, snapshot.RandomSeed)
        {
            RandomStep = snapshot.RandomStep,
            Result = snapshot.Result,
            CurrentRound = snapshot.CurrentRound,
            CurrentTurn = snapshot.CurrentTurn,
            TurnPhase = snapshot.TurnPhase,
            ActiveCombatantId = snapshot.ActiveCombatantId,
            NextStatusInstanceNumber = snapshot.NextStatusInstanceNumber,
            NextCardInstanceNumber = snapshot.NextCardInstanceNumber,
            NextSummonedCombatantNumber = snapshot.NextSummonedCombatantNumber,
            _nextEffectChainNumber = snapshot.NextEffectChainNumber,
            _nextProgramExecutionId = snapshot.NextProgramExecutionId,
        };

        // Combatants are snapshotted in TurnOrder, so adding them in order reproduces _turnOrder + the zones map.
        foreach (var c in snapshot.Combatants)
        {
            var combatant = new CombatantState(
                c.Id, c.DefinitionId, $"combatant.{c.DefinitionId.value}", c.TeamId,
                new HealthState(c.HealthCurrent, c.HealthMax));
            combatant.SetLifecycleState(c.LifecycleState);
            foreach (var (id, pool) in c.Resources)
                combatant.AddResource(id, ValuePoolState.Restored(pool.Current, pool.Max, pool.CanExceedMax));
            foreach (var (id, pool) in c.DefensivePools)
                combatant.AddDefensivePool(id, ValuePoolState.Restored(pool.Current, pool.Max, pool.CanExceedMax));
            foreach (var status in c.Statuses)
                combatant.AddStatus(RestoreStatus(status));
            foreach (var (id, value) in c.Counters)
                combatant.SetCounter(id, value);
            combat.AddCombatant(combatant);
        }

        foreach (var global in snapshot.GlobalStatuses)
            combat._globalStatuses.Add(RestoreStatus(global));

        // Card zones, pile by pile in order (the snapshot preserves draw order).
        // ⚠ AN ENTRY FOR NOBODY IS SKIPPED. A save written before the snapshot's tuples became records holds
        // one blank entry per combatant, and a blank entry names the combatant "". There is nothing to
        // restore for a fighter who is not in this fight, and there is no reason to end the run over it.
        foreach (var (combatantId, zones) in snapshot.CardZones)
        {
            if (zones is null || !combat.Combatants.Any(c => c.Id == combatantId))
                continue;
            var target = combat.GetCardZones(combatantId);
            RestorePile(target, combatantId, zones.DrawPile, CardZone.DrawPile);
            RestorePile(target, combatantId, zones.Hand, CardZone.Hand);
            RestorePile(target, combatantId, zones.DiscardPile, CardZone.DiscardPile);
            RestorePile(target, combatantId, zones.ExhaustPile, CardZone.ExhaustPile);
            RestorePile(target, combatantId, zones.BanishedPile, CardZone.BanishedPile);
            // The queue LAST, so it keeps its own order, and guarded because a save written before the queue
            // was captured carries no array at all.
            if (!zones.QueuePile.IsDefault)
                RestorePile(target, combatantId, zones.QueuePile, CardZone.QueuePile);
            if (!zones.SetAsidePile.IsDefault)
                RestorePile(target, combatantId, zones.SetAsidePile, CardZone.SetAsidePile);
            if (!zones.WandPile.IsDefault)
                RestorePile(target, combatantId, zones.WandPile, CardZone.Wand);
            if (!zones.FormPile.IsDefault)
                RestorePile(target, combatantId, zones.FormPile, CardZone.FormPile);
            if (!zones.Desk.IsDefault)
                RestorePile(target, combatantId, zones.Desk, CardZone.Desk);
            if (!zones.FiledForms.IsDefault)
                RestorePile(target, combatantId, zones.FiledForms, CardZone.FiledForms);
        }

        // The wands, after the cards they hold. Absent in every snapshot of a fight without one.
        if (!snapshot.Wands.IsDefault)
            foreach (var wand in snapshot.Wands)
                if (combat.Combatants.Any(c => c.Id == wand.Owner))
                    combat._wandsByCombatant[wand.Owner] = WandState.Restore(wand);

        // The broom lines. Absent in every snapshot of a fight without one.
        if (!snapshot.BroomLines.IsDefault)
            foreach (var line in snapshot.BroomLines)
                if (combat.Combatants.Any(c => c.Id == line.Owner))
                    combat._broomLinesByCombatant[line.Owner] = BroomLineState.Restore(line);

        // The desks. Absent in every snapshot of a fight without one.
        if (!snapshot.Desks.IsDefault)
            foreach (var desk in snapshot.Desks)
                if (combat.Combatants.Any(c => c.Id == desk.Owner))
                    combat._desksByCombatant[desk.Owner] = DeskState.Restore(desk);

        // What each turn remembers. Default (an older snapshot) leaves the fresh, empty stats in place, which
        // is exactly what a restore did for everyone before this was captured.
        // ⚠ AN ENTRY FOR SOMEBODY WHO IS NOT IN THIS FIGHT IS SKIPPED, NOT THROWN AT. A save written by an
        // older build carries one blank entry per combatant (the tuple that did not survive JSON), and a run
        // the player left mid-fight is not worth bricking over a turn's worth of statistics. What is lost is
        // "more than last turn" reading zero for one turn; what was lost before was the run.
        if (!snapshot.CardPlayTurnStats.IsDefault)
            foreach (var entry in snapshot.CardPlayTurnStats)
                if (combat.Combatants.Any(c => c.Id == entry.CombatantId))
                    combat.GetCardPlayTurnStats(entry.CombatantId).Restore(entry.Stats);

        // ⚠ IsDefault first: `default` on an ImmutableArray is not an empty array, it throws when walked.
        if (!snapshot.TriggerActivity.IsDefault)
            foreach (var entry in snapshot.TriggerActivity)
                combat._triggerActivity[new TriggeredEffectDefinitionId(entry.TriggerId)] = entry.Times;

        if (snapshot.PhaseTeam is { } phaseTeam)
        {
            combat.CurrentPhaseTeam = phaseTeam;
            if (!snapshot.EndedThisPhase.IsDefault)
                foreach (var ended in snapshot.EndedThisPhase)
                    combat._endedThisPhase.Add(ended);
        }

        return combat;
    }

    private static StatusInstance RestoreStatus(StatusInstanceSnapshot s) =>
        new(s.Id, s.DefinitionId, s.OwnerCombatantId,
            sourceCombatantId: s.SourceCombatantId, sourceCardId: s.SourceCardId,
            stacks: s.Stacks, durationTurns: s.DurationTurns, charges: s.Charges,
            appliedRound: s.AppliedRound, appliedTurn: s.AppliedTurn,
            visibility: s.Visibility, polarity: s.Polarity, initialTags: s.Tags,
            pendingTurns: s.PendingTurns);

    private static void RestorePile(
        CombatantCardZones zones, CombatantId owner,
        System.Collections.Immutable.ImmutableArray<CardInstanceSnapshot> pile, CardZone zone)
    {
        foreach (var card in pile)
        {
            var instance = new CardInstance(
                card.Id, card.DefinitionId, owner, zone,
                initialMarks: card.Marks.IsDefault ? null : card.Marks,
                initialMarkCounters: card.MarkCounters.IsDefault
                    ? null
                    : card.MarkCounters.Select(c => new KeyValuePair<CounterId, int>(c.Key, c.Value)),
                markSourceCombatantId: card.MarkSourceCombatantId);
            // A waiting card comes back aimed where the player aimed it, not where the rules would aim it now.
            if (card.QueuedTargetId is { } locked)
                instance.SetQueuedTarget(locked);
            zones.AddCard(instance);
        }
    }

    public void AddLogEntry(string type, string message)
    {
        _combatLog.Add(new CombatLogEntry(CurrentRound, CurrentTurn, type, message));
    }

    private sealed class EffectChainScope : IDisposable
    {
        private CombatState? _combat;
        private readonly CombatEffectChainContext? _previousEffectChain;

        public EffectChainScope(
            CombatState combat,
            CombatEffectChainContext? previousEffectChain)
        {
            _combat = combat;
            _previousEffectChain = previousEffectChain;
        }

        public void Dispose()
        {
            if (_combat is null)
                return;

            _combat.CurrentEffectChain = _previousEffectChain;
            _combat = null;
        }
    }
}


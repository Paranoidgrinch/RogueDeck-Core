namespace RogueDeck.Core.Combat;

public sealed record CardPlayRequest(
    CardDefinitionId CardDefinitionId,
    CombatantId SourceCombatantId,
    CombatantId? TargetCombatantId = null);

public sealed record CardInstancePlayRequest(
    CardInstanceId CardInstanceId,
    CombatantId SourceCombatantId,
    CombatantId? TargetCombatantId = null);

public sealed class CombatCardPlayProcessor
{
    private readonly CombatQueueProcessor _queueProcessor = new();

    public void PlayCard(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardPlayRequest request,
        CombatExecutionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        PlayCardCore(
            combat,
            registry,
            request.CardDefinitionId,
            request.SourceCombatantId,
            request.TargetCombatantId,
            cardInstanceId: null,
            limits);
    }

    public void PlayCardInstance(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardInstancePlayRequest request,
        CombatExecutionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(combat);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(request);

        var zones = combat.GetCardZones(request.SourceCombatantId);
        var cardInstance = zones.GetCard(request.CardInstanceId);

        if (cardInstance.OwnerId != request.SourceCombatantId)
        {
            throw new InvalidOperationException(
                $"Card instance '{request.CardInstanceId}' is not owned by combatant '{request.SourceCombatantId}'.");
        }

        if (cardInstance.Zone != CardZone.Hand)
        {
            throw new InvalidOperationException(
                $"Card instance '{request.CardInstanceId}' cannot be played because it is in zone '{cardInstance.Zone}'.");
        }

        PlayCardCore(
            combat,
            registry,
            cardInstance.DefinitionId,
            request.SourceCombatantId,
            request.TargetCombatantId,
            cardInstance.Id,
            limits);
    }

    private void PlayCardCore(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardDefinitionId cardDefinitionId,
        CombatantId sourceCombatantId,
        CombatantId? targetCombatantId,
        CardInstanceId? cardInstanceId,
        CombatExecutionLimits? limits)
    {
        ArgumentNullException.ThrowIfNull(combat);
        ArgumentNullException.ThrowIfNull(registry);

        if (combat.Result != CombatResult.Ongoing)
        {
            throw new InvalidOperationException(
                $"Cannot play card because combat result is '{combat.Result}'.");
        }

        var source = combat.GetCombatant(sourceCombatantId);

        if (!source.IsAlive)
        {
            throw new InvalidOperationException(
                $"Combatant '{sourceCombatantId}' cannot play cards because it is not alive.");
        }

        var card = registry.GetCard(cardDefinitionId);

        ValidateCardPlay(
            combat,
            registry,
            card,
            source,
            targetCombatantId,
            cardInstanceId);

        EnqueueCardPlayEffects(combat, registry, card, source, targetCombatantId, cardInstanceId);

        _queueProcessor.ResolvePendingQueues(combat, registry, limits);
    }

    // Enqueues all effects produced by playing a card. Does NOT call ResolvePendingQueues —
    // callers either do it themselves (CombatCardPlayProcessor) or rely on an outer queue
    // processor already running (PlayCardEffectHandler).
    internal static void EnqueueCardPlayEffects(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardDefinition card,
        CombatantState source,
        CombatantId? targetCombatantId,
        CardInstanceId? cardInstanceId)
    {
        var effectRequests = BuildEffectRequests(combat, card, source, targetCombatantId);
        var costsToPay = CalculateCosts(combat, registry, card, source, targetCombatantId, cardInstanceId, trace: true);

        EnsureCostsCanBePaid(source, card, costsToPay);
        var price = costsToPay;

        // A PLEDGE card is played on credit: what the owner cannot cover is left unpaid, and the shortfall is
        // written to the payer BEFORE anything the card does, so its own program can read it ("counter") and
        // answer for it. Written on every play of such a card, 0 when it was paid in full.
        if (card.Tags.Contains(StandardCombatIds.PledgeTag))
        {
            costsToPay = PledgedCosts(source, costsToPay, out var shortfall);
            source.SetCounter(StandardCombatIds.PledgeShortfallCounter, shortfall);
        }

        PayCosts(source, costsToPay);

        // An ACTION is used, not played: what it costs is paid all the same, but nothing that watches card
        // plays or card costs hears of it (CardDefinition.IsAction).
        if (card.IsAction)
        {
            combat.AddLogEntry(
                StandardCombatLogTypes.ActionUsed,
                $"Combatant '{source.Id}' used action '{card.Id}'.");
        }
        else
        {
            AddCardCostPaidLogAndEvent(combat, source.Id, card.Id, cardInstanceId, costsToPay);

            combat.AddLogEntry(
                StandardCombatLogTypes.CardPlayed,
                $"Combatant '{source.Id}' played card '{card.Id}'.");

            combat.EnqueueEvent(
                new CardPlayedCombatEvent(
                    CardDefinitionId: card.Id,
                    SourceCombatantId: source.Id,
                    TargetCombatantId: targetCombatantId,
                    CardInstanceId: cardInstanceId,
                    Price: price));
        }

        // Redacted substrate: if the played instance carries a next-play output-scale mark, read + consume it
        // ONCE here (a one-shot fraction), then apply it to BOTH card execution paths — the legacy
        // effect-request list (below) and the on-play Program (via its execution context). It changes only
        // player-facing output (damage/Block/heal/draw/energy/status), never cost/hit-count/target-count.
        //
        // The fraction may narrow (Redacted's 1/2) or WIDEN (an inscription's "half again as much"), exactly as
        // the execution context has always allowed — a mark that could only ever take something away was a
        // limit of this one read, not of the substrate.
        var scaleNum = 1;
        var scaleDen = 1;
        if (cardInstanceId is { } scaleInstanceId)
        {
            var playedCard = combat.GetCardZones(source.Id).GetCard(scaleInstanceId);
            var den = playedCard.GetMarkCounter(StandardCombatIds.CardOutputScaleDenominatorCounter);
            if (den > 0)
            {
                scaleNum = playedCard.GetMarkCounter(StandardCombatIds.CardOutputScaleNumeratorCounter);
                scaleDen = den;
                playedCard.SetMarkCounter(StandardCombatIds.CardOutputScaleNumeratorCounter, 0);
                playedCard.SetMarkCounter(StandardCombatIds.CardOutputScaleDenominatorCounter, 0);
            }
        }
        var outputScaled = scaleNum != scaleDen;

        // A per-copy price is a promise to ONE card and is kept once: the play has been paid for by now, so
        // the mark is spent here rather than lingering into the next time this card is drawn.
        if (cardInstanceId is { } pricedInstanceId)
        {
            var zones = combat.GetCardZones(source.Id);
            if (zones.ContainsCard(pricedInstanceId))
                zones.GetCard(pricedInstanceId).SetMarkCounter(StandardCombatIds.CardCostDeltaCounter, 0);
        }

        // Open the action here, before anything the card does: everything it sets in motion — its legacy
        // effect list AND its program — belongs to this one action, and the action is what "once per action"
        // and "was that a damaging action?" are asked about.
        combat.BeginActionScope();
        var actor = source.Id;

        // A keeper's card stamps today's form as it is played (FormEngine) — before its program runs, so a "Stamp:"
        // line can read it, inside the action, so an Approval waits for the card to finish. A Queued card stamps when
        // it resolves instead, and an action is not a card.
        if (!card.IsAction && !card.QueueOnPlay && cardInstanceId is { } stampingId && registry.Forms is not null)
            FormEngine.CardPlayed(combat, registry, source.Id, card, stampingId);

        foreach (var effectRequest in effectRequests)
            combat.EnqueueEffect(outputScaled
                ? CardOutputScaling.ScaleRequest(effectRequest, scaleNum, scaleDen)
                : effectRequest);

        // A QUEUED card is played now and resolves later: the cost is paid, CardPlayed has fired, and the
        // chosen target is locked onto the instance — but the program waits. The card goes to the back of the
        // Queue; the resolution window (the owner's next turn, before the draw) runs it in order.
        if (card.QueueOnPlay && cardInstanceId is { } queuedInstanceId)
        {
            var zones = combat.GetCardZones(source.Id);
            zones.GetCard(queuedInstanceId).SetQueuedTarget(targetCombatantId);
            combat.EnqueueEffect(new MoveCardToZoneEffectRequest(
                source.Id, queuedInstanceId, CardZone.QueuePile, AsPlayed: true));
            combat.AddLogEntry(
                StandardCombatLogTypes.CardMovedToZone,
                $"Card '{queuedInstanceId}' was queued by '{source.Id}'.");
            // ⚠⚠ QUEUEING IS A WHOLE ACTION, AND IT HAS TO BE CLOSED LIKE ONE. This returned without closing
            // the scope opened above, so every queued card left one open FOR EVER — the stack only ever grew.
            // A scope that outlives its action is not harmless bookkeeping: "once per action" is claimed
            // AGAINST THE OPEN SCOPE, so with a stale one standing, rules that may fire once per action
            // started firing at status ticks and turn boundaries, where the engine's own rule is that no
            // claim can succeed at all. Found on 2026-09-18 by walking one run through two drivers: a fight
            // rebuilt from its capture (which cannot carry an open scope) spent a Doubt stack where the live
            // fight did not. Closed behind the effect list exactly as a program-less card's action is — the
            // card's own program is a separate action later, and QueueResolution opens its own scope for it.
            combat.EnqueueContinuation(c => CloseAction(c, actor));
            return;
        }

        if (card.Program is { } program)
        {
            var buildContext = CreateCardPlayBuildContext(combat, card.Id, source, targetCombatantId);

            Action<EffectProgramExecutionState, CombatState>? onTerminal = null;
            if (cardInstanceId is not null)
            {
                var capturedPlayerId = source.Id;
                var capturedCardId = cardInstanceId.Value;
                var capturedDestZone = PlayedCardDestination(registry, source, card, combat, cardInstanceId);

                // Card placement runs when the on-play program reaches a terminal state, with
                // behaviour defined per outcome so a played card never gets stuck in hand:
                //   Completed — normal play: route the move through the effect queue so move
                //               events and the log fire while the queue is still draining.
                //   Faulted   — the play happened (cost paid, CardPlayed fired) but the program
                //               threw. The queue will not drain further once the fault unwinds,
                //               so move the card directly to its destination zone; a broken play
                //               must not leave a replayable card in hand.
                //   Cancelled — combat ended mid-program: leave the card as-is; combat is over
                //               and the queue has stopped.
                onTerminal = (state, c) =>
                {
                    var zones = c.GetCardZones(capturedPlayerId);
                    if (!zones.ContainsCard(capturedCardId) ||
                        zones.GetCard(capturedCardId).Zone != CardZone.Hand)
                        return;

                    if (state == EffectProgramExecutionState.Completed)
                    {
                        c.EnqueueEffect(new MoveCardToZoneEffectRequest(
                            capturedPlayerId, capturedCardId, capturedDestZone, AsPlayed: true));
                    }
                    else if (state == EffectProgramExecutionState.Faulted)
                    {
                        zones.MoveCardToZone(capturedCardId, capturedDestZone);
                        c.AddLogEntry(
                            StandardCombatLogTypes.CardMovedToZone,
                            $"Card '{capturedCardId}' moved to '{capturedDestZone}' after its " +
                            $"on-play program faulted.");
                    }
                    // Cancelled (combat ended): leave the card as-is; combat is over.
                };
            }

            var executionContext = new EffectExecutionContext<CardPlayContext>(
                new CardPlayContext(card, cardInstanceId), buildContext);

            if (outputScaled)
                executionContext.SetOutputScale(scaleNum, scaleDen);

            var placeCard = onTerminal;
            EffectProgramExecutor.Execute(
                program, executionContext, combat,
                onComplete: null,
                registry: registry.EffectNodeExecutors,
                onTerminal: (state, c) =>
                {
                    placeCard?.Invoke(state, c);
                    CloseAction(c, actor);
                });
        }
        else
        {
            if (cardInstanceId is not null)
                combat.EnqueueEffect(new MoveCardToZoneEffectRequest(
                    source.Id,
                    cardInstanceId.Value,
                    PlayedCardDestination(registry, source, card, combat, cardInstanceId),
                    AsPlayed: true));

            // A card with no program is still an action: close it behind whatever its effect list enqueued.
            combat.EnqueueContinuation(c => CloseAction(c, actor));
        }
    }

    // Where a played card goes. Normally what its definition says; under a decree that no work shall return,
    // the exhaust pile instead — read from the combatant playing it, so the rule binds whoever wears it.
    internal static CardZone PlayedCardDestination(
        CombatDefinitionRegistry registry, CombatantState source, CardDefinition card,
        CombatState? combat = null, CardInstanceId? instance = null) =>
        CombatDecrees.Any(registry, source, CombatRule.PlayedCardsExhaust)
        // A Temporary copy is made for one play.
        || (combat is not null && instance is { } id && combat.GetCardZones(source.Id).ContainsCard(id)
            && combat.GetCardZones(source.Id).GetCard(id).HasMark(StandardCombatIds.TemporaryCopyMark))
            ? CardZone.ExhaustPile
            : card.PlayedCardDestinationZone;

    // Closes an action and announces what it was. Silent when the actor has meanwhile left the fight, and
    // silent when no scope was open (a defensive guard: the close must never invent an action).
    internal static void CloseAction(CombatState combat, CombatantId actor)
    {
        if (!combat.EndActionScope(out var dealtDamage))
            return;
        if (combat.TryGetCombatant(actor, out _))
            combat.EnqueueEvent(new ActionResolvedCombatEvent(actor, dealtDamage));
        // A form whose last box this action stamped is Approved now that it has finished.
        if (combat.GetDesk(actor) is { PendingApproval: true })
            FormEngine.AfterAction(combat, actor);
    }

    // What playing a card — or using an action — would cost right now, every modifier applied, nothing paid and
    // nothing traced. For a host that shows a price before the player commits (an action's 0 or 1).
    public static IReadOnlyList<CalculatedResourceCost> PreviewCosts(
        CombatState combat, CombatDefinitionRegistry registry, CardDefinition card, CombatantState source,
        CombatantId? targetId = null, CardInstanceId? cardInstanceId = null) =>
        CalculateCosts(combat, registry, card, source, targetId, cardInstanceId, trace: false);

    internal static IReadOnlyList<CalculatedResourceCost> CalculateCostsInternal(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardDefinition card,
        CombatantState source,
        CombatantId? targetId,
        CardInstanceId? cardInstanceId) =>
        // Affordability pre-check (PlayCardEffectRequest path). Does not emit the cost-derivation
        // trace — that is owned by the actual payment path so a played card derives its cost once.
        CalculateCosts(combat, registry, card, source, targetId, cardInstanceId, trace: false); private static void AddCardCostPaidLogAndEvent(
        CombatState combat,
        CombatantId sourceCombatantId,
        CardDefinitionId cardDefinitionId,
        CardInstanceId? cardInstanceId,
        IReadOnlyCollection<CalculatedResourceCost> costsToPay)
    {
        if (costsToPay.Count == 0)
            return;

        var costSummary = string.Join(
            ", ",
            costsToPay.Select(cost => $"{cost.Amount} {cost.ResourceId}"));

        combat.AddLogEntry(
            StandardCombatLogTypes.CardCostPaid,
            $"Combatant '{sourceCombatantId}' paid {costSummary} for card '{cardDefinitionId}'.");

        combat.EnqueueEvent(new CardCostPaidCombatEvent(
            SourceCombatantId: sourceCombatantId,
            CardDefinitionId: cardDefinitionId,
            CardInstanceId: cardInstanceId,
            Costs: costsToPay.ToArray()));
    }


    // Whether every registered validator lets this play through.
    //
    // A validator REFUSES by throwing, which is right for the strict path (playing a card that a rule forbids
    // is a programming error there) and wrong for the effect-request path, where the same refusal has to leave
    // the card in hand and the session standing. So the effect path asks this question first: the refusal is
    // caught here and answered as "no", exactly as an unaffordable cost is.
    //
    // PUBLIC because a frontend has to ask it too: a card the rules forbid must be drawn as forbidden rather
    // than refused on click, and the only honest answer is the one the play path would give.
    public static bool IsCardPlayAllowed(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardDefinition card,
        CombatantState source,
        CombatantId? requestedTargetId,
        CardInstanceId? cardInstanceId)
    {
        try
        {
            ValidateCardPlay(combat, registry, card, source, requestedTargetId, cardInstanceId);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void ValidateCardPlay(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardDefinition card,
        CombatantState source,
        CombatantId? requestedTargetId,
        CardInstanceId? cardInstanceId)
    {
        var context = new CardPlayValidationContext(
            Combat: combat,
            Registry: registry,
            Card: card,
            Source: source,
            RequestedTargetId: requestedTargetId,
            CardInstanceId: cardInstanceId);

        foreach (var validator in registry.GetCardPlayValidators())
            validator.Validate(context);
    }

    internal static TriggeredEffectActionBuildContext CreateCardPlayBuildContext(
        CombatState combat,
        CardDefinitionId cardDefinitionId,
        CombatantState source,
        CombatantId? targetCombatantId)
    {
        return new TriggeredEffectActionBuildContext(
            new CombatantTargetSelectionContext(
                Combat: combat,
                Source: source,
                EventTargetId: targetCombatantId),
            new TriggeredEffectActionSource(
                SourceCombatantId: source.Id,
                SourceCardId: cardDefinitionId));
    }

    private static List<IEffectRequest> BuildEffectRequests(
        CombatState combat,
        CardDefinition card,
        CombatantState source,
        CombatantId? requestedTargetId)
    {
        var requests = new List<IEffectRequest>();
        var context = new CardPlayContext(card);
        var buildContext = CreateCardPlayBuildContext(combat, card.Id, source, requestedTargetId);

        foreach (var recipe in card.Effects)
            requests.AddRange(recipe.BuildEffectRequests(context, buildContext));

        return requests;
    }

    private static IReadOnlyList<CalculatedResourceCost> CalculateCosts(
        CombatState combat,
        CombatDefinitionRegistry registry,
        CardDefinition card,
        CombatantState source,
        CombatantId? requestedTargetId,
        CardInstanceId? cardInstanceId,
        bool trace)
    {
        var totalCosts = new Dictionary<ResourceId, int>();

        foreach (var cost in card.Costs)
        {
            if (cost.Amount < 0)
            {
                throw new InvalidOperationException(
                    $"Card '{card.Id}' has a negative cost for resource '{cost.ResourceId}'.");
            }

            var context = new CardCostModificationContext(
                Combat: combat,
                Registry: registry,
                Card: card,
                Source: source,
                Cost: cost,
                RequestedTargetId: requestedTargetId,
                CardInstanceId: cardInstanceId);

            var tracing = trace && combat.TraceListener is not null;
            var steps = tracing ? new List<CardCostModifierStepTrace>() : null;

            var modifiedAmount = cost.Amount;

            foreach (var modifier in registry.GetCardCostModifiers())
            {
                if (card.IsAction && !modifier.PricesActions)
                    continue;
                var before = modifiedAmount;
                var after = Math.Max(0, modifier.ModifyCostAmount(context, before));
                if (tracing && after != before)
                    steps!.Add(new CardCostModifierStepTrace(modifier.ModifierId, before, after));
                modifiedAmount = after;
            }

            if (tracing)
                combat.Trace(new CardCostResolvedTraceEvent(
                    combat.CurrentRound, combat.CurrentTurn,
                    card.Id, cost.ResourceId,
                    BaseAmount: cost.Amount,
                    ModifierSteps: steps!,
                    FinalAmount: modifiedAmount));

            if (modifiedAmount == 0)
                continue;

            if (!totalCosts.TryAdd(cost.ResourceId, modifiedAmount))
                totalCosts[cost.ResourceId] = checked(totalCosts[cost.ResourceId] + modifiedAmount);
        }

        // "No work shall be without measure." Applied here rather than as a cost modifier because a card
        // whose printed cost is zero carries NO cost entry, so there is nothing for a per-entry modifier to
        // raise — the floor has to be able to invent the entry. It is also therefore the LAST word: if a
        // decree made this card free and another forbids free cards, the fight is under both and the card
        // costs the floor. Enlil's Director exists to keep that pair from being spoken together.
        // A decree about WORKS does not reach a hero's action: it is not a card played (ICardCostModifier.PricesActions).
        foreach (var spec in card.IsAction ? [] : CombatDecrees.InForce(registry, source, CombatRule.MinimumCardCost))
        {
            var resource = spec.ResourceOrEnergy;
            var paid = totalCosts.TryGetValue(resource, out var already) ? already : 0;
            if (paid < spec.Amount)
                totalCosts[resource] = spec.Amount;
        }

        return totalCosts
            .Select(pair => new CalculatedResourceCost(pair.Key, pair.Value))
            .ToArray();
    }

    // Whether the source can pay these (already modified) costs for this card right now. A Pledge card always
    // can: it pays what there is and owes the rest. The one answer every playability check asks — the play
    // path, the effect-request path, the hosts and the bots — so they cannot disagree about a pledge.
    public static bool CanPayCosts(
        CardDefinition card,
        CombatantState source,
        IEnumerable<CalculatedResourceCost> costs)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(costs);

        return card.Tags.Contains(StandardCombatIds.PledgeTag)
            || costs.All(cost => source.Resources.TryGetValue(cost.ResourceId, out var resource)
                                 && resource.Current + ReserveOf(source, cost.ResourceId) >= cost.Amount);
    }

    // How much of a resource the source holds in reserve (StandardCombatIds.ReserveTagPrefix): the stacks of its
    // active statuses tagged as a reserve of it.
    public static int ReserveOf(CombatantState source, ResourceId resource)
    {
        ArgumentNullException.ThrowIfNull(source);
        var tag = StandardCombatIds.ReserveTag(resource);
        return source.Statuses.Where(status => status.Tags.Contains(tag)).Sum(status => Math.Max(0, status.Stacks));
    }

    // What a pledge actually pays: min(cost, available) per resource (nothing of a resource it does not have),
    // and the total left unpaid.
    private static IReadOnlyList<CalculatedResourceCost> PledgedCosts(
        CombatantState source,
        IReadOnlyCollection<CalculatedResourceCost> costs,
        out int shortfall)
    {
        shortfall = 0;
        var paid = new List<CalculatedResourceCost>(costs.Count);
        foreach (var cost in costs)
        {
            var available = source.Resources.TryGetValue(cost.ResourceId, out var resource)
                ? Math.Max(0, resource.Current) + ReserveOf(source, cost.ResourceId)
                : 0;
            var amount = Math.Min(cost.Amount, available);
            shortfall += cost.Amount - amount;
            if (amount > 0)
                paid.Add(new CalculatedResourceCost(cost.ResourceId, amount));
        }
        return paid;
    }

    private static void EnsureCostsCanBePaid(
        CombatantState source,
        CardDefinition card,
        IReadOnlyCollection<CalculatedResourceCost> costsToPay)
    {
        if (card.Tags.Contains(StandardCombatIds.PledgeTag))
            return;

        foreach (var cost in costsToPay)
        {
            if (!source.Resources.TryGetValue(cost.ResourceId, out var resource))
            {
                throw new InvalidOperationException(
                    $"Combatant '{source.Id}' does not have resource '{cost.ResourceId}'.");
            }

            if (resource.Current + ReserveOf(source, cost.ResourceId) < cost.Amount)
            {
                throw new InvalidOperationException(
                    $"Combatant '{source.Id}' cannot pay {cost.Amount} '{cost.ResourceId}' for card '{card.Id}'.");
            }
        }
    }

    private static void PayCosts(
        CombatantState source,
        IReadOnlyCollection<CalculatedResourceCost> costsToPay)
    {
        var fromReserve = 0;
        foreach (var cost in costsToPay)
        {
            var resource = source.Resources[cost.ResourceId];
            // The pool first; what it cannot cover comes out of the reserve, stack by stack.
            var fromPool = Math.Min(cost.Amount, Math.Max(0, resource.Current));
            resource.SetCurrent(resource.Current - fromPool);
            var owed = cost.Amount - fromPool;
            if (owed <= 0)
                continue;
            fromReserve += owed;
            var tag = StandardCombatIds.ReserveTag(cost.ResourceId);
            foreach (var reserve in source.Statuses.Where(status => status.Tags.Contains(tag)).ToList())
            {
                if (owed <= 0)
                    break;
                var taken = Math.Min(owed, reserve.Stacks);
                owed -= taken;
                if (taken >= reserve.Stacks)
                    source.RemoveStatus(reserve);
                else
                    reserve.SetStacks(reserve.Stacks - taken);
            }
        }
        // Written only once a reserve has paid at all, so a fight that never touches one keeps the state it had.
        if (fromReserve > 0 || source.GetCounter(StandardCombatIds.ReservePaidCounter) != 0)
            source.SetCounter(StandardCombatIds.ReservePaidCounter, fromReserve);
    }
}


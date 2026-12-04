namespace RogueDeck.Core.Combat;

// The desk's standing rules (bnb-content bureaucrat_master.md §2): the forms come to the desk at the keeper's turn
// start (two on the first), before the Queue resolves; cards stamp today's boxes in order as they are played or as
// Queued ones resolve, an effect that exhausts one of his cards stamps an exhaust box, and an opponent-status box is
// stamped the moment it is next while some opponent has the status; the last stamp Approves the form once the action
// that made it has finished — its moment first, then its program (its reward), then it is filed. An unfinished form
// goes back into the form pile at the keeper's turn end. Registered by the standard package and silent in every game
// without FormRules.
internal static class FormEngine
{
    // The mark a card carries while its last play (or resolution) stamped a box — what a "Stamp:" line asks.
    internal static readonly TagId StampedMark = new("form_stamped");

    // Stamps an unfinished form keeps while it waits in the pile (the KeepStamps bend).
    internal static readonly CounterId KeptStampsCounter = new("form_kept_stamps");

    internal static FormRules? RulesFor(CombatDefinitionRegistry? registry, CombatState combat, CombatantId id) =>
        registry?.Forms is { } rules && combat.TryGetCombatant(id, out var combatant)
        && combatant!.Statuses.Any(s => s.DefinitionId == rules.Keeper)
            ? rules
            : null;

    internal static int Bend(CombatState combat, FormRules rules, CombatantId keeperId, FormBendKind kind)
    {
        if (rules.Bends.Count == 0 || !combat.TryGetCombatant(keeperId, out var keeper))
            return 0;
        var sum = 0;
        foreach (var bend in rules.Bends)
        {
            if (bend.Kind != kind)
                continue;
            foreach (var status in keeper!.Statuses)
                if (status.DefinitionId == bend.Status)
                    sum += Math.Max(1, status.Stacks) * bend.PerStack;
        }
        return sum;
    }

    internal static bool Has(CombatState combat, FormRules rules, CombatantId keeperId, FormBendKind kind) =>
        Bend(combat, rules, keeperId, kind) > 0;

    // The keeper's desk, laid the first time it is asked for in a fight.
    internal static DeskState? DeskOf(CombatState combat, CombatDefinitionRegistry? registry, CombatantId id)
    {
        if (combat.GetDesk(id) is { } desk)
            return desk;
        if (RulesFor(registry, combat, id) is null)
            return null;
        desk = new DeskState();
        combat.SetDesk(id, desk);
        return desk;
    }

    internal static FormSheet? SheetOf(CombatDefinitionRegistry registry, CardInstance card) =>
        registry.CardDefinitions.TryGetValue(card.DefinitionId, out var definition) ? definition.Form : null;

    // The boxes a form asks for under the keeper's bends: the last ones dropped by FewerBoxes, never below one.
    internal static IReadOnlyList<FormBox> BoxesOf(CombatState combat, FormRules rules, CombatantId keeperId, FormSheet sheet)
    {
        var fewer = Bend(combat, rules, keeperId, FormBendKind.FewerBoxes);
        if (fewer <= 0 || sheet.Boxes.Count <= 1)
            return sheet.Boxes;
        return [.. sheet.Boxes.Take(Math.Max(1, sheet.Boxes.Count - fewer))];
    }

    private static CardInstance? Card(CombatState combat, CombatantId keeperId, CardInstanceId? id)
    {
        if (id is not { } cardId)
            return null;
        var zones = combat.GetCardZones(keeperId);
        return zones.ContainsCard(cardId) ? zones.GetCard(cardId) : null;
    }

    // Today's form and its boxes, or null when there is none (or it is not a form after all).
    internal static (CardInstance Card, IReadOnlyList<FormBox> Boxes)? Today(
        CombatState combat, CombatDefinitionRegistry registry, FormRules rules, CombatantId keeperId, DeskState desk)
    {
        if (Card(combat, keeperId, desk.TodayId) is not { Zone: CardZone.Desk } card || SheetOf(registry, card) is not { } sheet)
            return null;
        return (card, BoxesOf(combat, rules, keeperId, sheet));
    }

    // The box today's form asks for next, or null when there is no form or every box is stamped.
    internal static FormBox? NextBox(
        CombatState combat, CombatDefinitionRegistry registry, FormRules rules, CombatantId keeperId, DeskState desk)
    {
        if (desk.PendingApproval || Today(combat, registry, rules, keeperId, desk) is not { } today)
            return null;
        return desk.Stamps < today.Boxes.Count ? today.Boxes[desk.Stamps] : null;
    }

    // ── the pile ────────────────────────────────────────────────────────────────────────────────────────

    // The top form of the pile comes to the desk; null when the pile is empty.
    private static CardInstanceId? Draw(CombatState combat, CombatantId keeperId)
    {
        var zones = combat.GetCardZones(keeperId);
        if (zones.FormPile.Count == 0)
            return null;
        var card = zones.FormPile[0];
        zones.MoveCardToZone(card.Id, CardZone.Desk);
        return card.Id;
    }

    // A form goes back into the pile at a random place (the fight's seeded RNG).
    private static void ShuffleBack(CombatState combat, CombatantId keeperId, CardInstanceId formId)
    {
        var zones = combat.GetCardZones(keeperId);
        if (!zones.ContainsCard(formId))
            return;
        var others = zones.FormPile.Count(c => c.Id != formId);
        var index = CombatRandom.CreateShuffledIndexes(others + 1, combat.RandomSeed, combat.RandomStep)[0];
        combat.AdvanceRandomStep();
        zones.MoveCardToZoneAt(formId, CardZone.FormPile, index);
    }

    // Today's form leaves its place unfinished: back into the pile, its stamps kept on it under the bend.
    private static void SendBackToday(CombatState combat, FormRules rules, CombatantId keeperId, DeskState desk)
    {
        if (Card(combat, keeperId, desk.TodayId) is { Zone: CardZone.Desk } today)
        {
            today.SetMarkCounter(KeptStampsCounter, Has(combat, rules, keeperId, FormBendKind.KeepStamps) ? desk.Stamps : 0);
            ShuffleBack(combat, keeperId, today.Id);
            combat.AddLogEntry(StandardCombatLogTypes.CardMovedToZone,
                $"Form '{today.Id}' of '{keeperId}' went back into the form pile unfinished.");
        }
        desk.TodayId = null;
        desk.Stamps = 0;
        desk.PendingApproval = false;
    }

    // A form becomes today's: the stamps it kept, and a carried first stamp.
    private static void BecomeToday(CombatState combat, CombatDefinitionRegistry registry, FormRules rules,
        CombatantId keeperId, DeskState desk, CardInstanceId? formId)
    {
        desk.TodayId = formId;
        desk.Stamps = 0;
        desk.PendingApproval = false;
        if (Card(combat, keeperId, formId) is not { } card)
            return;
        var kept = card.GetMarkCounter(KeptStampsCounter);
        card.SetMarkCounter(KeptStampsCounter, 0);
        if (Today(combat, registry, rules, keeperId, desk) is { } today)
            desk.Stamps = Math.Clamp(kept, 0, Math.Max(0, today.Boxes.Count - 1));
        if (desk.CarryStamp)
        {
            desk.CarryStamp = false;
            Stamp(combat, registry, rules, keeperId, desk);
        }
    }

    // ── turns ───────────────────────────────────────────────────────────────────────────────────────────

    internal static void TurnStarted(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is not { } rules || DeskOf(combat, registry, keeperId) is not { } desk)
            return;
        desk.StampedThisTurn = 0;
        desk.FirstCardSeen = false;
        if (desk.TodayId is not null)
            SendBackToday(combat, rules, keeperId, desk);
        if (!desk.Opened)
        {
            desk.Opened = true;
            var first = Draw(combat, keeperId);
            desk.TomorrowId = rules.FirstDraw >= 2 ? Draw(combat, keeperId) : null;
            BecomeToday(combat, registry, rules, keeperId, desk, first);
        }
        else
        {
            // No form was waiting as tomorrow's (the pile had run dry): today's comes straight from the pile, so an
            // unfinished form shuffled back last night is on the desk again rather than a turn late.
            var next = desk.TomorrowId ?? Draw(combat, keeperId);
            desk.TomorrowId = Draw(combat, keeperId);
            BecomeToday(combat, registry, rules, keeperId, desk, next);
        }
        Settle(combat, registry, keeperId);
    }

    internal static void TurnEnded(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is not { } rules || combat.GetDesk(keeperId) is not { } desk)
            return;
        if (desk.TodayId is not null && !desk.PendingApproval)
            SendBackToday(combat, rules, keeperId, desk);
    }

    // ── stamping ────────────────────────────────────────────────────────────────────────────────────────

    // One box of today's form is stamped. The last one makes the form complete: it is Approved at once, or — inside an
    // action — when that action has finished.
    internal static void Stamp(CombatState combat, CombatDefinitionRegistry registry, FormRules rules,
        CombatantId keeperId, DeskState desk)
    {
        if (desk.PendingApproval || Today(combat, registry, rules, keeperId, desk) is not { } today
            || desk.Stamps >= today.Boxes.Count)
            return;
        desk.Stamps++;
        desk.StampedThisTurn++;
        combat.AddLogEntry(StandardCombatLogTypes.FormStamped,
            $"Form '{today.Card.Id}' of '{keeperId}': box {desk.Stamps} of {today.Boxes.Count} stamped.");
        combat.EnqueueEvent(new FormMomentCombatEvent(
            keeperId, FormMoment.BoxStamped, desk.Stamps, today.Card.Id, today.Card.DefinitionId));
        if (desk.Stamps >= today.Boxes.Count)
        {
            desk.PendingApproval = true;
            if (!combat.HasOpenActionScope)
                Approve(combat, registry, rules, keeperId, desk);
            return;
        }
        Settle(combat, registry, keeperId);
    }

    // A card of the keeper's was played, or a Queued one resolves: it stamps the next box if it fits (any box, as the
    // keeper's first card of the turn under the bend), and carries the stamped mark exactly while it did.
    internal static void CardPlayed(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId,
        CardDefinition card, CardInstanceId instanceId)
    {
        var zones = combat.GetCardZones(keeperId);
        var instance = zones.ContainsCard(instanceId) ? zones.GetCard(instanceId) : null;
        instance?.RemoveMark(StampedMark);
        if (RulesFor(registry, combat, keeperId) is not { } rules || DeskOf(combat, registry, keeperId) is not { } desk)
            return;
        var keeper = combat.GetCombatant(keeperId);
        keeper.SetCounter(DeskView.PlayStampedCounter, 0);
        var first = !desk.FirstCardSeen;
        desk.FirstCardSeen = true;
        if (NextBox(combat, registry, rules, keeperId, desk) is not { } box)
            return;
        var fits = (first && Has(combat, rules, keeperId, FormBendKind.FirstCardStampsAny))
            || box.Kind == FormBoxKind.Any
            || (box.Kind == FormBoxKind.Played && box.Tag is { } tag && card.Tags.Contains(tag));
        if (!fits)
            return;
        instance?.AddMark(StampedMark);
        keeper.SetCounter(DeskView.PlayStampedCounter, 1);
        Stamp(combat, registry, rules, keeperId, desk);
    }

    // An effect moved one of the keeper's cards to the Exhaust pile.
    internal static void CardExhaustedByEffect(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is not { } rules || combat.GetDesk(keeperId) is not { } desk)
            return;
        if (NextBox(combat, registry, rules, keeperId, desk) is { Kind: FormBoxKind.Exhausted })
            Stamp(combat, registry, rules, keeperId, desk);
    }

    // Opponent-status boxes are stamped the moment they are next while some living opponent has the status.
    internal static void Settle(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is not { } rules || combat.GetDesk(keeperId) is not { } desk)
            return;
        while (NextBox(combat, registry, rules, keeperId, desk) is { Kind: FormBoxKind.OpponentStatus, Status: { } status }
               && Opponents(combat, keeperId).Any(o => o.Statuses.Any(s => s.DefinitionId == status && s.Stacks > 0)))
        {
            var before = desk.Stamps;
            Stamp(combat, registry, rules, keeperId, desk);
            if (desk.Stamps == before)
                break;
        }
    }

    internal static void SettleAll(CombatState combat, CombatDefinitionRegistry registry)
    {
        foreach (var keeper in combat.DesksByCombatant.Keys.ToList())
            Settle(combat, registry, keeper);
    }

    internal static IEnumerable<CombatantState> Opponents(CombatState combat, CombatantId keeperId)
    {
        var team = combat.GetCombatant(keeperId).TeamId;
        return combat.Combatants.Where(c => c.IsAlive && c.Health.Current > 0 && c.TeamId != team);
    }

    // ── Approval ────────────────────────────────────────────────────────────────────────────────────────

    // The action that stamped the last box has finished.
    internal static void AfterAction(CombatState combat, CombatantId keeperId)
    {
        if (combat.DefinitionRegistry is not { } registry || combat.GetDesk(keeperId) is not { PendingApproval: true } desk
            || RulesFor(registry, combat, keeperId) is not { } rules || combat.HasOpenActionScope)
            return;
        Approve(combat, registry, rules, keeperId, desk);
    }

    // Today's form is Approved: its moment (what listens to it — the Paperwork, a relic — answers first), then its
    // program as the reward, then it is filed (or goes back into the pile, if it returns).
    internal static void Approve(CombatState combat, CombatDefinitionRegistry registry, FormRules rules,
        CombatantId keeperId, DeskState desk)
    {
        if (Today(combat, registry, rules, keeperId, desk) is not { } today)
        {
            desk.PendingApproval = false;
            return;
        }
        var formId = today.Card.Id;
        var definition = registry.GetCard(today.Card.DefinitionId);
        desk.Approved++;
        combat.AddLogEntry(StandardCombatLogTypes.FormApproved,
            $"Form '{definition.Id}' ({formId}) of '{keeperId}' was Approved.");
        combat.EnqueueEvent(new FormMomentCombatEvent(
            keeperId, FormMoment.Approved, today.Boxes.Count, formId, definition.Id));
        if (Has(combat, rules, keeperId, FormBendKind.CarryFirstStamp))
            desk.CarryStamp = true;
        combat.EnqueueContinuation(c => Reward(c, registry, keeperId, formId, definition));
    }

    private static void Reward(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId,
        CardInstanceId formId, CardDefinition definition)
    {
        if (combat.Result != CombatResult.Ongoing || !combat.TryGetCombatant(keeperId, out var keeper) || keeper is null)
            return;
        if (definition.Program is not { } program)
        {
            File(combat, registry, keeperId, formId);
            return;
        }
        var buildContext = CombatCardPlayProcessor.CreateCardPlayBuildContext(combat, definition.Id, keeper, null);
        combat.BeginActionScope();
        EffectProgramExecutor.Execute(
            program,
            new EffectExecutionContext<CardPlayContext>(new CardPlayContext(definition, formId), buildContext),
            combat,
            onComplete: null,
            registry: registry.EffectNodeExecutors,
            onTerminal: (state, c) =>
            {
                c.EndActionScope();
                if (state == EffectProgramExecutionState.Faulted)
                    return;
                File(c, registry, keeperId, formId);
                // A form the reward brought to the desk (Tomorrow's form becomes today's now) may have been
                // completed inside it.
                AfterAction(c, keeperId);
            });
    }

    // An Approved form leaves the desk: filed for the rest of the fight, or back into the pile if it returns.
    internal static void File(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId, CardInstanceId formId)
    {
        var zones = combat.GetCardZones(keeperId);
        if (zones.ContainsCard(formId) && zones.GetCard(formId) is { Zone: CardZone.Desk } card)
        {
            if (SheetOf(registry, card) is { Returns: true })
                ShuffleBack(combat, keeperId, formId);
            else
                zones.MoveCardToZone(formId, CardZone.FiledForms);
        }
        if (combat.GetDesk(keeperId) is { } desk && desk.TodayId == formId)
        {
            desk.TodayId = null;
            desk.Stamps = 0;
            desk.PendingApproval = false;
        }
    }

    // ── moves a card can make ───────────────────────────────────────────────────────────────────────────

    internal static void StampNext(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is { } rules && combat.GetDesk(keeperId) is { } desk)
            Stamp(combat, registry, rules, keeperId, desk);
    }

    // Every box left on today's form is stamped.
    internal static void ApproveToday(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is not { } rules || combat.GetDesk(keeperId) is not { } desk)
            return;
        while (!desk.PendingApproval && Today(combat, registry, rules, keeperId, desk) is { } today
               && desk.Stamps < today.Boxes.Count)
            Stamp(combat, registry, rules, keeperId, desk);
    }

    // Today's form and tomorrow's change places; the one that leaves today's place loses its stamps (keeps them under
    // the bend).
    internal static void Swap(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is not { } rules || combat.GetDesk(keeperId) is not { } desk
            || desk.PendingApproval)
            return;
        var leaving = desk.TodayId;
        if (Card(combat, keeperId, leaving) is { } left)
            left.SetMarkCounter(KeptStampsCounter, Has(combat, rules, keeperId, FormBendKind.KeepStamps) ? desk.Stamps : 0);
        var coming = desk.TomorrowId;
        desk.TomorrowId = leaving;
        BecomeToday(combat, registry, rules, keeperId, desk, coming);
        Settle(combat, registry, keeperId);
    }

    // Tomorrow's form becomes today's now (and a new one is drawn as tomorrow's). Today's form, if it is the one being
    // Approved, is filed first; an unfinished one goes back into the pile.
    internal static void AdvanceNow(CombatState combat, CombatDefinitionRegistry registry, CombatantId keeperId)
    {
        if (RulesFor(registry, combat, keeperId) is not { } rules || combat.GetDesk(keeperId) is not { } desk)
            return;
        if (desk.TodayId is { } todayId)
        {
            if (Today(combat, registry, rules, keeperId, desk) is { } today && desk.Stamps >= today.Boxes.Count)
                File(combat, registry, keeperId, todayId);
            else
                SendBackToday(combat, rules, keeperId, desk);
        }
        var next = desk.TomorrowId ?? Draw(combat, keeperId);
        desk.TomorrowId = Draw(combat, keeperId);
        BecomeToday(combat, registry, rules, keeperId, desk, next);
        Settle(combat, registry, keeperId);
    }
}

// The keeper's turn start: the forms move up (two come on the first turn). Registered ahead of the Queue's window, so
// Queued cards resolving at this turn start stamp today's new form.
public sealed class FormTurnStartedHandler : CombatEventHandler<TurnStartedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, TurnStartedCombatEvent e) =>
        FormEngine.TurnStarted(combat, registry, e.CombatantId);
}

// The keeper's turn end: an unfinished form goes back into the pile.
public sealed class FormTurnEndedHandler : CombatEventHandler<TurnEndedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, TurnEndedCombatEvent e) =>
        FormEngine.TurnEnded(combat, registry, e.CombatantId);
}

// Several of a keeper's cards exhausted at once by an effect ("exhaust your hand"): each one stamps.
public sealed class FormCardsExhaustedHandler : CombatEventHandler<CardsMovedBetweenZonesCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, CardsMovedBetweenZonesCombatEvent e)
    {
        if (registry.Forms is null || e.ToZone != CardZone.ExhaustPile || e.FromZone == CardZone.ExhaustPile)
            return;
        foreach (var _ in e.CardInstanceIds)
            FormEngine.CardExhaustedByEffect(combat, registry, e.CombatantId);
    }
}

// An opponent gaining (or losing) a status may make an opponent-status box next in line stampable.
public sealed class FormSettleOnStatusAppliedHandler : CombatEventHandler<StatusAppliedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, StatusAppliedCombatEvent e)
    {
        if (registry.Forms is not null && combat.DesksByCombatant.Count > 0)
            FormEngine.SettleAll(combat, registry);
    }
}

public sealed class FormSettleOnStatusMergedHandler : CombatEventHandler<StatusMergedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, StatusMergedCombatEvent e)
    {
        if (registry.Forms is not null && combat.DesksByCombatant.Count > 0)
            FormEngine.SettleAll(combat, registry);
    }
}

public sealed class FormSettleOnStacksChangedHandler : CombatEventHandler<StatusStacksChangedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, StatusStacksChangedCombatEvent e)
    {
        if (registry.Forms is not null && combat.DesksByCombatant.Count > 0 && e.NewStacks > e.OldStacks)
            FormEngine.SettleAll(combat, registry);
    }
}

// What the screen reads of a keeper's desk.
public static class DeskView
{
    // Set on the keeper as each of his cards is played or resolves: 1 when it stamped a box, 0 when it did not — what
    // a "Stamp:" line on that card asks (the card's own program runs after the stamp).
    public static readonly CounterId PlayStampedCounter = new("form_play_stamped");

    public static bool IsKeeper(CombatState combat, CombatDefinitionRegistry? registry, CombatantId keeper) =>
        FormEngine.RulesFor(registry ?? combat.DefinitionRegistry, combat, keeper) is not null;

    public static DeskState? Desk(CombatState combat, CombatantId keeper) => combat.GetDesk(keeper);

    // The boxes a form asks for right now, under the keeper's bends (empty for a card that is not a form).
    public static IReadOnlyList<FormBox> Boxes(CombatState combat, CombatDefinitionRegistry? registry, CombatantId keeper,
        CardDefinitionId form)
    {
        var reg = registry ?? combat.DefinitionRegistry;
        if (reg is null || !reg.CardDefinitions.TryGetValue(form, out var definition) || definition.Form is not { } sheet)
            return [];
        return FormEngine.RulesFor(reg, combat, keeper) is { } rules
            ? FormEngine.BoxesOf(combat, rules, keeper, sheet)
            : sheet.Boxes;
    }

    // The box today's form asks for next (null with no form, or with every box stamped).
    public static FormBox? NextBox(CombatState combat, CombatDefinitionRegistry? registry, CombatantId keeper)
    {
        var reg = registry ?? combat.DefinitionRegistry;
        return reg is not null && FormEngine.RulesFor(reg, combat, keeper) is { } rules && combat.GetDesk(keeper) is { } desk
            ? FormEngine.NextBox(combat, reg, rules, keeper, desk)
            : null;
    }

    public static bool HideTomorrow(CombatState combat, CombatDefinitionRegistry? registry, CombatantId keeper) =>
        FormEngine.RulesFor(registry ?? combat.DefinitionRegistry, combat, keeper) is { } rules
        && FormEngine.Has(combat, rules, keeper, FormBendKind.HideTomorrow);

    // Whether a card stamped a box when it was last played or resolved.
    public static bool Stamped(CardInstance card) => card.HasMark(FormEngine.StampedMark);
}

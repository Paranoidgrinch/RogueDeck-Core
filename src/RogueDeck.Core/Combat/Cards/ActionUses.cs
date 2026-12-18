namespace RogueDeck.Core.Combat;

// WHO MAY USE AN ACTION, AND HOW OFTEN (CardDefinition.GrantedBy, UsesPerCombat, UsesPerTurn).
//
// A character's own actions (a cauldron's BREW) are its for the whole fight. An action a STATUS lends is its
// wearer's only while the status is worn: a relic that says "once a fight, you may…" puts its status on the hero
// and the status lends the action. Either kind may be limited to a number of uses in a fight and in a turn.
//
// The uses are counted on the user, in counters of its own ("standard.action_uses:<action>"), so a snapshot, a
// hash and a replay carry them like any other counter. A turn's count is stamped with the round it was made in and
// reads 0 in any other round — nothing has to reset it.
public static class ActionUses
{
    public static CounterId CombatCounter(CardDefinitionId action) => new($"standard.action_uses:{action.value}");
    public static CounterId TurnCounter(CardDefinitionId action) => new($"standard.action_turn_uses:{action.value}");
    public static CounterId TurnStamp(CardDefinitionId action) => new($"standard.action_turn_round:{action.value}");

    public static int UsedThisCombat(CombatantState user, CardDefinitionId action) =>
        user.GetCounter(CombatCounter(action));

    public static int UsedThisTurn(CombatState combat, CombatantState user, CardDefinitionId action) =>
        user.GetCounter(TurnStamp(action)) == combat.CurrentRound ? user.GetCounter(TurnCounter(action)) : 0;

    // How many more times the action may be used right now: the smaller of what is left of the fight's and of the
    // turn's allowance. Null when it has no limit at all.
    public static int? Left(CombatState combat, CombatantState user, CardDefinition action)
    {
        ArgumentNullException.ThrowIfNull(combat);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(action);
        int? left = null;
        if (action.UsesPerCombat > 0)
            left = Math.Max(0, action.UsesPerCombat - UsedThisCombat(user, action.Id));
        if (action.UsesPerTurn > 0)
        {
            var turn = Math.Max(0, action.UsesPerTurn - UsedThisTurn(combat, user, action.Id));
            left = left is { } fight ? Math.Min(fight, turn) : turn;
        }
        return left;
    }

    // Whether the user wears what lends it the action (always true for an action nothing lends).
    public static bool IsGranted(CombatantState user, CardDefinition action)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(action);
        return action.GrantedBy is not { } status || user.Statuses.Any(s => s.DefinitionId == status);
    }

    // Counted once the action has been paid for, before anything it does.
    public static void Record(CombatState combat, CombatantState user, CardDefinition action)
    {
        ArgumentNullException.ThrowIfNull(combat);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(action);
        if (action.UsesPerCombat > 0)
            user.SetCounter(CombatCounter(action.Id), UsedThisCombat(user, action.Id) + 1);
        if (action.UsesPerTurn > 0)
        {
            var used = UsedThisTurn(combat, user, action.Id);
            user.SetCounter(TurnStamp(action.Id), combat.CurrentRound);
            user.SetCounter(TurnCounter(action.Id), used + 1);
        }
    }

    // The user's actions in this fight: its character's own, then those its statuses lend it, in the order it
    // wears them. The character's list itself when nothing is lent, which is nearly always.
    public static IReadOnlyList<CardDefinitionId> Of(
        IReadOnlyList<CardDefinitionId> own, CombatDefinitionRegistry registry, CombatantState? user)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(registry);
        if (user is null)
            return own;
        List<CardDefinitionId>? all = null;
        foreach (var status in user.Statuses)
            foreach (var action in registry.ActionsGrantedBy(status.DefinitionId))
            {
                all ??= [.. own];
                if (!all.Contains(action))
                    all.Add(action);
            }
        return all ?? own;
    }
}

// Refuses an action its user is not lent (the status is gone) or has used up for the fight or the turn. A card is
// never limited, so this passes every card play.
public sealed class ActionUseCardPlayValidator : ICardPlayValidator
{
    public string ModifierId => "standard.action_use_validator";
    public int Priority => 160;

    public void Validate(CardPlayValidationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Card.IsAction)
            return;
        if (!ActionUses.IsGranted(context.Source, context.Card))
            throw new InvalidOperationException($"'{context.Card.Id}' is not lent to '{context.Source.Id}' now.");
        if (ActionUses.Left(context.Combat, context.Source, context.Card) is 0)
            throw new InvalidOperationException($"'{context.Card.Id}' has been used as often as it may be.");
    }
}

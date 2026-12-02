namespace RogueDeck.Core.Combat;

// The brooms' standing rules (bnb-content zauberlehrling_master.md §2.1): the line is made with the Old Broom when its
// bearer's first turn starts; every broom that is not a bucket sweeps at the end of the bearer's turn and Restless
// ones again at its start; Block the bearer gains stands in buckets, which a hit drains front to back and breaks
// where it overflows them, and which tip out when the Block clears; the Puddles rise to an Overflow. Registered by the
// standard package and silent in every game without BroomRules.
internal static class BroomEngine
{
    internal static BroomRules? RulesFor(CombatDefinitionRegistry? registry, CombatState combat, CombatantId id) =>
        registry?.Brooms is { } rules && combat.TryGetCombatant(id, out var combatant)
        && combatant!.Statuses.Any(s => s.DefinitionId == rules.Bearer)
            ? rules
            : null;

    // The bearer's line, made with the Old Broom the first time it is asked for in a fight.
    internal static BroomLineState? LineOf(CombatState combat, CombatDefinitionRegistry? registry, CombatantId id)
    {
        if (combat.GetBroomLine(id) is { } line)
            return line;
        if (RulesFor(registry, combat, id) is not { } rules)
            return null;
        line = new BroomLineState();
        line.Add(rules.OldBroomMomentum, isOld: true);
        combat.SetBroomLine(id, line);
        return line;
    }

    internal static int BlockOf(CombatantState combatant) =>
        combatant.DefensivePools.TryGetValue(StandardCombatIds.BlockDefensivePool, out var pool) ? pool.Current : 0;

    private static void AddBlock(CombatantState combatant, int amount)
    {
        if (amount <= 0)
            return;
        if (combatant.DefensivePools.TryGetValue(StandardCombatIds.BlockDefensivePool, out var pool))
            pool.SetCurrent((int)Math.Min(int.MaxValue, (long)pool.Current + amount));
        else
            combatant.AddDefensivePool(StandardCombatIds.BlockDefensivePool, new ValuePoolState(current: amount));
    }

    private static void TakeBlock(CombatantState combatant, int amount)
    {
        if (amount > 0 && combatant.DefensivePools.TryGetValue(StandardCombatIds.BlockDefensivePool, out var pool))
            pool.SetCurrent(Math.Max(0, pool.Current - amount));
    }

    // ── Block and buckets ───────────────────────────────────────────────────────────────────────────────

    // Block the bearer has just gained (already in its pool) goes into the front bucket. With no bucket yet, the front
    // broom turns into one first, and the water its Momentum brings is Block too.
    internal static void PourBlock(CombatState combat, CombatDefinitionRegistry registry, CombatantId bearerId, int amount)
    {
        if (amount <= 0 || LineOf(combat, registry, bearerId) is not { } line)
            return;
        var bucket = line.FrontBucket;
        if (bucket is null)
        {
            if (line.FrontBroom is not { } broom)
                return;
            broom.IsBucket = true;
            broom.Water = broom.Momentum;
            AddBlock(combat.GetCombatant(bearerId), broom.Momentum);
            bucket = broom;
            combat.AddLogEntry(StandardCombatLogTypes.BlockGained,
                $"Broom {broom.Id} of '{bearerId}' stood still as a bucket and brought {broom.Momentum} water.");
        }
        bucket.Water += amount;
    }

    // Every new bucket the moves make: the broom stands still and brings its Momentum (and Extra) as water.
    internal static void MakeBucket(CombatState combat, CombatantId bearerId, BroomFigure broom, int extra)
    {
        if (broom.IsBucket)
        {
            broom.Water += Math.Max(0, extra);
            AddBlock(combat.GetCombatant(bearerId), Math.Max(0, extra));
            return;
        }
        broom.IsBucket = true;
        broom.Water = broom.Momentum + Math.Max(0, extra);
        AddBlock(combat.GetCombatant(bearerId), broom.Water);
    }

    // A hit the bearer's Block met: it drains the buckets front to back, and a bucket it hits for more than it holds
    // breaks (its broom is lost; the Old Broom stands up again next turn). The HP outcome is the pool's, unchanged.
    internal static void TakeHit(CombatState combat, CombatDefinitionRegistry registry, CombatantId bearerId, int hit)
    {
        if (hit <= 0 || combat.GetBroomLine(bearerId) is not { } line || RulesFor(registry, combat, bearerId) is null)
            return;
        var remaining = hit;
        foreach (var bucket in line.Figures.Where(f => f.IsBucket).ToList())
        {
            if (remaining <= 0)
                break;
            if (remaining > bucket.Water)
            {
                remaining -= bucket.Water;
                bucket.Water = 0;
                Break(combat, bearerId, line, bucket);
            }
            else
            {
                bucket.Water -= remaining;
                remaining = 0;
            }
        }
    }

    private static void Break(CombatState combat, CombatantId bearerId, BroomLineState line, BroomFigure bucket)
    {
        line.Remove(bucket);
        if (bucket.IsOld)
            line.OldBroomDown = true;
        else
            line.BroomsLost++;
        combat.AddLogEntry(StandardCombatLogTypes.DamageDealt,
            $"A bucket of '{bearerId}' broke{(bucket.IsOld ? " (the Old Broom will stand up again)" : "")}.");
        combat.EnqueueEvent(new BucketBrokenCombatEvent(bearerId, bucket.Id, bucket.IsOld));
    }

    // Block the bearer lost some other way (a cost, a strip): drained front to back, nothing breaks.
    internal static void Drain(CombatState combat, CombatantId bearerId, int amount)
    {
        if (amount <= 0 || combat.GetBroomLine(bearerId) is not { } line)
            return;
        foreach (var bucket in line.Figures.Where(f => f.IsBucket))
        {
            var take = Math.Min(amount, bucket.Water);
            bucket.Water -= take;
            amount -= take;
            if (amount <= 0)
                break;
        }
    }

    // The bearer's Block cleared (its turn start): every bucket tips out and stands up as a broom.
    internal static void TipOutAll(CombatState combat, CombatantId bearerId)
    {
        if (combat.GetBroomLine(bearerId) is not { } line)
            return;
        foreach (var bucket in line.Figures.Where(f => f.IsBucket))
        {
            bucket.IsBucket = false;
            bucket.Water = 0;
        }
    }

    // One bucket tipped out on purpose: its water leaves the Block and is remembered for the card text after it.
    internal static void TipOut(CombatState combat, CombatantId bearerId, BroomLineState line, BroomFigure bucket)
    {
        line.WaterTipped = bucket.Water;
        TakeBlock(combat.GetCombatant(bearerId), bucket.Water);
        bucket.IsBucket = false;
        bucket.Water = 0;
    }

    // ── Brooms ──────────────────────────────────────────────────────────────────────────────────────────

    // A new broom at the back; with no room, the back broom gains its Momentum instead.
    internal static void Animate(CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line, int momentum)
    {
        if (line.Count >= rules.MaxBrooms)
        {
            if (line.Figures.Count > 0)
                line.Figures[^1].Momentum += Math.Max(0, momentum);
            return;
        }
        var broom = line.Add(momentum);
        combat.EnqueueEvent(new BroomAnimatedCombatEvent(bearerId, broom.Id));
    }

    // The living combatants opposing the bearer, front first.
    internal static IEnumerable<CombatantState> Opponents(CombatState combat, CombatantId bearerId)
    {
        var team = combat.GetCombatant(bearerId).TeamId;
        return combat.Combatants.Where(c => c.IsAlive && c.TeamId != team);
    }

    // ── Puddles and the Overflow ────────────────────────────────────────────────────────────────────────

    // Puddles in (positive) or out (negative). Reaching OverflowAt brings the Overflow at once.
    internal static void AddPuddles(CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line, int amount)
    {
        if (amount < 0)
        {
            var removed = Math.Min(line.Puddles, -amount);
            line.Puddles -= removed;
            line.PuddlesRemoved = removed;
            return;
        }
        if (amount == 0)
            return;
        line.Puddles += amount;
        if (line.Puddles >= rules.OverflowAt)
            Overflow(combat, rules, bearerId, line);
    }

    internal static void RemoveAllPuddles(BroomLineState line)
    {
        line.PuddlesRemoved = line.Puddles;
        line.Puddles = 0;
    }

    // The Overflow: its damage to every enemy (double on the Doused, who are dry again after) and to the bearer, past
    // Block and not an attack; then the Puddles are back at 0.
    internal static void Overflow(CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line)
    {
        line.Puddles = 0;
        line.Overflows++;
        combat.AddLogEntry(StandardCombatLogTypes.DamageDealt,
            $"The Overflow of '{bearerId}' came: {rules.OverflowDamage} damage to everyone.");
        foreach (var enemy in Opponents(combat, bearerId).ToList())
        {
            var doused = rules.Doused is { } d && enemy.Statuses.Any(s => s.DefinitionId == d);
            combat.EnqueueEffect(new DealDamageEffectRequest(
                enemy.Id, doused ? rules.OverflowDamage * 2 : rules.OverflowDamage, bearerId,
                Kind: DamageKind.DamageOverTime, IgnoresBlock: true));
            if (doused)
                combat.EnqueueEffect(new RemoveStatusEffectRequest(enemy.Id, rules.Doused!.Value));
        }
        combat.EnqueueEffect(new DealDamageEffectRequest(
            bearerId, rules.OverflowDamage, bearerId, Kind: DamageKind.DamageOverTime, IgnoresBlock: true));
        combat.EnqueueEvent(new OverflowResolvedCombatEvent(bearerId, rules.OverflowDamage));
    }

    // ── Strikes and sweeps ──────────────────────────────────────────────────────────────────────────────

    // One planned strike: which broom swings, at whom (null ⇒ the front enemy), for how much more than its Momentum.
    internal readonly record struct Swing(int FigureId, CombatantId? Aim, int Bonus, bool Sweep);

    // The swings one after another, each waiting for the hit before it to land (so a kill moves the next swing on to
    // the front enemy). A sweep also fetches water and speeds the broom up. `after` runs once all are done.
    internal static void Swings(
        CombatState combat, BroomRules rules, CombatantId bearerId, IReadOnlyList<Swing> swings,
        CardDefinitionId? card, CombatEffectChainContext? chain, Action<CombatState> after)
    {
        var index = 0;
        Next(combat);

        void Next(CombatState c)
        {
            using var scope = chain is null ? null : c.EnterEffectChain(chain);
            while (index < swings.Count)
            {
                var swing = swings[index++];
                if (c.Result != CombatResult.Ongoing || c.GetBroomLine(bearerId) is not { } line
                    || !c.TryGetCombatant(bearerId, out var bearer) || !bearer!.IsAlive)
                    break;
                var broom = line.Figures.FirstOrDefault(f => f.Id == swing.FigureId);
                if (broom is null)
                    continue;
                var target = swing.Aim is { } aim && c.TryGetCombatant(aim, out var aimed) && aimed!.IsAlive
                    && aimed.TeamId != bearer.TeamId
                        ? aimed
                        : Opponents(c, bearerId).FirstOrDefault();
                if (target is null)
                    break;
                var amount = Math.Max(0, broom.Momentum + swing.Bonus);
                if (broom.Soaked)
                {
                    amount *= 2;
                    broom.Soaked = false;
                }
                c.EnqueueEffect(new DealDamageEffectRequest(target.Id, amount, bearerId, card));
                if (swing.Sweep)
                {
                    var swept = broom;
                    c.EnqueueContinuation(cc =>
                    {
                        using var inner = chain is null ? null : cc.EnterEffectChain(chain);
                        if (cc.GetBroomLine(bearerId) is { } l && l.Figures.Contains(swept))
                        {
                            swept.Momentum += rules.SweepMomentum;
                            cc.EnqueueEvent(new BroomSweptCombatEvent(bearerId, swept.Id));
                            AddPuddles(cc, rules, bearerId, l, rules.SweepPuddles);
                        }
                        cc.EnqueueContinuation(Next);
                    });
                }
                else
                    c.EnqueueContinuation(Next);
                return;
            }
            c.EnqueueContinuation(after);
        }
    }

    // Every broom that is not a bucket sweeps (the end of the bearer's turn, or a card's extra sweep); with
    // onlyRestless, only the Restless ones (the start of its turn).
    internal static void SweepAll(
        CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line, bool onlyRestless,
        CombatEffectChainContext? chain, Action<CombatState> after)
    {
        var swings = line.Figures
            .Where(f => !f.IsBucket && (!onlyRestless || f.Restless))
            .Select(f => new Swing(f.Id, null, 0, Sweep: true))
            .ToList();
        Swings(combat, rules, bearerId, swings, null, chain, after);
    }
}

// The end of a bearer's turn: every broom sweeps.
public sealed class BroomTurnEndedHandler : CombatEventHandler<TurnEndedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, TurnEndedCombatEvent e)
    {
        if (BroomEngine.RulesFor(registry, combat, e.CombatantId) is not { } rules
            || BroomEngine.LineOf(combat, registry, e.CombatantId) is not { } line)
            return;
        BroomEngine.SweepAll(combat, rules, e.CombatantId, line, onlyRestless: false, null, _ => { });
    }
}

// The start of a bearer's turn: the line made (first turn), the Old Broom back on its feet if it broke, and — once
// the turn start has settled — the Restless brooms sweep. (The buckets tipped out with the Block clear before this.)
public sealed class BroomTurnStartedHandler : CombatEventHandler<TurnStartedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, TurnStartedCombatEvent e)
    {
        if (BroomEngine.RulesFor(registry, combat, e.CombatantId) is not { } rules
            || BroomEngine.LineOf(combat, registry, e.CombatantId) is not { } line)
            return;
        if (line.OldBroomDown)
        {
            line.OldBroomDown = false;
            line.Add(rules.OldBroomReturnMomentum, isOld: true, at: 0);
        }
        var bearer = e.CombatantId;
        if (line.Figures.Any(f => f.Restless && !f.IsBucket))
            combat.EnqueueContinuation(c =>
            {
                if (c.GetBroomLine(bearer) is { } l)
                    BroomEngine.SweepAll(c, rules, bearer, l, onlyRestless: true, null, _ => { });
            });
    }
}

// SWEEPINGS: when a wearer's HP is at or below its pile, it is swept out — a lethal hit, not an attack, past Block. Read
// whenever its HP falls and whenever its pile grows, by the engine, since a status never hears its own application.
internal static class BroomSweepings
{
    internal static void Check(CombatState combat, CombatDefinitionRegistry registry, CombatantId id)
    {
        if (registry.Brooms is not { Sweepings: { } sweepings } || !combat.TryGetCombatant(id, out var wearer)
            || !wearer!.IsAlive || wearer.Health.Current <= 0)
            return;
        var pile = wearer.Statuses.Where(s => s.DefinitionId == sweepings).Sum(s => s.Stacks);
        if (pile <= 0 || wearer.Health.Current > pile)
            return;
        combat.AddLogEntry(StandardCombatLogTypes.DamageDealt,
            $"'{id}' was swept out ({wearer.Health.Current} HP under {pile} Sweepings).");
        combat.EnqueueEvent(new SweptOutCombatEvent(id, pile));
        combat.EnqueueEffect(new DealDamageEffectRequest(
            id, wearer.Health.Current, Kind: DamageKind.DamageOverTime, IgnoresBlock: true));
    }
}

public sealed class BroomSweepingsOnDamageHandler : CombatEventHandler<DamageReceivedCombatEvent>
{
    // Only a hit that took HP: a body the sweep-out cannot hurt (a False Door) took none from it, and asking again
    // would sweep it out again, for ever.
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, DamageReceivedCombatEvent e)
    {
        if (e.HealthDamage > 0)
            BroomSweepings.Check(combat, registry, e.ReceiverCombatantId);
    }
}

public sealed class BroomSweepingsOnAppliedHandler : CombatEventHandler<StatusAppliedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, StatusAppliedCombatEvent e)
    {
        if (registry.Brooms?.Sweepings == e.StatusDefinitionId)
            BroomSweepings.Check(combat, registry, e.TargetCombatantId);
    }
}

public sealed class BroomSweepingsOnMergedHandler : CombatEventHandler<StatusMergedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, StatusMergedCombatEvent e)
    {
        if (registry.Brooms?.Sweepings == e.StatusDefinitionId)
            BroomSweepings.Check(combat, registry, e.TargetCombatantId);
    }
}

public sealed class BroomSweepingsOnStacksHandler : CombatEventHandler<StatusStacksChangedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, StatusStacksChangedCombatEvent e)
    {
        if (registry.Brooms?.Sweepings == e.StatusDefinitionId && e.NewStacks > e.OldStacks)
            BroomSweepings.Check(combat, registry, e.TargetCombatantId);
    }
}

namespace RogueDeck.Core.Combat;

// The brooms' standing rules (bnb-content zauberlehrling_master.md §2.1): the line is made with the Old Broom when its
// bearer's first turn starts; every broom that is not a bucket sweeps at the end of the bearer's turn and Restless
// ones again at its start; Block the bearer gains stands in buckets, which a hit drains front to back and breaks
// where it overflows them, and which tip out when the Block clears; the Puddles rise to an Overflow. Rites and relics
// bend these rules through BroomRules.Bends. Registered by the standard package and silent in every game without
// BroomRules.
internal static class BroomEngine
{
    internal static BroomRules? RulesFor(CombatDefinitionRegistry? registry, CombatState combat, CombatantId id) =>
        registry?.Brooms is { } rules && combat.TryGetCombatant(id, out var combatant)
        && combatant!.Statuses.Any(s => s.DefinitionId == rules.Bearer)
            ? rules
            : null;

    // ── rule bends ──────────────────────────────────────────────────────────────────────────────────────

    // How far the bearer's rites and relics bend one rule: every bend of that kind counts the stacks of its status on
    // the bearer (at least 1 for a status without stacks), times its PerStack.
    internal static int Bend(CombatState combat, BroomRules rules, CombatantId bearerId, BroomBendKind kind)
    {
        if (rules.Bends.Count == 0 || !combat.TryGetCombatant(bearerId, out var bearer))
            return 0;
        var sum = 0;
        foreach (var bend in rules.Bends)
        {
            if (bend.Kind != kind)
                continue;
            foreach (var status in bearer!.Statuses)
                if (status.DefinitionId == bend.Status)
                    sum += Math.Max(1, status.Stacks) * bend.PerStack;
        }
        return sum;
    }

    internal static bool Has(CombatState combat, BroomRules rules, CombatantId bearerId, BroomBendKind kind) =>
        Bend(combat, rules, bearerId, kind) > 0;

    internal static int OverflowAt(CombatState combat, BroomRules rules, CombatantId bearerId) =>
        Math.Max(1, rules.OverflowAt + Bend(combat, rules, bearerId, BroomBendKind.OverflowAt));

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

    // The fight's opening, once the first turn start has settled (a relic's rule is handed out as that turn starts,
    // after the line may already stand): the Old Broom's bends, more brooms, Puddles already standing.
    internal static void Open(CombatState combat, BroomRules rules, CombatantId id, BroomLineState line)
    {
        if (line.Opened)
            return;
        line.Opened = true;
        if (line.Figures.FirstOrDefault(f => f.IsOld) is { } old)
        {
            old.Momentum += Math.Max(0, Bend(combat, rules, id, BroomBendKind.OldBroomMomentum));
            old.Restless |= Has(combat, rules, id, BroomBendKind.OldBroomRestless);
        }
        var more = Bend(combat, rules, id, BroomBendKind.StartBrooms);
        for (var i = 0; i < more && line.Count < rules.MaxBrooms; i++)
            line.Add(rules.NewBroomMomentum + Bend(combat, rules, id, BroomBendKind.AnimateMomentum));
        line.Puddles += Math.Max(0, Bend(combat, rules, id, BroomBendKind.StartPuddles));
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

    // Block the bearer has just gained (already in its pool) goes into the front bucket — or into every bucket, under
    // a bend. With no bucket yet, the front broom turns into one first, and the water its Momentum brings is Block too.
    internal static void PourBlock(CombatState combat, CombatDefinitionRegistry registry, CombatantId bearerId, int amount)
    {
        if (amount <= 0 || RulesFor(registry, combat, bearerId) is not { } rules
            || LineOf(combat, registry, bearerId) is not { } line)
            return;
        var bucket = line.FrontBucket;
        if (bucket is null)
        {
            if (line.FrontBroom is not { } broom)
                return;
            var water = broom.Momentum + Bend(combat, rules, bearerId, BroomBendKind.BucketWater);
            broom.IsBucket = true;
            broom.Water = water;
            AddBlock(combat.GetCombatant(bearerId), water);
            bucket = broom;
            combat.AddLogEntry(StandardCombatLogTypes.BlockGained,
                $"Broom {broom.Id} of '{bearerId}' stood still as a bucket and brought {water} water.");
        }
        bucket.Water += amount;
        if (Has(combat, rules, bearerId, BroomBendKind.BlockIntoEveryBucket))
            foreach (var other in line.Figures.Where(f => f.IsBucket && f != bucket))
            {
                other.Water += amount;
                AddBlock(combat.GetCombatant(bearerId), amount);
            }
    }

    // Every new bucket the moves make: the broom stands still and brings its Momentum (and Extra) as water. A broom
    // that is a bucket already only takes the Extra.
    internal static void MakeBucket(CombatState combat, BroomRules rules, CombatantId bearerId, BroomFigure broom, int extra)
    {
        if (broom.IsBucket)
        {
            broom.Water += Math.Max(0, extra);
            AddBlock(combat.GetCombatant(bearerId), Math.Max(0, extra));
            return;
        }
        broom.IsBucket = true;
        broom.Water = Math.Max(0, broom.Momentum + extra + Bend(combat, rules, bearerId, BroomBendKind.BucketWater));
        AddBlock(combat.GetCombatant(bearerId), broom.Water);
    }

    // A hit the bearer's Block met: it drains the buckets front to back, and a bucket it hits for more than it holds
    // breaks (its broom is lost; the Old Broom stands up again next turn). Under a bend an overflowed bucket empties
    // instead (and may add Puddles), or a breaking bucket stops the rest of the hit: then the water the pool took from
    // the buckets behind it is given back, and the answer is true — the hit reaches no further.
    internal static bool TakeHit(CombatState combat, CombatDefinitionRegistry registry, CombatantId bearerId, int hit)
    {
        if (hit <= 0 || combat.GetBroomLine(bearerId) is not { } line || RulesFor(registry, combat, bearerId) is not { } rules)
            return false;
        var puddlesOnEmpty = Bend(combat, rules, bearerId, BroomBendKind.EmptyAddsPuddles);
        var empties = puddlesOnEmpty > 0 || Has(combat, rules, bearerId, BroomBendKind.BucketsEmpty);
        var stops = Has(combat, rules, bearerId, BroomBendKind.BreakStopsHit);
        var buckets = line.Figures.Where(f => f.IsBucket).ToList();
        var remaining = hit;
        var puddles = 0;
        var stopped = false;
        for (var i = 0; i < buckets.Count && remaining > 0; i++)
        {
            var bucket = buckets[i];
            if (remaining <= bucket.Water)
            {
                bucket.Water -= remaining;
                remaining = 0;
                break;
            }
            if (empties)
            {
                // An empty bucket that would break is passed over; one with water empties and stays.
                if (bucket.Water > 0)
                    puddles += puddlesOnEmpty;
                remaining -= bucket.Water;
                bucket.Water = 0;
                continue;
            }
            remaining -= bucket.Water;
            bucket.Water = 0;
            Break(combat, bearerId, line, bucket);
            if (stops)
            {
                // The pool already took the rest of the hit out of the buckets behind this one: give it back.
                var behind = buckets.Skip(i + 1).Sum(b => b.Water);
                AddBlock(combat.GetCombatant(bearerId), Math.Min(remaining, behind));
                stopped = true;
                break;
            }
        }
        if (puddles > 0)
            AddPuddles(combat, rules, bearerId, line, puddles);
        return stopped;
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
        combat.EnqueueEvent(new BroomMomentCombatEvent(
            bearerId, BroomMoment.BucketBroken, bucket.IsOld ? 1 : 0, FigureId: bucket.Id));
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

    // Buckets tipped out on purpose: their water leaves the Block and is remembered for the card text after it.
    internal static void TipOut(CombatState combat, CombatantId bearerId, BroomLineState line, IReadOnlyList<BroomFigure> buckets)
    {
        var water = buckets.Sum(b => b.Water);
        line.WaterTipped = water;
        TakeBlock(combat.GetCombatant(bearerId), water);
        foreach (var bucket in buckets)
        {
            bucket.IsBucket = false;
            bucket.Water = 0;
        }
    }

    // ── Brooms ──────────────────────────────────────────────────────────────────────────────────────────

    // A new broom at the back with the new-broom Momentum + extra (+ the bearer's bends); with no room, the back broom
    // gains that Momentum instead.
    internal static void Animate(CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line, int extra)
    {
        var momentum = Math.Max(0, rules.NewBroomMomentum + extra + Bend(combat, rules, bearerId, BroomBendKind.AnimateMomentum));
        if (line.Count >= rules.MaxBrooms)
        {
            if (line.Figures.Count > 0)
                line.Figures[^1].Momentum += momentum;
            return;
        }
        var broom = line.Add(momentum);
        combat.EnqueueEvent(new BroomMomentCombatEvent(bearerId, BroomMoment.Animated, momentum, FigureId: broom.Id));
    }

    // The front broom split in two: the new half stands right behind it, with its statuses. Halves (keepFull false):
    // the front keeps the larger half; both halves gain the bearer's split bend. With no room, nothing happens.
    internal static void Split(CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line, bool keepFull)
    {
        if (line.Front is not { } front || line.Count >= rules.MaxBrooms)
            return;
        var momentum = front.Momentum;
        var bonus = Bend(combat, rules, bearerId, BroomBendKind.SplitMomentum);
        front.Momentum = (keepFull ? momentum : momentum - momentum / 2) + bonus;
        var twin = line.Add((keepFull ? momentum : momentum / 2) + bonus, at: 1);
        twin.Restless = front.Restless;
        twin.Soaked = front.Soaked;
        combat.AddLogEntry(StandardCombatLogTypes.BlockGained,
            $"Broom {front.Id} of '{bearerId}' was split: {front.Momentum} and {twin.Momentum}.");
    }

    // The living combatants opposing the bearer, front first. A body already at 0 HP is no longer one: its downing is
    // still queued, and a strike heard in between (a broom animated by the sweep-out that killed it) would hit it for
    // nothing instead of the next enemy.
    internal static IEnumerable<CombatantState> Opponents(CombatState combat, CombatantId bearerId)
    {
        var team = combat.GetCombatant(bearerId).TeamId;
        return combat.Combatants.Where(c => c.IsAlive && c.Health.Current > 0 && c.TeamId != team);
    }

    // ── Puddles and the Overflow ────────────────────────────────────────────────────────────────────────

    // Puddles in (positive) or out (negative). Reaching the Overflow brings it at once.
    internal static void AddPuddles(CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line, int amount)
    {
        if (amount < 0)
        {
            var removed = Math.Min(line.Puddles, -amount);
            line.Puddles -= removed;
            line.PuddlesRemoved = removed;
            if (removed > 0)
                combat.EnqueueEvent(new BroomMomentCombatEvent(bearerId, BroomMoment.PuddlesRemoved, removed));
            return;
        }
        if (amount == 0)
            return;
        line.Puddles += amount;
        combat.EnqueueEvent(new BroomMomentCombatEvent(bearerId, BroomMoment.PuddlesAdded, amount));
        if (line.Puddles >= OverflowAt(combat, rules, bearerId))
            Overflow(combat, rules, bearerId, line);
    }

    internal static void RemoveAllPuddles(CombatState combat, CombatantId bearerId, BroomLineState line)
    {
        line.PuddlesRemoved = line.Puddles;
        line.Puddles = 0;
        if (line.PuddlesRemoved > 0)
            combat.EnqueueEvent(new BroomMomentCombatEvent(bearerId, BroomMoment.PuddlesRemoved, line.PuddlesRemoved));
    }

    // The Overflow: its damage to every enemy (multiplied by the bearer's bends, double on the Doused, who are dry
    // again after) and to the bearer, past Block and not an attack; then the Puddles are back at 0.
    internal static void Overflow(CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line)
    {
        line.Puddles = 0;
        line.Overflows++;
        var damage = Math.Max(0, rules.OverflowDamage + Bend(combat, rules, bearerId, BroomBendKind.OverflowDamage));
        var factor = 1 + Bend(combat, rules, bearerId, BroomBendKind.OverflowEnemyFactor);
        combat.AddLogEntry(StandardCombatLogTypes.DamageDealt,
            $"The Overflow of '{bearerId}' came: {damage} damage to everyone.");
        foreach (var enemy in Opponents(combat, bearerId).ToList())
        {
            var doused = rules.Doused is { } d && enemy.Statuses.Any(s => s.DefinitionId == d);
            combat.EnqueueEffect(new DealDamageEffectRequest(
                enemy.Id, damage * factor * (doused ? 2 : 1), bearerId,
                Kind: DamageKind.DamageOverTime, IgnoresBlock: true));
            if (doused)
                combat.EnqueueEffect(new RemoveStatusEffectRequest(enemy.Id, rules.Doused!.Value));
        }
        combat.EnqueueEffect(new DealDamageEffectRequest(
            bearerId, damage, bearerId, Kind: DamageKind.DamageOverTime, IgnoresBlock: true));
        // Heard after the damage has landed (effects resolve before events): "after each Overflow, heal".
        combat.EnqueueEvent(new BroomMomentCombatEvent(bearerId, BroomMoment.Overflow, damage));
    }

    // ── Strikes and sweeps ──────────────────────────────────────────────────────────────────────────────

    // One planned strike: which broom swings, at whom (null ⇒ the front enemy), for how much more than its Momentum,
    // times Factor. All: at every enemy at once. Sweepings: applied to each enemy it strikes. Chain: a kill sends the
    // same strike on to the next enemy. Sweep: it also fetches water and speeds the broom up.
    internal readonly record struct Swing(
        int FigureId, CombatantId? Aim, int Bonus, bool Sweep,
        int Factor = 1, bool All = false, int Sweepings = 0, bool Chain = false);

    // The swings one after another, each waiting for the hit before it to land (so a kill moves the next swing on to
    // the front enemy). `after` runs once all are done.
    internal static void Swings(
        CombatState combat, BroomRules rules, CombatantId bearerId, IReadOnlyList<Swing> planned,
        CardDefinitionId? card, CombatEffectChainContext? chain, Action<CombatState> after)
    {
        var swings = planned.ToList();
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
                var opponents = Opponents(c, bearerId).ToList();
                if (opponents.Count == 0)
                    break;
                List<CombatantState> targets;
                if (swing.All || (line.Front == broom && Has(c, rules, bearerId, BroomBendKind.FrontStrikesAll)))
                    targets = opponents;
                else if (swing.Aim is { } aim && opponents.FirstOrDefault(o => o.Id == aim) is { } aimed)
                    targets = [aimed];
                else if (swing.Sweep && Has(c, rules, bearerId, BroomBendKind.SweepLowestHealth))
                    targets = [opponents.OrderBy(o => o.Health.Current).First()];
                else
                    targets = [opponents[0]];
                var amount = Math.Max(0, broom.Momentum + swing.Bonus) * Math.Max(1, swing.Factor);
                if (broom.Soaked)
                {
                    amount *= 2;
                    broom.Soaked = false;
                }
                foreach (var target in targets)
                {
                    c.EnqueueEffect(new DealDamageEffectRequest(target.Id, amount, bearerId, card));
                    if (swing.Sweepings > 0 && rules.Sweepings is { } sweepings)
                        c.EnqueueEffect(new ApplyStatusEffectRequest(
                            target.Id, sweepings, bearerId, card, Stacks: swing.Sweepings));
                    c.EnqueueEvent(new BroomMomentCombatEvent(
                        bearerId, BroomMoment.Struck, amount, target.Id, broom.Id));
                }
                var struck = targets.Count == 1 ? targets[0].Id : (CombatantId?)null;
                var swept = broom;
                c.EnqueueContinuation(cc =>
                {
                    using var inner = chain is null ? null : cc.EnterEffectChain(chain);
                    if (swing.Chain && struck is { } t && cc.TryGetCombatant(t, out var hit) && !hit!.IsAlive
                        && Opponents(cc, bearerId).Any())
                        swings.Insert(index, swing with { Aim = null });
                    if (swing.Sweep && cc.GetBroomLine(bearerId) is { } l && l.Figures.Contains(swept))
                    {
                        if (!Has(cc, rules, bearerId, BroomBendKind.NoSweepMomentum))
                            swept.Momentum += rules.SweepMomentum + Bend(cc, rules, bearerId, BroomBendKind.SweepMomentum);
                        cc.EnqueueEvent(new BroomMomentCombatEvent(bearerId, BroomMoment.Swept, FigureId: swept.Id));
                        AddPuddles(cc, rules, bearerId, l, rules.SweepPuddles + Bend(cc, rules, bearerId, BroomBendKind.SweepPuddles));
                    }
                    cc.EnqueueContinuation(Next);
                });
                return;
            }
            c.EnqueueContinuation(after);
        }
    }

    // Who sweeps now: every broom that is not a bucket (buckets too, under a bend); with onlyRestless, only the
    // Restless ones (every one, under a bend). Returns how many sweep.
    internal static int SweepAll(
        CombatState combat, BroomRules rules, CombatantId bearerId, BroomLineState line, bool onlyRestless,
        CombatEffectChainContext? chain, Action<CombatState> after)
    {
        var buckets = Has(combat, rules, bearerId, BroomBendKind.BucketsSweep);
        var allRestless = Has(combat, rules, bearerId, BroomBendKind.AllRestless);
        var swings = line.Figures
            .Where(f => (!f.IsBucket || buckets) && (!onlyRestless || f.Restless || allRestless))
            .Select(f => new Swing(f.Id, null, 0, Sweep: true))
            .ToList();
        Swings(combat, rules, bearerId, swings, null, chain, after);
        return swings.Count;
    }
}

// The end of a bearer's turn: every broom sweeps; then buckets that grow under a bend grow, and a turn in which no
// broom swept drains Puddles under a bend.
public sealed class BroomTurnEndedHandler : CombatEventHandler<TurnEndedCombatEvent>
{
    protected override void Handle(CombatState combat, CombatDefinitionRegistry registry, TurnEndedCombatEvent e)
    {
        if (BroomEngine.RulesFor(registry, combat, e.CombatantId) is not { } rules
            || BroomEngine.LineOf(combat, registry, e.CombatantId) is not { } line)
            return;
        var bearer = e.CombatantId;
        var swept = 0;
        swept = BroomEngine.SweepAll(combat, rules, bearer, line, onlyRestless: false, null, c =>
        {
            if (c.GetBroomLine(bearer) is not { } l || BroomEngine.RulesFor(registry, c, bearer) is null)
                return;
            var oil = BroomEngine.Bend(c, rules, bearer, BroomBendKind.BucketMomentum);
            if (oil > 0)
                foreach (var bucket in l.Figures.Where(f => f.IsBucket))
                    bucket.Momentum += oil;
            var drain = BroomEngine.Bend(c, rules, bearer, BroomBendKind.DryTurnDrain);
            if (swept == 0 && drain > 0)
                BroomEngine.AddPuddles(c, rules, bearer, l, -drain);
        });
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
        // The Old Broom is never lost, but it never makes a sixth either: in a full line (its bucket broke during his
        // own turn and he animated to 5 after) it waits for the first turn start with room.
        if (line.OldBroomDown && line.Count < rules.MaxBrooms)
        {
            line.OldBroomDown = false;
            line.Add(rules.OldBroomReturnMomentum, isOld: true, at: 0);
        }
        var bearer = e.CombatantId;
        // Once the turn start has settled: the fight's opening (first turn), then the Restless brooms sweep.
        combat.EnqueueContinuation(c =>
        {
            if (c.GetBroomLine(bearer) is not { } l || BroomEngine.RulesFor(registry, c, bearer) is null)
                return;
            BroomEngine.Open(c, rules, bearer, l);
            var allRestless = BroomEngine.Has(c, rules, bearer, BroomBendKind.AllRestless);
            var buckets = BroomEngine.Has(c, rules, bearer, BroomBendKind.BucketsSweep);
            if (l.Figures.Any(f => (f.Restless || allRestless) && (!f.IsBucket || buckets)))
                BroomEngine.SweepAll(c, rules, bearer, l, onlyRestless: true, null, _ => { });
        });
    }
}

// SWEEPINGS: when a wearer's HP is at or below its pile (times the opposing bearers' bend), it is swept out — a lethal
// hit, not an attack, past Block. Read whenever its HP falls and whenever its pile grows, by the engine, since a status
// never hears its own application.
internal static class BroomSweepings
{
    internal static void Check(CombatState combat, CombatDefinitionRegistry registry, CombatantId id, int factor = 1)
    {
        if (registry.Brooms is not { Sweepings: { } sweepings } rules || !combat.TryGetCombatant(id, out var wearer)
            || !wearer!.IsAlive || wearer.Health.Current <= 0)
            return;
        var pile = wearer.Statuses.Where(s => s.DefinitionId == sweepings).Sum(s => s.Stacks);
        if (pile <= 0)
            return;
        var bearers = BroomEngine.Opponents(combat, id)
            .Where(o => BroomEngine.RulesFor(registry, combat, o.Id) is not null)
            .ToList();
        var bend = bearers.Count == 0 ? 0 : bearers.Max(b => BroomEngine.Bend(combat, rules, b.Id, BroomBendKind.SweepOutFactor));
        if (wearer.Health.Current > (long)pile * Math.Max(factor, 1 + bend))
            return;
        combat.AddLogEntry(StandardCombatLogTypes.DamageDealt,
            $"'{id}' was swept out ({wearer.Health.Current} HP under {pile} Sweepings).");
        foreach (var bearer in bearers)
            combat.EnqueueEvent(new BroomMomentCombatEvent(bearer.Id, BroomMoment.SweptOut, pile, id));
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

// What the screen reads of a line under its bearer's bends: the Overflow's threshold and damage as they stand, and
// whether a broom sweeps at turn start (its own Restless, or every broom's under a bend).
public static class BroomView
{
    public static int OverflowAt(CombatState combat, CombatDefinitionRegistry? registry, CombatantId bearer) =>
        BroomEngine.RulesFor(registry ?? combat.DefinitionRegistry, combat, bearer) is { } rules
            ? BroomEngine.OverflowAt(combat, rules, bearer)
            : 0;

    public static int OverflowDamage(CombatState combat, CombatDefinitionRegistry? registry, CombatantId bearer) =>
        BroomEngine.RulesFor(registry ?? combat.DefinitionRegistry, combat, bearer) is { } rules
            ? Math.Max(0, rules.OverflowDamage + BroomEngine.Bend(combat, rules, bearer, BroomBendKind.OverflowDamage))
            : 0;

    public static bool IsRestless(CombatState combat, CombatDefinitionRegistry? registry, CombatantId bearer, BroomFigure figure) =>
        figure.Restless
        || (BroomEngine.RulesFor(registry ?? combat.DefinitionRegistry, combat, bearer) is { } rules
            && BroomEngine.Has(combat, rules, bearer, BroomBendKind.AllRestless));
}

namespace RogueDeck.Core.Combat;

file static class DamageEffectsInternals
{
    // Ordered stage sequence — the handler iterates these in order so source-side
    // rules (Strength, Weak) always apply before target-side rules (Vulnerable).
    internal static readonly DamageModifierStage[] Stages =
    [
        DamageModifierStage.Source,
        DamageModifierStage.Target,
        DamageModifierStage.Global
    ];
}

public sealed record DealDamageEffectRequest(
    CombatantId TargetCombatantId,
    int Amount,
    CombatantId? SourceCombatantId = null,
    CardDefinitionId? SourceCardId = null,
    DamageKind Kind = DamageKind.Direct,
    // When true the damage ignores (does not touch) the target's Block pool — "true"/piercing damage.
    // The full damage-amount modifier pipeline (Strength/Vulnerable/etc.) and the DamageDealt/Received
    // events + zero-HP downing still apply exactly as for ordinary damage.
    bool IgnoresBlock = false,
    DamageOutcomeSlot? OutcomeSlot = null,
    // How many times this hit has already been redirected by a pre-down interceptor. The handler stops
    // consulting interceptors once it reaches MaxRedirectionDepth, preventing infinite redirect loops.
    int RedirectionDepth = 0,
    // True when this hit is one share of a redistributed (split) hit. A share carries its final amount,
    // so it skips the amount-modifier pipeline and is not split again — which stops symmetric links
    // (e.g. Symbiosis) from cascading. Block, HP and damage events still apply per share.
    bool IsRedistributedShare = false,
    // Optional damage element (fire/ice/…). Null = untyped, unchanged. When set, a target status whose
    // PassiveModifierSpec restricts to this element scales the hit (resistance/weakness).
    ElementId? Element = null,
    // ⚠ DIAGNOSTIC ONLY, AND DELIBERATELY SO. Which status asked for this hit — a poison ticking, a curse
    // biting. No rule reads it and no rule may: it exists so the damage trace can NAME the thing that took
    // the health, because "damage over time from nobody" was the largest single entry on the first receipt
    // this project ever printed (P2) and an entry nobody can name is not an answer.
    StatusDefinitionId? SourceStatusId = null,
    // A FLAT hit (playtest 4, 2026-12-14: "relics deal flat damage, without the hero's modifiers"): the attacker's own
    // modifiers — the Source stage: Strength, Weak, every passive on the one dealing it — are skipped; the target's
    // (Vulnerable/Liable, resistances) and the global ones still apply. The source stays the source, so the hit is
    // still credited, logged and heard as the attacker's.
    bool Flat = false
) : IEffectRequest;

public sealed class DealDamageEffectHandler : EffectRequestHandler<DealDamageEffectRequest>
{
    protected override void Resolve(
        CombatState combat,
        CombatDefinitionRegistry registry,
        DealDamageEffectRequest dealDamage)
    {
        if (dealDamage.Amount < 0)
            throw new ArgumentOutOfRangeException(nameof(dealDamage.Amount), "Damage amount cannot be negative.");

        var tracing = combat.TraceListener is not null;
        var target = combat.GetCombatant(dealDamage.TargetCombatantId);

        // A redistributed share already carries its final amount (the split was computed from the
        // original's post-modifier amount), so it skips the amount-modifier pipeline.
        List<DamageModifierStepTrace>? modifierSteps = null;
        var modifiedAmount = dealDamage.IsRedistributedShare
            ? dealDamage.Amount
            : ApplyDamageAmountModifiers(combat, registry, dealDamage, target, out modifierSteps, collectSteps: tracing);

        // Damage-split pipeline: a passive on the target (e.g. Symbiosis) may redistribute this hit
        // across several combatants. Only the original hit is split; the resulting shares are dealt as
        // their own redistributed hits (block/HP/events per recipient) and are not split again.
        if (!dealDamage.IsRedistributedShare &&
            TrySplitDamage(combat, registry, dealDamage, target, modifiedAmount))
            return;

        var remainingDamage = modifiedAmount;
        var blockedDamage = 0;
        // Trace reports the first (highest-priority) pool that absorbs; BlockedAmount is the total across
        // every pool. For the common single-Block case these coincide, so the trace is unchanged.
        DefensivePoolId? blockPoolId = null;
        var blockBefore = 0;
        var blockAfter = 0;

        // Drain the target's registered defensive pools in absorb order (Block first by default) until the
        // hit is spent. "True" damage (IgnoresBlock) bypasses every pool.
        // A broom bearer's buckets meet the hit where the Block pool does (BroomEngine.TakeHit), even empty ones.
        var hitAtBlock = 0;
        if (!dealDamage.IgnoresBlock)
        {
            foreach (var poolDef in registry.GetDefensivePoolsInAbsorbOrder())
            {
                if (remainingDamage <= 0)
                    break;
                if (poolDef.Id == StandardCombatIds.BlockDefensivePool)
                    hitAtBlock = remainingDamage;
                if (!target.DefensivePools.TryGetValue(poolDef.Id, out var pool) || pool.Current <= 0)
                    continue;

                var absorbed = Math.Min(pool.Current, remainingDamage);
                if (blockPoolId is null)
                {
                    blockPoolId = poolDef.Id;
                    blockBefore = pool.Current;
                }
                pool.SetCurrent(pool.Current - absorbed);
                if (poolDef.Id == blockPoolId)
                    blockAfter = pool.Current;
                blockedDamage += absorbed;
                remainingDamage -= absorbed;
            }
        }

        // A bucket that breaks under an Iron-Bound rule stops the rest of the hit: none of it reaches HP.
        if (BroomEngine.TakeHit(combat, registry, target.Id, hitAtBlock) && remainingDamage > 0)
        {
            blockedDamage += remainingDamage;
            remainingDamage = 0;
        }

        // The HP-loss stage: what got past every defence meets the target's ceilings on losing health — a body
        // split into segments loses at most one a blow, "until your next turn nothing harms you" is a ceiling of 0.
        // A price the target pays itself (DamageKind.Cost) is not a blow and meets none of them. The part a
        // ceiling holds back is neither blocked nor taken; it simply does not land.
        if (remainingDamage > 0 && dealDamage.Kind != DamageKind.Cost)
        {
            var limited = DeclarativePassiveModifierEngine.Apply(
                combat, registry, target, PassiveModifierPipeline.HealthLoss, damageKind: null, remainingDamage);
            if (limited < remainingDamage)
            {
                combat.AddLogEntry(
                    StandardCombatLogTypes.HealthLossLimited,
                    $"HP loss of '{dealDamage.TargetCombatantId}' limited: {remainingDamage} -> {limited}.");
                remainingDamage = limited;
            }
        }

        var healthBeforeDamage = target.Health.Current;
        var maxBeforeDamage = target.Health.Max;
        var newHealth = Math.Max(0, healthBeforeDamage - remainingDamage);

        // Pre-down interception: if this hit would drop a living combatant to 0 HP, give registered
        // interceptors a chance to prevent the down or redirect the lethal hit. Guarded against loops
        // by RedirectionDepth. Keeping the target's HP above 0 here suppresses the down (the
        // zero-HP down handler only fires when HealthDamage > 0 and HP has reached 0).
        var intercepted = false;
        if (newHealth == 0 && healthBeforeDamage > 0 &&
            dealDamage.RedirectionDepth < MaxRedirectionDepth)
        {
            var interception = CheckPreDownInterception(combat, registry, dealDamage, target, remainingDamage);
            if (interception is PreDownInterceptionResult.PreventResult prevent)
            {
                newHealth = Math.Clamp(prevent.SurvivingHealth, 1, target.Health.Max);
                intercepted = true;
                combat.AddLogEntry(
                    StandardCombatLogTypes.DamageDealt,
                    $"Down of '{dealDamage.TargetCombatantId}' prevented; survives at {newHealth} HP.");
            }
            else if (interception is PreDownInterceptionResult.RedirectResult redirect)
            {
                newHealth = healthBeforeDamage; // the original target is spared entirely
                intercepted = true;
                combat.AddLogEntry(
                    StandardCombatLogTypes.DamageDealt,
                    $"Lethal hit on '{dealDamage.TargetCombatantId}' redirected to '{redirect.RedirectTo}'.");
                combat.EnqueueEffect(new DealDamageEffectRequest(
                    redirect.RedirectTo, remainingDamage,
                    dealDamage.SourceCombatantId, dealDamage.SourceCardId, dealDamage.Kind,
                    IgnoresBlock: dealDamage.IgnoresBlock,
                    RedirectionDepth: dealDamage.RedirectionDepth + 1));
            }
        }

        var healthDamage = healthBeforeDamage - newHealth;
        var overkill = intercepted ? 0 : remainingDamage - healthDamage;

        target.Health.SetCurrent(newHealth);

        // Diagnostic derivation: how the engine turned the base amount into the final result.
        if (tracing)
            combat.Trace(new DamageResolvedTraceEvent(
                combat.CurrentRound, combat.CurrentTurn,
                dealDamage.TargetCombatantId, dealDamage.SourceCombatantId, dealDamage.SourceCardId,
                dealDamage.Kind,
                BaseAmount: dealDamage.Amount,
                ModifierSteps: modifierSteps ?? [],
                AmountAfterModifiers: modifiedAmount,
                BlockPoolId: blockPoolId,
                BlockBefore: blockBefore,
                BlockAfter: blockAfter,
                BlockedAmount: blockedDamage,
                HealthBefore: healthBeforeDamage,
                HealthAfter: newHealth,
                HealthLost: healthDamage,
                IgnoresBlock: dealDamage.IgnoresBlock,
                SourceStatusId: dealDamage.SourceStatusId));

        if (dealDamage.OutcomeSlot is { } damageSlot)
            damageSlot.Value = new DamageOutcome(
                RequestedAmount: dealDamage.Amount,
                BlockedAmount: blockedDamage,
                HealthLost: healthDamage,
                PreviousHealth: healthBeforeDamage,
                NewHealth: newHealth,
                Overkill: overkill);

        combat.AddLogEntry(
            StandardCombatLogTypes.DamageDealt,
            $"Dealt {healthDamage} damage to '{dealDamage.TargetCombatantId}' and blocked {blockedDamage} damage.");

        // An action that lands an ordinary hit on the other side is a DAMAGING action, which is what decides
        // whether Citation bites when it resolves. Block soaking the hit changes nothing; a status ticking is
        // not an action at all, and raises this outside any open scope.
        if (dealDamage.Kind == DamageKind.Direct &&
            dealDamage.SourceCombatantId is { } strikerId &&
            combat.TryGetCombatant(strikerId, out var striker) && striker is not null &&
            combat.TryGetCombatant(dealDamage.TargetCombatantId, out var struck) && struck is not null &&
            striker.TeamId != struck.TeamId)
            combat.NoteActionDealtDamage();

        combat.EnqueueEvent(
            new DamageDealtCombatEvent(
                TargetCombatantId: dealDamage.TargetCombatantId,
                HealthDamage: healthDamage,
                BlockedDamage: blockedDamage,
                RequestedAmount: dealDamage.Amount,
                Kind: dealDamage.Kind,
                SourceCombatantId: dealDamage.SourceCombatantId,
                SourceCardId: dealDamage.SourceCardId));

        combat.EnqueueEvent(
            new DamageReceivedCombatEvent(
                ReceiverCombatantId: dealDamage.TargetCombatantId,
                HealthDamage: healthDamage,
                BlockedDamage: blockedDamage,
                RequestedAmount: dealDamage.Amount,
                Kind: dealDamage.Kind,
                SourceCombatantId: dealDamage.SourceCombatantId,
                SourceCardId: dealDamage.SourceCardId));

        HealthSegments.NoteChange(combat, registry, target, healthBeforeDamage, maxBeforeDamage);
    }

    // Upper bound on chained redirects so two combatants redirecting onto each other cannot loop.
    private const int MaxRedirectionDepth = 4;

    private static bool TrySplitDamage(
        CombatState combat,
        CombatDefinitionRegistry registry,
        DealDamageEffectRequest dealDamage,
        CombatantState target,
        int amount)
    {
        var context = new DamageSplitContext(
            Combat: combat,
            Registry: registry,
            Target: target,
            Amount: amount,
            SourceCombatantId: dealDamage.SourceCombatantId);

        foreach (var splitter in registry.GetDamageSplitters())
        {
            if (splitter.Split(context) is not DamageSplitResult.SplitResult split)
                continue;

            foreach (var share in split.Shares)
            {
                if (share.Amount <= 0)
                    continue;

                combat.EnqueueEffect(new DealDamageEffectRequest(
                    share.CombatantId, share.Amount,
                    dealDamage.SourceCombatantId, dealDamage.SourceCardId, dealDamage.Kind,
                    IgnoresBlock: dealDamage.IgnoresBlock,
                    IsRedistributedShare: true));
            }

            combat.AddLogEntry(
                StandardCombatLogTypes.DamageDealt,
                $"Hit on '{dealDamage.TargetCombatantId}' split across {split.Shares.Count} combatants.");
            return true;
        }

        return false;
    }

    private static PreDownInterceptionResult CheckPreDownInterception(
        CombatState combat,
        CombatDefinitionRegistry registry,
        DealDamageEffectRequest dealDamage,
        CombatantState target,
        int lethalAmount)
    {
        var context = new PreDownInterceptionContext(
            Combat: combat,
            Registry: registry,
            Target: target,
            LethalAmount: lethalAmount,
            SourceCombatantId: dealDamage.SourceCombatantId);

        foreach (var interceptor in registry.GetPreDownInterceptors())
        {
            var result = interceptor.Intercept(context);
            if (result is not PreDownInterceptionResult.AllowResult)
                return result;
        }

        return PreDownInterceptionResult.Allow;
    }

    private static int ApplyDamageAmountModifiers(
        CombatState combat,
        CombatDefinitionRegistry registry,
        DealDamageEffectRequest dealDamage,
        CombatantState target,
        out List<DamageModifierStepTrace>? steps,
        bool collectSteps)
    {
        steps = collectSteps ? [] : null;
        CombatantState? source = null;

        if (dealDamage.SourceCombatantId is not null &&
            combat.TryGetCombatant(dealDamage.SourceCombatantId.Value, out var foundSource))
        {
            source = foundSource;
        }

        var context = new DamageAmountModificationContext(
            Combat: combat,
            Registry: registry,
            TargetCombatant: target,
            SourceCombatant: source,
            SourceCardId: dealDamage.SourceCardId,
            Kind: dealDamage.Kind,
            RequestedAmount: dealDamage.Amount,
            Element: dealDamage.Element);

        var currentAmount = dealDamage.Amount;
        var modifiers = registry.GetDamageAmountModifiers();

        // Apply in stage order: Source → Target → Global.
        // Within each stage, modifiers are already sorted by Priority then ModifierId.
        foreach (var stage in DamageEffectsInternals.Stages)
        {
            if (dealDamage.Flat && stage == DamageModifierStage.Source)
                continue;
            foreach (var modifier in modifiers)
            {
                if (modifier.Stage != stage)
                    continue;
                var before = currentAmount;
                var after = Math.Max(0, modifier.ModifyDamageAmount(context, before));
                if (collectSteps && after != before)
                    steps!.Add(new DamageModifierStepTrace(stage, modifier.ModifierId, before, after));
                currentAmount = after;
            }
        }

        return currentAmount;
    }
}

public sealed record HealEffectRequest(
    CombatantId TargetCombatantId,
    int Amount,
    CombatantId? SourceCombatantId = null,
    CardDefinitionId? SourceCardId = null,
    HealOutcomeSlot? OutcomeSlot = null
) : IEffectRequest;

public sealed class HealEffectHandler : EffectRequestHandler<HealEffectRequest>
{
    protected override void Resolve(
        CombatState combat,
        CombatDefinitionRegistry registry,
        HealEffectRequest heal)
    {
        if (heal.Amount < 0)
            throw new ArgumentOutOfRangeException(nameof(heal.Amount), "Heal amount cannot be negative.");

        var target = combat.GetCombatant(heal.TargetCombatantId);
        var healthBeforeHealing = target.Health.Current;
        var requestedHealth = (long)healthBeforeHealing + heal.Amount;
        var newHealth = (int)Math.Min(target.Health.Max, requestedHealth);
        var healedAmount = newHealth - healthBeforeHealing;

        target.Health.SetCurrent(newHealth);

        if (combat.TraceListener is not null)
            combat.Trace(new HealResolvedTraceEvent(
                combat.CurrentRound, combat.CurrentTurn,
                heal.TargetCombatantId, heal.SourceCombatantId, heal.SourceCardId,
                RequestedAmount: heal.Amount,
                HealedAmount: healedAmount,
                HealthBefore: healthBeforeHealing,
                HealthAfter: newHealth));

        if (heal.OutcomeSlot is { } healSlot)
            healSlot.Value = new HealOutcome(
                RequestedAmount: heal.Amount,
                HealedAmount: healedAmount,
                PreviousHealth: healthBeforeHealing,
                NewHealth: newHealth);

        combat.AddLogEntry(
            StandardCombatLogTypes.Healed,
            $"Healed '{heal.TargetCombatantId}' for {healedAmount} HP.");

        combat.EnqueueEvent(
            new HealedCombatEvent(
                TargetCombatantId: heal.TargetCombatantId,
                HealedAmount: healedAmount,
                RequestedAmount: heal.Amount,
                SourceCombatantId: heal.SourceCombatantId,
                SourceCardId: heal.SourceCardId));

        HealthSegments.NoteChange(combat, registry, target, healthBeforeHealing, target.Health.Max);
    }
}

// Changes a combatant's maximum HP by a signed delta (raise or lower). Lowering max HP below the
// combatant's current HP clamps current HP down (HealthState.SetMax); raising max HP never auto-heals.
// Max HP is floored at 1 (HealthState requires Max > 0). This is an observable write-primitive:
// it records a trace + log + outcome but does not raise a triggerable combat event (parity with the
// other "modify" primitives is intentionally deferred until a probe needs to react to max-HP changes).
public sealed record ModifyMaxHealthEffectRequest(
    CombatantId TargetCombatantId,
    int Delta,
    CombatantId? SourceCombatantId = null,
    CardDefinitionId? SourceCardId = null,
    ModifyMaxHealthOutcomeSlot? OutcomeSlot = null,
    // A raise that arrives full: current HP rises by what the maximum actually gained (a lowered maximum only
    // clamps, as always).
    bool RaiseCurrent = false
) : IEffectRequest;

public sealed class ModifyMaxHealthEffectHandler : EffectRequestHandler<ModifyMaxHealthEffectRequest>
{
    protected override void Resolve(
        CombatState combat,
        CombatDefinitionRegistry registry,
        ModifyMaxHealthEffectRequest request)
    {
        var target = combat.GetCombatant(request.TargetCombatantId);
        var previousMax = target.Health.Max;
        var previousCurrent = target.Health.Current;

        // long math + clamp so a huge delta can't overflow; floor at 1 (Max must stay > 0).
        var requestedMax = (long)previousMax + request.Delta;
        var newMax = (int)Math.Clamp(requestedMax, 1, int.MaxValue);

        target.Health.SetMax(newMax);

        var appliedDelta = newMax - previousMax;
        if (request.RaiseCurrent && appliedDelta > 0)
            target.Health.SetCurrent(previousCurrent + appliedDelta);
        var newCurrent = target.Health.Current;

        if (combat.TraceListener is not null)
            combat.Trace(new MaxHealthChangeResolvedTraceEvent(
                combat.CurrentRound, combat.CurrentTurn,
                request.TargetCombatantId, request.SourceCombatantId, request.SourceCardId,
                RequestedDelta: request.Delta,
                AppliedDelta: appliedDelta,
                PreviousMax: previousMax,
                NewMax: newMax,
                PreviousCurrent: previousCurrent,
                NewCurrent: newCurrent));

        if (request.OutcomeSlot is { } slot)
            slot.Value = new ModifyMaxHealthOutcome(
                RequestedDelta: request.Delta,
                AppliedDelta: appliedDelta,
                PreviousMax: previousMax,
                NewMax: newMax,
                PreviousCurrent: previousCurrent,
                NewCurrent: newCurrent);

        combat.AddLogEntry(
            StandardCombatLogTypes.MaxHealthChanged,
            $"Max HP of '{request.TargetCombatantId}' changed by {appliedDelta} ({previousMax} → {newMax}).");

        // Segments are a share of the maximum: moving it re-splits them, but nothing died or came back — no segment
        // moment is raised here. (A bat GAINED mid-fight raises the maximum with RaiseCurrent, so it arrives full and
        // the split lands where it was; a plain raise at partial health only makes every segment a little larger.)
    }
}

// Sets a combatant's current HP to an exact value, clamped to [0, Max]. This is a raw write-primitive:
// it does NOT route through the damage or heal pipelines and emits NO DamageDealt/Healed event, so
// setting HP to 0 here does NOT down the combatant (downing is driven by DamageDealtCombatEvent). To
// down/revive, compose with SetCombatantLifecycleState. Observable via trace + log + outcome only.
public sealed record SetHealthEffectRequest(
    CombatantId TargetCombatantId,
    int Value,
    CombatantId? SourceCombatantId = null,
    CardDefinitionId? SourceCardId = null,
    SetHealthOutcomeSlot? OutcomeSlot = null
) : IEffectRequest;

public sealed class SetHealthEffectHandler : EffectRequestHandler<SetHealthEffectRequest>
{
    protected override void Resolve(
        CombatState combat,
        CombatDefinitionRegistry registry,
        SetHealthEffectRequest request)
    {
        var target = combat.GetCombatant(request.TargetCombatantId);
        var previousValue = target.Health.Current;
        var newValue = Math.Clamp(request.Value, 0, target.Health.Max);

        target.Health.SetCurrent(newValue);

        var delta = newValue - previousValue;

        if (combat.TraceListener is not null)
            combat.Trace(new HealthSetResolvedTraceEvent(
                combat.CurrentRound, combat.CurrentTurn,
                request.TargetCombatantId, request.SourceCombatantId, request.SourceCardId,
                RequestedValue: request.Value,
                NewValue: newValue,
                PreviousValue: previousValue,
                Delta: delta));

        if (request.OutcomeSlot is { } slot)
            slot.Value = new SetHealthOutcome(
                RequestedValue: request.Value,
                NewValue: newValue,
                PreviousValue: previousValue,
                Delta: delta);

        combat.AddLogEntry(
            StandardCombatLogTypes.HealthSet,
            $"HP of '{request.TargetCombatantId}' set to {newValue} (was {previousValue}).");

        HealthSegments.NoteChange(combat, registry, target, previousValue, target.Health.Max);

        // ★ A body at zero is down, however it got there. Until this, only DAMAGE could say so
        // (MarkCombatantDownedOnZeroHealthHandler), so every other way of emptying a health pool left a
        // combatant standing at 0 that nothing could remove — and, if it was the last enemy, a fight that
        // could not end. Found by a walk: the Grandmother Clause pays 5 HP for each courtesy the player keeps,
        // and paying the last of them left her at 0/350 for the eighty-eight turns until the walker gave up.
        if (newValue == 0 && target.IsAlive)
            combat.EnqueueEffect(
                new SetCombatantLifecycleStateEffectRequest(
                    CombatantId: request.TargetCombatantId,
                    LifecycleState: CombatantLifecycleState.Downed));
    }
}

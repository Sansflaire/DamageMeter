using System;
using System.Collections.Generic;
using System.Linq;

namespace DamageMeter.Act;

/// <summary>
/// Port of the parts of FFXIV_ACT_Plugin 3.0.3.7 (FFXIV_ACT_Plugin.Parse) that
/// decide how ACT credits DoT and HoT damage, so "ACT-compatible" mode reproduces
/// ACT's numbers rather than approximating them. Source of each piece:
///
///   ActionEffect bookkeeping   ParseStrategyActionEffect
///   per-hit strategy chain     EffectEntryStrategy.* (ProcDamage … UnknownDamage), run in
///                              ACT's own Order + metadata order
///   buff/debuff maths          PotencyStatusApplication, CritDhStatusApplication
///   status add / remove        ParseStrategyAddStatus, ParseStrategyRemoveStatus
///   DoT/HoT estimate + ticks   DoTSimulator (CreateSimulatedDamageState, CalculateAmount,
///                              CalculateCritDh, ProcessTick, SimulateTicks)
///   housekeeping               CombatantState.Clean, EnvironmentState.Clean
///
/// ACT reads these events from network packets; here they come from the game's own
/// handlers (the same ActionEffect and ActorControl data) plus a per-frame poll of
/// every character's status list in place of ACT's status-add/remove packets.
///
/// Deliberately not ported: damage shields, Kardion / Pneuma special cases, Echo
/// (old-content buff read from chat), and ACT's "Unknown" proc re-attribution of
/// direct hits — those don't change DoT/HoT credit.
/// </summary>
public sealed class ActEngine
{
    // ── Event types ───────────────────────────────────────────────────────────
    public sealed class Entry
    {
        public byte   Kind;      // EffectKind byte
        public byte   Param0, Param1, Param2, Flags1, Flags2;
        public ushort Value;
        public byte   Index;     // slot 0-7

        public bool   IsSourceEntry => (Flags2 & 0x80) != 0;
        public uint   Amount        => (uint)(Value + ((Flags2 & 0x40) != 0 ? Flags1 * 65536 : 0));
        public bool   IsDamage      => Kind is 1 or 3 or 5 or 6;
        public bool   IsHeal        => Kind == 4;
        public bool   IsParried     => Kind == 6;
        public bool   IsCritical    => IsHeal ? (Param1 & 0x20) != 0 : (Param0 & 0x20) != 0;
        public bool   IsDh          => (Param0 & 0x40) != 0;
        public uint   ComboAmount   => Param2;
        public ActDamageType DamageType => IsHeal ? ActDamageType.Unknown : (ActDamageType)(Param1 & 0xF);
    }

    private sealed class ActionEffect
    {
        public DateTime   Timestamp;
        public uint       SourceId, TargetId, ActionId;
        public int        TargetIndex;
        public Entry[]    Effects = Array.Empty<Entry>();
        public uint       TargetCurrentHp, TargetMaxHp, SourceCurrentHp, SourceMaxHp;
        public ActAction? Definition;
    }

    private sealed class StatusEffect
    {
        public DateTime  Timestamp;
        public uint      SourceId, StatusId;
        public double    Duration;
        public ushort    Param1;
        public byte?     EffectByte0, EffectByte1, EffectByte2;
        public ActStatusDefinition? Definition;
        public ActionEffect? ActionEffect;
        public DateTime  AppliedTimestamp = DateTime.MinValue;
    }

    /// <summary>Common surface of ACT's DamageEffectEntry / HealEffectEntry /
    /// SimulatedDamageState (IEffectAppliable).</summary>
    private abstract class Appliable
    {
        public abstract bool          IsHeal     { get; }
        public abstract ActDamageType DamageType { get; }
        public string ActionName = "";
        public double CalculatedPotency;
        public double CalculatedPotencyMultiplier = 1.0;
        public double AppliedPotencyMultiplier;
        public double CritBuffAmount;
        public double DirectHitBuffs;
        public string AppliedStatusEffects = "";   // diagnostics only, as ACT keeps it
    }

    private sealed class HitEntry : Appliable
    {
        public readonly Entry E;
        public HitEntry(Entry e) { E = e; }
        public override bool          IsHeal     => E.IsHeal;
        public override ActDamageType DamageType => E.DamageType;
        public string? ProcActionName;
        public uint    ProcSourceId, ProcTargetId;
        public double  SourceCritRate, SourceDirectHitRate;
        public long    OverHeal;
    }

    private sealed class SimulatedDamageState : Appliable
    {
        public DateTime Timestamp, LastTickTimestamp = DateTime.MinValue;
        public uint     StatusId, SourceId, TargetId;
        public byte?    CritLowByte, AmountLowByte;
        public ActTimeProc.TickType TickType;
        public override bool          IsHeal     => TickType is ActTimeProc.TickType.HoT or ActTimeProc.TickType.GroundHeal;
        public override ActDamageType DamageType => ActDamageType.Unknown;
        public double   CalculatedCritRate, CalculatedDirectHitRate;
        public uint     SimulatedAmount;
        public byte     MaxTicks, UsedTicks;
    }

    private sealed class Tracking
    {
        public double CriticalDamageRate; public int CriticalDamageRateSwings;
        public double DirectHitRate;      public int DirectHitRateSwings;
        public int    DamagePotencyHistoryIndex; public readonly double?[] DamagePotencyHistory = new double?[1000];
        public int    HealPotencyHistoryIndex;   public readonly double?[] HealPotencyHistory   = new double?[1000];
        public double? DamagePotency => Median(DamagePotencyHistory);
        public double? HealPotency   => Median(HealPotencyHistory);

        /// ACT's TrackingState.Clear: crit/DH rates only — the potency histories survive.
        public void Clear()
        {
            CriticalDamageRate = 0.0; CriticalDamageRateSwings = 0;
            DirectHitRate      = 0.0; DirectHitRateSwings      = 0;
        }

        private static double? Median(double?[] history)
        {
            var list = history.Where(x => x is > 0).Select(x => x!.Value).OrderBy(x => x).ToList();
            if (list.Count == 0) return null;
            int mid = list.Count / 2;
            return list.Count % 2 != 0 ? list[mid] : (list[mid] + list[mid - 1]) / 2.0;
        }
    }

    private sealed class CombatantState
    {
        public uint     Id;
        public byte     Level;
        public uint     JobId;
        public DateTime LastSeen;
        public bool     Known, Present;
        public readonly List<ActionEffect>         ActionEffects   = new();
        public readonly List<StatusEffect>         StatusEffects   = new();
        public readonly List<SimulatedDamageState> SimulatedDamage = new();
        public readonly Tracking                   Tracking        = new();
        // Poll bookkeeping: what the status list looked like last frame.
        public readonly Dictionary<(uint Source, uint Status), (float Remaining, ushort Param, DateTime At)> Seen = new();
        // Status-apply entries (EffectKind 14/15) seen in an action on this
        // character: the server's own "applied/refreshed" signal, consumed by the next poll.
        public readonly Dictionary<(uint Source, uint Status), DateTime> PendingApply = new();
        public readonly Dictionary<(uint Source, uint Status), DateTime> LastRefresh  = new();
    }

    /// <summary>One credited DoT/HoT tick in ACT's terms.</summary>
    public readonly record struct TickCredit(
        uint SourceId, uint TargetId, uint StatusId, string Name, long Amount, long Overheal,
        bool Heal, bool Crit, bool DirectHit);

    // ── Constants (FFXIV_ACT_Plugin.Resource.StatusId / ActionId, 3.0.3.7) ────
    private static class StatusId
    {
        public const uint Medicated = 49, Echo = 42, Weakness = 43, BrinkOfDeath = 44, Kassatsu = 497,
            Wildfire = 861, OffGuard = 1717, ChainStrategem = 1221, Reassemble = 851, LifeSurge = 116,
            Higanbana = 1228, Kaiten = 1229, Boost = 1716, LogosBoost = 1656, Tingling = 2492, Harmonized = 2118,
            WheelOfFortune = 956, Kardia = 2604, Kardion = 2605, DeathsDesign = 2586, Rekindle = 2704,
            UndyingFlame = 2705, CrestOfTimeBorrowed = 2597, CrestOfTimeReturned = 2598, BladeOfValor = 2721,
            Improvisation = 2695, ImprovisationSelf = 1827, SacredSoilGround = 299, SacredSoilSelf = 1944,
            SacredSoilSelfNoRegen = 298, CollectiveUnconsciousSelf = 848, TrickAttack = 3254,
            StandardFinishPartner = 2105, StandardFinish = 1821, Bio = 179, Miasma = 180, Bio2 = 189,
            Bio3 = 1214, Miasma3 = 1215;
    }

    private static class ActionId
    {
        public const uint Attack = 7, Shot = 8, Fester = 181, Bootshine = 53, ShadowOfTheDestroyer = 25767,
            InnerChaos = 16465, ChaoticCyclone = 16463, PrimalRend = 25673, Assassinate = 2246, Broil = 3584,
            RuinScholar = 17870, Outburst = 16511, TrueThrust = 75, VorpalThrust = 78, Disembowel = 87,
            KaeshiHiganbana = 16484, CollectiveUnconcious = 3613, Clemency = 3541, Rekindle = 25830,
            ArcaneCrest = 24404, KaeshiSetsugekka = 16486, OgiNamikiri = 25781, KaeshiNamikiri = 25782,
            FullMetalfield = 36982;
    }

    private const uint JobScholar = 28, JobDragoon = 22;

    private const int StatusTimeoutMs = 5000, ActionTimeoutMs = 35000, CleanIntervalMs = 5000, RemoveCombatantMs = 60000;

    // ── State ─────────────────────────────────────────────────────────────────
    private readonly ActDefinitions _defs;
    private readonly Func<uint, ActActionCategory> _actionCategory;
    private readonly Func<uint, string> _statusName;
    private readonly Random _random = new();
    private readonly Dictionary<uint, CombatantState> _combatants = new();
    private readonly uint[] _receivedProcs, _damageDealtHealProcs, _damageReceivedHealProcs, _healCastHealProcs;
    private DateTime _lastClean = DateTime.MinValue;

    public uint ZoneId { get; set; }

    /// <summary>Everything that went into one DoT/HoT estimate — raised each time
    /// one is created, for comparing live runs with a replay of ACT's log.</summary>
    public readonly record struct SimulationTrace(
        DateTime At, uint SourceId, uint TargetId, uint StatusId, uint ActionId,
        double Potency, double BuffMultiplier, double DamagePerPotency, byte? LowByte,
        uint Estimate, double CritRate, double DhRate, string Buffs);

    public event Action<SimulationTrace>? SimulationCreated;

    public ActEngine(ActDefinitions defs, Func<uint, ActActionCategory> actionCategory, Func<uint, string> statusName)
    {
        _defs           = defs;
        _actionCategory = actionCategory;
        _statusName     = statusName;
        _receivedProcs           = defs.StatusIdsByReactiveProc(ActReactiveProc.ReactiveProcType.DamageOnDamageReceived);
        _damageDealtHealProcs    = defs.StatusIdsByReactiveProc(ActReactiveProc.ReactiveProcType.HealOnDamageDealt);
        _damageReceivedHealProcs = defs.StatusIdsByReactiveProc(ActReactiveProc.ReactiveProcType.HealOnDamageReceived);
        _healCastHealProcs       = defs.StatusIdsByReactiveProc(ActReactiveProc.ReactiveProcType.HealOnHealCast);
    }

    public void Reset() => _combatants.Clear();

    /// <summary>ACT's ParseStrategyZoneId: entering a different zone wipes every
    /// combatant (EnvironmentState.Reset(erase: true)) — all tracking history
    /// starts again from the zone-in.</summary>
    public void ZoneChanged(uint zoneId)
    {
        if (zoneId == ZoneId) return;
        _combatants.Clear();
        ZoneId = zoneId;
    }

    // ── Combatant registry ────────────────────────────────────────────────────
    /// <summary>Called for every character the poll sees, every frame.</summary>
    public void Observe(uint id, byte level, uint jobId, DateTime now)
    {
        var c = Get(id);
        // ParseStrategyAddCombatant: a known combatant whose job or level changed is reset.
        if (c.Known && (c.Level != level || c.JobId != jobId)) ResetCombatant(c);
        c.Level = level; c.JobId = jobId; c.LastSeen = now; c.Known = true;
        _seenThisPoll?.Add(id);
    }

    /// <summary>ACT line 04 (RemoveCombatant). The live plugin detects despawns in
    /// <see cref="EndPoll"/>; a log replay calls this directly.</summary>
    public void Despawned(uint id)
    {
        if (Find(id) is { } c) ResetCombatant(c);
    }

    /// <summary>ACT's CombatantState.Reset, which ACT runs when a combatant despawns
    /// (RemoveCombatant) or changes job/level. The state itself is never deleted.</summary>
    private static void ResetCombatant(CombatantState c)
    {
        c.ActionEffects.Clear();
        c.StatusEffects.Clear();
        c.SimulatedDamage.Clear();
        c.Tracking.Clear();
        c.Seen.Clear();
        c.PendingApply.Clear();
        c.LastRefresh.Clear();
    }

    private CombatantState Get(uint id)
    {
        if (!_combatants.TryGetValue(id, out var c))
            _combatants[id] = c = new CombatantState { Id = id, LastSeen = DateTime.UtcNow };
        return c;
    }

    private CombatantState? Find(uint id) => _combatants.TryGetValue(id, out var c) ? c : null;

    // ── ActionEffect (ParseStrategyActionEffect.Parse) ────────────────────────
    /// <summary>One ACT line-21/22 equivalent: one action on one target.</summary>
    /// <summary>One heal as ACT credits it (ParseStrategyActionEffect.ReportActionEffect):
    /// the source after proc / "Unknown" re-attribution, the target, the full amount
    /// (ACT's "Healed" includes overheal) and ACT's overheal figure.</summary>
    public readonly record struct HealCredit(uint SourceId, bool Unknown, uint TargetId, long Amount, long Overheal, bool Crit);

    public List<HealCredit> OnActionEffect(DateTime ts, uint sourceId, uint actionId, uint targetId, int targetIndex,
                               Entry[] effects, uint targetHp, uint targetMaxHp, uint sourceHp, uint sourceMaxHp)
    {
        var ae = new ActionEffect
        {
            Timestamp = ts, SourceId = sourceId, TargetId = targetId, ActionId = actionId,
            TargetIndex = targetIndex, Effects = effects, Definition = _defs.Action(actionId),
            TargetCurrentHp = targetHp, TargetMaxHp = targetMaxHp, SourceCurrentHp = sourceHp, SourceMaxHp = sourceMaxHp,
        };
        // ACT runs every strategy for one entry before the next entry; the heal
        // rules look at the other heal entries' state as it is at that moment.
        var healHits = effects.Where(e => e.IsHeal).Select(e => new HitEntry(e)).ToList();
        foreach (var e in effects)
        {
            if (e.IsDamage)    ApplyDamageStrategies(ae, new HitEntry(e));
            else if (e.IsHeal) ApplyHealStrategies(ae, healHits.First(x => ReferenceEquals(x.E, e)), healHits);
        }
        var credits = new List<HealCredit>(healHits.Count);
        foreach (var h in healHits)
            credits.Add(new HealCredit(
                h.ProcSourceId != 0 ? h.ProcSourceId : ae.SourceId,
                h.ProcActionName == "Unknown",
                h.ProcTargetId != 0 ? h.ProcTargetId : (h.E.IsSourceEntry ? ae.SourceId : ae.TargetId),
                h.E.Amount, h.OverHeal, h.E.IsCritical));
        // Remember every status this action applied, so the status poll can treat
        // the next sighting as a real (re)application — ACT gets an explicit packet.
        foreach (var e in effects)
        {
            if (e.Kind == 14) Get(targetId).PendingApply[(sourceId, e.Value)] = ts;      // on the target
            else if (e.Kind == 15) Get(sourceId).PendingApply[(sourceId, e.Value)] = ts; // on the caster
        }
        Find(sourceId)?.ActionEffects.Add(ae);
        if (targetId != sourceId) Find(targetId)?.ActionEffects.Add(ae);
        return credits;
    }

    private void ApplyDamageStrategies(ActionEffect ae, HitEntry h)
    {
        var source = Find(ae.SourceId);
        var target = Find(ae.TargetId);

        // Order 0 — ProcDamage
        if (target != null && h.E.IsSourceEntry)
            foreach (var st in target.StatusEffects.Where(x => _receivedProcs.Contains(x.StatusId)).ToList())
                if (st.Timestamp.AddSeconds(st.Duration + 1.0) > ae.Timestamp)
                { h.ProcActionName = _statusName(st.StatusId); h.ProcSourceId = st.SourceId; h.ProcTargetId = ae.SourceId; }

        // Order 1 — SmnFesterPotency (ActionName / redirects / AutoAttack don't touch the maths)
        if (ae.ActionId == ActionId.Fester && target != null)
        {
            var dots = target.StatusEffects.Where(x => x.Timestamp <= ae.Timestamp
                && (x.Duration == 0.0 || x.Timestamp.AddSeconds(x.Duration) >= ae.Timestamp)
                && x.SourceId == ae.SourceId
                && x.StatusId is StatusId.Bio or StatusId.Miasma or StatusId.Bio2 or StatusId.Miasma3 or StatusId.Bio3).ToList();
            if (dots.Any(x => x.StatusId is StatusId.Bio or StatusId.Bio2 or StatusId.Bio3)) h.CalculatedPotency += 100;
            if (dots.Any(x => x.StatusId is StatusId.Miasma or StatusId.Miasma3))            h.CalculatedPotency += 100;
        }

        // Order 2 — ApplyStatusEffectsDamage, CriticalHitDamage, SourceDirectHit
        if (string.IsNullOrWhiteSpace(h.ProcActionName) && ae.Definition != null)
        {
            h.CalculatedPotency += ae.Definition.GetDamagePotency(ae.TargetIndex, h.E.ComboAmount != 0);
            if (h.CalculatedPotency != 0.0 && source != null && target != null)
            {
                if (ae.ActionId == ActionId.Broil)
                {
                    if (source.Level >= 72) h.CalculatedPotency += 50.0;
                    else if (source.Level >= 64) h.CalculatedPotency += 20.0;
                }
                if (source.JobId == JobScholar && ae.ActionId == ActionId.RuinScholar)
                {
                    if (source.Level >= 82) h.CalculatedPotency = 220.0;
                    else if (source.Level >= 72) h.CalculatedPotency = 200.0;
                    else if (source.Level >= 64) h.CalculatedPotency = 180.0;
                    else if (source.Level >= 54) h.CalculatedPotency = 160.0;
                }
                if (ae.ActionId == ActionId.Outburst && source.Level < 76) h.CalculatedPotency = 70.0;
                if (source.JobId == JobDragoon && source.Level < 76)
                {
                    if (ae.ActionId == ActionId.TrueThrust) h.CalculatedPotency -= 80.0;
                    else if (ae.ActionId == ActionId.VorpalThrust) h.CalculatedPotency -= 35.0;
                    if (ae.ActionId == ActionId.Disembowel) h.CalculatedPotency -= 45.0;
                }
                ApplyStatusEffects(ae.Timestamp, source, target, h, ae.ActionId);
            }
        }
        if (source != null)
        {
            CalculateCrit(h, ae.Timestamp, source, target, ae.ActionId);
            var t = source.Tracking;
            if (h.CritBuffAmount == 0.0)
            {
                t.CriticalDamageRate = (t.CriticalDamageRate * t.CriticalDamageRateSwings + (h.E.IsCritical ? 1.0 : 0.0)) / (t.CriticalDamageRateSwings + 1);
                t.CriticalDamageRateSwings++;
            }
            h.SourceCritRate = t.CriticalDamageRateSwings > 10 ? t.CriticalDamageRate : 0.15;
            if (h.SourceCritRate < 0.05) h.SourceCritRate = 0.05;

            CalculateDirectHit(h, ae.Timestamp, source, ae.ActionId);
            if (h.DirectHitBuffs < 1.0)
            {
                var num = (h.E.IsDh ? 1.25 : 0.0) - h.DirectHitBuffs;
                t.DirectHitRate = (t.DirectHitRate * t.DirectHitRateSwings + num) / (t.DirectHitRateSwings + 1);
                t.DirectHitRateSwings++;
            }
            h.SourceDirectHitRate = t.DirectHitRateSwings > 10
                ? t.DirectHitRate - (h.DirectHitBuffs >= 1.0 ? 0.0 : h.DirectHitBuffs)
                : source.Level / 200.0;
            if (h.SourceDirectHitRate < 0.05) h.SourceDirectHitRate = 0.05;
        }

        // Order 3 — PotencyMultiplierDamage
        h.AppliedPotencyMultiplier = 0.0;
        if (h.CalculatedPotency != 0.0 && h.CalculatedPotencyMultiplier != 0.0)
        {
            h.AppliedPotencyMultiplier += h.E.Amount;
            if (h.E.IsParried)  h.AppliedPotencyMultiplier /= 1 + h.E.ComboAmount / 100;   // integer division, as in ACT
            if (h.E.IsDh)       h.AppliedPotencyMultiplier /= 1.25;
            if (h.E.IsCritical) h.AppliedPotencyMultiplier /= 1.35 + h.SourceCritRate;
            h.AppliedPotencyMultiplier /= h.CalculatedPotency;
            h.AppliedPotencyMultiplier /= h.CalculatedPotencyMultiplier;
        }

        // Order 4 — SourcePotencyDamage (UnknownDamage afterwards only renames the source)
        if (string.IsNullOrWhiteSpace(h.ProcActionName) && source != null)
        {
            var t = source.Tracking;
            t.DamagePotencyHistoryIndex = t.DamagePotencyHistoryIndex >= t.DamagePotencyHistory.Length - 1 ? 0 : t.DamagePotencyHistoryIndex + 1;
            t.DamagePotencyHistory[t.DamagePotencyHistoryIndex] = h.AppliedPotencyMultiplier;
        }
    }

    private void ApplyHealStrategies(ActionEffect ae, HitEntry h, List<HitEntry> healHits)
    {
        var source = Find(ae.SourceId);
        var target = Find(ae.TargetId);
        var heals  = ae.Effects.Where(x => x.IsHeal).ToList();

        // Order 0 — ProcHeal
        if (source != null)
        {
            if (h.E.IsSourceEntry)
            {
                foreach (var st in source.StatusEffects.Where(x => _damageDealtHealProcs.Contains(x.StatusId)).ToList())
                    if (st.Timestamp.AddSeconds(st.Duration + 1.0) > ae.Timestamp)
                    { h.ProcActionName = _statusName(st.StatusId); h.ProcSourceId = st.SourceId; h.ProcTargetId = ae.SourceId; }
            }
            else if (heals.IndexOf(h.E) >= ((ae.Definition?.IsHeal ?? false) ? 1 : 0))
            {
                foreach (var st in source.StatusEffects.Where(x => _damageReceivedHealProcs.Contains(x.StatusId) || _healCastHealProcs.Contains(x.StatusId)).ToList())
                    if (st.Timestamp.AddSeconds(st.Duration + 1.0) > ae.Timestamp)
                    { h.ProcActionName = _statusName(st.StatusId); h.ProcSourceId = st.SourceId; h.ProcTargetId = ae.TargetId; }
            }
        }

        // Order 1 — OverHeals. Measured against the ActionEffect's TARGET unless a
        // proc re-targeted the heal at the caster — so a self-heal riding on an
        // attack (Brutal Shell, Holy Spirit) is compared with the enemy's HP and
        // shows little overheal in ACT. Kept as ACT does it.
        {
            uint missing = ae.TargetCurrentHp <= ae.TargetMaxHp ? ae.TargetMaxHp - ae.TargetCurrentHp : 0u;
            if (h.ProcTargetId != 0 && h.ProcTargetId == ae.SourceId)
                missing = ae.SourceCurrentHp <= ae.SourceMaxHp ? ae.SourceMaxHp - ae.SourceCurrentHp : 0u;
            h.OverHeal = h.E.Amount >= missing ? h.E.Amount - missing : 0;
        }

        // Order 2 — ApplyStatusEffectsHeal, CriticalHitHeal, PaladinClemencyHeal
        if (string.IsNullOrWhiteSpace(h.ProcActionName) && ae.Definition != null)
        {
            h.CalculatedPotency += ae.Definition.GetHealPotency(ae.TargetIndex);
            if (h.CalculatedPotency != 0.0 && source != null && target != null)
                ApplyStatusEffects(ae.Timestamp, source, target, h, ae.ActionId);
        }
        if (source != null)
        {
            CalculateCrit(h, ae.Timestamp, source, target, ae.ActionId);
            var t = source.Tracking;
            if (h.CritBuffAmount == 0.0)
            {
                t.CriticalDamageRate = (t.CriticalDamageRate * t.CriticalDamageRateSwings + (h.E.IsCritical ? 1.0 : 0.0)) / (t.CriticalDamageRateSwings + 1);
                t.CriticalDamageRateSwings++;
            }
            h.SourceCritRate = t.CriticalDamageRateSwings > 10 ? t.CriticalDamageRate : 0.15;
            if (h.SourceCritRate < 0.05) h.SourceCritRate = 0.05;
        }
        // ACT's ActionName strategy has already named the entry by now, so the
        // proc name it copies is non-empty and Clemency's self-heal is excluded below.
        if (ae.ActionId == ActionId.Clemency && heals.IndexOf(h.E) == 1)
        { h.ProcActionName = ae.Definition?.Name ?? "Clemency"; h.ProcSourceId = ae.SourceId; h.ProcTargetId = ae.SourceId; }

        // Order 3 — PotencyMultiplierHeal
        h.AppliedPotencyMultiplier = 0.0;
        if (h.CalculatedPotency != 0.0 && h.CalculatedPotencyMultiplier != 0.0)
        {
            h.AppliedPotencyMultiplier += h.E.Amount;
            if (h.E.IsCritical) h.AppliedPotencyMultiplier /= 1.35 + h.SourceCritRate;
            h.AppliedPotencyMultiplier /= h.CalculatedPotency;
            h.AppliedPotencyMultiplier /= h.CalculatedPotencyMultiplier;
        }

        // Order 4 — SourcePotencyHeal
        if (string.IsNullOrWhiteSpace(h.ProcActionName) && source != null)
        {
            var t = source.Tracking;
            t.HealPotencyHistoryIndex = t.HealPotencyHistoryIndex >= t.HealPotencyHistory.Length - 1 ? 0 : t.HealPotencyHistoryIndex + 1;
            t.HealPotencyHistory[t.HealPotencyHistoryIndex] = h.AppliedPotencyMultiplier;
        }

        // Order 4 — UnknownProcHeal: a heal entry beyond the action's own (and not
        // claimed by a proc) is credited to ACT's "Unknown" combatant.
        if (ae.Definition != null && (h.ProcSourceId == 0 || h.ProcTargetId == 0))
        {
            var unclaimed = healHits.Where(x => x.ProcSourceId == 0 && x.ProcTargetId == 0).ToList();
            if (unclaimed.IndexOf(h) >= (ae.Definition.IsHeal ? 1 : 0))
            {
                h.ProcActionName = "Unknown";
                h.ProcSourceId   = ae.SourceId;
                h.ProcTargetId   = h.E.IsSourceEntry ? ae.SourceId : ae.TargetId;
            }
        }
    }

    // ── PotencyStatusApplication ──────────────────────────────────────────────
    private static readonly uint[] ExcludeEffects = { StatusId.Medicated, StatusId.Weakness, StatusId.BrinkOfDeath };

    private void ApplyStatusEffects(DateTime ts, CombatantState source, CombatantState target, Appliable entry, uint actionId)
    {
        var sourceEffects = source.StatusEffects
            .Where(x => x.Timestamp <= ts && (x.Duration == 0.0 || x.Timestamp.AddSeconds(x.Duration + 1.0) >= ts)).ToList();
        foreach (var e in sourceEffects.Where(x => x.Definition?.PotencyEffects.Length > 0))
        {
            if (entry.IsHeal) ApplyToHeal(e, entry, isSource: true, actionId);
            else              ApplyToDamage(e, entry, isSource: true, ts, actionId);
        }
        foreach (var e in target.StatusEffects
                     .Where(x => x.Timestamp <= ts && (x.Duration == 0.0 || x.Timestamp.AddSeconds(x.Duration) >= ts)).ToList()
                     .Where(x => x.Definition?.PotencyEffects.Length > 0))
        {
            if (entry.IsHeal) ApplyToHeal(e, entry, isSource: false, actionId);
            else if ((e.StatusId != StatusId.DeathsDesign && e.StatusId != StatusId.TrickAttack) || e.SourceId == source.Id)
                ApplyToDamage(e, entry, isSource: false, ts, actionId);
        }
        // IgnoreSomeStatusesExceptAtStart
        if (entry is HitEntry { IsHeal: false } && sourceEffects.Any(x => ExcludeEffects.Contains(x.StatusId))
            && source.Tracking.DamagePotencyHistoryIndex > 10)
            entry.CalculatedPotency = 0.0;
    }

    private void ApplyToDamage(StatusEffect effect, Appliable entry, bool isSource, DateTime ts, uint actionId)
    {
        if ((effect.StatusId == StatusId.OffGuard && !isSource)
            || (effect.AppliedTimestamp != DateTime.MinValue && effect.AppliedTimestamp < ts))
            return;
        var category = _actionCategory(actionId);
        foreach (var p in effect.Definition!.PotencyEffects.Where(x =>
                     (x.Type is ActPotency.EffectType.DamageAddPotency or ActPotency.EffectType.DamageDoneMultiplier
                             or ActPotency.EffectType.DamageReceivedMultiplier or ActPotency.EffectType.PotencyMultiplier)
                     && (x.LimitToActionIds.Length == 0 || x.LimitToActionIds.Contains(actionId))
                     && (!x.LimitToZoneId.HasValue || x.LimitToZoneId == ZoneId)
                     && (x.LimitToActionCategory == ActActionCategory.Unknown || x.LimitToActionCategory == category)
                     && (x.LimitToDamageType == ActDamageType.Unknown || x.LimitToDamageType == entry.DamageType
                         || (x.LimitToDamageType == ActDamageType.Physical
                             && entry.DamageType is ActDamageType.Blunt or ActDamageType.Piercing or ActDamageType.Slashing))))
        {
            switch (p.Type)
            {
                case ActPotency.EffectType.DamageAddPotency:
                    if (entry is not SimulatedDamageState)
                    {
                        entry.CalculatedPotency += p.Amount;
                        entry.AppliedStatusEffects += $"{effect.Definition.Name}(+{p.Amount}) ";
                        if (effect.StatusId == StatusId.Tingling) effect.AppliedTimestamp = ts;
                    }
                    break;
                case ActPotency.EffectType.PotencyMultiplier when isSource:
                    entry.CalculatedPotency *= 1.0 + p.Amount / 100.0;
                    entry.AppliedStatusEffects += $"{effect.Definition.Name}(P {p.Amount}%) ";
                    break;
                case ActPotency.EffectType.DamageDoneMultiplier when isSource:
                {
                    double amount = effect.StatusId == StatusId.Echo
                        ? 0.0   // Echo % comes from a chat line in ACT; not tracked here
                        : !p.AmountByte.HasValue
                            ? p.Amount * (p.IsStacked ? effect.Param1 : 1)
                            : (sbyte)PickByte(effect, p.AmountByte.Value) * (p.IsStacked ? effect.Param1 : 1);
                    entry.CalculatedPotencyMultiplier += amount / 100.0;
                    entry.AppliedStatusEffects += $"{effect.Definition.Name}({amount}%) ";
                    if (effect.StatusId is StatusId.Kaiten or StatusId.Boost or StatusId.Kassatsu or StatusId.LogosBoost or StatusId.Harmonized)
                        effect.AppliedTimestamp = ts;
                    break;
                }
                case ActPotency.EffectType.DamageReceivedMultiplier when !isSource:
                {
                    double amount = !p.AmountByte.HasValue
                        ? p.Amount * (p.IsStacked ? effect.Param1 : 1)
                        : (p.IsStacked ? effect.Param1 : 1) * PickByte(effect, p.AmountByte.Value);
                    entry.CalculatedPotencyMultiplier += amount / 100.0;
                    entry.AppliedStatusEffects += $"{effect.Definition.Name}({amount}%) ";
                    break;
                }
            }
        }
        if (entry.CalculatedPotencyMultiplier < 0.0) entry.CalculatedPotencyMultiplier = 1.0;
    }

    private static byte PickByte(StatusEffect e, byte which) => which switch
    {
        0 => e.EffectByte0.GetValueOrDefault(),
        1 => e.EffectByte1.GetValueOrDefault(),
        _ => e.EffectByte2.GetValueOrDefault(),
    };

    private void ApplyToHeal(StatusEffect effect, Appliable entry, bool isSource, uint actionId)
    {
        var category = _actionCategory(actionId);
        if (category != ActActionCategory.Spell && category != ActActionCategory.Ability
            && effect.StatusId != StatusId.Medicated && effect.StatusId != StatusId.Weakness && effect.StatusId != StatusId.BrinkOfDeath)
            return;
        foreach (var p in effect.Definition!.PotencyEffects.Where(x =>
                     (x.Type is ActPotency.EffectType.HealDoneMultiplier or ActPotency.EffectType.HealReceiveMultiplier)
                     && (x.LimitToActionCategory == ActActionCategory.Unknown || x.LimitToActionCategory == category)
                     && (!x.LimitToZoneId.HasValue || x.LimitToZoneId == ZoneId)
                     && (x.LimitToDamageType == ActDamageType.Unknown || x.LimitToDamageType == entry.DamageType)))
        {
            if (p.Type == ActPotency.EffectType.HealDoneMultiplier && isSource)
                entry.CalculatedPotencyMultiplier += (effect.StatusId == StatusId.Echo ? 0.0 : p.Amount * (p.IsStacked ? effect.Param1 : 1)) / 100.0;
            else if (p.Type == ActPotency.EffectType.HealReceiveMultiplier && !isSource)
                entry.CalculatedPotencyMultiplier += p.Amount * (p.IsStacked ? effect.Param1 : 1) / 100.0;
        }
    }

    // ── CritDhStatusApplication ───────────────────────────────────────────────
    private double CalculateCrit(Appliable entry, DateTime ts, CombatantState source, CombatantState? target, uint? actionId)
    {
        foreach (var st in source.StatusEffects.Where(x => x.Definition != null
                     && x.Definition.Multipliers.Any(y => y.Type == ActMultiplier.MultiplierType.CriticalHit
                         && (y.LimitToActionIds.Length == 0 || y.LimitToActionIds.Contains(actionId.GetValueOrDefault())))
                     && x.Timestamp.AddSeconds(x.Duration) >= ts.AddSeconds(1.0)).ToList())
            entry.CritBuffAmount += st.Definition!.Multipliers.First(x => x.Type == ActMultiplier.MultiplierType.CriticalHit).Amount;
        if (target != null && target.StatusEffects.Any(x => x.StatusId == StatusId.ChainStrategem))
            entry.CritBuffAmount += 10.0;
        if (actionId is ActionId.InnerChaos or ActionId.ChaoticCyclone or ActionId.PrimalRend or ActionId.Bootshine
            or ActionId.ShadowOfTheDestroyer or ActionId.Assassinate or ActionId.KaeshiSetsugekka or ActionId.OgiNamikiri
            or ActionId.KaeshiNamikiri or ActionId.FullMetalfield)
            entry.CritBuffAmount = 100.0;
        if (actionId != ActionId.Attack && source.StatusEffects.Any(x => x.StatusId == StatusId.LifeSurge))
            entry.CritBuffAmount = 100.0;
        if (actionId != ActionId.Shot && source.StatusEffects.Any(x => x.StatusId == StatusId.Reassemble))
            entry.CritBuffAmount = 100.0;
        double rate = 0.0;
        if (source.Tracking.CriticalDamageRateSwings > 10)
            rate = source.Tracking.CriticalDamageRate + entry.CritBuffAmount / 100.0;
        return Math.Min(rate, 1.0);
    }

    private double CalculateDirectHit(Appliable entry, DateTime ts, CombatantState source, uint? actionId)
    {
        if (actionId == ActionId.FullMetalfield) entry.DirectHitBuffs = 100.0;
        foreach (var st in source.StatusEffects.Where(x => x.Definition != null
                     && x.Definition.Multipliers.Any(y => y.Type == ActMultiplier.MultiplierType.DirectHit
                         && (y.LimitToActionIds.Length == 0 || y.LimitToActionIds.Contains(actionId.GetValueOrDefault())))
                     && x.Timestamp.AddSeconds(x.Duration) >= ts.AddSeconds(1.0)).ToList())
            entry.DirectHitBuffs += st.Definition!.Multipliers.First(x => x.Type == ActMultiplier.MultiplierType.DirectHit).Amount;
        double rate = source.Tracking.DirectHitRateSwings <= 10 ? 0.05 : source.Tracking.DirectHitRate + entry.DirectHitBuffs / 100.0;
        return Math.Min(rate, 1.0);
    }

    // ── Status add / refresh / remove (from the per-frame status poll) ────────
    /// <summary>Feed one character's live status list. Detects what ACT gets as
    /// status-add packets (new, refreshed, or re-stacked) and removals.</summary>
    private const double PendingApplyWindowSeconds = 3.0;
    private const double RefreshJumpSeconds        = 3.0;

    /// <summary>Count of status (re)applications seen, by status id — for /debug/act.</summary>
    public Dictionary<uint, int> AddCounts { get; } = new();

    private List<(CombatantState Target, StatusEffect Status)>? _pollDeferred;

    /// <summary>Start of one frame's status poll; DoT estimates wait for <see cref="EndPoll"/>.</summary>
    public void BeginPoll()
    {
        _pollDeferred = new();
        _seenThisPoll = new();
    }

    private HashSet<uint>? _seenThisPoll;

    /// <summary>End of the poll: create the estimates for everything (re)applied this frame.</summary>
    public void EndPoll()
    {
        var pending = _pollDeferred;
        _pollDeferred = null;

        // Anyone present last poll and gone now has despawned: ACT resets them.
        var seen = _seenThisPoll;
        _seenThisPoll = null;
        if (seen != null)
            foreach (var c in _combatants.Values)
            {
                bool present = seen.Contains(c.Id);
                if (c.Present && !present) ResetCombatant(c);
                c.Present = present;
            }

        if (pending == null) return;
        foreach (var (target, st) in pending)
            if (target.StatusEffects.Contains(st))
                CreateSimulatedDamageState(target, st);
    }

    public void SyncStatuses(uint targetId, IEnumerable<(uint StatusId, uint SourceId, float Remaining, ushort Param)> statuses, DateTime now)
    {
        var target = Get(targetId);
        var present = new HashSet<(uint, uint)>();
        foreach (var (statusId, sourceId, remaining, param) in statuses)
        {
            if (statusId == 0) continue;
            var key = (sourceId, statusId);
            present.Add(key);
            bool hasMark     = target.PendingApply.TryGetValue(key, out var markedAt);
            bool markExpired = hasMark && (now - markedAt).TotalSeconds > PendingApplyWindowSeconds;
            if (!target.Seen.TryGetValue(key, out var prev))
            {
                AddOrUpdateStatus(now, target, sourceId, statusId, Math.Max(0, remaining), param);
                if (hasMark) target.PendingApply.Remove(key);
                target.LastRefresh[key] = now;
            }
            else
            {
                // One (re)application = ONE refresh, however it shows up. The apply
                // entry in the action packet arrives first; the status list's timer
                // catches up ~0.6 s later. Refreshing on both re-created every DoT
                // twice and restarted its tick count (BROKEN.md #18), so a mark waits
                // for the timer to jump (or for its window to run out) and fires once.
                var expected = prev.Remaining - (now - prev.At).TotalSeconds;
                bool jumped  = remaining > 0 && remaining > expected + 1.0;
                bool sinceLastRefresh = !target.LastRefresh.TryGetValue(key, out var lastRefresh)
                                        || (now - lastRefresh).TotalSeconds > PendingApplyWindowSeconds;
                bool refreshed = hasMark
                    ? jumped || markExpired
                    : sinceLastRefresh && remaining > 0 && remaining > expected + RefreshJumpSeconds;
                // A stack change re-sends the status in ACT, but only buffs care:
                // re-adding a DoT would restart its simulated tick count.
                bool restacked = param != prev.Param && _defs.Status(statusId)?.TimeProc == null;
                if (refreshed || restacked)
                {
                    AddOrUpdateStatus(now, target, sourceId, statusId, Math.Max(0, remaining), param);
                    target.LastRefresh[key] = now;
                }
                if (hasMark && refreshed) target.PendingApply.Remove(key);
            }
            target.Seen[key] = (remaining, param, now);
        }
        foreach (var key in target.Seen.Keys.Where(k => !present.Contains(k)).ToList())
        {
            target.Seen.Remove(key);
            RemoveStatus(target, key.Source, key.Status);
        }
    }

    /// <summary>ACT line 26 equivalent (status added, refreshed or re-stacked).
    /// The live plugin reaches this through <see cref="SyncStatuses"/>; a log replay calls it directly.</summary>
    public void StatusAdded(DateTime ts, uint targetId, uint sourceId, uint statusId, double duration, ushort param)
        => AddOrUpdateStatus(ts, Get(targetId), sourceId, statusId, duration, param);

    /// <summary>ACT line 30 equivalent.</summary>
    public void StatusRemoved(uint targetId, uint sourceId, uint statusId)
    {
        if (Find(targetId) is { } target) RemoveStatus(target, sourceId, statusId);
    }

    private void AddOrUpdateStatus(DateTime ts, CombatantState target, uint sourceId, uint statusId, double duration, ushort param)
    {
        AddCounts[statusId] = AddCounts.GetValueOrDefault(statusId) + 1;
        var source = Find(sourceId);
        var ae = FindApplyingActionEffect(source, target, statusId);
        var st = target.StatusEffects.FirstOrDefault(x => x.SourceId == sourceId && x.StatusId == statusId);
        if (st == null)
        {
            st = new StatusEffect
            {
                SourceId = sourceId, StatusId = statusId, Duration = duration, Param1 = param, Timestamp = ts,
                Definition = _defs.Status(statusId), ActionEffect = ae,
            };
            target.StatusEffects.Add(st);
        }
        else
        {
            st.Duration  = duration;
            st.Timestamp = ts;
            if (st.Definition?.TimeProc == null) st.Param1 = param;
            st.ActionEffect = ae ?? st.ActionEffect;
        }
        if (st.ActionEffect != null)
        {
            var match = (OverrideStatusIds(statusId) ?? new[] { statusId })[0];
            var entry = st.ActionEffect.Effects.FirstOrDefault(y => (y.Kind == 14 || y.Kind == 15) && y.Value == match);
            if (entry != null)
            {
                st.EffectByte0 = entry.Param2;
                st.EffectByte1 = entry.Param1;
                st.EffectByte2 = entry.Param0;
            }
        }
        // During a poll, wait until every character's statuses are read: a DoT seen
        // early in the loop must still get buffs that landed on its caster in the same
        // frame (BROKEN.md #17). A log replay calls in event order and runs it at once.
        if (_pollDeferred != null) _pollDeferred.Add((target, st));
        else CreateSimulatedDamageState(target, st);
    }

    private ActionEffect? FindApplyingActionEffect(CombatantState? source, CombatantState target, uint statusId)
    {
        var overrides = OverrideStatusIds(statusId);
        if (overrides != null)
        {
            var sourceId = source?.Id ?? 0;
            return _combatants.Values.SelectMany(c => c.ActionEffects)
                .Where(y => y.Effects.Any(z => overrides.Contains(z.Value)
                    && ((z.Kind == 15 && y.TargetId == sourceId) || (z.Kind == 14 && y.TargetId == target.Id))))
                .OrderByDescending(x => x.Timestamp).FirstOrDefault();
        }
        return source?.ActionEffects
            .Where(x => x.Effects.Any(y => y.Value == statusId
                && ((y.Kind == 15 && x.SourceId == target.Id) || (y.Kind == 14 && x.TargetId == target.Id))))
            .OrderByDescending(x => x.Timestamp).FirstOrDefault();
    }

    private static uint[]? OverrideStatusIds(uint statusId) => statusId switch
    {
        StatusId.SacredSoilGround      => new[] { StatusId.SacredSoilSelf, StatusId.SacredSoilSelfNoRegen },
        StatusId.CrestOfTimeReturned   => new[] { StatusId.CrestOfTimeBorrowed },
        StatusId.WheelOfFortune        => new[] { StatusId.CollectiveUnconsciousSelf },
        StatusId.Improvisation         => new[] { StatusId.ImprovisationSelf },
        StatusId.UndyingFlame          => new[] { StatusId.Rekindle },
        StatusId.StandardFinishPartner => new[] { StatusId.StandardFinish },
        _ => null,
    };

    private void RemoveStatus(CombatantState target, uint sourceId, uint statusId)
    {
        var idx = target.StatusEffects.FindLastIndex(x => x.StatusId == statusId && x.SourceId == sourceId);
        if (idx >= 0) target.StatusEffects.RemoveAt(idx);
        var sim = target.SimulatedDamage.FindIndex(x => x.StatusId == statusId && x.SourceId == sourceId);
        if (sim >= 0 && idx >= 0) target.SimulatedDamage.RemoveAt(sim);
    }

    // ── DoTSimulator ──────────────────────────────────────────────────────────
    private void CreateSimulatedDamageState(CombatantState target, StatusEffect status)
    {
        var timeProc = status.Definition?.TimeProc;
        if (timeProc == null) return;
        if (status.StatusId == StatusId.SacredSoilGround && status.ActionEffect != null
            && Find(status.ActionEffect.SourceId) is { } soilSource && soilSource.Level < 78)
            return;

        uint? actionOverride = status.StatusId switch
        {
            StatusId.WheelOfFortune      => ActionId.CollectiveUnconcious,
            StatusId.UndyingFlame        => ActionId.Rekindle,
            StatusId.CrestOfTimeReturned => ActionId.ArcaneCrest,
            _ => null,
        };
        var previous = target.SimulatedDamage.FirstOrDefault(x => x.SourceId == status.SourceId && x.StatusId == status.StatusId);
        target.SimulatedDamage.RemoveAll(x => x.SourceId == status.SourceId && x.StatusId == status.StatusId);

        var source = Find(status.SourceId);
        if (source == null) return;
        var actionId = actionOverride ?? status.ActionEffect?.ActionId ?? 0;
        var lowAmount = status.EffectByte2 ?? previous?.AmountLowByte;
        var lowCrit   = status.EffectByte1 ?? previous?.CritLowByte;

        var sim = new SimulatedDamageState
        {
            Timestamp = status.Timestamp, StatusId = status.StatusId, SourceId = status.SourceId, TargetId = target.Id,
            AmountLowByte = lowAmount, CritLowByte = lowCrit, TickType = timeProc.Type,
            UsedTicks = status.StatusId == StatusId.Wildfire ? timeProc.MaxTicks : (byte)0,
            MaxTicks = timeProc.MaxTicks, CalculatedPotency = timeProc.Potency, CalculatedPotencyMultiplier = 1.0,
            SimulatedAmount = lowAmount.GetValueOrDefault(),
        };
        if (actionId == ActionId.KaeshiHiganbana && status.StatusId == StatusId.Higanbana) sim.CalculatedPotency += 15.0;
        if (status.StatusId == StatusId.BladeOfValor && (status.ActionEffect?.TargetIndex ?? 0) > 0) sim.CalculatedPotency /= 2.0;

        ApplyStatusEffects(status.Timestamp, source, target, sim, actionId);
        if (!CalculateAmount(sim, source)) return;
        CalculateCritDh(sim, status.Timestamp, source, target);
        target.SimulatedDamage.Add(sim);
        SimulationCreated?.Invoke(new SimulationTrace(status.Timestamp, sim.SourceId, sim.TargetId, sim.StatusId, actionId,
            sim.CalculatedPotency, sim.CalculatedPotencyMultiplier, sim.AppliedPotencyMultiplier, sim.AmountLowByte,
            sim.SimulatedAmount, sim.CalculatedCritRate, sim.CalculatedDirectHitRate, sim.AppliedStatusEffects.Trim()));
    }

    private static bool CalculateAmount(SimulatedDamageState s, CombatantState source)
    {
        s.AppliedPotencyMultiplier = (s.IsHeal ? source.Tracking.HealPotency : source.Tracking.DamagePotency).GetValueOrDefault();
        if (s.AppliedPotencyMultiplier == 0.0)
            s.AppliedPotencyMultiplier = (s.IsHeal ? source.Tracking.DamagePotency : source.Tracking.HealPotency) ?? 1.0;
        if (s.CalculatedPotency <= 0.0) return true;

        var num = (uint)(s.CalculatedPotency * s.CalculatedPotencyMultiplier * s.AppliedPotencyMultiplier);
        if (!s.AmountLowByte.HasValue || num < s.AmountLowByte.Value)
        {
            s.SimulatedAmount = num;
        }
        else
        {
            // The status-apply packet carries the low byte of the real snapshotted
            // tick; keep it and round the estimate to the nearest matching value.
            // ACT casts this to a byte, which throws for estimates past ~65,500 and
            // leaves the status with no estimate. Do the same without the exception.
            var high = Math.Round(((decimal)num - s.AmountLowByte.Value) / 256m);
            if (high > byte.MaxValue) return false;
            s.SimulatedAmount = (uint)(((byte)high << 8) + s.AmountLowByte.Value);
        }
        if (s.SimulatedAmount > 4096) s.SimulatedAmount += 256u;
        return true;
    }

    private void CalculateCritDh(SimulatedDamageState s, DateTime ts, CombatantState source, CombatantState target)
    {
        double crit = CalculateCrit(s, ts, source, target, null);
        if (s.CritLowByte.HasValue)
        {
            s.CalculatedCritRate = s.CritLowByte.Value / 1000.0;
            while (crit - s.CalculatedCritRate > 0.125) s.CalculatedCritRate += 0.255;
        }
        else
        {
            s.CalculatedCritRate = crit;
        }
        if (s.CalculatedCritRate > 1.0)
            s.CalculatedCritRate = (s.CritLowByte.HasValue ? s.CritLowByte.Value : 0.05) / 1000.0;
        s.CalculatedDirectHitRate = CalculateDirectHit(s, ts, source, null);
    }

    /// <summary>A combined tick (status id 0): ACT's SimulateTicks. Returns the
    /// estimated per-DoT credits; an empty list means ACT credits nothing.</summary>
    public List<TickCredit> SimulateCombinedTick(DateTime ts, bool isHoT, uint targetId, long amount, uint targetHp, uint targetMaxHp)
    {
        var credits = new List<TickCredit>();
        var target = Find(targetId);
        if (target == null) return credits;

        var list = target.SimulatedDamage.Where(x =>
                ((isHoT && x.TickType == ActTimeProc.TickType.HoT) || (!isHoT && x.TickType == ActTimeProc.TickType.DoT))
                && (ts - x.LastTickTimestamp).TotalMilliseconds > 2700.0
                && target.StatusEffects.Any(y => y.SourceId == x.SourceId && y.StatusId == x.StatusId))
            .ToList();
        if (list.Count > 1) list = list.Where(x => x.MaxTicks > x.UsedTicks).ToList();

        foreach (var item in list)
        {
            double value = item.SimulatedAmount;
            bool crit = _random.Next(1000) < item.CalculatedCritRate * 1000.0;
            bool dh   = !isHoT && _random.Next(1000) < item.CalculatedDirectHitRate * 1000.0;
            double critMult = item.CalculatedCritRate - item.CritBuffAmount / 100.0 + 1.35;
            if (critMult < 1.4) critMult = 1.4;
            // ACT default (SimulateIndividualDoTCrits off): expected value with stochastic rounding.
            double expected = value * (1.0 + (critMult - 1.0) * item.CalculatedCritRate) * (1.0 + 0.25 * item.CalculatedDirectHitRate);
            value = (int)Math.Floor(expected) + (expected % 1.0 > _random.NextDouble() ? 1 : 0);
            if (amount == 0) value = 0.0;

            long v = (long)value;
            long overheal = isHoT ? OverHeal(v, targetHp, targetMaxHp) : 0;
            credits.Add(new TickCredit(item.SourceId, targetId, item.StatusId, _statusName(item.StatusId) + " (*)",
                v, overheal, isHoT, crit, dh));
            item.UsedTicks++;
            item.LastTickTimestamp = ts;
        }
        return credits;
    }

    private static long OverHeal(long amount, uint hp, uint maxHp)
    {
        long missing = hp < maxHp ? maxHp - hp : 0;
        return amount >= missing ? amount - missing : 0;
    }

    // ── Housekeeping (CombatantState.Clean / EnvironmentState.Clean) ──────────
    public void Clean(DateTime now)
    {
        if ((now - _lastClean).TotalMilliseconds < CleanIntervalMs) return;
        _lastClean = now;

        // Within a zone ACT never deletes a combatant (the zone change wipes them
        // all — ZoneChanged). Players keep their state until then; NPC ids churn,
        // so long-gone ones are dropped to bound memory.
        foreach (var id in _combatants.Where(kv => (kv.Key & 0xF0000000) != 0x10000000
                     && (now - kv.Value.LastSeen).TotalMilliseconds > RemoveCombatantMs).Select(kv => kv.Key).ToList())
            _combatants.Remove(id);

        foreach (var c in _combatants.Values)
        {
            c.StatusEffects.RemoveAll(s => s.Duration > 0.0 && (now - s.Timestamp.AddSeconds(s.Duration)).TotalMilliseconds > StatusTimeoutMs);
            for (int i = c.SimulatedDamage.Count - 1; i >= 0; i--)
            {
                var s = c.SimulatedDamage[i];
                if (s.LastTickTimestamp == DateTime.MinValue || s.TickType is ActTimeProc.TickType.GroundDamage or ActTimeProc.TickType.GroundHeal)
                {
                    if ((now - s.Timestamp.AddSeconds(3 * s.MaxTicks)).TotalMilliseconds > StatusTimeoutMs)
                        c.SimulatedDamage.RemoveAt(i);
                }
                else if (s.UsedTicks >= s.MaxTicks
                         || (now - s.LastTickTimestamp.AddSeconds(3 * (s.MaxTicks - s.UsedTicks))).TotalMilliseconds > StatusTimeoutMs)
                {
                    c.SimulatedDamage.RemoveAt(i);
                }
            }
            c.ActionEffects.RemoveAll(a => (now - a.Timestamp).TotalMilliseconds > ActionTimeoutMs);
            // Marks are consumed by the poll; drop only ones whose status never appeared.
            foreach (var k in c.PendingApply.Where(kv => (now - kv.Value).TotalSeconds > 10).Select(kv => kv.Key).ToList())
                c.PendingApply.Remove(k);
            foreach (var k in c.LastRefresh.Where(kv => !c.Seen.ContainsKey(kv.Key)).Select(kv => kv.Key).ToList())
                c.LastRefresh.Remove(k);
        }
    }

    // ── Persistence across plugin reloads ─────────────────────────────────────
    // ACT runs continuously; the plugin reloads on every update. Players' tracking
    // is saved on unload and restored on load so a reload doesn't wipe history ACT
    // still has.
    public sealed class SavedTracking
    {
        public uint      ZoneId;
        public uint      Id;
        public byte      Level;
        public uint      JobId;
        public double    CritRate, DhRate;
        public int       CritSwings, DhSwings, DamageIndex, HealIndex;
        public double?[] DamageHistory = Array.Empty<double?>();
        public double?[] HealHistory   = Array.Empty<double?>();
    }

    public List<SavedTracking> ExportTracking() => _combatants.Values
        .Where(c => (c.Id & 0xF0000000) == 0x10000000 && c.Known)
        .Select(c => new SavedTracking
        {
            ZoneId = ZoneId, Id = c.Id, Level = c.Level, JobId = c.JobId,
            CritRate = c.Tracking.CriticalDamageRate, CritSwings = c.Tracking.CriticalDamageRateSwings,
            DhRate = c.Tracking.DirectHitRate, DhSwings = c.Tracking.DirectHitRateSwings,
            DamageIndex = c.Tracking.DamagePotencyHistoryIndex, HealIndex = c.Tracking.HealPotencyHistoryIndex,
            DamageHistory = (double?[])c.Tracking.DamagePotencyHistory.Clone(),
            HealHistory   = (double?[])c.Tracking.HealPotencyHistory.Clone(),
        }).ToList();

    public void ImportTracking(IEnumerable<SavedTracking> saved)
    {
        // Only history from this same zone visit is still valid in ACT's terms.
        foreach (var s in saved.Where(x => x.ZoneId == ZoneId))
        {
            var c = Get(s.Id);
            c.Level = s.Level; c.JobId = s.JobId; c.Known = true;
            var t = c.Tracking;
            t.CriticalDamageRate = s.CritRate; t.CriticalDamageRateSwings = s.CritSwings;
            t.DirectHitRate = s.DhRate;        t.DirectHitRateSwings = s.DhSwings;
            t.DamagePotencyHistoryIndex = s.DamageIndex; t.HealPotencyHistoryIndex = s.HealIndex;
            Array.Copy(s.DamageHistory, t.DamagePotencyHistory, Math.Min(s.DamageHistory.Length, t.DamagePotencyHistory.Length));
            Array.Copy(s.HealHistory,   t.HealPotencyHistory,   Math.Min(s.HealHistory.Length,   t.HealPotencyHistory.Length));
        }
    }

    // ── Diagnostics ───────────────────────────────────────────────────────────
    public IEnumerable<(uint Id, double? DamagePotency, double CritRate, int CritSwings, double DhRate, int SimCount)> Snapshot()
        => _combatants.Values.Select(c => (c.Id, c.Tracking.DamagePotency, c.Tracking.CriticalDamageRate,
                                           c.Tracking.CriticalDamageRateSwings, c.Tracking.DirectHitRate, c.SimulatedDamage.Count));
}

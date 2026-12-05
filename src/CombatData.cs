using System;
using System.Collections.Generic;
using System.Linq;

namespace DamageMeter;

// ── Enums ─────────────────────────────────────────────────────────────────────

public enum MeterType
{
    DamageDealt,
    DPS,
    HealingDone,
    HPS,
    Overhealing,
    DamageTaken,
    AvoidableDamageTaken
}

public static class MeterTypeExtensions
{
    public static string DisplayName(this MeterType m) => m switch
    {
        MeterType.DamageDealt          => "Damage Dealt",
        MeterType.DPS                  => "DPS",
        MeterType.HealingDone          => "Healing Done",
        MeterType.HPS                  => "HPS",
        MeterType.Overhealing          => "Overhealing",
        MeterType.DamageTaken          => "Damage Taken",
        MeterType.AvoidableDamageTaken => "Avoidable Dmg Taken",
        _                              => m.ToString()
    };
}

/// <summary>How DoT/HoT ticks the server sends as one combined number are credited.
/// Both are recorded during every fight; this only chooses which one is shown.</summary>
public enum DataMode
{
    /// The server's real combined tick, split between the target's DoTs/HoTs.
    DamageMeter,
    /// FFXIV_ACT_Plugin's per-DoT estimate (port in Act/ActEngine.cs) — matches ACT.
    Act,
}

public enum CombatantType
{
    PartyMember,    // In the player's current party (IPartyList)
    FriendlyPlayer, // Player character not in party (alliance, bystander)
    Enemy,          // NPC / monster
    Unknown
}

// ── Per-ability stats ─────────────────────────────────────────────────────────

/// <summary>Tracks damage or healing done by a single ability.</summary>
[Serializable]
public class AbilityStats
{
    public uint   ActionId    { get; set; }
    public string Name        { get; set; } = "";
    public long   TotalAmount { get; set; }
    public long   TotalOverheal { get; set; } // meaningful for healing entries only
    public int    Hits        { get; set; }
    public long   MinHit      { get; set; }   // set on first hit
    public long   MaxHit      { get; set; }
    public int    Crits       { get; set; }
    public int    DirectHits  { get; set; }
    /// True for DoT/HoT tick rows. Ticks carry no crit/DH flags on the wire,
    /// so crit and DH rates are not meaningful for them.
    public bool   IsTick      { get; set; }
    /// Row only exists in DamageMeter mode (a combined tick split by our own
    /// weighting). Hidden in ACT mode, which has its own estimate rows.
    public bool   DmOnly      { get; set; }

    [Newtonsoft.Json.JsonIgnore]
    public double Average => Hits > 0 ? (double)TotalAmount / Hits : 0;

    [Newtonsoft.Json.JsonIgnore]
    public double CritPercent => Hits > 0 && !IsTick ? (double)Crits / Hits * 100 : 0;

    [Newtonsoft.Json.JsonIgnore]
    public double DirectHitPercent => Hits > 0 && !IsTick ? (double)DirectHits / Hits * 100 : 0;

    [Newtonsoft.Json.JsonIgnore]
    public double OverhealPercent =>
        (TotalAmount + TotalOverheal) > 0
            ? (double)TotalOverheal / (TotalAmount + TotalOverheal) * 100
            : 0;

    public void Record(long amount, long overheal = 0, bool skipMin = false, bool crit = false, bool directHit = false)
    {
        TotalAmount   += amount;
        TotalOverheal += overheal;
        Hits++;
        if (crit)      Crits++;
        if (directHit) DirectHits++;
        // skipMin = true for killing blows where the recorded value is capped at target's
        // remaining HP rather than the true hit power; MinHit stays 0 until a surviving hit.
        if (!skipMin)
            MinHit = MinHit == 0 ? amount : Math.Min(MinHit, amount);
        MaxHit = Math.Max(MaxHit, amount);
    }
}

// ── Per-combatant data ────────────────────────────────────────────────────────

/// <summary>All combat data for one entity over one fight.</summary>
[Serializable]
public class CombatantData
{
    public uint          EntityId   { get; set; }
    public string        Name       { get; set; } = "";
    public string        World      { get; set; } = "";
    public byte          ClassJobId { get; set; }
    public CombatantType Type       { get; set; } = CombatantType.Unknown;

    // ── Totals ────────────────────────────────────────────────────────────────
    public long TotalDamageDealt          { get; set; }
    public long TotalHealingDone          { get; set; }
    public long TotalOverhealingDone      { get; set; }
    public long TotalDamageTaken          { get; set; }
    public long TotalAvoidableDamageTaken { get; set; }
    public int  Deaths                    { get; set; }

    /// True in the ACT view, where Healing Done follows ACT and already includes overheal.
    [Newtonsoft.Json.JsonIgnore]
    public bool HealingIncludesOverheal   { get; set; }

    /// Effective healing and total healing (effective + overheal), whichever
    /// definition TotalHealingDone uses.
    [Newtonsoft.Json.JsonIgnore]
    public long EffectiveHealing => HealingIncludesOverheal ? TotalHealingDone - TotalOverhealingDone : TotalHealingDone;
    [Newtonsoft.Json.JsonIgnore]
    public long GrossHealing     => HealingIncludesOverheal ? TotalHealingDone : TotalHealingDone + TotalOverhealingDone;

    // ── Per-ability breakdown ─────────────────────────────────────────────────
    /// Abilities this entity used to deal damage (keyed by ActionId).
    public Dictionary<uint, AbilityStats> DamageByAbility     { get; set; } = new();
    /// Abilities this entity used to heal (keyed by ActionId).
    public Dictionary<uint, AbilityStats> HealingByAbility    { get; set; } = new();
    /// Abilities that hit this entity (keyed by ActionId of the incoming attack).
    public Dictionary<uint, AbilityStats> DamageTakenByAbility { get; set; } = new();

    // ── Event log for DPS/HPS curves ─────────────────────────────────────────
    public List<(long TickMs, long Amount)> DamageEvents  { get; set; } = new();
    public List<(long TickMs, long Amount)> HealingEvents { get; set; } = new();

    // ── Mode-specific tick credit ─────────────────────────────────────────────
    // Totals, rows and events above are the DamageMeter view. The DmOnly* values
    // are the part of them that came from splitting combined ticks our way; the
    // Act* values are ACT's estimate for those same ticks. See ForAct().
    public long DmOnlyDamage   { get; set; }
    public long DmOnlyTaken    { get; set; }
    public long DmOnlyHealing  { get; set; }
    public long DmOnlyOverheal { get; set; }
    public List<(long TickMs, long Amount)> DmOnlyDamageEvents  { get; set; } = new();
    public List<(long TickMs, long Amount)> DmOnlyHealingEvents { get; set; } = new();

    public long ActTickDamage   { get; set; }
    public long ActTickTaken    { get; set; }
    public long ActTickHealing  { get; set; }
    public long ActTickOverheal { get; set; }
    public Dictionary<uint, AbilityStats> ActDamageByAbility      { get; set; } = new();
    public Dictionary<uint, AbilityStats> ActHealingByAbility     { get; set; } = new();
    public Dictionary<uint, AbilityStats> ActDamageTakenByAbility { get; set; } = new();
    public List<(long TickMs, long Amount)> ActDamageEvents  { get; set; } = new();
    public List<(long TickMs, long Amount)> ActHealingEvents { get; set; } = new();

    // Every heal as ACT credits it (0.4.6+): ACT's source attribution (procs,
    // "Unknown"), ACT's "Healed" which INCLUDES overheal, and ACT's overheal formula.
    public long ActHealed   { get; set; }
    public long ActOverheal { get; set; }
    public Dictionary<uint, AbilityStats>   ActHealByAbility { get; set; } = new();
    public List<(long TickMs, long Amount)> ActHealEvents    { get; set; } = new();

    /// <summary>This combatant as ACT would show it: our-split tick credit
    /// swapped for ACT's estimate, and (with a full ACT heal ledger) healing in
    /// ACT's terms — overheal included, ACT's attribution and overheal maths.</summary>
    public CombatantData ForAct(bool actHeals)
    {
        var c = ForActCore();
        if (actHeals)
        {
            c.TotalHealingDone        = ActHealed;
            c.TotalOverhealingDone    = ActOverheal;
            c.HealingIncludesOverheal = true;
            c.HealingByAbility     = ActHealByAbility;
            c.HealingEvents        = ActHealEvents;
        }
        return c;
    }

    private CombatantData ForActCore() => new()
    {
        EntityId   = EntityId, Name = Name, World = World, ClassJobId = ClassJobId, Type = Type, Deaths = Deaths,
        TotalDamageDealt          = TotalDamageDealt     - DmOnlyDamage   + ActTickDamage,
        TotalHealingDone          = TotalHealingDone     - DmOnlyHealing  + ActTickHealing,
        TotalOverhealingDone      = TotalOverhealingDone - DmOnlyOverheal + ActTickOverheal,
        TotalDamageTaken          = TotalDamageTaken     - DmOnlyTaken    + ActTickTaken,
        TotalAvoidableDamageTaken = TotalAvoidableDamageTaken,
        DamageByAbility      = MergeRows(DamageByAbility,      ActDamageByAbility),
        HealingByAbility     = MergeRows(HealingByAbility,     ActHealingByAbility),
        DamageTakenByAbility = MergeRows(DamageTakenByAbility, ActDamageTakenByAbility),
        DamageEvents  = SwapEvents(DamageEvents,  DmOnlyDamageEvents,  ActDamageEvents),
        HealingEvents = SwapEvents(HealingEvents, DmOnlyHealingEvents, ActHealingEvents),
    };

    private static Dictionary<uint, AbilityStats> MergeRows(Dictionary<uint, AbilityStats> rows, Dictionary<uint, AbilityStats> act)
    {
        var d = new Dictionary<uint, AbilityStats>(rows.Count + act.Count);
        foreach (var (k, v) in rows) if (!v.DmOnly) d[k] = v;
        foreach (var (k, v) in act) d[k] = v;
        return d;
    }

    private static List<(long TickMs, long Amount)> SwapEvents(
        List<(long TickMs, long Amount)> all, List<(long TickMs, long Amount)> remove, List<(long TickMs, long Amount)> add)
    {
        var drop = new Dictionary<(long, long), int>();
        foreach (var e in remove) drop[e] = drop.GetValueOrDefault(e) + 1;
        var list = new List<(long TickMs, long Amount)>(all.Count + add.Count);
        foreach (var e in all)
        {
            if (drop.TryGetValue(e, out var n) && n > 0) { drop[e] = n - 1; continue; }
            list.Add(e);
        }
        list.AddRange(add);
        list.Sort((a, b) => a.TickMs.CompareTo(b.TickMs));
        return list;
    }

    // ── Computed ──────────────────────────────────────────────────────────────
    public string DisplayName(bool showServer, bool initialsOnly)
    {
        var name = initialsOnly ? Initials(Name) : Name;
        return showServer && !string.IsNullOrEmpty(World) ? $"{name}@{World}" : name;
    }

    private static string Initials(string fullName)
    {
        var parts = fullName.Split(' ');
        if (parts.Length >= 2)
            return $"{parts[0][0]}.{parts[1][0]}.";
        return fullName.Length > 0 ? $"{fullName[0]}." : fullName;
    }

    public double GetDps(double durationSeconds)
        => durationSeconds > 0 ? TotalDamageDealt / durationSeconds : 0;

    public double GetHps(double durationSeconds)
        => durationSeconds > 0 ? TotalHealingDone / durationSeconds : 0;

    public long GetValue(MeterType type, double durationSeconds) => type switch
    {
        MeterType.DamageDealt          => TotalDamageDealt,
        MeterType.DPS                  => (long)GetDps(durationSeconds),
        MeterType.HealingDone          => TotalHealingDone,
        MeterType.HPS                  => (long)GetHps(durationSeconds),
        MeterType.Overhealing          => TotalOverhealingDone,
        MeterType.DamageTaken          => TotalDamageTaken,
        MeterType.AvoidableDamageTaken => TotalAvoidableDamageTaken,
        _                              => 0
    };
}

// ── Session ───────────────────────────────────────────────────────────────────

/// <summary>One combat encounter (start → end).</summary>
[Serializable]
public class CombatSession
{
    public string    Id        { get; set; } = "";
    public string    ZoneName  { get; set; } = "Unknown Zone";
    public DateTime  StartTime { get; set; } = DateTime.UtcNow;
    public DateTime? EndTime   { get; set; }
    public bool      IsSaved   { get; set; }
    public bool      IsSummary { get; set; }
    public int       PullCount { get; set; } // > 0 means this is an aggregated instance summary
    public bool      IsWipe    { get; set; }
    /// Recorded with both crediting methods (0.4.0+). Older sessions only have
    /// the DamageMeter view and show it in both modes.
    public bool      HasActLedger { get; set; }
    /// Healing recorded in ACT's terms too (0.4.6+); earlier ACT views use our healing.
    public bool      HasActHealLedger { get; set; }
    /// Summaries only: summed in-combat time of the merged pulls. The wall-clock
    /// span of a summary includes walking between packs, which would dilute DPS.
    public double    ActiveSeconds { get; set; }
    /// First and last damage involving the party (dealt or taken, DoT ticks
    /// included). The fight's duration runs between these, as ACT's encounter
    /// does — heals, HoT ticks and the out-of-combat grace never stretch it.
    public DateTime? FirstHitTime  { get; set; }
    public DateTime? LastHitTime   { get; set; }

    public Dictionary<uint, CombatantData> Combatants { get; set; } = new();
    public List<DeathRecord>               Deaths     { get; set; } = new();

    [Newtonsoft.Json.JsonIgnore]
    public bool IsActive => EndTime == null;

    /// Bumped on every recorded event; invalidates the cached ACT projection.
    [Newtonsoft.Json.JsonIgnore]
    public int Version { get; set; }

    [Newtonsoft.Json.JsonIgnore] private CombatSession? _actView;
    [Newtonsoft.Json.JsonIgnore] private int _actViewVersion = -1;

    /// <summary>This fight in the given crediting mode. DamageMeter mode (and any
    /// session recorded before 0.4.0) is the session itself.</summary>
    public CombatSession ForMode(DataMode mode)
    {
        if (mode == DataMode.DamageMeter || !HasActLedger) return this;
        if (_actView != null && _actViewVersion == Version) return _actView;
        _actView = new CombatSession
        {
            Id = Id, ZoneName = ZoneName, StartTime = StartTime, EndTime = EndTime, IsSaved = IsSaved,
            IsSummary = IsSummary, PullCount = PullCount, IsWipe = IsWipe, ActiveSeconds = ActiveSeconds,
            FirstHitTime = FirstHitTime, LastHitTime = LastHitTime, HasActLedger = true,
            HasActHealLedger = HasActHealLedger, Deaths = Deaths,
            Combatants = Combatants.ToDictionary(kv => kv.Key, kv => kv.Value.ForAct(HasActHealLedger)),
        };
        _actViewVersion = Version;
        return _actView;
    }

    [Newtonsoft.Json.JsonIgnore]
    public double DurationSeconds
    {
        get
        {
            if (IsSummary && ActiveSeconds > 0) return ActiveSeconds;
            if (FirstHitTime is { } first)
            {
                var last = IsActive ? DateTime.UtcNow : (LastHitTime ?? EndTime ?? first);
                return Math.Max(1.0, (last - first).TotalSeconds);
            }
            // Sessions from before 0.3.3 have no hit times.
            return (EndTime ?? DateTime.UtcNow).Subtract(StartTime).TotalSeconds;
        }
    }

    public string FormattedDuration
    {
        get
        {
            var s = (int)DurationSeconds;
            return $"{s / 60}:{s % 60:D2}";
        }
    }

    public long GetTotal(MeterType type)
        => Combatants.Values.Sum(c => c.GetValue(type, DurationSeconds));

    /// <summary>Returns combatants of all types sorted descending by value.</summary>
    public List<CombatantData> GetSortedCombatants(MeterType type)
    {
        var dur = DurationSeconds;
        return Combatants.Values
            .OrderByDescending(c => c.GetValue(type, dur))
            .ToList();
    }

    /// <summary>Returns combatants filtered to one type, sorted descending.</summary>
    public List<CombatantData> GetSortedByType(MeterType type, CombatantType ctype)
    {
        var dur = DurationSeconds;
        return Combatants.Values
            .Where(c => c.Type == ctype)
            .OrderByDescending(c => c.GetValue(type, dur))
            .ToList();
    }

    public static string MakeId(string zoneName, DateTime dt)
        => $"{Sanitize(zoneName)}_{dt:yyyy-MM-dd_HH-mm-ss}";

    private static string Sanitize(string name)
        => string.Concat(name.Where(c => char.IsLetterOrDigit(c) || c == '_')).Replace(" ", "_");
}

// ── Deaths ────────────────────────────────────────────────────────────────────

/// <summary>One thing that happened to a player shortly before they died.</summary>
[Serializable]
public class DeathEvent
{
    public double SecondsBefore { get; set; }
    public string Source        { get; set; } = "";
    public string Ability       { get; set; } = "";
    public long   Amount        { get; set; }
    public bool   Heal          { get; set; }
    public bool   Crit          { get; set; }
    /// Target HP % right after this event landed.
    public int    HpPercent     { get; set; }
}

[Serializable]
public class DeathRecord
{
    public long   TickMs     { get; set; }   // ms since session start
    public uint   EntityId   { get; set; }
    public string Name       { get; set; } = "";
    public byte   ClassJobId { get; set; }
    /// "Ability · Source" of the last damage taken, or "" if none was seen.
    public string Killer     { get; set; } = "";
    public List<DeathEvent> Events { get; set; } = new();
}

// ── Store ─────────────────────────────────────────────────────────────────────

[Serializable]
public class SessionStore
{
    public List<CombatSession> TempSessions  { get; set; } = new();
    public List<CombatSession> SavedSessions { get; set; } = new();
}

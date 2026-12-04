using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

using Newtonsoft.Json;

namespace DamageMeter.Act;

// Port of FFXIV_ACT_Plugin.Resource.Definitions (FFXIV_ACT_Plugin 3.0.3.7): the
// ability / status definition model ACT uses for its DoT, HoT and buff maths, and
// its JSON reader. The JSON files under Act/Definitions are ACT's own, copied
// unmodified from the 3.0.3.7 resource assembly, so both programs work from the
// same numbers. Update them together with the ACT plugin version.

public enum ActActionCategory
{
    Unknown, AutoAttack, Spell, Weaponskill, Ability, Item, DoL_Ability, DoH_Ability,
    Event, LimitBreak, System, Artillery, Mount, Special, ItemManipulation, AdrenalineRush,
}

public enum ActDamageType
{
    Unknown, Slashing, Piercing, Blunt, Shot, Magic, Breath, Physical, LimitBreak,
}

public sealed class ActDamageEntry
{
    public uint  Potency     { get; set; }
    public uint? Combo       { get; set; }
    public byte? TargetIndex { get; set; }
}

public sealed class ActHealEntry
{
    public uint  Potency     { get; set; }
    public byte? TargetIndex { get; set; }
}

public sealed class ActAction
{
    public uint             Id     { get; set; }
    public string           Name   { get; set; } = "";
    public ActDamageEntry[] Damage { get; set; } = Array.Empty<ActDamageEntry>();
    public ActHealEntry[]   Heal   { get; set; } = Array.Empty<ActHealEntry>();

    public bool IsDamage => Damage.Length > 0;
    public bool IsHeal   => Heal.Length > 0;

    public uint GetHealPotency(int targetIndex)
    {
        var exact = Heal.FirstOrDefault(x => x.TargetIndex == targetIndex);
        if (exact != null) return exact.Potency;
        return Heal.FirstOrDefault(x => !x.TargetIndex.HasValue)?.Potency ?? 0;
    }

    public uint GetDamagePotency(int targetIndex, bool isCombo)
    {
        var exact = Damage.FirstOrDefault(x => x.TargetIndex == targetIndex);
        if (exact != null) return exact.Potency;
        var entry = Damage.FirstOrDefault(x => !x.TargetIndex.HasValue);
        if (isCombo && entry?.Combo != null) return entry.Combo.Value;
        return entry?.Potency ?? 0;
    }
}

public sealed class ActTimeProc
{
    public enum TickType { DoT = 1, HoT, GroundDamage, GroundHeal }

    public TickType      Type       { get; set; }
    public uint          Potency    { get; set; }
    public ActDamageType DamageType { get; set; }
    public byte          MaxTicks   { get; set; }
}

public sealed class ActPotency
{
    public enum EffectType
    {
        DamageAddPotency = 1, DamageDoneMultiplier, PotencyMultiplier,
        DamageReceivedMultiplier, HealDoneMultiplier, HealReceiveMultiplier,
    }

    public EffectType        Type                  { get; set; }
    public int               Amount                { get; set; }
    public byte?             AmountByte            { get; set; }
    public bool              IsStacked             { get; set; }
    public string?           LimitTo               { get; set; }
    [JsonIgnore]
    public uint[]            LimitToActionIds      { get; set; } = Array.Empty<uint>();
    public ActDamageType     LimitToDamageType     { get; set; }
    public ActActionCategory LimitToActionCategory { get; set; }
    public uint?             LimitToZoneId         { get; set; }
}

public sealed class ActMultiplier
{
    public enum MultiplierType { CriticalHit = 1, DirectHit, CriticalReceived }

    public MultiplierType Type             { get; set; }
    public uint           Amount           { get; set; }
    public string?        LimitTo          { get; set; }
    [JsonIgnore]
    public uint[]         LimitToActionIds { get; set; } = Array.Empty<uint>();
}

public sealed class ActReactiveProc
{
    public enum ReactiveProcType { DamageOnDamageReceived = 1, HealOnDamageDealt, HealOnDamageReceived, HealOnHealCast }

    public ReactiveProcType Type   { get; set; }
    public uint?            amount { get; set; }
}

public sealed class ActStatusDefinition
{
    public uint            Id             { get; set; }
    public string          Name           { get; set; } = "";
    public ActPotency[]    PotencyEffects { get; set; } = Array.Empty<ActPotency>();
    public ActTimeProc?    TimeProc       { get; set; }
    public ActMultiplier[] Multipliers    { get; set; } = Array.Empty<ActMultiplier>();
    public ActReactiveProc? ReactiveProc  { get; set; }
}

/// <summary>ACT's DefinitionRepository: every job file merged into one action
/// table and one status table, then the "LimitTo" ability names resolved to ids.</summary>
public sealed class ActDefinitions
{
    private const string ResourcePrefix = "DamageMeter.Act.Definitions.";

    public Dictionary<uint, ActAction>           Actions  { get; } = new();
    public Dictionary<uint, ActStatusDefinition> Statuses { get; } = new();

    public ActAction?           Action(uint id) => Actions.TryGetValue(id, out var a) ? a : null;
    public ActStatusDefinition? Status(uint id) => Statuses.TryGetValue(id, out var s) ? s : null;

    public uint[] StatusIdsByReactiveProc(ActReactiveProc.ReactiveProcType type)
        => Statuses.Where(kv => kv.Value.ReactiveProc?.Type == type).Select(kv => kv.Key).ToArray();

    public static ActDefinitions LoadEmbedded()
    {
        var defs = new ActDefinitions();
        var asm  = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames()
                     .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
                     .OrderBy(n => n, StringComparer.Ordinal))
        {
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var job = JsonConvert.DeserializeObject<JobDefinition>(reader.ReadToEnd())
                      ?? throw new InvalidDataException($"Empty definition file {name}");
            foreach (var a in job.actions.Values)
                if (!defs.Actions.TryAdd(a.Id, a))
                    throw new InvalidDataException($"Action {a.Id:X} defined twice ({job.job}).");
            foreach (var s in job.statuseffects.Values)
                if (!defs.Statuses.TryAdd(s.Id, s))
                    throw new InvalidDataException($"Status {s.Id:X} defined twice ({job.job}).");
        }
        defs.ResolveLimitTo();
        return defs;
    }

    private void ResolveLimitTo()
    {
        uint[] Resolve(string? names) => string.IsNullOrWhiteSpace(names)
            ? Array.Empty<uint>()
            : names.Split(',')
                   .SelectMany(n => Actions.Where(a => a.Value.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).Select(a => a.Key))
                   .ToArray();
        foreach (var p in Statuses.Values.SelectMany(s => s.PotencyEffects)) p.LimitToActionIds = Resolve(p.LimitTo);
        foreach (var m in Statuses.Values.SelectMany(s => s.Multipliers))    m.LimitToActionIds = Resolve(m.LimitTo);
    }

    // ── JSON shape (ACT's JobDefinition + its two custom converters) ──────────
    private sealed class JobDefinition
    {
        public string job { get; set; } = "";

        [JsonConverter(typeof(ActionListConverter))]
        public Dictionary<uint, ActAction> actions { get; set; } = new();

        [JsonConverter(typeof(StatusListConverter))]
        public Dictionary<uint, ActStatusDefinition> statuseffects { get; set; } = new();
    }

    // { "3F09" : "keen edge", "damage": [ ... ], "heal": [ ... ] }
    private sealed class ActionListConverter : JsonConverter
    {
        public override bool CanWrite => false;
        public override bool CanConvert(Type t) => t == typeof(Dictionary<uint, ActAction>);

        public override object ReadJson(JsonReader reader, Type t, object? existing, JsonSerializer serializer)
        {
            var dict = new Dictionary<uint, ActAction>();
            if (reader.TokenType == JsonToken.StartArray) reader.Read();
            while (reader.TokenType == JsonToken.StartObject)
            {
                reader.Read();
                if (!uint.TryParse(reader.Value?.ToString(), NumberStyles.HexNumber, null, out var id))
                    throw new JsonSerializationException("Cannot read action id.");
                var action = new ActAction { Id = id, Name = reader.ReadAsString() ?? "" };
                reader.Read();
                if (reader.Value?.ToString() == "damage")
                {
                    reader.Read();
                    action.Damage = serializer.Deserialize<ActDamageEntry[]>(reader) ?? Array.Empty<ActDamageEntry>();
                    reader.Read();
                }
                if (reader.Value?.ToString() == "heal")
                {
                    reader.Read();
                    action.Heal = serializer.Deserialize<ActHealEntry[]>(reader) ?? Array.Empty<ActHealEntry>();
                    reader.Read();
                }
                if (reader.TokenType != JsonToken.EndObject)
                    throw new JsonSerializationException($"Unexpected {reader.TokenType} in action {id:X}.");
                reader.Read();
                dict[action.Id] = action;
            }
            return dict;
        }

        public override void WriteJson(JsonWriter w, object? v, JsonSerializer s) => throw new NotSupportedException();
    }

    // { "727" : "no mercy", "potency": [...], "timeproc": {...}, "multiplier": [...], ... }
    private sealed class StatusListConverter : JsonConverter
    {
        public override bool CanWrite => false;
        public override bool CanConvert(Type t) => t == typeof(Dictionary<uint, ActStatusDefinition>);

        public override object ReadJson(JsonReader reader, Type t, object? existing, JsonSerializer serializer)
        {
            var dict = new Dictionary<uint, ActStatusDefinition>();
            if (reader.TokenType == JsonToken.StartArray) reader.Read();
            while (reader.TokenType == JsonToken.StartObject)
            {
                reader.Read();
                if (!uint.TryParse(reader.Value?.ToString(), NumberStyles.HexNumber, null, out var id))
                    throw new JsonSerializationException("Cannot read status id.");
                var status = new ActStatusDefinition { Id = id, Name = reader.ReadAsString() ?? "" };
                reader.Read();
                while (reader.TokenType != JsonToken.EndObject)
                {
                    var prop = reader.Value?.ToString();
                    reader.Read();
                    switch (prop)
                    {
                        case "potency":      status.PotencyEffects = serializer.Deserialize<ActPotency[]>(reader) ?? Array.Empty<ActPotency>(); break;
                        case "timeproc":     status.TimeProc       = serializer.Deserialize<ActTimeProc>(reader); break;
                        case "multiplier":   status.Multipliers    = serializer.Deserialize<ActMultiplier[]>(reader) ?? Array.Empty<ActMultiplier>(); break;
                        case "reactiveproc": status.ReactiveProc   = serializer.Deserialize<ActReactiveProc>(reader); break;
                        default:             reader.Skip(); break;   // damageshield etc. — not used for damage
                    }
                    reader.Read();
                }
                reader.Read();
                dict[status.Id] = status;
            }
            return dict;
        }

        public override void WriteJson(JsonWriter w, object? v, JsonSerializer s) => throw new NotSupportedException();
    }
}

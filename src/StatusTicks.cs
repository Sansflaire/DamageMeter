using System;
using System.Collections.Generic;

using Dalamud.Game;
using Dalamud.Plugin.Services;

namespace DamageMeter;

/// <summary>
/// Classifies Status rows as damage-over-time / heal-over-time and supplies a
/// per-tick potency weight. Only used to SPLIT a combined server tick
/// (ActorControl 0x17 with status id 0) between the DoTs/HoTs on the target —
/// the total credited always equals the amount the server sent.
///
/// Classification reads the English Status description, same approach as the
/// EorzeaCore meter: every DoT says "damage over time", every HoT says "HP over
/// time" or "regenerating HP". The potency table is keyed by the English status
/// name (locale-independent because we always read the English sheet).
/// Unlisted statuses fall back to <see cref="DefaultPotency"/>; the split is
/// still exact in total, only the share between unlisted statuses is even.
/// </summary>
internal sealed class StatusTicks
{
    public enum TickKind : byte { None = 0, Dot = 1, Hot = 2 }

    private const float DefaultPotency = 50f;

    // Per-tick potencies (Dawntrail values where known). Matching is on the
    // English Status name, case-insensitive.
    private static readonly Dictionary<string, float> TickPotency = new(StringComparer.OrdinalIgnoreCase)
    {
        // Healers — DoTs
        ["Dia"]                   = 75f,
        ["Aero"]                  = 30f,
        ["Aero II"]               = 50f,
        ["Biolysis"]              = 75f,
        ["Bio"]                   = 20f,
        ["Bio II"]                = 40f,
        ["Miasma"]                = 20f,
        ["Combust III"]           = 70f,
        ["Combust II"]            = 60f,
        ["Combust"]               = 40f,
        ["Eukrasian Dosis III"]   = 75f,
        ["Eukrasian Dosis II"]    = 60f,
        ["Eukrasian Dosis"]       = 40f,
        ["Eukrasian Dyskrasia"]   = 40f,
        // Casters / ranged / melee — DoTs
        ["High Thunder"]          = 60f,
        ["High Thunder II"]       = 40f,
        ["Thunder III"]           = 50f,
        ["Thunder IV"]            = 35f,
        ["Thunder II"]            = 30f,
        ["Thunder"]               = 35f,
        ["Stormbite"]             = 25f,
        ["Caustic Bite"]          = 20f,
        ["Windbite"]              = 15f,
        ["Venomous Bite"]         = 15f,
        ["Higanbana"]             = 50f,
        ["Chaotic Spring"]        = 45f,
        ["Chaos Thrust"]          = 40f,
        ["Bioblaster"]            = 50f,
        ["Sonic Break"]           = 60f,
        ["Bow Shock"]             = 60f,
        ["Circle of Scorn"]       = 30f,
        // HoTs
        ["Regen"]                 = 250f,
        ["Medica II"]             = 150f,
        ["Medica III"]            = 175f,
        ["Aspected Benefic"]      = 250f,
        ["Aspected Helios"]       = 150f,
        ["Helios Conjunction"]    = 175f,
        ["Wheel of Fortune"]      = 100f,
        ["Opposition"]            = 100f,
        ["Whispering Dawn"]       = 80f,
        ["Angel's Whisper"]       = 80f,
        ["Physis"]                = 100f,
        ["Physis II"]             = 130f,
        ["Kerakeia"]              = 100f,
        ["Aurora"]                = 200f,
        ["Knight's Resolve"]      = 250f,
        ["Crest of Time Returned"]= 50f,
        ["Everlasting Flight"]    = 100f,
    };

    private readonly IDataManager _data;
    private readonly IPluginLog   _log;
    private readonly Dictionary<uint, (TickKind Kind, float Potency)> _classified = new();
    private readonly Dictionary<uint, string> _names = new();

    public StatusTicks(IDataManager data, IPluginLog log)
    {
        _data = data;
        _log  = log;
    }

    /// <summary>Per-tick weight of <paramref name="statusId"/> when it matches
    /// the tick's kind, otherwise 0 (not a candidate for this tick).</summary>
    public float Weight(uint statusId, bool heal)
    {
        var (kind, potency) = Classify(statusId);
        return kind == (heal ? TickKind.Hot : TickKind.Dot) ? potency : 0f;
    }

    public float Potency(uint statusId) => Classify(statusId).Potency;

    public string Name(uint statusId)
    {
        if (statusId == 0) return "";
        if (_names.TryGetValue(statusId, out var cached)) return cached;
        string name = $"Status #{statusId}";
        try
        {
            var row = _data.GetExcelSheet<Lumina.Excel.Sheets.Status>()?.GetRowOrDefault(statusId);
            var n   = row?.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(n)) name = n;
        }
        catch (Exception ex) { _log.Debug($"DamageMeter: status name {statusId} — {ex.Message}"); }
        _names[statusId] = name;
        return name;
    }

    private (TickKind Kind, float Potency) Classify(uint statusId)
    {
        if (_classified.TryGetValue(statusId, out var hit)) return hit;
        var result = (TickKind.None, 0f);
        try
        {
            var row = _data.GetExcelSheet<Lumina.Excel.Sheets.Status>(ClientLanguage.English)?.GetRowOrDefault(statusId);
            if (row != null)
            {
                var desc = row.Value.Description.ExtractText();
                var kind =
                    desc.Contains("damage over time", StringComparison.OrdinalIgnoreCase) ? TickKind.Dot :
                    desc.Contains("HP over time", StringComparison.OrdinalIgnoreCase)
                        || desc.Contains("regenerating HP", StringComparison.OrdinalIgnoreCase) ? TickKind.Hot :
                    TickKind.None;
                if (kind != TickKind.None)
                    result = (kind, TickPotency.GetValueOrDefault(row.Value.Name.ExtractText(), DefaultPotency));
            }
        }
        catch (Exception ex) { _log.Debug($"DamageMeter: status classify {statusId} — {ex.Message}"); }
        _classified[statusId] = result;
        return result;
    }
}

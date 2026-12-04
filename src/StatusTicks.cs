using System;
using System.Collections.Generic;

using Dalamud.Game;
using Dalamud.Plugin.Services;

namespace DamageMeter;

/// <summary>
/// Classifies Status rows as damage-over-time / heal-over-time and supplies the
/// per-tick potency. Used to SPLIT a combined server tick (status id 0) between
/// the DoTs/HoTs on the target — the total credited always equals the amount the
/// server sent.
///
/// Potencies come from the FFXIV_ACT_Plugin definitions bundled for ACT mode
/// (Act/Definitions, <see cref="Act.ActDefinitions"/>), so both modes use the same
/// numbers ACT does.
/// Statuses missing there fall back to the English description ("damage over
/// time" / "HP over time" / "regenerating HP") with <see cref="DefaultPotency"/>.
/// </summary>
internal sealed class StatusTicks
{
    public enum TickKind : byte { None = 0, Dot = 1, Hot = 2 }

    private const float DefaultPotency = 50f;

    private readonly IDataManager _data;
    private readonly IPluginLog   _log;
    private readonly Act.ActDefinitions? _defs;
    private readonly Dictionary<uint, (TickKind Kind, float Potency)> _classified = new();
    private readonly Dictionary<uint, string> _names = new();

    public StatusTicks(IDataManager data, IPluginLog log, Act.ActDefinitions? defs)
    {
        _data = data;
        _log  = log;
        _defs = defs;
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
        (TickKind, float) result = (TickKind.None, 0f);
        if (_defs?.Status(statusId)?.TimeProc is { } tp && tp.Potency > 0)
        {
            var kind = tp.Type is Act.ActTimeProc.TickType.HoT or Act.ActTimeProc.TickType.GroundHeal ? TickKind.Hot : TickKind.Dot;
            result = (kind, tp.Potency);
        }
        else
        {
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
                    if (kind != TickKind.None) result = (kind, DefaultPotency);
                }
            }
            catch (Exception ex) { _log.Debug($"DamageMeter: status classify {statusId} — {ex.Message}"); }
        }
        _classified[statusId] = result;
        return result;
    }
}

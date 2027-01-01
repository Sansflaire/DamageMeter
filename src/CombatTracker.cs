using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.DutyState;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Network;

using Newtonsoft.Json;

using DamageMeter.Act;

namespace DamageMeter;

/// <summary>
/// Core combat-tracking service.
/// Hooks ReceiveActionEffect (direct hits and heals) and HandleActorControlPacket
/// (the server's real DoT/HoT ticks), manages session lifecycle, categorises
/// combatants (party / friendly / enemy), tracks per-ability breakdowns and
/// records party deaths with a short recap of what led to each one.
/// </summary>
public sealed class CombatTracker : IDisposable
{
    // ── ActionEffect hook ─────────────────────────────────────────────────────
    //
    // Raw ActionEffect entry — 8 bytes per effect.
    // Ground-truthed against FFXIVClientStructs.FFXIV.Client.Game.Character.ActionEffectHandler.Effect,
    // ravahn/FFXIV_ACT_Plugin DamageEffectEntry/HealEffectEntry, and perchbirdd/DamageInfoPlugin
    // (all three agree on byte layout):
    //   [0] Type   = EffectKind below
    //   [1] Param0 = bit 0x20 = Critical (Damage), bit 0x40 = DirectHit (Damage)
    //   [2] Param1 = low nibble = AttackType, high nibble = ElementType (Damage)
    //                bit 0x20 = Critical (Heal — yes, Heal's crit bit is at a different byte)
    //   [3] Param2 = combo amount / positional bonus
    //   [4] Param3 = high word multiplier for extended values (added when Param4 & 0x40)
    //   [5] Param4 = bit 0x40 = "extend value with Param3 << 16", bit 0x80 = SourceEntry
    //   [6] Value low byte ┐
    //   [7] Value high byte┘  ushort at offset 6
    //
    // Extended damage formula: damage = Value + ((Param4 & 0x40) != 0 ? Param3 * 65536 : 0).
    //
    // SourceEntry (Param4 & 0x80): the effect lands on the CASTER, not the target.
    //   Damage + SourceEntry = the target retaliated (Vengeance-style reflect):
    //                          dealt BY the target TO the caster.
    //   Heal   + SourceEntry = the caster healed itself off the action
    //                          (Holy Spirit, Bloodwhetting, …): healer and
    //                          recipient are both the caster.

    private const int EffectSize       = 8;
    private const int EffectsPerTarget = 8;

    // EffectKind byte values are authoritative from FFXIVClientStructs / Ravahn / perchbirdd.
    // See RESEARCH.md §1.5 and BROKEN.md #4 for the history of this table.
    private enum EffectKind : byte
    {
        Nothing                   = 0,
        Miss                      = 1,
        FullResist                = 2,
        Damage                    = 3,
        Heal                      = 4,
        BlockedDamage             = 5,
        ParriedDamage             = 6,
        Invulnerable              = 7,
        NoEffectText              = 8,
        MpLoss                    = 10,
        MpGain                    = 11,
        TpLoss                    = 12,
        TpGain                    = 13,
        ApplyStatusEffectTarget   = 14,
        ApplyStatusEffectSource   = 15,
        RecoveredFromStatusEffect = 16,
        LoseStatusEffectTarget    = 17,
        LoseStatusEffectSource    = 18,
        StatusNoEffect            = 20,
        Knockback                 = 33,
        Mount                     = 40,
        VFX                       = 59,
        JobGauge                  = 61,
    }

    private unsafe delegate void ReceiveActionEffectDelegate(
        uint                               casterEntityId,
        Character*                         casterPtr,
        Vector3*                           targetPos,
        ActionEffectHandler.Header*        header,
        ActionEffectHandler.TargetEffects* effects,
        GameObjectId*                      targetEntityIds);

    private Hook<ReceiveActionEffectDelegate>? _hook;

    // ── ActorControl hook (real DoT / HoT ticks, deaths) ──────────────────────
    //
    // Every periodic tick the server applies arrives as an ActorControl packet
    // on the TARGET entity:
    //   category 0x605 = DoT tick, 0x604 = HoT tick
    //   arg1 = status id (0 = the server summed several DoTs/HoTs into one tick)
    //   arg2 = amount
    //   arg3 = source entity id
    // Layout confirmed by two independent current parsers that agree:
    // Machina's Server_ActorControlCategory (HoT = 1540, DoT = 1541) feeding
    // ACT's line-24 "DoTHoT" events (param1 buff, param2 amount, param3 source),
    // and the NativeMeters Dalamud plugin hooking this same client function.
    // The EorzeaCore meter reads category 0x17 with arg2 = 3/4 instead — that
    // is the old Sapphire-era HPFloatingText layout; see RESEARCH.md §1.7.
    // Category 0x6 is a death notice for entityId.
    // BROKEN.md #9 covers why the plugin spent months simulating ticks instead.
    private delegate void ActorControlDelegate(
        uint entityId, uint category,
        uint arg1, uint arg2, uint arg3, uint arg4,
        uint arg5, uint arg6, uint arg7, uint arg8,
        ulong targetId, byte isRecorded);

    private Hook<ActorControlDelegate>? _actorControlHook;
    private const uint ActorControlDeath = 0x6;
    private const uint ActorControlHoT   = 0x604;
    private const uint ActorControlDoT   = 0x605;

    /// Null when the ActorControl hook installed; otherwise why it didn't.
    public string? TickHookError { get; private set; }

    // ── UseAction hook (captures every button press by anyone, including local) ─
    private unsafe delegate bool UseActionDelegate(
        ActionManager*                  thisPtr,
        ActionType                      actionType,
        uint                            actionId,
        ulong                           targetId,
        uint                            extraParam,
        ActionManager.UseActionMode     mode,
        uint                            comboRouteId,
        bool*                           outOptAreaTargeted);

    private Hook<UseActionDelegate>? _useActionHook;

    // ── Services ──────────────────────────────────────────────────────────────
    private readonly IPluginLog   _log;
    private readonly ICondition   _condition;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;
    private readonly IFramework   _framework;
    private readonly IDataManager _dataManager;
    private readonly IPartyList   _partyList;
    private readonly IChatGui     _chatGui;
    private readonly IDutyState   _dutyState;

    // ── State ─────────────────────────────────────────────────────────────────
    private readonly Configuration _config;
    private readonly string        _storePath;
    private readonly CombatLog     _combatLog;
    private readonly StatusTicks   _statusTicks;

    // ACT-compatible crediting (Act/ActEngine.cs). Runs alongside our own for
    // every fight so either view can be shown; null if the definitions failed to load.
    private readonly ActDefinitions? _actDefs;
    private readonly ActEngine?      _act;
    private readonly Dictionary<uint, ActActionCategory> _actCategoryCache = new();
    private readonly List<(DateTime At, uint Target, long Amount, uint Source, bool Heal, uint Hp, uint MaxHp)> _actTickQueue = new();
    private long _nextActPollMs;
    private long _nextActDebugMs;
    // /debug/act is served from the HTTP thread; the engine's collections belong to
    // the game thread, so the JSON is built here once a second and only read there.
    private volatile string _actDebugJson = "{\"available\":false}";
    public string? ActError { get; }

    // Instance summary tracking: record time when we enter a new zone so we can
    // collect all sessions recorded there and merge them on zone exit.
    private DateTime _instanceEnterTime = DateTime.UtcNow;

    // Lumina name caches
    private readonly Dictionary<uint, string> _actionNames = new();
    private readonly Dictionary<uint, string> _itemNames   = new();

    // ── Ability id namespaces ─────────────────────────────────────────────────
    // Real action ids are < 0x40000. Everything that isn't a plain action gets
    // its own high range so it can never collide with one in a per-ability map.
    private const uint StatusAbilityBase    = 0x2000_0000; // + status id — DoT/HoT tick rows (both modes)
    private const uint DmSplitAbilityBase   = 0x2400_0000; // + status id — our split of a combined tick (DamageMeter mode)
    private const uint ActStatusAbilityBase = 0x2800_0000; // + status id — ACT's estimate of a combined tick (ACT mode)
    private const uint ItemAbilityBase      = 0x4000_0000; // + item id   — potions, etc.
    private const uint RetaliationAbilityId = 0xFFFF_FFF0; // reflected damage (SourceEntry)

    // Header.ActionType for an item use (ActionType.Item in ClientStructs).
    private const byte HeaderActionTypeItem = 2;

    // ── Limit Break pseudo-combatant ──────────────────────────────────────────
    // Limit Break actions (ActionCategory == 8 in Lumina) are attributed to a
    // single shared "Limit Break" pseudo-combatant rather than the player who
    // pressed the button — the user's call. EntityId sentinel chosen above all
    // real game IDs to avoid collisions.
    private const uint LimitBreakEntityId = 0xFFFF_FFFA;

    // Action ID → IsLimitBreak cache; Lumina lookup is too expensive to do per hit.
    private readonly Dictionary<uint, bool> _limitBreakCache = new();

    // FFXIV uses 0xE0000000 as the "no owner" / "no target" / "no source" sentinel.
    private const uint NoOwnerSentinel = 0xE0000000;

    // BattleNpcSubKind values (Dalamud ships the enum undocumented).
    private const int NpcKindPet            = 2;
    private const int NpcKindChocobo        = 3;
    private const int NpcKindNpcPartyMember = 9; // Duty Support / Trust

    // ── Fight-end detection ───────────────────────────────────────────────────
    // A pull ends when nobody in the party has been in combat for this long.
    // The local InCombat flag alone dropped mid-pull whenever the local player
    // died, splitting one fight into two sessions.
    private const double OutOfCombatGraceSeconds = 2.5;
    // Hard stop when the local player is out of combat and nothing has
    // happened for this long, even if a party member's flag is stuck.
    private const double IdleTimeoutSeconds = 30.0;
    private DateTime  _lastActivityUtc;
    private DateTime? _outOfCombatSinceUtc;

    // ── Combined-tick split ───────────────────────────────────────────────────
    // Each player's damage per potency point, measured from their own direct
    // hits (crit/DH normalised out), plus their observed crit/DH rates. A
    // combined tick is split by each DoT's expected tick:
    //     tick potency × damage-per-potency × expected crit/DH multiplier
    // which is what ACT simulates per DoT — except here the parts are scaled
    // to sum to the real server amount. Kept across pulls (stats don't change
    // mid-instance); reset on zone change because level sync can.
    private sealed class Calibration
    {
        public double PerPotencySum;
        public int    Samples;
        public int    Hits, Crits, DirectHits;
        public double PerPotency => Samples > 0 ? PerPotencySum / Samples : 0;
        public double ExpectedMultiplier =>
            Hits == 0 ? 1.0
            : (1 + (double)Crits / Hits * (CritMultiplier - 1)) * (1 + (double)DirectHits / Hits * (DirectHitMultiplier - 1));
    }
    private readonly Dictionary<uint, Calibration> _calibration = new();
    // Approximate at endgame stats; only the ratio between players matters and
    // the same constant is divided out and multiplied back in.
    private const double CritMultiplier      = 1.55;
    private const double DirectHitMultiplier = 1.25;

    // ── Death recap ───────────────────────────────────────────────────────────
    private const int    RecapEventsKept   = 16;
    private const double RecapWindowSeconds = 12.0;
    private sealed class RecapEntry
    {
        public DateTime Time;
        public string   Source  = "";
        public string   Ability = "";
        public long     Amount;
        public bool     Heal;
        public bool     Crit;
        public int      HpPercent;
    }
    private readonly Dictionary<uint, Queue<RecapEntry>> _recap     = new();
    private readonly Dictionary<uint, bool>              _deadState = new();
    private long _nextDeathPollMs;

    public CombatSession? ActiveSession { get; private set; }
    public SessionStore   Store         { get; private set; } = new();

    public event Action<CombatSession>? OnSessionStarted;
    public event Action<CombatSession>? OnSessionEnded;

    // ── Constructor ───────────────────────────────────────────────────────────
    public CombatTracker(
        IGameInteropProvider gameInterop,
        IPluginLog           log,
        ICondition           condition,
        IObjectTable         objectTable,
        IClientState         clientState,
        IFramework           framework,
        IDataManager         dataManager,
        IPartyList           partyList,
        IChatGui             chatGui,
        IDutyState           dutyState,
        Configuration        config,
        string               configDir)
    {
        _log         = log;
        _condition   = condition;
        _objectTable = objectTable;
        _clientState = clientState;
        _framework   = framework;
        _dataManager = dataManager;
        _partyList   = partyList;
        _chatGui     = chatGui;
        _dutyState   = dutyState;
        _config      = config;
        _storePath   = Path.Combine(configDir, "sessions.json");
        _combatLog   = new CombatLog(configDir);
        try
        {
            _actDefs = ActDefinitions.LoadEmbedded();
            _act     = new ActEngine(_actDefs, ActCategory, StatusNameEnglish) { ZoneId = clientState.TerritoryType };
            _act.SimulationCreated += WriteActTrace;
            LoadActTracking(configDir);
            log.Info($"DamageMeter: ACT definitions loaded ({_actDefs.Actions.Count} actions, {_actDefs.Statuses.Count} statuses).");
        }
        catch (Exception ex)
        {
            ActError = ex.Message;
            log.Error($"DamageMeter: ACT-compatible mode unavailable — {ex.Message}");
        }
        _statusTicks = new StatusTicks(dataManager, log, _actDefs);

        LoadStore();

        // Startup sweep: trim combat_logs/ to the newest CombatLogKeep files.
        // Off the load path — the first run after 0.3.1 deletes ~16k files.
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var (files, bytes) = _combatLog.Prune(_config.CombatLogKeep);
                _log.Info($"DamageMeter: combat log cleanup removed {files} file(s), {bytes / 1048576.0:F1} MB " +
                          $"(keeping newest {_config.CombatLogKeep} + saved/).");
            }
            catch (Exception ex) { _log.Warning($"DamageMeter: combat log cleanup failed — {ex.Message}"); }
        });

        unsafe
        {
            var addr = ActionEffectHandler.Addresses.Receive.Value;
            _hook = gameInterop.HookFromAddress<ReceiveActionEffectDelegate>(
                (nint)addr, OnReceiveActionEffect);
            _hook.Enable();

            try
            {
                var useAddr = ActionManager.Addresses.UseAction.Value;
                _useActionHook = gameInterop.HookFromAddress<UseActionDelegate>(
                    (nint)useAddr, OnUseAction);
                _useActionHook.Enable();
            }
            catch (Exception ex)
            {
                _log.Warning($"DamageMeter: UseAction hook failed — {ex.Message}");
            }
        }

        try
        {
            var acAddr = PacketDispatcher.Addresses.HandleActorControlPacket.Value;
            if (acAddr == 0)
            {
                TickHookError = "HandleActorControlPacket signature not found (game update?)";
            }
            else
            {
                _actorControlHook = gameInterop.HookFromAddress<ActorControlDelegate>(
                    (nint)acAddr, OnActorControl);
                _actorControlHook.Enable();
            }
        }
        catch (Exception ex)
        {
            TickHookError = ex.Message;
        }
        if (TickHookError != null)
            _log.Warning($"DamageMeter: DoT/HoT tick hook unavailable — {TickHookError}");

        _framework.Update             += OnFrameworkUpdate;
        _clientState.TerritoryChanged += OnTerritoryChanged;
        _chatGui.ChatMessage          += OnChatMessage;
        _chatGui.LogMessage           += OnLogMessage;
        _dutyState.DutyWiped          += OnDutyWiped;
        _log.Info("DamageMeter: CombatTracker initialized.");
    }

    // ── Framework tick ────────────────────────────────────────────────────────
    private void OnFrameworkUpdate(IFramework fw)
    {
        var now           = DateTime.UtcNow;
        var localInCombat = _condition[ConditionFlag.InCombat];

        try { UpdateAct(now, localInCombat); }
        catch (Exception ex) { LogActError("ACT engine error", ex); }

        if (localInCombat && ActiveSession == null && !IsLoading())
            StartSession();

        if (ActiveSession == null) return;

        if (localInCombat || AnyPartyMemberInCombat())
        {
            _outOfCombatSinceUtc = null;
        }
        else
        {
            _outOfCombatSinceUtc ??= now;
            if ((now - _outOfCombatSinceUtc.Value).TotalSeconds >= OutOfCombatGraceSeconds)
            {
                EndSession();
                return;
            }
        }

        if (!localInCombat && (now - _lastActivityUtc).TotalSeconds >= IdleTimeoutSeconds)
        {
            EndSession();
            return;
        }

        var nowMs = Environment.TickCount64;
        if (nowMs >= _nextDeathPollMs)
        {
            _nextDeathPollMs = nowMs + 200;
            PollDeaths(now);
        }
    }

    private bool AnyPartyMemberInCombat()
    {
        foreach (var m in _partyList)
        {
            if (m?.GameObject is ICharacter c && (c.StatusFlags & StatusFlags.InCombat) != 0)
                return true;
        }
        return false;
    }

    private bool IsLoading()
        => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];

    // ── Territory change → close the pull, then instance summary ──────────────
    private void OnTerritoryChanged(uint newTerritoryId)
    {
        // A fight can't span zones. Close it before summarising so the last
        // pull of the instance is included.
        if (ActiveSession != null) EndSession();
        _calibration.Clear();
        _act?.ZoneChanged(newTerritoryId);
        try   { TryCreateInstanceSummary(); }
        catch (Exception ex) { _log.Error($"DamageMeter: Instance summary error — {ex.Message}"); }
        _instanceEnterTime = DateTime.UtcNow;
    }

    private void OnDutyWiped(IDutyStateEventArgs args)
    {
        try
        {
            if (ActiveSession == null) return;
            ActiveSession.IsWipe = true;
            EndSession();
        }
        catch (Exception ex) { _log.Error($"DamageMeter: wipe handling failed — {ex.Message}"); }
    }

    private void TryCreateInstanceSummary()
    {
        var pulls = Store.TempSessions
            .Where(s => !s.IsSummary && s.StartTime >= _instanceEnterTime)
            .ToList();

        if (pulls.Count < 2) return;

        var summary = BuildInstanceSummary(pulls);
        Store.TempSessions.Add(summary);
        PruneTempSessions();
        SaveStore();
        _log.Info($"DamageMeter: Instance summary — {summary.Id} ({pulls.Count} pulls)");
    }

    private static CombatSession BuildInstanceSummary(List<CombatSession> pulls)
    {
        var zoneName  = pulls[0].ZoneName;
        var startTime = pulls[0].StartTime;
        var endTime   = pulls.Max(s => s.EndTime ?? s.StartTime);

        var summary = new CombatSession
        {
            Id            = CombatSession.MakeId(zoneName, startTime) + "_summary",
            ZoneName      = zoneName,
            StartTime     = startTime,
            EndTime       = endTime,
            IsSummary     = true,
            PullCount     = pulls.Count,
            ActiveSeconds = pulls.Sum(p => p.DurationSeconds),
            HasActLedger     = pulls.All(p => p.HasActLedger),
            HasActHealLedger = pulls.All(p => p.HasActHealLedger),
        };

        foreach (var pull in pulls)
        {
            var offset = (long)(pull.StartTime - startTime).TotalMilliseconds;
            foreach (var (entityId, src) in pull.Combatants)
            {
                if (!summary.Combatants.TryGetValue(entityId, out var dst))
                {
                    dst = new CombatantData
                    {
                        EntityId   = src.EntityId,
                        Name       = src.Name,
                        World      = src.World,
                        ClassJobId = src.ClassJobId,
                        Type       = src.Type,
                    };
                    summary.Combatants[entityId] = dst;
                }

                dst.TotalDamageDealt          += src.TotalDamageDealt;
                dst.TotalHealingDone          += src.TotalHealingDone;
                dst.TotalOverhealingDone      += src.TotalOverhealingDone;
                dst.TotalDamageTaken          += src.TotalDamageTaken;
                dst.TotalAvoidableDamageTaken += src.TotalAvoidableDamageTaken;
                dst.Deaths                    += src.Deaths;

                MergeAbilities(dst.DamageByAbility,      src.DamageByAbility);
                MergeAbilities(dst.HealingByAbility,     src.HealingByAbility);
                MergeAbilities(dst.DamageTakenByAbility, src.DamageTakenByAbility);

                dst.DmOnlyDamage    += src.DmOnlyDamage;
                dst.DmOnlyTaken     += src.DmOnlyTaken;
                dst.DmOnlyHealing   += src.DmOnlyHealing;
                dst.DmOnlyOverheal  += src.DmOnlyOverheal;
                dst.ActTickDamage   += src.ActTickDamage;
                dst.ActTickTaken    += src.ActTickTaken;
                dst.ActTickHealing  += src.ActTickHealing;
                dst.ActTickOverheal += src.ActTickOverheal;
                MergeAbilities(dst.ActDamageByAbility,      src.ActDamageByAbility);
                MergeAbilities(dst.ActHealingByAbility,     src.ActHealingByAbility);
                MergeAbilities(dst.ActDamageTakenByAbility, src.ActDamageTakenByAbility);
                MergeAbilities(dst.ActHealByAbility,        src.ActHealByAbility);
                dst.ActHealed   += src.ActHealed;
                dst.ActOverheal += src.ActOverheal;
                foreach (var ev in src.ActHealEvents) dst.ActHealEvents.Add((ev.TickMs + offset, ev.Amount));
                foreach (var ev in src.DmOnlyDamageEvents)  dst.DmOnlyDamageEvents.Add((ev.TickMs + offset, ev.Amount));
                foreach (var ev in src.DmOnlyHealingEvents) dst.DmOnlyHealingEvents.Add((ev.TickMs + offset, ev.Amount));
                foreach (var ev in src.ActDamageEvents)     dst.ActDamageEvents.Add((ev.TickMs + offset, ev.Amount));
                foreach (var ev in src.ActHealingEvents)    dst.ActHealingEvents.Add((ev.TickMs + offset, ev.Amount));

                foreach (var ev in src.DamageEvents)
                    dst.DamageEvents.Add((ev.TickMs + offset, ev.Amount));
                foreach (var ev in src.HealingEvents)
                    dst.HealingEvents.Add((ev.TickMs + offset, ev.Amount));
            }

            foreach (var d in pull.Deaths)
            {
                summary.Deaths.Add(new DeathRecord
                {
                    TickMs     = d.TickMs + offset,
                    EntityId   = d.EntityId,
                    Name       = d.Name,
                    ClassJobId = d.ClassJobId,
                    Killer     = d.Killer,
                    Events     = d.Events,
                });
            }
        }

        return summary;
    }

    private static void MergeAbilities(
        Dictionary<uint, AbilityStats> dst,
        Dictionary<uint, AbilityStats> src)
    {
        foreach (var (id, s) in src)
        {
            if (!dst.TryGetValue(id, out var d))
            {
                d = new AbilityStats { ActionId = id, Name = s.Name, IsTick = s.IsTick, DmOnly = s.DmOnly };
                dst[id] = d;
            }
            d.TotalAmount   += s.TotalAmount;
            d.TotalOverheal += s.TotalOverheal;
            d.Hits          += s.Hits;
            d.Crits         += s.Crits;
            d.DirectHits    += s.DirectHits;
            d.MinHit = (d.MinHit == 0) ? s.MinHit
                     : (s.MinHit  == 0) ? d.MinHit
                     : Math.Min(d.MinHit, s.MinHit);
            d.MaxHit = Math.Max(d.MaxHit, s.MaxHit);
        }
    }

    // ── Session lifecycle ─────────────────────────────────────────────────────
    private void StartSession()
    {
        if (ActiveSession != null) return;       // guard against double start
        _recap.Clear();
        _deadState.Clear();
        _outOfCombatSinceUtc = null;
        var zone    = GetZoneName();
        var now     = DateTime.UtcNow;
        _lastActivityUtc = now;
        ActiveSession = new CombatSession
        {
            Id           = CombatSession.MakeId(zone, now),
            ZoneName     = zone,
            StartTime    = now,
            HasActLedger     = _act != null,
            HasActHealLedger = _act != null,
        };
        // Open per-session JSONL combat log. Lets us replay any fight to
        // diagnose missing-damage bugs.
        try
        {
            var local = _objectTable.LocalPlayer;
            var meta = "\"sessionId\":\"" + CombatLog.Esc(ActiveSession.Id) + "\"," +
                       "\"zone\":\"" + CombatLog.Esc(zone) + "\"," +
                       "\"startUtc\":\"" + now.ToString("o") + "\"," +
                       "\"localId\":" + (local?.EntityId ?? 0) + "," +
                       "\"localName\":\"" + CombatLog.Esc(local?.Name.TextValue ?? "") + "\"," +
                       "\"localJob\":" + (local is IBattleChara b ? b.ClassJob.RowId : 0);
            _combatLog.StartSession(ActiveSession.Id, now, meta);
        }
        catch (Exception ex) { _log.Warning($"DamageMeter: CombatLog start failed — {ex.Message}"); }

        _log.Info($"DamageMeter: Combat started — {ActiveSession.Id}");
        OnSessionStarted?.Invoke(ActiveSession);
    }

    private void EndSession()
    {
        if (ActiveSession == null) return;
        // End at the last hit (ACT's encounter end), else the last activity —
        // never when the grace period ran out, which would dilute DPS.
        var end = ActiveSession.LastHitTime
               ?? (_lastActivityUtc > ActiveSession.StartTime ? _lastActivityUtc : DateTime.UtcNow);
        ActiveSession.EndTime = end;
        ActiveSession.Version++;

        if (ActiveSession.DurationSeconds >= 3.0 && ActiveSession.Combatants.Count > 0)
        {
            Store.TempSessions.Add(ActiveSession);
            PruneTempSessions();
            SaveStore();
        }

        _combatLog.EndSession();
        try { _combatLog.Prune(_config.CombatLogKeep); }
        catch (Exception ex) { _log.Warning($"DamageMeter: combat log prune failed — {ex.Message}"); }
        _recap.Clear();
        _deadState.Clear();
        _log.Info($"DamageMeter: Combat ended — {ActiveSession.Id} ({ActiveSession.FormattedDuration})");
        OnSessionEnded?.Invoke(ActiveSession);
        ActiveSession = null;
    }

    private void PruneTempSessions()
    {
        while (Store.TempSessions.Count > _config.MaxTempHistory)
            Store.TempSessions.RemoveAt(0);
    }

    // ── UseAction hook (button-press logger) ──────────────────────────────────
    // Fires for every action the local ActionManager attempts. We only LOG when
    // a session is active. The hook itself is pass-through; we never alter the
    // return or args.
    private unsafe bool OnUseAction(
        ActionManager*              thisPtr,
        ActionType                  actionType,
        uint                        actionId,
        ulong                       targetId,
        uint                        extraParam,
        ActionManager.UseActionMode mode,
        uint                        comboRouteId,
        bool*                       outOptAreaTargeted)
    {
        bool ret = false;
        try
        {
            ret = _useActionHook!.Original(thisPtr, actionType, actionId, targetId, extraParam, mode, comboRouteId, outOptAreaTargeted);
        }
        catch (Exception ex) { _log.Error($"DamageMeter: UseAction original failed — {ex.Message}"); }

        try
        {
            if (ActiveSession != null)
            {
                var name = GetActionName(actionId);
                var json = "\"e\":\"use\"," +
                           "\"at\":" + (uint)actionType + "," +
                           "\"aid\":" + actionId + "," +
                           "\"an\":\"" + CombatLog.Esc(name) + "\"," +
                           "\"tgt\":" + targetId + "," +
                           "\"mode\":" + (uint)mode + "," +
                           "\"combo\":" + comboRouteId + "," +
                           "\"result\":" + (ret ? "true" : "false");
                _combatLog.Write(json);
            }
        }
        catch (Exception ex) { _log.Error($"DamageMeter: UseAction log failed — {ex.Message}"); }

        return ret;
    }

    // ── ActionEffect hook ─────────────────────────────────────────────────────
    private unsafe void OnReceiveActionEffect(
        uint                               casterEntityId,
        Character*                         casterPtr,
        Vector3*                           targetPos,
        ActionEffectHandler.Header*        header,
        ActionEffectHandler.TargetEffects* effects,
        GameObjectId*                      targetEntityIds)
    {
        try
        {
            if (header != null && effects != null && targetEntityIds != null
                && header->NumTargets > 0)
            {
                // Never drop a result because the game says "loading": mechanics
                // that move you mid-fight (Necron's Doom side area) set that flag
                // while the party keeps fighting — BROKEN.md #14. It only gates
                // starting a session.
                // Retroactive session start. The InCombat ConditionFlag flips a
                // few hundred ms AFTER the first damage exchange (BROKEN.md #3), and
                // the party's first hit is often not ours (a tank's auto-attack
                // opened the 2026-12-04 raid pull 0.3 s before our first GCD —
                // BROKEN.md #12). Start on any damage dealt by or to the party.
                if (ActiveSession == null && !IsLoading() && IsPartyDamage(casterEntityId, effects, targetEntityIds[0].ObjectId))
                    StartSession();

                try { FeedAct(casterEntityId, header, effects, targetEntityIds); }
                catch (Exception ex) { _log.Error($"DamageMeter: ACT feed error — {ex.Message}"); }

                if (ActiveSession != null)
                    ProcessEffects(casterEntityId, header, effects, targetEntityIds);
            }
        }
        catch (Exception ex)
        {
            _log.Error($"DamageMeter: Hook error — {ex.Message}");
        }
        finally
        {
            // Original runs AFTER we read: target CurrentHp is still the pre-hit
            // value, which overheal and killing-blow detection rely on.
            _hook!.Original(casterEntityId, casterPtr, targetPos, header, effects, targetEntityIds);
        }
    }

    /// <summary>True if the first target's effects include damage and either the
    /// caster or that target is in the local party (or is the local player).</summary>
    private unsafe bool IsPartyDamage(uint casterEntityId, ActionEffectHandler.TargetEffects* effects, ulong firstTarget)
    {
        var effectsBase = (byte*)effects;
        bool damage = false;
        for (int e = 0; e < EffectsPerTarget && !damage; e++)
        {
            var kind = (EffectKind)effectsBase[e * EffectSize];
            damage = kind == EffectKind.Damage || kind == EffectKind.BlockedDamage || kind == EffectKind.ParriedDamage;
        }
        if (!damage) return false;
        return IsInParty(casterEntityId) || IsInParty((uint)firstTarget);
    }

    private bool IsInParty(uint entityId)
    {
        if (entityId == 0 || entityId == NoOwnerSentinel) return false;
        if (entityId == (_objectTable.LocalPlayer?.EntityId ?? 0)) return true;
        foreach (var m in _partyList)
            if (m != null && m.EntityId == entityId) return true;
        // Pets/companions of party members, and Duty Support NPCs.
        var obj = _objectTable.SearchByEntityId(entityId);
        if (obj is IBattleNpc npc)
        {
            if ((int)npc.BattleNpcKind == NpcKindNpcPartyMember) return true;
            var owner = obj.OwnerId;
            if (owner != 0 && owner != NoOwnerSentinel && owner != entityId)
                return IsInParty(owner);
        }
        return false;
    }

    private unsafe void ProcessEffects(
        uint                               casterEntityId,
        ActionEffectHandler.Header*        header,
        ActionEffectHandler.TargetEffects* effects,
        GameObjectId*                      targetEntityIds)
    {
        var session = ActiveSession;
        if (session == null) return;

        var numTargets  = header->NumTargets;
        var rawActionId = header->ActionId;
        var isItem      = header->ActionType == HeaderActionTypeItem;
        // HQ items arrive as id + 1,000,000.
        var abilityId   = isItem ? ItemAbilityBase + rawActionId % 1_000_000 : rawActionId;
        var abilityName = isItem ? GetItemName(rawActionId % 1_000_000) : GetActionName(rawActionId);
        var isAoe       = numTargets >= 3;
        var tickMs      = SessionMs(session);

        // ── Attribution: Limit Break > Pet owner > original caster ───────────
        CombatantData? casterData = !isItem && IsLimitBreakAction(rawActionId)
            ? GetOrCreateLimitBreakCombatant(session)
            : ResolveCombatant(session, casterEntityId);
        var casterLabel = SourceLabel(casterEntityId);

        var effectsBase = (byte*)effects;

        for (int t = 0; t < numTargets && t < 32; t++)
        {
            var targetId = (uint)targetEntityIds[t].ObjectId;
            if (targetId == 0 || targetId == NoOwnerSentinel) continue;

            var targetEffBase = effectsBase + t * (EffectSize * EffectsPerTarget);
            CombatantData? targetData = null;
            bool targetLooked = false;

            for (int e = 0; e < EffectsPerTarget; e++)
            {
                var effPtr = targetEffBase + e * EffectSize;
                var kind   = (EffectKind)effPtr[0];
                if (kind != EffectKind.Damage && kind != EffectKind.BlockedDamage
                    && kind != EffectKind.ParriedDamage && kind != EffectKind.Heal)
                    continue;

                var param0 = effPtr[1];                       // crit (0x20), DH (0x40) for Damage
                var param1 = effPtr[2];                       // crit (0x20) for Heal
                var param3 = effPtr[4];                       // high word multiplier
                var param4 = effPtr[5];                       // flags: 0x40 = extend, 0x80 = source entry
                var value  = (long)*(ushort*)(effPtr + 6);    // ushort Value

                // The flag lives in Param4 (offset 5), NOT the low byte of Value.
                if ((param4 & 0x40) != 0)
                    value += (long)param3 << 16;
                if (value <= 0) continue;

                bool isSourceEntry = (param4 & 0x80) != 0;
                bool isHeal        = kind == EffectKind.Heal;
                bool isCritical    = isHeal ? (param1 & 0x20) != 0 : (param0 & 0x20) != 0;
                bool isDirectHit   = !isHeal && (param0 & 0x40) != 0;

                if (!targetLooked)
                {
                    targetData   = GetOrCreateCombatantById(session, targetId);
                    targetLooked = true;
                }

                try
                {
                    _combatLog.Write(
                        "\"e\":\"effect\"," +
                        "\"kind\":" + (byte)kind + "," +
                        "\"aid\":" + rawActionId + "," +
                        "\"item\":" + (isItem ? "true" : "false") + "," +
                        "\"an\":\"" + CombatLog.Esc(abilityName) + "\"," +
                        "\"caster\":" + casterEntityId + "," +
                        "\"target\":" + targetId + "," +
                        "\"effCaster\":" + (casterData?.EntityId ?? 0) + "," +
                        "\"val\":" + value + "," +
                        "\"crit\":" + (isCritical ? "true" : "false") + "," +
                        "\"dh\":" + (isDirectHit ? "true" : "false") + "," +
                        "\"src\":" + (isSourceEntry ? "true" : "false") + "," +
                        "\"slot\":" + e);
                }
                catch { /* never fail combat over a log entry */ }

                if (!isHeal)
                {
                    if (isSourceEntry)
                    {
                        // Reflected: the target dealt this to the caster.
                        var dealer   = ResolveCombatant(session, targetId);
                        var receiver = GetOrCreateCombatantById(session, casterEntityId);
                        RecordDamage(dealer, casterEntityId, receiver, RetaliationAbilityId, "Retaliation",
                            value, crit: false, directHit: false, tick: false, aoe: false,
                            tickMs, SourceLabel(targetId));
                    }
                    else if (targetId != casterEntityId)
                    {
                        // Self-targeted Damage entries (Recuperate & co.) are not damage dealt.
                        if (!isItem && t == 0)
                            Calibrate(casterEntityId, rawActionId, targetId, value, isCritical, isDirectHit);
                        RecordDamage(casterData, targetId, targetData, abilityId, abilityName,
                            value, isCritical, isDirectHit, tick: false, aoe: isAoe, tickMs, casterLabel);
                    }
                }
                else if (casterData != null)
                {
                    // SourceEntry heals land on the caster (Holy Spirit's self-heal,
                    // Bloodwhetting, …) even though the packet targets an enemy.
                    var healTargetId = isSourceEntry ? casterEntityId : targetId;
                    var healTarget   = isSourceEntry ? GetOrCreateCombatantById(session, casterEntityId) : targetData;
                    RecordHeal(casterData, healTargetId, healTarget, abilityId, abilityName,
                        value, isCritical, tick: false, tickMs, casterLabel);
                }
            }
        }
    }

    // ── ActorControl hook → DoT / HoT ticks ───────────────────────────────────
    private void OnActorControl(
        uint entityId, uint category,
        uint arg1, uint arg2, uint arg3, uint arg4,
        uint arg5, uint arg6, uint arg7, uint arg8,
        ulong targetId, byte isRecorded)
    {
        try
        {
            TickDiagnostics.Observe(entityId, category, arg1, arg2, arg3, arg4, arg5);

            switch (category)
            {
                case ActorControlDoT:
                    OnStatusTick(entityId, statusId: arg1, amount: arg2, sourceId: arg3, heal: false);
                    break;
                case ActorControlHoT:
                    OnStatusTick(entityId, statusId: arg1, amount: arg2, sourceId: arg3, heal: true);
                    break;
                case ActorControlDeath:
                    OnDeathNotice(entityId);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Error($"DamageMeter: tick hook error — {ex.Message}");
        }
        finally
        {
            _actorControlHook!.Original(entityId, category, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, targetId, isRecorded);
        }
    }

    public TickDiagnostics TickDiagnostics { get; } = new();

    private void OnStatusTick(uint targetId, uint statusId, long amount, uint sourceId, bool heal)
    {
        // ACT defers ticks to its next log line so a status added in the same
        // packet bundle is known first; we defer to the next frame, after the poll.
        if (_act != null && statusId == 0)
        {
            var t = _objectTable.SearchByEntityId(targetId) as ICharacter;
            _actTickQueue.Add((DateTime.UtcNow, targetId, amount, sourceId, heal, t?.CurrentHp ?? 0, t?.MaxHp ?? 0));
        }

        if (amount <= 0) return;   // no loading gate — see BROKEN.md #14
        var session = ActiveSession;
        if (session == null) return;
        var tickMs = SessionMs(session);

        try
        {
            _combatLog.Write(
                "\"e\":\"tick\"," +
                "\"heal\":" + (heal ? "true" : "false") + "," +
                "\"status\":" + statusId + "," +
                "\"src\":" + sourceId + "," +
                "\"target\":" + targetId + "," +
                "\"val\":" + amount);
        }
        catch { }

        if (statusId != 0)
        {
            CreditTick(session, sourceId, targetId, statusId, amount, heal, tickMs);
            // ACT's AddGroundAoeEntry: a status-tagged HoT is credited to its source,
            // overheal against the target's HP at the tick.
            if (heal && _act != null && sourceId is not (0 or NoOwnerSentinel)
                && ResolveCombatant(session, sourceId) is { } hotSource)
            {
                var t = _objectTable.SearchByEntityId(targetId) as ICharacter;
                long missing = t != null && t.CurrentHp < t.MaxHp ? t.MaxHp - t.CurrentHp : 0;
                RecordActHeal(session, hotSource, StatusAbilityBase + statusId,
                    $"{_statusTicks.Name(statusId)} (HoT)", amount, amount >= missing ? amount - missing : 0, crit: false, tick: true);
            }
            return;
        }

        // Combined tick: the server summed every DoT (or HoT) on the target.
        // Split the real amount between the matching statuses on the target —
        // the total credited is always exactly what the server sent.
        var shares = CombinedTickCandidates(targetId, heal);
        if (shares.Count == 0)
        {
            CreditTick(session, sourceId, targetId, 0, amount, heal, tickMs, dmOnly: true);
            return;
        }
        if (shares.Count == 1)
        {
            CreditTick(session, shares[0].Source, targetId, shares[0].Status, amount, heal, tickMs, dmOnly: true);
            return;
        }

        double total = 0;
        foreach (var s in shares) total += s.Weight;
        long given = 0;
        for (int i = 0; i < shares.Count; i++)
        {
            long part = i == shares.Count - 1
                ? amount - given
                : (long)Math.Round(amount * shares[i].Weight / total);
            given += part;
            if (part > 0)
                CreditTick(session, shares[i].Source, targetId, shares[i].Status, part, heal, tickMs, dmOnly: true);
        }
    }

    private List<(uint Source, uint Status, double Weight)> CombinedTickCandidates(uint targetId, bool heal)
    {
        var list = new List<(uint Source, uint Status, double Weight)>();
        if (_objectTable.SearchByEntityId(targetId) is not IBattleChara target) return list;

        foreach (var st in target.StatusList)
        {
            if (st == null || st.StatusId == 0 || st.RemainingTime <= 0) continue;
            var src = st.SourceId;
            if (src == 0 || src == NoOwnerSentinel) continue;
            var potency = _statusTicks.Weight(st.StatusId, heal);
            if (potency <= 0) continue;
            list.Add((src, st.StatusId, potency));
        }
        if (list.Count < 2) return list;

        // Expected tick per DoT = potency × caster's damage per potency × the
        // caster's expected crit/DH multiplier. Casters with no measurement yet
        // get the mean of the measured ones, so they fall back to potency alone.
        double known = 0; int knownCount = 0;
        foreach (var c in list)
            if (_calibration.TryGetValue(c.Source, out var k) && k.Samples > 0)
            { known += k.PerPotency * k.ExpectedMultiplier; knownCount++; }
        var fallback = knownCount > 0 ? known / knownCount : 1.0;
        for (int i = 0; i < list.Count; i++)
        {
            var strength = _calibration.TryGetValue(list[i].Source, out var k) && k.Samples > 0
                ? k.PerPotency * k.ExpectedMultiplier
                : fallback;
            list[i] = (list[i].Source, list[i].Status, list[i].Weight * strength);
        }
        return list;
    }

    /// <summary>JSON for <c>GET /debug/calibration</c>. Called from the HTTP
    /// thread; a torn read of these counters is harmless for a debug view.</summary>
    public string CalibrationJson()
    {
        var sb = new StringBuilder("{\"potencySource\":\"FFXIV_ACT_Plugin 3.0.3.7 definitions\",\"casters\":[");
        bool first = true;
        foreach (var (id, c) in _calibration.ToArray())
        {
            if (!first) sb.Append(',');
            first = false;
            var name = _objectTable.SearchByEntityId(id)?.Name.TextValue ?? "";
            sb.Append("{\"entityId\":").Append(id)
              .Append(",\"name\":\"").Append(CombatLog.Esc(name))
              .Append("\",\"samples\":").Append(c.Samples)
              .Append(",\"damagePerPotency\":").Append(c.PerPotency.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"critRate\":").Append((c.Hits > 0 ? (double)c.Crits / c.Hits : 0).ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"directHitRate\":").Append((c.Hits > 0 ? (double)c.DirectHits / c.Hits : 0).ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"expectedMultiplier\":").Append(c.ExpectedMultiplier.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
              .Append('}');
        }
        return sb.Append("]}").ToString();
    }

    /// <summary>Feed one direct hit into its caster's damage-per-potency
    /// measurement. Only first-target hits of actions with a single known
    /// potency, from player characters, on targets that survive the hit.</summary>
    private void Calibrate(uint casterId, uint actionId, uint targetId, long value, bool crit, bool directHit)
    {
        // Single, non-combo, untargeted potency only — anything else is ambiguous.
        var def = _actDefs?.Action(actionId);
        if (def == null || def.Damage.Length != 1 || def.Damage[0].Combo.HasValue || def.Damage[0].TargetIndex.HasValue) return;
        var potency = def.Damage[0].Potency;
        if (potency <= 0) return;
        if (_objectTable.SearchByEntityId(casterId) is not IPlayerCharacter) return;
        if (IsKillingBlow(targetId, value)) return;   // capped at remaining HP

        if (!_calibration.TryGetValue(casterId, out var c))
            _calibration[casterId] = c = new Calibration();
        c.Hits++;
        if (crit)      c.Crits++;
        if (directHit) c.DirectHits++;

        double normal = value;
        if (crit)      normal /= CritMultiplier;
        if (directHit) normal /= DirectHitMultiplier;
        c.PerPotencySum += normal / potency;
        c.Samples++;
    }

    // ── ACT-compatible engine plumbing ────────────────────────────────────────
    /// <summary>Per frame: feed every character's status list to the ACT engine
    /// (its stand-in for ACT's status-add/remove packets), then run the combined
    /// ticks deferred from the hook, then ACT's housekeeping. Polls every frame in
    /// combat and 4× a second otherwise.</summary>
    private void UpdateAct(DateTime now, bool localInCombat)
    {
        if (_act == null) return;
        var nowMs = Environment.TickCount64;
        if (ActiveSession == null && !localInCombat && nowMs < _nextActPollMs && _actTickQueue.Count == 0) return;
        _nextActPollMs = nowMs + 250;

        _act.BeginPoll();
        try
        {
            foreach (var obj in _objectTable)
            {
                if (obj is not IBattleChara bc || bc.EntityId == 0 || bc.EntityId == NoOwnerSentinel) continue;
                // One bad character must not cost everyone else their statuses this frame.
                try
                {
                    _act.Observe(bc.EntityId, bc.Level, bc.ClassJob.RowId, now);
                    _act.SyncStatuses(bc.EntityId, StatusTuples(bc), now);
                }
                catch (Exception ex)
                {
                    LogActError($"ACT status poll error on {bc.EntityId:X8} (job {bc.ClassJob.RowId}, statuses "
                        + string.Join(",", StatusTuples(bc).Select(s => $"{s.Item1}/{s.Item2:X}")) + ")", ex);
                }
            }
        }
        finally
        {
            try { _act.EndPoll(); }
            catch (Exception ex) { LogActError("ACT end-of-poll error", ex); }
        }

        if (_actTickQueue.Count > 0)
        {
            var session = ActiveSession;
            foreach (var q in _actTickQueue)
            {
                var credits = _act.SimulateCombinedTick(q.At, q.Heal, q.Target, q.Amount, q.Hp, q.MaxHp);
                if (session == null) continue;
                var tickMs = (long)(q.At - session.StartTime).TotalMilliseconds;
                foreach (var c in credits) CreditActTick(session, c, tickMs);
            }
            _actTickQueue.Clear();
        }

        _act.Clean(now);

        if (nowMs >= _nextActDebugMs)
        {
            _nextActDebugMs = nowMs + 1000;
            _actDebugJson = BuildActDebugJson();
        }
    }

    // The ACT engine runs up to every frame: the first occurrence of an error is logged
    // with its stack trace, repeats of the same error at most once a minute with a count.
    private readonly Dictionary<string, (long NextLogMs, int Suppressed)> _actErrors = new();

    private void LogActError(string where, Exception ex)
    {
        var key = where.Split(" on ")[0] + "|" + ex.GetType().Name + "|" + ex.StackTrace?.Split('\n')[0];
        var nowMs = Environment.TickCount64;
        if (_actErrors.TryGetValue(key, out var seen))
        {
            if (nowMs < seen.NextLogMs) { _actErrors[key] = (seen.NextLogMs, seen.Suppressed + 1); return; }
            _log.Error($"DamageMeter: {where} — {ex.Message} (repeated {seen.Suppressed + 1}× in the last minute)");
        }
        else
        {
            _log.Error($"DamageMeter: {where} — {ex}");
        }
        _actErrors[key] = (nowMs + 60_000, 0);
    }

    // ACT-mode per-player tracking survives plugin reloads (ActEngine.ExportTracking),
    // but only into the same zone: ACT starts every zone from scratch. Older than
    // 12 h is treated as a new ACT session and ignored.
    private string? _actTrackingPath;

    private void LoadActTracking(string configDir)
    {
        _actTrackingPath = Path.Combine(configDir, "act_tracking.json");
        try
        {
            if (_act == null || !File.Exists(_actTrackingPath)) return;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(_actTrackingPath) > TimeSpan.FromHours(12)) return;
            var saved = JsonConvert.DeserializeObject<List<ActEngine.SavedTracking>>(File.ReadAllText(_actTrackingPath));
            if (saved != null) _act.ImportTracking(saved);
            _log.Info($"DamageMeter: restored ACT-mode tracking for {saved?.Count ?? 0} player(s).");
        }
        catch (Exception ex) { _log.Warning($"DamageMeter: could not restore ACT-mode tracking — {ex.Message}"); }
    }

    private void SaveActTracking()
    {
        try
        {
            if (_act == null || _actTrackingPath == null) return;
            var tmp = _actTrackingPath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(_act.ExportTracking()));
            File.Move(tmp, _actTrackingPath, overwrite: true);
        }
        catch (Exception ex) { _log.Warning($"DamageMeter: could not save ACT-mode tracking — {ex.Message}"); }
    }

    private void WriteActTrace(ActEngine.SimulationTrace t)
    {
        if (ActiveSession == null) return;
        try
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            _combatLog.Write(
                "\"e\":\"actsim\"," +
                "\"src\":" + t.SourceId + ",\"target\":" + t.TargetId + ",\"status\":" + t.StatusId +
                ",\"aid\":" + t.ActionId +
                ",\"potency\":" + t.Potency.ToString("F1", ci) +
                ",\"buffMult\":" + t.BuffMultiplier.ToString("F4", ci) +
                ",\"dpp\":" + t.DamagePerPotency.ToString("F4", ci) +
                ",\"lowByte\":" + (t.LowByte?.ToString() ?? "null") +
                ",\"estimate\":" + t.Estimate +
                ",\"crit\":" + t.CritRate.ToString("F4", ci) +
                ",\"dh\":" + t.DhRate.ToString("F4", ci) +
                ",\"buffs\":\"" + CombatLog.Esc(t.Buffs) + "\"");
        }
        catch { }
    }

    private static IEnumerable<(uint, uint, float, ushort)> StatusTuples(IBattleChara bc)
    {
        foreach (var st in bc.StatusList)
            if (st != null && st.StatusId != 0)
                yield return (st.StatusId, st.SourceId, st.RemainingTime, st.Param);
    }

    /// <summary>One ACT line-21/22 per target, built from the same packet we parse.</summary>
    private unsafe void FeedAct(uint casterEntityId, ActionEffectHandler.Header* header,
                                ActionEffectHandler.TargetEffects* effects, GameObjectId* targetEntityIds)
    {
        if (_act == null) return;
        var now      = DateTime.UtcNow;
        var actionId = header->ActionType == HeaderActionTypeItem
            ? 0x2000000u + header->ActionId   // ACT's item id space; no definitions match it
            : header->ActionId;
        var caster   = _objectTable.SearchByEntityId(casterEntityId) as ICharacter;
        var effBase  = (byte*)effects;

        for (int t = 0; t < header->NumTargets && t < 32; t++)
        {
            var targetId = (uint)targetEntityIds[t].ObjectId;
            if (targetId == 0) continue;
            var list = new List<ActEngine.Entry>(EffectsPerTarget);
            for (int e = 0; e < EffectsPerTarget; e++)
            {
                var p = effBase + (t * EffectsPerTarget + e) * EffectSize;
                if (p[0] == 0) continue;
                list.Add(new ActEngine.Entry
                {
                    Kind = p[0], Param0 = p[1], Param1 = p[2], Param2 = p[3],
                    Flags1 = p[4], Flags2 = p[5], Value = *(ushort*)(p + 6), Index = (byte)e,
                });
            }
            if (list.Count == 0) continue;
            var target  = _objectTable.SearchByEntityId(targetId) as ICharacter;
            var credits = _act.OnActionEffect(now, casterEntityId, actionId, targetId, t, list.ToArray(),
                target?.CurrentHp ?? 0, target?.MaxHp ?? 0, caster?.CurrentHp ?? 0, caster?.MaxHp ?? 0);
            if (ActiveSession is { } session && credits.Count > 0)
            {
                var isLb = header->ActionType != HeaderActionTypeItem && IsLimitBreakAction(header->ActionId);
                var abilityId = header->ActionType == HeaderActionTypeItem ? ItemAbilityBase + header->ActionId % 1_000_000 : header->ActionId;
                var name = header->ActionType == HeaderActionTypeItem ? GetItemName(header->ActionId % 1_000_000) : GetActionName(header->ActionId);
                foreach (var c in credits)
                {
                    var healer = isLb ? GetOrCreateLimitBreakCombatant(session)
                               : c.Unknown ? GetOrCreateUnknownCombatant(session)
                               : ResolveCombatant(session, c.SourceId);
                    if (healer != null)
                        RecordActHeal(session, healer, abilityId, name, c.Amount, c.Overheal, c.Crit, tick: false);
                }
            }
        }
    }

    private void CreditActTick(CombatSession session, ActEngine.TickCredit c, long tickMs)
    {
        var abilityId = ActStatusAbilityBase + c.StatusId;
        var dealer    = c.SourceId is 0 or NoOwnerSentinel ? null : ResolveCombatant(session, c.SourceId);
        var receiver  = GetOrCreateCombatantById(session, c.TargetId);
        if (c.Heal)
        {
            if (dealer == null) return;
            var actual = c.Amount - c.Overheal;
            dealer.ActTickHealing  += actual;
            dealer.ActTickOverheal += c.Overheal;
            dealer.ActHealingEvents.Add((tickMs, actual));
            RecordAbility(dealer.ActHealingByAbility, abilityId, c.Name, actual, c.Overheal, crit: c.Crit, tick: true);
            RecordActHeal(session, dealer, abilityId, c.Name, c.Amount, c.Overheal, c.Crit, tick: true);
        }
        else
        {
            if (dealer != null)
            {
                dealer.ActTickDamage += c.Amount;
                dealer.ActDamageEvents.Add((tickMs, c.Amount));
                RecordAbility(dealer.ActDamageByAbility, abilityId, c.Name, c.Amount, crit: c.Crit, directHit: c.DirectHit, tick: true);
            }
            if (receiver != null && !(dealer?.Type == CombatantType.PartyMember && receiver.Type == CombatantType.PartyMember))
            {
                receiver.ActTickTaken += c.Amount;
                RecordAbility(receiver.ActDamageTakenByAbility, abilityId, c.Name, c.Amount, tick: true);
            }
        }
        session.Version++;
    }

    /// <summary>One heal in ACT's terms: "healed" includes overheal, as ACT shows it.</summary>
    private void RecordActHeal(CombatSession session, CombatantData healer, uint abilityId, string name,
                               long amount, long overheal, bool crit, bool tick)
    {
        healer.ActHealed   += amount;
        healer.ActOverheal += overheal;
        healer.ActHealEvents.Add((SessionMs(session), amount));
        RecordAbility(healer.ActHealByAbility, abilityId, name, amount, overheal, crit: crit, tick: tick);
        session.Version++;
    }

    // ACT's "Unknown" combatant: heals/damage ACT can't attribute (UnknownProcHeal).
    private const uint UnknownEntityId = 0xFFFF_FFF9;

    private CombatantData GetOrCreateUnknownCombatant(CombatSession session)
    {
        if (session.Combatants.TryGetValue(UnknownEntityId, out var existing)) return existing;
        var data = new CombatantData { EntityId = UnknownEntityId, Name = "Unknown", Type = CombatantType.Unknown };
        session.Combatants[UnknownEntityId] = data;
        return data;
    }

    private ActActionCategory ActCategory(uint actionId)
    {
        if (_actCategoryCache.TryGetValue(actionId, out var cached)) return cached;
        var result = ActActionCategory.Unknown;
        try
        {
            var row = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>()?.GetRowOrDefault(actionId);
            if (row != null && Enum.IsDefined(typeof(ActActionCategory), (int)row.Value.ActionCategory.RowId))
                result = (ActActionCategory)row.Value.ActionCategory.RowId;
        }
        catch { /* unknown id */ }
        _actCategoryCache[actionId] = result;
        return result;
    }

    private string StatusNameEnglish(uint statusId) => _statusTicks.Name(statusId);

    public string ActDebugJson() => _act == null
        ? "{\"available\":false,\"error\":\"" + CombatLog.Esc(ActError ?? "") + "\"}"
        : _actDebugJson;

    private string BuildActDebugJson()
    {
        if (_act == null) return "{\"available\":false,\"error\":\"" + CombatLog.Esc(ActError ?? "") + "\"}";
        var sb = new StringBuilder("{\"available\":true,\"zoneId\":").Append(_act.ZoneId).Append(",\"combatants\":[");
        bool first = true;
        foreach (var c in _act.Snapshot().Where(x => x.CritSwings > 0 || x.SimCount > 0))
        {
            if (!first) sb.Append(',');
            first = false;
            var name = _objectTable.SearchByEntityId(c.Id)?.Name.TextValue ?? "";
            sb.Append("{\"entityId\":").Append(c.Id)
              .Append(",\"name\":\"").Append(CombatLog.Esc(name)).Append('"')
              .Append(",\"damagePerPotency\":").Append(c.DamagePotency?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "null")
              .Append(",\"critRate\":").Append(c.CritRate.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"critSwings\":").Append(c.CritSwings)
              .Append(",\"dhRate\":").Append(c.DhRate.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"simulatedDots\":").Append(c.SimCount).Append('}');
        }
        sb.Append("],\"statusAdds\":{");
        first = true;
        foreach (var (id, n) in _act.AddCounts.OrderByDescending(kv => kv.Value).Take(40))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(CombatLog.Esc(_statusTicks.Name(id))).Append(" #").Append(id).Append("\":").Append(n);
        }
        return sb.Append("}}").ToString();
    }

    private void CreditTick(CombatSession session, uint sourceId, uint targetId, uint statusId,
                            long amount, bool heal, long tickMs, bool dmOnly = false)
    {
        // Status-tagged ticks are real per-source values: identical in both modes.
        // Our split of a combined tick is DamageMeter-mode only (BROKEN.md #10).
        var abilityId = (dmOnly ? DmSplitAbilityBase : StatusAbilityBase) + statusId;
        var label = statusId == 0
            ? (heal ? "Combined HoT" : "Combined DoT")
            : $"{_statusTicks.Name(statusId)} ({(heal ? "HoT" : "DoT")})";

        bool validSource = sourceId != 0 && sourceId != NoOwnerSentinel;
        var dealer   = validSource ? ResolveCombatant(session, sourceId) : null;
        var receiver = GetOrCreateCombatantById(session, targetId);

        if (heal)
        {
            if (dealer != null)
                RecordHeal(dealer, targetId, receiver, abilityId, label, amount, crit: false, tick: true, tickMs, dealer.Name, dmOnly);
        }
        else
        {
            RecordDamage(dealer, targetId, receiver, abilityId, label, amount,
                crit: false, directHit: false, tick: true, aoe: false, tickMs,
                validSource ? SourceLabel(sourceId) : "Environment", dmOnly);
        }
    }

    // ── Recording ─────────────────────────────────────────────────────────────
    private void RecordDamage(
        CombatantData? dealer, uint receiverId, CombatantData? receiver,
        uint abilityId, string abilityName, long value,
        bool crit, bool directHit, bool tick, bool aoe, long tickMs, string sourceLabel, bool dmOnly = false)
    {
        bool killingBlow = IsKillingBlow(receiverId, value);
        if (ActiveSession != null) ActiveSession.Version++;

        if (dealer?.Type == CombatantType.PartyMember || receiver?.Type == CombatantType.PartyMember)
        {
            var session = ActiveSession;
            if (session != null)
            {
                var now = DateTime.UtcNow;
                session.FirstHitTime ??= now;
                session.LastHitTime    = now;
            }
        }

        if (dealer != null)
        {
            dealer.TotalDamageDealt += value;
            dealer.DamageEvents.Add((tickMs, value));
            RecordAbility(dealer.DamageByAbility, abilityId, abilityName, value,
                skipMin: killingBlow, crit: crit, directHit: directHit, tick: tick, dmOnly: dmOnly);
            if (dmOnly)
            {
                dealer.DmOnlyDamage += value;
                dealer.DmOnlyDamageEvents.Add((tickMs, value));
            }
        }

        // Party members can't damage each other in any content we care about;
        // anything else that lands is damage taken (environment included).
        if (receiver != null
            && !(dealer?.Type == CombatantType.PartyMember && receiver.Type == CombatantType.PartyMember))
        {
            receiver.TotalDamageTaken += value;
            if (aoe) receiver.TotalAvoidableDamageTaken += value;
            RecordAbility(receiver.DamageTakenByAbility, abilityId, abilityName, value, tick: tick, dmOnly: dmOnly);
            if (dmOnly) receiver.DmOnlyTaken += value;
            if (receiver.Type == CombatantType.PartyMember)
                Remember(receiverId, sourceLabel, abilityName, value, heal: false, crit);
        }

        _lastActivityUtc = DateTime.UtcNow;
    }

    private void RecordHeal(
        CombatantData healer, uint targetId, CombatantData? target,
        uint abilityId, string abilityName, long value, bool crit, bool tick, long tickMs, string sourceLabel, bool dmOnly = false)
    {
        // Heals landing on an enemy from a non-enemy are mechanics noise
        // (Feint/True North style entries), not healing done.
        if (target?.Type == CombatantType.Enemy && healer.Type != CombatantType.Enemy) return;

        var overheal   = ComputeOverheal(targetId, value);
        var actualHeal = value - overheal;
        healer.TotalHealingDone     += actualHeal;
        healer.TotalOverhealingDone += overheal;
        healer.HealingEvents.Add((tickMs, actualHeal));
        RecordAbility(healer.HealingByAbility, abilityId, abilityName, actualHeal, overheal,
            crit: crit, tick: tick, dmOnly: dmOnly);
        if (dmOnly)
        {
            healer.DmOnlyHealing  += actualHeal;
            healer.DmOnlyOverheal += overheal;
            healer.DmOnlyHealingEvents.Add((tickMs, actualHeal));
        }
        if (ActiveSession != null) ActiveSession.Version++;

        if (target?.Type == CombatantType.PartyMember)
            Remember(targetId, sourceLabel, abilityName, value, heal: true, crit);

        _lastActivityUtc = DateTime.UtcNow;
    }

    private static void RecordAbility(
        Dictionary<uint, AbilityStats> dict,
        uint actionId, string name, long amount, long overheal = 0, bool skipMin = false,
        bool crit = false, bool directHit = false, bool tick = false, bool dmOnly = false)
    {
        if (!dict.TryGetValue(actionId, out var stats))
        {
            stats = new AbilityStats { ActionId = actionId, Name = name, IsTick = tick, DmOnly = dmOnly };
            dict[actionId] = stats;
        }
        stats.Record(amount, overheal, skipMin, crit, directHit);
    }

    private static long SessionMs(CombatSession session)
        => (long)(DateTime.UtcNow - session.StartTime).TotalMilliseconds;

    /// <summary>
    /// Returns true if this hit would kill the target (pre-hit HP &lt;= hit value).
    /// Must be called BEFORE Original fires — CurrentHp is still the pre-hit value.
    /// </summary>
    private bool IsKillingBlow(uint targetId, long value)
    {
        if (_objectTable.SearchByEntityId(targetId) is IBattleChara chara && chara.CurrentHp > 0)
            return (long)chara.CurrentHp <= value;
        return false;
    }

    private long ComputeOverheal(uint targetId, long healValue)
    {
        if (_objectTable.SearchByEntityId(targetId) is IBattleChara chara)
        {
            var missing = (long)chara.MaxHp - (long)chara.CurrentHp;
            if (missing <= 0) return healValue;
            return Math.Max(0, healValue - missing);
        }
        return 0;
    }

    // ── Death recap ───────────────────────────────────────────────────────────
    private void Remember(uint entityId, string source, string ability, long amount, bool heal, bool crit)
    {
        if (!_recap.TryGetValue(entityId, out var q))
        {
            q = new Queue<RecapEntry>();
            _recap[entityId] = q;
        }

        int hp = 0;
        if (_objectTable.SearchByEntityId(entityId) is ICharacter c && c.MaxHp > 0)
        {
            // HP hasn't been applied yet when the hook runs — project it.
            long after = heal ? Math.Min(c.MaxHp, c.CurrentHp + amount) : Math.Max(0, c.CurrentHp - amount);
            hp = (int)(after * 100 / c.MaxHp);
        }

        q.Enqueue(new RecapEntry
        {
            Time      = DateTime.UtcNow,
            Source    = source,
            Ability   = ability,
            Amount    = amount,
            Heal      = heal,
            Crit      = crit,
            HpPercent = hp,
        });
        while (q.Count > RecapEventsKept) q.Dequeue();
    }

    /// <summary>Server death notice (ActorControl 0x6). Authoritative and
    /// instant; the HP poll below is the fallback for anything it misses.</summary>
    private void OnDeathNotice(uint entityId)
    {
        var session = ActiveSession;
        if (session == null) return;
        if (_deadState.TryGetValue(entityId, out var already) && already) return;
        if (_objectTable.SearchByEntityId(entityId) is not ICharacter ch) return;
        if (!IsPartyEntity(session, entityId, ch)) return;
        _deadState[entityId] = true;
        RecordDeath(session, entityId, ch, DateTime.UtcNow);
    }

    private bool IsPartyEntity(CombatSession session, uint entityId, IGameObject obj)
    {
        if (session.Combatants.TryGetValue(entityId, out var c))
            return c.Type == CombatantType.PartyMember;
        return DetermineType(entityId, obj) == CombatantType.PartyMember;
    }

    private void PollDeaths(DateTime now)
    {
        var session = ActiveSession;
        if (session == null) return;

        var ids = new HashSet<uint>();
        var localId = _objectTable.LocalPlayer?.EntityId ?? 0;
        if (localId != 0) ids.Add(localId);
        foreach (var m in _partyList)
            if (m != null && m.EntityId != 0 && m.EntityId != NoOwnerSentinel) ids.Add(m.EntityId);
        foreach (var c in session.Combatants.Values)
            if (c.Type == CombatantType.PartyMember && c.EntityId != LimitBreakEntityId) ids.Add(c.EntityId);

        foreach (var id in ids)
        {
            if (_objectTable.SearchByEntityId(id) is not ICharacter ch) continue;
            bool isDead = ch.IsDead || ch.CurrentHp == 0;
            if (!_deadState.TryGetValue(id, out var wasDead))
            {
                _deadState[id] = isDead;   // first sighting — no transition
                continue;
            }
            _deadState[id] = isDead;
            if (isDead && !wasDead) RecordDeath(session, id, ch, now);
        }
    }

    private void RecordDeath(CombatSession session, uint id, ICharacter ch, DateTime now)
    {
        var combatant = GetOrCreateCombatantById(session, id);
        if (combatant != null) combatant.Deaths++;

        var record = new DeathRecord
        {
            TickMs     = SessionMs(session),
            EntityId   = id,
            Name       = ch.Name.TextValue,
            ClassJobId = (byte)ch.ClassJob.RowId,
        };

        if (_recap.TryGetValue(id, out var q))
        {
            RecapEntry? lastHit = null;
            foreach (var r in q)
            {
                var before = (now - r.Time).TotalSeconds;
                if (before > RecapWindowSeconds) continue;
                record.Events.Add(new DeathEvent
                {
                    SecondsBefore = Math.Round(before, 2),
                    Source        = r.Source,
                    Ability       = r.Ability,
                    Amount        = r.Amount,
                    Heal          = r.Heal,
                    Crit          = r.Crit,
                    HpPercent     = r.HpPercent,
                });
                if (!r.Heal) lastHit = r;
            }
            if (lastHit != null) record.Killer = $"{lastHit.Ability} · {lastHit.Source}";
            q.Clear();
        }

        session.Deaths.Add(record);
        _lastActivityUtc = DateTime.UtcNow;

        try
        {
            _combatLog.Write(
                "\"e\":\"death\"," +
                "\"id\":" + id + "," +
                "\"name\":\"" + CombatLog.Esc(record.Name) + "\"," +
                "\"killer\":\"" + CombatLog.Esc(record.Killer) + "\"");
        }
        catch { }
    }

    // ── Names ─────────────────────────────────────────────────────────────────
    private string GetActionName(uint actionId)
    {
        if (_actionNames.TryGetValue(actionId, out var cached)) return cached;
        try
        {
            var name = _dataManager
                .GetExcelSheet<Lumina.Excel.Sheets.Action>()
                ?.GetRow(actionId).Name.ToString();
            var result = !string.IsNullOrWhiteSpace(name) ? name : $"#{actionId}";
            _actionNames[actionId] = result;
            return result;
        }
        catch
        {
            _actionNames[actionId] = $"#{actionId}";
            return _actionNames[actionId];
        }
    }

    private string GetItemName(uint itemId)
    {
        if (_itemNames.TryGetValue(itemId, out var cached)) return cached;
        string result = $"Item #{itemId}";
        try
        {
            var name = _dataManager
                .GetExcelSheet<Lumina.Excel.Sheets.Item>()
                ?.GetRowOrDefault(itemId)?.Name.ToString();
            if (!string.IsNullOrWhiteSpace(name)) result = name;
        }
        catch { /* keep the fallback */ }
        _itemNames[itemId] = result;
        return result;
    }

    /// <summary>Display name of an entity for death recaps ("Environment" when
    /// the id is a sentinel or the object is gone).</summary>
    private string SourceLabel(uint entityId)
    {
        if (entityId == 0 || entityId == NoOwnerSentinel) return "Environment";
        var name = _objectTable.SearchByEntityId(entityId)?.Name.TextValue;
        return string.IsNullOrEmpty(name) ? "Unknown" : name;
    }

    // ── Combatant resolution ──────────────────────────────────────────────────
    /// <summary>Combatant to credit for something <paramref name="entityId"/>
    /// did: its owner if it's a pet/companion (Esteem → DRK, Eos → SCH, …),
    /// otherwise itself.</summary>
    private unsafe CombatantData? ResolveCombatant(CombatSession session, uint entityId)
    {
        if (entityId == 0 || entityId == NoOwnerSentinel) return null;
        var obj = _objectTable.SearchByEntityId(entityId);
        if (obj != null)
        {
            var ownerId = obj.OwnerId;
            if (ownerId != 0 && ownerId != NoOwnerSentinel && ownerId != entityId)
            {
                var owner = _objectTable.SearchByEntityId(ownerId);
                if (owner != null) { entityId = ownerId; obj = owner; }
            }
        }
        return GetOrCreateCombatant(session, entityId, obj);
    }

    private unsafe CombatantData? GetOrCreateCombatant(CombatSession session, uint entityId, IGameObject? obj)
    {
        if (entityId == 0) return null;
        if (session.Combatants.TryGetValue(entityId, out var existing)) return existing;

        var data = new CombatantData { EntityId = entityId };
        if (obj != null)
        {
            data.Name  = obj.Name.TextValue;
            data.World = GetPlayerWorld(obj);
            data.Type  = DetermineType(entityId, obj);
            if (obj is IBattleChara chara)
                data.ClassJobId = (byte)chara.ClassJob.RowId;
        }

        session.Combatants[entityId] = data;
        return data;
    }

    private CombatantData? GetOrCreateCombatantById(CombatSession session, uint entityId)
    {
        if (entityId == 0 || entityId == NoOwnerSentinel) return null;
        if (session.Combatants.TryGetValue(entityId, out var existing)) return existing;

        var obj = _objectTable.SearchByEntityId(entityId);
        if (obj == null) return null;
        return GetOrCreateCombatant(session, entityId, obj);
    }

    private CombatantType DetermineType(uint entityId, IGameObject obj)
    {
        if (obj is IPlayerCharacter pc)
        {
            if (entityId == (_objectTable.LocalPlayer?.EntityId ?? 0))
                return CombatantType.PartyMember;
            foreach (var member in _partyList)
            {
                if (member.EntityId == entityId)
                    return CombatantType.PartyMember;
            }
            if ((pc.StatusFlags & StatusFlags.PartyMember) != 0)
                return CombatantType.PartyMember;
            return CombatantType.FriendlyPlayer;
        }
        if (obj is IBattleNpc npc)
        {
            var kind = (int)npc.BattleNpcKind;
            if (kind == NpcKindNpcPartyMember) return CombatantType.PartyMember;
            if (kind == NpcKindPet || kind == NpcKindChocobo) return CombatantType.Unknown;
            return CombatantType.Enemy;
        }
        if (obj is IBattleChara)
            return CombatantType.Enemy;
        return CombatantType.Unknown;
    }

    private static string GetPlayerWorld(IGameObject obj)
    {
        if (obj is IPlayerCharacter pc)
            return pc.HomeWorld.Value.Name.ToString();
        return "";
    }

    private string GetZoneName()
    {
        try
        {
            var territory = _dataManager
                .GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                ?.GetRow(_clientState.TerritoryType);
            return territory?.PlaceName.Value.Name.ToString() ?? "Unknown";
        }
        catch { return "Unknown"; }
    }

    // ── Session management ────────────────────────────────────────────────────
    public void SaveSession(CombatSession session)
    {
        if (Store.SavedSessions.Any(s => s.Id == session.Id)) return;
        session.IsSaved = true;
        Store.SavedSessions.Add(session);
        Store.TempSessions.Remove(session);
        SaveStore();
        // A session worth keeping keeps its replay log too.
        try { KeepLog(session); } catch (Exception ex) { _log.Warning($"DamageMeter: keep log failed — {ex.Message}"); }
    }

    // ── Combat log retention ──────────────────────────────────────────────────
    /// <summary>Move a session's combat log to combat_logs/saved/ so retention
    /// never deletes it. Returns "saved", "pending" (fight still running — moved
    /// when it ends), "already" or "missing".</summary>
    public string KeepLog(CombatSession session) => _combatLog.KeepLog(session.Id);
    public bool   IsLogKept(CombatSession session) => _combatLog.IsKept(session.Id);
    public bool   HasLog(CombatSession session)    => _combatLog.HasLog(session.Id);

    public void DeleteSession(CombatSession session)
    {
        Store.TempSessions.Remove(session);
        Store.SavedSessions.Remove(session);
        SaveStore();
    }

    // ── Persistence ───────────────────────────────────────────────────────────
    private void LoadStore()
    {
        try
        {
            if (File.Exists(_storePath))
            {
                var json = File.ReadAllText(_storePath);
                Store = JsonConvert.DeserializeObject<SessionStore>(json) ?? new SessionStore();
                _log.Info($"DamageMeter: Loaded {Store.TempSessions.Count} temp + {Store.SavedSessions.Count} saved sessions.");
            }
        }
        catch (Exception ex)
        {
            _log.Error($"DamageMeter: Failed to load sessions — {ex.Message}");
            Store = new SessionStore();
        }
    }

    public void SaveStore()
    {
        try
        {
            var settings = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };
            var json     = JsonConvert.SerializeObject(Store, Formatting.Indented, settings);
            // Write-then-move so a crash mid-write can't truncate the history.
            var tmp = _storePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _storePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Error($"DamageMeter: Failed to save sessions — {ex.Message}");
        }
    }

    // ── Limit Break detection ─────────────────────────────────────────────────
    // Matches the action's ActionCategory by its English name, "Limit Break".
    // The old check compared the category row id to 8 — a guess that was wrong
    // (8 is not Limit Break), so every LB was credited to whoever pressed it
    // (BROKEN.md #13). The English sheet keeps this locale-independent.
    private bool IsLimitBreakAction(uint actionId)
    {
        if (_limitBreakCache.TryGetValue(actionId, out var cached)) return cached;
        bool result = false;
        try
        {
            var row = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>(Dalamud.Game.ClientLanguage.English)
                ?.GetRowOrDefault(actionId);
            var category = row?.ActionCategory.ValueNullable?.Name.ExtractText();
            result = string.Equals(category, "Limit Break", StringComparison.OrdinalIgnoreCase);
        }
        catch { /* unknown action id — leave false */ }
        _limitBreakCache[actionId] = result;
        return result;
    }

    private CombatantData GetOrCreateLimitBreakCombatant(CombatSession session)
    {
        if (session.Combatants.TryGetValue(LimitBreakEntityId, out var existing))
            return existing;
        var data = new CombatantData
        {
            EntityId   = LimitBreakEntityId,
            Name       = "Limit Break",
            World      = "",
            ClassJobId = 0,
            Type       = CombatantType.PartyMember, // grouped with party so it shows in the main bar
        };
        session.Combatants[LimitBreakEntityId] = data;
        return data;
    }

    // ── Log-message / chat diagnostics ────────────────────────────────────────
    // Diagnostic only: dumps every combat-log message and chat line during an
    // active session into the JSONL combat log so unexplained numbers can be
    // traced back to what the game itself reported.
    private void OnLogMessage(Dalamud.Game.Chat.ILogMessage msg)
    {
        try
        {
            if (ActiveSession == null) return;

            var srcName = msg.SourceEntity?.Name.ToString() ?? "";
            var tgtName = msg.TargetEntity?.Name.ToString() ?? "";
            var srcId   = msg.SourceEntity?.ObjStrId ?? 0;
            var tgtId   = msg.TargetEntity?.ObjStrId ?? 0;

            var sb = new StringBuilder();
            sb.Append('[');
            int n = 0;
            if (msg.Parameters != null)
            {
                foreach (var p in msg.Parameters)
                {
                    if (n++ > 0) sb.Append(',');
                    sb.Append(p);
                    if (n >= 8) break;
                }
            }
            sb.Append(']');

            _combatLog.Write(
                "\"e\":\"log\"," +
                "\"id\":" + msg.LogMessageId + "," +
                "\"srcName\":\"" + CombatLog.Esc(srcName) + "\"," +
                "\"srcId\":" + srcId + "," +
                "\"tgtName\":\"" + CombatLog.Esc(tgtName) + "\"," +
                "\"tgtId\":" + tgtId + "," +
                "\"params\":" + sb);
        }
        catch (Exception ex) { _log.Error($"DamageMeter: LogMessage capture failed — {ex.Message}"); }
    }

    private void OnChatMessage(Dalamud.Game.Chat.IHandleableChatMessage chat)
    {
        try
        {
            if (ActiveSession == null) return;

            var type        = chat.LogKind;
            var raw         = (uint)type;
            var senderText  = chat.Sender?.TextValue ?? "";
            var messageText = chat.Message?.TextValue ?? "";

            var sb = new StringBuilder();
            sb.Append('[');
            bool first = true;
            if (chat.Message != null)
            {
                foreach (var p in chat.Message.Payloads)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(p.Type).Append('"');
                }
            }
            sb.Append(']');

            _combatLog.Write(
                "\"e\":\"chat\"," +
                "\"type\":" + raw + "," +
                "\"typeName\":\"" + CombatLog.Esc(type.ToString()) + "\"," +
                "\"src\":" + (int)chat.SourceKind + "," +
                "\"tgt\":" + (int)chat.TargetKind + "," +
                "\"sender\":\"" + CombatLog.Esc(senderText) + "\"," +
                "\"msg\":\"" + CombatLog.Esc(messageText) + "\"," +
                "\"payloads\":" + sb);
        }
        catch (Exception ex) { _log.Error($"DamageMeter: Chat log capture failed — {ex.Message}"); }
    }

    // ── Dispose ───────────────────────────────────────────────────────────────
    public void Dispose()
    {
        _framework.Update             -= OnFrameworkUpdate;
        _clientState.TerritoryChanged -= OnTerritoryChanged;
        _chatGui.ChatMessage          -= OnChatMessage;
        _chatGui.LogMessage           -= OnLogMessage;
        _dutyState.DutyWiped          -= OnDutyWiped;
        if (ActiveSession != null) EndSession();
        SaveActTracking();
        _hook?.Dispose();
        _useActionHook?.Dispose();
        _actorControlHook?.Dispose();
        _combatLog.Dispose();
        _log.Info("DamageMeter: CombatTracker disposed.");
    }
}

/// <summary>
/// Live view of the ActorControl traffic the tick hook sees, for
/// <c>GET /debug/ticks</c>. Counts every category and keeps the most recent
/// packets of the categories that carry (or might carry) DoT/HoT ticks, so the
/// arg layout can be checked against the real wire without a debugger.
/// Written on the game thread, read from the HTTP thread — hence the lock.
/// </summary>
public sealed class TickDiagnostics
{
    // 0x604/0x605 are the HoT/DoT tick categories and 0x6 is a death notice.
    // 0x17 is the old HPFloatingText tick layout EorzeaCore reads — recorded
    // so it shows up here if the server ever sends it again.
    private static readonly HashSet<uint> Watched = new() { 0x6, 0x17, 0x604, 0x605 };
    private const int Keep = 64;

    private readonly object _gate = new();
    private readonly Dictionary<uint, long> _counts = new();
    private readonly Queue<(DateTime At, uint Entity, uint Cat, uint A1, uint A2, uint A3, uint A4, uint A5)> _recent = new();

    public void Observe(uint entity, uint category, uint a1, uint a2, uint a3, uint a4, uint a5)
    {
        lock (_gate)
        {
            _counts[category] = _counts.GetValueOrDefault(category) + 1;
            if (!Watched.Contains(category)) return;
            _recent.Enqueue((DateTime.UtcNow, entity, category, a1, a2, a3, a4, a5));
            while (_recent.Count > Keep) _recent.Dequeue();
        }
    }

    public string ToJson(string? hookError)
    {
        lock (_gate)
        {
            var sb = new StringBuilder();
            sb.Append("{\"hookInstalled\":").Append(hookError == null ? "true" : "false");
            sb.Append(",\"hookError\":").Append(hookError == null ? "null" : "\"" + CombatLog.Esc(hookError) + "\"");
            sb.Append(",\"categoryCounts\":{");
            bool first = true;
            foreach (var (cat, n) in _counts.OrderByDescending(kv => kv.Value))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("\"0x").Append(cat.ToString("X")).Append("\":").Append(n);
            }
            sb.Append("},\"recent\":[");
            first = true;
            foreach (var r in _recent.Reverse())
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"at\":\"").Append(r.At.ToString("o"))
                  .Append("\",\"entity\":").Append(r.Entity)
                  .Append(",\"category\":\"0x").Append(r.Cat.ToString("X"))
                  .Append("\",\"args\":[").Append(r.A1).Append(',').Append(r.A2).Append(',')
                  .Append(r.A3).Append(',').Append(r.A4).Append(',').Append(r.A5).Append("]}");
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }
}

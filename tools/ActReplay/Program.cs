// Replays an ACT network log through DamageMeter's ACT engine port and prints the
// simulated combined-tick credit per source, for comparison with ACT's own totals.
// Usage: Harness <log> <categories.json> <from HH:mm:ss> <to HH:mm:ss>
using System.Globalization;
using DamageMeter.Act;
using Newtonsoft.Json;

var log   = args[0];
var cats  = JsonConvert.DeserializeObject<Dictionary<uint, string>>(File.ReadAllText(args[1]))!;
var from  = TimeSpan.Parse(args[2]);
var to    = TimeSpan.Parse(args[3]);

ActActionCategory Cat(uint id) => cats.TryGetValue(id, out var n) ? n switch
{
    "Auto-attack" => ActActionCategory.AutoAttack, "Spell" => ActActionCategory.Spell,
    "Weaponskill" => ActActionCategory.Weaponskill, "Ability" => ActActionCategory.Ability,
    "Item" => ActActionCategory.Item, "Limit Break" => ActActionCategory.LimitBreak,
    "System" => ActActionCategory.System, _ => ActActionCategory.Unknown,
} : ActActionCategory.Unknown;

var defs   = ActDefinitions.LoadEmbedded();
var engine = new ActEngine(defs, Cat, id => defs.Status(id)?.Name ?? $"status {id:X}");
// Optional 5th argument: write every DoT/HoT estimate the engine creates (same
// fields as the plugin's "actsim" combat-log events) for side-by-side comparison.
var trace = args.Length > 4 ? new StreamWriter(args[4]) : null;
engine.SimulationCreated += t => trace?.WriteLine(
    $"{t.At:HH:mm:ss.fff}\t{t.SourceId:X}\t{t.TargetId:X}\t{t.StatusId}\t{t.ActionId}\t{t.Potency:F1}\t{t.BuffMultiplier:F4}" +
    $"\t{t.DamagePerPotency:F4}\t{t.LowByte}\t{t.Estimate}\t{t.CritRate:F4}\t{t.DhRate:F4}\t{t.Buffs}");
var names  = new Dictionary<uint, string>();
var info   = new Dictionary<uint, (byte Level, uint Job)>();
void Seen(uint id, DateTime ts) { if (info.TryGetValue(id, out var i)) engine.Observe(id, i.Level, i.Job, ts); }
var owner  = new Dictionary<uint, uint>();
var sim    = new Dictionary<uint, long>();
var simHot = new Dictionary<uint, long>();
var tagged = new Dictionary<uint, long>();
var single = new Dictionary<uint, (long Real, long Sim, int N)>();
var perStatus = new Dictionary<(uint Src, uint Status), (long Sum, int N)>();
var pending = new List<(DateTime At, bool Hot, uint Target, long Amount, uint Hp, uint MaxHp)>();
// Full ACT-style table (optional 6th argument = JSON output path): per combatant
// damage dealt, healed (ACT counts overheal inside "healed"), overheal, damage
// taken, deaths — pets merged into owners, Limit Break separate, as ACT shows it.
var report = new Dictionary<string, Dictionary<string, long>>();
void Add(string who, string key, long v)
{
    if (!report.TryGetValue(who, out var d)) report[who] = d = new();
    d[key] = d.GetValueOrDefault(key) + v;
}
string Who(uint id) => (id & 0xF0000000) == 0x10000000 || owner.ContainsKey(id)
    ? names.GetValueOrDefault(Own(id), Own(id).ToString("X")) : names.GetValueOrDefault(id, id.ToString("X"));
bool IsPlayer(uint id) => (Own(id) & 0xF0000000) == 0x10000000;
long OverHeal(long amount, uint hp, uint max) { long missing = hp <= max ? max - hp : 0; return amount >= missing ? amount - missing : 0; }
DateTime last = DateTime.MinValue;
long combinedTotal = 0, simTotal = 0, droppedTicks = 0;

uint Hex(string s) => uint.Parse(s, NumberStyles.HexNumber);
uint Own(uint id) => owner.TryGetValue(id, out var o) && o != 0 ? o : id;

void Flush()
{
    foreach (var p in pending)
    {
        var credits = engine.SimulateCombinedTick(p.At, p.Hot, p.Target, p.Amount, p.Hp, p.MaxHp);
        if (credits.Count == 0) droppedTicks++;
        if (credits.Count == 1 && !p.Hot && p.Amount > 0)
        {
            var k = Own(credits[0].SourceId);
            single[k] = (single.GetValueOrDefault(k).Real + p.Amount, single.GetValueOrDefault(k).Sim + credits[0].Amount, single.GetValueOrDefault(k).N + 1);
        }
        foreach (var c in credits)
        {
            if (p.Hot) { Add(Who(c.SourceId), "healed", c.Amount); Add(Who(c.SourceId), "overheal", c.Overheal); }
            else { Add(Who(c.SourceId), "damage", c.Amount); if (IsPlayer(c.TargetId)) Add(Who(c.TargetId), "taken", c.Amount); }
            var ks = (Own(c.SourceId), c.StatusId);
            perStatus[ks] = (perStatus.GetValueOrDefault(ks).Sum + c.Amount, perStatus.GetValueOrDefault(ks).N + 1);
            var d = p.Hot ? simHot : sim;
            d[Own(c.SourceId)] = d.GetValueOrDefault(Own(c.SourceId)) + (p.Hot ? c.Amount - c.Overheal : c.Amount);
            if (!p.Hot) simTotal += c.Amount;
        }
    }
    pending.Clear();
}

foreach (var line in File.ReadLines(log))
{
    var f = line.Split('|');
    if (f.Length < 3 || !DateTime.TryParse(f[1], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var ts)) continue;
    var local = DateTimeOffset.Parse(f[1], CultureInfo.InvariantCulture).TimeOfDay;
    if (local > to) break;

    // ACT: deferred ticks run once a line with a newer timestamp arrives.
    if (ts != last && pending.Count > 0 && (ts - pending[0].At).TotalMilliseconds > 10) Flush();
    last = ts;
    engine.Clean(ts);

    switch (f[0])
    {
        case "03":   // add combatant: id, name, job(hex), level(hex), owner
            names[Hex(f[2])] = f[3];
            info[Hex(f[2])] = ((byte)Hex(f[5]), Hex(f[4]));
            engine.Observe(Hex(f[2]), (byte)Hex(f[5]), Hex(f[4]), ts);
            if (f[6] != "0000" && f[6] != "0") owner[Hex(f[2])] = Hex(f[6]);
            break;
        case "01":   // territory change: ACT wipes everything when the zone id differs
            engine.ZoneChanged(Hex(f[2]));
            break;
        case "04":   // remove combatant (despawn): ACT resets its state
            engine.Despawned(Hex(f[2]));
            break;
        case "21" or "22":
        {
            if (f.Length < 46) break;
            var entries = new List<ActEngine.Entry>();
            for (int b = 8; b < 24; b += 2)
            {
                var text = f[b].PadLeft(8, '0') + f[b + 1].PadLeft(8, '0');
                var kind = Convert.ToByte(text.Substring(6, 2), 16);
                if (kind == 0) continue;
                entries.Add(new ActEngine.Entry
                {
                    Kind = kind,
                    Param0 = Convert.ToByte(text.Substring(4, 2), 16), Param1 = Convert.ToByte(text.Substring(2, 2), 16),
                    Param2 = Convert.ToByte(text.Substring(0, 2), 16), Flags1 = Convert.ToByte(text.Substring(14, 2), 16),
                    Flags2 = Convert.ToByte(text.Substring(12, 2), 16), Value = Convert.ToUInt16(text.Substring(8, 4), 16),
                    Index = (byte)((b - 8) / 2),
                });
            }
            Seen(Hex(f[2]), ts); Seen(Hex(f[6]), ts);
            uint.TryParse(f[24], out var thp); uint.TryParse(f[25], out var tmax);
            uint.TryParse(f[34], out var shp); uint.TryParse(f[35], out var smax);
            var healCredits = engine.OnActionEffect(ts, Hex(f[2]), Hex(f[4]), Hex(f[6]), int.Parse(f[45]), entries.ToArray(), thp, tmax, shp, smax);
            if (local >= from)
            {
                uint src = Hex(f[2]), tgt = Hex(f[6]), aid = Hex(f[4]);
                var who = Cat(aid) == ActActionCategory.LimitBreak ? "Limit Break" : Who(src);
                foreach (var e in entries)
                {
                    if (e.Kind is 3 or 5 or 6 && !e.IsSourceEntry)
                    {
                        Add(who, "damage", e.Amount);
                        if (IsPlayer(tgt)) Add(Who(tgt), "taken", e.Amount);
                    }
                }
                // Heals exactly as the engine attributes them (ACT's proc / Unknown / overheal rules).
                foreach (var hc in healCredits)
                {
                    var healer = who == "Limit Break" ? who : hc.Unknown ? "Unknown" : Who(hc.SourceId);
                    Add(healer, "healed", hc.Amount);
                    Add(healer, "overheal", hc.Overheal);
                }
            }
            break;
        }
        case "26":   // status add: statusId, name, duration, source, srcName, target, tgtName, param
            Seen(Hex(f[5]), ts); Seen(Hex(f[7]), ts);
            engine.StatusAdded(ts, Hex(f[7]), Hex(f[5]), Hex(f[2]),
                double.Parse(f[4], CultureInfo.InvariantCulture), (ushort)Hex(f[9]));
            break;
        case "25" when local >= from:   // death: target, name, killer
            if (IsPlayer(Hex(f[2]))) Add(Who(Hex(f[2])), "deaths", 1);
            break;
        case "30":
            engine.StatusRemoved(Hex(f[7]), Hex(f[5]), Hex(f[2]));
            break;
        case "24":   // DoT/HoT: target, name, DoT|HoT, buff, amount, curHp, maxHp, ..., source at [17]
        {
            if (local < from) break;
            var amount = (long)Hex(f[6]);
            var hot    = f[4] == "HoT";
            if (f[5] != "0")
            {
                var src = f.Length > 17 && f[17].Length > 0 ? Own(Hex(f[17])) : 0;
                if (!hot) tagged[src] = tagged.GetValueOrDefault(src) + amount;
                uint.TryParse(f[7], out var thp2); uint.TryParse(f[8], out var tmax2);
                if (src != 0)
                {
                    if (hot) { Add(Who(src), "healed", amount); Add(Who(src), "overheal", OverHeal(amount, thp2, tmax2)); }
                    else { Add(Who(src), "damage", amount); if (IsPlayer(Hex(f[2]))) Add(Who(Hex(f[2])), "taken", amount); }
                }
                break;
            }
            if (!hot) combinedTotal += amount;
            uint.TryParse(f[7], out var hp); uint.TryParse(f[8], out var mhp);
            pending.Add((ts, hot, Hex(f[2]), amount, hp, mhp));
            break;
        }
    }
}
Flush();

Console.WriteLine($"definitions: {defs.Actions.Count} actions, {defs.Statuses.Count} statuses");
Console.WriteLine($"combined DoT damage from server {combinedTotal:N0}; ACT-style estimate {simTotal:N0}; combined ticks with no estimate {droppedTicks}");
Console.WriteLine($"{"source",-22} {"sim DoT",10} {"tagged",10} {"sim+tag",10} {"sim HoT",10}");
foreach (var id in sim.Keys.Union(tagged.Keys).Union(simHot.Keys).Where(i => (i & 0xF0000000) == 0x10000000).OrderByDescending(i => sim.GetValueOrDefault(i)))
    Console.WriteLine($"{names.GetValueOrDefault(id, id.ToString("X")),-22} {sim.GetValueOrDefault(id),10:N0} {tagged.GetValueOrDefault(id),10:N0} {sim.GetValueOrDefault(id) + tagged.GetValueOrDefault(id),10:N0} {simHot.GetValueOrDefault(id),10:N0}");
Console.WriteLine("single-DoT ticks (real vs estimate):");
foreach (var (id, v) in single.OrderByDescending(x => x.Value.N))
    Console.WriteLine($"  {names.GetValueOrDefault(id, id.ToString("X")),-22} n={v.N,4} real {v.Real,10:N0} est {v.Sim,10:N0} ratio {(double)v.Sim / v.Real:F3}");
Console.WriteLine("per DoT/HoT estimate (source, status): total / ticks");
foreach (var ((src, st), v) in perStatus.Where(x => (x.Key.Src & 0xF0000000) == 0x10000000).OrderBy(x => x.Key.Src))
    Console.WriteLine($"  {names.GetValueOrDefault(src, src.ToString("X")),-22} {defs.Status(st)?.Name ?? st.ToString(),-22} {v.Sum,10:N0} / {v.N}");
trace?.Dispose();
if (args.Length > 5) File.WriteAllText(args[5], JsonConvert.SerializeObject(report, Formatting.Indented));

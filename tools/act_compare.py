"""Compare ACT's latest encounter (via OverlayPlugin) with DamageMeter's latest session.

Usage: python -I tools/act_compare.py [session_id]

Every column ACT shows, side by side with DamageMeter in BOTH views:
  ACT-compatible (should match ACT) and DamageMeter (the game's real numbers).
ACT's "healed" and HPS include overheal; DamageMeter's own healing is effective
healing, so its "healed" here is shown as effective + overheal for a like-for-like
total, and its overheal % is from its own (real-HP) overheal figure.
Players are matched by name (ACT shows "YOU" for the local player).
"""
import json, os, sys, urllib.request
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from act_overlay import latest_combat_data

API = "http://localhost:17778"
def get(p): return json.load(urllib.request.urlopen(API + p, timeout=10))
def num(v):
    try: return float(str(v).replace(",", "").replace("%", "").replace("--", "0") or 0)
    except ValueError: return 0.0

act = latest_combat_data(4.0)
if not act:
    sys.exit("No CombatData from OverlayPlugin - ACT has no encounter yet (fight once, then rerun).")
enc = act["Encounter"]
if len(sys.argv) > 1:
    sid = sys.argv[1]
else:
    hist = get("/history/temp"); hist = hist if isinstance(hist, list) else hist.get("sessions", hist)
    sid = hist[0]["id"]

views = {m: {c["name"]: c for c in get(f"/history/{sid}/combatants?mode={m}")["combatants"]} for m in ("act", "dm")}
dur = get(f"/history/{sid}?mode=act")["durationSeconds"]
act_dur = num(enc.get("DURATION"))
print(f"ACT  {enc.get('title')}  {act_dur:.0f}s   |   DamageMeter {sid}  {dur:.1f}s")
if abs(act_dur - dur) > 3:
    print("!! durations differ by more than 3 s - ACT may have split this fight into several encounters;"
          " totals below are not comparable.")

local = next((c for c in views["act"].values() if c["type"] == "PartyMember" and c["name"] not in act["Combatant"]), None)

def pct(ours, theirs): return (ours - theirs) / theirs * 100 if theirs else 0.0

rows = []
for name, a in act["Combatant"].items():
    key = local["name"] if name == "YOU" and local else name
    if key not in views["act"]:
        continue
    o, d = views["act"][key], views["dm"][key]
    rows.append((key, a, o, d))
rows.sort(key=lambda r: -num(r[1].get("damage")))

def table(title, fmt, getter):
    print(f"\n{title}")
    print(f"  {'player':20s} {'ACT':>13} {'ACT-mode':>13} {'diff':>8}   {'DamageMeter':>13}")
    for key, a, o, d in rows:
        av, ov, dv = getter(a, o, d)
        if av == 0 and ov == 0 and dv == 0:
            continue
        print(f"  {key[:20]:20s} {fmt(av):>13} {fmt(ov):>13} {pct(ov, av):>+7.2f}%   {fmt(dv):>13}")

whole = lambda v: f"{v:,.0f}"
dec   = lambda v: f"{v:,.1f}"
table("Damage dealt", whole, lambda a, o, d: (num(a.get("damage")), o["totalDamageDealt"], d["totalDamageDealt"]))
table("DPS (encounter)", dec, lambda a, o, d: (num(a.get("encdps")), o["dps"], d["dps"]))
table("Healed (incl. overheal, ACT's definition)", whole,
      lambda a, o, d: (num(a.get("healed")), o["totalHealingDone"], d["totalHealingDone"] + d["totalOverhealingDone"]))
table("HPS (incl. overheal)", dec,
      lambda a, o, d: (num(a.get("enchps")), o["hps"], (d["totalHealingDone"] + d["totalOverhealingDone"]) / dur if dur else 0))
table("Overheal %", dec,
      lambda a, o, d: (num(a.get("OverHealPct")),
                       o["totalOverhealingDone"] / o["totalHealingDone"] * 100 if o["totalHealingDone"] else 0,
                       d["totalOverhealingDone"] / (d["totalHealingDone"] + d["totalOverhealingDone"]) * 100
                       if (d["totalHealingDone"] + d["totalOverhealingDone"]) else 0))
table("Damage taken", whole, lambda a, o, d: (num(a.get("damagetaken")), o["totalDamageTaken"], d["totalDamageTaken"]))
table("Deaths", whole, lambda a, o, d: (num(a.get("deaths")), o.get("deaths", 0), d.get("deaths", 0)))

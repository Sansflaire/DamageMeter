"""Compare ACT's latest encounter (via OverlayPlugin) with DamageMeter's latest session.

Usage: python -I tools/act_compare.py [session_id]

ACT side: OverlayPlugin CombatData (tools/act_overlay.py) — ACT's own displayed numbers,
including its simulated DoT values. DamageMeter side: http://localhost:17778.
Players are matched by name (ACT shows "YOU" for the local player).
"""
import json, os, sys, urllib.request
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from act_overlay import latest_combat_data

API = "http://localhost:17778"
def get(p): return json.load(urllib.request.urlopen(API + p, timeout=10))
def num(v):
    try: return float(str(v).replace(",", ""))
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
sess = get(f"/history/{sid}")

print(f"ACT  {enc.get('title')}  duration {enc.get('duration')} ({num(enc.get('DURATION')):.0f}s)  "
      f"total {int(num(enc.get('damage'))):,}  encdps {num(enc.get('encdps')):,.1f}")
print(f"DM   {sid}  duration {sess['durationSeconds']}s")

dm = {c["name"]: c for c in sess["combatants"] if c["type"] == "PartyMember"}
rows = []
for name, c in act["Combatant"].items():
    dmc = dm.get(name)
    if dmc is None and name == "YOU":
        # ACT labels the local player "YOU"; match by job.
        dmc = next((d for d in dm.values() if d["name"] not in act["Combatant"]), None)
    if dmc is None: continue
    rows.append((name if name != "YOU" else dmc["name"], c.get("Job", ""),
                 int(num(c.get("damage"))), dmc["totalDamageDealt"],
                 num(c.get("encdps")), dmc["dps"]))
print(f"{'player':22s} {'job':>4} {'ACT dmg':>11} {'DM dmg':>11} {'diff%':>7} {'ACT dps':>9} {'DM dps':>9} {'diff%':>7}")
for n, job, ad, dd, ap, dp in sorted(rows, key=lambda r: -r[2]):
    pd = (dd - ad) / ad * 100 if ad else 0
    pp = (dp - ap) / ap * 100 if ap else 0
    print(f"{n[:22]:22s} {job:>4} {ad:>11,} {dd:>11,} {pd:>6.2f}% {ap:>9,.1f} {dp:>9,.1f} {pp:>6.2f}%")

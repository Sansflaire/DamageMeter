"""Build the action-category map tools/ActReplay needs, from an ACT network log.

Usage: python -I tools/act_categories.py <Network_*.log copy> <out.json>

Looks up every action id used in lines 21/22 through the ClaudeAccessXIV Brain
(GET /game/action/{id}, port 42000). Capped at 1000 ids; stops after 15
consecutive failures.
"""
import json, sys, urllib.request

ids = set()
for line in open(sys.argv[1], encoding="utf-8"):
    f = line.split("|")
    if f[0] in ("21", "22") and len(f) > 4:
        ids.add(int(f[4], 16))
out, fails = {}, 0
for aid in sorted(ids)[:1000]:
    if aid >= 0x2000000:
        out[aid] = "Item"; continue
    try:
        out[aid] = json.load(urllib.request.urlopen(f"http://localhost:42000/game/action/{aid}", timeout=3)).get("ActionCategory", "")
        fails = 0
    except Exception:
        out[aid] = ""; fails += 1
        if fails >= 15:
            sys.exit("Brain not answering - stopped after 15 failures.")
json.dump(out, open(sys.argv[2], "w"))
print(f"{len(out)} actions")

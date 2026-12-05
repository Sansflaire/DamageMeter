# DamageMeter

A real-time damage meter plugin for Final Fantasy XIV, built on the Dalamud plugin framework.

Tracks damage, healing, and other combat metrics live during any fight — solo, light party, full party, or alliance raid — and stores your past sessions for review.

---

## Features

### Live Meter View
- Colored bars updated in real time from the game's own combat packets
- Sorted by selected metric (highest first)
- Job icon + player name + @server on the left; value and % on the right
- Hover any row for a full stat breakdown tooltip

### Meter Types (dropdown in window)
| Type | Description |
|------|-------------|
| Damage Dealt | Total damage over the fight |
| DPS | Damage per second (total ÷ duration) |
| Healing Done | Total HP restored |
| HPS | Healing per second |
| Overhealing | Healing wasted on full-HP targets |
| Damage Taken | Total damage received |
| Avoidable Dmg Taken | Damage from AoE hits that could have been avoided |

### Accuracy
- **Real DoT and HoT ticks** for everyone in the party, read from the server's tick packets — not estimated. When the server sends several DoTs on one target as a single combined tick, the amount is split between them by potency, and the parts always add up to the real number.
- **Pets and summons** are credited to their owner; **Duty Support / Trust** NPCs count as party members.
- **Self-heals and reflected damage** go to the right player (Holy Spirit's heal, Bloodwhetting, Vengeance-style retaliation).
- **Potions and other items** get their own rows instead of colliding with abilities.
- **Fights don't split when you die**: a pull ends only once the whole party is out of combat, and its timer stops at the last hit.
- **Instance summaries** use summed combat time, so walking between packs doesn't drag DPS down.

### Two ways to count DoTs: DamageMeter or ACT
Settings → Accuracy. When several DoTs sit on one target, the server sends their damage as one number.
- **DamageMeter** (default) splits the real number between them, so the totals are exactly what the server dealt.
- **ACT-compatible** uses ACT's own per-DoT estimate (a port of the ACT FFXIV plugin's maths and data), so your numbers match ACT, the raiding standard.

In ACT-compatible mode healing also follows ACT: "Healing Done" and HPS include overheal (as ACT's Healed column does), with ACT's overheal and heal-proc rules.

Both are recorded for every fight, so switching also changes how past fights read.

### Breakdown Popup
Right-click a row: per-ability hits, total, per-second, average, min / max, **crit % and direct-hit %**, overheal, damage taken, and a **Deaths** tab showing the last 12 seconds before each death (every hit and heal, with HP % after each).

### Overheal on healing bars
On the Healing Done and HPS meters each bar shows the player's total healing: **green** is effective healing, **yellow** is overheal. Turn it off in Settings → Display ("Show overheal on healing bars"). Overhealing also has its own meter.

### Bar Colors
Red for damage, green for healing, blue for damage taken — all fully customizable per type.

### Content Scaling
- 4 / 8-man parties: single flat list
- 24-man alliance raids: collapsible "My Party" and "Alliance" groups

### Session History
- Up to 20 recent sessions stored automatically (configurable)
- Oldest session is pruned when the limit is reached
- **Manual save**: click Save in the History window to keep a session permanently
- Load any past session into the meter view with one click
- Sessions named `ZoneName_yyyy-MM-dd_HH-mm-ss`

### Settings
- **Display**: full name / initials, @server suffix, job icons, row height
- **Values**: show raw number, show %, or both
- **Bar Colors**: per-type color picker with alpha
- **Window**: style preset (Classic / Minimal / Modern), opacity, lock position
- **History**: max temp session count, clear all

---

## Commands

| Command | Action |
|---------|--------|
| `/dm` | Toggle main meter window |
| `/dmhistory` | Open session history |
| `/dmsettings` | Open settings |

---

## Installation

This plugin is distributed as a custom Dalamud plugin.

1. In-game: `/xlsettings` → **Experimental** → Custom Plugin Repositories
2. Add the repo URL (see Releases page)
3. `/xlplugins` → search "DamageMeter" → Install

Or for local dev builds:
1. `dotnet build` in `src/`
2. `/xlsettings` → Experimental → Dev Plugin Locations → add the DLL path

---

## Technical Notes

- Uses Dalamud API Level 14, targeting .NET 10 / x64
- Hooks `ActionEffectHandler.Addresses.Receive` to capture all action effects
- Session data stored as JSON in the Dalamud plugin config directory
- No third-party dependencies beyond what Dalamud provides

---

## Author

**Sansflaire**

---

## Disclaimer

For entertainment and informational use only. DPS meters can cause social friction — be mindful of how you use this data in group content.

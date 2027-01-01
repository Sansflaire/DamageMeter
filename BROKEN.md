# DamageMeter — Catalog of Things I Broke

Sansflaire's standing order: **every time I (Claude) break something, mess something up,
ship a bad fix, or hand him bad instructions, log it here**. Then read this file
before every change, build, commit, push, or "this is fixed" claim in this repo —
no exceptions. The file grows, never shrinks.

The point isn't punishment, it's preventing repeats. Each entry must answer:
1. **What happened** — concrete symptom Sansflaire or a user saw.
2. **Why it happened** — the actual root cause, not the surface explanation.
3. **How to never repeat it** — the rule, check, or habit that catches it next time.

---

## 1. Told Sansflaire to type `/xlrestart` — shut his game down

**Date:** 2026-06-15

**What:** After deploying a DamageMeter rebuild I told Sansflaire "type `/xlrestart`
DamageMeter" so the new DLL would load. The command tore the whole game/Dalamud
session down rather than reloading just the dev plugin.

**Why:** I treated `/xlrestart` like a hot-reload command without verifying its
actual scope. There is already global guidance to prefer per-plugin reload
mechanisms; I ignored it and reached for the heaviest hammer.

**Rule going forward** (also written into `~/.claude/CLAUDE.md` and project
memory): **never** instruct Sansflaire to type `/xlrestart`. To reload a dev plugin
after a rebuild, suggest in order:
1. Wait — Dalamud often hot-reloads dev plugins on DLL change.
2. `/xlplugins` → find the plugin → Disable, then Enable.
3. `/xldev` Plugins panel → per-plugin reload button.
4. If a full Dalamud restart is genuinely required, ask Sansflaire to close and
   reopen XIVLauncher himself; do not write the command in chat.

---

## 2. v0.2.7 FlyText dedup window 350 ms — swallowed bard DoT ticks

**Date:** shipped 2026-06-10, diagnosed 2026-06-13/15.

**What:** Bard's Caustic Bite and Stormbite DoT ticks were under-counted ~97%.
A 31-minute summary session showed 19 confirmed DoT applications (~285 expected
ticks) but only 7 captured.

**Why:** The value-based FlyText dedup buffer pushed every ActionEffect damage
value (direct hits, AoEs, everything) and used a 350 ms expiry window. Two
compounding mistakes:
- The buffer was polluted with direct-hit values that fire `Damage*` FlyText
  the plugin doesn't consume, so those entries sat un-dedup'd and collided
  with later DoT-tick values.
- 350 ms was way too short. Combat-log capture proved FlyText for damage
  numbers consistently arrives 600–1000 ms behind the originating ActionEffect
  because the game queues them visually.

**Rule going forward:**
- When dedup or matching ActionEffect ↔ FlyText events, **measure the actual
  inter-event delay in a live combat log first**. Don't guess at window sizes.
- Any buffer used for kind-X dedup must only contain values from events that
  produce kind-X FlyText. Pushing "all damage" into a buffer consumed only by
  `AutoAttackOrDot*` is a scoping bug regardless of window length.

---

## 3. Silently dropped any ActionEffect that arrived before `InCombat` flipped

**Date:** shipped pre-0.2.10, diagnosed 2026-06-15.

**What:** Bard's opening Stormbite (instant cast, ~11k initial + DoT
application) was completely absent from the meter even though ACT, the in-game
combat log, and the game UI all showed it landed. Caustic Bite cast a moment
later was captured correctly.

**Why:** `OnReceiveActionEffect` only processed effects when
`ActiveSession != null`, and `ActiveSession` was only created from the
framework tick when `ConditionFlag.InCombat` flipped true. The flag fires a
few hundred ms after the first damage exchange, which is long enough to lose
an instant-cast pre-pull. The packet arrived, found no session, and was
dropped without a log line.

**Rule going forward:**
- For any event that should always be captured if it involves the local
  player, **the hook itself decides whether to start a session**, not a
  framework-tick condition poll. ConditionFlag.InCombat is a useful coarse
  signal but never the only one.
- When a user says "X is missing entirely" and the tooling shows X happened,
  the first suspect is a silent drop at a hook entry guard. Add a log line
  there before assuming the issue is downstream.

---

## 4. Off-by-one in `EffectKind` (14/15/16) — masked DoT application detection

**Date:** shipped 0.2.6 accuracy pass, diagnosed 2026-06-15.

**What:** Per-DoT attribution required detecting `ApplyStatusEffectTarget` to
know when the local player applied a DoT to a target. The enum had
`GpGain=14, ApplyStatusEffectTarget=15, ApplyStatusEffectSource=16` —
shifted by one from the actual byte values. Bards have no GP gauge, so
slot-1 entries on Caustic Bite (which the combat log showed as `kind=14,
val=1200`) couldn't possibly be GpGain; 1200 is the Caustic Bite status id
and the kind has to be ApplyStatusEffectTarget.

**Why:** The 0.2.6 pass rewrote 3 / 4 / 5 / 6 from a previous wrong layout
and got those right, but kept the wrong values for 14–16. Cross-checking
stopped at the kinds we actively used in the switch statement.

**Rule going forward:**
- When fixing an enum, ground-truth **every byte value the codebase touches
  AND every value adjacent to it**. The next reader assumes the whole table
  is right, not just the cell that was hot.
- Cross-reference against `FFXIV_ACT_Plugin/decompiled/parse/.../EffectEntryType.cs`
  — it's the authoritative reference and is checked into this repo.

---

## 5. Lowercased the session ID before lookup in `/history/{id}` HTTP route

**Date:** present in current StatusApi.cs as of 2026-06-15. Not yet shipped a
fix; logging here so I don't pretend `/history/{id}` works during diagnostics.

**What:** `GET http://localhost:17778/history/Thavnair_2026-06-15_08-14-05`
returns `{"error":"session not found"}` even though the session exists.

**Why:** `StatusApi.HandleRequest` does
`path = ctx.Request.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant()`. The
session IDs stored in `Tracker.Store` keep original casing (e.g.
`Thavnair_…` with a capital T), and `FindSession` compares with `==`. The
lookup always misses on mixed-case IDs.

**Rule going forward:**
- Don't lowercase the entire URL when only the route prefix needs to be
  case-insensitive — match the route segment, then preserve original casing
  for parameter segments.
- When a diagnostic API "doesn't work" during debugging, check the API
  parsing before re-investigating the data — it cost me a few rounds here.

---

## 6. Used `IFlyTextGui` as the DoT-tick data source

**Date:** entered the codebase in 0.2.6, diagnosed 2026-06-15.

**What:** Bard DoTs (Stormbite, Caustic Bite) consistently went missing or
under-counted. After fixing the dedup buffer + window in 0.2.10, a clean
11-second test fight still recorded **zero** DoT damage — and yet ACT showed
3 Stormbite + 2 Caustic Bite ticks for the same fight, and FFXIV's in-game
combat log also showed the DoT activity. The combat-log JSONL I added for
diagnostics captured every FlyText event the plugin received: not one had a
value or kind consistent with a DoT tick. So the ticks were definitely
landing — the plugin just wasn't seeing them.

**Why:** `IFlyTextGui.FlyTextCreated` only fires when FFXIV actually renders
the floating number popup above a target. Whether that popup renders is
gated by the user's in-game Pop-up Text settings (System Configuration →
Character Configuration → Log Window → Pop-up Text). If "continuous damage"
text is disabled, the floating number never appears and the Dalamud event
never fires — *but the damage still happens server-side and still shows up
in the combat log and in ACT (which reads packets directly)*. So FlyText is
"the things the player can see floating on screen," not "everything that
deals damage." Treating it as a damage source was structurally wrong.

I then doubled down by telling Sansflaire "your pop-up setting is off" — but
that's just the symptom. The fix isn't to push his game settings around; the
fix is to stop using a display-layer event for combat-data capture.

**Rule going forward:**
- **Never use `IFlyTextGui` as a *source of truth* for combat events.** It's
  a UI signal. Use it only for things that are inherently UI ("did the
  player see this popup"), never for "did this damage happen."
- **For combat data the user can verify from their in-game combat log,
  capture it from the same path FFXIV uses for the combat log** —
  `IChatGui.ChatMessage` with the combat XivChatType variants, or hook the
  EffectResult network packet, or port the DoTSimulator (compute ticks from
  status applications + caster stats, FFXIV_ACT_Plugin's approach). FlyText
  is downstream of all of these and can be silently filtered by client
  settings.
- **When a user shows the in-game combat log as proof of activity the
  plugin missed, that's a near-certain sign the plugin is reading from the
  wrong layer.** Don't argue the user's game settings — find the canonical
  data source.

---

## 7. Per-DoT FlyText attribution credited misaligned values to live DoTs

**Date:** shipped 2026-06-15 (the same commit that added per-DoT attribution),
diagnosed 2026-06-15.

**What:** Sansflaire's 13-second test pull showed Stormbite total = 20,958 and
Caustic Bite total = 20,027 in the meter, both higher than reality. ACT
showed Stormbite initial = 11,131 (one direct hit) and Caustic Bite initial
= 13,791 (one direct hit). The extra 9,827 on Stormbite and 6,236 on Caustic
Bite were the user's Shot crit and a plain Shot — auto-attacks whose
ActionEffect arrived at t=1,898 ms and t=4,942 ms, but whose FlyText events
didn't fire until t=6,509 ms. The 2,000 ms dedup window already expired so
the unmatched FlyTexts cascaded into `PickActiveDotForTick`, which happily
credited them to the oldest active DoT.

**Why:** Two compounding bad assumptions on my part:

- I treated "FlyText dedup missed" as equivalent to "this must be a DoT
  tick." That conflation is the bug. FlyText for *any* damage can be queued
  arbitrarily long behind earlier popups (the visual stagger is unbounded
  in busy combat). An unmatched damage FlyText could be a DoT tick, a
  late-arriving auto-attack popup, a late ability hit, an enemy's hit on
  you — anything. Without source/target IDs on the event, we cannot tell.
- I then routed these "DoT ticks" through `PickActiveDotForTick`, which
  always returns *some* active DoT if any are running. The attribution
  pipeline had no "this looks wrong, drop it" exit. Any leaked value found
  a home.

**Rule going forward:**
- **A fallback that always succeeds is not a fallback, it's a bug
  generator.** Per-DoT attribution must be able to say "I don't know whose
  tick this is, discard." When the source signal can't be trusted, *don't
  credit anything*.
- **FlyText-based DoT credit is now disabled in code.** Unmatched damage
  FlyTexts are dropped silently. DoT capture moves to the chat-log path
  exclusively (or, if that proves insufficient, to DoTSimulator).
- **When fixing one mis-credit problem, double-check you haven't built a
  worse mis-credit pipeline downstream.** v0.2.10 widened the dedup window
  to fix v0.2.9's inflation, then immediately added a per-DoT fallback
  that re-introduced inflation in a different shape. The next reviewer
  (future-me) should ask "what does this do when the input is wrong?"

---

## 8. Build target only copied managed `SkiaSharp.dll`, not native `libSkiaSharp.dll` — plugin failed to load

**Date:** 2026-07-25

**What:** Plugin refused to load with
`Error while loading DamageMeter, failed to bind and call the plugin constructor`.
Stack trace pointed to `MeterCanvas..ctor` line 138 — the field initializer
`private readonly SKPaint _p = new() { ... }`. The managed SkiaSharp assembly
resolved fine but the `SKPaint` constructor throws when the native
`libSkiaSharp.dll` P/Invoke target isn't discoverable next to the managed DLL.

**Why:** The `CopyToDevPlugins` MSBuild target in `DamageMeter.csproj` only
copied `$(OutputPath)SkiaSharp.dll` (managed) to the plugin folder. The native
`libSkiaSharp.dll` lives at `$(OutputPath)runtimes\win-x64\native\` — Dalamud
loads plugin DLLs from the plugin folder directly, so the `runtimes\...\native`
convention is NOT probed, and the native P/Invoke fails at first Skia call.
The plugin folder had `SkiaSharp.dll` but no `libSkiaSharp.dll` anywhere, so
`SKPaint`'s ctor threw and the whole plugin ctor blew up.

**Rule going forward:**
- **Any plugin that references a NuGet package with a native `runtimes/<rid>/native/`
  payload MUST copy the native binaries to the plugin folder alongside the
  managed DLL.** SkiaSharp, SQLitePCLRaw, gRPC, MagickImage, etc. all fall into
  this trap. Dalamud does not honor NuGet's runtimes probing convention for
  dev plugins loaded from a flat folder.
- The csproj `AfterTargets="Build"` copy step now includes:
  `$(OutputPath)runtimes\win-x64\native\libSkiaSharp.dll` → plugin folder.
- **Verify next to the plugin DLL after every Release build**: `ls devPlugins/DamageMeter/`
  should show `libSkiaSharp.dll` alongside `SkiaSharp.dll`. If either is missing,
  the plugin will refuse to load with the constructor-invocation error above.
- If a future build target adds a new SkiaSharp-adjacent native (e.g. HarfBuzz
  for text shaping), copy it the same way — the failure mode is identical.

---

## 9. Claimed "Dalamud can't see DoT tick packets" — built a simulator instead of reading them

**Date:** claim written into `DoTSimulator.cs` 2026-06 (shipped in 0.2.8),
found 2026-12-03 while comparing against the EorzeaCore damage meter.

**What:** The `DoTSimulator.cs` header said ACT reads DoT ticks from network
packets and "Dalamud doesn't expose that path." On that basis the plugin
*invented* DoT damage: it scheduled fake 3 s ticks from the local player's
initial hit and rolled crits with a random number generator. Consequences:
party members' DoTs were never counted at all, HoTs were never counted except
through the FlyText path BROKEN #6 had already condemned, ground effects
(Salted Earth, Doton, Asylum) were missing, and even the local player's DoT
totals were estimates that moved between identical pulls.

**Why:** I never checked. `FFXIVClientStructs.FFXIV.Client.Network.PacketDispatcher.HandleActorControlPacket`
has a signature address and a delegate in the very ClientStructs decompile
that sits in this repo (`FFXIVClientStructs_decompiled/.../PacketDispatcher.cs`).
Every DoT/HoT tick the server sends arrives through it as ActorControl
category `0x605` (DoT) / `0x604` (HoT): `arg1` = status id (0 when the server
combined several DoTs into one tick), `arg2` = amount, `arg3` = source entity.
ACT's line-24 `DoTHoT` events are this packet. I reasoned from "ACT uses
Machina" to "a plugin can't", which is exactly the "assume when you must
know" failure.

**Nearly repeated it the same day:** my first draft of the fix copied
EorzeaCore's layout (category `0x17`, `arg2` = 3/4, `arg3` amount, `arg4`
source) because "a shipping plugin uses it." That is Sapphire's old
`HPFloatingText` layout. Machina/ACT and the NativeMeters plugin both use
`0x604/0x605` with the layout above — two independent current parsers
agreeing beat one competitor's binary. A competitor shipping something is
not proof it works.

**Rule going forward:**
- **Before writing "X can't be done from Dalamud", grep the ClientStructs
  decompile for the function that handles X.** The game client has to process
  every packet it renders; there is almost always a hookable handler.
- **Never fabricate combat numbers when the real ones exist.** A simulator
  is only acceptable for *splitting* a real, combined server value between
  candidates — the total must always equal what the server sent.
- When a competitor plugin shows a capability we "can't" have, decompile it
  before arguing it's impossible — and then cross-check its details against
  at least one other independent source before copying them.

---

## 10. Shipped 0.3.0's combined-tick split on an unverified potency table

**Date:** shipped 2026-12-03 (0.3.0), reported the same day ("classes with DoTs are off").

**What:** Sansflaire's numbers for DoT jobs still didn't match ACT after 0.3.0. The hook itself
was fine — `/debug/ticks` counted 336 DoT ticks and all 336 were credited. But in a real dungeon
almost every DoT tick arrives *combined* (status id 0), so nearly all DoT damage went through the
split, and the split was wrong in two ways:
- The potency table was EorzeaCore's, copied by name without checking. Against ACT's own
  definitions: Sonic Break 60 (ACT 120), Dia 75 (85), Aurora 200 (300). A GNB's DoT share was
  roughly halved.
- The per-player strength factor only learned from status-tagged or single-DoT ticks, which almost
  never happen in a party, so in practice the split was potency-only and ignored that players hit
  at different strengths.

**Why:** I verified the packet layout against two sources and then took the next table from a
single competitor's binary — the exact thing BROKEN #9 had just warned about — and reported the
release as working without a single live comparison against ACT.

**Rule going forward:**
- **Every number table needs a source you can name.** Potencies now come from
  `src/PotencyData.cs`, generated by `tools/generate_potency_data.py` from FFXIV_ACT_Plugin's
  `Definitions` at a pinned commit (`PotencyData.SourceCommit`). Regenerate it after a patch that
  changes potencies; never hand-edit it.
- **Splits are weighted the way ACT simulates:** tick potency × the caster's damage per potency
  (measured from their own direct hits, `/debug/calibration`) × their expected crit/DH multiplier,
  then scaled to the real server amount.
- **A tick-handling change isn't done until one pull has been compared against ACT.** Until then
  say "builds and captures ticks, numbers unverified" — not "fixed".
- Expect some residual difference: for combined ticks ACT *simulates* each DoT's value and does
  not force them to sum to the server's number; we do.

---

## 11. Fight end at "last activity" let a heal stretch the duration

**Date:** shipped 2026-12-03 (0.3.0), found 2026-12-04 on the first side-by-side ACT pull.

**What:** Solo Sil'dihn pull. Damage matched ACT to the point — 486,244 both, every ability
identical. DPS did not: ACT's encounter ran first hit → last hit, 17:55:38.756 → 17:56:09.700
(30.94 s). Ours ran 33.33 s, so DPS read 14,589 instead of ~15,710 (−7%).

**Why:** 0.3.0 ended the session at `_lastActivityUtc`, which every heal and HoT tick updated.
A Variant Cure HoT ticked on a full-HP player 2.4 s after the last enemy died and became the
fight's end. I wrote "end at the last thing that happened" without asking what ACT counts.

**Rule going forward:**
- **Duration is first damage → last damage involving the party** (`CombatSession.FirstHitTime` /
  `LastHitTime`), dealt or taken, DoT ticks included. Heals keep a fight *alive* (idle timeout)
  but never extend its duration.
- **Compare against the ACT network log, not memory of ACT:** `FFXIVLogs/Network_*.log` lines
  21/22 (hits) and 24 (ticks) give exact first/last damage timestamps to check against.

---

## 12. Fights only started on the LOCAL player's hit — a party member's opener was dropped

**Date:** behaviour since BROKEN #3's fix; found 2026-12-04 on the first 8-player ACT comparison
(The Hollow Purgatory, normal raid).

**What:** ACT's encounter began 18:02:08.744 with the DRK's auto-attack (2,386). Ours began at
Natal's Stormbite, 18:02:09.056. The DRK came out exactly 2,386 short and the fight 0.45 s short.
Every other player's direct damage matched ACT to within a few points.

**Why:** #3's fix started a session from the hook only when the *local* player dealt damage. In
a party the opener is usually the tank's, so anything before your own first hit was lost.

**Rule going forward:**
- A session starts on any damage **dealt by or taken by** a party member (including pets and Duty
  Support NPCs) — `IsPartyDamage` / `IsInParty`. That is what ACT treats as the encounter start.
- When checking a start/end fix, compare against ACT's first and last line-21/22/24 timestamps
  *and* each player's direct total; a missing opener shows up as one player short by one hit.

---

## 13. Limit Break detection compared ActionCategory to the wrong row id — every LB went to its caster

**Date:** the check predates 0.3.0; found 2026-12-04 comparing The Ageless Necropolis against ACT
through OverlayPlugin.

**What:** ACT showed a separate "Limit Break" row (Satellite Beam, 817,110). We had no Limit Break
combatant at all; Satellite Beam sat in the Machinist's breakdown, inflating that player by ~9%.

**Why:** `IsLimitBreakAction` tested `ActionCategory.RowId == 8` with a comment asserting 8 is
Limit Break. Nobody checked. The Brain's `/game/action/4245` shows the category *name* is
"Limit Break" and the id test never matched. The pseudo-combatant code downstream was fine and
simply never ran.

**Rule going forward:**
- **Match game-data categories by their English name (English sheet), not by a remembered row
  id**, unless the id is verified against the sheet in the same change.
- A feature with no observable output ("no Limit Break row ever appeared") is a failing test, not
  a quiet one. When a comparison shows a row the other tool has and we don't, check whether our
  code for that row has ever fired.

---

## 14. Blamed the side area without checking the timeline — and a loading guard of mine was dropping hits

**Date:** 2026-12-04, The Ageless Necropolis comparison.

**What:** 39 party hits (≈1.2M) were in ACT but not in ours. I told Sansflaire it was because his
character was "in a side area away from the party" and documented that as the cause. He asked
whether I'd confirmed the losses came *after* the mechanic moved him. I hadn't. Lining the missing
hits up against his Doom debuffs showed **zero** losses while he was in the side area. All 39 fell
in the **transitions**: 18:22:50–54 (being pulled in, before Doom #2 at 18:22:56) and
18:23:13–19 plus 18:22:02–03 (right after each Doom was removed and he was sent back).

**Why:** Two causes, one of them mine:
- `OnReceiveActionEffect` and `OnStatusTick` returned early while `BetweenAreas`/`BetweenAreas51`
  was set — a guard I copied from EorzeaCore in 0.3.0. These moves set that flag mid-fight. For
  16 of the 39 hits ACT still had the target's name ("Necron"), so the game had them loaded and
  our hook was dropping them on purpose.
- The other 23 had a blank target even in ACT: the actors really were unloaded for a few seconds,
  which no in-game hook can see (RESEARCH.md §11).
- And I stated a cause from "it fits" instead of checking timestamps.

**Rule going forward:**
- **The loading flag only gates *starting* a session. Never drop a combat event because of it** —
  if the client received the result, the hit happened.
- **Before naming a cause for missing data, line the gaps up against the player's own timeline**
  (status gains/losses and position from ACT's network log lines 26/30/21). "Consistent with" is
  not "confirmed".

---

## 15. A case-insensitive `.gitignore` line almost left the new ACT engine out of the release

**Date:** 2026-12-04, while committing ACT-compatible mode (0.4.0). Caught before the push.

**What:** `git status` listed the new `tools/` files but not `src/Act/`. `git check-ignore -v` showed
the cause: line 26, `ACT/`, written to ignore the local ACT-executable reference folder at the
repo root. Git on Windows matches ignore patterns case-insensitively and an unanchored pattern
matches at any depth, so it also matched `src/Act/`. CI builds from the git checkout: the release
would have failed to compile (or, worse, with a different layout, shipped without the folder).

**Why:** An unanchored pattern written for one folder, in a repo whose file system ignores case.

**Rule going forward:**
- **Anchor ignore entries meant for one root folder with a leading `/`** (`/ACT/`).
- **After adding a new source folder, run `git status --untracked-files=all <folder>` before
  committing.** A folder that doesn't appear is ignored — `git check-ignore -v <file>` names the rule.

---

## 16. Guessed a 1 s "refresh" threshold for the live status poll — the Bard read high in party fights

**Date:** shipped 2026-12-04 (0.4.0), found 2026-12-05 on the Dancing Green normal raid.

**What:** ACT-compatible mode matched ACT exactly solo and within ~10 points for 7 of 8 raid players,
but the Bard was +16,262 (+0.12%) and one WHM +1,173. Replaying ACT's own log through the same
engine gave the Bard's DoTs 961,843 — ACT's number — while live credited 978,105. The maths was
right; the live input differed.

**Why:** ACT is told explicitly when a status is applied. The live plugin infers it by polling, and
I picked "remaining time jumped up by more than 1 s" as a refresh without measuring how the
client's timers actually move. A false "refresh" re-snapshots the DoT under whatever buffs are up
*now* — and a Bard keeps several up — inflating the estimate.

**Rule going forward:**
- **The status-apply entry in the action packet (EffectKind 14/15) is the refresh signal**, as ACT's
  is; the timer heuristic only covers statuses applied without one, and needs a > 3 s jump.
- **Measure a heuristic's input before choosing its threshold.** `/debug/act` now reports how many
  (re)applications the poll saw per status; compare with ACT's line-26 count for the same fight
  (Dancing Green reference: Caustic Bite 12, Stormbite 12 for the Bard).

---

## 17. DoT estimates were created mid-poll, before same-frame buffs on the caster were read

**Date:** shipped 2026-12-04 (0.4.0), found 2026-12-05 after the second Dancing Green comparison.

**What:** ACT-compatible mode read the BLM −0.25% and a WHM −0.35% vs ACT, with the same tick
counts as a replay of ACT's log but ~2–3% lower estimates per tick. Their replayed estimates carry
party buffs (Radiant Finale, Divination).

**Why:** The live poll walks the object table and created a DoT's estimate the moment it reached the
enemy. If a party buff landed on the caster in the same frame and the caster sits later in the
object table, the estimate missed the buff. ACT never sees this: its events arrive in order. I
ported ACT's logic but not its ordering guarantee — and then asked Sansflaire for three ten-minute
raids to find, one at a time, problems the code structure already showed.

**Rule going forward:**
- **The status poll is a batch: create estimates only after the whole frame is read**
  (`ActEngine.BeginPoll/EndPoll`).
- **When porting an event-driven system onto polling, list every place the original relies on
  event order and check each one before asking for live data.** Live runs are expensive for
  Sansflaire; desk-check first.

---

## 18. My refresh fix (#16) refreshed every DoT twice — live ACT mode ran high again

**Date:** shipped 2026-12-05 (0.4.1), found the same day on a trial (Recollection), using the
per-estimate trace added in 0.4.2.

**What:** Live ACT-mode DoT credit vs a replay of ACT's log for the same window: Bard (local)
+3.4%, AST +1.7%, others +0.2–0.6%. The trace showed the *estimates* were nearly identical to
ACT's (the real tick's low byte pins them) — but live created **34** estimates for the Bard where ACT
created **18**: every application twice, ~0.6 s apart.

**Why:** #16 made the status-apply entry a refresh signal but left the timer-jump rule in place. The
apply entry arrives first; the status list's timer catches up ~0.6 s later and jumps — a second
"refresh". Each re-creation resets the estimate's used-tick count, so ticks ACT stops crediting
(MaxTicks reached) kept being credited live. I declared #16 fixed after one raid where the Bard
happened to land within 0.003%, without checking how many times each DoT was created.

**Rule going forward:**
- **One application, one refresh:** an apply mark waits for the timer jump (or 3 s) and fires once;
  a bare timer jump within 3 s of a refresh is ignored.
- **Verify the mechanism, not just the total.** A total can match by coincidence; compare the
  per-estimate trace (`actsim` events vs `tools/ActReplay` trace) — count and values.

---

## 19. Ported ACT's maths but not its state lifecycle — every player's "history" differed from ACT's

**Date:** shipped 2026-12-04 (0.4.0), found 2026-12-05 from a solo dummy pull.

**What:** After #18 the dummy's DoT estimates matched ACT value for value, yet ACT mode was still
+0.32% — the crit/DH rates scaling them differed (one application at 0.484 vs ACT's 0.229). The
replay's long-standing Bard +0.9% on the first trial had the same root.

**Why:** The estimates scale by per-player running averages (crit, DH, median damage per potency),
so *when ACT starts and resets those histories* is part of the algorithm. I never ported that:
- ACT wipes **all** combatants on every zone change (`ParseStrategyZoneId` → `EnvironmentState.Reset(erase: true)`).
- ACT resets a combatant's crit/DH (and its statuses/estimates) on despawn (line 04) and on a
  job/level change; the potency histories survive those.
- The plugin instead forgot a character 60 s after losing sight of them, never on a zone change,
  and lost everything on every plugin reload. My first attempt at fixing it ("keep players
  forever") was the opposite of ACT and broke the replay — I checked the replay before shipping
  and caught it.

**Rule going forward:**
- **Porting an algorithm includes porting its state lifecycle** — when state is created, reset and
  destroyed, by which events. Grep the original for every `Reset`/`Clear` and map each trigger.
- **Run `tools/ActReplay` against every saved ACT log before shipping any ACT-mode change.**
  It caught the wrong fix in seconds.

---

## 20. Called ACT mode "matching ACT" for a day without ever comparing healing

**Date:** 2026-12-05. Sansflaire asked "have you compared healing at all?" — no.

**What:** Every comparison since 0.3.0 was damage. A first healing check on the Recollection trial
found: ACT's "Healed" (and HPS) **include overheal** while ours is effective healing; ACT measures a
self-heal riding on an attack (Brutal Shell, Holy Spirit) against the **enemy's** HP, so its
overheal % is far lower (GNB 22% vs our 95%); and ACT re-credits heal procs (Bloodwhetting & co.)
or dumps unclaimed extra heal entries into an **"Unknown"** combatant. ACT-compatible mode showed
none of this.

**Why:** I scoped "match ACT" to the column I happened to be debugging, and reported progress as if
it covered the meter.

**Rule going forward:**
- **A parity claim names its columns.** `tools/act_compare.py` now prints damage, DPS, healed, HPS,
  overheal %, damage taken and deaths, in both views, every time.
- ACT-compatible mode now records healing exactly as ACT does — the engine returns ACT's heal
  attribution (ProcHeal, Clemency, UnknownProcHeal) and overheal (OverHeals) for every heal, and
  "Healing Done"/HPS in that view include overheal like ACT's.

---

## 21. Ported ACT's `(byte)` cast on a decimal — it throws, and the throw aborted the whole status poll

**Date:** shipped 2026-12-04 (0.4.0), seen 2026-12-08 in Windurst: The Third Walk (0.4.7).

**What:** `[ERR] DamageMeter: ACT engine error — Value was either too large or too small for an
unsigned byte.` once mid-fight. `ActEngine.CalculateAmount` rounds a DoT/HoT estimate to the real
tick's low byte with `(byte)Math.Round(decimal)`. A decimal → byte cast is *always* checked, so any
estimate above ~65,500 throws. It escaped `EndPoll`, so every other estimate queued that frame was
skipped too, and the log showed an ERR.

**Why:** I copied the line from ACT's decompiled `DoTSimulator.CalculateAmount` verbatim. ACT has the
same bug; its outcome is "this status gets no estimate". I ported the expression without asking what
it does on out-of-range input — and in our engine the blast radius was larger than in ACT's.

**Rule going forward:**
- **Decimal → integer casts throw in C# even in an unchecked context.** When porting a cast, check its
  range against the inputs, and reproduce the *outcome* the original has on overflow without letting
  an exception escape a per-frame loop.
- The fix keeps ACT's result (status left without an estimate) by returning early; inputs that never
  overflowed behave exactly as before, so ACT-mode parity is unchanged.

---

## 22. The ACT-engine catch logged only `ex.Message` — two errors in a row had no stack trace

**Date:** 2026-12-31 (0.4.8). A `NullReferenceException` burst (9 errors, 250 ms apart, 19:55:35–37)
while a nearby player ("Flaire Elise") was loading in Limsa. Same story as #21 on 2026-12-08: the log
said *what* failed, never *where*.

**Why:** `OnFrameworkUpdate` caught everything from `UpdateAct` and logged `ex.Message`. One bad
character also aborted the whole frame's status poll for everyone, and a persistent fault would have
logged 4× a second forever.

**Rule going forward:**
- **A catch-all around per-frame work logs the full exception (`{ex}`) the first time, then throttles**
  (`LogActError`: stack once, repeats once a minute with a count).
- **Isolate per-item work inside a per-frame loop** — the status poll now catches per character and
  logs the entity, job and status list, so one half-spawned character can't cost the others their frame.

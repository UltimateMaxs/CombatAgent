# CombatAgent

A rule-based combat plugin for Path of Exile 2, written for ExileCore2. You describe a build as a list of
rules in a JSON profile (skill, condition, target) and the plugin decides what to cast and where to aim.
Rules are edited in the HUD and reloaded without rebuilding.

> Early software. It presses keys and moves the cursor for you. Read the rules you run, and use it at your
> own risk.

## Credits

CombatAgent is a fork of **[ExilePrecision](https://github.com/doubleespressobro/ExilePrecision) by
doubleespressobro**. The plugin skeleton, event bus, routine base and state coordinator, key handler, target
selector (scanning, priority weights, density clustering, line of sight), renderer and settings layout come
from ExilePrecision. ExilePrecision in turn credits
**[AutoMyAim](https://github.com/DetectiveSquirrel/AutoMyAim) by DetectiveSquirrel** for much of its
foundation. **[ReAgent](https://github.com/exCore2/ReAgent) by InstantSC** for the rule like LINQ profiles.

Thank you all. This project would not exist without their work.


## What is different from ExilePrecision

ExilePrecision is a target selector plus hard-coded C# routines (a Generic routine and a Lightning Arrow
routine). Every new build meant writing and compiling a new routine. CombatAgent keeps that targeting core
and adds a data-driven rule engine on top, so a build is a profile file you edit in the HUD.

## Features

- **Rule engine** (`Core/Combat/Rules`). A profile is groups of rules. Each rule has a priority, a skill, a
  condition, a target mode, an elite/normal filter and an optional shape. All enabled groups are evaluated
  together by priority and the first rule that passes is cast. Conditions are Dynamic LINQ expressions,
  compiled once, over a `RuleState` object with dozens of members.
- **Profiles.** JSON files in `Profiles/`, selected in the HUD and auto-saved when the menu changes.
  "Reload Profile From Disk" pulls in external edits. A rule group can be limited to an area by name
  (Location Filter).
- **Skill bar discovery.** The skill bar is read from the game and each skill is bound to its real hotkey. It
  refreshes on area change and while the skills panel is open, and logs a "skills refreshed" line.
- **Skill state tracking.** Cast history (`RecentlyCast`, `RecentlyCastOn`, `LastCast`), staged and
  channelled skills (`SkillStage`, `SkillReleasing`), ground effects that have no entity (`GroundSlotsFree`
  reads the limit and duration from the skill's own stats) and any skill stat via `SkillStat`.
- **Monster knowledge.** Buffs and debuffs on monsters, shock percent, corpses, cullable monsters, the
  "primed for stun" and "marked for cull" icons, nearby ground effects and objects. Only monsters that are
  alive, hostile, targetable, not hidden and damageable are counted, so invisible boss helper entities do not
  make a boss look like a pack.
- **Target modes.** `LogicalTarget`, `BestCluster`, `BestHits` (the aim that covers the most monsters),
  `NearestCorpse`, `NearestShocked`, `NearestCullable`, `NearestPrimed`, `NearestCullMarked`,
  `NearestMarkDebuff`, the Contagion / Essence Drain combo modes (`ContagionNeedsDrain`,
  `DrainNeedsContagion`, `FreshClearShot`), `DashTarget` (nearest monster at least 25 away, skipped if
  none; for Viper Strike's dash) and custom modes defined in the settings with an entity filter and
  a selection method (Nearest, LowestHP, HighestHP, Cluster).
- **Skill shapes.** Line, Cone, CircleSelf, CircleTarget and CircleAhead, with `MinHits` to skip a cast that
  would not hit enough monsters. The Preview tickbox draws exactly the area that is counted.
- **Aim control.** `AimLerp` and `AimPullback` move the aim point toward the player for thrown skills.
  `AimObjectPath` aims at an object (for example an ice crystal) instead of a monster.
- **Session recorder.** Start and stop hotkeys write `rec_<time>.jsonl` (every press, cast and decision, with
  the reason each higher rule was skipped) and a copy of the profile used, so you can see why a rule did or
  did not fire.
- **Settings.** A shared `ComboRange`, a cursor tolerance (`CombatRange`) and the targeting weights. Hotkeys
  are unbound by default.

## Included profiles

Every profile in `Profiles/` is shared, for example `ShapeshiftDruid`, `SmithOfKitava`, `ChronomancerCampaign`,
`GlacialMonk` and `StormMonk`. `Default` is a disabled example. Some profiles are older experiments and may
need updating for the current skill names.

## Setup

1. Put this folder in your ExileCore2 `Plugins/Source` directory. The HUD compiles it at start-up.
2. Start the HUD and enable **Combat Agent** in the plugin list.
3. In the Combat section choose the `RuleBased` strategy. Under Rules, choose a profile.
4. Bind **Precision Key** (hold to fight) or **Precision Toggle Key** in the settings. Recording keys are
   optional.
5. Open the skills panel once so the skill bar is read. A "skills refreshed" line appears in the log.

The HUD loads and auto-saves profiles from the compiled copy of the plugin (`Plugins/Temp/CombatAgent/Profiles`),
not from this source folder. If you edit a profile file by hand, edit the copy the HUD uses, then press
**Reload Profile From Disk**. Do not re-select the profile in the dropdown, because that saves the menu over
the file first. Rule changes need only a reload. Code changes need a rebuild and a HUD recompile.

## Dodging (needs EffectZones)

CombatAgent can avoid danger with the help of a second plugin, EffectZones. EffectZones learns which monster
attacks and ground effects hurt you and shares those danger zones through the HUD's PluginBridge. CombatAgent
then walks out of dangerous ground, steers the approach walk around it and dodge rolls out of attacks that are
about to land. After a roll it tells EffectZones, so learning knows about the dodge.

**This needs the extended EffectZones:** https://github.com/UltimateMaxs/EffectZones/tree/my-version.
The original EffectZones does not share danger zones. Without the extended one CombatAgent works as usual, it
just does not dodge.

1. Put both plugins in `Plugins/Source` and enable both in the HUD.
2. EffectZones: turn on **Enable Learning**. It has to see attacks before it knows them, so dodging gets better
   as you play. Boss attacks can count as dangerous from the start (**Treat Boss Attacks As Dangerous**).
3. CombatAgent: set **Combat > Sprint Key** to the game's dodge key and choose what to dodge under **Dodge**:
   - **Dodge Boss**: boss fights. Rolls out of attacks, walks out when a roll is not possible, leaves dangerous
     ground and walks around it. Works from the first time, before anything is learned.
   - **Dodge Rest**: everything learned as dangerous that does not come from a boss. Rolls out of attacks; walking
     out of ground and steering around it can be added under **Fine Tuning**. So that a pack cannot keep you
     rolling, it skips small hits, waits between rolls and, against a crowd (near or ranged), only rolls for big hits.

Dodging only works while the agent hotkey is held. When the plugins are linked, the HUD log shows
"dodge: connected to EffectZones danger zones".

How it dodges:

| Danger | What it does |
| --- | --- |
| Strikes, projectiles | Rolls through them just before they land (the first part of a roll avoids them) |
| Slams, explosions, mortars | Leaves the area before it lands: walks if that is fast enough, rolls if not |
| Ring attacks (learned) | Rolls or walks into the safe middle |
| Tornadoes, growing pools | Goes where they will not be |
| Beams, breath, flurries | Boss: walks out and stays out until they end |
| Bombs and beacons with a fuse | Leaves before they go off |
| Orbs that chase you | Boss: walks away from slow ones; rolls away from faster ones just before they arrive |
| Too fast, or the whole arena | Nothing: cannot be dodged |

It works with any character: walking speed and roll distance are measured while you play. If rolling does not
work (Unwavering Stance, Blink on cooldown) it walks. **Fine Tuning > Roll Avoids** tells it about items and
keystones that change what a roll avoids.

Skills that a roll cannot cut short (leaps, long casts) are noticed and not started right before an attack
lands. There is no sprint into an attack or near living monsters (a hit knocks a sprinting character down), and a hit that would take half of the life you have left is always
worth dodging.

If the game ignores the dodge key (in the middle of a leap, stunned), it tries again until the attack has landed.

## Settings

The menus only show what you really choose: keys, profile, what to dodge, and which monsters are in range.
Calibration is behind **More Settings** in each section and does not have to be changed. Walking speed, roll
distance, cast times and when a sprint is worth it are measured while you play. A few rarely used values
(monster density, target health, use with open panels) are only in the settings file.

**Targeting > Whole Screen** (on by default) looks for targets everywhere on the screen, at any zoom. Monsters
close by always come first. Off: only within **Max Target Range**.

**Targeting > Cursor Area** (off by default): while the fight key is held, only monsters around the spot you
point at are attacked, so nothing behind you and nothing across the screen. With none there, the character
walks to the cursor. This counts for rares, uniques and bosses too. The agent moves the cursor
to aim, so the spot is kept apart: moving the mouse while it fights moves the area, and when the fight is over
the cursor goes back to it. **Cursor Area Size** sets the radius (40 is about one pack), **Show Cursor Area**
draws it on the ground.

**Targeting > Walk Around Walls** (on by default) finds the way to monsters on the screen that stand behind
walls when nothing is in sight. It only walks there; attacks start once they are in sight. The same path search
leads around pits on the way to visible monsters.

**Targeting > Ignore Normal Monsters** skips white monsters, except packs of at least **Attack Normal Packs
From** monsters. A pack that was started is finished. Magic, rare and unique monsters are always attacked, and
so are monsters of league mechanics (**Always Attack League Monsters**: Abyss, Breach, Ritual, strongboxes, ...)
and all monsters close to a Conquerors supply chest that is still shut, because its guards are ordinary monsters.

## How to write a rule

A rule is one JSON object, or one entry under Rules > Rule Groups in the HUD.

```json
{
  "Priority": 150,
  "SkillName": "VolcanoPlayer",
  "Condition": "(TargetIsElite || MonstersNearTarget(30) >= 3) && GroundSlotsFree(\"VolcanoPlayer\") > 0 && !RecentlyCast(\"VolcanoPlayer\", 1500)",
  "TargetMode": "BestCluster",
  "AppliesTo": "All"
}
```

1. **Priority.** Higher is checked first, ties go by file order. A lower rule fires whenever every higher one
   is skipped, so an unconditional filler at 130 stops everything below 130 from ever firing.
2. **SkillName.** The internal game name, for example `FrostBombPlayer`. Find it in the Skills list in the
   settings or in a recording.
3. **Own skill.** The rule is skipped if its own skill is not on the bar or not ready, so you do not need
   `SkillEquipped` for it. Use `SkillEquipped("Other")` to change behaviour depending on the rest of the bar.
4. **Condition.** A boolean expression. `Always` is true. Numbers are doubles, use `\"` for quotes inside
   JSON, and `&&`, `||`, `!` and `iif(cond, a, b)` work. A condition that does not compile makes the rule
   silently never fire.
5. **TargetMode.** Where to aim. `LogicalTarget` is the target the selector chose, `BestCluster` is the
   densest pack. "Strict" modes pick a monster first and evaluate the condition against it, and the rule is
   skipped if none matches.
6. **AppliesTo.** `All`, `Normal` (white and magic) or `Elite` (rare and unique), judged by the target's
   rarity. An elite with at least **Elite In Pack: Monsters** other monsters within **Elite In Pack: Radius** (of the elite, or of the player)
   (Combat settings, default 3 within 30, 0 = off) counts as Normal, so the pack rules run. `TargetIsElite`
   stays rarity-only; `TargetInPack` tells the two apart.
7. **Optional.** `Shape` with `Length`, `Width`, `Angle`, `Radius` and `MinHits`; `AimLerp` and
   `AimPullback`; `AimObjectPath`; `TargetWeightBonus` to pull the selector toward monsters where the
   condition is true.

### Rule fields

| Field | Meaning |
|---|---|
| `Priority` | Higher is evaluated first |
| `SkillName` | Internal skill name. With `AimObjectPath`, a comma list or blank is allowed |
| `Condition` | Expression over `RuleState` |
| `TargetMode` | Built-in mode or a custom mode name |
| `AppliesTo` | `All`, `Normal` or `Elite` |
| `TargetWeightBonus` | Added to the targeting score of monsters where the condition is true |
| `AimLerp`, `AimPullback` | Aim point between player and target (1 = target, 0 = player), then pulled back in screen pixels |
| `Shape` | `None`, `Line`, `Cone`, `CircleSelf`, `CircleTarget`, `CircleAhead` |
| `Length`, `Width`, `Angle`, `Radius` | Shape size in grid units |
| `AimObjectPath` | Path fragment of a non-monster entity to aim at |
| `MinHits` | Skip the rule unless the best aim hits at least this many monsters, and, when the Target Mode aims elsewhere, unless the real aim does too (0 = off). Needs a Shape: ignored on Shape `None` |
| `EliteWeight` | Score a rare or unique counts for when choosing a `BestHits` aim |
| `CanInterrupt` | Evaluated even while another cast is running and fires at once when it matches (Boneshatter on a primed monster) |
| `ReleaseAtAnimationStage` | Hold skills with a timing window: the key is released when the player's animation stage reaches this value (Perfect Strike = 20). 0 = off |
| `ReleaseBuff` + `ReleaseAtBuffCharges` | Channelled skills: the key is released when the named player buff reaches this many charges (Volcano: `volcano_stage`, 3). 0 = off |

### Shapes

| Shape | Fields used | Meaning |
|---|---|---|
| `Line` | Length, Width | Rectangle from the player toward the aim |
| `Cone` | Length (reach), Angle (full spread, degrees) | Sector from the player |
| `CircleSelf` | Radius | Circle on the player |
| `CircleTarget` | Radius, Length | Circle on the aim point, which must be within Length of the player |
| `CircleAhead` | Radius, Length | Circle whose centre is exactly Length from the player in the aim direction |

### Condition vocabulary

| Group | Members |
|---|---|
| Player | `HasBuff(n)`, `BuffCharges(n)`, `BuffTimeLeft(n)`, `MsSinceBuff(n)` (0 while up, else ms since it was last seen), `HPPercent`, `ESPercent`, `PowerCharges`, `PlayerStat(name)` (GameStat name), `Rage`, `MaxRage`, `RageIsMaxed`, `AnimationStage` |
| Target | `TargetIsElite`, `TargetIsRare`, `TargetIsUnique`, `TargetIsNormal`, `TargetDistance`, `TargetHPPercent` (0 to 1), `TargetShockPct`, `TargetHasBuff(n)`, `TargetInPack`, `TargetIsCullable`, `TargetIsPrimedForStun`, `TargetMarkedForCull` |
| Around you | `NearbyElites(r)`, `NearbyMonsters(r)` (includes the target), `ConeMonsters(angle, r)`, `NearbyCorpse(r)`, `AnyNearbyShocked(r)`, `AnyNearbyHasBuff(b, r)` |
| Around the target | `MonstersNearTarget(r)` (does not count the target), `AnyNearTargetHasBuff(b, r)` |
| Cast history | `RecentlyCast(skill, ms)`, `RecentlyCastOn(skill, ms)` (same target only), `LastCast(skill)`, `CastsSince(skill, "A,B")` (casts of skill since the latest A or B) |
| Objects | `NearbyObjectCount(path, r)`, `ObjectCountNearTarget(path, r)`, `ObjectNearObject(pathA, pathB, r)` (non-monster entities and friendly totems, matched by path fragment) |
| Skill state | `SkillEquipped(n)`, `SkillCanUse(n)`, `SkillCharges(n)` (cooldown charges read from memory, less presses not yet registered; skills at 0 are never pressed), `TempRemainingUses(n)` (raw cooldown charges from memory with corrected offsets, 99 if the skill has none; stand-in for ExileApi's broken `RemainingUses`), `DangerSoon(ms)` (an attack worth dodging lands on you or the target within that time), `Glory(n)` (current Glory read from memory, -1 if unreadable), `SkillStage(n)`, `SkillUses(n)`, `SkillReleasing(n, stage)`, `IsChannelling(action)`, `GroundSlotsFree(n)`, `SkillStat(n, stat)` |
| Settings | `ComboRange` |

`HANDOFF_ProfileAuthoring.md` has the full list, the evaluator order and measured skill timings.

### Recipes

- Do not recast a debuff that is still on the target:
  `!TargetHasBuff("contagion") && !RecentlyCastOn("ContagionPlayer", 1500)`
- Keep a mark up on elites only: set `AppliesTo` to `Elite` and use `!TargetHasBuff("freezing_mark")`.
- Pack versus single target: put the pack rules in their own group with `NearbyMonsters(40) >= 3` and a
  higher priority than the single-target rules.
- Stop a filler stealing the gap before a combo skill: `!RecentlyCast("ContagionPlayer", 900)`.
- Gate on cast history as well as the buff. A debuff shows up on the monster one to two seconds after the
  cast, so the buff alone would recast.

### Workflow

1. Edit the rule in the HUD, or edit the profile file and press **Reload Profile From Disk**.
2. Tick **Preview** on a rule to see its shape in the world.
3. Record a fight with the recording keys and open the `.jsonl`. Each `decision` line has a `skipped` list
   with the reason every higher-priority rule did not fire.

## Recording

Bind a start and a stop key under Recording. Each recording writes two files to the `Recordings` folder next
to the plugin DLL: `rec_<time>.jsonl` (the skills the character used and the decisions the rules made, with
the targets and monster counts they saw) and `rec_<time>.profile.json` (a copy of the active profile at that
moment). Recording also runs while the agent is idle, so manual play is captured. Recordings are git-ignored.

Only the last recording is kept: stopping a new one deletes the older files. Copy a recording somewhere else
to keep it.

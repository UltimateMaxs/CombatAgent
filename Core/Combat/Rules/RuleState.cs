using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Context;
using CombatAgent.Features.Targeting.EntityInformation;
using System.Linq;
using System.Numerics;
using System;

namespace CombatAgent.Core.Combat.Rules
{
    // Expression API surface for SkillRule conditions.
    // Members are accessed as unqualified identifiers in Dynamic LINQ expressions.
    //
    // Example conditions:
    //   "PowerCharges >= 3"
    //   "HasBuff(\"wyvern_devour_empowered\")"
    //   "ConeMonsters(40, 100) >= 5"
    //   "AnyNearbyShocked(10) && TargetIsElite"
    //   "Always"
    public class RuleState
    {
        private readonly CombatContext _ctx;
        private Entity _targetOverride; // used during bonus weight calculation

        public RuleState(CombatContext context, Entity targetOverride = null)
        {
            _ctx = context;
            _targetOverride = targetOverride;
        }

        // Lets one instance be reused across every candidate in the targeting weight pass
        // instead of allocating a RuleState per entity per tick. Internal so that it is
        // not visible to Dynamic LINQ, which only binds public members.
        internal void SetTargetOverride(Entity entity) => _targetOverride = entity;

        private Entity Target => _targetOverride ?? _ctx.LogicalTarget;

        // Monsters inside the current rule's Shape at its best aim point, and the elite-weighted
        // score. Set by RuleEvaluator per rule; 0 when the rule has Shape None.
        // Usable in conditions, e.g. "ShapeHits >= 4 || (TargetIsElite && ShapeHits >= 1)".
        public int ShapeHits { get; internal set; }
        public float ShapeScore { get; internal set; }

        // ---- Player state ----

        public int PowerCharges => _ctx.PowerCharges;
        public float HPPercent => _ctx.HPPercent;
        public float ESPercent => _ctx.ESPercent;

        public bool HasBuff(string name) => _ctx.PlayerBuffs != null && _ctx.PlayerBuffs.Contains(name);

        // Reads a player GameStat by enum name (names as ExileApi's player stats list them).
        // Returns 0 when the name is unknown or the stat is absent (the game omits zero stats).
        public double PlayerStat(string stat)
        {
            try
            {
                if (!Enum.TryParse<GameStat>(stat, out var gs)) return 0;
                var player = _ctx.Player;
                if (player == null) return 0;
                return player.Stats != null && player.Stats.TryGetValue(gs, out var v) ? v : 0;
            }
            catch { return 0; }
        }

        // Rage. Current rage comes from the CurrentRage stat, falling back to the "rage" buff's
        // charges. MaxRage is VirtualMaximumRage. RageIsMaxed uses IsAtMaximumRage, or the two
        // values when that stat is missing.
        public int Rage
        {
            get
            {
                int stat = (int)PlayerStat("CurrentRage");
                return stat > 0 ? stat : BuffCharges("rage");
            }
        }
        public int MaxRage => (int)PlayerStat("VirtualMaximumRage");
        public bool RageIsMaxed => PlayerStat("IsAtMaximumRage") > 0 || (MaxRage > 0 && Rage >= MaxRage);

        // The player's current animation stage (AnimationController.CurrentAnimationStage), the
        // same value ReAgent exposes as State.AnimationStage. 0 when not using an ability or
        // unreadable. Perfect Strike's perfect-timing window opens at stage 20.
        public int AnimationStage
        {
            get
            {
                try
                {
                    var player = _ctx.Player;
                    if (player == null || !player.TryGetComponent<Actor>(out var actor)) return 0;
                    return actor.AnimationController?.CurrentAnimationStage ?? 0;
                }
                catch { return 0; }
            }
        }

        // Returns the charge count of a player buff (e.g. BuffCharges("bone_storm_projectile_count")).
        // Returns 0 if the buff is absent.
        public int BuffCharges(string buffName)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            try
            {
                if (!player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName);
                return buff?.BuffCharges ?? 0;
            }
            catch { return 0; }
        }

        // Seconds left on a player buff, e.g. BuffTimeLeft("freezing_mark_damage_buff") < 3.
        // 0 when the buff is absent, so "< n" is also true for a missing buff. Buffs with no expiry
        // (heralds, auras) report 9999.
        public double BuffTimeLeft(string buffName)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            try
            {
                if (!player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName);
                if (buff == null) return 0;
                float t = buff.Timer;
                return float.IsInfinity(t) || float.IsNaN(t) ? 9999 : t;
            }
            catch { return 0; }
        }

        // Milliseconds since a player buff was last seen: 0 while it is up, a very large number when it
        // was never seen. The game does not say when a buff ended, so it is remembered here each time a
        // rule asks. Glory cannot build while its own skill is active, so this is the build-up time:
        //   MsSinceBuff("sand_vortex") >= 12000
        // With ActiveGround it counts the casts made since the buff ended:
        //   ActiveGround("EvisceratePlayer", MsSinceBuff("sand_vortex"), 99) >= 5
        private static readonly System.Collections.Generic.Dictionary<string, long> _buffSeenAt = new();
        public double MsSinceBuff(string buffName)
        {
            long now = System.Environment.TickCount64;
            if (HasBuff(buffName)) { _buffSeenAt[buffName] = now; return 0; }
            return _buffSeenAt.TryGetValue(buffName, out long at) ? now - at : 1e9;
        }

        // Returns the FlaskSlot field of a player buff. Some stacking buffs store their
        // stack count here rather than in BuffCharges (e.g. Whirling Slash's
        // "spear_sandstorm_allies", which peaks at 6). Returns 0 if the buff is absent.
        public int BuffFlaskSlot(string buffName)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            try
            {
                if (!player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName);
                return buff?.FlaskSlot ?? 0;
            }
            catch { return 0; }
        }

        // ---- Target state ----

        public bool TargetIsRare   => Target?.Rarity == MonsterRarity.Rare;
        public bool TargetIsUnique => Target?.Rarity == MonsterRarity.Unique;
        public bool TargetIsElite  => TargetIsRare || TargetIsUnique;
        public bool TargetIsNormal => !TargetIsElite;

        // TargetIsNormal covers White and Magic together; these split it so a rule can apply a
        // per-rarity HP threshold (e.g. cast Contagion on a dying Magic but not a dying Rare).
        public bool TargetIsWhite => Target?.Rarity == MonsterRarity.White;
        public bool TargetIsMagic => Target?.Rarity == MonsterRarity.Magic;

        // Grid distance from the player to the current target. Returns a large value rather
        // than 0 when there is no target, so "TargetDistance <= 25" cannot fire on nothing.
        public double TargetDistance
        {
            get
            {
                var player = _ctx.Player;
                var t = Target;
                if (player == null || t == null) return float.MaxValue;
                try { return Vector2.Distance(player.GridPos, t.GridPos); }
                catch { return float.MaxValue; }
            }
        }

        public float TargetHPPercent
        {
            get
            {
                var t = Target;
                if (t == null) return 1f;
                try
                {
                    if (!t.TryGetComponent<Life>(out var life)) return 1f;
                    if (life.MaxHP <= 0) return 1f;
                    return (float)life.CurHP / life.MaxHP;
                }
                catch { return 1f; }
            }
        }

        // Strength of the Shock on the target, as the % extra damage it takes: 20 for a 20% shock,
        // 0 when it is not shocked. The shocked buff itself carries no magnitude; it lives in the
        // monster's stats (BaseDamageTakenPctFromShock).
        // Use in conditions like: TargetShockPct < 40
        public int TargetShockPct
        {
            get
            {
                var t = Target;
                if (t == null) return 0;
                try { return t.Stats.TryGetValue(GameStat.BaseDamageTakenPctFromShock, out var v) ? v : 0; }
                catch { return 0; }
            }
        }

        public bool TargetHasBuff(string name)
        {
            var t = Target;
            if (t == null) return false;
            try
            {
                if (!t.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return false;
                return buffs.BuffsList.Any(b => b?.Name == name);
            }
            catch { return false; }
        }

        // Returns the charge count of a buff on the current target.
        // Use in conditions like: TargetBuffCharges("bone_storm_projectile_count") > 5
        public int TargetBuffCharges(string name)
        {
            var t = Target;
            if (t == null) return 0;
            try
            {
                if (!t.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == name);
                return buff?.BuffCharges ?? 0;
            }
            catch { return 0; }
        }

        // Returns how many times a buff appears in the target's buff list.
        // Use for buffs that stack as separate entries rather than charges.
        // Use in conditions like: TargetBuffCount("ignite") > 5
        public int TargetBuffCount(string name)
        {
            var t = Target;
            if (t == null) return 0;
            try
            {
                if (!t.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                return buffs.BuffsList.Count(b => b?.Name == name);
            }
            catch { return 0; }
        }

        public bool TargetIsCullable => Target != null && IsCullableEntity(Target);

        // True while the target shows the "primed for stun" icon (stun_indicator.ao attached to it).
        // The game spawns that effect only while the skill/support that uses it is equipped, so this is
        // also false for every monster when that gem is not slotted. See StunIndicator.
        // Use in conditions like: TargetIsPrimedForStun
        public bool TargetIsPrimedForStun => Target != null && StunIndicator.IsPrimed(Target);

        // True while the target shows the Killing Palm cull icon (culling_Indicator.ao attached to it).
        // Only exists while the relevant gem is equipped. Use in conditions like: TargetMarkedForCull
        public bool TargetMarkedForCull => Target != null && StunIndicator.IsMarkedForCull(Target);

        // ---- Spatial queries (use double params so integer literals work without suffix) ----

        public int ConeMonsters(double halfAngleDeg, double range)
        {
            var player = _ctx.Player;
            var target = Target;
            if (player == null || target == null) return 0;

            try
            {
                var dir = target.GridPos - player.GridPos;
                if (dir == Vector2.Zero) return 0;
                dir = Vector2.Normalize(dir);

                float cosHalf = MathF.Cos((float)halfAngleDeg * MathF.PI / 180f);
                float cosHalfSq = cosHalf * cosHalf;
                float rangeSqf = (float)(range * range);

                int count = 0;
                foreach (var e in _ctx.NearbyAlive)
                {
                    var toMon = e.GridPos - player.GridPos;
                    float distSq = toMon.LengthSquared();
                    if (distSq == 0f || distSq > rangeSqf) continue;
                    float dot = Vector2.Dot(dir, toMon);
                    if (dot > 0f && dot * dot >= cosHalfSq * distSq) count++;
                }
                return count;
            }
            catch { return 0; }
        }

        public int NearbyMonsters(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Count(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool NearbyCorpse(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyDead.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool AnyNearbyShocked(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                HasShockedBuff(e));
        }

        // Monsters primed for stun within range of the player (includes the target).
        // Use in conditions like: NearbyPrimedForStun(30) >= 2
        public int NearbyPrimedForStun(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf && StunIndicator.IsPrimed(e)) count++;
            }
            return count;
        }

        public bool AnyNearbyPrimedForStun(double range) => NearbyPrimedForStun(range) > 0;

        // Primed monsters within range of the target, not counting the target itself.
        public int PrimedNearTarget(double range)
        {
            var t = Target;
            if (t == null) return 0;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (e.Address == targetAddr) continue;
                if (Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf && StunIndicator.IsPrimed(e)) count++;
            }
            return count;
        }

        // Monsters showing the Killing Palm cull icon within range of the player (includes the target).
        public int NearbyMarkedForCull(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf && StunIndicator.IsMarkedForCull(e)) count++;
            }
            return count;
        }

        public bool AnyNearbyMarkedForCull(double range) => NearbyMarkedForCull(range) > 0;

        // Rare/Unique monsters within range of the player, targeted or not.
        public int NearbyElites(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Count(e =>
                (e.Rarity == MonsterRarity.Rare || e.Rarity == MonsterRarity.Unique) &&
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool HasCullableElite(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                (e.Rarity == MonsterRarity.Rare || e.Rarity == MonsterRarity.Unique) &&
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                IsCullableEntity(e));
        }

        // True if any alive monster within range is mid-cast (ActionFlags.UsingAbility).
        // Use to time a Parry / block window against an incoming telegraphed attack.
        public bool AnyNearbyUsingAbility(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                IsUsingAbility(e));
        }

        // True if a server ground effect (degen puddle) is within range of the player.
        public bool NearbyGroundEffect(double range)
        {
            var player = _ctx.Player;
            if (player == null || _ctx.GroundEffects == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.GroundEffects.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool AnyNearbyHasBuff(string buffName, double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, buffName));
        }

        // Returns true if any nearby monster has hasBuff AND does NOT have missingBuff.
        // Use case: spread Contagion to a monster that already carries Essence Drain.
        public bool AnyNearbyHasBuffWithout(string hasBuff, string missingBuff, double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, hasBuff) &&
                !HasEntityBuff(e, missingBuff));
        }

        // ---- Target-relative spatial queries ----
        //
        // Everything above measures from the player. These measure from the current target,
        // which is what "is this target standing in a pack?" actually asks. All of them
        // exclude the target itself from the count/scan, so `MonstersNearTarget(40) >= 5`
        // means five monsters *besides* the one being aimed at.
        //
        // Backed by the CombatContext scan, so a monster further from the player than
        // CombatContextBuilder.SCAN_RANGE is not visible here however close it is to the target.

        public int MonstersNearTarget(double range)
        {
            var t = Target;
            if (t == null) return 0;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;

            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (e.Address == targetAddr) continue;
                if (Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf) count++;
            }
            return count;
        }

        public bool AnyNearTargetHasBuff(string buffName, double range)
        {
            var t = Target;
            if (t == null) return false;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            return _ctx.NearbyAlive.Any(e =>
                e.Address != targetAddr &&
                Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, buffName));
        }

        // Target-relative counterpart to AnyNearbyHasBuffWithout: a monster near the target
        // that carries hasBuff but not missingBuff (e.g. one to spread Contagion onto).
        public bool AnyNearTargetHasBuffWithout(string hasBuff, string missingBuff, double range)
        {
            var t = Target;
            if (t == null) return false;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            return _ctx.NearbyAlive.Any(e =>
                e.Address != targetAddr &&
                Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, hasBuff) &&
                !HasEntityBuff(e, missingBuff));
        }

        // True if one monster near the target carries both buffs at once. Use to detect that
        // a two-debuff combo (e.g. Essence Drain + Contagion) is already running on the pack.
        public bool AnyNearTargetHasBothBuffs(string buffA, string buffB, double range)
        {
            var t = Target;
            if (t == null) return false;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            return _ctx.NearbyAlive.Any(e =>
                e.Address != targetAddr &&
                Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, buffA) &&
                HasEntityBuff(e, buffB));
        }

        // ---- Non-monster entity queries ----
        //
        // Counts nearby non-monster entities, plus live friendly monsters such as totems, whose
        // metadata path contains pathSubstring: deployed objects, spell effects, walls, totems.
        // Use a distinctive fragment, not the full path, e.g. NearbyObjectCount("TornadoShotTornado", 20)
        // or ObjectCountNearTarget("Totems/ShockwaveTotem", 30).

        public int NearbyObjectCount(string pathSubstring, double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            return CountObjects(pathSubstring, player.GridPos, range);
        }

        public int ObjectCountNearTarget(string pathSubstring, double range)
        {
            var t = Target;
            if (t == null) return 0;
            return CountObjects(pathSubstring, t.GridPos, range);
        }

        // True if any object matching pathA is within range of any object matching pathB.
        //   ObjectNearObject("Totems/ShockwaveTotem", "FrostWall/ShieldBarricade", 30)
        public bool ObjectNearObject(string pathA, string pathB, double range)
        {
            var objects = _ctx.NearbyObjects;
            var paths = _ctx.NearbyObjectPaths;
            if (objects == null || paths == null || string.IsNullOrEmpty(pathA) || string.IsNullOrEmpty(pathB)) return false;
            int n = Math.Min(objects.Count, paths.Count);
            for (int i = 0; i < n; i++)
            {
                if (!paths[i].Contains(pathA, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (CountObjects(pathB, objects[i].GridPos, range) > 0) return true;
                }
                catch { }
            }
            return false;
        }

        // Casts of skillName since the latest cast of any skill in sinceSkills (comma list).
        //   CastsSince("ShieldWallPlayer", "InfernalCryPlayer,FerociousRoarPlayer") < 2
        public int CastsSince(string skillName, string sinceSkills)
        {
            var since = (sinceSkills ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return _ctx.CastTracker?.CastsSince(skillName, since) ?? 0;
        }

        private int CountObjects(string pathSubstring, Vector2 origin, double range)
        {
            var objects = _ctx.NearbyObjects;
            var paths = _ctx.NearbyObjectPaths;
            if (objects == null || paths == null || string.IsNullOrEmpty(pathSubstring)) return 0;

            float rangeSqf = (float)(range * range);
            int count = 0;

            // Index-parallel lists — paths[i] is the cached Entity.Path of objects[i].
            int n = Math.Min(objects.Count, paths.Count);
            for (int i = 0; i < n; i++)
            {
                if (!paths[i].Contains(pathSubstring, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (Vector2.DistanceSquared(origin, objects[i].GridPos) <= rangeSqf) count++;
                }
                catch { }
            }
            return count;
        }

        // ---- Minion state ----

        // Returns true if any nearby minion whose path contains minionPath
        // has a skill named skillName that is not on cooldown.
        // Example: MinionSkillReady("SkeletonArcherPlayerSummoned", "GasShotSkeletonSniperMinion")
        public bool MinionSkillReady(string minionPath, string skillName)
        {
            // Pass 1 — NearbyAlive snapshot (reliable managed references, no DeployedObject.Entity null risk).
            foreach (var entity in _ctx.NearbyAlive)
            {
                if (MinionHasSkillReady(entity, minionPath, skillName))
                    return true;
            }

            // Pass 2 — Actor.DeployedObjects fallback (covers minions outside scan radius).
            var player = _ctx.Player;
            if (player == null) return false;
            try
            {
                if (!player.TryGetComponent<Actor>(out var playerActor)) return false;
                var deployed = playerActor.DeployedObjects;
                if (deployed == null) return false;
                foreach (var obj in deployed)
                {
                    Entity entity;
                    try { entity = obj?.Entity; } catch { continue; }
                    if (MinionHasSkillReady(entity, minionPath, skillName))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static bool MinionHasSkillReady(Entity entity, string minionPath, string skillName)
        {
            try
            {
                if (entity == null || !entity.IsValid || !entity.IsAlive) return false;
                var path = entity.Path ?? "";
                if (!path.Contains(minionPath, StringComparison.OrdinalIgnoreCase)) return false;
                if (!entity.TryGetComponent<Actor>(out var actor)) return false;
                var skills = actor.ActorSkills;
                if (skills == null) return false;
                foreach (var skill in skills)
                {
                    if (skill == null) continue;
                    if (!string.Equals(skill.Name, skillName, StringComparison.OrdinalIgnoreCase)) continue;
                    return !skill.IsOnCooldown;
                }
            }
            catch { }
            return false;
        }

        // ---- Cast history ----

        // Returns true if skillName was cast on the current target within cooldownMs milliseconds.
        // Use this to prevent re-casting a projectile skill before it lands on the target.
        public bool RecentlyCastOn(string skillName, double cooldownMs) =>
            _ctx.CastTracker?.WasRecentlyCast(Target, skillName, cooldownMs) ?? false;

        // Returns true if skillName was cast at any target within cooldownMs.
        // Target-independent counterpart to RecentlyCastOn — use for rotation-wide
        // throttles that must survive a target switch.
        public bool RecentlyCast(string skillName, double cooldownMs) =>
            _ctx.CastTracker?.WasRecentlyCastAnywhere(skillName, cooldownMs) ?? false;

        // For limited ground effects with no entity (Volcano). True if ANY ONE of the newest
        // `limit` placements still active (within durationMs) is near the current target. It does
        // NOT wait for `limit` placements, so with one placement down it is already true and a
        // second is never cast. To fill every slot use GroundSlotsFree(skill) > 0, which reads
        // the limit and duration from the skill's own stats.
        public bool GroundCovered(string skillName, double range, double durationMs, int limit)
        {
            var t = Target;
            if (t == null) return false;
            return _ctx.CastTracker?.IsCoveredByPlacement(skillName, t.GridPos, range, durationMs, limit) ?? false;
        }

        // A frozen White/Magic monster has a Rare/Unique next to it (see TargetMode.FrozenNearElite).
        public bool FrozenNearElite => _ctx.PickFrozenNearElite() != null;

        // Number of the player's detached actions run by skillName. Lingering effects such as
        // Orb of Storms keep one entry per instance that is still up.
        public int DetachedCount(string skillName)
        {
            try
            {
                if (_ctx.Player == null || !_ctx.Player.TryGetComponent<Actor>(out var actor)) return 0;
                return actor.DetachedActions?.Count(a => a?.Skill?.Name == skillName) ?? 0;
            }
            catch { return 0; }
        }

        // True while a press of skillName has not been seen to start casting. A rule uses it
        // to avoid pressing another key over a queued cast.
        public bool CastPending(string skillName) =>
            _ctx.CastTracker?.IsPending(skillName) ?? false;

        // How many placements of skillName are currently active (same limit/duration rules).
        public int ActiveGround(string skillName, double durationMs, int limit) =>
            _ctx.CastTracker?.ActivePlacements(skillName, durationMs, limit) ?? 0;

        // ---- Ground effects: limit and duration read from the skill itself ----

        // Reads a skill stat (GameStat enum name, e.g. "BaseLimit") from the live actor skill.
        // Returns 0 when the skill or stat is absent.
        public double SkillStat(string skillName, string stat)
        {
            if (!Enum.TryParse<GameStat>(stat, out var gs)) return 0;
            return global::CombatAgent.Core.Combat.Skills.ActorSkillReader.TryGetStat(_ctx.Player, skillName, gs, out var v) ? v : 0;
        }

        // Max placements of a limited ground skill. The limit support (Overabundance) shows up
        // as BaseLimit = 1 on the skill, on top of the skill's own single placement: 1 + BaseLimit.
        public int SkillLimit(string skillName) => 1 + (int)Math.Max(0, SkillStat(skillName, "BaseLimit"));

        // How long a placement lasts, counted from the press: SkillEffectDuration (already
        // includes the limit support's duration cut) plus the cast time before the effect starts.
        // Falls back to 4000 ms when the stat cannot be read.
        public double SkillDurationMs(string skillName)
        {
            double d = SkillStat(skillName, "SkillEffectDuration");
            if (d <= 0) d = 4000;
            return d + SkillStat(skillName, "SpellCastDurationMs");
        }

        // How many more placements fit before the skill's limit is reached.
        //   GroundSlotsFree("VolcanoPlayer") > 0
        public int GroundSlotsFree(string skillName)
        {
            int limit = SkillLimit(skillName);
            return limit - ActiveGround(skillName, SkillDurationMs(skillName), limit);
        }

        // The Combo Range menu setting (grid units). Use it in conditions instead of a literal, so
        // every profile follows the one setting: TargetDistance <= ComboRange
        public double ComboRange => CombatAgent.Instance?.Settings?.Combat?.ComboRange?.Value ?? 55f;

        // True when the target has at least "Elite In Pack: Monsters" other monsters within
        // "Elite In Pack: Radius", or the player does (menu settings). False when that setting is 0. An elite target in
        // a pack is judged Normal for AppliesTo; TargetIsElite itself stays rarity-only, so use
        // "TargetIsElite && !TargetInPack" for a lone elite.
        public bool TargetInPack
        {
            get
            {
                var c = CombatAgent.Instance?.Settings?.Combat;
                int need = c?.ElitePackMonsters?.Value ?? 0;
                if (need <= 0) return false;
                float radius = c.ElitePackRadius.Value;
                if (MonstersNearTarget(radius) >= need) return true;
                // The player being surrounded counts too. The target itself is not one of them.
                var t = Target;
                var player = _ctx.Player;
                int around = NearbyMonsters(radius);
                if (t != null && player != null && Vector2.Distance(player.GridPos, t.GridPos) <= radius) around--;
                return around >= need;
            }
        }

        // True if skillName was the single most recent cast, at any target. Two rules that each
        // require the other's skill to have been the last cast alternate strictly, which is how
        // a profile expresses an A/B rotation. If one of the pair is on cooldown, give it a
        // second unconditional rule at a lower priority so the other still fires.
        public bool LastCast(string skillName) =>
            string.Equals(_ctx.CastTracker?.LastSkill, skillName, StringComparison.Ordinal);

        // ---- Skill state ----

        // True if the skill is bound on the skill bar at all, whether or not it can be used
        // right now. Use to gate a setup skill on its payoff skill being slotted.
        public bool SkillEquipped(string name) =>
            _ctx.Skills?.Any(s => s.Name == name) ?? false;

        public bool SkillCanUse(string name)
        {
            var skill = _ctx.Skills?.FirstOrDefault(s => s.Name == name);
            return (skill?.CanUse ?? false)
                && !global::CombatAgent.Core.Combat.Skills.ActorSkillReader.AnyOnCooldown(_ctx.Player, name)
                && global::CombatAgent.Core.Combat.Skills.ChargeTracker.Available(_ctx.Player, name) > 0;
        }

        // Cooldown charges left (ChargeTracker): read from memory, less presses not yet seen
        // there; falls back to a timer model if the read fails. 0 when the skill is not on the bar;
        // a skill without a cooldown reports 99.
        //   SkillCharges("ConcussiveTrapThrowPlayer") >= 2
        public int SkillCharges(string name)
        {
            if (!SkillEquipped(name)) return 0;
            int n = global::CombatAgent.Core.Combat.Skills.ChargeTracker.Available(_ctx.Player, name);
            return n == int.MaxValue ? 99 : n;
        }

        // True if an attack worth dodging (Settings > Dodge) lands on the player or the target within this many
        // ms. For skills that cannot be cancelled by a dodge roll, such as leaps:  !DangerSoon(900)
        public bool DangerSoon(int withinMs)
        {
            var avoider = global::CombatAgent.Features.Dodge.DangerAvoider.Current;
            if (avoider == null || _ctx.Player == null) return false;
            var at = Target;
            return at == null
                ? avoider.LandsSoon(withinMs, _ctx.Player.GridPos)
                : avoider.LandsSoon(withinMs, _ctx.Player.GridPos, at.GridPos);
        }

        // Current Glory of a skill, read from memory. -1 when it cannot be read (skill not socketed, or
        // the game was patched), so a rule can fall back to an estimate:
        //   Glory("SandblastPlayer") >= 100
        //   (Glory("SandblastPlayer") >= 100 || (Glory("SandblastPlayer") < 0 && MsSinceBuff("sand_vortex") >= 12000))
        // How much a skill needs: SkillStat(name, "VirtualAmountOfGloryRequired").
        public double Glory(string name) =>
            global::CombatAgent.Core.Combat.Skills.GloryMemory.Read(_ctx.Player, name);

        // True while the player is mid-ability and the current action's name contains the given text
        // (case-insensitive). Channelled skills show up under their animation action, for example
        // Oil Barrage is "ElectricSpit". Use it to keep a channel going after the resource that
        // started it is spent:  "PowerCharges >= 3 || IsChannelling(\"ElectricSpit\")".
        // Read live from the player's actor each call; returns false when it cannot be read.
        public bool IsChannelling(string actionName)
        {
            try
            {
                if (string.IsNullOrEmpty(actionName)) return false;
                var player = _ctx.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return false;
                if (!actor.Action.HasFlag(ActionFlags.UsingAbility)) return false;
                var type = actor.CurrentAction?.ActionType.ToString();
                return type != null && type.IndexOf(actionName, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }


        // Current stage of a staged skill: channel progress (Snipe runs 0..20), reload step
        // (crossbow ammo skills sit at 3 when a reload is due), or deployed-object count for
        // skills that encode it there (Orb of Storms is stage - 2).
        // Returns 0 when the skill is not on the bar, so a missing skill never wedges a rule.
        public int SkillStage(string name)
        {
            // See ActorSkillReader: the skill bar can hand back the idle duplicate of a skill.
            int best = 0;
            try { best = _ctx.Skills?.FirstOrDefault(s => s.Name == name)?.Skill?.SkillUseStage ?? 0; } catch { }
            int live = global::CombatAgent.Core.Combat.Skills.ActorSkillReader.MaxStage(_ctx.Player, name);
            return live > best ? live : best;
        }

        // Charge-and-release skills (Ember Fusillade). The stage climbs while charging and is
        // released at releaseStage, after which it FALLS back to idle as the volley fires. A plain
        // "stage < releaseStage" rule cannot tell those apart, so mid-volley it matched again at
        // stage 10 and re-pressed the skill, recharging it instead of letting it finish.
        // This latches once the stage reaches releaseStage and stays true until it is back at the
        // idle stage (<= 3) or MaxReleaseMs has passed. Call it first in the condition so every
        // tick observes the stage.
        private static readonly System.Collections.Generic.Dictionary<string, long> _releaseLatch = new();
        private const long MaxReleaseMs = 4000;

        public bool SkillReleasing(string name, int releaseStage)
        {
            int stage = SkillStage(name);
            long now = System.Environment.TickCount64;
            if (_releaseLatch.TryGetValue(name, out long since))
            {
                if (stage <= 3 || now - since > MaxReleaseMs) { _releaseLatch.Remove(name); return false; }
                return true;
            }
            if (stage >= releaseStage) { _releaseLatch[name] = now; return true; }
            return false;
        }

        // Cooldown charges left, read straight from game memory with corrected offsets
        // (CooldownMemory). Stand-in for ExileApi's RemainingUses until its cooldown offsets
        // are fixed. 0 when the skill is not on the bar; 99 for a skill without charges.
        //   TempRemainingUses("FireTrapThrowPlayer") >= 2
        public int TempRemainingUses(string name)
        {
            if (!SkillEquipped(name)) return 0;
            return global::CombatAgent.Core.Combat.Skills.CooldownMemory.TryRead(_ctx.Player, name, out var c)
                ? c.Remaining : 99;
        }

        // Remaining charges of a cooldown-with-uses skill (grenades). Returns 0 when the skill
        // is absent, which makes cross-skill comparisons treat an unslotted skill as depleted.
        public int SkillUses(string name)
        {
            try { return _ctx.Skills?.FirstOrDefault(s => s.Name == name)?.Skill?.RemainingUses ?? 0; }
            catch { return 0; }
        }

        // ---- Constants ----

        public bool Always => true;

        // ---- The game's own reach and timing numbers for a skill (from its stats) ----
        //
        //   SkillMaxAttackDistance("PerforatePlayer")  how far the skill attacks from
        //                                               (MainHandMaximumAttackDistance), 0 if none
        //   SkillWeaponReach("PerforatePlayer")        weapon reach incl. melee range
        //                                               (VirtualMainHandTotalAttackDistance)
        //   SkillRadius("SandDiskPlayer")              area radius (ActiveSkillAreaOfEffectRadius)
        //   SkillReach("PerforatePlayer")              first known of the three above, 0 if none
        //   TargetInReach("PerforatePlayer", 5)        TargetDistance <= SkillReach + 5
        //                                               (true when the reach is unknown)
        //   SkillAttackMs("ChannelledSandScourPlayer") attack or cast time in ms, 0 if none
        //
        // All in grid units, the same as TargetDistance. Read live, so gear and passives count.
        public double SkillMaxAttackDistance(string skillName) => SkillStat(skillName, "MainHandMaximumAttackDistance");
        public double SkillWeaponReach(string skillName) => SkillStat(skillName, "VirtualMainHandTotalAttackDistance");
        public double SkillRadius(string skillName) => SkillStat(skillName, "ActiveSkillAreaOfEffectRadius");

        public double SkillReach(string skillName)
        {
            double r = SkillMaxAttackDistance(skillName);
            if (r <= 0) r = SkillRadius(skillName);
            if (r <= 0) r = SkillWeaponReach(skillName);
            return r;
        }

        public bool TargetInReach(string skillName, double extra)
        {
            double reach = SkillReach(skillName);
            return reach <= 0 || TargetDistance <= reach + extra;
        }

        public double SkillAttackMs(string skillName)
        {
            double ms = SkillStat(skillName, "AttackDurationMs");
            return ms > 0 ? ms : SkillStat(skillName, "SpellCastDurationMs");
        }

        // ---- Static helpers ----

        private static bool HasEntityBuff(Entity e, string buffName)
        {
            try
            {
                if (!e.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return false;
                return buffs.BuffsList.Any(b => b?.Name == buffName);
            }
            catch { return false; }
        }

        private static bool HasShockedBuff(Entity e) => HasEntityBuff(e, "shocked");

        private static bool IsUsingAbility(Entity e)
        {
            try
            {
                if (!e.TryGetComponent<Actor>(out var actor)) return false;
                return actor.Action.HasFlag(ActionFlags.UsingAbility);
            }
            catch { return false; }
        }

        private static bool IsCullableEntity(Entity e)
        {
            try
            {
                if (!e.TryGetComponent<Life>(out var life)) return false;
                if (life.MaxHP <= 0 || life.CurHP <= 0) return false;
                float hp = (float)life.CurHP / life.MaxHP;
                return e.Rarity switch
                {
                    MonsterRarity.Unique => hp <= 0.05f,
                    MonsterRarity.Rare   => hp <= 0.10f,
                    MonsterRarity.Magic  => hp <= 0.20f,
                    MonsterRarity.White  => hp <= 0.30f,
                    _                   => false,
                };
            }
            catch { return false; }
        }
    }
}

using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using System;
using System.Collections.Generic;

namespace CombatAgent.Features.Targeting.EntityInformation
{
    // The one definition of "a monster the plugin should count or fight".
    //
    // A monster qualifies only when it is alive, hostile, targetable, not hidden and can be
    // damaged. Boss mechanics park invulnerable hidden monsters around the fight (for example
    // the King's Attendants around Jamanra: IsHidden, CannotBeDamaged, IgnoredByEnemyTargetSelection).
    // Counting those turned a lone boss into a "pack" of 14 for the pack rules.
    //
    // Used by target selection, the rule context (NearbyMonsters and every target mode that
    // scans NearbyAlive), the priority calculator's neighbour counts and the shape preview, so
    // they can never disagree about what a monster is.
    public static class MonsterFilter
    {
        // CannotBeDamaged is a stats-dictionary read, the dearest part of the check, and this runs
        // for every nearby monster every tick. Cache the answer briefly per entity.
        private const long CacheMs = 500;
        private static readonly Dictionary<long, (long at, bool immune)> _immuneCache = new();

        public static bool IsCountable(Entity e)
        {
            try
            {
                if (e == null || !e.IsValid) return false;
                if (!e.IsAlive || e.IsDead) return false;
                if (!e.IsHostile || !e.IsTargetable || e.IsHidden) return false;
                return !CannotBeDamaged(e);
            }
            catch { return false; }
        }

        public static bool CannotBeDamaged(Entity e)
        {
            try
            {
                long now = Environment.TickCount64;
                long addr = e.Address;
                if (_immuneCache.TryGetValue(addr, out var c) && now - c.at < CacheMs) return c.immune;

                bool immune = e.Stats != null
                              && e.Stats.TryGetValue(GameStat.CannotBeDamaged, out var v) && v == 1;
                // The Life component's own invulnerable flag (boss phases, shielded monsters).
                if (!immune && e.TryGetComponent<Life>(out var life) && life.Invulnerable) immune = true;
                if (_immuneCache.Count > 2000) _immuneCache.Clear();
                _immuneCache[addr] = (now, immune);
                return immune;
            }
            catch { return false; }
        }

        public static void Clear() => _immuneCache.Clear();
    }
}

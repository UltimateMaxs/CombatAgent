using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using System;
using System.Collections.Generic;

namespace CombatAgent.Core.Combat.Skills
{
    // Reads the current Glory of a skill straight from game memory. ExileApi only knows the fixed
    // numbers (how much a skill needs, its maximum) and calls a Glory skill usable even at 0 Glory.
    // Where the value is kept, and how it is found again after a patch: see GloryFinder.
    public static class GloryMemory
    {
        // Rules ask many times per tick; one read per short window is plenty.
        private const long CacheMs = 30;
        private static long _readAt = -1;
        private static long _readFor;
        private static readonly Dictionary<string, double> _glory = new();
        private static readonly GloryFinder _finder = new(OnNewRoute);

        // Current Glory of a skill, or -1 when it cannot be read. A skill listed for more than one
        // weapon set reports the fuller one.
        public static double Read(Entity player, string name)
        {
            if (player == null || string.IsNullOrEmpty(name)) return -1;
            long now = Environment.TickCount64;
            if (_readAt < 0 || now - _readAt >= CacheMs || _readFor != player.Address)
            {
                _readAt = now;
                _readFor = player.Address;
                _glory.Clear();
                try { ReadAll(player, now); }
                catch { _glory.Clear(); }
            }
            return _glory.TryGetValue(name, out double g) ? g : -1;
        }

        private static void ReadAll(Entity player, long now)
        {
            var m = player.M;
            if (m == null || !player.TryGetComponent<Actor>(out var actor) || actor.ActorSkills == null) return;
            var components = player.HashComponents;
            if (components == null || components.Count == 0) return;

            var addresses = new HashSet<long>();
            foreach (var s in actor.ActorSkills) if (s != null && s.Address != 0) addresses.Add(s.Address);

            var bySkill = _finder.Read((a, n) => m.ReadBytes(a, n), components, player.Address, now, addresses,
                () => GlorySkills(actor));
            if (bySkill == null) return;

            foreach (var s in actor.ActorSkills)
            {
                if (s == null || s.Address == 0 || !bySkill.TryGetValue(s.Address, out int raw)) continue;
                var name = s.Name;
                if (string.IsNullOrEmpty(name)) continue;
                double glory = raw / 100.0;
                if (!_glory.TryGetValue(name, out double known) || glory > known) _glory[name] = glory;
            }
        }

        // Address -> maximum Glory of every skill that uses Glory.
        private static Dictionary<long, int> GlorySkills(Actor actor)
        {
            var result = new Dictionary<long, int>();
            foreach (var s in actor.ActorSkills)
            {
                if (s == null || s.Address == 0) continue;
                var stats = s.Stats;
                if (stats != null && stats.TryGetValue(GameStat.VirtualMaximumAmountOfGlory, out int max) && max > 0)
                    result[s.Address] = max;
            }
            return result;
        }

        private static void OnNewRoute(GloryRoute route)
        {
            DebugWindow.LogMsg($"[CombatAgent] Glory moved, new route found: {route}");
            CombatAgent.Instance?.Recorder?.Event("glory_route", new { route = route.ToString() });
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatAgent.Core.Combat.Skills
{
    // The way from the player to the Glory values.
    public sealed record GloryRoute(ushort Key, int Owner, int Map, int Skill, int Glory)
    {
        // Found with DevTree on 18 Dec 2026 (PoE2 1.0), checked across zone changes:
        //   Player.HashComponents[0xB6A6]  -> component that ExileApi has no name for
        //   component + 0x10   owner entity (sanity check)
        //   component + 0x168  std::map head node, + 0x170 count; root = head + 0x08
        //   node      + 0x00 / 0x08 / 0x10  left / parent / right
        //   node      + 0x20   uint skill instance id (low byte 0x40 / 0x41 = weapon set 0 / 1)
        //   node      + 0x30   ActorSkill address
        //   node      + 0x3C   int Glory * 100
        // One node per Glory skill and weapon set. After a patch, update this line from the
        // "Glory moved" message in the HUD log.
        public static readonly GloryRoute Known = new(0xB6A6, 0x10, 0x168, 0x30, 0x3C);

        public override string ToString() =>
            $"key 0x{Key:X}, owner +0x{Owner:X}, map +0x{Map:X}, skill +0x{Skill:X}, glory +0x{Glory:X}";
    }

    // Reads Glory through the known route. The route counts as broken when the checks on the way fail,
    // when its entries do not name any of the player's skills, or when the numbers stand still for a
    // minute of fighting without being full. Only then does it search, quickest first:
    //   1. the same layout under another component key: used at once
    //   2. any map in any component of the player whose entries point to a Glory skill. Which number in
    //      the entry is Glory shows at a cast: it was exactly at the maximum and is suddenly (nearly) 0.
    //      Glory also drains outside combat, but slowly. A number that drops sharply without having
    //      been (nearly) full is ruled out.
    // Until a route is found Read returns null and the rules fall back to their estimate.
    // A route found by the search is kept until the HUD restarts.
    public sealed class GloryFinder
    {
        private const int MaxNodes = 64;
        private const int MaxGlory = 1000;              // nothing needs this much; higher = misread
        private const int ComponentBytes = 0x800;
        private const int NodeBytes = 0x100;
        private const int FirstValue = 0x20;            // a map node starts with its links and flags
        private const long SearchEveryMs = 5000;
        private const long SlowSearchEveryMs = 60000;   // after this many tries without a trace
        private const int QuickSearches = 12;
        private const long WatchEveryMs = 50;
        private const long StillMs = 60000;             // numbers that never move in this time are not Glory
        private const long MaxPauseMs = 1000;           // rules not asked for longer than this = not fighting
        private const long MaxGapMs = 3000;             // longer between two looks: a drop proves nothing

        private sealed class Candidate
        {
            public ushort Key;
            public int Owner, Map, Skill;
            public readonly HashSet<int> Possible = new();                        // offsets that can be Glory
            public readonly Dictionary<(long skill, int offset), (int value, long at)> Last = new();
        }

        private readonly Action<GloryRoute> _onNewRoute;
        private readonly List<Candidate> _candidates = new();
        private long _searchedAt = long.MinValue / 2;
        private long _watchedAt = long.MinValue / 2;
        private int _searches;
        private Dictionary<long, int> _last = new();
        private long _lastReadAt = long.MinValue / 2;
        private long _stillFor;

        public GloryRoute Route { get; private set; } = GloryRoute.Known;

        public GloryFinder(Action<GloryRoute> onNewRoute) => _onNewRoute = onNewRoute;

        // ActorSkill address -> Glory * 100, or null when it cannot be read.
        // allSkills: addresses of the player's skills. glorySkills (address -> maximum Glory) costs more
        // and is only asked for when something looks wrong.
        public Dictionary<long, int> Read(Func<long, int, byte[]> read, Dictionary<ushort, long> components,
            long player, long now, HashSet<long> allSkills, Func<Dictionary<long, int>> glorySkills)
        {
            if (components.TryGetValue(Route.Key, out long component))
            {
                var values = ReadRoute(read, component, player, Route);
                if (values != null && values.Keys.Any(allSkills.Contains) && !StandsStill(values, now, glorySkills))
                {
                    _searches = 0;
                    _candidates.Clear();
                    return values;
                }
            }

            bool search = now - _searchedAt >= (_searches < QuickSearches ? SearchEveryMs : SlowSearchEveryMs);
            bool watch = _candidates.Count > 0 && now - _watchedAt >= WatchEveryMs;
            if (!search && !watch) return null;

            var skills = glorySkills();
            if (skills.Count == 0) return null;         // nothing to look for: no Glory skill socketed
            GloryRoute found = null;
            if (watch) { _watchedAt = now; found = Watch(read, components, player, now, skills); }
            if (found == null && search)
            {
                _searchedAt = now;
                _searches++;
                found = SameLayout(read, components, player, skills);
                if (found == Route) found = null;       // that one was just judged broken
                if (found == null) FindMaps(read, components, player, skills);
            }
            if (found == null) return null;

            Route = found;
            _candidates.Clear();
            _searches = 0;
            _stillFor = 0;
            _last = new();
            _onNewRoute?.Invoke(found);
            return ReadRoute(read, components[found.Key], player, found);
        }

        // A wrong spot can hold harmless numbers, such as 0 for ever, and the skill would never be cast.
        // Real Glory keeps moving in a fight; only a full one may stand still.
        private bool StandsStill(Dictionary<long, int> values, long now, Func<Dictionary<long, int>> glorySkills)
        {
            bool same = values.Count == _last.Count && values.All(v => _last.TryGetValue(v.Key, out int was) && was == v.Value);
            if (!same) _stillFor = 0;
            else if (now - _lastReadAt <= MaxPauseMs) _stillFor += now - _lastReadAt;
            _last = values;
            _lastReadAt = now;
            if (_stillFor < StillMs) return false;
            if (!glorySkills().Any(s => values.TryGetValue(s.Key, out int v) && v == s.Value * 100)) return true;
            _stillFor = 0;
            return false;
        }

        private static Dictionary<long, int> ReadRoute(Func<long, int, byte[]> read, long component, long player, GloryRoute r)
        {
            var nodes = Nodes(read, component, player, r.Owner, r.Map, Math.Max(r.Skill + 8, r.Glory + 4));
            if (nodes == null) return null;
            var result = new Dictionary<long, int>();
            foreach (var b in nodes)
            {
                int raw = BitConverter.ToInt32(b, r.Glory);
                if (raw < 0 || raw > MaxGlory * 100) return null;
                result[BitConverter.ToInt64(b, r.Skill)] = raw;
            }
            return result;
        }

        // Every node of the std::map at component + map, or null when there is no sound map there.
        private static List<byte[]> Nodes(Func<long, int, byte[]> read, long component, long player, int owner, int map, int size)
        {
            if (component == 0 || player == 0 || ReadLong(read, component + owner) != player) return null;
            long head = ReadLong(read, component + map);
            long count = ReadLong(read, component + map + 8);
            return head == 0 || count < 0 || count > MaxNodes ? null : Nodes(read, head, count, size);
        }

        private static List<byte[]> Nodes(Func<long, int, byte[]> read, long head, long count, int size)
        {
            var result = new List<byte[]>();
            var seen = new HashSet<long>();
            var todo = new Stack<long>();
            todo.Push(ReadLong(read, head + 0x08));
            while (todo.Count > 0 && seen.Count < count)
            {
                long node = todo.Pop();
                if (node == 0 || node == head || !seen.Add(node)) continue;
                var b = read(node, size);
                if (b == null || b.Length < size) return null;
                result.Add(b);
                todo.Push(BitConverter.ToInt64(b, 0x00));
                todo.Push(BitConverter.ToInt64(b, 0x10));
            }
            return result.Count == count ? result : null;
        }

        private static GloryRoute SameLayout(Func<long, int, byte[]> read, Dictionary<ushort, long> components,
            long player, Dictionary<long, int> skills)
        {
            foreach (var (key, component) in components)
            {
                var route = GloryRoute.Known with { Key = key };
                var values = ReadRoute(read, component, player, route);
                if (values == null || !skills.Keys.Any(values.ContainsKey)) continue;
                if (skills.All(s => !values.TryGetValue(s.Key, out int v) || v <= s.Value * 100)) return route;
            }
            return null;
        }

        private void FindMaps(Func<long, int, byte[]> read, Dictionary<ushort, long> components,
            long player, Dictionary<long, int> skills)
        {
            foreach (var (key, component) in components)
            {
                var data = ReadUpTo(read, component, ComponentBytes);
                int owner = -1;
                for (int i = 0; i < Math.Min(data.Length, 0x40); i += 8)
                    if (BitConverter.ToInt64(data, i) == player) { owner = i; break; }
                if (owner < 0) continue;

                for (int map = 0; map + 16 <= data.Length; map += 8)
                {
                    long head = BitConverter.ToInt64(data, map);
                    long count = BitConverter.ToInt64(data, map + 8);
                    if (head < 0x10000 || head % 8 != 0 || count < 1 || count > MaxNodes) continue;
                    long root = ReadLong(read, head + 0x08);
                    if (root == 0 || ReadLong(read, root + 0x08) != head) continue;     // not a map
                    var nodes = Nodes(read, head, count, NodeBytes);
                    if (nodes == null) continue;

                    for (int at = FirstValue; at + 8 <= NodeBytes; at += 8)
                    {
                        int skillAt = at;
                        if (!nodes.Any(b => skills.ContainsKey(BitConverter.ToInt64(b, skillAt)))) continue;
                        if (_candidates.Any(c => c.Key == key && c.Map == map && c.Skill == skillAt)) continue;
                        var c = new Candidate { Key = key, Owner = owner, Map = map, Skill = skillAt };
                        for (int g = FirstValue; g + 4 <= NodeBytes; g += 4)
                            if (g + 4 <= skillAt || g >= skillAt + 8) c.Possible.Add(g);
                        _candidates.Add(c);
                    }
                }
            }
        }

        private GloryRoute Watch(Func<long, int, byte[]> read, Dictionary<ushort, long> components,
            long player, long now, Dictionary<long, int> skills)
        {
            foreach (var c in _candidates)
            {
                if (!components.TryGetValue(c.Key, out long component)) continue;
                var nodes = Nodes(read, component, player, c.Owner, c.Map, NodeBytes);
                if (nodes == null) continue;
                foreach (var b in nodes)
                {
                    long skill = BitConverter.ToInt64(b, c.Skill);
                    if (!skills.TryGetValue(skill, out int max)) continue;
                    int full = max * 100;
                    foreach (int g in c.Possible.ToList())
                    {
                        int v = BitConverter.ToInt32(b, g);
                        if (v < 0 || v > full) { c.Possible.Remove(g); continue; }      // never Glory
                        bool known = c.Last.TryGetValue((skill, g), out var was) && now - was.at <= MaxGapMs;
                        c.Last[(skill, g)] = (v, now);
                        if (!known || was.value - v <= full / 5) continue;              // rising or draining
                        if (was.value == full && v <= full / 10)
                            return new GloryRoute(c.Key, c.Owner, c.Map, c.Skill, g);
                        if (was.value < full * 8 / 10) c.Possible.Remove(g);            // Glory never drops when not full
                    }
                }
            }
            return null;
        }

        // Reads in small steps, so an unreadable page behind a short component does not lose the rest.
        private static byte[] ReadUpTo(Func<long, int, byte[]> read, long address, int size)
        {
            const int step = 0x100;
            var all = new List<byte>(size);
            for (int i = 0; i < size; i += step)
            {
                var b = read(address + i, step);
                if (b == null || b.Length < step) break;
                all.AddRange(b);
            }
            return all.ToArray();
        }

        private static long ReadLong(Func<long, int, byte[]> read, long address)
        {
            var b = read(address, 8);
            return b == null || b.Length < 8 ? 0 : BitConverter.ToInt64(b, 0);
        }
    }
}

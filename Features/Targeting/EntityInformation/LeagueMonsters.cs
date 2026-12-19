using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;

namespace CombatAgent.Features.Targeting.EntityInformation
{
    // Tells monsters of a league mechanic (Abyss, Breach, Ritual, Expedition, strongboxes, shrines, ...)
    // from the normal monsters of a map. The game has no single flag for it, but it shows in the folder a
    // monster comes from, or, when ordinary monsters are used, in the buffs and modifiers they get.
    public static class LeagueMonsters
    {
        private static readonly Regex Paths = new(
            @"/League[A-Z]|/Breach/|/Conquerors/|/Conquerors[A-Z]|/EssenceMod|Strongbox",
            RegexOptions.Compiled);

        private static readonly Regex BuffNames = new(
            @"^(ritual_|abyssal_touched|is_shrine_monster|breach_|expedition|incursion)|strongbox_monster",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // SpiritOf...: monsters touched by an Azmeri wisp. Not MonsterAffliction...: that is on every
        // ordinary monster in the Delirium fog.
        private static readonly Regex ModNames = new(
            @"^(ExpeditionMonsterMod|SpiritOf|SpiritTouched|SpiritPossessed|MonsterAbyss|MonsterBreach|MonsterRitual|MonsterIncursion)",
            RegexOptions.Compiled);

        public static bool IsLeague(string path, IEnumerable<string> buffs, IEnumerable<string> mods) =>
            (path != null && Paths.IsMatch(path)) ||
            (buffs?.Any(b => b != null && BuffNames.IsMatch(b)) ?? false) ||
            (mods?.Any(m => m != null && ModNames.IsMatch(m)) ?? false);

        // Yes is kept for good: some of the buffs only last while a monster appears. No is checked again.
        private const long RecheckMs = 500;
        private static readonly Dictionary<uint, long> _checked = new();    // id -> when; long.MaxValue = yes

        public static bool Is(Entity e)
        {
            try
            {
                long now = Environment.TickCount64;
                if (_checked.TryGetValue(e.Id, out long at) && (at == long.MaxValue || now - at < RecheckMs))
                    return at == long.MaxValue;

                bool league = IsLeague(e.Path, null, null);
                if (!league && e.TryGetComponent<Buffs>(out var buffs))
                    league = IsLeague(null, buffs.BuffsList?.Select(b => b.Name), null);
                if (!league && e.TryGetComponent<ObjectMagicProperties>(out var magic))
                    league = IsLeague(null, null, magic.Mods);

                if (_checked.Count > 5000) _checked.Clear();
                _checked[e.Id] = league ? long.MaxValue : now;
                return league;
            }
            catch { return false; }
        }

        public static void Clear() => _checked.Clear();
    }
}

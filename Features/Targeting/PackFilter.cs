using System;
using System.Collections.Generic;
using System.Numerics;

namespace CombatAgent.Features.Targeting
{
    // Ignore Normal Monsters (Settings > Targeting): white monsters only count as targets when enough
    // monsters of any rarity stand together. A pack that was big enough once is fought to the end, even
    // when only a few of it are left. Only numbers in and out, so it can be tested without the game.
    public class PackFilter
    {
        private const float PackRadius = 30f;    // grid units around one monster that count as one pack

        private readonly HashSet<uint> _accepted = new();
        private int _minPack = -1;

        // ids / positions / normal: one entry per monster. Returns which of them may be attacked.
        // minPack 0 = never attack normal ones.
        public bool[] Allowed(IReadOnlyList<uint> ids, IReadOnlyList<Vector2> positions, IReadOnlyList<bool> normal, int minPack)
        {
            if (minPack != _minPack)
            {
                _accepted.Clear();
                _minPack = minPack;
            }

            int n = ids.Count;
            var allowed = new bool[n];
            for (int i = 0; i < n; i++) allowed[i] = !normal[i] || _accepted.Contains(ids[i]);
            if (minPack <= 0) return allowed;

            var near = new List<int>();
            for (int i = 0; i < n; i++)
            {
                near.Clear();
                for (int k = 0; k < n; k++)
                    if (Vector2.DistanceSquared(positions[i], positions[k]) <= PackRadius * PackRadius) near.Add(k);
                if (near.Count < minPack) continue;
                foreach (int k in near)
                {
                    allowed[k] = true;
                    if (normal[k]) _accepted.Add(ids[k]);
                }
            }
            return allowed;
        }

        public void Clear() => _accepted.Clear();
    }
}

using System;
using System.Collections.Generic;
using System.Numerics;

namespace CombatAgent.Utils
{
    // Finds the way around walls. One search from the player outward gives the walking distance to
    // everything near by, so many monsters can be compared at once. Works on the game's walkable map
    // (0 = blocked, higher = more room), in cells of 2 x 2 grid units. No game access in here.
    public class PathFinder
    {
        private const int Cell = 2;
        private const int Half = 120;                    // cells to each side of the player: 240 grid units
        private const int Size = Half * 2 + 1;
        private const int Straight = 10, Diagonal = 14;  // cost per cell
        private const int WallExtra = 8;                 // added next to walls, so paths keep a little distance
        private const int Buckets = 32;                  // more than the highest cost of one step
        private const int Unreached = int.MaxValue;

        private static readonly (int x, int y, int cost)[] Steps =
        {
            (1, 0, Straight), (-1, 0, Straight), (0, 1, Straight), (0, -1, Straight),
            (1, 1, Diagonal), (1, -1, Diagonal), (-1, 1, Diagonal), (-1, -1, Diagonal),
        };

        private readonly int[] _cost = new int[Size * Size];
        private readonly int[] _from = new int[Size * Size];
        private readonly sbyte[] _room = new sbyte[Size * Size];    // -1 not looked up yet, 0 blocked, 1 tight, 2 free
        private readonly List<int>[] _buckets = new List<int>[Buckets];
        private int[][] _map;
        private int _baseX, _baseY;

        public PathFinder()
        {
            for (int i = 0; i < Buckets; i++) _buckets[i] = new List<int>();
        }

        // Searches from the player until maxLength grid units of walking.
        public void Search(int[][] map, Vector2 player, float maxLength)
        {
            _map = map;
            _baseX = (int)player.X / Cell - Half;
            _baseY = (int)player.Y / Cell - Half;
            Array.Fill(_cost, Unreached);
            Array.Fill(_room, (sbyte)-1);
            foreach (var b in _buckets) b.Clear();

            int start = Half * Size + Half;
            _cost[start] = 0;
            _from[start] = -1;
            _buckets[0].Add(start);
            int limit = (int)(maxLength / Cell * Straight);

            for (int cost = 0, empty = 0; cost <= limit && empty < Buckets; cost++)
            {
                var bucket = _buckets[cost % Buckets];
                if (bucket.Count == 0) { empty++; continue; }
                empty = 0;
                for (int i = 0; i < bucket.Count; i++)
                {
                    int at = bucket[i];
                    if (_cost[at] != cost) continue;    // found a shorter way meanwhile
                    int x = at % Size, y = at / Size;
                    foreach (var (sx, sy, sc) in Steps)
                    {
                        int nx = x + sx, ny = y + sy;
                        int room = Room(nx, ny);
                        if (room == 0) continue;
                        // Never diagonally past a corner.
                        if (sc == Diagonal && (Room(nx, y) == 0 || Room(x, ny) == 0)) continue;
                        int next = ny * Size + nx;
                        int total = cost + sc + (room == 1 ? WallExtra : 0);
                        if (total >= _cost[next]) continue;
                        _cost[next] = total;
                        _from[next] = at;
                        _buckets[total % Buckets].Add(next);
                    }
                }
                bucket.Clear();
            }
        }

        // About how far it is to walk there, in grid units. False when it cannot be reached.
        public bool TryLength(Vector2 goal, out float length)
        {
            int cell = Nearest(goal);
            length = cell < 0 ? 0f : _cost[cell] * (float)Cell / Straight;
            return cell >= 0;
        }

        // The point to walk toward now: the farthest one on the way that can be reached in a straight line.
        public bool TryNext(Vector2 player, Vector2 goal, float maxAhead, out Vector2 next)
        {
            next = default;
            int cell = Nearest(goal);
            if (cell < 0) return false;
            var way = new List<Vector2>();
            for (int at = cell; at >= 0; at = _from[at]) way.Add(Centre(at));
            way.Reverse();

            int best = -1;
            for (int i = 1; i < way.Count; i++)
            {
                if (Vector2.Distance(player, way[i]) > maxAhead) break;
                if (StraightFree(_map, player, way[i])) best = i;
            }
            if (best < 0) best = Math.Min(way.Count - 1, 3);    // squeezed into a corner: just follow the cells
            if (best < 0) return false;
            next = way[best];
            return true;
        }

        // A straight walk, with one grid unit of room to both sides.
        public static bool StraightFree(int[][] map, Vector2 from, Vector2 to)
        {
            var d = to - from;
            float len = d.Length();
            if (len < 1f) return true;
            d /= len;
            var side = new Vector2(-d.Y, d.X);
            for (float t = 1f; t <= len; t += 1f)
            {
                var q = from + d * t;
                if (!Free(map, q)) return false;
                if (t > 3f && (!Free(map, q + side) || !Free(map, q - side))) return false;
            }
            return true;
        }

        private static bool Free(int[][] map, Vector2 p) => Value(map, (int)p.X, (int)p.Y) > 0;

        private static int Value(int[][] map, int x, int y)
        {
            if (map == null || y < 0 || y >= map.Length) return 0;
            var row = map[y];
            return row == null || x < 0 || x >= row.Length ? 0 : row[x];
        }

        private Vector2 Centre(int at) =>
            new((at % Size + _baseX) * Cell + Cell / 2f, (at / Size + _baseY) * Cell + Cell / 2f);

        private int Room(int cx, int cy)
        {
            if (cx < 0 || cy < 0 || cx >= Size || cy >= Size) return 0;
            int at = cy * Size + cx;
            if (_room[at] >= 0) return _room[at];
            int gx = (cx + _baseX) * Cell, gy = (cy + _baseY) * Cell;
            int free = 0, low = int.MaxValue;
            for (int y = 0; y < Cell; y++)
                for (int x = 0; x < Cell; x++)
                {
                    int v = Value(_map, gx + x, gy + y);
                    if (v > 0) free++;
                    low = Math.Min(low, v);
                }
            return _room[at] = (sbyte)(free < 3 ? 0 : low <= 2 ? 1 : 2);
        }

        // The reached cell closest to a point (a monster can stand a little inside blocked ground).
        private int Nearest(Vector2 p)
        {
            int cx = (int)p.X / Cell - _baseX, cy = (int)p.Y / Cell - _baseY;
            for (int r = 0; r <= 3; r++)
            {
                int best = -1;
                for (int y = cy - r; y <= cy + r; y++)
                    for (int x = cx - r; x <= cx + r; x++)
                    {
                        if (Math.Max(Math.Abs(x - cx), Math.Abs(y - cy)) != r || x < 0 || y < 0 || x >= Size || y >= Size) continue;
                        int at = y * Size + x;
                        if (_cost[at] != Unreached && (best < 0 || _cost[at] < _cost[best])) best = at;
                    }
                if (best >= 0) return best;
            }
            return -1;
        }
    }
}

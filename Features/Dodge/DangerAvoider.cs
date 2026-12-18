using System;
using System.Collections.Generic;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using CombatAgent.Core.Combat.Skills;
using Keys = System.Windows.Forms.Keys;

namespace CombatAgent.Features.Dodge
{
    // Uses the danger zones EffectZones has learned (shared through the PluginBridge) while the
    // agent hotkey is held:
    //
    //   1. Walk out of dangerous ground the character stands in (pools, burning ground, landing
    //      spots), the shortest way, and steer the approach walk around such ground.
    //   2. Dodge roll out of an attack that is about to land on the character, when there is
    //      still time for it (Min/Max Lead), in the direction that leaves the area soonest and
    //      lands neither in another danger zone nor, as far as the walkable map tells, in a wall.
    //   3. Record every dodge and, a second later, whether the character still took damage.
    //
    // Without EffectZones (or with nothing dangerous nearby) it does nothing.
    public class DangerAvoider
    {
        private const string ZONES_METHOD = "EffectZones.GetDangerZones";
        private const string NOTIFY_METHOD = "EffectZones.NotifyDodge";
        private const long BRIDGE_RETRY_MS = 2000;
        private const int DIRECTIONS = 16;
        private const long ROLL_CURSOR_MAX_MS = 150;    // longest wait for the cursor before rolling anyway
        private const long RESULT_AFTER_MS = 1000;      // when a dodge's outcome is checked
        private const float RESULT_HIT_PCT = 3f;        // a drop this big after a dodge counts as "still hit"
        private const float WALK_LOOKAHEAD = 20f;       // grid units checked ahead of the approach walk
        private const float MAX_WALK_OUT = 40f;         // ground wider than this is not walked out of
        private const float GRID_TO_WORLD = 250f / 23f;
        private const long NO_WAY_LOG_MS = 1000;

        private readonly GameController _gc;
        private Func<List<float[]>> _getZones;
        private Action<float, float> _notifyDodge;
        private long _lastBridgeTryMs = -BRIDGE_RETRY_MS;
        private bool _loggedConnected;

        private long _lastRollMs = -100000;
        private Vector2? _pendingRoll;
        private long _pendingSinceMs;
        private string _pendingWhy;
        private Vector2 _pendingFrom;
        private bool _walkingOut;
        private long _lastNoWayLogMs;

        private bool _awaitResult;
        private long _resultAtMs;
        private double _poolAtRoll;
        private Vector2 _rollFrom, _rollTo;
        private string _rollWhy;

        private int[][] _pathing;
        private uint _pathingArea;

        public DangerAvoider(GameController gc)
        {
            _gc = gc;
        }

        private static global::CombatAgent.Settings.DodgeSettings S => CombatAgent.Instance?.Settings?.Dodge;

        // ---------------------------------------------------------------- bridge

        private List<float[]> Zones()
        {
            if (_getZones == null)
            {
                long now = Environment.TickCount64;
                if (now - _lastBridgeTryMs < BRIDGE_RETRY_MS) return null;
                _lastBridgeTryMs = now;
                try
                {
                    _getZones = _gc.PluginBridge.GetMethod<Func<List<float[]>>>(ZONES_METHOD);
                    _notifyDodge = _gc.PluginBridge.GetMethod<Action<float, float>>(NOTIFY_METHOD);
                }
                catch
                {
                    _getZones = null;
                }
                if (_getZones != null && !_loggedConnected)
                {
                    _loggedConnected = true;
                    DebugWindow.LogMsg("[CombatAgent] dodge: connected to EffectZones danger zones");
                }
                if (_getZones == null) return null;
            }
            try { return _getZones(); }
            catch
            {
                _getZones = null;
                return null;
            }
        }

        // ---------------------------------------------------------------- tick

        // Called every active tick before the rules. True = it moved or rolled this tick, and the
        // routine should leave the keys and cursor alone.
        public bool Tick(Action<Vector2> moveCursor, Func<Vector2, float, bool> isCursorAt, SkillHandler skills,
                         global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            var s = S;
            if (s == null || !s.Enable.Value) return false;
            var player = _gc?.Player;
            if (player == null) return false;
            long now = Environment.TickCount64;
            CheckResult(player, now, recorder);

            var p = player.GridPos;

            // A roll already decided: bring the cursor to the landing point, then tap the key.
            if (_pendingRoll.HasValue)
            {
                var screen = ToScreen(_gc, _pendingRoll.Value, player);
                if (screen == Vector2.Zero)
                {
                    _pendingRoll = null;
                    return false;
                }
                moveCursor(screen);
                if (isCursorAt(screen, 40f) || now - _pendingSinceMs >= ROLL_CURSOR_MAX_MS)
                    DoRoll(player, skills, recorder, now);
                return true;
            }

            var zones = Zones();
            if (zones == null || zones.Count == 0)
            {
                EndWalkOut(recorder, "clear");
                return false;
            }
            float margin = s.SafetyMargin.Value;

            // 2. An attack about to land on us, with time left to get out: roll.
            if (s.DodgeRoll.Value && now - _lastRollMs >= s.RollCooldownMs.Value)
            {
                float[] threat = null;
                foreach (var z in zones)
                {
                    if (z == null || z.Length < 12 || z[0] == 2f) continue;
                    float msUntil = z[7];
                    if (msUntil < s.MinLeadMs.Value || msUntil > s.MaxLeadMs.Value) continue;
                    if (s.OnlyBigHitsAndBosses.Value && z[9] < 0.5f && z[10] < 0.5f) continue;
                    if (!Inside(z, p, margin)) continue;
                    if (threat == null || msUntil < threat[7]) threat = z;
                }

                if (threat != null)
                {
                    if (TryFindRoll(p, zones, threat, s, out var landing))
                    {
                        skills.ReleaseAllSkills();
                        _pendingRoll = landing;
                        _pendingSinceMs = now;
                        _pendingFrom = p;
                        _pendingWhy = Describe(threat);
                        EndWalkOut(recorder, "roll");
                        var screen = ToScreen(_gc, landing, player);
                        if (screen != Vector2.Zero) moveCursor(screen);
                        return true;
                    }
                    if (now - _lastNoWayLogMs > NO_WAY_LOG_MS)
                    {
                        _lastNoWayLogMs = now;
                        recorder?.Event("dodge_no_way", new { zone = Describe(threat), at = P(p) });
                    }
                }
            }

            // 1. Standing in dangerous ground: walk out the shortest way.
            if (s.WalkOutOfGround.Value)
            {
                bool inGround = false;
                foreach (var z in zones)
                    if (z != null && z.Length >= 12 && z[0] == 2f && Inside(z, p, margin)) { inGround = true; break; }

                if (inGround && TryWalkOut(p, zones, s, out var target))
                {
                    var screen = ToScreen(_gc, target, player);
                    if (screen != Vector2.Zero)
                    {
                        moveCursor(screen);
                        skills.UseSkill("Move", true);
                        if (!_walkingOut)
                        {
                            _walkingOut = true;
                            recorder?.Event("walk_out_start", new { from = P(p), to = P(target) });
                        }
                        return true;
                    }
                }
            }

            EndWalkOut(recorder, "out");
            return false;
        }

        // Approach walk: if the way ahead runs into dangerous ground, turn up to 120 degrees to
        // either side to pass it. Returns the point to walk toward (the target itself if clear).
        public Vector2 SteerAround(Vector2 p, Vector2 target)
        {
            var s = S;
            if (s == null || !s.Enable.Value || !s.SteerAroundGround.Value) return target;
            var zones = Zones();
            if (zones == null || zones.Count == 0) return target;

            var ground = new List<float[]>();
            foreach (var z in zones)
                if (z != null && z.Length >= 12 && z[0] == 2f && !Inside(z, p, 0f)) ground.Add(z);
            if (ground.Count == 0) return target;

            var dir = Dir(p, target);
            if (dir == Vector2.Zero) return target;
            float look = Math.Min(WALK_LOOKAHEAD, Vector2.Distance(p, target));
            float margin = s.SafetyMargin.Value;

            bool Blocked(Vector2 d)
            {
                for (float t = 2f; t <= look; t += 2f)
                {
                    var q = p + d * t;
                    foreach (var z in ground)
                        if (Inside(z, q, margin)) return true;
                }
                return s.CheckWalls.Value && !Walkable(p, p + d * look);
            }

            if (!Blocked(dir)) return target;
            for (int k = 1; k <= 6; k++)
            {
                foreach (int sign in new[] { 1, -1 })
                {
                    var rd = Rotate(dir, sign * k * 20f * MathF.PI / 180f);
                    if (!Blocked(rd)) return p + rd * look;
                }
            }
            return target;
        }

        // ---------------------------------------------------------------- rolling

        private bool TryFindRoll(Vector2 p, List<float[]> zones, float[] threat, global::CombatAgent.Settings.DodgeSettings s,
                                 out Vector2 landing)
        {
            landing = default;
            float dist = s.RollDistance.Value;
            float margin = s.SafetyMargin.Value;
            float bestExit = float.MaxValue;
            float bestClear = float.MinValue;
            bool found = false;

            for (int i = 0; i < DIRECTIONS; i++)
            {
                float a = 2f * MathF.PI * i / DIRECTIONS;
                var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
                var land = p + dir * dist;

                if (Inside(threat, land, margin)) continue;
                if (s.CheckWalls.Value && !Walkable(p, land)) continue;

                bool bad = false;
                foreach (var z in zones)
                {
                    if (z == null || z.Length < 12 || ReferenceEquals(z, threat)) continue;
                    // Ground, and attacks that land within the next 2 s, must not be rolled into.
                    if ((z[0] == 2f || z[7] < 2000f) && Inside(z, land, margin)) { bad = true; break; }
                }
                if (bad) continue;

                // Shortest way out: how far along this direction until outside the threat.
                float exit = dist + 1f;
                for (float t = 0f; t <= dist; t += 1f)
                {
                    if (!Inside(threat, p + dir * t, margin)) { exit = t; break; }
                }
                float clear = Clearance(zones, land);
                if (exit < bestExit - 0.5f || (MathF.Abs(exit - bestExit) <= 0.5f && clear > bestClear))
                {
                    bestExit = exit;
                    bestClear = clear;
                    landing = land;
                    found = true;
                }
            }
            return found;
        }

        private void DoRoll(Entity player, SkillHandler skills, global::CombatAgent.Features.Recording.CombatRecorder recorder, long now)
        {
            var to = _pendingRoll ?? player.GridPos;
            _pendingRoll = null;
            Keys key = CombatAgent.Instance?.Settings?.Combat?.SprintKey?.Value ?? Keys.None;
            if (key == Keys.None) return;

            skills.ReleaseAllSkills();
            skills.TapKey(key);
            _lastRollMs = now;
            try { _notifyDodge?.Invoke(_pendingFrom.X, _pendingFrom.Y); } catch { _notifyDodge = null; }

            _awaitResult = true;
            _resultAtMs = now + RESULT_AFTER_MS;
            _poolAtRoll = Pool(player, out _);
            _rollFrom = _pendingFrom;
            _rollTo = to;
            _rollWhy = _pendingWhy;
            recorder?.Event("dodge", new { zone = _pendingWhy, from = P(_pendingFrom), to = P(to) });
        }

        private void CheckResult(Entity player, long now, global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (!_awaitResult || now < _resultAtMs) return;
            _awaitResult = false;
            double pool = Pool(player, out double max);
            float dropPct = max > 0 ? (float)((_poolAtRoll - pool) / max * 100.0) : 0f;
            recorder?.Event("dodge_result", new
            {
                zone = _rollWhy,
                dropPct = MathF.Round(dropPct, 1),
                hit = dropPct >= RESULT_HIT_PCT,
                moved = MathF.Round(Vector2.Distance(_rollFrom, player.GridPos), 1),
                planned = MathF.Round(Vector2.Distance(_rollFrom, _rollTo), 1),
            });
        }

        // ---------------------------------------------------------------- walking out

        private bool TryWalkOut(Vector2 p, List<float[]> zones, global::CombatAgent.Settings.DodgeSettings s, out Vector2 target)
        {
            target = default;
            float margin = s.SafetyMargin.Value;
            float best = float.MaxValue;

            for (int i = 0; i < DIRECTIONS; i++)
            {
                float a = 2f * MathF.PI * i / DIRECTIONS;
                var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
                for (float t = 2f; t <= MAX_WALK_OUT; t += 2f)
                {
                    var q = p + dir * t;
                    bool inside = false;
                    foreach (var z in zones)
                        if (z != null && z.Length >= 12 && z[0] == 2f && Inside(z, q, margin)) { inside = true; break; }
                    if (inside) continue;
                    if (t < best && (!s.CheckWalls.Value || Walkable(p, q)))
                    {
                        best = t;
                        target = p + dir * (t + margin);
                    }
                    break;
                }
            }
            return best < float.MaxValue;
        }

        private void EndWalkOut(global::CombatAgent.Features.Recording.CombatRecorder recorder, string why)
        {
            if (!_walkingOut) return;
            _walkingOut = false;
            recorder?.Event("walk_out_end", new { reason = why });
        }

        // ---------------------------------------------------------------- geometry

        // Zone layout: see EffectZones AttackLearner (ZONE_*).
        private static bool Inside(float[] z, Vector2 q, float margin)
        {
            var c = new Vector2(z[1], z[2]);
            if (z[0] == 1f)
            {
                var d = new Vector2(z[4], z[5]);
                var v = q - c;
                float along = Vector2.Dot(v, d);
                if (along < -margin || along > z[6] + margin) return false;
                float lateral = MathF.Abs(v.X * d.Y - v.Y * d.X);
                return lateral <= z[3] + margin;
            }
            return Vector2.Distance(q, c) <= z[3] + margin;
        }

        // How far q is from the nearest zone edge (bigger is safer).
        private static float Clearance(List<float[]> zones, Vector2 q)
        {
            float best = 1000f;
            foreach (var z in zones)
            {
                if (z == null || z.Length < 12) continue;
                float d = z[0] == 1f
                    ? MathF.Abs((q - new Vector2(z[1], z[2])).X * z[5] - (q - new Vector2(z[1], z[2])).Y * z[4]) - z[3]
                    : Vector2.Distance(q, new Vector2(z[1], z[2])) - z[3];
                if (d < best) best = d;
            }
            return best;
        }

        private static Vector2 Dir(Vector2 a, Vector2 b)
        {
            var v = b - a;
            float len = v.Length();
            return len < 0.5f ? Vector2.Zero : v / len;
        }

        private static Vector2 Rotate(Vector2 v, float rad)
        {
            float c = MathF.Cos(rad), s = MathF.Sin(rad);
            return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
        }

        // The walkable map (RawPathfindingData, [y][x]): 0 = cannot walk. Sampled every 2 grid
        // units along the way. Unreadable map = everything counts as walkable.
        private bool Walkable(Vector2 from, Vector2 to)
        {
            var map = PathingMap();
            if (map == null) return true;
            float len = Vector2.Distance(from, to);
            var d = Dir(from, to);
            for (float t = 2f; t <= len; t += 2f)
            {
                var q = from + d * t;
                int x = (int)q.X, y = (int)q.Y;
                if (y < 0 || y >= map.Length) return false;
                var row = map[y];
                if (row == null || x < 0 || x >= row.Length) return false;
                if (row[x] == 0) return false;
            }
            return true;
        }

        private int[][] PathingMap()
        {
            try
            {
                var data = _gc.IngameState.Data;
                uint area = data.CurrentAreaHash;
                if (_pathing == null || area != _pathingArea)
                {
                    _pathing = data.RawPathfindingData;
                    _pathingArea = area;
                }
                return _pathing;
            }
            catch
            {
                return null;
            }
        }

        public static Vector2 ToScreen(GameController gc, Vector2 grid, Entity player)
        {
            try
            {
                var world = new Vector3(grid.X * GRID_TO_WORLD, grid.Y * GRID_TO_WORLD, player.Pos.Z);
                return gc.IngameState.Camera.WorldToScreen(world);
            }
            catch
            {
                return Vector2.Zero;
            }
        }

        private static double Pool(Entity player, out double max)
        {
            max = 0;
            try
            {
                if (!player.TryGetComponent<Life>(out var life)) return 0;
                max = life.Health.Unreserved + life.EnergyShield.Unreserved;
                return life.Health.Current + life.EnergyShield.Current;
            }
            catch
            {
                return 0;
            }
        }

        private static string Describe(float[] z) =>
            $"{(z[0] == 1f ? "lane" : z[0] == 2f ? "ground" : "circle")} r{z[3]:0} in {z[7]:0}ms rate {z[8]:0.00}{(z[9] > 0.5f ? " big" : "")}{(z[10] > 0.5f ? " boss" : "")}";

        private static float[] P(Vector2 v) => new[] { MathF.Round(v.X, 1), MathF.Round(v.Y, 1) };
    }
}

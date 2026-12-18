using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Skills;
using Keys = System.Windows.Forms.Keys;

namespace CombatAgent.Features.Dodge
{
    // Uses the danger zones EffectZones has learned (shared through the PluginBridge) while the
    // agent hotkey is held:
    //
    //   1. Compare standing still, walking and rolling in 16 directions by where the character would be
    //      when things land, with the speed and roll measured for this character, and do the best one.
    //   2. Steer the approach walk around dangerous ground and wait for boss attacks to land.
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
        private const float THROUGH_MAX_MS = 275f;      // strikes / projectiles: a roll starts about 50 ms after the key and avoids them for its first half
        private const long ROLL_START_MS = 200;         // no roll after this long: the game ignored the key
        private const float HOLD_MS = 1200f;            // the approach waits for attacks landing within this time
        private const long HOLD_SKILL_MAX_MS = 1500;
        private const float SPRINT_LOOK_MS = 900f;
        private const int QUICK_TRIES = 3;
        private const float SNAP_MIN_DIST = 12f;         // grid units a skill must show the character away to be judged
        private const float ACT_FROM = 0.3f;            // expected cost of standing still that is worth a reaction
        private const float WORTH_MOVING = 0.12f;        // moving has to save at least this much
        private const float ROLL_COST = 0.12f;
        private const float WALK_COST = 0.04f;
        private const float BUSY_WALK_COST = 0.25f;
        private const float KEEP_DIR = 0.05f;
        private const float GROUND_COST = 0.1f;         // per 100 ms in dangerous ground
        private const float EDGE_COST = 0.35f;
        private const float GROUND_LOOK_MS = 900f;
        private const float DEADLY_PART = 0.5f;         // a hit this big compared with the life left is always worth it
        private const float CROWD_NEAR = 15f;           // grid units: monsters this close count toward a crowd
        private const float CROWD_RANGED = 70f;         // up to here they count while they attack
        private const float GRID_TO_WORLD = 250f / 23f;
        private const long NO_WAY_LOG_MS = 1000;

        private readonly GameController _gc;
        private Func<List<float[]>> _getZones;
        private Action<float, float> _notifyDodge;
        private long _lastBridgeTryMs = -BRIDGE_RETRY_MS;
        private bool _loggedConnected;

        private long _lastRollMs = -100000;
        private long _beforeRollMs = -100000;
        private bool _startPending;
        private int _notStarted;
        private long _rollBackoffUntil;
        private readonly Dictionary<string, int> _stuck = new();    // skill -> rolls ignored during it
        private string _lastPress;
        private long _lastPressMs, _holdSinceMs;
        private bool _rollFromBusy;
        private Vector2 _walkCheckPos;
        private long _walkCheckMs, _noWalkUntil;
        private readonly MoveStats _move = new();
        private bool _wasRolling, _rollIsDodge;
        private Vector2 _rollStartPos, _tickPos, _lastPos, _walkDir;
        private long _rollStartMs, _lastPosMs;
        private Vector2? _pendingRoll;
        private long _pendingSinceMs;
        private string _pendingWhy;
        private Vector2 _pendingFrom;
        private bool _walkingOut;
        private long _lastNoWayLogMs;

        // Where the character is while a skill moves it, see Where().
        private readonly Dictionary<string, int> _snapsBack = new();   // skill -> above 0: returns to where it started
        private string _skill;
        private Vector2 _skillFrom;
        private float _skillFar;
        private long _skillSeenMs;

        private bool _awaitResult;
        private long _resultAtMs;
        private double _poolAtRoll;
        private Vector2 _rollFrom, _rollTo;
        private string _rollWhy;

        private int[][] _pathing;
        private uint _pathingArea;

        // The one in use, for rules.
        public static DangerAvoider Current { get; private set; }

        public DangerAvoider(GameController gc)
        {
            _gc = gc;
            Current = this;
        }

        // Measured walking speed of this character, grid units per second.
        public float WalkSpeed => _move.Walk;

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

        // ---------------------------------------------------------------- which zones count

        private static bool IsBoss(float[] z) => z[10] >= 0.5f;

        // Dodge Boss / Dodge Rest: every zone belongs to exactly one of them.
        private static bool Wanted(float[] z, global::CombatAgent.Settings.DodgeSettings s) =>
            z != null && z.Length >= 12 && (IsBoss(z) ? s.DodgeBoss.Value : s.DodgeRest.Value);

        // Strikes and projectiles: the first part of a roll avoids them, wherever it goes.
        private static bool RollThrough(float[] z) => z.Length > 13 && z[13] >= 0.5f;

        // Landed, but still hurting (beam, breath, flurry): handled like dangerous ground.
        private static bool Lasting(float[] z) => z.Length > 15 && z[15] >= 0.5f;

        // Dodge Rest only bothers with hits worth it, and with big ones in a crowd.
        private bool WorthIt(float[] z, Vector2 p, global::CombatAgent.Settings.DodgeTuningSettings t, ref bool? crowd)
        {
            if (IsBoss(z)) return true;
            if (z.Length > 12 && z[12] < t.RestMinHitPercent.Value) return false;
            return z[9] >= 0.5f || !(crowd ??= InCrowd(p, t.RestCrowdSize.Value));
        }

        // For rules, see RuleState.DangerSoon: something worth dodging lands on one of the points within ms.
        public bool LandsSoon(int ms, params Vector2[] points)
        {
            var s = S;
            var player = _gc?.Player;
            if (s == null || player == null || points == null) return false;
            var zones = Zones();
            if (zones == null) return false;
            bool? crowd = null;
            Vector2 shown = player.GridPos, me = Where(player);
            foreach (var z in zones)
            {
                if (!Wanted(z, s) || z[0] == 2f || z[7] < 0f || z[7] > ms) continue;
                foreach (var q in points)
                    if (Inside(z, q == shown ? me : q, 0f) && WorthIt(z, me, s.Tuning, ref crowd)) return true;
            }
            return false;
        }

        // Monsters standing next to us, plus those further away that are attacking right now.
        private bool InCrowd(Vector2 p, int monsters)
        {
            if (monsters <= 0) return false;
            try
            {
                int count = 0;
                foreach (var m in _gc.EntityListWrapper.ValidEntitiesByType[EntityType.Monster])
                {
                    if (m == null || !m.IsAlive || !m.IsHostile) continue;
                    float dist = Vector2.Distance(m.GridPos, p);
                    if (dist > CROWD_NEAR && (dist > CROWD_RANGED || !m.TryGetComponent<Actor>(out var actor) ||
                                              !actor.Action.HasFlag(ActionFlags.UsingAbility))) continue;
                    if (++count >= monsters) return true;
                }
            }
            catch { }
            return false;
        }

        // ---------------------------------------------------------------- tick

        // Called every active tick before the rules. True = it moved or rolled this tick, and the
        // routine should leave the keys and cursor alone.
        public bool Tick(Action<Vector2> moveCursor, Func<Vector2, float, bool> isCursorAt, SkillHandler skills,
                         global::CombatAgent.Features.Recording.CombatRecorder recorder, Func<bool> isRolling = null)
        {
            var s = S;
            if (s == null || (!s.DodgeBoss.Value && !s.DodgeRest.Value)) return false;
            var t = s.Tuning;
            var player = _gc?.Player;
            if (player == null) return false;
            long now = Environment.TickCount64;
            TrackSkill(player, now);
            CheckResult(player, now, recorder);
            CheckStarted(now, isRolling, recorder);

            var p = Where(player);
            Measure(player, skills, now, isRolling != null && isRolling());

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
            float margin = t.SafetyMargin.Value;

            // 1. Which dangers count right now.
            var timed = new List<(float[] z, float weight)>();
            var ground = new List<float[]>();
            bool? crowd = null;
            double life = Pool(player, out double maxLife);
            float lifePct = maxLife > 0 ? (float)(life / maxLife * 100.0) : 100f;
            foreach (var z in zones)
            {
                if (!Wanted(z, s)) continue;
                if (z[0] == 2f || Lasting(z))
                {
                    if (IsBoss(z) || t.RestWalkOutOfGround.Value) ground.Add(z);
                    continue;
                }
                if (z[7] < -Spread(z) || z[7] > t.MaxLeadMs.Value) continue;
                // Strikes and projectiles would just aim again: answer them at the last moment.
                if (RollThrough(z) && z[7] > THROUGH_MAX_MS) continue;
                if (!IsBoss(z) && now - _lastRollMs < t.RestRollPauseMs.Value) continue;
                if (!WorthIt(z, p, t, ref crowd) && !(z.Length > 12 && z[12] >= lifePct * DEADLY_PART)) continue;
                timed.Add((z, 1f));
            }

            // 2. Compare standing still, walking and rolling in every direction by where the character
            //    is when things land, and take the cheapest. Uses the measured speed and roll.
            float stay = Cost(p, Vector2.Zero, MoveKind.Stay, timed, ground, margin);
            if (stay >= ACT_FROM)
            {
                bool busy = IsBusy(player);
                bool canRoll = now - _lastRollMs >= t.RollCooldownMs.Value && now >= _rollBackoffUntil;
                var kind = MoveKind.Stay;
                Vector2 bestDir = default;
                float best = stay - WORTH_MOVING;
                for (int i = 0; i < DIRECTIONS; i++)
                {
                    float a = 2f * MathF.PI * i / DIRECTIONS;
                    var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
                    foreach (var k in new[] { MoveKind.Walk, MoveKind.Roll })
                    {
                        if (k == MoveKind.Roll && !canRoll) continue;
                        float reach = k == MoveKind.Roll ? _move.RollDist : _move.Walk * 0.6f;
                        if (t.CheckWalls.Value && !Walkable(p, p + dir * reach)) continue;
                        // Walking costs less than a roll, but cannot cut a running cast short.
                        float c = Cost(p, dir, k, timed, ground, margin) + (k == MoveKind.Roll ? ROLL_COST : busy || now < _noWalkUntil ? BUSY_WALK_COST : WALK_COST);
                        // Keep the direction of the last tick unless another one is clearly better.
                        if (k == MoveKind.Walk && _walkingOut && Vector2.Dot(dir, _walkDir) > 0.9f) c -= KEEP_DIR;
                        c -= 0.0005f * Clearance(zones, p + dir * reach);
                        if (c < best) { best = c; kind = k; bestDir = dir; }
                    }
                }

                var why = timed.Count > 0 ? timed.OrderBy(x => x.z[7]).First().z : ground[0];
                if (kind == MoveKind.Roll)
                {
                    var landing = p + bestDir * _move.RollDist;
                    skills.ReleaseAllSkills();
                    _pendingRoll = landing;
                    _pendingSinceMs = now;
                    _pendingFrom = p;
                    _pendingWhy = Describe(why);
                    EndWalkOut(recorder, "roll");
                    var rollScreen = ToScreen(_gc, landing, player);
                    if (rollScreen != Vector2.Zero) moveCursor(rollScreen);
                    return true;
                }
                if (kind == MoveKind.Walk)
                {
                    var target = p + bestDir * 15f;
                    var screen = ToScreen(_gc, target, player);
                    if (screen != Vector2.Zero)
                    {
                        moveCursor(screen);
                        skills.UseSkill("Move", true);
                        _walkDir = bestDir;
                        // Told to walk but not moving (held fast by a skill, stun or monsters): a roll is better.
                        if (!_walkingOut || Vector2.Distance(p, _walkCheckPos) > 3f) { _walkCheckPos = p; _walkCheckMs = now; }
                        else if (now - _walkCheckMs > 150) _noWalkUntil = now + 600;
                        if (!_walkingOut)
                        {
                            _walkingOut = true;
                            if (timed.Count > 0) try { _notifyDodge?.Invoke(p.X, p.Y); } catch { _notifyDodge = null; }
                            recorder?.Event("walk_out_start", new { zone = Describe(why), from = P(p), to = P(target) });
                        }
                        return true;
                    }
                }
                else if (now - _lastNoWayLogMs > NO_WAY_LOG_MS)
                {
                    _lastNoWayLogMs = now;
                    recorder?.Event("dodge_no_way", new { zone = Describe(why), at = P(p) });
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
            if (s == null || (!s.DodgeBoss.Value && !s.DodgeRest.Value)) return target;
            var zones = Zones();
            if (zones == null || zones.Count == 0) return target;

            var ground = new List<float[]>();
            foreach (var z in zones)
                if (Wanted(z, s) && IsBoss(z) && z[0] != 2f && !Lasting(z) && !RollThrough(z) && z[7] >= -Spread(z) &&
                    z[7] < HOLD_MS && !Inside(z, p, 0f) && Inside(z, p + Dir(p, target) * _move.Walk * 0.5f, s.Tuning.SafetyMargin.Value))
                    return p;    // wait outside until it has landed
            foreach (var z in zones)
                if (Wanted(z, s) && (z[0] == 2f || Lasting(z)) && (IsBoss(z) || s.Tuning.RestSteerAroundGround.Value) && !Inside(z, p, 0f))
                    ground.Add(z);
            if (ground.Count == 0) return target;

            var dir = Dir(p, target);
            if (dir == Vector2.Zero) return target;
            float look = Math.Min(WALK_LOOKAHEAD, Vector2.Distance(p, target));
            float margin = s.Tuning.SafetyMargin.Value;

            bool Blocked(Vector2 d)
            {
                for (float t = 2f; t <= look; t += 2f)
                {
                    var q = p + d * t;
                    foreach (var z in ground)
                        if (Inside(Moved(z, t / _move.Walk * 1000f), q, margin)) return true;
                }
                return s.Tuning.CheckWalls.Value && !Walkable(p, p + d * look);
            }

            if (!Blocked(dir)) return target;
            // Something growing or coming this way: let it pass.
            foreach (var z in ground)
                if (Inside(Moved(z, 400f), p + dir * 5f, margin) && !ReferenceEquals(Moved(z, 400f), z)) return p;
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

        private enum MoveKind { Stay, Walk, Roll }

        // Where the character is ms after deciding.
        private Vector2 At(Vector2 p, Vector2 dir, MoveKind k, float ms)
        {
            ms -= _move.StartMs;
            if (k == MoveKind.Stay || ms <= 0) return p;
            if (k == MoveKind.Walk) return p + dir * (_move.Walk * ms / 1000f);
            float half = _move.RollMs * 0.5f;
            float way = ms < half ? ms / half * 0.78f : ms < _move.RollMs ? 0.78f + (ms / half - 1f) * 0.22f : 1f;
            return p + dir * (_move.RollDist * way);
        }

        // What a choice is expected to cost: 1 = one hit for sure. Hit times are never exact, so every
        // attack counts over its whole possible time, as the part of it that would hit.
        private float Cost(Vector2 p, Vector2 dir, MoveKind k, List<(float[] z, float weight)> timed, List<float[]> ground, float margin)
        {
            float cost = 0f;
            var avoids = S.Tuning.RollAvoids.Value;
            foreach (var (z, w) in timed)
            {
                float spread = Spread(z);
                int n = 0;
                float hit = 0f;
                for (int i = -2; i <= 2; i++)
                {
                    float at = z[7] + spread * i / 2f;
                    if (at < 0f) continue;
                    n++;
                    bool avoided = k == MoveKind.Roll && at >= _move.StartMs && at <= _move.StartMs + _move.RollMs * 0.5f &&
                                   (avoids == "All hits" || (avoids != "Nothing" && RollThrough(z)));
                    if (avoided) continue;
                    var q = At(p, dir, k, at);
                    if (Inside(z, q, 0f)) hit += 0.85f + 0.15f * Math.Min(1f, Depth(z, q) / 30f);    // closer to the edge is a little better
                    else if (Inside(z, q, margin)) hit += EDGE_COST;
                }
                if (n > 0) cost += w * hit / n;
            }
            for (float at = 100f; at <= GROUND_LOOK_MS; at += 100f)
            {
                var q = At(p, dir, k, at);
                foreach (var z in ground)
                    if (Inside(Moved(z, at), q, margin)) { cost += GROUND_COST; break; }
            }
            return cost;
        }

        // Ground hazards that grow, shrink or wander (tornadoes, rings), at - ms from now. Fields 17-19: growth
        // of the radius and speed of the centre, grid units per second.
        private static float[] Moved(float[] z, float at)
        {
            if (z.Length < 20 || (z[17] == 0f && z[18] == 0f && z[19] == 0f)) return z;
            var m = (float[])z.Clone();
            float s = at / 1000f;
            m[1] += z[18] * s;
            m[2] += z[19] * s;
            m[3] = Math.Max(0f, z[3] + z[17] * s);
            if (z[14] > 0f) m[14] = Math.Max(0f, z[14] + z[17] * s);
            return m;
        }

        // How far inside the edge of a zone q is.
        private static float Depth(float[] z, Vector2 q)
        {
            var v = q - new Vector2(z[1], z[2]);
            return Math.Max(0f, z[3] - (z[0] == 1f ? MathF.Abs(v.X * z[5] - v.Y * z[4]) : v.Length()));
        }

        // How far the learned hit time of an attack usually is off (EffectZones, field 16).
        private static float Spread(float[] z) => Math.Clamp(z.Length > 16 ? z[16] : 60f, 60f, 350f);

        private static bool IsBusy(Entity player)
        {
            try { return player.TryGetComponent<Actor>(out var actor) && actor.Action.HasFlag(ActionFlags.UsingAbility); }
            catch { return false; }
        }

        // Every character moves differently (movement speed, chill, Blink, roll distance). So both are
        // measured while playing: start values are those of a character without any bonus.
        private sealed class MoveStats
        {
            public float Walk = 37f;        // grid units per second
            public float RollDist = 40f;    // grid units, whole roll
            public float RollMs = 860f;
            public float StartMs = 55f;     // key press to movement
            private readonly Queue<float> _walks = new(), _dists = new(), _times = new();

            public void AddWalk(float v) { Walk = Push(_walks, v, 7); }
            public void AddRoll(float dist, float ms)
            {
                RollDist = Push(_dists, dist, 7);
                RollMs = Math.Max(60f, Push(_times, ms, 7));
            }
            private static float Push(Queue<float> q, float v, int keep)
            {
                q.Enqueue(v);
                while (q.Count > keep) q.Dequeue();
                return q.OrderBy(x => x).ElementAt(q.Count / 2);
            }
        }

        // Some skills (Eviscerate) only show the character somewhere else and put it back when they end or are
        // cancelled; others (leaps, dashes) really move it. A roll out of the first kind starts where the skill
        // started. Which kind a skill is gets learned from where the character is once it is over.
        private Vector2 Where(Entity player) =>
            _skill != null && _snapsBack.TryGetValue(_skill, out int n) && n > 0 ? _skillFrom : player.GridPos;

        private void TrackSkill(Entity player, long now)
        {
            var pos = player.GridPos;
            string skill = CurrentSkill(player);
            if (skill != null && skill == _skill && now - _skillSeenMs < 500)
            {
                _skillFar = Math.Max(_skillFar, Vector2.Distance(pos, _skillFrom));
                _skillSeenMs = now;
                return;
            }
            if (_skill != null && now - _skillSeenMs < 200 && _skillFar >= SNAP_MIN_DIST)
            {
                bool back = Vector2.Distance(pos, _skillFrom) < _skillFar * 0.35f;
                _snapsBack.TryGetValue(_skill, out int n);
                _snapsBack[_skill] = Math.Clamp(n + (back ? 1 : -1), -3, 3);
            }
            _skill = skill;
            _skillFrom = pos;
            _skillFar = 0f;
            _skillSeenMs = now;
        }

        // The skill in use, or null. The dodge roll does not count.
        private static string CurrentSkill(Entity player)
        {
            try
            {
                if (!player.TryGetComponent<Actor>(out var actor) || !actor.Action.HasFlag(ActionFlags.UsingAbility)) return null;
                var name = actor.CurrentAction?.Skill?.InternalName;
                return string.IsNullOrEmpty(name) || name.Contains("dodge_roll", StringComparison.OrdinalIgnoreCase) ? null : name;
            }
            catch { return null; }
        }

        private void Measure(Entity player, SkillHandler skills, long now, bool rolling)
        {
            var p = Where(player);
            // Roll: from its first to its last moment. Shorter than 10: stopped by a wall or a monster.
            // Only dodge rolls: the roll a sprint starts with goes farther.
            if (rolling && !_wasRolling) { _rollStartPos = _tickPos; _rollStartMs = now; _rollIsDodge = now - _lastRollMs < ROLL_START_MS + 100; }
            if (!rolling && _wasRolling && _rollIsDodge && now - _rollStartMs < 1500)
            {
                float d = Vector2.Distance(_rollStartPos, p);
                if (d is > 10f and < 90f) _move.AddRoll(d, now - _rollStartMs);
            }
            _wasRolling = rolling;
            _tickPos = p;

            // Walking speed: nothing but walking for a moment (no skill, roll or sprint).
            if (rolling || skills.IsSprinting || IsBusy(player) || now - _lastPosMs > 400)
            {
                _lastPos = p;
                _lastPosMs = now;
            }
            else if (now - _lastPosMs >= 120)
            {
                float v = Vector2.Distance(p, _lastPos) / (now - _lastPosMs) * 1000f;
                if (v is > 12f and < 110f) _move.AddWalk(v);
                _lastPos = p;
                _lastPosMs = now;
            }
        }

        private void DoRoll(Entity player, SkillHandler skills, global::CombatAgent.Features.Recording.CombatRecorder recorder, long now)
        {
            var to = _pendingRoll ?? player.GridPos;
            _pendingRoll = null;
            Keys key = CombatAgent.Instance?.Settings?.Combat?.SprintKey?.Value ?? Keys.None;
            if (key == Keys.None) return;

            skills.ReleaseAllSkills();
            skills.TapKey(key);
            _beforeRollMs = _lastRollMs;
            _lastRollMs = now;
            _startPending = true;
            _rollFromBusy = IsBusy(player);
            try { _notifyDodge?.Invoke(_pendingFrom.X, _pendingFrom.Y); } catch { _notifyDodge = null; }

            _awaitResult = true;
            _resultAtMs = now + RESULT_AFTER_MS;
            _poolAtRoll = Pool(player, out _);
            _rollFrom = _pendingFrom;
            _rollTo = to;
            _rollWhy = _pendingWhy;
            recorder?.Event("dodge", new { zone = _pendingWhy, from = P(_pendingFrom), to = P(to) });
        }

        // In the air (leaps like Engage), stunned or frozen the game ignores the key. Then the roll does
        // not count, and the next tick tries again as long as the attack has not landed.
        private void CheckStarted(long now, Func<bool> isRolling, global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (!_startPending || isRolling == null) return;
            bool jumped = Vector2.Distance(Where(_gc.Player), _rollFrom) > 15f;    // Blink has no roll animation
            if (isRolling() || jumped)
            {
                if (jumped && !isRolling()) _move.AddRoll(Vector2.Distance(Where(_gc.Player), _rollFrom), 60f);
                _startPending = false;
                _notStarted = 0;
                if (_rollFromBusy) NoteStuck(now, -1);
                return;
            }
            if (now - _lastRollMs < ROLL_START_MS) return;
            _startPending = false;
            _awaitResult = false;
            _lastRollMs = _beforeRollMs;
            // A few quick tries (a leap or cast that cannot be cancelled). Then it is something longer: Blink on
            // cooldown, or a character that cannot roll at all. Walk instead, and only try again now and then.
            if (IsBusy(_gc.Player)) NoteStuck(now, 1);
            else if (++_notStarted >= QUICK_TRIES)
                _rollBackoffUntil = now + Math.Min(10000, 500L << Math.Min(5, _notStarted - QUICK_TRIES));
            recorder?.Event("dodge_not_started", new { zone = _rollWhy });
        }

        // Some skills (leaps, long casts) cannot be cut short by a roll. Which ones is learned: every roll that
        // was ignored during a skill counts against it, every one that worked counts for it.
        private void NoteStuck(long now, int step)
        {
            if (_lastPress == null || now - _lastPressMs > 3000) return;
            _stuck.TryGetValue(_lastPress, out int n);
            _stuck[_lastPress] = Math.Clamp(n + step, 0, 5);
        }

        // Told by the routine for every skill it presses.
        public void Pressed(string skill)
        {
            _lastPress = skill;
            _lastPressMs = Environment.TickCount64;
            _holdSinceMs = 0;
        }

        // True: do not start this skill now. It cannot be cancelled, and something worth dodging lands here or
        // at its target before it is over. Never for longer than HOLD_SKILL_MAX_MS.
        public bool ShouldWait(string skill, long castMs, Vector2 target)
        {
            long now = Environment.TickCount64;
            if (!_stuck.TryGetValue(skill, out int n) || n < 2 || _gc?.Player == null ||
                !LandsSoon((int)Math.Clamp(castMs + 300, 500, 1500), _gc.Player.GridPos, target))
            {
                _holdSinceMs = 0;
                return false;
            }
            if (_holdSinceMs == 0) _holdSinceMs = now;
            return now - _holdSinceMs < HOLD_SKILL_MAX_MS;
        }

        // Any hit, even a small one, can knock a sprinting character down: no sprint toward one.
        public bool HitAhead(Vector2 p, Vector2 target)
        {
            var s = S;
            var zones = s == null ? null : Zones();
            if (zones == null) return false;
            var dir = Dir(p, target);
            foreach (var z in zones)
            {
                if (!Wanted(z, s) || z[0] == 2f || Lasting(z) || z[7] < 0f || z[7] > SPRINT_LOOK_MS) continue;
                for (float d = 0f; d <= 60f; d += 15f)
                    if (Inside(z, p + dir * d, 0f)) return true;
            }
            return false;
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
                moved = MathF.Round(Vector2.Distance(_rollFrom, Where(player)), 1),
                planned = MathF.Round(Vector2.Distance(_rollFrom, _rollTo), 1),
            });
        }

        // ---------------------------------------------------------------- walking out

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
            float dist = Vector2.Distance(q, c);
            // A ring attack is safe in the middle (the margin makes that part smaller).
            if (z.Length > 14 && z[14] > 0f && dist < z[14] - margin) return false;
            return dist <= z[3] + margin;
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

        // The game's walkable map (0 = blocked), also used to find ways around walls.
        public int[][] PathingMap()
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
            $"{(z[0] == 1f ? "lane" : z[0] == 2f ? "ground" : "circle")} r{z[3]:0} in {z[7]:0}ms rate {z[8]:0.00}{(z[9] > 0.5f ? " big" : "")}{(z[10] > 0.5f ? " boss" : "")}{(z.Length > 12 ? $" size {z[12]:0}%" : "")}{(RollThrough(z) ? " through" : "")}{(z.Length > 14 && z[14] > 0f ? " ring" : "")}{(Lasting(z) ? " lasting" : "")}";

        private static float[] P(Vector2 v) => new[] { MathF.Round(v.X, 1), MathF.Round(v.Y, 1) };
    }
}

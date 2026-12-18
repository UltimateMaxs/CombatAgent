using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Context;
using CombatAgent.Features.Targeting.EntityInformation;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;

namespace CombatAgent.Features.Recording
{
    // Records a session to a JSONL file (one JSON object per line) so a fight can be reviewed
    // afterwards. Two streams go into the same file, ordered by "t" (ms since start):
    //
    //   actor_*  what the character really did, read from the Actor component. This includes
    //            skills pressed by hand, so it is the ground truth to compare the agent against.
    //   decision / idle   what the rule engine chose and why: the winning rule, the aim target,
    //            the surrounding context, and why every higher-priority rule did not fire.
    //
    // Start and stop are hotkeys (Settings.Recording). Nothing is written while not recording.
    public class CombatRecorder : IDisposable
    {
        private readonly GameController _gc;
        private StreamWriter _w;
        private readonly Stopwatch _sw = new();
        private string _file;

        private readonly Dictionary<string, (bool use, int stage, int uses, bool cd)> _skillState = new();
        private string _lastAction;
        private float[] _lastDest;
        private long _lastBeatMs;
        private string _lastIdle;
        private string _lastDecisionKey;
        private long _lastDecisionMs;
        private bool _lastAgentActive;
        private int _lines;

        public bool Active { get; private set; }
        public string LastFile => _file;

        public CombatRecorder(GameController gc) { _gc = gc; }

        // ---- start / stop ----

        public void Start()
        {
            if (Active) return;
            try
            {
                var root = CombatAgent.PluginDirectory;
                var dir = Path.Combine(root, "Recordings");
                Directory.CreateDirectory(dir);
                var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                _file = Path.Combine(dir, $"rec_{stamp}.jsonl");
                _w = new StreamWriter(new FileStream(_file, FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = false };
                _sw.Restart();
                _skillState.Clear();
                _objSeen.Clear();
                _lastAction = null; _lastIdle = null; _lastDecisionKey = null; _lines = 0; _lastBeatMs = -10_000;
                Active = true;

                // The profile in force is saved next to the log, so the log can be read against
                // the exact rules that produced it even if the profile is edited later.
                string profile = CombatAgent.Instance?.Settings?.Rules?.ActiveProfile?.Value;
                if (!string.IsNullOrEmpty(profile))
                {
                    var src = Path.Combine(root, "Profiles", profile + ".json");
                    if (File.Exists(src)) File.Copy(src, Path.Combine(dir, $"rec_{stamp}.profile.json"), true);
                }

                Write("start", new
                {
                    profile,
                    area = _gc?.Area?.CurrentArea?.Name,
                    player = _gc?.Player?.Path,
                });
                DebugWindow.LogMsg($"[CombatAgent] Recording started: {_file}");
            }
            catch (Exception ex)
            {
                Active = false;
                DebugWindow.LogError($"[CombatAgent] Recording start failed: {ex.Message}");
            }
        }

        public void Stop()
        {
            if (!Active) return;
            bool saved = false;
            try
            {
                Write("stop", new { lines = _lines, seconds = _sw.Elapsed.TotalSeconds });
                _w?.Flush();
                _w?.Dispose();
                saved = true;
            }
            catch { }
            _w = null;
            Active = false;
            DebugWindow.LogMsg($"[CombatAgent] Recording stopped ({_lines} lines): {_file}");
            if (saved) DeleteOlder(_file);
        }

        // Only the last recording is kept. Runs after the new one is safely saved, and touches nothing
        // but the recorder's own files (rec_<time>.jsonl and rec_<time>.profile.json).
        private static readonly Regex RecordingFile = new(@"^rec_\d{8}_\d{6}\.(jsonl|profile\.json)$", RegexOptions.Compiled);

        private static void DeleteOlder(string keep)
        {
            try
            {
                string stamp = Path.GetFileNameWithoutExtension(keep);
                foreach (var file in Directory.GetFiles(Path.GetDirectoryName(keep), "rec_*"))
                {
                    string name = Path.GetFileName(file);
                    if (!RecordingFile.IsMatch(name) || name.StartsWith(stamp + ".")) continue;
                    try { File.Delete(file); }
                    catch { }    // open in another program: goes with the next recording
                }
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[CombatAgent] Old recordings not deleted: {ex.Message}");
            }
        }

        public void Dispose() => Stop();

        // ---- actor stream (called every tick, whether or not the agent is active) ----

        // Non-monster objects and friendly monsters (walls, totems, effects) within 80 of the
        // player: logs "object_spawn" when one first shows up and "object_gone" when it leaves the
        // list, so a profile can tell e.g. a standing Shield Wall from its explosion leftovers.
        private readonly Dictionary<uint, string> _objSeen = new();
        private const float ObjectLogRange = 80f;

        private void SampleObjects(Entity player)
        {
            var now = new HashSet<uint>();
            var ppos = player.GridPos;
            foreach (var e in _gc.Entities)
            {
                try
                {
                    if (e == null || !e.IsValid) continue;
                    bool friendlyMonster = e.Type == EntityType.Monster && !e.IsHostile;
                    if (e.Type == EntityType.Monster && !friendlyMonster) continue;
                    if (System.Numerics.Vector2.Distance(ppos, e.GridPos) > ObjectLogRange) continue;
                    now.Add(e.Id);
                    if (_objSeen.ContainsKey(e.Id)) continue;
                    string path = e.Path ?? "";
                    _objSeen[e.Id] = path;
                    Write("object_spawn", new
                    {
                        id = e.Id, path, type = e.Type.ToString(), alive = e.IsAlive,
                        pos = new[] { (int)e.GridPos.X, (int)e.GridPos.Y },
                        dist = Math.Round(System.Numerics.Vector2.Distance(ppos, e.GridPos), 1),
                    });
                }
                catch { }
            }
            foreach (var id in _objSeen.Keys.Where(k => !now.Contains(k)).ToList())
            {
                Write("object_gone", new { id, path = _objSeen[id] });
                _objSeen.Remove(id);
            }
        }

        public void SampleActor(bool agentActive)
        {
            if (!Active) return;
            try
            {
                if (agentActive != _lastAgentActive)
                {
                    _lastAgentActive = agentActive;
                    Write("agent_active", new { active = agentActive });
                }

                var player = _gc?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return;

                SampleObjects(player);

                foreach (var s in actor.ActorSkills ?? new List<ActorSkill>())
                {
                    if (s == null) continue;
                    string name = SkillName(s);
                    if (string.IsNullOrEmpty(name)) continue;
                    // The actor lists some skills more than once (a second, idle entry), so state
                    // is kept per entry, not per name - otherwise the two flip each other every tick.
                    string key = name + "#" + s.Id + "/" + s.Id2;

                    bool use = false; int stage = 0, uses = 0; bool cd = false;
                    try { use = s.IsUsing || s.IsUsingOrCharging; stage = s.SkillUseStage; uses = s.RemainingUses; cd = s.IsOnCooldown; } catch { }

                    if (!_skillState.TryGetValue(key, out var prev)) prev = (false, 0, uses, cd);
                    // Stages 1-2 are the idle/ready states every skill sits in; a real cast reaches 3+.
                    bool useEdge = use != prev.use && (use ? stage >= 3 : prev.stage >= 3);
                    bool stageEdge = use && stage != prev.stage && stage >= 3;
                    bool usesDropped = uses < prev.uses;      // a charge was spent (grenades, cooldown-with-uses)
                    bool cdEdge = cd && !prev.cd;             // went on cooldown = a cast landed
                    if (useEdge || stageEdge || usesDropped || cdEdge)
                        Write("actor_skill", new { skill = name, name = s.Name, use, stage, uses, cd, why = Why(useEdge, stageEdge, usesDropped, cdEdge) });
                    _skillState[key] = (use, stage, uses, cd);
                }

                // Where the character is currently heading, so movement can be told apart:
                // walking into range of a target (destination near the monster) versus kiting
                // or repositioning (destination elsewhere). Logged on a change of more than
                // 8 grid units as well as on action changes and the 1 s heartbeat.
                float[] dest = null; string actionType = null;
                try
                {
                    var ca = actor.CurrentAction;
                    if (ca != null)
                    {
                        actionType = ca.ActionType.ToString();
                        dest = new[] { (float)ca.DestinationX, (float)ca.DestinationY };
                    }
                }
                catch { }
                bool destMoved = dest != null && (_lastDest == null ||
                    Vector2.DistanceSquared(new Vector2(dest[0], dest[1]), new Vector2(_lastDest[0], _lastDest[1])) > 64f);

                string act = $"{actor.Action}|{actor.ActionId}";
                long now = _sw.ElapsedMilliseconds;
                if (act != _lastAction || destMoved || now - _lastBeatMs >= 1000)
                {
                    _lastAction = act;
                    _lastBeatMs = now;
                    _lastDest = dest;
                    Write("actor", new
                    {
                        action = actor.Action.ToString(),
                        actionId = (int)actor.ActionId,
                        actionType,
                        dest,
                        moving = actor.isMoving,
                        pos = P(player.GridPos),
                        vitals = Vitals(player),
                    });
                }
            }
            catch { }
        }

        private static string Why(bool a, bool b, bool c, bool d) =>
            string.Join("+", new[] { a ? "use" : null, b ? "stage" : null, c ? "charge_spent" : null, d ? "cooldown" : null }.Where(x => x != null));

        // ---- agent stream (called from the routine) ----

        // A rule was chosen and its skill is being pressed. Logged on each new cast, and again if
        // the same skill is held for a long time, so a channel shows up without flooding the file.
        public void LogDecision(CombatContext ctx, string skill, int priority, string condition, string targetMode,
                                Entity aim, bool continuing, IReadOnlyList<string> trace)
        {
            if (!Active) return;
            long now = _sw.ElapsedMilliseconds;
            string key = skill + "|" + (aim?.Address ?? 0);
            if (continuing && key == _lastDecisionKey && now - _lastDecisionMs < 1000) return;
            _lastDecisionKey = key; _lastDecisionMs = now; _lastIdle = null;

            Write("decision", new
            {
                skill, priority, targetMode, condition, continuing,
                aim = Info(ctx, aim),
                logical = Info(ctx, ctx?.LogicalTarget),
                skipped = trace,                       // higher-priority rules that did not fire, and why
                context = Context(ctx, aim),
            });
        }

        // Nothing was cast this tick. Only written when the reason changes.
        public void LogIdle(CombatContext ctx, string reason, IReadOnlyList<string> trace)
        {
            if (!Active) return;
            string key = reason + "|" + (trace == null ? "" : string.Join(";", trace.Take(6)));
            if (key == _lastIdle) return;
            _lastIdle = key; _lastDecisionKey = null;
            Write("idle", new { reason, skipped = trace, logical = Info(ctx, ctx?.LogicalTarget), context = Context(ctx, null) });
        }

        // Free-form event from the engine (press / cast_start / cast_dropped).
        public void Event(string type, object data)
        {
            if (Active) Write(type, data);
        }

        // ---- helpers ----

        private void Write(string type, object data)
        {
            if (_w == null) return;
            try
            {
                var line = JsonConvert.SerializeObject(new { t = _sw.ElapsedMilliseconds, e = type, d = data });
                _w.WriteLine(line);
                if (++_lines % 20 == 0) _w.Flush();
            }
            catch { }
        }

        private static string SkillName(ActorSkill s)
        {
            try { return !string.IsNullOrEmpty(s.InternalName) ? s.InternalName : s.Name; } catch { return null; }
        }

        private static float[] P(Vector2 v) => new[] { MathF.Round(v.X, 1), MathF.Round(v.Y, 1) };

        private static object Vitals(Entity e)
        {
            try
            {
                if (!e.TryGetComponent<Life>(out var l)) return null;
                return new { hp = MathF.Round(l.HPPercentage, 2), mana = MathF.Round(l.MPPercentage, 2), es = MathF.Round(l.ESPercentage, 2) };
            }
            catch { return null; }
        }

        private static List<string> BuffList(Entity e)
        {
            try
            {
                if (e != null && e.TryGetComponent<Buffs>(out var b) && b.BuffsList != null)
                    return b.BuffsList.Where(x => x != null).Select(x => x.BuffCharges > 1 ? $"{x.Name}x{x.BuffCharges}" : x.Name).ToList();
            }
            catch { }
            return new List<string>();
        }

        private object Info(CombatContext ctx, Entity e)
        {
            if (e == null) return null;
            try
            {
                var origin = ctx?.Player?.GridPos ?? Vector2.Zero;
                return new
                {
                    path = ShortPath(e.Path),
                    rarity = e.Rarity.ToString(),
                    hp = Vitals(e),
                    dist = MathF.Round(Vector2.Distance(origin, e.GridPos), 1),
                    pos = P(e.GridPos),
                    buffs = BuffList(e),
                    clearShot = ctx?.HasClearShot(e),
                    primed = StunIndicator.IsPrimed(e),
                    cullMarked = StunIndicator.IsMarkedForCull(e),
                };
            }
            catch { return null; }
        }

        private static string ShortPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return p;
            int i = p.LastIndexOf('/');
            return i >= 0 ? p.Substring(i + 1) : p;
        }

        private object Context(CombatContext ctx, Entity aim)
        {
            if (ctx == null) return null;
            try
            {
                var origin = ctx.Player?.GridPos ?? Vector2.Zero;
                var mons = (ctx.NearbyAlive ?? new List<Entity>()).Where(m => m != null).ToList();
                int Within(float r, Vector2 o) => mons.Count(m => Vector2.DistanceSquared(m.GridPos, o) <= r * r);
                var center = aim?.GridPos ?? origin;
                return new
                {
                    player = new { pos = P(origin), vitals = Vitals(ctx.Player), buffs = ctx.PlayerBuffs },
                    monsters = new
                    {
                        r20 = Within(20, origin),
                        r40 = Within(40, origin),
                        total = mons.Count,
                        elites = mons.Count(m => m.Rarity == MonsterRarity.Rare || m.Rarity == MonsterRarity.Unique),
                        aroundAim30 = Within(30, center),
                        withContagion = mons.Count(m => CombatContext.EntityHasBuff(m, "contagion")),
                        withEssenceDrain = mons.Count(m => CombatContext.EntityHasBuff(m, "siphon_damage")),
                        primedForStun = mons.Count(m => StunIndicator.IsPrimed(m)),
                        markedForCull = mons.Count(m => StunIndicator.IsMarkedForCull(m)),
                    },
                    skills = ctx.Skills?.Select(s => new
                    {
                        s.Name,
                        canUse = SafeBool(() => s.CanUse),
                        stage = SafeInt(() => s.Skill?.SkillUseStage ?? 0),
                        uses = SafeInt(() => s.Skill?.RemainingUses ?? 0),
                        // Plugin-tracked cooldown charges (-1 = skill has no cooldown).
                        charges = SafeInt(() =>
                        {
                            int n = global::CombatAgent.Core.Combat.Skills.ChargeTracker.Available(ctx.Player, s.Name);
                            return n == int.MaxValue ? -1 : n;
                        }),
                        // Raw charges from memory (-1 = no cooldown entry / unreadable).
                        memUses = SafeInt(() =>
                            global::CombatAgent.Core.Combat.Skills.CooldownMemory.TryRead(ctx.Player, s.Name, out var c)
                                ? c.Remaining : -1),
                        // Glory from memory (-1 = not a Glory skill / unreadable).
                        glory = global::CombatAgent.Core.Combat.Skills.GloryMemory.Read(ctx.Player, s.Name),
                    }).ToList(),
                };
            }
            catch { return null; }
        }

        private static bool SafeBool(Func<bool> f) { try { return f(); } catch { return false; } }
        private static int SafeInt(Func<int> f) { try { return f(); } catch { return 0; } }
    }
}

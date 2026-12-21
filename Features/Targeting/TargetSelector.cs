using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using CombatAgent.Features.Targeting.EntityInformation;
using CombatAgent.Features.Targeting.Priority;
using CombatAgent.Features.Targeting.Density;
using CombatAgent.Utils;
using CombatAgent.Settings;

namespace CombatAgent.Features.Targeting
{
    public class TargetSelector
    {
        private readonly GameController _gameController;
        private readonly EntityScanner _entityScanner;
        private readonly PriorityCalculator _priorityCalculator;
        private readonly DensityAnalyzer _densityAnalyzer;
        private readonly LineOfSight _lineOfSight;

        private Entity _currentTarget;
        private DateTime _lastSelectionTime;
        private float _targetSwitchCooldown;
        private float _minWeightDifferenceForSwitch;
        private float _maxTargetDistance = 100f;

        // Whole Screen: everything closer than Max Target Range as before, plus whatever the camera shows.
        private const float ScreenReach = 200f;         // grid units: the game does not send monsters much farther away
        private const float ScreenEdge = 0.03f;         // share of the window left out at the left, right and top ...
        private const float ScreenBottom = 0.16f;       // ... and at the bottom, where the skill bar and globes are
        private bool _wholeScreen;
        private float _nearRange = 100f;
        private bool _prioritizeCurrentTarget = true;
        private bool _enableClustering = true;

        private float _baseClusterBonus = 0.1f;
        private float _maxClusterBonus = 2.0f;

        // Reused across ticks so the candidate list is not reallocated every Update().
        private readonly List<Entity> _candidates = new();

        // Optional per-entity weight bonus injected by the rule-based routine.
        // Set before Update() and cleared immediately after.
        private Func<Entity, float> _ruleWeightBonusFunc;

        public TargetSelector(
            GameController gameController,
            EntityScanner entityScanner,
            PriorityCalculator priorityCalculator,
            LineOfSight lineOfSight)
        {
            _gameController = gameController;
            _entityScanner = entityScanner;
            _priorityCalculator = priorityCalculator;
            _densityAnalyzer = new DensityAnalyzer(gameController, lineOfSight, entityScanner);
            _lineOfSight = lineOfSight;
        }

        // Called at the top of every Update(). It is only field assignments, and running it
        // once per tick is what makes the settings panel actually take effect - it used to
        // run only in the routine constructor, so every targeting slider was frozen at
        // whatever it was when the strategy was selected.
        public void Configure()
        {
            var targeting = CombatAgent.Instance.Settings.Targeting;

            // Two distinct knobs. These were both fed from TargetSwitchThreshold, so
            // raising stickiness also silently throttled re-selection.
            _minWeightDifferenceForSwitch = targeting.TargetSwitchThreshold;
            _targetSwitchCooldown = targeting.TargetSwitchCooldown;
            _prioritizeCurrentTarget = targeting.PrioritizeCurrentTarget;
            _nearRange = targeting.MaxTargetRange;
            _wholeScreen = targeting.WholeScreen.Value;
            _maxTargetDistance = _wholeScreen ? Math.Max(_nearRange, ScreenReach) : _nearRange;

            var densitySettings = CombatAgent.Instance.Settings.Targeting.Density;
            _baseClusterBonus = densitySettings.BaseClusterBonus;
            _maxClusterBonus = densitySettings.MaxClusterBonus;

            _entityScanner.SetScanRange(Math.Max(CombatAgent.Instance.Settings.Targeting.ScanRadius, _maxTargetDistance));
            _densityAnalyzer.Configure(
                densitySettings.ClusterRadius,
                densitySettings.MinClusterSize,
                CombatAgent.Instance.Settings.Targeting.LineOfSight.RequireLineOfSight
            );

            _enableClustering = densitySettings.EnableClustering;

            var priorities = targeting.Priorities;
            _priorityCalculator.Configure(
                distanceWeight: priorities.DistanceWeight,
                healthWeight: priorities.Health.HealthWeight,
                rarityWeight: priorities.Rarity.ConsiderRarity ? 1.0f : 0f,
                maxTargetDistance: targeting.MaxTargetRange,
                preferHigherHealth: priorities.Health.PreferHigherHealth,
                enablePriorities: priorities.EnablePriorities,
                considerHealth: priorities.Health.ConsiderHealth,
                normalRarityWeight: priorities.Rarity.NormalWeight,
                magicRarityWeight: priorities.Rarity.MagicWeight,
                rareRarityWeight: priorities.Rarity.RareWeight,
                uniqueRarityWeight: priorities.Rarity.UniqueWeight
            );
        }

        public void Update()
        {
            if (_gameController?.Player == null) return;

            try
            {
                // Pick up settings changes every tick.
                Configure();

                var playerPos = _gameController.Player.GridPos;
                _entityScanner.Scan();

                // One list, filled once, shared by all three consumers. Previously this
                // was materialised three times per tick.
                _entityScanner.GetEntitiesInRange(_maxTargetDistance, _candidates);
                if (_wholeScreen) DropOffScreen(playerPos);
                if (CursorArea.On) DropOutsideCursorArea(playerPos);

                _priorityCalculator.UpdatePriorities(_candidates);
                _densityAnalyzer.Update(_candidates);

                DropIgnoredNormals();
                CollectBlocked();

                UpdateTargetSelection(playerPos);
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[TargetSelector] Error during update: {ex.Message}");
            }
        }

        // Settings > Targeting > Cursor Area.
        private long _cursorAreaLoggedMs;

        private void DropOutsideCursorArea(Vector2 playerPos)
        {
            if (!CursorArea.TryGrid(_gameController, out var center)) return;
            int before = _candidates.Count;
            _candidates.RemoveAll(e => !CursorArea.Keeps(e, center, playerPos));
            if (_currentTarget != null && _currentTarget.IsValid && !CursorArea.Keeps(_currentTarget, center, playerPos))
                HandleTargetLost();

            long now = Environment.TickCount64;
            if (now - _cursorAreaLoggedMs < 500) return;
            _cursorAreaLoggedMs = now;
            CombatAgent.Instance?.Recorder?.Event("cursor_area", new
            {
                center = new[] { MathF.Round(center.X), MathF.Round(center.Y) },
                dist = MathF.Round(Vector2.Distance(playerPos, center), 1),
                radius = CursorArea.Radius,
                kept = _candidates.Count,
                dropped = before - _candidates.Count
            });
        }

        private void DropOffScreen(Vector2 playerPos)
        {
            _candidates.RemoveAll(e => Vector2.Distance(playerPos, e.GridPos) > _nearRange && !IsOnScreen(e));
            if (_currentTarget != null && _currentTarget.IsValid &&
                Vector2.Distance(playerPos, _currentTarget.GridPos) > _nearRange && !IsOnScreen(_currentTarget))
                HandleTargetLost();
        }

        private bool IsOnScreen(Entity entity)
        {
            try
            {
                var window = _gameController.Window.GetWindowRectangleTimeCache;
                var at = _gameController.IngameState.Camera.WorldToScreen(entity.Pos);
                return at.X > window.Width * ScreenEdge && at.X < window.Width * (1f - ScreenEdge) &&
                       at.Y > window.Height * ScreenEdge && at.Y < window.Height * (1f - ScreenBottom);
            }
            catch { return false; }
        }

        // Monsters on the screen that would be targets but stand behind something. Never attacked, only
        // walked to (Walk Around Walls).
        private readonly List<Entity> _blocked = new();
        public IReadOnlyList<Entity> Blocked => _blocked;

        private void CollectBlocked()
        {
            _blocked.Clear();
            if (!CombatAgent.Instance.Settings.Targeting.WalkAroundWalls.Value) return;
            foreach (var e in _candidates)
            {
                if (_entityScanner.GetEntityLineOfSight(e) != false) continue;
                if (e.IsValid && e.IsAlive && e.IsTargetable && !e.IsHidden && IsOnScreen(e)) _blocked.Add(e);
            }
        }

        private readonly PackFilter _packFilter = new();
        private readonly SupplyChests _supplyChests = new();

        // Settings > Targeting > Ignore Normal Monsters. After the priority and density updates, so ignored
        // monsters still count as neighbours there.
        private void DropIgnoredNormals()
        {
            var targeting = CombatAgent.Instance.Settings.Targeting;
            if (!targeting.IgnoreNormalMonsters.Value) return;

            // Also without monsters around: that is when the chest gets opened.
            bool league = targeting.AlwaysLeagueMonsters.Value;
            if (league) _supplyChests.Update(_gameController);
            if (_candidates.Count == 0) return;

            var ids = new uint[_candidates.Count];
            var positions = new Vector2[_candidates.Count];
            var normal = new bool[_candidates.Count];
            for (int i = 0; i < _candidates.Count; i++)
            {
                ids[i] = _candidates[i].Id;
                positions[i] = _candidates[i].GridPos;
                normal[i] = _candidates[i].Rarity == MonsterRarity.White &&
                            !(league && (LeagueMonsters.Is(_candidates[i]) || _supplyChests.IsGuarding(positions[i])));
            }

            var allowed = _packFilter.Allowed(ids, positions, normal, targeting.MinNormalPack.Value);
            int kept = 0;
            for (int i = 0; i < _candidates.Count; i++)
            {
                if (allowed[i]) _candidates[kept++] = _candidates[i];
                else if (ReferenceEquals(_candidates[i], _currentTarget)) HandleTargetLost();
            }
            _candidates.RemoveRange(kept, _candidates.Count - kept);
        }

        private void UpdateTargetSelection(Vector2 playerPos)
        {
            var currentTime = DateTime.UtcNow;
            var timeSinceLastSelection = (currentTime - _lastSelectionTime).TotalSeconds;

            if (_currentTarget != null)
            {
                if (!IsTargetValid(_currentTarget))
                {
                    HandleTargetLost();
                    _currentTarget = null;
                }
                else
                {
                    var distance = Vector2.Distance(playerPos, _currentTarget.GridPos);
                    if (distance > _maxTargetDistance)
                    {
                        EventBus.Instance.Publish(new TargetOutOfRangeEvent(
                            _currentTarget,
                            distance,
                            _maxTargetDistance));
                        _currentTarget = null;
                    }
                }
            }

            if (_currentTarget == null || timeSinceLastSelection >= _targetSwitchCooldown)
            {
                SelectNewTarget(playerPos);
            }
        }

        private void SelectNewTarget(Vector2 playerPos)
        {
            // Stamp every attempt, not just the ones that switch. Updating this only on a
            // successful switch meant the cooldown never actually throttled anything once
            // a target was held.
            _lastSelectionTime = DateTime.UtcNow;

            if (_candidates.Count == 0)
            {
                if (_currentTarget != null)
                {
                    HandleTargetLost();
                }
                return;
            }

            var bestTarget = FindBestTarget(_candidates, out var bestWeight);
            if (bestTarget == null) return;

            if (!ShouldSwitchTarget(bestTarget, bestWeight)) return;

            var oldTarget = _currentTarget;
            _currentTarget = bestTarget;

            EventBus.Instance.Publish(new TargetAcquiredEvent(
                bestTarget,
                Vector2.Distance(playerPos, bestTarget.GridPos),
                bestTarget.GridPos,
                bestWeight));

            if (oldTarget != null)
            {
                EventBus.Instance.Publish(new TargetLostEvent(
                    oldTarget,
                    "Switched to higher priority target",
                    oldTarget.GridPos));
            }
        }

        private Entity FindBestTarget(List<Entity> entities, out float bestWeight)
        {
            Entity bestTarget = null;
            bestWeight = float.NegativeInfinity;

            foreach (var entity in entities)
            {
                if (!IsTargetValid(entity)) continue;

                var weight = CalculateFinalWeight(entity);

                // NegativeInfinity means "no weight known for this entity" - skip it
                // rather than letting it compete. Previously the sentinel was MinValue and
                // bestWeight also started at MinValue, so a field of unweighted entities
                // never satisfied `weight > bestWeight` and no target was returned at all.
                if (float.IsNegativeInfinity(weight)) continue;

                if (bestTarget == null || weight > bestWeight)
                {
                    bestWeight = weight;
                    bestTarget = entity;
                }
            }

            return bestTarget;
        }

        private float CalculateFinalWeight(Entity entity)
        {
            var baseWeight = _priorityCalculator.GetEntityWeight(entity);
            if (!baseWeight.HasValue) return float.NegativeInfinity;   // "no weight known"

            var finalWeight = baseWeight.Value;

            if (_ruleWeightBonusFunc != null)
            {
                try { finalWeight += _ruleWeightBonusFunc(entity); }
                catch { }
            }

            if (_enableClustering)
            {
                var density = _densityAnalyzer.GetDensityAtPosition(entity.GridPos);
                var densitySettings = CombatAgent.Instance.Settings.Targeting.Density;

                if (density != null)
                {
                    var densityBonus = CalculateDensityBonus(density);
                    finalWeight *= (1 + densityBonus);

                    if (densitySettings.EnableCoreBonus)
                    {
                        var distanceFromCenter = Vector2.Distance(density.Center, entity.GridPos);
                        if (distanceFromCenter <= density.Radius * densitySettings.CoreRadiusPercent)
                        {
                            finalWeight *= densitySettings.CoreBonusMultiplier;
                        }
                    }
                }
                else if (densitySettings.EnableIsolationPenalty &&
                         !_densityAnalyzer.IsEntityInAnyCluster(entity))
                {
                    finalWeight *= densitySettings.IsolationPenaltyMultiplier;
                }
            }

            return finalWeight;
        }

        private float CalculateDensityBonus(DensityInfo density)
        {
            if (density == null || density.Entities.Count < 3) return 0f;

            var normalizedScore = Math.Min(density.DensityScore, 1.0f);
            var bonus = _baseClusterBonus + (normalizedScore * (_maxClusterBonus - _baseClusterBonus));

            return Math.Min(bonus, _maxClusterBonus);
        }

        private bool ShouldSwitchTarget(Entity newTarget, float newWeight)
        {
            if (_currentTarget == null) return true;
            if (_currentTarget == newTarget) return false;

            // PrioritizeCurrentTarget off = always take the highest weight.
            if (!_prioritizeCurrentTarget) return true;

            // On the way to something far away, and something closer shows up: take that first.
            var player = _gameController.Player.GridPos;
            if (Vector2.Distance(player, _currentTarget.GridPos) > _nearRange &&
                Vector2.Distance(player, newTarget.GridPos) <= _nearRange) return true;

            // newWeight is reused from FindBestTarget rather than recomputed.
            var currentWeight = CalculateFinalWeight(_currentTarget);
            if (float.IsNegativeInfinity(currentWeight)) return true;

            return newWeight > currentWeight + _minWeightDifferenceForSwitch;
        }

        private void HandleTargetLost()
        {
            if (_currentTarget == null) return;

            EventBus.Instance.Publish(new TargetLostEvent(
                _currentTarget,
                "Target no longer valid",
                _currentTarget.GridPos));

            _currentTarget = null;
        }

        private bool IsTargetValid(Entity entity)
        {
            if (entity == null) return false;
            if (!entity.IsValid) return false;
            if (!entity.IsAlive) return false;
            if (entity.IsDead) return false;
            if (!entity.IsTargetable) return false;
            if (entity.IsHidden) return false;

            try
            {
                // EntityScanner already raycast this entity during Scan(). Reuse that
                // result instead of walking the grid a second time; only fall back to a
                // direct check for an entity it is not tracking (e.g. a held target that
                // dropped out of scan range this tick).
                var cached = _entityScanner.GetEntityLineOfSight(entity);
                if (cached.HasValue) return cached.Value;

                return _lineOfSight.HasLineOfSight(_gameController.Player.GridPos, entity.GridPos);
            }
            catch
            {
                return false;
            }
        }

        public Entity GetCurrentTarget()
        {
            return _currentTarget;
        }

        // Set by RuleBasedRoutine before Update() to add skill-rule weight bonuses.
        // Pass null to remove the bonus.
        public void SetRuleWeightBonus(Func<Entity, float> bonusFunc)
        {
            _ruleWeightBonusFunc = bonusFunc;
        }

        // Returns the entity nearest to the centre of the densest cluster.
        // Used by CombatContextBuilder to populate CombatContext.BestClusterTarget.
        public Entity GetBestClusterTarget()
        {
            var best = _densityAnalyzer.GetHighestDensity();
            if (best?.Entities == null) return null;

            Entity nearest = null;
            float nearestDistSq = float.MaxValue;

            foreach (var e in best.Entities)
            {
                if (e?.IsValid != true || !e.IsAlive || !e.IsTargetable) continue;
                float dSq = Vector2.DistanceSquared(e.GridPos, best.Center);
                if (dSq < nearestDistSq) { nearestDistSq = dSq; nearest = e; }
            }

            return nearest;
        }

        public void Clear()
        {
            var oldTarget = _currentTarget;
            _currentTarget = null;
            _lastSelectionTime = DateTime.MinValue;

            if (oldTarget != null)
            {
                EventBus.Instance.Publish(new TargetLostEvent(
                    oldTarget,
                    "Target selector cleared",
                    oldTarget.GridPos));
            }

            _candidates.Clear();
            _blocked.Clear();
            _packFilter.Clear();
            LeagueMonsters.Clear();
            _entityScanner.Clear();
            _priorityCalculator.Clear();
            _densityAnalyzer.Clear();

            // Debug state only - this no longer discards the terrain grid.
            _lineOfSight.Clear();
        }
    }
}
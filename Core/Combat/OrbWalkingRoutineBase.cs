using System;
using System.Numerics;
using ExileCore2;
using CombatAgent.Core.Combat.State;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using CombatAgent.Features.Targeting.EntityInformation;

namespace CombatAgent.Core.Combat
{
    public abstract class OrbWalkingRoutineBase : RoutineBase
    {
        private const string MOVE_SKILL_NAME = "Move";
        private Vector2 _preTargetMousePosition;
        private bool _inCombat;

        protected OrbWalkingRoutineBase(string name, GameController gameController)
            : base(name, gameController)
        {
        }

        protected override void HandleTick(TickEvent evt)
        {
            if (!CanExecute || IsDisposed) return;

            // Release any click-mode key whose press window has elapsed.
            SkillHandler.ProcessPendingInput();

            try
            {
                if (evt.IsActive)
                {
                    OnTickActive();
                }
                else
                {
                    Stop();
                }
            }
            catch (Exception ex)
            {
                LogError($"Error handling tick: {ex.Message}");
                Stop();
                StateCoordinator.SetError(ex);
            }
        }

        protected override void OnTickActive()
        {
            if (!CanExecute)
            {
                Stop();
                return;
            }

            try
            {
                var target = GetTarget();

                if (target?.Entity?.Address != CurrentTarget?.Entity?.Address)
                {
                    EventBus.Instance.Publish(new TargetChangedEvent
                    {
                        OldTarget = CurrentTarget,
                        NewTarget = target
                    });

                    CurrentTarget = target;

                    if (CurrentTarget != null && !_inCombat)
                    {
                        BeginCombat();
                    }
                    else if (CurrentTarget == null && _inCombat)
                    {
                        EndCombat();
                    }
                }

                // Something more urgent than fighting or walking (dodging) took this tick.
                if (PreTick())
                {
                    StateCoordinator.SetState(RoutineState.Active);
                    return;
                }

                if (_inCombat && CurrentTarget != null)
                {
                    StateCoordinator.SetState(RoutineState.Active);
                    ExecuteCombatTick();
                }
                else
                {
                    StateCoordinator.SetState(RoutineState.Orbwalking);
                    Orbwalk();
                }
            }
            catch (Exception ex)
            {
                LogError($"Error in OnTickActive: {ex.Message}");
                Stop();
                StateCoordinator.SetError(ex);
            }
        }

        protected abstract EntityInfo GetTarget();

        // Runs every active tick before combat or orbwalking. Return true to skip both this tick.
        protected virtual bool PreTick() => false;
        protected abstract void ExecuteCombatTick();

        private void BeginCombat()
        {
            if (!_inCombat)
            {
                // Coming from a walk around a wall: the cursor was ours, go back to where the player had it.
                _preTargetMousePosition = _guided ? _preGuideMousePosition : ExileCore2.Input.MousePosition;
                _guided = false;
                _inCombat = true;
                SkillHandler.ReleaseAllSkills();
            }
        }

        private void EndCombat()
        {
            if (_inCombat)
            {
                RestoreCursor();
                _inCombat = false;
                _midSkillSinceMs = 0;
                SkillHandler.ReleaseAllSkills();
            }
        }

        // Off: back to the exact pixel the cursor left from, as before. Human-like: roughly there.
        // Never skipped: out of combat the Move skill walks toward the cursor, so leaving it on the
        // last monster would change where the character walks.
        private const float RESTORE_SPREAD_PX = 15f;

        private void RestoreCursor()
        {
            // Cursor Area: back to the spot the player points at now (it moves with the hand while fighting).
            if (Features.Targeting.CursorArea.On)
            {
                MoveCursor(Features.Targeting.CursorArea.Spot);
                return;
            }
            if (!HumanLikeMouse)
            {
                MoveCursor(_preTargetMousePosition);
                return;
            }

            var rng = Random.Shared;
            var angle = (float)(rng.NextDouble() * Math.PI * 2);
            var radius = (float)rng.NextDouble() * RESTORE_SPREAD_PX;
            MoveCursor(_preTargetMousePosition + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius);
        }

        // True while the character is still performing a skill that walking or sprinting would cut short.
        protected virtual bool MidSkill() => false;

        // Never wait longer than this, so a wrong reading cannot leave the character standing still.
        private const long MID_SKILL_MAX_MS = 4000;
        private long _midSkillSinceMs;

        private bool WaitForSkillToFinish()
        {
            if (!MidSkill())
            {
                _midSkillSinceMs = 0;
                return false;
            }

            if (_midSkillSinceMs == 0) _midSkillSinceMs = Environment.TickCount64;
            return Environment.TickCount64 - _midSkillSinceMs < MID_SKILL_MAX_MS;
        }

        // Where to walk while there is no target (screen position); far = worth sprinting.
        protected virtual bool TryGuide(out Vector2 screen, out bool far)
        {
            screen = default;
            far = false;
            return false;
        }

        private void EndGuide()
        {
            if (!_guided) return;
            _guided = false;
            MoveCursor(Features.Targeting.CursorArea.On ? Features.Targeting.CursorArea.Spot : _preGuideMousePosition);
        }

        private const long GUIDE_AFTER_MS = 300;
        private bool _guided;
        private Vector2 _preGuideMousePosition;

        private const long SPRINT_AFTER_MS = 700;
        private long _noTargetSinceMs, _orbwalkMs;

        private void Orbwalk()
        {
            long now = Environment.TickCount64;
            if (_inCombat || now - _orbwalkMs > 500) _noTargetSinceMs = now;
            _orbwalkMs = now;
            if (!_inCombat)
            {
                // The target died mid-swing: let the skill finish before walking on.
                if (WaitForSkillToFinish()) return;

                // Nothing to attack in sight: the routine may know a way to something (walls in between).
                if (now - _noTargetSinceMs >= GUIDE_AFTER_MS && TryGuide(out var guide, out bool far))
                {
                    if (!_guided)
                    {
                        _guided = true;
                        _preGuideMousePosition = ExileCore2.Input.MousePosition;
                    }
                    MoveCursor(guide);
                    SkillHandler.UseSkill(MOVE_SKILL_NAME, true);
                    if (far) SkillHandler.Sprint("around_wall");
                    return;
                }
                EndGuide();

                SkillHandler.UseSkill(MOVE_SKILL_NAME, true);
                // No target for a moment, so really travelling: sprint toward the cursor (only if Sprint is on).
                // Not right after a kill: the roll a sprint starts with would delay the next fight.
                if (now - _noTargetSinceMs >= SPRINT_AFTER_MS) SkillHandler.Sprint("no_target");
            }
        }

        public override void Stop()
        {
            if (_inCombat)
            {
                EndCombat();
            }
            EndGuide();
            SkillHandler.ReleaseAllSkills();
            base.Stop();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Stop();
            }
            base.Dispose(disposing);
        }
    }
}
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
                _preTargetMousePosition = ExileCore2.Input.MousePosition;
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

        private void Orbwalk()
        {
            if (!_inCombat)
            {
                // The target died mid-swing: let the skill finish before walking on.
                if (WaitForSkillToFinish()) return;

                SkillHandler.UseSkill(MOVE_SKILL_NAME, true);
                // No target: sprint toward the cursor (only if Sprint is on).
                SkillHandler.Sprint("no_target");
            }
        }

        public override void Stop()
        {
            if (_inCombat)
            {
                EndCombat();
            }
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
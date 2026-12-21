using CombatAgent.Core.Combat.Skills;
using CombatAgent.Core.Combat.State;
using CombatAgent.Features.Targeting.EntityInformation;
using CombatAgent.Features.Input;
using ExileCore2;
using System;
using CombatAgent.Settings;
using System.Numerics;
using CombatAgent.Features.Rendering;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;

namespace CombatAgent.Core.Combat
{
    public abstract class RoutineBase : IRoutine
    {
        protected readonly GameController GameController;
        protected readonly SkillMonitor SkillMonitor;
        protected readonly SkillHandler SkillHandler;
        protected readonly KeyHandler KeyHandler;
        protected readonly StateCoordinator StateCoordinator;
        protected readonly ICombatRenderer CombatRenderer;
        protected EntityInfo CurrentTarget;
        protected bool IsInitialized;
        protected bool IsDisposed;

        public string Name { get; }
        public bool CanExecute => ValidateExecutionState();
        public RoutineState State => StateCoordinator.CurrentState;

        protected RoutineBase(string name, GameController gameController)
        {
            Name = name;
            GameController = gameController;

            SkillMonitor = new SkillMonitor();
            SkillHandler = new SkillHandler(gameController);
            KeyHandler = new KeyHandler();
            StateCoordinator = new StateCoordinator();
            CombatRenderer = new CombatRenderer(gameController);

            SubscribeToEvents();
        }

        private void SubscribeToEvents()
        {
            var eventBus = EventBus.Instance;
            eventBus.Subscribe<AreaChangeEvent>(HandleAreaChange);
            eventBus.Subscribe<TickEvent>(HandleTick);
            eventBus.Subscribe<TargetChangedEvent>(HandleTargetChanged);
            eventBus.Subscribe<SkillsRefreshEvent>(HandleSkillsRefresh);
        }

        public virtual bool Initialize()
        {
            if (IsDisposed)
                return false;

            try
            {
                if (!ValidateGameState())
                    return false;

                InitializeSkills();
                IsInitialized = true;
                return true;
            }
            catch (Exception ex)
            {
                LogError($"Failed to initialize routine: {ex.Message}");
                return false;
            }
        }

        protected virtual void HandleAreaChange(AreaChangeEvent evt)
        {
            if (IsDisposed) return;

            try
            {
                Stop();
                InitializeSkills();
                StateCoordinator.Reset();
            }
            catch (Exception ex)
            {
                LogError($"Error handling area change: {ex.Message}");
            }
        }

        protected virtual void HandleTick(TickEvent evt)
        {
            if (!CanExecute || IsDisposed) return;

            // Release any click-mode key whose press window has elapsed.
            SkillHandler.ProcessPendingInput();
            try
            {
                if (evt.IsActive)
                {
                    StateCoordinator.SetState(RoutineState.Active);
                    OnTickActive();
                }
                else
                {
                    StateCoordinator.SetState(RoutineState.Idle);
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
        // Raised by CombatAgent while the skills panel is open and once when it closes.
        // Deliberately calls RefreshSkills() and not InitializeSkills(): a routine's
        // InitializeSkills also reloads its rule profile from disk, which would fight the
        // settings UI while the user is editing and would run several times a second here.
        private void HandleSkillsRefresh(SkillsRefreshEvent evt)
        {
            if (IsDisposed) return;

            try
            {
                RefreshSkills(evt.Final ? "skills panel closed" : null);
            }
            catch (Exception ex)
            {
                LogError($"Error refreshing skills: {ex.Message}");
            }
        }

        // Re-reads the skill bar only. Safe to call repeatedly: SkillHandler.Initialize
        // keeps the existing table when the bar cannot be read, and rewrites the settings
        // list only when the set of skills actually changed.
        protected virtual void RefreshSkills(string logReason = null)
        {
            SkillHandler.Initialize(logReason);
        }

        protected virtual void OnTickActive() { }

        protected virtual void HandleTargetChanged(TargetChangedEvent evt)
        {
            if (IsDisposed) return;

            try
            {
                CurrentTarget = evt.NewTarget;
                OnTargetChanged(evt.OldTarget, evt.NewTarget);
            }
            catch (Exception ex)
            {
                LogError($"Error handling target change: {ex.Message}");
                Stop();
            }
        }

        protected virtual void OnCombatStart() { }
        protected virtual void OnCombatEnd() { }
        protected virtual void OnTargetChanged(EntityInfo oldTarget, EntityInfo newTarget) { }
        protected virtual void InitializeSkills() { }

        protected bool IsCursorOnTarget(EntityInfo target)
        {
            var targetPos = GameController.IngameState.Camera.WorldToScreen(target.Pos);
            return IsCursorAt(targetPos, CombatAgent.Instance.Settings.Combat.CombatRange.Value);
        }

        protected static bool HumanLikeMouse =>
            CombatAgent.Instance?.Settings?.Mouse?.HumanLikeMouse?.Value == true;

        // Human-like mode: a person never aims at the exact centre of a monster. Each target gets
        // its own random aim point, kept for as long as that target is aimed at, so the cursor does
        // not wander around on it. Closer to the centre is more likely. Zero when the mode is off.
        private const float AIM_SPREAD_PX = 10f;
        private long _aimSpreadFor;
        private Vector2 _aimSpread;

        protected Vector2 AimSpread(ExileCore2.PoEMemory.MemoryObjects.Entity target, float tolerance)
        {
            if (!HumanLikeMouse || target == null) return Vector2.Zero;
            long address;
            try { address = target.Address; } catch { return Vector2.Zero; }

            if (address != _aimSpreadFor)
            {
                _aimSpreadFor = address;
                var rng = Random.Shared;
                var angle = (float)(rng.NextDouble() * Math.PI * 2);
                // Never more than a quarter of the press tolerance, so it cannot stop a press.
                var radius = (float)rng.NextDouble() * MathF.Min(AIM_SPREAD_PX, tolerance * 0.25f);
                _aimSpread = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
            }
            return _aimSpread;
        }

        // Every cursor move a routine makes goes through here. Off: the cursor jumps, as it always
        // did. On: a human-like flick runs in the background (see HumanMouse) and this returns at
        // once; calling it again next tick with the monster's new position follows it.
        protected static void MoveCursor(Vector2 pos, float targetSize = 30f)
        {
            var mouse = CombatAgent.Instance?.Settings?.Mouse;
            if (mouse == null || !mouse.HumanLikeMouse.Value)
            {
                HumanMouse.Cancel();
                Features.Targeting.CursorArea.AgentMoved(pos);
                ExileCore2.Input.SetCursorPos(pos);
                return;
            }

            HumanMouse.MoveTo(ExileCore2.Input.MousePosition, SetCursorByAgent, pos, targetSize,
                mouse.MouseSpeed.Value, mouse.MouseCurve.Value, mouse.MouseOvershoot.Value, mouse.MouseFlick.Value);
        }

        // True when a skill may be used at pos. In human-like mode this also waits for the flick
        // to settle, so a skill is never pressed mid-flick.
        private static void SetCursorByAgent(Vector2 pos)
        {
            Features.Targeting.CursorArea.AgentMoved(pos);
            ExileCore2.Input.SetCursorPos(pos);
        }

        protected static bool IsCursorAt(Vector2 pos, float tolerance)
        {
            var mouse = CombatAgent.Instance?.Settings?.Mouse;
            if (mouse == null || !mouse.HumanLikeMouse.Value)
                return Vector2.Distance(ExileCore2.Input.MousePosition, pos) <= tolerance;
            return HumanMouse.IsSettledAt(pos, tolerance);
        }

        protected bool ValidateExecutionState()
        {
            if (!IsInitialized || IsDisposed)
                return false;

            return ValidateGameState();
        }

        protected virtual bool ValidateGameState()
        {
            return GameController != null &&
                   GameController.Game.IngameState?.Data != null &&
                   GameController.Game.IngameState.IngameUi != null &&
                   GameController.Player != null;
        }

        protected virtual bool ValidateTarget()
        {
            return CurrentTarget != null &&
                   CurrentTarget.IsValid &&
                   CurrentTarget.IsAlive &&
                   !CurrentTarget.IsHidden;
        }

        protected void LogError(string message)
        {
            DebugWindow.LogError($"[{Name}] {message}");
        }

        public virtual void Stop()
        {
            if (IsDisposed) return;

            try
            {
                KeyHandler.ReleaseAll();
                StateCoordinator.Reset();
                CurrentTarget = null;
            }
            catch (Exception ex)
            {
                LogError($"Error stopping routine: {ex.Message}");
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!IsDisposed)
            {
                if (disposing)
                {
                    try
                    {
                        Stop();
                        HumanMouse.Cancel();
                        KeyHandler.Dispose();
                        SkillMonitor.Reset();
                        CombatRenderer.Clear();

                        var eventBus = EventBus.Instance;
                        eventBus.Unsubscribe<AreaChangeEvent>(HandleAreaChange);
                        eventBus.Unsubscribe<TickEvent>(HandleTick);
                        eventBus.Unsubscribe<TargetChangedEvent>(HandleTargetChanged);
                        eventBus.Unsubscribe<SkillsRefreshEvent>(HandleSkillsRefresh);
                    }
                    catch (Exception ex)
                    {
                        LogError($"Error disposing routine: {ex.Message}");
                    }
                }
                IsDisposed = true;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        ~RoutineBase()
        {
            Dispose(false);
        }
    }
}
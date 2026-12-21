using System;
using System.Collections.Generic;
using System.Linq;
using ExileCore2;
using ExileCore2.PoEMemory.Elements;
using ExileCore2.PoEMemory.MemoryObjects;
using CombatAgent.Core.Combat;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using CombatAgent.Settings;

namespace CombatAgent
{
    public class CombatAgent : BaseSettingsPlugin<CombatAgentSettings>
    {
        public static CombatAgent Instance;

        // The plugin's own folder. With "Avoid Locking DLL Files" the HUD loads the
        // assembly from bytes, so Assembly.Location is empty and "." would resolve to the
        // HUD's working directory. DirectoryFullName is set by the loader either way.
        public static string PluginDirectory
        {
            get
            {
                var dir = Instance?.DirectoryFullName;
                if (!string.IsNullOrEmpty(dir)) return dir;
                var loc = typeof(CombatAgent).Assembly.Location;
                return string.IsNullOrEmpty(loc) ? "." : (System.IO.Path.GetDirectoryName(loc) ?? ".");
            }
        }

        private IRoutine _activeRoutine;
        private Features.Rendering.ShapePreview _shapePreview;
        private bool _isToggled;

        // Session recorder (hotkey start/stop). Public so the routine can feed it decisions.
        public Features.Recording.CombatRecorder Recorder { get; private set; }

        private CombatRoutineSelector _routineSelector;
        private bool _routineNeedsInit;
        private long _lastRoutineInitMs;
        private bool _routineInitErrorLogged;
        private const long ROUTINE_INIT_RETRY_MS = 1000;

        private bool _skillsPanelWasOpen;
        private long _lastSkillsRefreshMs;
        private const long SKILLS_REFRESH_INTERVAL_MS = 500;

        public CombatAgent()
        {
            Name = "Combat Agent";
            Instance = this;
        }

        public override bool Initialise()
        {
            try
            {
                Input.RegisterKey(Settings.PrecisionKey);
                Input.RegisterKey(Settings.PrecisionToggleKey);
                Input.RegisterKey(Settings.Recording.StartKey);
                Input.RegisterKey(Settings.Recording.StopKey);
                Settings.Recording.StartKey.OnValueChanged += () => Input.RegisterKey(Settings.Recording.StartKey);
                Settings.Recording.StopKey.OnValueChanged += () => Input.RegisterKey(Settings.Recording.StopKey);
                Recorder = new Features.Recording.CombatRecorder(GameController);

                Settings.PrecisionKey.OnValueChanged += () => Input.RegisterKey(Settings.PrecisionKey);
                Settings.PrecisionToggleKey.OnValueChanged += () =>
                {
                    Input.RegisterKey(Settings.PrecisionToggleKey);
                    _isToggled = false;
                };

                _routineSelector = new CombatRoutineSelector(GameController);
                _shapePreview = new Features.Rendering.ShapePreview(GameController);

                var availableRoutines = _routineSelector.GetAvailableRoutines();
                Settings.Combat.AvailableStrategies.SetListValues(availableRoutines);

                if (Settings.Combat.AvailableStrategies.Values.Count == 0)
                {
                    // The only genuinely fatal case: a build with no routine types in it.
                    // Waiting will not fix that, so this is the one path that still fails
                    // the load.
                    DebugWindow.LogError($"[{Name}] No combat routines available");
                    return false;
                }

                Settings.Combat.AvailableStrategies.OnValueSelected += (strategy) =>
                {
                    DebugWindow.LogMsg($"[{Name}] Selected strategy: {strategy}");
                    DisposeRoutine();
                    _routineInitErrorLogged = false;
                    _lastRoutineInitMs = 0;   // a deliberate switch should not wait out the retry throttle
                    _routineNeedsInit = true;
                };

                // The routine is built in Tick(), not here. ExileCore2 loads plugins while
                // the game is still at the login/character-select screen, where
                // RoutineBase.ValidateGameState() cannot pass because GameController.Player
                // is null. Failing Initialise() there made ExileCore2 disable the plugin on
                // every launch and forced a manual re-enable.
                _routineNeedsInit = true;
                return true;
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[{Name}] Failed to initialize: {ex.Message}");
                return false;
            }
        }

        public override void AreaChange(AreaInstance area)
        {
            _isToggled = false;
            EventBus.Instance.Publish(new AreaChangeEvent { NewArea = area });
        }

        public override void EntityAdded(Entity entity)
        {
            if (entity != null && entity.IsValid)
            {
                EventBus.Instance.Publish(new EntityDiscoveredEvent
                {
                    Entity = entity,
                    Distance = entity.DistancePlayer
                });
            }
        }

        public override void Tick()
        {
            if (!IsInGame(allowSettingsMenu: true)) return;

            try
            {
                // Must run first: everything below is a no-op without a routine. Runs while
                // the HUD settings menu is open too, so a strategy switch rebuilds the
                // routine and refills the profile list without closing the menu.
                EnsureRoutineReady();

                if (GameController.Settings.CoreSettings.Enable) return;

                // Must run before the UI gate below: the skills panel is itself a side
                // panel, so ValidateUIState() is false for the whole time it is open.
                CheckSkillsPanel();

                // Recording hotkeys and the actor stream run before the UI gate and the agent
                // gate: they must log what the character does even while the agent is idle.
                if (Settings.Recording.StartKey.PressedOnce()) Recorder?.Start();
                if (Settings.Recording.StopKey.PressedOnce()) Recorder?.Stop();
                Recorder?.SampleActor(_isToggled || Input.GetKeyState(Settings.PrecisionKey));

                if (!ValidateUIState()) return;

                if (Settings.PrecisionToggleKey.PressedOnce())
                {
                    _isToggled = !_isToggled;
                }

                var isActive = _isToggled || Input.GetKeyState(Settings.PrecisionKey);
                Features.Targeting.CursorArea.Update(GameController, isActive);
                if (!isActive)
                {
                    _activeRoutine?.Stop();
                    return;
                }

                if (isActive && _activeRoutine != null)
                {
                    EventBus.Instance.Publish(new TickEvent(true));
                }
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[{Name}] Error in Tick: {ex.Message}");
            }
        }

        public override void Render()
        {
            if (!Settings.Render.EnableRendering) return;

            // Before the IsInGame() gate on purpose: that gate is false while the HUD settings
            // window is open, and the shape preview has to draw while a rule is being edited.
            if (GameController?.InGame == true && GameController.Player != null)
            {
                _shapePreview?.Render(Graphics);
                Features.Targeting.CursorArea.Draw(Graphics, GameController);
            }

            // Handlers dereference the player. Publishing out of game meant an NRE per
            // frame, swallowed by the EventBus and logged.
            if (!IsInGame()) return;

            EventBus.Instance.Publish(new RenderEvent(Graphics));
        }

        // Builds and initialises the routine as soon as the game is ready for it. Called
        // from Tick(), which only runs once IsInGame() passes (settings menu allowed), so
        // the player is non-null.
        private void EnsureRoutineReady()
        {
            if (!_routineNeedsInit) return;
            if (string.IsNullOrEmpty(Settings.Combat.AvailableStrategies.Value)) return;

            if (Environment.TickCount64 - _lastRoutineInitMs < ROUTINE_INIT_RETRY_MS) return;
            _lastRoutineInitMs = Environment.TickCount64;

            try
            {
                // Reuse the instance across retries: a failed Initialize() leaves the
                // routine untouched, so rebuilding it would only churn EventBus
                // subscriptions.
                _activeRoutine ??= _routineSelector.GetRoutine();
                if (_activeRoutine == null)
                {
                    LogRoutineInitOnce("Failed to create combat routine");
                    return;
                }

                if (!_activeRoutine.Initialize())
                {
                    LogRoutineInitOnce("Waiting for game state before starting combat routine");
                    return;
                }

                _routineNeedsInit = false;
                _routineInitErrorLogged = false;
                DebugWindow.LogMsg($"[{Name}] Combat routine '{_activeRoutine.Name}' ready");
            }
            catch (Exception ex)
            {
                LogRoutineInitOnce($"Failed to initialize combat routine: {ex.Message}");
                DisposeRoutine();   // unknown state - rebuild from scratch on the next attempt
            }
        }

        // One line per failure streak. Without this the retry would log every second.
        private void LogRoutineInitOnce(string message)
        {
            if (_routineInitErrorLogged) return;
            _routineInitErrorLogged = true;
            DebugWindow.LogError($"[{Name}] {message}");
        }

        private void DisposeRoutine()
        {
            // Dispose, or the routine plus its LineOfSight and EntityScanner stay
            // subscribed to the static EventBus for the process lifetime and keep handling
            // every area change.
            _activeRoutine?.Dispose();
            _activeRoutine = null;
        }

        // Re-scan the skill bar while the skills panel is open, and once more when it
        // closes. Socketing a gem no longer needs an area change or a plugin reload.
        private void CheckSkillsPanel()
        {
            if (_activeRoutine == null) return;

            var isOpen = IsSkillsPanelVisible();

            if (isOpen)
            {
                if (Environment.TickCount64 - _lastSkillsRefreshMs >= SKILLS_REFRESH_INTERVAL_MS)
                {
                    _lastSkillsRefreshMs = Environment.TickCount64;
                    EventBus.Instance.Publish(new SkillsRefreshEvent());
                }
            }
            else if (_skillsPanelWasOpen)
            {
                // Closing edge: the bar has settled, so take one final reading.
                _lastSkillsRefreshMs = Environment.TickCount64;
                EventBus.Instance.Publish(new SkillsRefreshEvent { Final = true });
            }

            _skillsPanelWasOpen = isOpen;
        }

        private bool IsSkillsPanelVisible()
        {
            try
            {
                var ingameUI = GameController?.IngameState?.IngameUi;
                if (ingameUI == null) return false;

                // SkillPanel is the current accessor; SkillsWindow is its deprecated alias.
                // Both are checked so this keeps working whichever one the running
                // ExileCore2 build actually populates.
#pragma warning disable CS0612 // SkillsWindow is obsolete
                return (ingameUI.SkillPanel?.IsVisible ?? false) ||
                       (ingameUI.SkillsWindow?.IsVisible ?? false);
#pragma warning restore CS0612
            }
            catch
            {
                return false;
            }
        }

        private bool IsInGame(bool allowSettingsMenu = false)
        {
            if (!Settings.Enable) return false;
            if (GameController?.InGame != true) return false;
            if (GameController.Player == null) return false;
            if (!allowSettingsMenu && GameController.Settings.CoreSettings.Enable) return false;

            return true;
        }

        private bool ValidateUIState()
        {
            var ingameUI = GameController?.IngameState?.IngameUi;
            if (ingameUI == null) return false;

            if (!Settings.Render.Interface.EnableWithFullscreenUI &&
                ingameUI.FullscreenPanels.Any(x => x.IsVisible))
                return false;

            if (!Settings.Render.Interface.EnableWithLeftPanel &&
                ingameUI.OpenLeftPanel.IsVisible)
                return false;

            if (!Settings.Render.Interface.EnableWithRightPanel &&
                ingameUI.OpenRightPanel.IsVisible)
                return false;

            return true;
        }

        public override void Dispose()
        {
            DisposeRoutine();
            Recorder?.Dispose();
            _shapePreview?.Dispose();
            base.Dispose();
        }
    }
}
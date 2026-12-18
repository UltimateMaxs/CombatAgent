using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.Elements;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Nodes;
using CombatAgent.Features.Input;
using CombatAgent.Settings;
using GameOffsets2;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Keys = System.Windows.Forms.Keys;

namespace CombatAgent.Core.Combat.Skills
{
    public class SkillHandler
    {
        private readonly GameController _gameController;
        private readonly KeyHandler _keyHandler;
        private readonly Dictionary<string, ActiveSkill> _skills = new();

        public SkillHandler(GameController gameController)
        {
            _gameController = gameController;
            _keyHandler = new KeyHandler();
        }

        // Offset between a SkillBar.Skills list index and its ShortcutUsage.SkillN entry.
        //
        // ShortcutUsage runs Skill1 = 12 .. Skill13 = 24. Pairing Skills[0] with Skill1 is
        // shifted one slot low: it leaves the first bar slot without a usable bind and hands
        // every later slot the previous slot's key. Skills[i] pairs with
        // ShortcutUsage.Skill1 + i + SLOT_SHORTCUT_OFFSET.
        //
        // This is the only number to change if the mapping is ever off again. The "slot map"
        // line written by LogSlotMap() prints what each slot actually resolved to.
        private const int SLOT_SHORTCUT_OFFSET = 1;

        private const int MAX_SKILL_SLOTS = 13;

        // Highest list index whose shortcut still exists (Skill13 is the last usage).
        private const int MAX_RESOLVABLE_SLOT = MAX_SKILL_SLOTS - 1 - SLOT_SHORTCUT_OFFSET;

        private string _lastSlotMapSignature;

        // Rebuilds the skill table from the in-game skill bar.
        // Returns false and leaves the existing table untouched when the bar cannot be read
        // (loading screen, UI not yet populated) so that one bad frame never wipes the
        // saved skill settings.
        // logReason: when set, a "refreshed" or "refresh FAILED" line is always written, even if
        // nothing changed. Leave null for the high-frequency panel polling (it would spam).
        public bool Initialize(string logReason = null)
        {
            try
            {
                var skillBar = _gameController?.IngameState?.IngameUi?.SkillBar;
                var shortcutSettings = _gameController?.IngameState?.ShortcutSettings;
                if (skillBar?.Skills == null || shortcutSettings == null)
                {
                    if (logReason != null)
                        DebugWindow.LogMsg($"[SkillHandler] skill refresh FAILED ({logReason}): skill bar not readable, kept {_skills.Count} existing skills");
                    return false;
                }

                var existingSkills = new Dictionary<string, ActiveSkill>();
                foreach (var skill in CombatAgent.Instance.Settings.Combat.Skills.Content)
                {
                    if (!string.IsNullOrEmpty(skill?.Name))
                        existingSkills[skill.Name] = skill;
                }

                var resolved = new Dictionary<string, ActiveSkill>();
                var slotMap = new List<string>();
                var slotCount = Math.Min(MAX_SKILL_SLOTS, skillBar.Skills.Count);

                for (var i = 0; i < slotCount; i++)
                {
                    try
                    {
                        var skill = skillBar.Skills[i]?.Skill;
                        if (skill == null || skill.Address == 0)
                            continue;

                        if (!TryGetSlotKey(shortcutSettings, i, out var key, out var usage))
                        {
                            DebugWindow.LogMsg(
                                $"[SkillHandler] Slot {i} ({skill.Name}) has no usable bind for {usage} - skipped");
                            continue;
                        }

                        if (existingSkills.TryGetValue(skill.Name, out var activeSkill))
                        {
                            activeSkill.Skill = skill;
                            activeSkill.Id = skill.Id;
                            activeSkill.InternalId = skill.Id2;

                            // The bind is auto-detected, so it always tracks the game. This
                            // also repairs entries saved while the slot mapping was shifted.
                            if (activeSkill.Key == null)
                                activeSkill.Key = new HotkeyNode(key);
                            else if (activeSkill.Key.Value != key)
                                activeSkill.Key.Value = key;
                        }
                        else
                        {
                            activeSkill = new ActiveSkill
                            {
                                Skill = skill,
                                Key = new HotkeyNode(key),
                                Name = skill.Name,
                                Id = skill.Id,
                                InternalId = skill.Id2,
                                Enabled = new ToggleNode(true),
                                UseClick = new ToggleNode(false),
                                ExtraDelay = new RangeNode<int>(0, 0, 5000)
                            };
                        }

                        resolved[skill.Name] = activeSkill;
                        slotMap.Add($"{i}:{usage}={key}:{skill.Name}");
                    }
                    catch (Exception ex)
                    {
                        DebugWindow.LogError($"[SkillHandler] Error reading skill slot {i}: {ex.Message}");
                    }
                }

                // Zero skills means the bar was not ready, not that the bar is empty.
                // Keep what we already have rather than clearing the user's saved config.
                if (resolved.Count == 0)
                {
                    if (logReason != null)
                        DebugWindow.LogMsg($"[SkillHandler] skill refresh FAILED ({logReason}): no skills resolved, kept {_skills.Count} existing skills");
                    return false;
                }

                _skills.Clear();
                foreach (var kvp in resolved)
                    _skills[kvp.Key] = kvp.Value;

                SyncSettingsList(resolved);
                LogSlotMap(slotMap);
                if (logReason != null)
                    DebugWindow.LogMsg($"[SkillHandler] skills refreshed ({logReason}): {resolved.Count} skills: {string.Join(", ", resolved.Keys)}");
                return true;
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[SkillHandler] Error during initialization: {ex.Message}");
                if (ex.InnerException != null)
                {
                    DebugWindow.LogError($"[SkillHandler] Inner exception: {ex.InnerException.Message}");
                }
                return false;
            }
        }

        // Resolves the keybind for skill bar slot index i.
        private static bool TryGetSlotKey(
            ShortcutSettings shortcutSettings,
            int slotIndex,
            out Keys key,
            out ShortcutUsage usage)
        {
            key = Keys.None;
            usage = ShortcutUsage.Skill1 + slotIndex + SLOT_SHORTCUT_OFFSET;

            if (slotIndex > MAX_RESOLVABLE_SLOT)
                return false;

            var shortcut = shortcutSettings.GetShortcut(usage);
            if (shortcut == null)
                return false;

            // MainKey is typed ConsoleKey but carries a Windows virtual-key code, which is
            // exactly what System.Windows.Forms.Keys is. Cast numerically: parsing the
            // ConsoleKey *name* mismaps some keys (Spacebar vs Space) and turns an unset
            // key into a silent Keys.None bind rather than a miss.
            key = (Keys)(int)shortcut.Value.MainKey;
            return key != Keys.None;
        }

        // Mirrors the resolved skills into the settings panel, but only when the set of
        // skills actually changed - this now runs on a timer while the skills panel is open.
        private static void SyncSettingsList(Dictionary<string, ActiveSkill> resolved)
        {
            var content = CombatAgent.Instance.Settings.Combat.Skills.Content;

            if (content.Count == resolved.Count)
            {
                var unchanged = true;
                foreach (var existing in content)
                {
                    if (existing?.Name == null || !resolved.ContainsKey(existing.Name))
                    {
                        unchanged = false;
                        break;
                    }
                }
                if (unchanged) return;
            }

            content.Clear();
            foreach (var skill in resolved.Values)
                content.Add(skill);
        }

        private void LogSlotMap(List<string> slotMap)
        {
            var signature = string.Join(" | ", slotMap);
            if (signature == _lastSlotMapSignature) return;
            _lastSlotMapSignature = signature;
            DebugWindow.LogMsg($"[SkillHandler] slot map (offset {SLOT_SHORTCUT_OFFSET}): {signature}");
        }

        public bool UseSkill(string skillName, bool force = false)
        {
            if (!_skills.TryGetValue(skillName, out var skill))
                return false;

            if (!force && !skill.CanUse)
                return false;

            try
            {
                if (skill.UseClick)
                    _keyHandler.SinglePress(skill.Key);
                else
                    _keyHandler.Hold(skill.Key);

                return true;
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[SkillHandler] Error using skill {skillName}: {ex.Message}");
                return false;
            }
        }

        // True while a click-mode skill's previous tap is still held (human-like mode holds a tap
        // for 30-70 ms). Pressing it again then would not be a new cast.
        public bool IsTapPending(string skillName) =>
            _skills.TryGetValue(skillName, out var skill) && skill.Key != null && _keyHandler.IsTapPending(skill.Key);

        public void ReleaseSkill(string skillName)
        {
            if (_skills.TryGetValue(skillName, out var skill))
            {
                _keyHandler.Release(skill.Key);
            }
        }

        public ActiveSkill GetSkill(string skillName)
        {
            return _skills.TryGetValue(skillName, out var skill) ? skill : null;
        }

        // A short tap of a raw key (dodge roll). The key is released by ProcessPendingInput.
        public void TapKey(Keys key)
        {
            try { _keyHandler.SinglePress(key); }
            catch (Exception ex) { DebugWindow.LogError($"[SkillHandler] Error tapping {key}: {ex.Message}"); }
        }

        public void ReleaseAllSkills()
        {
            NoteSprintEnd("keys_released");
            _keyHandler.ReleaseAll();
        }

        // ---- Sprint ----
        //
        // PoE2 sprints while the Dodge/Sprint key is held: a dodge roll first, then a sprint for as
        // long as the key stays down. The key is held through the same KeyHandler as the skills, so
        // every ReleaseAllSkills() (a skill press, combat start, the agent stopping) also ends it.
        // A sprint is not restarted within SPRINT_RESTART_MS of the last one ending, so a target that
        // flickers in and out does not turn into a string of dodge rolls.
        private const long SPRINT_RESTART_MS = 600;
        private Keys _sprintKeyDown = Keys.None;
        private long _sprintEndedMs;
        private string _sprintReason;

        public bool IsSprinting => _sprintKeyDown != Keys.None && _keyHandler.IsKeyHeld(_sprintKeyDown);

        // Holds the sprint key, unless Sprint is off, the key is unbound, it is already held, or the
        // last sprint ended too recently. reason / dist only go into the recording.
        public void Sprint(string reason, float dist = -1f)
        {
            var combat = CombatAgent.Instance?.Settings?.Combat;
            if (combat == null || !combat.Sprint.Value) return;
            Keys key = combat.SprintKey.Value;
            if (key == Keys.None) return;
            if (IsSprinting) return;
            if (KnockedDown() || MonsterWithin(SPRINT_START_CLEAR)) return;
            if (_sprintKeyDown != Keys.None) NoteSprintEnd("key_lost");
            if (Environment.TickCount64 - _sprintEndedMs < SPRINT_RESTART_MS) return;

            try
            {
                _keyHandler.Hold(key);
                _sprintKeyDown = key;
                _sprintReason = reason;
                CombatAgent.Instance?.Recorder?.Event("sprint_start", new { reason, dist = MathF.Round(dist, 1) });
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[SkillHandler] Error starting sprint: {ex.Message}");
            }
        }

        // Any hit knocks a sprinting character down for up to 3 seconds, also shortly after the key is let go.
        // So there is no sprint near living monsters, those the settings ignore included.
        private const float SPRINT_START_CLEAR = 75f;    // grid units; a sprint starts with a roll of about 45
        private const float SPRINT_STOP_CLEAR = 60f;
        private const int ACTION_KNOCKED_DOWN = 512;     // not named in ActionFlags

        private bool KnockedDown()
        {
            try
            {
                return _gameController.Player.TryGetComponent<Actor>(out var actor) &&
                       ((int)actor.Action & ACTION_KNOCKED_DOWN) != 0;
            }
            catch { return false; }
        }

        private bool MonsterWithin(float range)
        {
            try
            {
                var p = _gameController.Player.GridPos;
                foreach (var m in _gameController.EntityListWrapper.ValidEntitiesByType[EntityType.Monster])
                    if (m != null && m.IsAlive && m.IsHostile && m.IsTargetable && !m.IsHidden &&
                        Vector2.DistanceSquared(m.GridPos, p) <= range * range) return true;
            }
            catch { }
            return false;
        }

        // Lets go of the sprint key (if held) and records why.
        public void StopSprint(string why)
        {
            if (_sprintKeyDown == Keys.None) return;
            _keyHandler.Release(_sprintKeyDown);
            NoteSprintEnd(why);
        }

        private void NoteSprintEnd(string why)
        {
            if (_sprintKeyDown == Keys.None) return;
            _sprintKeyDown = Keys.None;
            _sprintEndedMs = Environment.TickCount64;
            CombatAgent.Instance?.Recorder?.Event("sprint_end", new { reason = why, startedFor = _sprintReason });
        }

        // Pumped once per tick by the routine so click-mode skills get released without
        // blocking the render thread. See KeyHandler.SinglePress.
        public void ProcessPendingInput()
        {
            _keyHandler.ProcessPendingReleases();
            if (_sprintKeyDown == Keys.None) return;
            if (KnockedDown()) StopSprint("knocked_down");
            else if (MonsterWithin(SPRINT_STOP_CLEAR)) StopSprint("monster_near");
        }

        public IReadOnlyCollection<ActiveSkill> GetAllSkills() => _skills.Values;

        public void Dispose()
        {
            ReleaseAllSkills();
            _keyHandler.Dispose();
            _skills.Clear();
        }
    }
}
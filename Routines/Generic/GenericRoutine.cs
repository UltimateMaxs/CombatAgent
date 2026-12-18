using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat;
using CombatAgent.Core.Combat.Context;
using CombatAgent.Core.Combat.Rules;
using CombatAgent.Core.Combat.Skills;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using CombatAgent.Features.Dodge;
using CombatAgent.Features.Targeting;
using CombatAgent.Features.Targeting.EntityInformation;
using CombatAgent.Features.Targeting.Priority;
using CombatAgent.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;

namespace CombatAgent.Routines.Generic
{
    // Generic no-code routine driven by JSON profiles loaded into ContentNode<RuleGroup>.
    // Select a profile from the dropdown; rules become editable in the settings panel;
    // changes are auto-saved back to the original JSON file every few seconds.
    public class RuleBasedRoutine : OrbWalkingRoutineBase
    {
        private readonly TargetSelector _targetSelector;
        private readonly CombatContextBuilder _contextBuilder;
        private readonly RuleEvaluator _ruleEvaluator;
        private readonly ProfileManager _profileManager;
        private readonly LineOfSight _lineOfSight;
        private readonly DangerAvoider _avoider;
        private string _holdLogged;

        private CombatContext _combatContext;
        private string _currentAreaName;

        // Profile tracking
        private string _loadedProfileName;
        private string _lastSavedJson;
        private long _lastAutoSaveMs;
        private const long AUTO_SAVE_INTERVAL_MS = 5_000;

        // Cast state machine.
        //
        // The only thing this is for is not stomping a cast that has not started yet: the
        // press has to survive long enough for the game to register it, because switching
        // skills calls ReleaseAllSkills() and would pull the key back up first.
        //
        // "Has the cast started" is read off the player's own action flags, NOT off the
        // cast skill's CanUse. CanUse is false for every reason a skill cannot fire -
        // cooldown, no charges, no mana, a pending reload - so gating on it meant that
        // firing a charge-based skill (a grenade) parked the whole rotation for up to a
        // second and a half waiting for that charge to come back, while other skills that
        // were ready the entire time never got evaluated.
        private string _activeCastSkill;
        private bool _animationStarted;
        private long _pressTimestamp;

        // Every press is recorded in the cast tracker straight away (the recast guards need that
        // at once: without it Volcano was pressed four times in 0.6 s), but provisionally. Each
        // press is also kept as a "pending" entry until the actor shows the cast began - which,
        // when the character is still animating something else, can be well after the press, and
        // the game still runs it (a queued press survives the key coming up). If a cast never
        // shows within PENDING_CONFIRM_MS the record is retracted, so a press that did nothing
        // stops blocking its own retry.
        private class PendingCast
        {
            public string Skill;
            public Entity Aim;
            public long PressMs;
            public int BaseStage;
            public bool ActingAtPress;
            public CastTracker.CastToken Token;
            // A cooldown charge was spent for this press (ChargeTracker); refunded if it never casts.
            public bool ChargeSpent;
            // Set when another press of the same skill took the cast now running: this one
            // can only be confirmed by a cast that begins after that one.
            public bool AwaitingNextCast;
        }
        private readonly List<PendingCast> _pending = new();
        private const long PENDING_CONFIRM_MS = 1200;

        // How long each skill took to start after its press (late starts included), newest last.
        // The rotation holds a pressed key for ~125% of the 75th percentile of these before it
        // moves on: Volcano and Frost Bomb start in ~100 ms, Contagion and Essence Drain in
        // ~200-450 ms.
        private readonly Dictionary<string, List<long>> _startLatencies = new();
        private const long DEFAULT_START_WAIT_MS = 250;
        private const long MIN_START_WAIT_MS = 150;
        private const long MAX_START_WAIT_MS = 700;

        // Phase 1 ceiling: how long to let a press prove itself before assuming it did not
        // take and going back to the rules. This is input-registration latency (a few frames
        // plus the action appearing in Actor.Action), not animation length. It used to be
        // 100 ms and was spent unconditionally after every single cast, which capped the
        // rotation at ~9 actions/second on skills whose CanUse never dropped.
        private const long ANIMATION_START_WAIT_MS = 40;

        // Phase 2 ceiling: waiting for an observed animation to finish. Sized to cover one
        // slow cast, not a run of auto-repeats; past this the rotation is handed back so a
        // higher-priority rule can preempt. Raise it if a genuinely slow skill is being cut
        // off mid-animation, lower it for snappier priority switching.
        private const long CAST_ANIMATION_MAX_MS = 400;

        // Shortest time a cast is held before an early finish (Combat > Early Cast End) may end it.
        private const long MIN_CAST_HOLD_MS = 60;

        // Combat > Use Real Cast Time: the cast wait is the skill's own attack/cast time plus this
        // margin, never below CAST_ANIMATION_MAX_MS and never above REAL_CAST_MAX_MS.
        private const long REAL_CAST_MARGIN_MS = 80;
        private const long REAL_CAST_MAX_MS = 1500;

        // Combat > Wait For Dodge Roll: longest wait for a roll to end before pressing anyway.
        private const long DODGE_WAIT_MAX_MS = 1000;
        private const long ROLL_TAIL_AFTER_MS = 120;     // a little after the locked half, so the press is not lost
        private const long ROLL_TAIL_START_MS = 400;     // longest wait for a skill pressed in the second half
        private const float SPRINT_FROM_WALK_S = 1.2f;   // shorter walks are faster without the roll a sprint starts with
        private long _dodgeWaitSinceMs;

        // Pause after a press before the approach walk may start (lets the press register).
        private const long WALK_AFTER_PRESS_MS = 250;

        // Both phases are bounded above, so the longest a cast can hold the rotation is
        // CAST_ANIMATION_MAX_MS. There is deliberately no separate wedge timeout any more -
        // the old one existed because gating on CanUse could park the routine indefinitely,
        // and nothing here can do that.

        // Active rules for the current tick, built once in GetTarget() and reused by
        // ExecuteCombatTick(). Sorted by descending priority at build time.
        private readonly List<SkillRule> _activeRules = new();
        // The Can Interrupt subset of _activeRules, same order. Evaluated while a cast is running.
        private readonly List<SkillRule> _interruptRules = new();

        // Reused across candidates during the targeting weight pass so the bonus lambda
        // does not allocate a RuleState per entity per tick.
        private RuleState _bonusState;

        // The skill name whose key is currently held down.
        // When the same skill wins two consecutive ticks, we skip ReleaseAllSkills()
        // so channeling skills are never interrupted by the tick cycle.
        private string _heldSkill;

        // Channel animations that keep running for a moment after their key is released. Oil Barrage
        // is "ElectricSpit": the pulse in progress still fires, and it fires at wherever the cursor is
        // by then. Moving the cursor to the next skill's target straight away sent that last pulse to
        // a different zone, so after releasing such a channel the routine does nothing until the
        // animation is over (or WIND_DOWN_MAX_MS passes).
        private static readonly string[] ChannelActions = { "ElectricSpit" };
        private const long WIND_DOWN_MAX_MS = 2000;
        private long _windDownUntilMs;

        // After a ReleaseAtAnimationStage release, the strike is still playing out. The routine
        // waits for the animation to end (or this long) before pressing anything else.
        private const long RELEASE_FOLLOW_THROUGH_MAX_MS = 1000;
        private long _releaseWaitUntilMs;

        // True while a ReleaseAtAnimationStage skill is charging toward its release stage.
        private bool _heldCharging;

        // True while the approach walk is running, for the recorder (walk_start / walk_end).
        private bool _walking;

        // Priority of the rule that pressed the skill now casting or held. An interrupt must
        // come from a strictly higher-priority rule.
        private int _pressPriority = int.MinValue;
        private SkillRule _pressRule;

        // While a timing-window skill charges, the rule loop is skipped, so the cursor would stay
        // where it was at the press and the strike would land where the monster used to be.
        // Follow the locked aim (or the current target if that one is gone) every tick instead.
        private void KeepCursorOnHeldAim()
        {
            try
            {
                if (_pressRule?.NoAim.Value == true) return;
                var aim = _lockAim != null && IsAimUsable(_lockAim) ? _lockAim : _combatContext?.LogicalTarget;
                if (aim == null) return;
                var screen = GameController.IngameState.Camera.WorldToScreen(aim.Pos);
                if (screen == Vector2.Zero) return;
                var pos = _pressRule != null ? ApplyAimOffset(screen, _pressRule) : screen;
                MoveCursor(pos + AimSpread(aim, CombatAgent.Instance.Settings.Combat.CombatRange.Value));
            }
            catch { }
        }

        // Releases the held key when the held skill's rule has ReleaseAtAnimationStage set and the
        // player's animation stage has reached it. Returns true when it released.
        private bool TryReleaseAtAnimationStage(global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            _heldCharging = false;
            if (_heldSkill == null || _activeRules == null) return false;
            int releaseStage = 0;
            string releaseBuff = null;
            foreach (var r in _activeRules)
            {
                if (!r.Enabled.Value) continue;
                bool byBuff = r.ReleaseAtBuffCharges.Value > 0 && !string.IsNullOrWhiteSpace(r.ReleaseBuff.Value);
                if (!byBuff && r.ReleaseAtAnimationStage.Value <= 0) continue;
                if (!r.GetSkillNames().Contains(_heldSkill)) continue;
                if (byBuff) { releaseStage = r.ReleaseAtBuffCharges.Value; releaseBuff = r.ReleaseBuff.Value.Trim(); }
                else releaseStage = r.ReleaseAtAnimationStage.Value;
                break;
            }
            if (releaseStage <= 0) return false;

            if (releaseBuff != null)
            {
                // Channels (Volcano): the buff only exists while channelling, so mid-ability is
                // enough to know it belongs to the held skill.
                int charges = PlayerBuffCharges(releaseBuff);
                if (recorder?.Active == true && charges != _lastLoggedAnimStage)
                {
                    _lastLoggedAnimStage = charges;
                    recorder.Event("buff_charges", new { skill = _heldSkill, buff = releaseBuff, charges, releaseStage });
                }
                if (charges < releaseStage)
                {
                    _heldCharging = IsPlayerUsingAbility();
                    return false;
                }
                if (!IsPlayerUsingAbility()) return false;
                _lastLoggedAnimStage = -1;
                SkillHandler.ReleaseAllSkills();
                recorder?.Event("release_at_buff", new { skill = _heldSkill, buff = releaseBuff, charges, releaseStage });
                _heldSkill = null;
                _activeCastSkill = null;
                _animationStarted = false;
                _releaseWaitUntilMs = Environment.TickCount64 + RELEASE_FOLLOW_THROUGH_MAX_MS;
                return true;
            }

            int stage = PlayerAnimationStage();
            if (recorder?.Active == true && stage != _lastLoggedAnimStage)
            {
                _lastLoggedAnimStage = stage;
                recorder.Event("anim_stage", new { skill = _heldSkill, stage, releaseStage, detail = AnimationDebug() });
            }
            // The stage can still be high from the previous attack: only release once the
            // actor's current action really is the held skill ("PerfectStrike 38272").
            bool ownAction = CurrentActionIs(_heldSkill);
            if (stage < releaseStage)
            {
                // Charging toward the window: nothing but a higher-priority Can Interrupt rule
                // may cut it (see castBusy in ExecuteCombatTick).
                _heldCharging = ownAction;
                return false;
            }
            if (!ownAction) return false;
            _lastLoggedAnimStage = -1;

            SkillHandler.ReleaseAllSkills();
            recorder?.Event("release_at_stage", new { skill = _heldSkill, stage, releaseStage });
            _heldSkill = null;
            _activeCastSkill = null;
            _animationStarted = false;
            _releaseWaitUntilMs = Environment.TickCount64 + RELEASE_FOLLOW_THROUGH_MAX_MS;
            return true;
        }

        // The player's AnimationController.CurrentAnimationStage, read the same way ReAgent's
        // State.AnimationStage is (no UsingAbility gate). 0 when unreadable.
        private int PlayerBuffCharges(string buffName)
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                return buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName)?.BuffCharges ?? 0;
            }
            catch { return 0; }
        }

        private int _lastLoggedAnimStage = -1;
        private int PlayerAnimationStage()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return 0;
                return actor.AnimationController?.CurrentAnimationStage ?? 0;
            }
            catch { return 0; }
        }

        // True when the actor is mid-ability and its action type names this skill. The action
        // type drops the "Player" suffix (PerfectStrikePlayer -> "PerfectStrike 38272").
        private bool CurrentActionIs(string skillName)
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return false;
                if (!actor.Action.HasFlag(ActionFlags.UsingAbility)) return false;
                var type = actor.CurrentAction?.ActionType.ToString();
                if (string.IsNullOrEmpty(type)) return false;
                var bare = skillName.EndsWith("Player", StringComparison.Ordinal) ? skillName[..^6] : skillName;
                return type.IndexOf(bare, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        // Recorder-only snapshot of the animation state, to see what a timing-window skill does.
        private object AnimationDebug()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return null;
                var ac = actor.AnimationController;
                return new
                {
                    action = actor.Action.ToString(),
                    actionType = actor.CurrentAction?.ActionType.ToString(),
                    progress = ac == null ? -1f : MathF.Round(ac.AnimationProgress, 3),
                    raw = ac == null ? -1f : MathF.Round(ac.RawAnimationProgress, 3),
                    maxRaw = ac == null ? -1f : MathF.Round(ac.MaxRawAnimationProgress, 3),
                };
            }
            catch { return null; }
        }

        // Sticky target: hold the last valid entity for up to TARGET_GRACE_MS so that
        // brief entity-state flickers (IsAlive/IsTargetable between attacks) don't drop
        // combat and trigger EndCombat() between consecutive casts.
        private Entity _lastKnownTarget;
        private long _lastKnownTargetMs;
        private const long TARGET_GRACE_MS = 300;

        public RuleBasedRoutine(GameController gameController)
            : base("RuleBasedRoutine", gameController)
        {
            _lineOfSight = new LineOfSight(gameController);
            _avoider = new DangerAvoider(gameController);
            var entityScanner = new EntityScanner(gameController, _lineOfSight);
            var priorityCalculator = new PriorityCalculator(gameController);

            _targetSelector = new TargetSelector(
                gameController, entityScanner, priorityCalculator, _lineOfSight);
            _targetSelector.Configure();

            var profilesDir = Path.Combine(CombatAgent.PluginDirectory, "Profiles");

            _profileManager = new ProfileManager(profilesDir);
            _contextBuilder = new CombatContextBuilder(gameController, _targetSelector);
            _ruleEvaluator = new RuleEvaluator();

            // Subscribed once here, not in InitializeSkills(). InitializeSkills runs on
            // every area change, so subscribing there stacked a new handler per zone and
            // every later profile selection replayed ForceSave + LoadProfile once per
            // accumulated handler - synchronous disk I/O on the render thread.
            var rules = CombatAgent.Instance?.Settings?.Rules;
            if (rules != null)
                rules.ActiveProfile.OnValueSelected += OnProfileSelected;
            if (rules != null)
                rules.ReloadProfile.OnPressed += OnReloadProfile;

            EventBus.Instance.Subscribe<RenderEvent>(HandleRender);
        }

        protected override void InitializeSkills()
        {
            try
            {
                SkillHandler.Initialize("routine start / area change");
                RefreshProfileList();

                var rules = CombatAgent.Instance?.Settings?.Rules;
                if (rules != null)
                {
                    // OnValueSelected is wired up in the constructor - see the note there.

                    // Load whatever profile is already selected
                    if (!string.IsNullOrEmpty(rules.ActiveProfile.Value))
                        LoadProfile(rules.ActiveProfile.Value);
                }

                StateCoordinator.SetState(Core.Combat.State.RoutineState.Idle);
            }
            catch (Exception ex)
            {
                LogError($"InitializeSkills: {ex.Message}");
                StateCoordinator.SetError(ex);
            }
        }

        private void OnProfileSelected(string profileName)
        {
            if (!string.IsNullOrEmpty(_loadedProfileName))
                ForceSave();
            LoadProfile(profileName);
        }

        // Reload without saving first, so a profile edited on disk can be pulled in. The dropdown
        // path (OnProfileSelected) saves the menu over the file before loading, which would
        // overwrite exactly the edits being loaded. Also rescans the folder so profile files
        // added since the last area change show up in the dropdown.
        private void OnReloadProfile()
        {
            RefreshProfileList();
            var name = CombatAgent.Instance?.Settings?.Rules?.ActiveProfile?.Value;
            if (!string.IsNullOrEmpty(name))
                LoadProfile(name);
        }

        private void LoadProfile(string name)
        {
            var ruleGroups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (ruleGroups == null || string.IsNullOrEmpty(name)) return;
            _lastSavedJson = _profileManager.Load(name, ruleGroups);
            _loadedProfileName = name;
            _diskChangeLogged = false;
            _lastAutoSaveMs = Environment.TickCount64;
        }

        protected override EntityInfo GetTarget()
        {
            AutoSaveIfChanged();

            var skills = SkillHandler.GetAllSkills();

            // Built once per tick. This used to run twice - again inside
            // ExecuteCombatTick - allocating two LINQ lists per tick.
            RebuildActiveRules();

            _combatContext = _contextBuilder.Build(skills);
            if (_combatContext == null) return null;

            var hasBonusRule = false;
            foreach (var rule in _activeRules)
            {
                if (rule.TargetWeightBonus.Value > 0f) { hasBonusRule = true; break; }
            }

            if (hasBonusRule)
            {
                var rules = _activeRules;
                _bonusState = new RuleState(_combatContext);
                var state = _bonusState;

                _targetSelector.SetRuleWeightBonus(candidate =>
                {
                    float bonus = 0f;
                    state.SetTargetOverride(candidate);
                    foreach (var rule in rules)
                    {
                        if (rule.TargetWeightBonus.Value <= 0f) continue;
                        if (rule.TryEvaluate(state, out bool met) && met)
                            bonus += rule.TargetWeightBonus.Value;
                    }
                    return bonus;
                });
            }

            _targetSelector.Update();
            _targetSelector.SetRuleWeightBonus(null);

            _combatContext.LogicalTarget = _targetSelector.GetCurrentTarget();

            // Sticky-target grace period: if the selector just dropped the target due to a
            // brief entity-state flicker (common between attack animations), keep the last
            // known entity for TARGET_GRACE_MS so EndCombat() isn't triggered mid-rotation.
            if (_combatContext.LogicalTarget == null && _lastKnownTarget != null)
            {
                if (Environment.TickCount64 - _lastKnownTargetMs < TARGET_GRACE_MS)
                {
                    try
                    {
                        if (_lastKnownTarget.IsValid && _lastKnownTarget.IsAlive)
                            _combatContext.LogicalTarget = _lastKnownTarget;
                    }
                    catch { }
                }
            }

            if (_combatContext.LogicalTarget != null)
            {
                _lastKnownTarget = _combatContext.LogicalTarget;
                _lastKnownTargetMs = Environment.TickCount64;
            }

            return _combatContext.LogicalTarget != null
                ? new EntityInfo(_combatContext.LogicalTarget, GameController)
                : null;
        }

        protected override void ExecuteCombatTick()
        {
            var recorder = CombatAgent.Instance?.Recorder;
            ChargeTracker.Tick(GameController?.Player);
            UpdatePendingCast(recorder);
            if (CurrentTarget == null || _combatContext == null)
            {
                if (recorder?.Active == true) recorder.LogIdle(_combatContext, "no_target", null);
                SkillHandler.ReleaseAllSkills();
                _activeCastSkill = null;
                _animationStarted = false;
                _heldSkill = null;
                return;
            }

            // Timing-window hold skills (Perfect Strike): release the key the moment the animation
            // reaches the rule's ReleaseAtAnimationStage. Checked before the cast gate below, which
            // would otherwise sit on the held key for up to CAST_ANIMATION_MAX_MS.
            if (TryReleaseAtAnimationStage(recorder))
                return;
            if (_releaseWaitUntilMs != 0)
            {
                // Let the released strike finish instead of cutting it with the next press.
                if (Environment.TickCount64 < _releaseWaitUntilMs && IsPlayerUsingAbility())
                    return;
                _releaseWaitUntilMs = 0;
            }

            // A cast is only allowed to hold the rotation up while it is genuinely still
            // going. Once it is done - or once it turns out the press never took - control
            // falls straight through to the rules below.
            // While busy, only Can Interrupt rules are looked at (Boneshatter on a primed monster
            // should not wait for the current attack to finish).
            // A timing-window skill that is still charging counts as busy too, so a
            // higher-priority ordinary rule (e.g. a totem) does not cut the charge short.
            bool castBusy = (_activeCastSkill != null && !IsFreeToCast()) || _heldCharging;
            if (_heldCharging) KeepCursorOnHeldAim();
            if (castBusy && _interruptRules.Count == 0)
                return;

            // A released channel is still finishing its last pulse: leave the cursor where it is.
            if (_windDownUntilMs != 0)
            {
                if (Environment.TickCount64 < _windDownUntilMs && PlayerChannelAction() != null)
                    return;
                _windDownUntilMs = 0;
            }

            var customModes = CombatAgent.Instance?.Settings?.Rules?.CustomTargetModes?.Content;
            _ruleEvaluator.HeldSkill = _heldSkill;
            _ruleEvaluator.HeldSkillActive = _heldSkill != null && IsPlayerUsingAbility();
            _ruleEvaluator.Trace = recorder?.Active == true ? new List<string>() : null;
            var result = _ruleEvaluator.Evaluate(_combatContext, castBusy ? _interruptRules : _activeRules,
                SkillHandler.GetAllSkills(), customModes);
            var trace = _ruleEvaluator.Trace;
            _ruleEvaluator.Trace = null;

            if (castBusy)
            {
                // Nothing to interrupt with, the interrupter is the skill already running, or it
                // ranks below the rule that pressed that skill (Boneshatter must not cut the
                // Infernal Cry that is meant to come before it).
                var busySkill = _activeCastSkill ?? _heldSkill;
                if (result == null || result.Value.skillName == busySkill
                    || result.Value.rule.Priority.Value <= _pressPriority)
                    return;
                recorder?.Event("interrupt", new { interrupted = busySkill, by = result.Value.skillName,
                    byPriority = result.Value.rule.Priority.Value, interruptedPriority = _pressPriority });
                _heldCharging = false;
            }

            if (result != null && _walking)
            {
                _walking = false;
                NoteFireDistance(result.Value.skillName);
                recorder?.Event("walk_end", new { reason = "rule", skill = result.Value.skillName });
            }

            var nextSkill = result?.skillName;

            // The decision is "this skill on this monster", and the monster is fixed HERE, before the
            // cursor moves or any key goes down. See ResolveLockedAim.
            Entity aim = null;
            if (result != null)
            {
                aim = ResolveLockedAim(result.Value, recorder);

                // A press that has not started yet will fire at wherever the cursor is when it
                // does start. Do not send the cursor to a different monster until it has.
                if (HasQueuedCastElsewhere(aim, recorder))
                    return;
            }

            // Only release held keys when switching to a different skill (or no skill).
            // Keeping the same key held across ticks lets channeling skills run uninterrupted.
            if (nextSkill != _heldSkill)
            {
                bool wasChannelling = _heldSkill != null && PlayerChannelAction() != null;
                SkillHandler.ReleaseAllSkills();
                _heldSkill = null;
                if (wasChannelling)
                {
                    _windDownUntilMs = Environment.TickCount64 + WIND_DOWN_MAX_MS;
                    recorder?.Event("channel_wind_down", new { releasedFor = nextSkill });
                    return;
                }
            }

            if (result == null)
            {
                _lockSkill = null; _lockAim = null;
                if (recorder?.Active == true) recorder.LogIdle(_combatContext, "no_rule_matched", trace);
                WalkTowardTarget();
                return;
            }

            // No Aim skills (self buffs, novas) are pressed wherever the cursor happens to be.
            bool noAim = result.Value.rule.NoAim.Value;
            var screenPos = noAim ? ExileCore2.Input.MousePosition : Vector2.Zero;
            if (!noAim)
            {
                var aimScreenPos = GameController.IngameState.Camera.WorldToScreen(aim.Pos);
                if (aimScreenPos == Vector2.Zero) return;

                if (result.Value.rule.TargetMode.Value == nameof(TargetMode.BetweenFrozenAndElite))
                {
                    var elite = _combatContext.NearestElite(aim);
                    var eliteScreenPos = elite == null ? Vector2.Zero : GameController.IngameState.Camera.WorldToScreen(elite.Pos);
                    if (eliteScreenPos == Vector2.Zero) return;
                    aimScreenPos = (aimScreenPos + eliteScreenPos) / 2f;
                }

                float tolerance = CombatAgent.Instance.Settings.Combat.CombatRange.Value;
                screenPos = ApplyAimOffset(aimScreenPos, result.Value.rule) + AimSpread(aim, tolerance);

                MoveCursor(screenPos);

                if (!IsCursorAt(screenPos, tolerance)) return;
            }

            var skillName = result.Value.skillName;
            var skill = SkillHandler.GetAllSkills().FirstOrDefault(s => s.Name == skillName);
            if (skill == null) return;
            if (skill.UseClick && HumanLikeMouse && SkillHandler.IsTapPending(skillName)) return;

            // The key is already down when the same skill wins again, i.e. a channel (or any held
            // skill) that is simply still going. That is not a new cast: recording it would keep
            // RecentlyCast() true for as long as the channel runs, and any rule guarded by
            // !RecentlyCast would drop out and let a lower-priority skill cut the channel.
            // Click-mode skills are re-pressed every tick, so each of those is a real cast.
            bool continuing = _heldSkill == skillName && !skill.UseClick;

            // A press during a dodge roll is lost or queued behind it: end any sprint and wait for
            // the roll to finish (at most DODGE_WAIT_MAX_MS, in case the roll cannot be read).
            if (CombatAgent.Instance.Settings.Combat.WaitForDodgeRoll.Value && RollStillLocks())
            {
                SkillHandler.StopSprint("cast");
                long nowMs = Environment.TickCount64;
                if (_dodgeWaitSinceMs == 0)
                {
                    _dodgeWaitSinceMs = nowMs;
                    recorder?.Event("wait_dodge", new { skill = skillName });
                }
                if (nowMs - _dodgeWaitSinceMs < DODGE_WAIT_MAX_MS) return;
            }
            _dodgeWaitSinceMs = 0;

            // A skill that no roll can cut short is not started right before an attack lands (Settings > Dodge).
            if (!continuing && _avoider.ShouldWait(skillName, CastMaxMs(skillName), aim.GridPos))
            {
                if (_holdLogged != skillName) recorder?.Event("hold_skill", new { skill = skillName });
                _holdLogged = skillName;
                return;
            }
            _holdLogged = null;

            CombatRenderer.LastSkillUsed = skillName;
            SkillMonitor.TrackUse(skill);
            // Never press a skill with the sprint key still down.
            SkillHandler.StopSprint("cast");
            SkillHandler.UseSkill(skillName);
            if (!continuing)
            {
                _avoider.Pressed(skillName);
                var pc = new PendingCast
                {
                    Skill = skillName,
                    Aim = aim,
                    PressMs = Environment.TickCount64,
                    BaseStage = ActorSkillReader.MaxStage(GameController?.Player, skillName),
                    ActingAtPress = IsPlayerUsingAbility(),
                    Token = _combatContext?.CastTracker?.Record(aim, skillName),
                    ChargeSpent = ChargeTracker.Spend(GameController?.Player, skillName),
                };
                _pending.Add(pc);
                if (_pending.Count > 8) _pending.RemoveAt(0);
                if (recorder?.Active == true)
                    recorder.Event("press", new
                    {
                        skill = skillName,
                        cursorPx = MathF.Round(Vector2.Distance(ExileCore2.Input.MousePosition, screenPos), 1),
                        aimDist = MathF.Round(Vector2.Distance(GameController.Player.GridPos, aim.GridPos), 1),
                        acting = pc.ActingAtPress,
                        baseStage = pc.BaseStage,
                        waitMs = StartWaitMs(skillName),
                        castMaxMs = CastMaxMs(skillName),
                        reach = SkillReachInfo(skillName),
                    });
            }
            if (recorder?.Active == true)
            {
                var rr = result.Value.rule;
                recorder.LogDecision(_combatContext, skillName, rr.Priority.Value, rr.Condition.Value,
                    rr.TargetMode.Value, aim, continuing, trace);
            }
            _heldSkill = skillName;
            _activeCastSkill = skillName;
            _pressPriority = result.Value.rule.Priority.Value;
            _pressRule = result.Value.rule;
            _animationStarted = false;
            _pressTimestamp = Environment.TickCount64;
        }

        // No rule can fire and a target is still far away (usually out of its skills' range): walk
        // toward it until it is within Approach Stop Distance. Never during a cast, and not in the
        // moment just after a press. The Move key is released by the next skill press, and the cursor
        // is only moved while walking.
        // Dodge (Settings > Dodge): walking out of dangerous ground and rolling out of attacks come
        // before the rules. When it acts, any held skill key has been released, so the cast state
        // is cleared to match.
        protected override bool PreTick()
        {
            bool took;
            try
            {
                took = _avoider.Tick(p => MoveCursor(p), (p, tol) => IsCursorAt(p, tol), SkillHandler,
                    CombatAgent.Instance?.Recorder, PlayerIsDodgeRolling);
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[CombatAgent] dodge failed: {ex.Message}");
                return false;
            }
            if (!took) return false;
            _heldSkill = null;
            _activeCastSkill = null;
            _animationStarted = false;
            _heldCharging = false;
            if (_walking)
            {
                _walking = false;
                CombatAgent.Instance?.Recorder?.Event("walk_end", new { reason = "dodge" });
            }
            return true;
        }

        // ---- Ways around walls (Settings > Targeting > Walk Around Walls) ----

        private const float PATH_MAX = 300f;            // longest way, grid units of walking
        private const float PATH_AHEAD = 45f;           // the cursor goes at most this far ahead
        private const long PATH_EVERY_MS = 250;
        private const long PATH_STUCK_MS = 1500;        // no progress for this long: a closed door or similar ...
        private const long PATH_SKIP_MS = 8000;         // ... so leave that monster alone for a while
        private const float PATH_KEEP = 30f;            // another monster has to be this much closer to change over
        private readonly PathFinder _paths = new();
        private readonly Dictionary<uint, long> _pathSkip = new();
        private long _pathMs, _pathProgressMs, _guideMs;
        private Vector2 _pathNext, _pathProgressAt;
        private float _pathLength;
        private uint _pathTarget;
        private bool _pathOk;

        // The next point of the way, or the goal itself when the straight line is free (or no way is known).
        private Vector2 WayTo(Vector2 from, Vector2 goal)
        {
            if (CombatAgent.Instance?.Settings?.Targeting?.WalkAroundWalls?.Value != true) return goal;
            var map = _avoider.PathingMap();
            if (map == null || PathFinder.StraightFree(map, from, goal)) { _wayOk = false; return goal; }
            long now = Environment.TickCount64;
            if (now - _wayMs >= PATH_EVERY_MS || Vector2.Distance(goal, _wayGoal) > 10f)
            {
                _wayMs = now;
                _wayGoal = goal;
                _paths.Search(map, from, PATH_MAX);
                _wayOk = _paths.TryNext(from, goal, PATH_AHEAD, out _wayNext);
            }
            return _wayOk ? _wayNext : goal;
        }

        private long _wayMs;
        private bool _wayOk;
        private Vector2 _wayGoal, _wayNext;

        // Nothing in sight: the way to the monster behind a wall that is the shortest walk away.
        protected override bool TryGuide(out Vector2 screen, out bool far)
        {
            screen = default;
            far = false;
            var player = GameController?.Player;
            var blocked = _targetSelector.Blocked;
            if (player == null || blocked.Count == 0)
            {
                EndPath("none_left");
                return false;
            }

            var p = player.GridPos;
            long now = Environment.TickCount64;
            if (now - _pathMs >= PATH_EVERY_MS)
            {
                _pathMs = now;
                var map = _avoider.PathingMap();
                if (map == null) return false;
                _paths.Search(map, p, PATH_MAX);

                Entity best = null;
                float bestScore = float.MaxValue, bestLength = 0f;
                foreach (var e in blocked)
                {
                    if (_pathSkip.TryGetValue(e.Id, out long until) && now < until) continue;
                    if (!_paths.TryLength(e.GridPos, out float length)) continue;
                    float score = length - (e.Id == _pathTarget ? PATH_KEEP : 0f);
                    if (score >= bestScore) continue;
                    best = e;
                    bestScore = score;
                    bestLength = length;
                }
                _pathOk = best != null && _paths.TryNext(p, best.GridPos, PATH_AHEAD, out _pathNext);
                if (_pathOk)
                {
                    if (best.Id != _pathTarget)
                    {
                        _pathTarget = best.Id;
                        _pathProgressAt = p;
                        _pathProgressMs = now;
                        CombatAgent.Instance?.Recorder?.Event("path_start", new
                        {
                            way = MathF.Round(bestLength), direct = MathF.Round(Vector2.Distance(p, best.GridPos)),
                        });
                    }
                    _pathLength = bestLength;
                }
            }
            if (!_pathOk)
            {
                EndPath("no_way");
                return false;
            }

            // Paused in between (key released, dodged, fought): start timing anew.
            if (now - _guideMs > 400) { _pathProgressAt = p; _pathProgressMs = now; }
            _guideMs = now;

            // Not getting anywhere: something is in the way that the map does not know.
            if (Vector2.Distance(p, _pathProgressAt) > 8f)
            {
                _pathProgressAt = p;
                _pathProgressMs = now;
            }
            else if (now - _pathProgressMs > PATH_STUCK_MS)
            {
                if (_pathSkip.Count > 200) _pathSkip.Clear();
                _pathSkip[_pathTarget] = now + PATH_SKIP_MS;
                EndPath("stuck");
                return false;
            }

            var to = _avoider.SteerAround(p, _pathNext);
            screen = DangerAvoider.ToScreen(GameController, to, player);
            if (screen == Vector2.Zero) return false;
            far = _pathLength >= _avoider.WalkSpeed * SPRINT_FROM_WALK_S && !_avoider.HitAhead(p, _pathNext);
            return true;
        }

        private void EndPath(string why)
        {
            if (_pathTarget == 0) return;
            _pathTarget = 0;
            _pathOk = false;
            CombatAgent.Instance?.Recorder?.Event("path_end", new { reason = why });
        }

        // Which skills fire first after a walk, and from how far (melee near, ranged far).
        private readonly Queue<(string skill, float dist)> _fireDistances = new();

        private void NoteFireDistance(string skill)
        {
            var target = _combatContext?.LogicalTarget;
            var player = GameController?.Player;
            if (target == null || player == null) return;
            _fireDistances.Enqueue((skill, Vector2.Distance(player.GridPos, target.GridPos)));
            while (_fireDistances.Count > 12) _fireDistances.Dequeue();
        }

        // The usual distance of the one that reaches farthest, of those used at least twice lately.
        private float FireDistance(float start)
        {
            foreach (var g in _fireDistances.GroupBy(x => x.skill))
            {
                var d = g.Select(x => x.dist).OrderBy(x => x).ToList();
                if (d.Count >= 2) start = Math.Max(start, d[(d.Count - 1) / 2]);
            }
            return start;
        }

        private void WalkTowardTarget()
        {
            var combat = CombatAgent.Instance?.Settings?.Combat;
            if (combat == null || !combat.ApproachTarget.Value) return;
            if (IsPlayerUsingAbility()) return;
            if (Environment.TickCount64 - _pressTimestamp < WALK_AFTER_PRESS_MS) return;

            var target = _combatContext?.LogicalTarget;
            var player = GameController?.Player;
            if (target == null || player == null) return;
            var recorder = CombatAgent.Instance?.Recorder;
            float dist = Vector2.Distance(player.GridPos, target.GridPos);
            if (dist <= combat.ApproachStopDistance.Value)
            {
                if (_walking)
                {
                    _walking = false;
                    recorder?.Event("walk_end", new { reason = "in_range", dist = MathF.Round(dist, 1) });
                }
                SkillHandler.StopSprint("in_range");
                return;
            }

            // Visible, but not to be reached in a straight line (a pit, a ledge): walk around it.
            var goal = WayTo(player.GridPos, target.GridPos);
            // Steer around dangerous ground on the way (Settings > Dodge > Steer Around Ground).
            var walkTo = _avoider.SteerAround(player.GridPos, goal);
            var screen = walkTo == target.GridPos
                ? GameController.IngameState.Camera.WorldToScreen(target.Pos)
                : DangerAvoider.ToScreen(GameController, walkTo, player);
            if (screen == Vector2.Zero) return;
            if (!_walking)
            {
                _walking = true;
                recorder?.Event("walk_start", new { dist = MathF.Round(dist, 1), stopAt = combat.ApproachStopDistance.Value });
            }
            MoveCursor(screen);
            SkillHandler.UseSkill("Move", true);
            // Long approach: sprint, if it gets there sooner. Every sprint starts with a dodge roll of almost a
            // second, so this depends on the walking speed and on how close the skills have to get.
            // Never into an attack: a hit can knock a sprinting character down.
            if (_avoider.HitAhead(player.GridPos, goal))
                SkillHandler.StopSprint("danger");
            else if (dist - FireDistance(combat.ApproachStopDistance.Value) >= _avoider.WalkSpeed * SPRINT_FROM_WALK_S)
                SkillHandler.Sprint("approach", dist);
        }

        // ---- Aim lock ----
        //
        // A decision is "skill X on monster Y". Y is locked the moment X is chosen - before the
        // cursor moves and before the key goes down - and stays Y for as long as X keeps being
        // chosen, even if the rule's target mode would pick another monster on a later tick
        // (nearest / most-neighbours / best-cluster orderings flip as monsters move). The lock
        // ends when a different skill wins, Y is no longer usable, or AIM_LOCK_MAX_MS passes.
        //
        // The debuff-aware combo modes re-validate their pick every tick (the monster has to
        // keep matching "has Essence Drain, no Contagion"), so they are exempt here and get a
        // sticky preference inside CombatContext instead.
        private string _lockSkill;
        private Entity _lockAim;
        private long _lockSinceMs;
        private string _lastHoldKey;
        private const long AIM_LOCK_MAX_MS = 3000;
        private const long QUEUED_AIM_HOLD_MS = 450;
        private const float QUEUED_AIM_MIN_SPLIT = 8f;   // grid units between the two aim points

        private Entity ResolveLockedAim(
            (SkillRule rule, Entity aimTarget, string skillName) decision,
            global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            var picked = decision.aimTarget;
            string skillName = decision.skillName;

            bool strict = Enum.TryParse<TargetMode>(decision.rule.TargetMode.Value, out var tm) && RuleEvaluator.IsStrictMode(tm);
            if (strict)
            {
                _lockSkill = null; _lockAim = null;
                return picked;
            }

            long now = Environment.TickCount64;
            bool lockHolds = _lockSkill == skillName && _lockAim != null
                             && now - _lockSinceMs < AIM_LOCK_MAX_MS && IsAimUsable(_lockAim);
            if (lockHolds)
            {
                if (_lockAim.Address != picked.Address && recorder?.Active == true)
                    recorder.Event("aim_locked", new { skill = skillName, keptPos = _lockAim.GridPos, wouldHavePos = picked.GridPos });
                return _lockAim;
            }

            _lockSkill = skillName;
            _lockAim = picked;
            _lockSinceMs = now;
            return picked;
        }

        private bool IsAimUsable(Entity e)
        {
            try
            {
                var player = GameController?.Player;
                return e != null && e.IsValid && e.IsAlive && e.IsTargetable && player != null
                       && Vector2.Distance(player.GridPos, e.GridPos) <= 80f;
            }
            catch { return false; }
        }

        // True when an earlier press is still waiting to start and was aimed at a clearly
        // different spot. The game runs a queued press at the cursor position of the moment it
        // starts, so moving the cursor now would send that cast to the new monster.
        private bool HasQueuedCastElsewhere(Entity aim, global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (aim == null || _pending.Count == 0) return false;
            long now = Environment.TickCount64;
            foreach (var p in _pending)
            {
                if (now - p.PressMs >= QUEUED_AIM_HOLD_MS || p.Aim == null) continue;
                try
                {
                    if (p.Aim.Address == aim.Address) continue;
                    if (Vector2.Distance(p.Aim.GridPos, aim.GridPos) <= QUEUED_AIM_MIN_SPLIT) continue;
                }
                catch { continue; }

                string key = p.Skill + "@" + p.PressMs;
                if (recorder?.Active == true && key != _lastHoldKey)
                    recorder.Event("cursor_hold", new { waitingSkill = p.Skill, ageMs = now - p.PressMs });
                _lastHoldKey = key;
                return true;
            }
            return false;
        }

        // Per-skill grace period for a press to turn into a cast: 125% of the 75th-percentile
        // start latency seen so far, within sane bounds. The default applies until three starts
        // have been seen.
        // Outer limit for waiting on a cast animation. With Combat > Use Real Cast Time: the skill's
        // own attack or cast time from its stats plus REAL_CAST_MARGIN_MS (never below the old
        // fixed CAST_ANIMATION_MAX_MS). Without it, or when the time cannot be read: the fixed value.
        private long CastMaxMs(string skillName)
        {
            var combat = CombatAgent.Instance?.Settings?.Combat;
            if (combat == null || !combat.UseRealCastTime.Value || string.IsNullOrEmpty(skillName))
                return CAST_ANIMATION_MAX_MS;
            var player = GameController?.Player;
            int ms = 0;
            if (ActorSkillReader.TryGetStat(player, skillName, GameStat.AttackDurationMs, out var attackMs) && attackMs > 0)
                ms = attackMs;
            else if (ActorSkillReader.TryGetStat(player, skillName, GameStat.SpellCastDurationMs, out var castMs) && castMs > 0)
                ms = castMs;
            if (ms <= 0) return CAST_ANIMATION_MAX_MS;
            return Math.Clamp(ms + REAL_CAST_MARGIN_MS, CAST_ANIMATION_MAX_MS, REAL_CAST_MAX_MS);
        }

        // The skill's reach numbers from the game, for the recording (to check which one matches
        // where hits really land before anything is gated on them).
        private object SkillReachInfo(string skillName)
        {
            var player = GameController?.Player;
            int Get(GameStat s) => ActorSkillReader.TryGetStat(player, skillName, s, out var v) ? v : 0;
            return new
            {
                maxAttack = Get(GameStat.MainHandMaximumAttackDistance),
                weapon = Get(GameStat.VirtualMainHandTotalAttackDistance),
                melee = Get(GameStat.MeleeRange),
                radius = Get(GameStat.ActiveSkillAreaOfEffectRadius),
            };
        }

        // Walking on after a kill waits for this. A dodge roll is not waited for: a sprint starts with one.
        protected override bool MidSkill() => IsPlayerUsingAbility() && !PlayerIsDodgeRolling();

        // The first half of a dodge roll cannot be cut short. Its slow second half can: a skill pressed there
        // starts right away, which saves up to 0.2 s after every roll.
        private long _rollLockedMs;
        private bool RollStillLocks()
        {
            if (!PlayerIsDodgeRolling()) return false;
            long now = Environment.TickCount64;
            try
            {
                if (GameController.Player.TryGetComponent<Actor>(out var actor) && actor.Action.HasFlag(ActionFlags.DodgeRoll))
                    _rollLockedMs = now;
            }
            catch { }
            return now - _rollLockedMs < ROLL_TAIL_AFTER_MS;
        }

        // True while the player's current action is a dodge roll.
        private bool PlayerIsDodgeRolling()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return false;
                var name = actor.CurrentAction?.Skill?.InternalName;
                return name != null && name.IndexOf("dodge_roll", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private long StartWaitMs(string skillName)
        {
            if (skillName == null || !_startLatencies.TryGetValue(skillName, out var l) || l.Count < 3)
                return DEFAULT_START_WAIT_MS;
            var sorted = l.OrderBy(x => x).ToList();
            long p75 = sorted[(int)(sorted.Count * 0.75)];
            return Math.Clamp((long)(p75 * 1.25), MIN_START_WAIT_MS, MAX_START_WAIT_MS);
        }

        // Settles every pending press each tick: confirmed once the actor shows that skill's cast
        // began (however late), retracted from the cast tracker if it never does within
        // PENDING_CONFIRM_MS. Confirmed latencies feed StartWaitMs.
        private void UpdatePendingCast(global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (_pending.Count == 0) return;
            long now = Environment.TickCount64;
            var player = GameController?.Player;
            bool acting = IsPlayerUsingAbility();

            // Newest first: one cast confirms one press per skill. An older press of the same
            // skill was usually lost, and counting it would report e.g. two walls for one.
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var p = _pending[i];
                long waited = now - p.PressMs;

                // Stage must have risen above where it stood at the press: Orb of Storms sits above
                // stage 2 for as long as an orb is out, so "stage >= 3" alone would always pass.
                int stage = ActorSkillReader.MaxStage(player, p.Skill);
                if (p.AwaitingNextCast && (stage < 3 || !acting))
                {
                    p.AwaitingNextCast = false;
                    p.BaseStage = stage;
                    p.ActingAtPress = acting;
                }
                bool started = !p.AwaitingNextCast
                               && ((stage >= 3 && stage > p.BaseStage) || (!p.ActingAtPress && acting));

                if (started)
                {
                    if (!_startLatencies.TryGetValue(p.Skill, out var l))
                        _startLatencies[p.Skill] = l = new List<long>();
                    l.Add(waited);
                    if (l.Count > 12) l.RemoveAt(0);
                    if (recorder?.Active == true)
                        recorder.Event("cast_start", new { skill = p.Skill, latencyMs = waited, stage, actingAtPress = p.ActingAtPress });
                    _combatContext?.CastTracker?.Confirm(p.Token);
                    for (int j = 0; j < i; j++)
                        if (_pending[j].Skill == p.Skill) _pending[j].AwaitingNextCast = true;
                    _pending.RemoveAt(i);
                    continue;
                }

                if (waited > PENDING_CONFIRM_MS)
                {
                    // Long-stale entries (combat paused for a while) are just discarded; a recent
                    // one that never produced a cast is undone so it stops blocking its retry.
                    if (waited < 5000)
                    {
                        _combatContext?.CastTracker?.Retract(p.Token);
                        if (p.ChargeSpent) ChargeTracker.Refund(p.Skill);
                    }
                    if (recorder?.Active == true)
                        recorder.Event("cast_never_started", new
                        {
                            skill = p.Skill,
                            waitedMs = waited,
                            stage,
                            acting,
                            moving = IsPlayerMoving(),
                            actingAtPress = p.ActingAtPress,
                        });
                    _pending.RemoveAt(i);
                }
            }
        }

        private bool IsPlayerMoving()
        {
            try { return GameController?.Player != null && GameController.Player.TryGetComponent<Actor>(out var a) && a.isMoving; }
            catch { return false; }
        }

        // Advances the cast state machine and reports whether the routine may pick a skill
        // this tick. Clears _activeCastSkill on every path that returns true, so a caller
        // that gets true is free to evaluate the rules and press a key.
        //
        // Only ever consults the *player's* action state, never the cast skill's CanUse -
        // see the note on _activeCastSkill for why that distinction is the whole point.
        private bool IsFreeToCast()
        {
            var elapsed = Environment.TickCount64 - _pressTimestamp;
            // Pressed during the end of a dodge roll: the roll is not the cast, give the skill time to start.
            bool rollTail = PlayerIsDodgeRolling();
            if (!_animationStarted && rollTail && elapsed < ROLL_TAIL_START_MS) return false;
            var acting = !rollTail && IsPlayerUsingAbility();

            if (!_animationStarted)
            {
                // The press landed - hand the animation the rest of its time.
                if (acting)
                {
                    _animationStarted = true;
                    return false;
                }

                // Nothing happening yet. Give the keypress a few frames to register.
                if (elapsed < StartWaitMs(_activeCastSkill))
                    return false;

                // It never took (skill went on cooldown, target moved out of range, the
                // key was swallowed). Re-evaluate instead of sitting on it.
                _activeCastSkill = null;
                return true;
            }

            // Animation was observed to start; wait for it to end - but only for about as
            // long as one animation can plausibly take.
            //
            // The key stays held down between ticks (see _heldSkill), so the game
            // auto-repeats the skill and UsingAbility can stay set continuously for as long
            // as the rotation keeps picking it. Waiting on the flag alone would sit here for
            // the whole repeat streak and a higher-priority rule could not preempt. The
            // character is attacking the whole time, so that is not dead air - but it is a
            // stall in reaction time, and it is the same shape of mistake as gating on
            // CanUse was.
            if (acting && elapsed < CastMaxMs(_activeCastSkill))
            {
                // Finish early once the animation is far enough along (Combat > Early Cast End).
                // If the progress cannot be read, keep the full wait.
                var progress = PlayerAnimationProgress();
                bool doneEarly = progress >= 0f
                                 && progress >= CombatAgent.Instance.Settings.Combat.EarlyCastEndProgress.Value
                                 && elapsed >= MIN_CAST_HOLD_MS;
                if (!doneEarly) return false;
            }

            _activeCastSkill = null;
            _animationStarted = false;
            return true;
        }

        // True while the player is mid-ability. Failing closed (false) on any read problem
        // is deliberate: it degrades the whole machine to a flat ANIMATION_START_WAIT_MS
        // pause between casts rather than holding the rotation on a flag it cannot read.
        // The ChannelActions entry the player is currently performing, or null.
        private string PlayerChannelAction()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return null;
                if (!actor.Action.HasFlag(ActionFlags.UsingAbility)) return null;
                var type = actor.CurrentAction?.ActionType.ToString();
                if (type == null) return null;
                foreach (var name in ChannelActions)
                    if (type.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return name;
            }
            catch { }
            return null;
        }

        // The player's animation progress (0..1), or -1 when unreadable.
        private float PlayerAnimationProgress()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return -1f;
                var ac = actor.AnimationController;
                return ac == null ? -1f : ac.AnimationProgress;
            }
            catch { return -1f; }
        }

        private bool IsPlayerUsingAbility()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null) return false;
                if (!player.TryGetComponent<Actor>(out var actor)) return false;
                return actor.Action.HasFlag(ActionFlags.UsingAbility);
            }
            catch { return false; }
        }

        // Shifts the aim point along the player->target screen line for skills that should land
        // short of the target - thrown grenades, which travel past whatever the cursor sits on.
        // AimLerp picks a point on that line, AimPullback then steps back toward the player,
        // clamping at the player rather than overshooting past them.
        //
        // The convergence check in ExecuteCombatTick measures against the point returned here,
        // not against the target, so a large offset does not suppress its own cast.
        private Vector2 ApplyAimOffset(Vector2 targetScreenPos, SkillRule rule)
        {
            float lerp = rule.AimLerp.Value;
            float pullback = rule.AimPullback.Value;

            if (lerp >= 1f && pullback <= 0f) return targetScreenPos;

            var player = GameController.Player;
            if (player == null) return targetScreenPos;

            var playerScreenPos = GameController.IngameState.Camera.WorldToScreen(player.Pos);
            if (playerScreenPos == Vector2.Zero) return targetScreenPos;

            var pos = Vector2.Lerp(playerScreenPos, targetScreenPos, lerp);
            if (pullback <= 0f) return pos;

            var toPlayer = playerScreenPos - pos;
            float distToPlayer = toPlayer.Length();
            if (distToPlayer <= 0.01f) return pos;

            return pullback >= distToPlayer
                ? playerScreenPos
                : pos + (toPlayer / distToPlayer) * pullback;
        }

        // ---- profile management ----

        private void RefreshProfileList()
        {
            var rules = CombatAgent.Instance?.Settings?.Rules;
            if (rules == null) return;

            var names = _profileManager.GetProfileNames();
            rules.ActiveProfile.Values = names;

            if (!names.Contains(rules.ActiveProfile.Value))
                rules.ActiveProfile.Value = names.FirstOrDefault() ?? string.Empty;
        }

        private void AutoSaveIfChanged()
        {
            if (string.IsNullOrEmpty(_loadedProfileName)) return;
            if (Environment.TickCount64 - _lastAutoSaveMs < AUTO_SAVE_INTERVAL_MS) return;

            _lastAutoSaveMs = Environment.TickCount64;

            var ruleGroups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (ruleGroups == null) return;

            var current = _profileManager.Serialize(_loadedProfileName, ruleGroups);
            if (current == _lastSavedJson) return;
            if (DiskChangedSinceLoad()) return;

            _lastSavedJson = _profileManager.Save(_loadedProfileName, ruleGroups);
        }

        // True when the profile file no longer matches what was loaded or last written - i.e. it
        // was edited outside the menu. Saving then would silently overwrite that edit with the
        // (older) menu contents, on every auto-save, profile switch and plugin reload. So the
        // save is skipped; the "Reload Profile From Disk" button pulls the file in.
        private bool _diskChangeLogged;

        private bool DiskChangedSinceLoad()
        {
            if (string.IsNullOrEmpty(_loadedProfileName) || _lastSavedJson == null) return false;

            var disk = _profileManager.ReadRaw(_loadedProfileName);
            if (disk == null || disk == _lastSavedJson)
            {
                _diskChangeLogged = false;
                return false;
            }

            if (!_diskChangeLogged)
            {
                _diskChangeLogged = true;
                DebugWindow.LogMsg($"[RuleBasedRoutine] \"{_loadedProfileName}\" changed on disk; not overwriting it with the menu. Use Reload Profile From Disk to load it.");
            }
            return true;
        }

        private void ForceSave()
        {
            var ruleGroups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (ruleGroups == null || string.IsNullOrEmpty(_loadedProfileName)) return;
            if (DiskChangedSinceLoad()) return;
            _lastSavedJson = _profileManager.Save(_loadedProfileName, ruleGroups);
        }

        // ---- helpers ----

        // Rebuilds _activeRules for this tick, sorted by descending priority so that
        // RuleEvaluator does not have to sort on every evaluation.
        private void RebuildActiveRules()
        {
            _activeRules.Clear();

            var groups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (groups == null) return;

            foreach (var group in groups.Content)
            {
                if (!group.Enabled.Value) continue;

                var locationFilter = group.LocationFilter.Value;
                if (!string.IsNullOrEmpty(locationFilter) &&
                    _currentAreaName?.Contains(locationFilter, StringComparison.OrdinalIgnoreCase) != true)
                    continue;

                foreach (var rule in group.Rules.Content)
                {
                    if (rule.Enabled.Value) _activeRules.Add(rule);
                }
            }

            _activeRules.Sort((a, b) => b.Priority.Value.CompareTo(a.Priority.Value));

            _interruptRules.Clear();
            foreach (var rule in _activeRules)
                if (rule.CanInterrupt.Value) _interruptRules.Add(rule);
        }

        private void HandleRender(RenderEvent evt)
        {
            if (!CombatAgent.Instance.Settings.Render.EnableRendering) return;
            try { CombatRenderer.Render(evt.Graphics, CurrentTarget, StateCoordinator.CurrentState); }
            catch (Exception ex) { LogError($"Render: {ex.Message}"); }
        }

        protected override void HandleAreaChange(AreaChangeEvent evt)
        {
            ForceSave(); // flush any pending edits before base.HandleAreaChange reloads from disk
            _currentAreaName = evt?.NewArea?.Name;
            _targetSelector?.Clear();
            _contextBuilder.ClearCastHistory();
            _lastKnownTarget = null;
            _heldSkill = null;
            _activeCastSkill = null;
            _animationStarted = false;
            _activeRules.Clear();
            _interruptRules.Clear();
            StateCoordinator.Reset();
            _combatContext = null;
            base.HandleAreaChange(evt);
        }

        public override void Stop()
        {
            // Cast state is tick-local; leaving it set across a stop was another way for
            // the routine to come back wedged.
            _activeCastSkill = null;
            _animationStarted = false;
            _heldSkill = null;
            base.Stop();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ForceSave();
                var rules = CombatAgent.Instance?.Settings?.Rules;
                if (rules != null)
                    rules.ActiveProfile.OnValueSelected -= OnProfileSelected;
                if (rules != null)
                    rules.ReloadProfile.OnPressed -= OnReloadProfile;
                EventBus.Instance.Unsubscribe<RenderEvent>(HandleRender);
                _targetSelector?.Clear();
            }
            base.Dispose(disposing);
        }
    }
}

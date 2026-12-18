using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using ExileCore2.PoEMemory.Elements;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;
using CombatAgent.Core.Combat.Rules;
using CombatAgent.Core.Combat.Skills;
using Newtonsoft.Json;

namespace CombatAgent.Settings;

public class CombatAgentSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new(true);
    public HotkeyNode PrecisionKey { get; set; } = new(Keys.None);
    public HotkeyNode PrecisionToggleKey { get; set; } = new(Keys.None);
    public RenderSettings Render { get; set; } = new();
    public TargetingSettings Targeting { get; set; } = new();
    public CombatSettings Combat { get; set; } = new();
    public MouseSettings Mouse { get; set; } = new();
    public RuleSettings Rules { get; set; } = new();
    [Menu("Dodge", "Uses the danger zones EffectZones has learned: walks out of dangerous ground, steers the approach walk around it, and dodge rolls out of attacks about to land. Needs the EffectZones plugin with learning on. Only while the agent hotkey is held")]
    public DodgeSettings Dodge { get; set; } = new();
    [Menu("Recording", "Session recorder for debugging rules. Bind a start and a stop key below, press start, fight, then press stop. Each recording writes two files to the Recordings folder next to the plugin DLL: rec_<time>.jsonl (every skill the character used plus every decision the rules made, with the targets and monster counts they saw) and rec_<time>.profile.json (a copy of the active profile at that moment). Use them to see why a rule did or did not fire. Recording runs even while the agent is idle, so manual play is captured too.")]
    public RecordingSettings Recording { get; set; } = new();
}

[Submenu(CollapsedByDefault = true)]
public class MouseSettings
{
    [Menu("Human-Like Mouse", "Off = the cursor jumps straight to its target. On = hand-like flick: fast start, hard brake, curved path, slight overshoot, then a slow correction. Skills are pressed once the flick has settled")]
    public ToggleNode HumanLikeMouse { get; set; } = new(false);

    [Menu("Mouse Speed", "Human-like mode only. 100 = normal hand speed; higher is faster")]
    public RangeNode<int> MouseSpeed { get; set; } = new(100, 25, 300);

    [Menu("Mouse Curve", "Human-like mode only. Max sideways bend of the path, % of the distance. 0 = straight line")]
    public RangeNode<int> MouseCurve { get; set; } = new(12, 0, 30);

    [Menu("Mouse Overshoot", "Human-like mode only. How far the flick may miss the target, % of the distance. About a third of long moves land clean; the rest mostly fall short, sometimes go past, then correct. 0 = never miss, no correction")]
    public RangeNode<int> MouseOvershoot { get; set; } = new(6, 0, 15);

    [Menu("Mouse Flick", "Human-like mode only. How front-loaded the movement is. 0 = the same speed the whole way; 50 = fast start, hard brake (default); 100 = very fast start, very slow finish")]
    public RangeNode<int> MouseFlick { get; set; } = new(50, 0, 100);
}

[Submenu(CollapsedByDefault = false)]
public class RecordingSettings
{
    [Menu("Start Recording Key", "Starts a new recording. Unbound by default: pick a key here")]
    public HotkeyNode StartKey { get; set; } = new(Keys.None);

    [Menu("Stop Recording Key", "Stops the recording and saves the files. Unbound by default: pick a key here")]
    public HotkeyNode StopKey { get; set; } = new(Keys.None);
}

[Submenu(CollapsedByDefault = false)]
public class RuleSettings
{
    [Menu("Active Profile", "Select a profile to load; changes are auto-saved back to its JSON file")]
    public ListNode ActiveProfile { get; set; } = new ListNode { Value = "ShapeshiftDruid" };

    [Menu("Reload Profile From Disk", "Rescans the profile folder (new files appear in the list), re-reads the active profile file and DISCARDS the rules currently in this menu. Selecting a profile in the list does the opposite: it saves the menu over the file first")]
    public ButtonNode ReloadProfile { get; set; } = new ButtonNode();

    [Menu("Custom Target Modes", "Define named entity filters; reference by name in any rule's Target Mode field")]
    public ContentNode<TargetModeDef> CustomTargetModes { get; set; } = new ContentNode<TargetModeDef>
    {
        EnableItemCollapsing = true,
        ItemFactory = () => new TargetModeDef(),
    };

    [Menu("Rule Groups")]
    public ContentNode<RuleGroup> RuleGroups { get; set; } = new ContentNode<RuleGroup>
    {
        EnableItemCollapsing = true,
        ItemFactory = () => new RuleGroup(),
    };
}

[Submenu(CollapsedByDefault = true)]
public class RenderSettings
{
    public ToggleNode EnableRendering { get; set; } = new(true);
    public ToggleNode ShowDebugInfo { get; set; } = new(true);

    [Menu("Show Terrain Debug", "Draws the terrain grid around the player. Expensive - for diagnosis only")]
    public ToggleNode ShowTerrainDebug { get; set; } = new(false);

    public TargetVisualsSettings TargetVisuals { get; set; } = new();
    public UISettings Interface { get; set; } = new();

    [Submenu(CollapsedByDefault = false)]
    public class TargetVisualsSettings
    {
        public ToggleNode ShowTargetHighlight { get; set; } = new(true);
        public ColorNode TargetHighlightColor { get; set; } = new(Color.FromArgb(180, 255, 165, 0));
        public RangeNode<float> HighlightThickness { get; set; } = new(2f, 1f, 5f);
        public ToggleNode ShowTargetHealth { get; set; } = new(true);
        public ColorNode HealthTextColor { get; set; } = new(Color.FromArgb(255, 255, 255, 255));
    }

    [Submenu(CollapsedByDefault = true)]
    public class UISettings
    {
        public ToggleNode EnableWithFullscreenUI { get; set; } = new(false);
        public ToggleNode EnableWithLeftPanel { get; set; } = new(false);
        public ToggleNode EnableWithRightPanel { get; set; } = new(false);
    }
}

[Submenu(CollapsedByDefault = true)]
public class TargetingSettings
{
    public RangeNode<int> ScanRadius { get; set; } = new(181, 1, 500);
    public RangeNode<float> MaxTargetRange { get; set; } = new(148.467f, 0f, 200f);

    [Menu("Prioritize Current Target", "Require a clear weight advantage before switching away from the current target. Off = always take the highest weight")]
    public ToggleNode PrioritizeCurrentTarget { get; set; } = new(true);

    [Menu("Target Switch Threshold", "How much better a new target's weight must be before switching. Only used when Prioritize Current Target is on")]
    public RangeNode<float> TargetSwitchThreshold { get; set; } = new(1.209f, 0.0f, 3.0f);

    [Menu("Target Switch Cooldown", "Minimum seconds between target re-selections. 0 = re-evaluate every tick")]
    public RangeNode<float> TargetSwitchCooldown { get; set; } = new(0.2f, 0.0f, 3.0f);

    public PrioritySettings Priorities { get; set; } = new();
    public LineOfSightSettings LineOfSight { get; set; } = new();
    public DensitySettings Density { get; set; } = new();

    [Submenu(CollapsedByDefault = false)]
    public class LineOfSightSettings
    {
        public ToggleNode RequireLineOfSight { get; set; } = new(false);
    }

    [Submenu(CollapsedByDefault = false)]
    public class PrioritySettings
    {
        public ToggleNode EnablePriorities { get; set; } = new(true);
        public RangeNode<float> DistanceWeight { get; set; } = new(1.299f, 0f, 5f);

        public HealthSettings Health { get; set; } = new();
        public RaritySettings Rarity { get; set; } = new();

        [Submenu(CollapsedByDefault = false)]
        public class HealthSettings
        {
            public ToggleNode ConsiderHealth { get; set; } = new(false);
            public ToggleNode PreferHigherHealth { get; set; } = new(false);
            public RangeNode<float> HealthWeight { get; set; } = new(1.0f, 0f, 5f);
        }

        [Submenu(CollapsedByDefault = false)]
        public class RaritySettings
        {
            public ToggleNode ConsiderRarity { get; set; } = new(true);
            public RangeNode<float> NormalWeight { get; set; } = new(1.0f, 0f, 10f);
            public RangeNode<float> MagicWeight { get; set; } = new(2.0f, 0f, 10f);
            public RangeNode<float> RareWeight { get; set; } = new(5.497f, 0f, 10f);
            public RangeNode<float> UniqueWeight { get; set; } = new(8.389f, 0f, 10f);
        }
    }

    [Submenu(CollapsedByDefault = true)]
    public class DensitySettings
    {
        [Menu("Enable Clustering", "Enable density-based target selection")]
        public ToggleNode EnableClustering { get; set; } = new(true);

        [Menu("Cluster Radius", "Maximum radius for monster clusters")]
        public RangeNode<float> ClusterRadius { get; set; } = new(25f, 10f, 100f);

        [Menu("Minimum Cluster Size", "Minimum number of monsters to form a cluster")]
        public RangeNode<int> MinClusterSize { get; set; } = new(3, 2, 10);

        [Menu("Base Cluster Bonus", "Base weight multiplier for monsters in clusters")]
        public RangeNode<float> BaseClusterBonus { get; set; } = new(0.1f, 0f, 1f);

        [Menu("Maximum Cluster Bonus", "Maximum weight multiplier for dense clusters")]
        public RangeNode<float> MaxClusterBonus { get; set; } = new(2.0f, 1f, 5f);

        [Menu("Enable Core Bonus", "Additional bonus for monsters near cluster centers")]
        public ToggleNode EnableCoreBonus { get; set; } = new(true);

        [Menu("Core Bonus Multiplier", "Weight multiplier for monsters in cluster cores")]
        public RangeNode<float> CoreBonusMultiplier { get; set; } = new(1.2f, 1f, 2f);

        [Menu("Core Radius Percent", "Size of the core area relative to cluster radius")]
        public RangeNode<float> CoreRadiusPercent { get; set; } = new(0.5f, 0.1f, 1f);

        [Menu("Enable Isolation Penalty", "Penalty for isolated monsters")]
        public ToggleNode EnableIsolationPenalty { get; set; } = new(true);

        [Menu("Isolation Penalty Multiplier", "Weight multiplier for isolated monsters")]
        public RangeNode<float> IsolationPenaltyMultiplier { get; set; } = new(0.8f, 0.1f, 1f);
    }
}

[Submenu(CollapsedByDefault = true)]
public class CombatSettings
{
    public RangeNode<float> CombatRange { get; set; } = new(86.104f, 1f, 1000f);

    [Menu("Approach Target", "When no rule can fire, walk toward the target until it is within Approach Stop Distance, instead of standing still. Off = stand still, as before")]
    public ToggleNode ApproachTarget { get; set; } = new(true);

    [Menu("Approach Stop Distance", "Grid units from the target at which the approach walk stops. Only used with Approach Target")]
    public RangeNode<float> ApproachStopDistance { get; set; } = new(30f, 5f, 100f);

    [Menu("Early Cast End", "Progress (0-1) of the cast animation at which the next decision is made. 1 = wait for the whole animation, as before. Lower = faster chaining, but a press made late in an animation may be lost")]
    public RangeNode<float> EarlyCastEndProgress { get; set; } = new(0.7f, 0.3f, 1f);

    [Menu("Use Real Cast Time", "Wait for a cast as long as the skill really takes (its attack or cast time from the game, plus a little), instead of a fixed 400 ms. Slow skills (e.g. Sand Scour ~700 ms) are then no longer cut by the next press. Off = fixed 400 ms, as before")]
    public ToggleNode UseRealCastTime { get; set; } = new(true);

    [Menu("Wait For Dodge Roll", "Do not press a skill while the character is in a dodge roll (the press would be lost or queued); any sprint is ended first. Waits at most 1 s")]
    public ToggleNode WaitForDodgeRoll { get; set; } = new(true);

    [Menu("Sprint", "Hold the game's Dodge/Sprint key while walking: always when there is no target, and during the approach walk when the target is at least Sprint Min Distance away. Every sprint starts with a dodge roll, and a hit can make you stumble. Off = never sprint, as before")]
    public ToggleNode Sprint { get; set; } = new(true);

    [Menu("Sprint Key", "The game's Dodge/Sprint key (Options > Input). Space by default")]
    public HotkeyNode SprintKey { get; set; } = new(Keys.Space);

    [Menu("Sprint Min Distance", "Grid units: the approach walk only sprints when the target is at least this far away. Shorter walks are faster without the dodge roll")]
    public RangeNode<float> SprintMinDistance { get; set; } = new(60f, 20f, 200f);

    [Menu("Combo Range", "Max distance (grid units) from the player for Contagion / Essence Drain combo targets and the ComboRange rule value. Shared by every profile.")]
    public RangeNode<float> ComboRange { get; set; } = new(80f, 20f, 200f);

    [Menu("Elite In Pack: Monsters", "A Rare/Unique target with at least this many other monsters within Elite In Pack Radius of it, or of the player, counts as Normal for AppliesTo, so the pack (AoE) rules run instead of the single-target ones. 0 = off (rarity alone decides)")]
    public RangeNode<int> ElitePackMonsters { get; set; } = new(3, 0, 20);

    [Menu("Elite In Pack: Radius", "Grid radius around the elite target counted for Elite In Pack: Monsters")]
    public RangeNode<float> ElitePackRadius { get; set; } = new(30f, 5f, 100f);
    public ListNode AvailableStrategies { get; set; } = new ListNode { Value = "RuleBased" };
    public ContentNode<ActiveSkill> Skills { get; set; } = new ContentNode<ActiveSkill>()
    {
        EnableItemCollapsing = true,
        EnableControls = false,
    };
}

[Submenu(CollapsedByDefault = true)]
public class DodgeSettings
{
    [Menu("Enable", "Master switch for everything below. Off = no walking out, no steering, no rolling")]
    public ToggleNode Enable { get; set; } = new(true);

    [Menu("Walk Out Of Ground", "Standing in dangerous ground (pools, burning ground, landing spots learned as dangerous): walk out the shortest way before casting")]
    public ToggleNode WalkOutOfGround { get; set; } = new(true);

    [Menu("Steer Around Ground", "The approach walk turns up to 120 degrees to pass dangerous ground instead of walking into it")]
    public ToggleNode SteerAroundGround { get; set; } = new(true);

    [Menu("Dodge Roll", "Roll out of an attack learned as dangerous that is about to land on you, if there is time (see Min/Max Lead). Uses the Sprint Key (the game's Dodge key)")]
    public ToggleNode DodgeRoll { get; set; } = new(true);

    [Menu("Only Big Hits And Bosses", "Roll only for attacks that hit hard (big-hit rule) or come from a boss; other dangerous attacks are walked out of or ignored")]
    public ToggleNode OnlyBigHitsAndBosses { get; set; } = new(false);

    [Menu("Min Lead (ms)", "Do not roll if the hit lands sooner than this: too late, the roll would only cost damage")]
    public RangeNode<int> MinLeadMs { get; set; } = new(200, 0, 1000);

    [Menu("Max Lead (ms)", "Do not roll for hits further away than this yet (wait, the attack may still turn)")]
    public RangeNode<int> MaxLeadMs { get; set; } = new(1200, 300, 4000);

    [Menu("Roll Distance", "Grid units a dodge roll carries the character. Each dodge records how far it really went (dodge_result 'moved'), so this can be set from a recording")]
    public RangeNode<float> RollDistance { get; set; } = new(25f, 8f, 60f);

    [Menu("Safety Margin", "Grid units added to every danger area when deciding inside / outside and where to land")]
    public RangeNode<float> SafetyMargin { get; set; } = new(3f, 0f, 15f);

    [Menu("Roll Cooldown (ms)", "Shortest time between two dodge rolls")]
    public RangeNode<int> RollCooldownMs { get; set; } = new(1000, 300, 5000);

    [Menu("Check Walls", "Never roll or walk out toward a spot the walkable map marks as blocked")]
    public ToggleNode CheckWalls { get; set; } = new(true);
}

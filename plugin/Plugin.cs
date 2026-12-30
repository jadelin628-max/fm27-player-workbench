using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;

namespace FM27GrowthOverlay
{
    [BepInPlugin(Guid, "FM27 Growth Overlay", Version)]
    public class Plugin : BasePlugin
    {
        public const string Guid = "com.jadelin628.fm27growth";
        public const string Version = "1.0.1";

        internal static ManualLogSource L;
        internal static Settings S;
        internal static ConfigFile Cfg;

        public override void Load()
        {
            L = Log;
            Cfg = Config;
            S = new Settings(Config);
            AddComponent<Driver>();
            var harmony = new Harmony(Guid);
            TryPatch(harmony, typeof(StarPatches), "number/tier labels on stars");
            TryPatch(harmony, typeof(ExpectPatches), "labels in star cells and player header");
            TryPatch(harmony, typeof(RebindPatch), "labels in scrolled lists");
            L.LogInfo($"FM27 Growth Overlay {Version} loaded. Toggle key: {S.ToggleKey.Value}. Hot-reload config file or press toggle key.");
            Memory.Warmup();
        }

        static void TryPatch(Harmony harmony, Type patches, string feature)
        {
            try { harmony.PatchAll(patches); }
            catch (Exception e) { L.LogError($"Could not hook FM27 for {feature}; that feature is off. {e}"); }
        }
    }

    internal sealed class Settings
    {
        public readonly ConfigEntry<bool> Visible, ShowCurrentAbility, ShowPotentialAbility, ShowScore, ColorByGrade, UseSeasonXpForOwnPlayers, Debug;
        public readonly ConfigEntry<string> ToggleKey, LabelClasses, HeaderClasses, Placement;
        public readonly ConfigEntry<int> ScenarioPoints, Facilities, FallbackAge;

        public Settings(ConfigFile c)
        {
            Visible = c.Bind("General", "Visible", true, "Show labels (F8 toggles and remembers).");
            ToggleKey = c.Bind("General", "ToggleKey", "F8", "Unity InputSystem key name (F8, F10, Backquote...). F7 is used by Heffem Academy, F9 by Ability Numbers.");
            ShowCurrentAbility = c.Bind("General", "ShowOnCurrentStars", true, "Next to Current Ability stars: \"CA · X档\".");
            ShowPotentialAbility = c.Bind("General", "ShowOnPotentialStars", true, "Next to Potential Ability stars: \"顶X · 成长评级\".");
            ShowScore = c.Bind("General", "ShowAttributeScore", true, "Include attribute score (v20261225, non-GK) in header label.");
            ColorByGrade = c.Bind("General", "ColorByGrowthGrade", true, "Color header and potential-star labels by growth grade S–E.");

            ScenarioPoints = c.Bind("Growth", "ScenarioPoints", 100, "Monthly match-experience points assumed for players without season stats in cache (100 = Band 4 threshold, 125 = near max gain).");
            Facilities = c.Bind("Growth", "TrainingFacilities", 8, "Fallback training facilities rating (1-20) when save cache is unavailable.");
            FallbackAge = c.Bind("Growth", "FallbackAge", 21, "Fallback age when player cannot be matched in save cache.");
            UseSeasonXpForOwnPlayers = c.Bind("Growth", "UseSeasonXpForOwnPlayers", true, "For managed club players present in latest.json, use their estimated current-season monthly match XP points instead of ScenarioPoints.");

            LabelClasses = c.Bind("Style", "LabelClasses", "body-xs-strong global-text-primary", "FM27 USS classes for star labels.");
            HeaderClasses = c.Bind("Style", "HeaderClasses", "body-xs-strong global-text-primary", "FM27 USS classes for the header label.");
            Placement = c.Bind("Style", "Placement", "Flow", new ConfigDescription(
                "Flow = placed after the stars in FM's layout. Right / Below = overlaid.",
                new AcceptableValueList<string>("Flow", "Right", "Below")));
            Debug = c.Bind("Debug", "Enabled", false, "Log tracked labels; hotkey reloads config and prints status.");
        }
    }

    public class Driver : MonoBehaviour
    {
        public Driver(IntPtr ptr) : base(ptr) { }

        float _nextSlowTick;
        string _keyName;
        Key _key = Key.None;
        bool _legacyInputBroken;

        void Update()
        {
            Labels.DriverAlive = true;
            Labels.Guard("update", Tick);
        }

        void LateUpdate() => Labels.Guard("late-update", Labels.ProcessPending);

        void Tick()
        {
            float now = Time.realtimeSinceStartup;
            bool slow = now >= _nextSlowTick;
            if (slow)
            {
                _nextSlowTick = now + 1f;
                Memory.PollSaveCache();
                Memory.Maintain();
            }
            if (Labels.Disabled) { Labels.CleanupIfDisabled(); return; }

            if (ToggleKeyPressed())
            {
                // Also reload config file on toggle so users editing .cfg see changes without restarting.
                try { Plugin.Cfg.Reload(); } catch { }
                if (Labels.Disabled) Labels.Enable();
                Plugin.S.Visible.Value = !Plugin.S.Visible.Value;
                Labels.ReapplyAll();
                Labels.ApplyAll();
                Plugin.L.LogInfo($"Labels {(Plugin.S.Visible.Value ? "shown" : "hidden")} | {Labels.StatusSummary()}");
            }
            Labels.ProcessPending();
            if (slow) Labels.SlowTick(now);
        }

        bool ToggleKeyPressed()
        {
            var name = Plugin.S.ToggleKey.Value?.Trim();
            if (name != _keyName)
            {
                _keyName = name;
                _key = Enum.TryParse<Key>(name, true, out var k) ? k : Key.None;
                if (!string.IsNullOrEmpty(name) && _key == Key.None) Plugin.L.LogWarning($"Unknown ToggleKey '{name}'.");
            }
            if (_key == Key.None) return false;

            var kb = Keyboard.current;
            if (kb != null)
            {
                try { return kb[_key].wasPressedThisFrame; }
                catch (Exception e) { Plugin.L.LogWarning($"ToggleKey '{_keyName}' not usable, hotkey off: {e.Message}"); _key = Key.None; return false; }
            }

            if (_legacyInputBroken) return false;
            try { return Enum.TryParse<KeyCode>(_keyName, true, out var code) && Input.GetKeyDown(code); }
            catch (Exception) { _legacyInputBroken = true; return false; }
        }
    }
}

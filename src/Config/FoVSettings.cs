using System;
using BepInEx.Configuration;
using UnityEngine;

namespace TSDynamicFoV.Config
{
    /// <summary>
    /// BepInEx settings and fixed rendering parameters for TSDynamicFoV.
    /// </summary>
    public sealed class FoVSettings
    {
        public const float DepthBias = 0.02f;
        public const float SlopeBias = 0.015f;
        public const float EdgeSoftness = 0.02f;
        public const float PcfRadius = 0.02f;
        public const float PcssSourceRadius = 0.50f;

        public ConfigEntry<bool> Enabled { get; }
        public ConfigEntry<UiLanguage> Language { get; }
        public ConfigEntry<KeyCode> ToggleHotkey { get; }
        public ConfigEntry<KeyCode> SettingsHotkey { get; }

        public ConfigEntry<FoVRenderBackend> RenderBackend { get; }
        public ConfigEntry<NativeShadowQuality> NativeShadows { get; }

        public ConfigEntry<VisionSourceMode> SourceMode { get; }
        public ConfigEntry<bool> GmPreviewSelected { get; }
        public ConfigEntry<float> DefaultVisionRangeTiles { get; }
        public ConfigEntry<float> CaptureRangeTiles { get; }
        public ConfigEntry<float> RangeFadeTiles { get; }

        public ConfigEntry<PcfQuality> PcfQualityMode { get; }
        public ConfigEntry<PcssRenderResolution> PcssResolution { get; }
        public ConfigEntry<float> SelfRevealRadius { get; }

        public ConfigEntry<CubemapResolutionOption> CubemapResolution { get; }
        public ConfigEntry<int> MaxCapturesPerFrame { get; }
        public ConfigEntry<DragUpdateMode> DragMode { get; }
        public ConfigEntry<float> FadeSpeed { get; }

        public FoVSettings(ConfigFile config)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            Enabled = config.Bind(
                "Общие",
                "Enabled",
                true,
                "Enables or disables dynamic Field of View.");

            Language = config.Bind(
                "Общие",
                "Language",
                UiLanguage.En,
                "In-game settings UI language: En (English) or Ru (Russian).");
            if (Language.Value is not (UiLanguage.En or UiLanguage.Ru))
                Language.Value = UiLanguage.En;

            ToggleHotkey = config.Bind(
                "Общие",
                "ToggleHotkey",
                KeyCode.Home,
                "Hotkey to toggle Field of View on/off.");

            SettingsHotkey = config.Bind(
                "Общие",
                "SettingsHotkey",
                KeyCode.End,
                "Hotkey to open/close the TSDynamicFoV settings window.");

            RenderBackend = config.Bind(
                "Рендер",
                "RenderBackend",
                FoVRenderBackend.Custom,
                "Local FoV shadow renderer: Custom (mod shadow maps / PCSS) or Native (TaleSpire / Unity native shadows).");
            if (RenderBackend.Value is not (FoVRenderBackend.Custom or FoVRenderBackend.Native))
                RenderBackend.Value = FoVRenderBackend.Custom;

            NativeShadows = config.Bind(
                "Рендер",
                "NativeShadows",
                NativeShadowQuality.Soft,
                "Shadow filter in Native render mode: Soft (PCF) or Hard (1-tap).");
            if (NativeShadows.Value is not (NativeShadowQuality.Soft or NativeShadowQuality.Hard))
                NativeShadows.Value = NativeShadowQuality.Soft;

            var migratedHotkeys = config.Bind(
                "Общие",
                "MigratedHotkeysToHomeEnd",
                false,
                "Internal one-time migration flag for default hotkeys from F8/F9 to Home/End.");

            if (!migratedHotkeys.Value)
            {
                if (ToggleHotkey.Value == KeyCode.F8)
                    ToggleHotkey.Value = KeyCode.Home;
                if (SettingsHotkey.Value == KeyCode.F9)
                    SettingsHotkey.Value = KeyCode.End;
                migratedHotkeys.Value = true;
            }

            SourceMode = config.Bind(
                "Источники зрения",
                "SourceMode",
                VisionSourceMode.Auto,
                "Miniature vision source selection mode: Auto, SelectedOnly, OwnedCreatures, ActiveParty.");

            GmPreviewSelected = config.Bind(
                "Источники зрения",
                "GmPreviewSelected",
                true,
                "In GM mode (with SourceMode = Auto), preview FoV from the selected miniature.");

            DefaultVisionRangeTiles = config.Bind(
                "Источники зрения",
                "DefaultVisionRangeTiles",
                60f,
                new ConfigDescription("Default vision range in tiles (1 tile = 5 ft).", new AcceptableValueRange<float>(4f, 60f)));

            CaptureRangeTiles = config.Bind(
                "Источники зрения",
                "CaptureRangeTiles",
                60f,
                new ConfigDescription("Maximum shadow-cubemap capture radius in tiles.", new AcceptableValueRange<float>(10f, 60f)));

            RangeFadeTiles = config.Bind(
                "Источники зрения",
                "RangeFadeTiles",
                2.5f,
                new ConfigDescription("Soft fade width at the outer vision range edge in tiles.", new AcceptableValueRange<float>(0.2f, 10f)));

            PcfQualityMode = config.Bind(
                "Точность и края",
                "PcfQuality",
                PcfQuality.Pcss,
                "Shadow edge filtering quality: Fast1Tap (1), Balanced5Tap (4), Smooth9Tap (9), Pcss.");

            PcssResolution = config.Bind(
                "Точность и края",
                "PcssRenderResolution",
                PcssRenderResolution.Full,
                "Screen-space PCSS evaluation resolution: Full (100%) or Half (50% with temporal reconstruction).");

            SelfRevealRadius = config.Bind(
                "Точность и края",
                "SelfRevealRadius",
                0.65f,
                new ConfigDescription("Guaranteed reveal radius around each vision source miniature in tiles.", new AcceptableValueRange<float>(0.2f, 2.5f)));

            MaxCapturesPerFrame = config.Bind(
                "Производительность",
                "MaxCapturesPerFrame",
                2,
                new ConfigDescription("Maximum cubemap captures per frame when multiple miniatures move.", new AcceptableValueRange<int>(1, 6)));

            DragMode = config.Bind(
                "Производительность",
                "DragUpdateMode",
                DragUpdateMode.Smooth60Hz,
                "Update cadence while dragging a miniature: OnStop, Reduced (15 Hz), Smooth (30 Hz), Smooth60Hz (60 Hz), Immediate.");

            FadeSpeed = config.Bind(
                "Производительность",
                "FadeSpeed",
                8.0f,
                new ConfigDescription("Transition speed when toggling Field of View on or off.", new AcceptableValueRange<float>(1f, 30f)));

            // Numeric enum entries can survive deserialization after an upgrade.
            ValidateOption(SourceMode);
            ValidateOption(DragMode);
            ValidateOption(PcfQualityMode);
            ValidateOption(PcssResolution);
            ValidateNumber(DefaultVisionRangeTiles);
            ValidateNumber(CaptureRangeTiles);
            ValidateNumber(RangeFadeTiles);
            ValidateNumber(SelfRevealRadius);
            ValidateNumber(FadeSpeed);

            var migratedDefaults = config.Bind(
                "Общие", "MigratedDefaultsV012", false, "Internal migration flag for v0.1.2 range defaults.");
            if (!migratedDefaults.Value)
            {
                MigrateDefault(DefaultVisionRangeTiles, 24f);
                MigrateDefault(CaptureRangeTiles, 30f);
                migratedDefaults.Value = true;
            }

            var migratedCaptureRange = config.Bind(
                "Общие", "MigratedCaptureRangeV115", false, "Internal migration flag to sync capture range with vision range.");
            if (!migratedCaptureRange.Value)
            {
                if (CaptureRangeTiles.Value < 60f)
                    CaptureRangeTiles.Value = 60f;
                migratedCaptureRange.Value = true;
            }
            else if (CaptureRangeTiles.Value < DefaultVisionRangeTiles.Value)
            {
                CaptureRangeTiles.Value = Mathf.Clamp(DefaultVisionRangeTiles.Value, 10f, 60f);
            }

            bool saveOnConfigSet = config.SaveOnConfigSet;
            config.SaveOnConfigSet = false;
            try
            {
                // Read the serialized enum as text before binding the smaller
                // set of supported sizes, so old 2048/4096 entries load cleanly.
                var resolutionKey = new ConfigDefinition("Производительность", "CubemapResolution");
                string savedResolution = config.Bind(resolutionKey, string.Empty).Value;
                config.Remove(resolutionKey);
                CubemapResolution = config.Bind(
                    resolutionKey,
                    CubemapResolutionOption.Res1024,
                    new ConfigDescription("Shadow cubemap face resolution (256, 512, 1024)."));
                if (Enum.TryParse(savedResolution, out CubemapResolutionOption resolution) &&
                    Enum.IsDefined(typeof(CubemapResolutionOption), resolution))
                    CubemapResolution.Value = resolution;

                RemoveObsoleteSettings(config);
            }
            finally
            {
                config.SaveOnConfigSet = saveOnConfigSet;
            }
        }

        private static void RemoveObsoleteSettings(ConfigFile config)
        {
            RemoveSettings("Внешний вид теней", "ShadowDarkness", "ShadowDesaturation",
                "ShadowTintR", "ShadowTintG", "ShadowTintB", "ShadowTintA");
            RemoveSettings("Точность и края", "DepthBias", "SlopeBias", "EdgeSoftness",
                "PcfRadius", "PcssSourceRadius", "SimplifyRoofs", "PcssTemporalFilter", "EyeHeightOffset");

            void RemoveSettings(string section, params string[] keys)
            {
                foreach (string key in keys)
                {
                    var definition = new ConfigDefinition(section, key);
                    // Binding consumes an old entry before Remove drops it.
                    config.Bind(definition, string.Empty);
                    config.Remove(definition);
                }
            }
        }

        private static void ValidateOption<T>(ConfigEntry<T> entry) where T : struct, Enum
        {
            if (!Enum.IsDefined(typeof(T), entry.Value))
                entry.Value = (T)entry.DefaultValue;
        }

        private static void ValidateNumber(ConfigEntry<float> entry)
        {
            if (!float.IsFinite(entry.Value))
                entry.Value = (float)entry.DefaultValue;
        }

        private static void MigrateDefault<T>(ConfigEntry<T> entry, T oldDefault)
        {
            if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(entry.Value, oldDefault))
                entry.Value = (T)entry.DefaultValue;
        }

        public float ClampedDefaultVisionRange => Mathf.Clamp(DefaultVisionRangeTiles.Value, 4f, 60f);
        public float ClampedCaptureRange => Mathf.Clamp(CaptureRangeTiles.Value, 10f, 60f);
        public float ClampedRangeFade => Mathf.Clamp(RangeFadeTiles.Value, 0.2f, 10f);
        public float ClampedSelfRevealRadius => Mathf.Clamp(SelfRevealRadius.Value, 0.2f, 2.5f);
        public int ClampedMaxCapturesPerFrame => Mathf.Clamp(MaxCapturesPerFrame.Value, 1, 6);
        public float ClampedFadeSpeed => Mathf.Clamp(FadeSpeed.Value, 1f, 30f);

        public int GetCubemapResolutionPixels() => CubemapResolution.Value switch
        {
            CubemapResolutionOption.Res256 => 256,
            CubemapResolutionOption.Res512 => 512,
            _ => 1024
        };

        public void ResetToDefaults()
        {
            Enabled.Value = true;
            ToggleHotkey.Value = KeyCode.Home;
            SettingsHotkey.Value = KeyCode.End;
            RenderBackend.Value = FoVRenderBackend.Custom;
            NativeShadows.Value = NativeShadowQuality.Soft;
            SourceMode.Value = VisionSourceMode.Auto;
            GmPreviewSelected.Value = true;
            DefaultVisionRangeTiles.Value = 60f;
            CaptureRangeTiles.Value = 60f;
            RangeFadeTiles.Value = 2.5f;
            PcfQualityMode.Value = PcfQuality.Pcss;
            PcssResolution.Value = PcssRenderResolution.Full;
            SelfRevealRadius.Value = 0.65f;
            CubemapResolution.Value = CubemapResolutionOption.Res1024;
            DragMode.Value = DragUpdateMode.Smooth60Hz;
            MaxCapturesPerFrame.Value = 2;
            FadeSpeed.Value = 8.0f;
        }
    }
}

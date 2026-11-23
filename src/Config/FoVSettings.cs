using System;
using BepInEx.Configuration;
using UnityEngine;

namespace TSDynamicFoV.Config
{
    public enum VisionSourceMode
    {
        Auto = 0,
        SelectedOnly = 1,
        OwnedCreatures = 2,
        ActiveParty = 3
    }

    public enum DragUpdateMode
    {
        Smooth = 0,
        Reduced = 1,
        OnStop = 2,
        Immediate = 3,
        Smooth60Hz = 4
    }

    public enum PcfQuality
    {
        Fast1Tap = 0,
        Balanced5Tap = 1,
        Smooth9Tap = 2,
        Pcss = 3
    }

    public enum PcssRenderResolution
    {
        Full = 0,
        Half = 1
    }

    public enum CubemapResolutionOption
    {
        Res256 = 256,
        Res512 = 512,
        Res1024 = 1024
    }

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
        public ConfigEntry<KeyCode> ToggleHotkey { get; }
        public ConfigEntry<KeyCode> SettingsHotkey { get; }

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
                "Включает или выключает динамическое поле зрения (Foundry FoV).");

            ToggleHotkey = config.Bind(
                "Общие",
                "ToggleHotkey",
                KeyCode.Home,
                "Клавиша быстрого включения/выключения эффекта FoV.");

            SettingsHotkey = config.Bind(
                "Общие",
                "SettingsHotkey",
                KeyCode.End,
                "Клавиша открытия/скрытия окна настроек TSDynamicFoV.");

            var migratedHotkeys = config.Bind(
                "Общие",
                "MigratedHotkeysToHomeEnd",
                false,
                "Служебный флаг однократной миграции горячих клавиш с F8/F9 на Home/End.");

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
                "Режим выбора миниатюр-источников зрения: Auto, SelectedOnly, OwnedCreatures, ActiveParty.");

            GmPreviewSelected = config.Bind(
                "Источники зрения",
                "GmPreviewSelected",
                true,
                "В режиме ГМ (при SourceMode = Auto) показывать FoV от имени выбранной миниатюры.");

            DefaultVisionRangeTiles = config.Bind(
                "Источники зрения",
                "DefaultVisionRangeTiles",
                60f,
                new ConfigDescription("Дальность зрения по умолчанию (в тайлах; 1 тайл = 5 футов).", new AcceptableValueRange<float>(4f, 60f)));

            CaptureRangeTiles = config.Bind(
                "Источники зрения",
                "CaptureRangeTiles",
                60f,
                new ConfigDescription("Максимальный радиус захвата depth-cubemap (в тайлах).", new AcceptableValueRange<float>(10f, 60f)));

            RangeFadeTiles = config.Bind(
                "Источники зрения",
                "RangeFadeTiles",
                2.5f,
                new ConfigDescription("Ширина плавного затухания на границе дальности зрения (в тайлах).", new AcceptableValueRange<float>(0.2f, 10f)));

            PcfQualityMode = config.Bind(
                "Точность и края",
                "PcfQuality",
                PcfQuality.Pcss,
                "Качество сглаживания краёв тени: Fast1Tap (1), Balanced5Tap (4), Smooth9Tap (9), Pcss.");

            PcssResolution = config.Bind(
                "Точность и края",
                "PcssRenderResolution",
                PcssRenderResolution.Full,
                "Разрешение экранной маски PCSS. Full — полное, Half — половина ширины и высоты. Размер cubemap задаётся отдельно.");

            SelfRevealRadius = config.Bind(
                "Точность и края",
                "SelfRevealRadius",
                0.65f,
                new ConfigDescription("Радиус гарантированной видимости вокруг самой миниатюры (в тайлах).", new AcceptableValueRange<float>(0.2f, 2.5f)));

            MaxCapturesPerFrame = config.Bind(
                "Производительность",
                "MaxCapturesPerFrame",
                2,
                new ConfigDescription("Максимум перерисовок cubemap за один кадр при движении нескольких миниатюр.", new AcceptableValueRange<int>(1, 6)));

            DragMode = config.Bind(
                "Производительность",
                "DragUpdateMode",
                DragUpdateMode.Smooth60Hz,
                "Частота захвата при движении: Smooth (до 30 Гц), Smooth60Hz (до 60 Гц), Reduced (до 15 Гц), OnStop, Immediate.");

            FadeSpeed = config.Bind(
                "Производительность",
                "FadeSpeed",
                8.0f,
                new ConfigDescription("Скорость плавного включения/выключения эффекта FoV.", new AcceptableValueRange<float>(1f, 30f)));

            var migratedDefaults = config.Bind(
                "Общие", "MigratedDefaultsV012", false, "Служебный флаг миграции базовых настроек v0.1.2.");
            if (!migratedDefaults.Value)
            {
                MigrateDefault(DefaultVisionRangeTiles, 24f);
                MigrateDefault(CaptureRangeTiles, 30f);
                migratedDefaults.Value = true;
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
                    new ConfigDescription("Разрешение грани карты теней (256, 512, 1024)."));
                if (Enum.TryParse(savedResolution, out CubemapResolutionOption resolution) &&
                    Enum.IsDefined(typeof(CubemapResolutionOption), resolution))
                    CubemapResolution.Value = resolution;

                RemoveObsoleteSettings(config);
            }
            finally
            {
                config.SaveOnConfigSet = saveOnConfigSet;
            }

            if (saveOnConfigSet)
                config.Save();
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

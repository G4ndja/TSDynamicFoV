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

    public enum FoVPreset
    {
        Foundry = 0,
        Dungeon = 1,
        Tactical = 2
    }

    public enum CubemapResolutionOption
    {
        Res256 = 256,
        Res512 = 512,
        Res1024 = 1024,
        Res2048 = 2048,
        Res4096 = 4096
    }

    /// <summary>
    /// Holds BepInEx configuration entries and preset helpers for TSDynamicFoV.
    /// </summary>
    public sealed class FoVSettings
    {
        public ConfigEntry<bool> Enabled { get; }
        public ConfigEntry<KeyCode> ToggleHotkey { get; }
        public ConfigEntry<KeyCode> SettingsHotkey { get; }

        public ConfigEntry<VisionSourceMode> SourceMode { get; }
        public ConfigEntry<bool> GmPreviewSelected { get; }
        public ConfigEntry<float> DefaultVisionRangeTiles { get; }
        public ConfigEntry<float> CaptureRangeTiles { get; }
        public ConfigEntry<float> RangeFadeTiles { get; }

        public ConfigEntry<float> ShadowDarkness { get; }
        public ConfigEntry<float> ShadowDesaturation { get; }
        public ConfigEntry<float> ShadowTintR { get; }
        public ConfigEntry<float> ShadowTintG { get; }
        public ConfigEntry<float> ShadowTintB { get; }
        public ConfigEntry<float> ShadowTintA { get; }

        public ConfigEntry<float> DepthBias { get; }
        public ConfigEntry<float> SlopeBias { get; }
        public ConfigEntry<float> EdgeSoftness { get; }
        public ConfigEntry<PcfQuality> PcfQualityMode { get; }
        public ConfigEntry<float> PcfRadius { get; }
        public ConfigEntry<float> PcssSourceRadius { get; }
        public ConfigEntry<PcssRenderResolution> PcssResolution { get; }
        public ConfigEntry<bool> SimplifyRoofs { get; }
        public ConfigEntry<bool> PcssTemporalFilter { get; }
        public ConfigEntry<float> SelfRevealRadius { get; }
        public ConfigEntry<float> EyeHeightOffset { get; }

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

            ShadowDarkness = config.Bind(
                "Внешний вид теней",
                "ShadowDarkness",
                1f,
                new ConfigDescription("Затемнение зон вне поля зрения (0 — без затемнения, 1 — полная тьма).", new AcceptableValueRange<float>(0f, 1f)));

            ShadowDesaturation = config.Bind(
                "Внешний вид теней",
                "ShadowDesaturation",
                0f,
                new ConfigDescription("Обесцвечивание зон вне поля зрения (0 — цветное, 1 — ч/б).", new AcceptableValueRange<float>(0f, 1f)));

            ShadowTintR = config.Bind("Внешний вид теней", "ShadowTintR", 0.35f, new ConfigDescription("Красный канал оттенка тени.", new AcceptableValueRange<float>(0f, 1f)));
            ShadowTintG = config.Bind("Внешний вид теней", "ShadowTintG", 0.45f, new ConfigDescription("Зелёный канал оттенка тени.", new AcceptableValueRange<float>(0f, 1f)));
            ShadowTintB = config.Bind("Внешний вид теней", "ShadowTintB", 0.68f, new ConfigDescription("Синий канал оттенка тени.", new AcceptableValueRange<float>(0f, 1f)));
            ShadowTintA = config.Bind("Внешний вид теней", "ShadowTintA", 0f, new ConfigDescription("Интенсивность оттенка тени.", new AcceptableValueRange<float>(0f, 1f)));

            DepthBias = config.Bind(
                "Точность и края",
                "DepthBias",
                0.02f,
                new ConfigDescription("Базовое смещение глубины (помогает избегать артефактов на самих стенах).", new AcceptableValueRange<float>(0.02f, 1.2f)));

            SlopeBias = config.Bind(
                "Точность и края",
                "SlopeBias",
                0.015f,
                new ConfigDescription("Дистанционное смещение глубины для дальних препятствий.", new AcceptableValueRange<float>(0f, 0.08f)));

            EdgeSoftness = config.Bind(
                "Точность и края",
                "EdgeSoftness",
                0.02f,
                new ConfigDescription("Мягкость перехода границы тени по глубине (в тайлах).", new AcceptableValueRange<float>(0.02f, 1.5f)));

            PcfQualityMode = config.Bind(
                "Точность и края",
                "PcfQuality",
                PcfQuality.Smooth9Tap,
                "Качество сглаживания краёв тени: Fast1Tap (1), Balanced5Tap (4), Smooth9Tap (9), Pcss.");

            PcssSourceRadius = config.Bind(
                "Точность и края",
                "PcssSourceRadius",
                0.10f,
                new ConfigDescription("Радиус источника для контактной полутени PCSS (тайлы).", new AcceptableValueRange<float>(0.01f, 0.5f)));

            PcssResolution = config.Bind(
                "Точность и края",
                "PcssRenderResolution",
                PcssRenderResolution.Full,
                "Разрешение экранной маски PCSS. Full — полное, Half — половина ширины и высоты. Размер cubemap задаётся отдельно.");

            SimplifyRoofs = config.Bind("Точность и края", "SimplifyRoofs", true,
                "Использовать гладкие скаты для захвата теней FoV.");
            PcssTemporalFilter = config.Bind(
                "Точность и края",
                "PcssTemporalFilter",
                true,
                "Темпоральная стабилизация PCSS. Учитывает тень предыдущих кадров для той же поверхности.");

            PcfRadius = config.Bind(
                "Точность и края",
                "PcfRadius",
                0.02f,
                new ConfigDescription("Ширина компактного фильтра PCF в режиме «Плавно».", new AcceptableValueRange<float>(0.0005f, 0.02f)));

            SelfRevealRadius = config.Bind(
                "Точность и края",
                "SelfRevealRadius",
                0.65f,
                new ConfigDescription("Радиус гарантированной видимости вокруг самой миниатюры (в тайлах).", new AcceptableValueRange<float>(0.2f, 2.5f)));

            EyeHeightOffset = config.Bind(
                "Точность и края",
                "EyeHeightOffset",
                0.0f,
                new ConfigDescription("Дополнительное смещение точки зрения миниатюры по вертикали (Y).", new AcceptableValueRange<float>(-0.5f, 1.5f)));

            CubemapResolution = config.Bind(
                "Производительность",
                "CubemapResolution",
                CubemapResolutionOption.Res1024,
                "Разрешение каждой грани depth-cubemap (256, 512, 1024, 2048, 4096).");

            MaxCapturesPerFrame = config.Bind(
                "Производительность",
                "MaxCapturesPerFrame",
                2,
                new ConfigDescription("Максимум перерисовок cubemap за один кадр при движении нескольких миниатюр.", new AcceptableValueRange<int>(1, 6)));

            DragMode = config.Bind(
                "Производительность",
                "DragUpdateMode",
                DragUpdateMode.Smooth,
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
                MigrateDefault(ShadowDarkness, 0.82f);
                MigrateDefault(ShadowDesaturation, 0.75f);
                MigrateDefault(ShadowTintA, 0.55f);
                MigrateDefault(EdgeSoftness, 0.25f);
                MigrateDefault(DepthBias, 0.32f);
                MigrateDefault(PcfRadius, 0.0045f);
                MigrateDefault(CubemapResolution, CubemapResolutionOption.Res512);
                migratedDefaults.Value = true;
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
        public float ClampedDarkness => Mathf.Clamp01(ShadowDarkness.Value);
        public float ClampedDesaturation => Mathf.Clamp01(ShadowDesaturation.Value);
        public float ClampedDepthBias => Mathf.Clamp(DepthBias.Value, 0.02f, 1.2f);
        public float ClampedSlopeBias => Mathf.Clamp(SlopeBias.Value, 0f, 0.08f);
        public float ClampedEdgeSoftness => Mathf.Clamp(EdgeSoftness.Value, 0.02f, 1.5f);
        public float ClampedPcfRadius => Mathf.Clamp(PcfRadius.Value, 0.0005f, 0.02f);
        public float ClampedSelfRevealRadius => Mathf.Clamp(SelfRevealRadius.Value, 0.2f, 2.5f);
        public float ClampedEyeHeightOffset => Mathf.Clamp(EyeHeightOffset.Value, -0.5f, 1.5f);
        public int ClampedMaxCapturesPerFrame => Mathf.Clamp(MaxCapturesPerFrame.Value, 1, 6);
        public float ClampedFadeSpeed => Mathf.Clamp(FadeSpeed.Value, 1f, 30f);

        public int GetCubemapResolutionPixels()
        {
            return CubemapResolution.Value switch
            {
                CubemapResolutionOption.Res256 => 256,
                CubemapResolutionOption.Res1024 => 1024,
                CubemapResolutionOption.Res2048 => 2048,
                CubemapResolutionOption.Res4096 => 4096,
                _ => 512
            };
        }

        public Color GetShadowTint()
        {
            return new Color(
                Mathf.Clamp01(ShadowTintR.Value),
                Mathf.Clamp01(ShadowTintG.Value),
                Mathf.Clamp01(ShadowTintB.Value),
                Mathf.Clamp01(ShadowTintA.Value));
        }

        public void ApplyPreset(FoVPreset preset)
        {
            switch (preset)
            {
                case FoVPreset.Foundry:
                    SetVisualParams(0.82f, 0.75f, 0.35f, 0.45f, 0.68f, 0.55f, 0.25f);
                    break;
                case FoVPreset.Dungeon:
                    SetVisualParams(0.96f, 0.90f, 0.15f, 0.20f, 0.30f, 0.50f, 0.20f);
                    break;
                case FoVPreset.Tactical:
                    SetVisualParams(0.55f, 0.55f, 0.40f, 0.52f, 0.72f, 0.45f, 0.30f);
                    break;
            }
        }

        public void ResetToDefaults()
        {
            ToggleHotkey.Value = KeyCode.Home;
            SettingsHotkey.Value = KeyCode.End;
            SourceMode.Value = VisionSourceMode.Auto;
            GmPreviewSelected.Value = true;
            DefaultVisionRangeTiles.Value = 60f;
            CaptureRangeTiles.Value = 60f;
            RangeFadeTiles.Value = 2.5f;
            SetVisualParams(1f, 0f, 0.35f, 0.45f, 0.68f, 0f, 0.02f);
            DepthBias.Value = 0.02f;
            SlopeBias.Value = 0.015f;
            PcfQualityMode.Value = PcfQuality.Smooth9Tap;
            PcfRadius.Value = 0.02f;
            PcssSourceRadius.Value = 0.10f;
            PcssResolution.Value = PcssRenderResolution.Full;
            SimplifyRoofs.Value = true;
            PcssTemporalFilter.Value = true;
            SelfRevealRadius.Value = 0.65f;
            EyeHeightOffset.Value = 0.0f;
            CubemapResolution.Value = CubemapResolutionOption.Res1024;
            DragMode.Value = DragUpdateMode.Smooth;
            MaxCapturesPerFrame.Value = 2;
            FadeSpeed.Value = 8.0f;
        }

        private void SetVisualParams(float darkness, float desat, float r, float g, float b, float a, float softness)
        {
            ShadowDarkness.Value = darkness;
            ShadowDesaturation.Value = desat;
            ShadowTintR.Value = r;
            ShadowTintG.Value = g;
            ShadowTintB.Value = b;
            ShadowTintA.Value = a;
            EdgeSoftness.Value = softness;
        }
    }
}

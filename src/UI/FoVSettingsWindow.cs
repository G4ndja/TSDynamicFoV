using System;
using System.Collections.Generic;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;
using TSDynamicFoV.Rendering;
using UnityEngine;

namespace TSDynamicFoV.UI
{
    public sealed class FoVDiagnosticsSnapshot
    {
        public bool BoardReady;
        public bool IsGmMode;
        public int BoardSyncCounter;
        public string ShaderStatus = string.Empty;
        public bool RendererAttached;
        public float CurrentWeight;
        public int ActiveSourceCount;
        public bool UsesVisionLimit;
        public string ActiveSourceNames = "—";
        public int CaptureResolution;
        public string CaptureResolutionNote = string.Empty;
        public double LastCaptureMs;
        public int TotalCaptures;
        public int PendingDirtyCount;
        public string LastCaptureError = string.Empty;
    }

    /// <summary>
    /// Compact draggable IMGUI configuration and live diagnostics window for TSDynamicFoV.
    /// </summary>
    public sealed class FoVSettingsWindow : IDisposable
    {
        private enum RebindTarget
        {
            None = 0,
            Toggle = 1,
            Settings = 2
        }

        private const int WindowId = 48192;

        private readonly FoVSettings _settings;
        private readonly Action _onRecaptureRequested;

        private Rect _windowRect = new Rect(24f, 90f, 355f, 600f);
        private Vector2 _scrollPos;
        private bool _isOpen;
        private bool _showDiagnostics;
        private bool _stylesInitialized;
        private RebindTarget _rebindingTarget = RebindTarget.None;
        private int _suppressHotkeysUntilFrame = -1;

        private Texture2D _bgTex;
        private Texture2D _cardTex;
        private Texture2D _accentTex;
        private Texture2D _btnTex;
        private Texture2D _btnHoverTex;

        private GUIStyle _windowStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _sectionStyle;
        private GUIStyle _cardStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _mutedStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _activeButtonStyle;

        private FoVDiagnosticsSnapshot _snapshot = new FoVDiagnosticsSnapshot();

        public bool IsOpen
        {
            get => _isOpen;
            set
            {
                _isOpen = value;
                if (!_isOpen)
                    _rebindingTarget = RebindTarget.None;
            }
        }

        public bool IsCapturingHotkey =>
            (_isOpen && _rebindingTarget != RebindTarget.None) || Time.frameCount <= _suppressHotkeysUntilFrame;

        public FoVSettingsWindow(FoVSettings settings, Action onRecaptureRequested)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _onRecaptureRequested = onRecaptureRequested;
        }

        public void UpdateDiagnostics(FoVDiagnosticsSnapshot snapshot)
        {
            if (snapshot != null)
                _snapshot = snapshot;
        }

        public void Draw()
        {
            if (!_isOpen)
                return;

            EnsureStyles();
            ProcessHotkeyCapture();

            float maxX = Mathf.Max(20f, Screen.width - _windowRect.width - 10f);
            float maxY = Mathf.Max(20f, Screen.height - _windowRect.height - 10f);
            _windowRect.x = Mathf.Clamp(_windowRect.x, 10f, maxX);
            _windowRect.y = Mathf.Clamp(_windowRect.y, 10f, maxY);
            _windowRect.height = Mathf.Min(620f, Mathf.Max(340f, Screen.height - 40f));

            _windowRect = GUILayout.Window(WindowId, _windowRect, DrawWindowContents, string.Empty, _windowStyle);
        }

        private void ProcessHotkeyCapture()
        {
            if (_rebindingTarget == RebindTarget.None)
                return;

            Event e = Event.current;
            if (e == null || e.type != EventType.KeyDown || e.keyCode == KeyCode.None)
                return;

            bool isToggleTarget = _rebindingTarget == RebindTarget.Toggle;
            KeyCode currentTarget = isToggleTarget ? _settings.ToggleHotkey.Value : _settings.SettingsHotkey.Value;
            KeyCode currentOther = isToggleTarget ? _settings.SettingsHotkey.Value : _settings.ToggleHotkey.Value;

            HotkeyRebindHelper.ResolveRebind(
                (int)e.keyCode,
                (int)currentTarget,
                (int)currentOther,
                (int)KeyCode.Escape,
                (int)KeyCode.None,
                code => IsDisallowedRebindKey((KeyCode)code),
                out int newTarget,
                out int newOther,
                out bool cancelled,
                out bool accepted);

            if (cancelled)
            {
                _rebindingTarget = RebindTarget.None;
                _suppressHotkeysUntilFrame = Time.frameCount + 1;
                e.Use();
                return;
            }

            if (accepted)
            {
                if (isToggleTarget)
                {
                    _settings.ToggleHotkey.Value = (KeyCode)newTarget;
                    _settings.SettingsHotkey.Value = (KeyCode)newOther;
                }
                else
                {
                    _settings.SettingsHotkey.Value = (KeyCode)newTarget;
                    _settings.ToggleHotkey.Value = (KeyCode)newOther;
                }

                _rebindingTarget = RebindTarget.None;
                _suppressHotkeysUntilFrame = Time.frameCount + 1;
                e.Use();
            }
        }

        private static bool IsDisallowedRebindKey(KeyCode key)
        {
            if (key >= KeyCode.Mouse0 && key <= KeyCode.Mouse6)
                return true;

            switch (key)
            {
                case KeyCode.LeftShift:
                case KeyCode.RightShift:
                case KeyCode.LeftControl:
                case KeyCode.RightControl:
                case KeyCode.LeftAlt:
                case KeyCode.RightAlt:
                case KeyCode.AltGr:
                case KeyCode.LeftCommand:
                case KeyCode.RightCommand:
                case KeyCode.LeftWindows:
                case KeyCode.RightWindows:
                    return true;
                default:
                    return false;
            }
        }

        private void DrawWindowContents(int id)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Dynamic FoV (Foundry) v{Plugin.PluginVersion}", _headerStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("×", _buttonStyle, GUILayout.Width(26f), GUILayout.Height(22f)))
                IsOpen = false;
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            _scrollPos = GUILayout.BeginScrollView(_scrollPos);

            DrawMainCard();
            GUILayout.Space(6f);
            DrawHotkeysCard();
            GUILayout.Space(6f);
            DrawSourceCard();
            GUILayout.Space(6f);
            DrawShadowVisualCard();
            GUILayout.Space(6f);
            DrawQualityCard();
            GUILayout.Space(6f);
            DrawDiagnosticsCard();

            GUILayout.EndScrollView();

            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Пересчитать FoV", _buttonStyle, GUILayout.Height(26f)))
                _onRecaptureRequested?.Invoke();
            if (GUILayout.Button("Сброс настроек", _buttonStyle, GUILayout.Height(26f)))
            {
                _rebindingTarget = RebindTarget.None;
                _settings.ResetToDefaults();
                _onRecaptureRequested?.Invoke();
            }
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0f, 0f, _windowRect.width - 36f, 28f));
        }

        private void DrawMainCard()
        {
            GUILayout.BeginVertical(_cardStyle);

            bool enabled = _settings.Enabled.Value;
            KeyCode toggleKey = _settings.ToggleHotkey.Value;
            string keySuffix = toggleKey == KeyCode.None ? string.Empty : $" [{toggleKey}]";
            string toggleText = enabled
                ? $"FoV Включено{keySuffix}"
                : $"FoV Выключено{keySuffix}";

            if (GUILayout.Button(toggleText, enabled ? _activeButtonStyle : _buttonStyle, GUILayout.Height(26f)))
                _settings.Enabled.Value = !enabled;

            GUILayout.Space(4f);
            GUILayout.Label("Быстрые пресеты:", _mutedStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Foundry", _buttonStyle))
                _settings.ApplyPreset(FoVPreset.Foundry);
            if (GUILayout.Button("Подземелье", _buttonStyle))
                _settings.ApplyPreset(FoVPreset.Dungeon);
            if (GUILayout.Button("Тактический", _buttonStyle))
                _settings.ApplyPreset(FoVPreset.Tactical);
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private void DrawHotkeysCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label("Горячие клавиши", _sectionStyle);

            DrawHotkeyBindRow("Вкл / выкл FoV:", RebindTarget.Toggle, _settings.ToggleHotkey.Value, key => _settings.ToggleHotkey.Value = key);
            DrawHotkeyBindRow("Окно настроек:", RebindTarget.Settings, _settings.SettingsHotkey.Value, key => _settings.SettingsHotkey.Value = key);

            if (_rebindingTarget != RebindTarget.None)
                GUILayout.Label("Нажмите любую клавишу (Esc — отмена)", _mutedStyle);

            GUILayout.EndVertical();
        }

        private void DrawHotkeyBindRow(string label, RebindTarget target, KeyCode currentKey, Action<KeyCode> setKey)
        {
            bool capturing = _rebindingTarget == target;
            string keyText = capturing
                ? "Нажмите клавишу..."
                : (currentKey == KeyCode.None ? "Не задана" : currentKey.ToString());

            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _labelStyle, GUILayout.Width(120f));
            if (GUILayout.Button(keyText, capturing ? _activeButtonStyle : _buttonStyle, GUILayout.Height(22f)))
                _rebindingTarget = capturing ? RebindTarget.None : target;
            if (GUILayout.Button("×", _buttonStyle, GUILayout.Width(24f), GUILayout.Height(22f)))
            {
                if (capturing)
                    _rebindingTarget = RebindTarget.None;
                setKey(KeyCode.None);
            }
            GUILayout.EndHorizontal();
        }

        private void DrawSourceCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label("Источники зрения", _sectionStyle);

            VisionSourceMode currentMode = _settings.SourceMode.Value;
            GUILayout.BeginHorizontal();
            DrawModeButton("Авто", VisionSourceMode.Auto, currentMode);
            DrawModeButton("Выбранная", VisionSourceMode.SelectedOnly, currentMode);
            DrawModeButton("Мои", VisionSourceMode.OwnedCreatures, currentMode);
            DrawModeButton("Партия", VisionSourceMode.ActiveParty, currentMode);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            _settings.GmPreviewSelected.Value = GUILayout.Toggle(
                _settings.GmPreviewSelected.Value,
                " Превью в режиме ГМ (по выбранной мини)");

            float defRange = _settings.DefaultVisionRangeTiles.Value;
            int feet = Mathf.RoundToInt(defRange * 5f);
            _settings.DefaultVisionRangeTiles.Value = DrawSliderRow(
                $"Дальность зрения: {defRange:0.#} тайл. ({feet} фт)",
                defRange,
                4f,
                60f,
                0.5f);

            if (_snapshot.UsesVisionLimit)
                GUILayout.Label("Toggle Vision Limit активен для источника. Используется дальность миниатюры.", _mutedStyle);

            _settings.RangeFadeTiles.Value = DrawSliderRow(
                $"Затухание границы: {_settings.RangeFadeTiles.Value:0.0} тайл.",
                _settings.RangeFadeTiles.Value,
                0.2f,
                10f,
                0.1f);

            GUILayout.EndVertical();
        }

        private void DrawShadowVisualCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label("Внешний вид теней", _sectionStyle);

            int darkPct = Mathf.RoundToInt(_settings.ShadowDarkness.Value * 100f);
            _settings.ShadowDarkness.Value = DrawSliderRow(
                $"Затемнение теней: {darkPct}%",
                _settings.ShadowDarkness.Value,
                0f,
                1f,
                0.01f);

            int desatPct = Mathf.RoundToInt(_settings.ShadowDesaturation.Value * 100f);
            _settings.ShadowDesaturation.Value = DrawSliderRow(
                $"Обесцвечивание теней: {desatPct}%",
                _settings.ShadowDesaturation.Value,
                0f,
                1f,
                0.01f);

            int tintPct = Mathf.RoundToInt(_settings.ShadowTintA.Value * 100f);
            _settings.ShadowTintA.Value = DrawSliderRow(
                $"Холодный оттенок тумана: {tintPct}%",
                _settings.ShadowTintA.Value,
                0f,
                1f,
                0.01f);

            GUILayout.EndVertical();
        }

        private void DrawQualityCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label("Края, геометрия и производительность", _sectionStyle);

            bool simplify = GUILayout.Toggle(_settings.SimplifyRoofs.Value, " Упрощённые скаты крыш");
            if (simplify != _settings.SimplifyRoofs.Value)
            {
                _settings.SimplifyRoofs.Value = simplify;
                _onRecaptureRequested?.Invoke();
            }

            GUILayout.Label("Фильтр теней", _mutedStyle);
            PcfQuality currentPcf = _settings.PcfQualityMode.Value;
            GUILayout.BeginHorizontal();
            DrawPcfButton("Быстро (1)", PcfQuality.Fast1Tap, currentPcf);
            DrawPcfButton("Баланс (4)", PcfQuality.Balanced5Tap, currentPcf);
            DrawPcfButton("Плавно (9)", PcfQuality.Smooth9Tap, currentPcf);
            DrawPcfButton("PCSS", PcfQuality.Pcss, currentPcf);
            GUILayout.EndHorizontal();

            if (currentPcf == PcfQuality.Smooth9Tap)
            {
                _settings.PcfRadius.Value = DrawSliderRow(
                    $"Ширина фильтра PCF: {_settings.PcfRadius.Value / 0.02f:P0}",
                    _settings.PcfRadius.Value,
                    0.0005f,
                    0.02f,
                    0.0005f);
            }

            if (currentPcf == PcfQuality.Pcss)
            {
                DrawPcssQuality();
                if (ScreenSpaceFoVRenderer.SupportsHalfResolution)
                    _settings.PcssTemporalFilter.Value = GUILayout.Toggle(_settings.PcssTemporalFilter.Value,
                        " Темпоральная стабилизация PCSS");
                _settings.PcssSourceRadius.Value = DrawSliderRow(
                    $"Радиус источника PCSS: {_settings.PcssSourceRadius.Value:0.00} тайл.",
                    _settings.PcssSourceRadius.Value,
                    0.01f,
                    0.5f,
                    0.01f);
            }
            else
            {
                _settings.EdgeSoftness.Value = DrawSliderRow(
                    $"Мягкость полутени: {_settings.EdgeSoftness.Value:0.00} тайл.",
                    _settings.EdgeSoftness.Value,
                    0.02f,
                    1.5f,
                    0.01f);
            }

            _settings.DepthBias.Value = DrawSliderRow(
                $"Толщина стен (Depth Bias): {_settings.DepthBias.Value:0.00}",
                _settings.DepthBias.Value,
                0.02f,
                1.2f,
                0.01f);

            _settings.EyeHeightOffset.Value = DrawSliderRow(
                $"Смещение глаз (Y): {_settings.EyeHeightOffset.Value:+0.00;-0.00;0.00}",
                _settings.EyeHeightOffset.Value,
                -0.5f,
                1.5f,
                0.05f);

            GUILayout.Space(2f);
            GUILayout.Label("Разрешение карты теней (Cubemap):", _mutedStyle);
            CubemapResolutionOption currentRes = _settings.CubemapResolution.Value;
            GUILayout.BeginHorizontal();
            DrawResolutionButton("256", CubemapResolutionOption.Res256, currentRes);
            DrawResolutionButton("512", CubemapResolutionOption.Res512, currentRes);
            DrawResolutionButton("1024", CubemapResolutionOption.Res1024, currentRes);
            DrawResolutionButton("2048", CubemapResolutionOption.Res2048, currentRes);
            DrawResolutionButton("4096", CubemapResolutionOption.Res4096, currentRes);
            GUILayout.EndHorizontal();

            GUILayout.Label("Обновление при движении", _mutedStyle);
            DragUpdateMode dragMode = _settings.DragMode.Value;
            GUILayout.BeginHorizontal();
            DrawDragModeButton("При стопе", DragUpdateMode.OnStop, dragMode);
            DrawDragModeButton("15 Гц", DragUpdateMode.Reduced, dragMode);
            DrawDragModeButton("30 Гц", DragUpdateMode.Smooth, dragMode);
            DrawDragModeButton("60 Гц", DragUpdateMode.Smooth60Hz, dragMode);
            DrawDragModeButton("Сразу", DragUpdateMode.Immediate, dragMode);
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private void DrawDiagnosticsCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            string diagTitle = _showDiagnostics ? "▼ Диагностика" : "▶ Диагностика";
            if (GUILayout.Button(diagTitle, _buttonStyle, GUILayout.Height(22f)))
                _showDiagnostics = !_showDiagnostics;

            if (_showDiagnostics)
            {
                GUILayout.Space(4f);
                GUILayout.Label($"Шейдер: {_snapshot.ShaderStatus}", _mutedStyle);
                GUILayout.Label($"Доска готова: {(_snapshot.BoardReady ? "Да" : "Нет")} | Режим: {(_snapshot.IsGmMode ? "ГМ" : "Игрок")}", _mutedStyle);
                GUILayout.Label($"Пост-процесс активен: {(_snapshot.RendererAttached ? "Да" : "Нет")} (вес {_snapshot.CurrentWeight:0.00})", _mutedStyle);
                GUILayout.Label($"Источников: {_snapshot.ActiveSourceCount} ({_snapshot.ActiveSourceNames})", _mutedStyle);
                GUILayout.Label($"Захват cubemap: {_snapshot.LastCaptureMs:0.00} мс | Всего: {_snapshot.TotalCaptures} | В очереди: {_snapshot.PendingDirtyCount}", _mutedStyle);
                if (_snapshot.CaptureResolution > 0)
                    GUILayout.Label($"Фактическое разрешение: {_snapshot.CaptureResolution}", _mutedStyle);
                if (!string.IsNullOrEmpty(_snapshot.CaptureResolutionNote))
                    GUILayout.Label(_snapshot.CaptureResolutionNote, _mutedStyle);
                GUILayout.Label($"Упрощённых моделей крыш: {RoofCapturePatch.ProxyCount}", _mutedStyle);
                GUILayout.Label($"SyncCounter доски: {_snapshot.BoardSyncCounter}", _mutedStyle);
                if (!string.IsNullOrEmpty(_snapshot.LastCaptureError))
                    GUILayout.Label($"Ошибка: {_snapshot.LastCaptureError}", _labelStyle);
            }

            GUILayout.EndVertical();
        }

        private void DrawModeButton(string label, VisionSourceMode mode, VisionSourceMode current)
        {
            if (GUILayout.Button(label, mode == current ? _activeButtonStyle : _buttonStyle))
                _settings.SourceMode.Value = mode;
        }

        private void DrawPcfButton(string label, PcfQuality quality, PcfQuality current)
        {
            if (GUILayout.Button(label, quality == current ? _activeButtonStyle : _buttonStyle))
                _settings.PcfQualityMode.Value = quality;
        }

        private void DrawPcssQuality()
        {
            GUILayout.Label("Качество рендера PCSS", _mutedStyle);
            var current = _settings.PcssResolution.Value;
            bool supportsHalf = ScreenSpaceFoVRenderer.SupportsHalfResolution;
            GUILayout.BeginHorizontal();
            bool wasEnabled = GUI.enabled;
            GUI.enabled = wasEnabled && supportsHalf;
            if (GUILayout.Button("Низкое · 50%", supportsHalf && current == PcssRenderResolution.Half ? _activeButtonStyle : _buttonStyle))
                _settings.PcssResolution.Value = PcssRenderResolution.Half;
            GUI.enabled = wasEnabled;
            if (GUILayout.Button("Высокое · 100%", !supportsHalf || current != PcssRenderResolution.Half ? _activeButtonStyle : _buttonStyle))
                _settings.PcssResolution.Value = PcssRenderResolution.Full;
            GUILayout.EndHorizontal();
        }

        private void DrawDragModeButton(string label, DragUpdateMode mode, DragUpdateMode current)
        {
            if (GUILayout.Button(label, mode == current ? _activeButtonStyle : _buttonStyle))
                _settings.DragMode.Value = mode;
        }

        private void DrawResolutionButton(string label, CubemapResolutionOption res, CubemapResolutionOption current)
        {
            if (GUILayout.Button(label, res == current ? _activeButtonStyle : _buttonStyle))
                _settings.CubemapResolution.Value = res;
        }

        private float DrawSliderRow(string caption, float value, float min, float max, float step)
        {
            GUILayout.Label(caption, _labelStyle);
            float next = GUILayout.HorizontalSlider(value, min, max);
            if (step > 0f)
                next = Mathf.Round(next / step) * step;
            return Mathf.Clamp(next, min, max);
        }

        private void EnsureStyles()
        {
            if (_stylesInitialized)
                return;

            _bgTex = MakeSolidTexture(new Color(0.08f, 0.10f, 0.13f, 0.95f));
            _cardTex = MakeSolidTexture(new Color(0.13f, 0.16f, 0.21f, 0.92f));
            _accentTex = MakeSolidTexture(new Color(0.22f, 0.45f, 0.72f, 1.0f));
            _btnTex = MakeSolidTexture(new Color(0.19f, 0.23f, 0.29f, 1.0f));
            _btnHoverTex = MakeSolidTexture(new Color(0.26f, 0.31f, 0.39f, 1.0f));

            _windowStyle = new GUIStyle(GUI.skin.window)
            {
                padding = new RectOffset(10, 10, 8, 10)
            };
            _windowStyle.normal.background = _bgTex;
            _windowStyle.onNormal.background = _bgTex;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold
            };
            _headerStyle.normal.textColor = new Color(0.92f, 0.95f, 0.99f);

            _sectionStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold
            };
            _sectionStyle.normal.textColor = new Color(0.76f, 0.87f, 0.98f);

            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(8, 8, 6, 8)
            };
            _cardStyle.normal.background = _cardTex;

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                wordWrap = true
            };
            _labelStyle.normal.textColor = new Color(0.90f, 0.92f, 0.95f);

            _mutedStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                wordWrap = true
            };
            _mutedStyle.normal.textColor = new Color(0.68f, 0.74f, 0.82f);

            _buttonStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize = 11,
                padding = new RectOffset(6, 6, 4, 4)
            };
            _buttonStyle.normal.background = _btnTex;
            _buttonStyle.hover.background = _btnHoverTex;
            _buttonStyle.active.background = _accentTex;
            _buttonStyle.normal.textColor = Color.white;
            _buttonStyle.hover.textColor = Color.white;

            _activeButtonStyle = new GUIStyle(_buttonStyle)
            {
                fontStyle = FontStyle.Bold
            };
            _activeButtonStyle.normal.background = _accentTex;
            _activeButtonStyle.hover.background = _accentTex;
            _activeButtonStyle.normal.textColor = Color.white;

            _stylesInitialized = true;
        }

        private static Texture2D MakeSolidTexture(Color color)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }

        public void Dispose()
        {
            DestroyTex(ref _bgTex);
            DestroyTex(ref _cardTex);
            DestroyTex(ref _accentTex);
            DestroyTex(ref _btnTex);
            DestroyTex(ref _btnHoverTex);
            _stylesInitialized = false;
        }

        private static void DestroyTex(ref Texture2D tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }
    }
}

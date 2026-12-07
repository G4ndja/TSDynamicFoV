using System;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;
using TSDynamicFoV.Net;
using TSDynamicFoV.Presets;
using TSDynamicFoV.Rendering;
using UnityEngine;
using UnityEngine.UI;

namespace TSDynamicFoV.UI
{
    /// <summary>
    /// Draggable settings window for TSDynamicFoV with EN/RU localization, cached UI strings,
    /// uGUI pointer/scroll isolation, and clean focus teardown.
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
        private static readonly string VersionLabel = "v" + Plugin.PluginVersion;
        private static readonly string[] PercentLabels = BuildPercentLabels();

        private readonly FoVSettings _settings;
        private readonly Action _onRecaptureRequested;
        private readonly PresetSession _presets;
        private readonly Action<PresetLibrary> _editPresets;
        private enum Tab { Presets, Graphics, Controls }
        private Tab _tab;
        private bool _renaming, _focusName;
        private bool _clearFocusPending;
        private string _nameDraft;

        private Rect _windowRect = new Rect(24f, 90f, 448f, 552f);
        private Vector2 _scrollPos;
        private bool _isOpen;
        private bool _stylesInitialized;
        private RebindTarget _rebindingTarget = RebindTarget.None;
        private int _suppressHotkeysUntilFrame = -1;
        private int _escapedFrame = -1;

        // Cached dynamic captions to avoid per-frame string allocations while the window is open.
        private bool _cachedToggleEnabled;
        private KeyCode _cachedToggleKey = KeyCode.None;
        private bool _cachedToggleRu;
        private string _cachedToggleText;
        private KeyCode _cachedBindToggleKey = (KeyCode)(-1);
        private string _cachedBindToggleText;
        private KeyCode _cachedBindSettingsKey = (KeyCode)(-1);
        private string _cachedBindSettingsText;
        private float _cachedRangeVal = float.NaN;
        private bool _cachedRangeRu;
        private string _cachedRangeCaption;
        private float _cachedFadeVal = float.NaN;
        private bool _cachedFadeRu;
        private string _cachedFadeCaption;

        private GameObject _blockerCanvasObj;
        private RectTransform _blockerRect;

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
        private GUIStyle _langButtonStyle;
        private GUIStyle _langActiveButtonStyle;
        private GUIStyle _nameFieldStyle;

        public bool UsesVisionLimit { get; set; }
        public bool NeedsGuiPass => _isOpen || _clearFocusPending;

        private bool IsRu => _settings.Language.Value == UiLanguage.Ru;
        private string L(string en, string ru) => IsRu ? ru : en;

        public bool IsOpen
        {
            get => _isOpen;
            set
            {
                if (_isOpen == value)
                    return;

                _isOpen = value;
                if (!_isOpen)
                {
                    _rebindingTarget = RebindTarget.None;
                    _renaming = false;
                    _focusName = false;
                    _clearFocusPending = true;
                    UpdatePointerBlocker(false);
                }
            }
        }

        public bool SuppressEscape => _isOpen || _escapedFrame == Time.frameCount;

        public bool IsCapturingHotkey =>
            (_isOpen && (_rebindingTarget != RebindTarget.None || _renaming)) || Time.frameCount <= _suppressHotkeysUntilFrame;

        internal FoVSettingsWindow(FoVSettings settings, PresetSession presets, Action<PresetLibrary> editPresets,
            Action onRecaptureRequested)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _presets = presets;
            _editPresets = editPresets;
            _onRecaptureRequested = onRecaptureRequested;
        }

        private static string[] BuildPercentLabels()
        {
            var labels = new string[101];
            for (int i = 0; i <= 100; i++)
                labels[i] = i + " %";
            return labels;
        }

        public void OnFocusLost()
        {
            _rebindingTarget = RebindTarget.None;
        }

        public void Draw()
        {
            if (!_isOpen)
            {
                if (_clearFocusPending)
                {
                    ClearGuiFocus();
                    _clearFocusPending = false;
                }
                UpdatePointerBlocker(false);
                return;
            }

            EnsureStyles();
            ProcessHotkeyCapture();

            if (_presets.HasRemote && _renaming)
            {
                _renaming = false;
                ClearGuiFocus();
            }

            Event currentEvent = Event.current;
            if (currentEvent != null &&
                currentEvent.type == EventType.KeyDown &&
                currentEvent.keyCode == KeyCode.Escape &&
                _rebindingTarget == RebindTarget.None &&
                !_renaming &&
                _escapedFrame != Time.frameCount)
            {
                _escapedFrame = Time.frameCount;
                _suppressHotkeysUntilFrame = Time.frameCount + 1;
                IsOpen = false;
                ClearGuiFocus();
                currentEvent.Use();
                return;
            }

            _windowRect.width = Mathf.Min(448f, Mathf.Max(310f, Screen.width - 20f));
            _windowRect.height = Mathf.Min(552f, Mathf.Max(260f, Screen.height - 30f));
            float maxX = Mathf.Max(20f, Screen.width - _windowRect.width - 10f);
            float maxY = Mathf.Max(20f, Screen.height - _windowRect.height - 10f);
            _windowRect.x = Mathf.Clamp(_windowRect.x, 10f, maxX);
            _windowRect.y = Mathf.Clamp(_windowRect.y, 10f, maxY);

            _windowRect = GUILayout.Window(WindowId, _windowRect, DrawWindowContents, string.Empty, _windowStyle);
            UpdatePointerBlocker(_isOpen);
        }

        private static void ClearGuiFocus()
        {
            GUI.FocusControl(null);
            GUIUtility.keyboardControl = 0;
        }

        private void UpdatePointerBlocker(bool active)
        {
            if (!active)
            {
                if (_blockerCanvasObj != null && _blockerCanvasObj.activeSelf)
                    _blockerCanvasObj.SetActive(false);
                return;
            }

            if (_blockerCanvasObj == null)
            {
                _blockerCanvasObj = new GameObject("TSDynamicFoV_WindowBlocker")
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                UnityEngine.Object.DontDestroyOnLoad(_blockerCanvasObj);

                var canvas = _blockerCanvasObj.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 30000;
                _blockerCanvasObj.AddComponent<GraphicRaycaster>();

                var panelObj = new GameObject("BlockerRect")
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                panelObj.transform.SetParent(_blockerCanvasObj.transform, false);
                _blockerRect = panelObj.AddComponent<RectTransform>();
                _blockerRect.anchorMin = Vector2.zero;
                _blockerRect.anchorMax = Vector2.zero;
                _blockerRect.pivot = new Vector2(0f, 1f);

                var image = panelObj.AddComponent<Image>();
                image.color = Color.clear;
                image.raycastTarget = true;
            }

            if (!_blockerCanvasObj.activeSelf)
                _blockerCanvasObj.SetActive(true);

            _blockerRect.anchoredPosition = new Vector2(_windowRect.x, Screen.height - _windowRect.y);
            _blockerRect.sizeDelta = new Vector2(_windowRect.width, _windowRect.height);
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
                _escapedFrame = Time.frameCount;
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
            bool ru = IsRu;
            GUILayout.BeginHorizontal();
            GUILayout.Label(ru ? "Поле зрения" : "Field of View", _headerStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label(VersionLabel, _mutedStyle);
            GUILayout.Space(4f);
            if (GUILayout.Button("EN", !ru ? _langActiveButtonStyle : _langButtonStyle, GUILayout.Width(30f), GUILayout.Height(24f)) && ru)
                _settings.Language.Value = UiLanguage.En;
            if (GUILayout.Button("RU", ru ? _langActiveButtonStyle : _langButtonStyle, GUILayout.Width(30f), GUILayout.Height(24f)) && !ru)
                _settings.Language.Value = UiLanguage.Ru;
            GUILayout.Space(2f);
            if (GUILayout.Button("×", _buttonStyle, GUILayout.Width(28f), GUILayout.Height(24f)))
            {
                IsOpen = false;
                ClearGuiFocus();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);
            GUILayout.BeginHorizontal();
            DrawTab(L("Presets", "Пресеты"), Tab.Presets);
            DrawTab(L("Graphics", "Графика"), Tab.Graphics);
            DrawTab(L("Controls", "Управление"), Tab.Controls);
            GUILayout.EndHorizontal();
            GUILayout.Space(8f);
            _scrollPos = GUILayout.BeginScrollView(_scrollPos);
            switch (_tab)
            {
                case Tab.Presets:
                    DrawPresets();
                    break;
                case Tab.Graphics:
                    DrawQualityCard();
                    break;
                case Tab.Controls:
                    DrawMainCard();
                    GUILayout.Space(6f);
                    DrawSourceCard();
                    GUILayout.Space(6f);
                    DrawHotkeysCard();
                    GUILayout.Space(8f);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(L("Refresh FoV", "Пересчитать FoV"), _buttonStyle))
                        _onRecaptureRequested?.Invoke();
                    if (GUILayout.Button(L("Reset Local Settings", "Сброс локальных настроек"), _buttonStyle))
                    {
                        _rebindingTarget = RebindTarget.None;
                        _settings.ResetToDefaults();
                        _onRecaptureRequested?.Invoke();
                    }
                    GUILayout.EndHorizontal();
                    break;
            }
            GUILayout.EndScrollView();

            GUI.DragWindow(new Rect(0f, 0f, Mathf.Max(80f, _windowRect.width - 148f), 28f));
        }

        private void DrawTab(string label, Tab tab)
        {
            if (GUILayout.Button(label, _tab == tab ? _activeButtonStyle : _buttonStyle, GUILayout.Height(30f)) && _tab != tab)
            {
                _tab = tab;
                _scrollPos = Vector2.zero;
                _renaming = false;
                _rebindingTarget = RebindTarget.None;
                ClearGuiFocus();
            }
        }

        private void DrawPresets()
        {
            var library = _presets.Current;
            bool editable = !_presets.HasRemote;
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(L("Scene Preset", "Пресет сцены"), _sectionStyle);
            string status = _presets.IsPublisher
                ? L("Players on this board follow your active preset.", "Ваш выбор видят игроки на этой доске.")
                : _presets.HasRemote
                    ? L("Visibility style is controlled by the GM.", "Видимость задаёт мастер.")
                    : _presets.Following
                        ? L("Waiting for GM presets. Using your local preset for now.", "Ожидаем пресеты мастера. Пока действует локальный пресет.")
                        : L("Using your local presets.", "Действуют ваши локальные пресеты.");
            GUILayout.Label(status, _mutedStyle);
            GUILayout.Space(4f);
            for (int i = 0; i < PresetLibrary.Count; ++i)
            {
                if (editable)
                {
                    if (GUILayout.Button(library[i].Name, library.Selected == i ? _activeButtonStyle : _buttonStyle,
                        GUILayout.Height(27f)) && library.Selected != i)
                    {
                        _renaming = false;
                        _editPresets(library.Select(i));
                        ClearGuiFocus();
                    }
                }
                else
                    GUILayout.Label(library[i].Name, library.Selected == i ? _activeButtonStyle : _buttonStyle, GUILayout.Height(27f));
            }
            GUILayout.EndVertical();
            GUILayout.Space(8f);

            var preset = _presets.Current.Active;
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label(L("Shadow Appearance", "Вид теней"), _sectionStyle);
            GUILayout.FlexibleSpace();
            if (editable && !_renaming && GUILayout.Button(L("Rename", "Переименовать"), _buttonStyle))
            {
                _nameDraft = preset.Name;
                _renaming = _focusName = true;
            }
            GUILayout.EndHorizontal();
            if (_renaming) DrawNameEditor();

            GUILayout.Space(4f);
            int darkness = DrawPercent(L("Darkness", "Затемнение"), preset.Darkness, editable);
            int desaturation = DrawPercent(L("Desaturation", "Обесцвечивание"), preset.Desaturation, editable);
            int tint = DrawPercent(L("Cool Tint", "Холодный оттенок"), preset.CoolTint, editable);
            if (editable && (darkness != preset.Darkness || desaturation != preset.Desaturation || tint != preset.CoolTint))
            {
                var current = _presets.Local;
                _editPresets(current.EditActive(new ShadowPreset(current.Active.Name, darkness, desaturation, tint)));
            }
            GUILayout.EndVertical();
        }

        private int DrawPercent(string label, int value, bool editable)
        {
            int clamped = Mathf.Clamp(value, 0, 100);
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _labelStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label(PercentLabels[clamped], _sectionStyle);
            GUILayout.EndHorizontal();
            if (editable)
                value = Mathf.RoundToInt(GUILayout.HorizontalSlider(value, 0f, 100f));
            GUILayout.Space(5f);
            return value;
        }

        private void DrawNameEditor()
        {
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("FoVPresetName");
            bool enter = Event.current.type == EventType.KeyDown &&
                (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter);
            bool escape = Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape;
            _nameDraft = GUILayout.TextField(_nameDraft, ShadowPreset.MaxNameLength, _nameFieldStyle, GUILayout.MinWidth(82f));
            if (_focusName && Event.current.type == EventType.Repaint)
            {
                GUI.FocusControl("FoVPresetName");
                _focusName = false;
            }
            string name = _nameDraft.Trim();
            bool valid = ShadowPreset.IsValidName(name);
            if ((enter || escape) && Event.current.type != EventType.Used)
            {
                if (escape)
                    _escapedFrame = Time.frameCount;
                Event.current.Use();
            }
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && valid;
            bool save = GUILayout.Button(L("Save", "Сохранить"), _buttonStyle, GUILayout.ExpandWidth(false)) || (valid && enter);
            GUI.enabled = enabled;
            bool cancel = GUILayout.Button(L("Cancel", "Отмена"), _buttonStyle, GUILayout.ExpandWidth(false)) || escape;
            if (save)
            {
                var library = _presets.Local;
                var p = library.Active;
                _editPresets(library.EditActive(new ShadowPreset(name, p.Darkness, p.Desaturation, p.CoolTint)));
            }
            if (save || cancel)
            {
                ClearGuiFocus();
                _renaming = false;
                _suppressHotkeysUntilFrame = Time.frameCount + 1;
            }
            GUILayout.EndHorizontal();
        }

        private void DrawMainCard()
        {
            GUILayout.BeginVertical(_cardStyle);

            bool enabled = _settings.Enabled.Value;
            KeyCode toggleKey = _settings.ToggleHotkey.Value;
            bool ru = IsRu;
            if (_cachedToggleText == null || _cachedToggleEnabled != enabled || _cachedToggleKey != toggleKey || _cachedToggleRu != ru)
            {
                _cachedToggleEnabled = enabled;
                _cachedToggleKey = toggleKey;
                _cachedToggleRu = ru;
                string keySuffix = toggleKey == KeyCode.None ? string.Empty : $" [{toggleKey}]";
                _cachedToggleText = ru
                    ? (enabled ? $"FoV Включено{keySuffix}" : $"FoV Выключено{keySuffix}")
                    : (enabled ? $"FoV Enabled{keySuffix}" : $"FoV Disabled{keySuffix}");
            }

            if (GUILayout.Button(_cachedToggleText, enabled ? _activeButtonStyle : _buttonStyle, GUILayout.Height(26f)))
                _settings.Enabled.Value = !enabled;

            GUILayout.EndVertical();
        }

        private void DrawHotkeysCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(L("Hotkeys", "Горячие клавиши"), _sectionStyle);

            DrawHotkeyBindRow(
                L("Toggle FoV:", "Вкл / выкл FoV:"),
                RebindTarget.Toggle,
                _settings.ToggleHotkey.Value,
                ref _cachedBindToggleKey,
                ref _cachedBindToggleText,
                key => _settings.ToggleHotkey.Value = key);
            DrawHotkeyBindRow(
                L("Settings Menu:", "Окно настроек:"),
                RebindTarget.Settings,
                _settings.SettingsHotkey.Value,
                ref _cachedBindSettingsKey,
                ref _cachedBindSettingsText,
                key => _settings.SettingsHotkey.Value = key);

            if (_rebindingTarget != RebindTarget.None)
                GUILayout.Label(L("Press any key (Esc to cancel)", "Нажмите любую клавишу (Esc — отмена)"), _mutedStyle);

            GUILayout.EndVertical();
        }

        private void DrawHotkeyBindRow(
            string label,
            RebindTarget target,
            KeyCode currentKey,
            ref KeyCode cachedKey,
            ref string cachedKeyName,
            Action<KeyCode> setKey)
        {
            bool capturing = _rebindingTarget == target;
            string keyText;
            if (capturing)
            {
                keyText = L("Press a key...", "Нажмите клавишу...");
            }
            else if (currentKey == KeyCode.None)
            {
                keyText = L("Unbound", "Не задана");
            }
            else
            {
                if (cachedKey != currentKey || cachedKeyName == null)
                {
                    cachedKey = currentKey;
                    cachedKeyName = currentKey.ToString();
                }
                keyText = cachedKeyName;
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _labelStyle, GUILayout.Width(124f));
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
            GUILayout.Label(L("Vision Sources", "Источники зрения"), _sectionStyle);

            VisionSourceMode currentMode = _settings.SourceMode.Value;
            GUILayout.BeginHorizontal();
            DrawModeButton(L("Auto", "Авто"), VisionSourceMode.Auto, currentMode);
            DrawModeButton(L("Selected", "Выбранная"), VisionSourceMode.SelectedOnly, currentMode);
            DrawModeButton(L("Owned", "Мои"), VisionSourceMode.OwnedCreatures, currentMode);
            DrawModeButton(L("Party", "Партия"), VisionSourceMode.ActiveParty, currentMode);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            bool currentGmPreview = _settings.GmPreviewSelected.Value;
            bool nextGmPreview = GUILayout.Toggle(
                currentGmPreview,
                L(" GM preview from selected miniature", " Превью в режиме ГМ (по выбранной мини)"));
            if (nextGmPreview != currentGmPreview)
                _settings.GmPreviewSelected.Value = nextGmPreview;

            bool ru = IsRu;
            float defRange = _settings.DefaultVisionRangeTiles.Value;
            if (_cachedRangeCaption == null || Math.Abs(_cachedRangeVal - defRange) > 0.0001f || _cachedRangeRu != ru)
            {
                _cachedRangeVal = defRange;
                _cachedRangeRu = ru;
                int feet = Mathf.RoundToInt(defRange * 5f);
                _cachedRangeCaption = ru
                    ? $"Дальность зрения: {defRange:0.#} тайл. ({feet} фт)"
                    : $"Vision range: {defRange:0.#} tiles ({feet} ft)";
            }

            float nextDefRange = DrawSliderRow(_cachedRangeCaption, defRange, 4f, 60f, 0.5f);
            if (Mathf.Abs(nextDefRange - defRange) > 0.0001f)
            {
                _settings.DefaultVisionRangeTiles.Value = nextDefRange;
                if (_settings.CaptureRangeTiles.Value < nextDefRange)
                    _settings.CaptureRangeTiles.Value = Mathf.Clamp(nextDefRange, 10f, 60f);
            }

            if (UsesVisionLimit)
                GUILayout.Label(
                    L("Toggle Vision Limit is active for a source. Using the miniature's vision range.",
                      "Toggle Vision Limit активен для источника. Используется дальность миниатюры."),
                    _mutedStyle);

            float fadeRange = _settings.RangeFadeTiles.Value;
            if (_cachedFadeCaption == null || Math.Abs(_cachedFadeVal - fadeRange) > 0.0001f || _cachedFadeRu != ru)
            {
                _cachedFadeVal = fadeRange;
                _cachedFadeRu = ru;
                _cachedFadeCaption = ru
                    ? $"Затухание границы: {fadeRange:0.0} тайл."
                    : $"Edge fade: {fadeRange:0.0} tiles";
            }

            float nextFadeRange = DrawSliderRow(_cachedFadeCaption, fadeRange, 0.2f, 10f, 0.1f);
            if (Mathf.Abs(nextFadeRange - fadeRange) > 0.0001f)
                _settings.RangeFadeTiles.Value = nextFadeRange;

            GUILayout.EndVertical();
        }

        private void DrawQualityCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(L("Local Graphics", "Локальная графика"), _sectionStyle);

            GUILayout.Label(L("Render Method", "Метод рендера"), _mutedStyle);
            FoVRenderBackend backend = _settings.RenderBackend.Value;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(L("Shadow Map / PCSS", "Карта / PCSS"), backend == FoVRenderBackend.Custom ? _activeButtonStyle : _buttonStyle) &&
                backend != FoVRenderBackend.Custom)
                _settings.RenderBackend.Value = FoVRenderBackend.Custom;
            if (GUILayout.Button(L("Native", "Нативный"), backend == FoVRenderBackend.Native ? _activeButtonStyle : _buttonStyle) &&
                backend != FoVRenderBackend.Native)
                _settings.RenderBackend.Value = FoVRenderBackend.Native;
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            if (_settings.RenderBackend.Value == FoVRenderBackend.Native)
            {
                GUILayout.Label(L("Native Shadow Filter", "Фильтр нативных теней"), _mutedStyle);
                NativeShadowQuality nativeQuality = _settings.NativeShadows.Value;
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(L("Soft", "Мягкие"), nativeQuality == NativeShadowQuality.Soft ? _activeButtonStyle : _buttonStyle) &&
                    nativeQuality != NativeShadowQuality.Soft)
                    _settings.NativeShadows.Value = NativeShadowQuality.Soft;
                if (GUILayout.Button(L("Hard", "Жёсткие"), nativeQuality == NativeShadowQuality.Hard ? _activeButtonStyle : _buttonStyle) &&
                    nativeQuality != NativeShadowQuality.Hard)
                    _settings.NativeShadows.Value = NativeShadowQuality.Hard;
                GUILayout.EndHorizontal();

                GUILayout.Space(4f);
                if (QualitySettings.shadows == ShadowQuality.Disable)
                {
                    GUILayout.Label(
                        L("Shadows are disabled in TaleSpire graphics settings. Enable shadows or switch to Shadow Map / PCSS.",
                          "Тени отключены в настройках TaleSpire. Включите тени в игре или выберите «Карта / PCSS»."),
                        _mutedStyle);
                }
                else
                {
                    GUILayout.Label(
                        L("Shadow resolution and distance are controlled by TaleSpire graphics settings.",
                          "Разрешение и дистанция теней задаются настройками графики TaleSpire."),
                        _mutedStyle);
                }

                GUILayout.EndVertical();
                return;
            }

            GUILayout.Label(L("Shadow Filter", "Фильтр теней"), _mutedStyle);
            PcfQuality currentPcf = _settings.PcfQualityMode.Value;
            GUILayout.BeginHorizontal();
            DrawPcfButton(L("Fast (1)", "Быстро (1)"), PcfQuality.Fast1Tap, currentPcf);
            DrawPcfButton(L("Balanced (4)", "Баланс (4)"), PcfQuality.Balanced5Tap, currentPcf);
            DrawPcfButton(L("Smooth (9)", "Плавно (9)"), PcfQuality.Smooth9Tap, currentPcf);
            DrawPcfButton("PCSS", PcfQuality.Pcss, currentPcf);
            GUILayout.EndHorizontal();

            if (currentPcf == PcfQuality.Pcss)
                DrawPcssQuality();

            GUILayout.Space(2f);
            GUILayout.Label(L("Shadow Map Resolution", "Разрешение карты теней"), _mutedStyle);
            CubemapResolutionOption currentRes = _settings.CubemapResolution.Value;
            GUILayout.BeginHorizontal();
            DrawResolutionButton("256", CubemapResolutionOption.Res256, currentRes);
            DrawResolutionButton("512", CubemapResolutionOption.Res512, currentRes);
            DrawResolutionButton("1024", CubemapResolutionOption.Res1024, currentRes);
            GUILayout.EndHorizontal();

            GUILayout.Label(L("Movement Updates", "Обновление при движении"), _mutedStyle);
            DragUpdateMode dragMode = _settings.DragMode.Value;
            GUILayout.BeginHorizontal();
            DrawDragModeButton(L("On Stop", "При стопе"), DragUpdateMode.OnStop, dragMode);
            DrawDragModeButton(L("15 Hz", "15 Гц"), DragUpdateMode.Reduced, dragMode);
            DrawDragModeButton(L("30 Hz", "30 Гц"), DragUpdateMode.Smooth, dragMode);
            DrawDragModeButton(L("60 Hz", "60 Гц"), DragUpdateMode.Smooth60Hz, dragMode);
            DrawDragModeButton(L("Instant", "Сразу"), DragUpdateMode.Immediate, dragMode);
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private void DrawModeButton(string label, VisionSourceMode mode, VisionSourceMode current)
        {
            if (GUILayout.Button(label, mode == current ? _activeButtonStyle : _buttonStyle) && mode != current)
                _settings.SourceMode.Value = mode;
        }

        private void DrawPcfButton(string label, PcfQuality quality, PcfQuality current)
        {
            if (GUILayout.Button(label, quality == current ? _activeButtonStyle : _buttonStyle) && quality != current)
                _settings.PcfQualityMode.Value = quality;
        }

        private void DrawPcssQuality()
        {
            GUILayout.Label(L("PCSS Render Resolution", "Качество рендера PCSS"), _mutedStyle);
            var current = _settings.PcssResolution.Value;
            bool supportsHalf = ScreenSpaceFoVRenderer.SupportsHalfResolution;
            GUILayout.BeginHorizontal();
            bool wasEnabled = GUI.enabled;
            GUI.enabled = wasEnabled && supportsHalf;
            if (GUILayout.Button(L("Low · 50%", "Низкое · 50%"), supportsHalf && current == PcssRenderResolution.Half ? _activeButtonStyle : _buttonStyle) &&
                current != PcssRenderResolution.Half)
                _settings.PcssResolution.Value = PcssRenderResolution.Half;
            GUI.enabled = wasEnabled;
            if (GUILayout.Button(L("High · 100%", "Высокое · 100%"), !supportsHalf || current != PcssRenderResolution.Half ? _activeButtonStyle : _buttonStyle) &&
                current != PcssRenderResolution.Full)
                _settings.PcssResolution.Value = PcssRenderResolution.Full;
            GUILayout.EndHorizontal();
        }

        private void DrawDragModeButton(string label, DragUpdateMode mode, DragUpdateMode current)
        {
            if (GUILayout.Button(label, mode == current ? _activeButtonStyle : _buttonStyle) && mode != current)
                _settings.DragMode.Value = mode;
        }

        private void DrawResolutionButton(string label, CubemapResolutionOption res, CubemapResolutionOption current)
        {
            if (GUILayout.Button(label, res == current ? _activeButtonStyle : _buttonStyle) && res != current)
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
            _accentTex = MakeSolidTexture(new Color(0.16f, 0.37f, 0.53f, 1.0f));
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
                fontSize = 19,
                fontStyle = FontStyle.Bold
            };
            _headerStyle.normal.textColor = new Color(0.92f, 0.95f, 0.99f);

            _sectionStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold
            };
            _sectionStyle.normal.textColor = new Color(0.76f, 0.87f, 0.98f);

            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(12, 12, 10, 12)
            };
            _cardStyle.normal.background = _cardTex;

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                wordWrap = true
            };
            _labelStyle.normal.textColor = new Color(0.90f, 0.92f, 0.95f);

            _mutedStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                wordWrap = true
            };
            _mutedStyle.normal.textColor = new Color(0.68f, 0.74f, 0.82f);

            _buttonStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize = 13,
                richText = false,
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

            _langButtonStyle = new GUIStyle(_buttonStyle)
            {
                fontSize = 11,
                padding = new RectOffset(3, 3, 2, 2)
            };

            _langActiveButtonStyle = new GUIStyle(_activeButtonStyle)
            {
                fontSize = 11,
                padding = new RectOffset(3, 3, 2, 2)
            };

            _nameFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 14,
                richText = false,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(6, 6, 4, 4)
            };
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
            if (_blockerCanvasObj != null)
            {
                UnityEngine.Object.Destroy(_blockerCanvasObj);
                _blockerCanvasObj = null;
                _blockerRect = null;
            }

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

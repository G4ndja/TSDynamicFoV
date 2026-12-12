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
    /// Draggable settings window for TSDynamicFoV styled after the unified TaleSpire dark-slate suite
    /// (1px bordered cards, custom sliders with RMB reset, EN/RU header toggle, adaptive height,
    /// unique WindowId, and EventType.Layout snapshotting to prevent IMGUI control mismatches).
    /// </summary>
    public sealed class FoVSettingsWindow : IDisposable
    {
        private enum RebindTarget
        {
            None = 0,
            Toggle = 1,
            Settings = 2
        }

        private enum Tab { Presets, Graphics, Controls }

        // Unique deterministic WindowId ("FoV1") so opening alongside TSCustomLut / TSDynamicLights never collides.
        private const int WindowId = 0x466F5631;
        private const float WindowWidth = 404f;

        private static readonly string VersionLabel = "v" + Plugin.PluginVersion;
        private static readonly string[] PercentLabels = BuildPercentLabels();
        private static readonly PresetLibrary DefaultPresets = PresetLibrary.Defaults();
        private static readonly GUIContent SliderMeasureContent = new GUIContent("mmmm");

        // Pre-allocated GUILayoutOption arrays (zero per-frame OnGUI array allocations).
        private static readonly GUILayoutOption[] OptEmpty = Array.Empty<GUILayoutOption>();
        private static readonly GUILayoutOption[] OptH18 = { GUILayout.Height(18f) };
        private static readonly GUILayoutOption[] OptH20 = { GUILayout.Height(20f) };
        private static readonly GUILayoutOption[] OptH22 = { GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptH24 = { GUILayout.Height(24f) };
        private static readonly GUILayoutOption[] OptH26 = { GUILayout.Height(26f) };
        private static readonly GUILayoutOption[] OptH28 = { GUILayout.Height(28f) };
        private static readonly GUILayoutOption[] OptDivider = { GUILayout.Height(1f), GUILayout.ExpandWidth(true) };
        private static readonly GUILayoutOption[] OptLangBtn = { GUILayout.Width(36f), GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptCloseBtn = { GUILayout.Width(26f), GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptRefreshBtn = { GUILayout.Width(96f), GUILayout.Height(28f) };
        private static readonly GUILayoutOption[] OptClearKeyBtn = { GUILayout.Width(24f), GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptHotkeyLabel = { GUILayout.Width(116f), GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptSliderLabel = { GUILayout.Width(122f), GUILayout.Height(18f) };
        private static readonly GUILayoutOption[] OptSliderValue = { GUILayout.Width(46f), GUILayout.Height(18f) };
        private static readonly GUILayoutOption[] OptRangeValue = { GUILayout.Width(96f), GUILayout.Height(18f) };
        private static readonly GUILayoutOption[] OptNameField = { GUILayout.MinWidth(90f), GUILayout.Height(24f) };
        private static readonly GUILayoutOption[] OptInlineBtn = { GUILayout.ExpandWidth(false), GUILayout.Height(24f) };

        private readonly FoVSettings _settings;
        private readonly Action _onRecaptureRequested;
        private readonly PresetSession _presets;
        private readonly Action<PresetLibrary> _editPresets;

        private Tab _tab;
        private bool _renaming;
        private bool _focusName;
        private bool _clearFocusPending;
        private string _nameDraft;

        // Snapshot of layout-affecting state captured on EventType.Layout so Repaint always matches Layout.
        private Tab _layoutTab;
        private bool _layoutRenaming;
        private bool _layoutHasRemote;
        private FoVRenderBackend _layoutBackend;
        private PcfQuality _layoutPcf;
        private bool _layoutUsesVisionLimit;
        private bool _layoutIsRebinding;
        private bool _layoutSnapshotReady;

        private Rect _windowRect = new Rect(24f, 90f, WindowWidth, 390f);
        private Vector2 _scrollPos;
        private readonly GUI.WindowFunction _drawWindow;
        private bool _isOpen;
        private bool _stylesInitialized;
        private RebindTarget _rebindingTarget = RebindTarget.None;
        private int _suppressHotkeysUntilFrame = -1;
        private int _escapedFrame = -1;

        // Cached dynamic strings to avoid per-frame allocations while open.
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
        private string _cachedRangeValueText;
        private float _cachedFadeVal = float.NaN;
        private bool _cachedFadeRu;
        private string _cachedFadeValueText;

        private GameObject _blockerCanvasObj;
        private RectTransform _blockerRect;

        // Unified dark-slate UI textures (1px bordered, matching TSCustomLut)
        private Texture2D _texWindow;
        private Texture2D _texCard;
        private Texture2D _texSubCard;
        private Texture2D _texBtn;
        private Texture2D _texBtnHover;
        private Texture2D _texAccent;
        private Texture2D _texAccentHover;
        private Texture2D _texDivider;
        private Texture2D _texSliderTrack;
        private Texture2D _texSliderThumb;
        private Texture2D _texSliderThumbActive;
        private Texture2D _texField;
        private Font _font;

        private GUIStyle _windowStyle;
        private GUIStyle _cardStyle;
        private GUIStyle _subCardStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _versionStyle;
        private GUIStyle _sectionStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _valueStyle;
        private GUIStyle _mutedStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _activeButtonStyle;
        private GUIStyle _smallButtonStyle;
        private GUIStyle _dividerStyle;
        private GUIStyle _sliderStyle;
        private GUIStyle _sliderThumbStyle;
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
                    _layoutSnapshotReady = false;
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
            _drawWindow = DrawWindowContents;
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

        private float ComputeDesiredHeight()
        {
            Tab activeTab = _layoutSnapshotReady ? _layoutTab : _tab;
            bool renaming = _layoutSnapshotReady ? _layoutRenaming : _renaming;
            FoVRenderBackend backend = _layoutSnapshotReady ? _layoutBackend : _settings.RenderBackend.Value;
            PcfQuality pcf = _layoutSnapshotReady ? _layoutPcf : _settings.PcfQualityMode.Value;
            bool usesLimit = _layoutSnapshotReady ? _layoutUsesVisionLimit : UsesVisionLimit;
            bool isRebinding = _layoutSnapshotReady ? _layoutIsRebinding : (_rebindingTarget != RebindTarget.None);

            float desired;
            switch (activeTab)
            {
                case Tab.Presets:
                    desired = renaming ? 452f : 408f;
                    break;
                case Tab.Graphics:
                    if (backend == FoVRenderBackend.Native)
                        desired = 316f;
                    else
                        desired = pcf == PcfQuality.Pcss ? 438f : 376f;
                    break;
                default: // Controls
                    desired = 424f + (usesLimit ? 32f : 0f) + (isRebinding ? 22f : 0f);
                    break;
            }

            float maxHeight = Mathf.Max(260f, Screen.height - 40f);
            return Mathf.Min(desired, maxHeight);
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

            if (currentEvent != null && (currentEvent.type == EventType.Layout || !_layoutSnapshotReady))
            {
                _layoutTab = _tab;
                _layoutRenaming = _renaming && !_presets.HasRemote;
                _layoutHasRemote = _presets.HasRemote;
                _layoutBackend = _settings.RenderBackend.Value;
                _layoutPcf = _settings.PcfQualityMode.Value;
                _layoutUsesVisionLimit = UsesVisionLimit;
                _layoutIsRebinding = _rebindingTarget != RebindTarget.None;
                _layoutSnapshotReady = true;
            }

            _windowRect.width = Mathf.Min(WindowWidth, Mathf.Max(310f, Screen.width - 20f));
            _windowRect.height = ComputeDesiredHeight();
            float maxX = Mathf.Max(10f, Screen.width - _windowRect.width - 10f);
            float maxY = Mathf.Max(10f, Screen.height - _windowRect.height - 10f);
            _windowRect.x = Mathf.Clamp(_windowRect.x, 10f, maxX);
            _windowRect.y = Mathf.Clamp(_windowRect.y, 10f, maxY);

            _windowRect = GUI.Window(WindowId, _windowRect, _drawWindow, string.Empty, _windowStyle);

            _windowRect.x = Mathf.Clamp(_windowRect.x, 10f, maxX);
            _windowRect.y = Mathf.Clamp(_windowRect.y, 10f, maxY);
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

            Vector2 position = new Vector2(_windowRect.x, Screen.height - _windowRect.y);
            if (_blockerRect.anchoredPosition != position) _blockerRect.anchoredPosition = position;
            if (_blockerRect.sizeDelta != _windowRect.size) _blockerRect.sizeDelta = _windowRect.size;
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

            // Header bar (matches TSCustomLut suite design)
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label("TSDynamicFoV", _headerStyle, OptH22);
            GUILayout.Space(5f);
            GUILayout.Label(VersionLabel, _versionStyle, OptH22);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(ru ? "RU" : "EN", _smallButtonStyle, OptLangBtn))
                _settings.Language.Value = ru ? UiLanguage.En : UiLanguage.Ru;
            GUILayout.Space(3f);
            if (GUILayout.Button("×", _smallButtonStyle, OptCloseBtn))
            {
                IsOpen = false;
                ClearGuiFocus();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            GUILayout.Box(GUIContent.none, _dividerStyle, OptDivider);
            GUILayout.Space(7f);

            // Top master FoV toggle + Refresh bar (always accessible from any tab)
            DrawMasterCard();
            GUILayout.Space(7f);

            // Section tabs
            GUILayout.BeginHorizontal(OptEmpty);
            DrawTab(L("Presets", "Пресеты"), Tab.Presets);
            GUILayout.Space(3f);
            DrawTab(L("Graphics", "Графика"), Tab.Graphics);
            GUILayout.Space(3f);
            DrawTab(L("Controls", "Управление"), Tab.Controls);
            GUILayout.EndHorizontal();
            GUILayout.Space(7f);

            _scrollPos = GUILayout.BeginScrollView(_scrollPos, false, false, GUIStyle.none, GUI.skin.verticalScrollbar, GUI.skin.scrollView);
            switch (_layoutTab)
            {
                case Tab.Presets:
                    DrawPresets();
                    break;
                case Tab.Graphics:
                    DrawQualityCard();
                    break;
                case Tab.Controls:
                    DrawSourceCard();
                    GUILayout.Space(7f);
                    DrawHotkeysCard();
                    GUILayout.Space(7f);
                    if (GUILayout.Button(L("Reset Local Settings", "Сброс локальных настроек"), _buttonStyle, OptH26))
                    {
                        _rebindingTarget = RebindTarget.None;
                        _settings.ResetToDefaults();
                        _onRecaptureRequested?.Invoke();
                    }
                    break;
            }
            GUILayout.EndScrollView();

            GUI.DragWindow(new Rect(0f, 0f, Mathf.Max(80f, _windowRect.width - 78f), 32f));
        }

        private void DrawMasterCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.BeginHorizontal(OptEmpty);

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
                    ? (enabled ? $"Поле зрения: ВКЛ{keySuffix}" : $"Поле зрения: ВЫКЛ{keySuffix}")
                    : (enabled ? $"FoV: ON{keySuffix}" : $"FoV: OFF{keySuffix}");
            }

            if (GUILayout.Button(_cachedToggleText, enabled ? _activeButtonStyle : _buttonStyle, OptH28))
                _settings.Enabled.Value = !enabled;

            GUILayout.Space(4f);
            if (GUILayout.Button(L("Refresh", "Обновить"), _buttonStyle, OptRefreshBtn))
                _onRecaptureRequested?.Invoke();

            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private void DrawTab(string label, Tab tab)
        {
            if (GUILayout.Button(label, _layoutTab == tab ? _activeButtonStyle : _buttonStyle, OptH26) && _tab != tab)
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
            bool editable = !_layoutHasRemote;
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(L("Scene Preset", "Пресет сцены"), _sectionStyle, OptH18);
            string status = _presets.IsPublisher
                ? L("Players on this board follow your active preset.", "Ваш выбор видят игроки на этой доске.")
                : _layoutHasRemote
                    ? L("Visibility style is controlled by the GM.", "Видимость задаёт мастер.")
                    : _presets.Following
                        ? L("Waiting for GM presets. Using your local preset for now.", "Ожидаем пресеты мастера. Пока действует локальный пресет.")
                        : L("Using your local presets.", "Действуют ваши локальные пресеты.");
            GUILayout.Label(status, _mutedStyle);
            GUILayout.Space(5f);

            for (int i = 0; i < PresetLibrary.Count; ++i)
            {
                if (i > 0) GUILayout.Space(3f);
                bool selected = library.Selected == i;
                if (editable)
                {
                    if (GUILayout.Button(library[i].Name, selected ? _activeButtonStyle : _buttonStyle, OptH26) && !selected)
                    {
                        _renaming = false;
                        _editPresets(library.Select(i));
                        ClearGuiFocus();
                    }
                }
                else
                {
                    GUILayout.Label(library[i].Name, selected ? _activeButtonStyle : _buttonStyle, OptH26);
                }
            }
            GUILayout.EndVertical();

            GUILayout.Space(7f);

            var preset = library.Active;
            var defaultPreset = DefaultPresets[library.Selected];
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label(L("Shadow Appearance", "Вид теней"), _sectionStyle, OptH20);
            GUILayout.FlexibleSpace();
            if (editable && !_layoutRenaming && GUILayout.Button(L("Rename", "Переименовать"), _smallButtonStyle, OptH20))
            {
                _nameDraft = preset.Name;
                _renaming = _focusName = true;
            }
            GUILayout.EndHorizontal();

            if (_layoutRenaming)
            {
                GUILayout.Space(5f);
                DrawNameEditor();
            }

            GUILayout.Space(6f);
            int darkness = DrawPercentSlider(L("Darkness", "Затемнение"), preset.Darkness, defaultPreset.Darkness, editable);
            GUILayout.Space(3f);
            int desaturation = DrawPercentSlider(L("Desaturation", "Обесцвечивание"), preset.Desaturation, defaultPreset.Desaturation, editable);
            GUILayout.Space(3f);
            int tint = DrawPercentSlider(L("Cool Tint", "Холодный оттенок"), preset.CoolTint, defaultPreset.CoolTint, editable);

            if (editable && (darkness != preset.Darkness || desaturation != preset.Desaturation || tint != preset.CoolTint))
            {
                var current = _presets.Local;
                _editPresets(current.EditActive(new ShadowPreset(current.Active.Name, darkness, desaturation, tint)));
            }
            GUILayout.EndVertical();
        }

        private int DrawPercentSlider(string label, int value, int defaultValue, bool editable)
        {
            int clamped = Mathf.Clamp(value, 0, 100);
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label(label, _labelStyle, OptSliderLabel);
            Rect labelRect = GUILayoutUtility.GetLastRect();
            Rect sliderRect = GUILayoutUtility.GetRect(SliderMeasureContent, _sliderStyle);

            Event ev = Event.current;
            bool resetRequested = false;
            if (editable && ev != null && ev.type == EventType.MouseDown && ev.button == 1 && sliderRect.Contains(ev.mousePosition))
            {
                if (GUIUtility.hotControl != 0)
                    GUIUtility.hotControl = 0;
                ev.Use();
                resetRequested = true;
            }

            bool prevEnabled = GUI.enabled;
            GUI.enabled = prevEnabled && editable;
            int next = Mathf.RoundToInt(GUI.HorizontalSlider(sliderRect, clamped, 0f, 100f, _sliderStyle, _sliderThumbStyle));
            GUI.enabled = prevEnabled;

            int shown = resetRequested ? Mathf.Clamp(defaultValue, 0, 100) : Mathf.Clamp(next, 0, 100);
            GUILayout.Label(PercentLabels[shown], _valueStyle, OptSliderValue);
            Rect valRect = GUILayoutUtility.GetLastRect();
            GUILayout.EndHorizontal();

            if (editable && !resetRequested && ev != null && ev.type == EventType.MouseDown && ev.button == 1)
            {
                float yMin = Mathf.Min(labelRect.yMin, sliderRect.yMin);
                float yMax = Mathf.Max(labelRect.yMax, sliderRect.yMax);
                var rowRect = new Rect(labelRect.xMin, yMin, valRect.xMax - labelRect.xMin, yMax - yMin);
                if (rowRect.Contains(ev.mousePosition))
                {
                    if (GUIUtility.hotControl != 0)
                        GUIUtility.hotControl = 0;
                    ev.Use();
                    resetRequested = true;
                }
            }

            return resetRequested ? defaultValue : (editable ? next : clamped);
        }

        private void DrawNameEditor()
        {
            GUILayout.BeginVertical(_subCardStyle);
            GUILayout.BeginHorizontal(OptEmpty);
            GUI.SetNextControlName("FoVPresetName");
            Event ev = Event.current;
            bool enter = ev != null && ev.type == EventType.KeyDown &&
                (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter);
            bool escape = ev != null && ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Escape;
            _nameDraft = GUILayout.TextField(_nameDraft ?? string.Empty, ShadowPreset.MaxNameLength, _nameFieldStyle, OptNameField);
            if (_focusName && ev != null && ev.type == EventType.Repaint)
            {
                GUI.FocusControl("FoVPresetName");
                _focusName = false;
            }
            string name = _nameDraft.Trim();
            bool valid = ShadowPreset.IsValidName(name);
            if ((enter || escape) && ev != null && ev.type != EventType.Used)
            {
                if (escape)
                    _escapedFrame = Time.frameCount;
                ev.Use();
            }
            GUILayout.Space(4f);
            bool prevEnabled = GUI.enabled;
            GUI.enabled = prevEnabled && valid;
            bool save = GUILayout.Button(L("Save", "Сохранить"), _activeButtonStyle, OptInlineBtn) || (valid && enter);
            GUI.enabled = prevEnabled;
            GUILayout.Space(3f);
            bool cancel = GUILayout.Button(L("Cancel", "Отмена"), _smallButtonStyle, OptInlineBtn) || escape;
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
            GUILayout.EndVertical();
        }

        private void DrawQualityCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(L("Local Graphics", "Локальная графика"), _sectionStyle, OptH18);
            GUILayout.Space(5f);

            GUILayout.Label(L("Render Method", "Метод рендера"), _mutedStyle);
            GUILayout.Space(2f);
            GUILayout.BeginHorizontal(OptEmpty);
            if (GUILayout.Button(L("Shadow Map / PCSS", "Карта / PCSS"), _layoutBackend == FoVRenderBackend.Custom ? _activeButtonStyle : _buttonStyle, OptH24) &&
                _settings.RenderBackend.Value != FoVRenderBackend.Custom)
                _settings.RenderBackend.Value = FoVRenderBackend.Custom;
            GUILayout.Space(3f);
            if (GUILayout.Button(L("Native", "Нативный"), _layoutBackend == FoVRenderBackend.Native ? _activeButtonStyle : _buttonStyle, OptH24) &&
                _settings.RenderBackend.Value != FoVRenderBackend.Native)
                _settings.RenderBackend.Value = FoVRenderBackend.Native;
            GUILayout.EndHorizontal();

            GUILayout.Space(7f);
            if (_layoutBackend == FoVRenderBackend.Native)
            {
                GUILayout.Label(L("Native Shadow Filter", "Фильтр нативных теней"), _mutedStyle);
                GUILayout.Space(2f);
                NativeShadowQuality nativeQuality = _settings.NativeShadows.Value;
                GUILayout.BeginHorizontal(OptEmpty);
                if (GUILayout.Button(L("Soft", "Мягкие"), nativeQuality == NativeShadowQuality.Soft ? _activeButtonStyle : _buttonStyle, OptH24) &&
                    nativeQuality != NativeShadowQuality.Soft)
                    _settings.NativeShadows.Value = NativeShadowQuality.Soft;
                GUILayout.Space(3f);
                if (GUILayout.Button(L("Hard", "Жёсткие"), nativeQuality == NativeShadowQuality.Hard ? _activeButtonStyle : _buttonStyle, OptH24) &&
                    nativeQuality != NativeShadowQuality.Hard)
                    _settings.NativeShadows.Value = NativeShadowQuality.Hard;
                GUILayout.EndHorizontal();

                GUILayout.Space(6f);
                string nativeNote = QualitySettings.shadows == ShadowQuality.Disable
                    ? L("Shadows are disabled in TaleSpire graphics settings. Enable shadows or switch to Shadow Map / PCSS.",
                        "Тени отключены в настройках TaleSpire. Включите тени в игре или выберите «Карта / PCSS».")
                    : L("Shadow resolution and distance are controlled by TaleSpire graphics settings.",
                        "Разрешение и дистанция теней задаются настройками графики TaleSpire.");
                GUILayout.Label(nativeNote, _mutedStyle);

                GUILayout.EndVertical();
                return;
            }

            GUILayout.Label(L("Shadow Filter", "Фильтр теней"), _mutedStyle);
            GUILayout.Space(2f);
            GUILayout.BeginHorizontal(OptEmpty);
            DrawPcfButton(L("Fast (1)", "Быстро (1)"), PcfQuality.Fast1Tap, _layoutPcf);
            GUILayout.Space(3f);
            DrawPcfButton(L("Bal. (4)", "Баланс (4)"), PcfQuality.Balanced5Tap, _layoutPcf);
            GUILayout.Space(3f);
            DrawPcfButton(L("Smooth (9)", "Плавно (9)"), PcfQuality.Smooth9Tap, _layoutPcf);
            GUILayout.Space(3f);
            DrawPcfButton("PCSS", PcfQuality.Pcss, _layoutPcf);
            GUILayout.EndHorizontal();

            if (_layoutPcf == PcfQuality.Pcss)
            {
                GUILayout.Space(6f);
                DrawPcssQuality();
            }

            GUILayout.Space(7f);
            GUILayout.Label(L("Shadow Map Resolution", "Разрешение карты теней"), _mutedStyle);
            GUILayout.Space(2f);
            CubemapResolutionOption currentRes = _settings.CubemapResolution.Value;
            GUILayout.BeginHorizontal(OptEmpty);
            DrawResolutionButton("256", CubemapResolutionOption.Res256, currentRes);
            GUILayout.Space(3f);
            DrawResolutionButton("512", CubemapResolutionOption.Res512, currentRes);
            GUILayout.Space(3f);
            DrawResolutionButton("1024", CubemapResolutionOption.Res1024, currentRes);
            GUILayout.EndHorizontal();

            GUILayout.Space(7f);
            GUILayout.Label(L("Movement Updates", "Обновление при движении"), _mutedStyle);
            GUILayout.Space(2f);
            DragUpdateMode dragMode = _settings.DragMode.Value;
            GUILayout.BeginHorizontal(OptEmpty);
            DrawDragModeButton(L("Stop", "Стоп"), DragUpdateMode.OnStop, dragMode);
            GUILayout.Space(3f);
            DrawDragModeButton(L("15 Hz", "15 Гц"), DragUpdateMode.Reduced, dragMode);
            GUILayout.Space(3f);
            DrawDragModeButton(L("30 Hz", "30 Гц"), DragUpdateMode.Smooth, dragMode);
            GUILayout.Space(3f);
            DrawDragModeButton(L("60 Hz", "60 Гц"), DragUpdateMode.Smooth60Hz, dragMode);
            GUILayout.Space(3f);
            DrawDragModeButton(L("Instant", "Сразу"), DragUpdateMode.Immediate, dragMode);
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private void DrawPcssQuality()
        {
            GUILayout.BeginVertical(_subCardStyle);
            GUILayout.Label(L("PCSS Render Resolution", "Качество рендера PCSS"), _mutedStyle);
            GUILayout.Space(3f);
            var current = _settings.PcssResolution.Value;
            bool supportsHalf = ScreenSpaceFoVRenderer.SupportsHalfResolution;
            GUILayout.BeginHorizontal(OptEmpty);
            bool wasEnabled = GUI.enabled;
            GUI.enabled = wasEnabled && supportsHalf;
            if (GUILayout.Button(L("Low · 50%", "Низкое · 50%"), supportsHalf && current == PcssRenderResolution.Half ? _activeButtonStyle : _buttonStyle, OptH24) &&
                current != PcssRenderResolution.Half)
                _settings.PcssResolution.Value = PcssRenderResolution.Half;
            GUI.enabled = wasEnabled;
            GUILayout.Space(3f);
            if (GUILayout.Button(L("High · 100%", "Высокое · 100%"), !supportsHalf || current != PcssRenderResolution.Half ? _activeButtonStyle : _buttonStyle, OptH24) &&
                current != PcssRenderResolution.Full)
                _settings.PcssResolution.Value = PcssRenderResolution.Full;
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private void DrawSourceCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(L("Vision Sources", "Источники зрения"), _sectionStyle, OptH18);
            GUILayout.Space(5f);

            VisionSourceMode currentMode = _settings.SourceMode.Value;
            GUILayout.BeginHorizontal(OptEmpty);
            DrawModeButton(L("Auto", "Авто"), VisionSourceMode.Auto, currentMode);
            GUILayout.Space(3f);
            DrawModeButton(L("Selected", "Выбранная"), VisionSourceMode.SelectedOnly, currentMode);
            GUILayout.Space(3f);
            DrawModeButton(L("Owned", "Мои"), VisionSourceMode.OwnedCreatures, currentMode);
            GUILayout.Space(3f);
            DrawModeButton(L("Party", "Партия"), VisionSourceMode.ActiveParty, currentMode);
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            bool gmPreview = _settings.GmPreviewSelected.Value;
            string gmPreviewLabel = gmPreview
                ? L("GM Preview (Selected): ON", "Превью ГМ (по выбранной): ВКЛ")
                : L("GM Preview (Selected): OFF", "Превью ГМ (по выбранной): ВЫКЛ");
            if (GUILayout.Button(gmPreviewLabel, gmPreview ? _activeButtonStyle : _buttonStyle, OptH24))
                _settings.GmPreviewSelected.Value = !gmPreview;

            GUILayout.Space(6f);
            bool ru = IsRu;
            float defRange = _settings.DefaultVisionRangeTiles.Value;
            if (_cachedRangeValueText == null || Math.Abs(_cachedRangeVal - defRange) > 0.0001f || _cachedRangeRu != ru)
            {
                _cachedRangeVal = defRange;
                _cachedRangeRu = ru;
                int feet = Mathf.RoundToInt(defRange * 5f);
                _cachedRangeValueText = ru ? $"{defRange:0.#} т ({feet} фт)" : $"{defRange:0.#} t ({feet} ft)";
            }

            float nextDefRange = DrawFloatSlider(
                L("Vision Range", "Дальность зрения"),
                _cachedRangeValueText,
                defRange,
                4f,
                60f,
                0.5f,
                60f,
                OptRangeValue);
            if (Mathf.Abs(nextDefRange - defRange) > 0.0001f)
            {
                _settings.DefaultVisionRangeTiles.Value = nextDefRange;
                if (_settings.CaptureRangeTiles.Value < nextDefRange)
                    _settings.CaptureRangeTiles.Value = Mathf.Clamp(nextDefRange, 10f, 60f);
            }

            if (_layoutUsesVisionLimit)
            {
                GUILayout.Space(2f);
                GUILayout.Label(
                    L("Toggle Vision Limit is active — using the miniature's vision range.",
                      "Toggle Vision Limit активен — используется дальность миниатюры."),
                    _mutedStyle);
            }

            GUILayout.Space(4f);
            float fadeRange = _settings.RangeFadeTiles.Value;
            if (_cachedFadeValueText == null || Math.Abs(_cachedFadeVal - fadeRange) > 0.0001f || _cachedFadeRu != ru)
            {
                _cachedFadeVal = fadeRange;
                _cachedFadeRu = ru;
                _cachedFadeValueText = ru ? $"{fadeRange:0.0} тайл." : $"{fadeRange:0.0} tiles";
            }

            float nextFadeRange = DrawFloatSlider(
                L("Edge Fade", "Затухание края"),
                _cachedFadeValueText,
                fadeRange,
                0.2f,
                10f,
                0.1f,
                2.5f,
                OptRangeValue);
            if (Mathf.Abs(nextFadeRange - fadeRange) > 0.0001f)
                _settings.RangeFadeTiles.Value = nextFadeRange;

            GUILayout.EndVertical();
        }

        private float DrawFloatSlider(
            string label,
            string valueText,
            float value,
            float min,
            float max,
            float step,
            float defaultValue,
            GUILayoutOption[] valueOpts)
        {
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label(label, _labelStyle, OptSliderLabel);
            Rect labelRect = GUILayoutUtility.GetLastRect();
            Rect sliderRect = GUILayoutUtility.GetRect(SliderMeasureContent, _sliderStyle);

            Event ev = Event.current;
            bool resetRequested = false;
            if (ev != null && ev.type == EventType.MouseDown && ev.button == 1 && sliderRect.Contains(ev.mousePosition))
            {
                if (GUIUtility.hotControl != 0)
                    GUIUtility.hotControl = 0;
                ev.Use();
                resetRequested = true;
            }

            float next = GUI.HorizontalSlider(sliderRect, value, min, max, _sliderStyle, _sliderThumbStyle);
            if (step > 0f)
                next = Mathf.Round(next / step) * step;
            next = Mathf.Clamp(next, min, max);

            GUILayout.Label(valueText, _valueStyle, valueOpts);
            Rect valRect = GUILayoutUtility.GetLastRect();
            GUILayout.EndHorizontal();

            if (!resetRequested && ev != null && ev.type == EventType.MouseDown && ev.button == 1)
            {
                float yMin = Mathf.Min(labelRect.yMin, sliderRect.yMin);
                float yMax = Mathf.Max(labelRect.yMax, sliderRect.yMax);
                var rowRect = new Rect(labelRect.xMin, yMin, valRect.xMax - labelRect.xMin, yMax - yMin);
                if (rowRect.Contains(ev.mousePosition))
                {
                    if (GUIUtility.hotControl != 0)
                        GUIUtility.hotControl = 0;
                    ev.Use();
                    resetRequested = true;
                }
            }

            return resetRequested ? defaultValue : next;
        }

        private void DrawHotkeysCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(L("Hotkeys", "Горячие клавиши"), _sectionStyle, OptH18);
            GUILayout.Space(5f);

            DrawHotkeyBindRow(
                L("Toggle FoV:", "Вкл / выкл FoV:"),
                RebindTarget.Toggle,
                _settings.ToggleHotkey,
                ref _cachedBindToggleKey,
                ref _cachedBindToggleText);
            GUILayout.Space(4f);
            DrawHotkeyBindRow(
                L("Settings Menu:", "Окно настроек:"),
                RebindTarget.Settings,
                _settings.SettingsHotkey,
                ref _cachedBindSettingsKey,
                ref _cachedBindSettingsText);

            if (_layoutIsRebinding)
            {
                GUILayout.Space(4f);
                GUILayout.Label(L("Press any key (Esc to cancel)", "Нажмите любую клавишу (Esc — отмена)"), _mutedStyle);
            }

            GUILayout.EndVertical();
        }

        private void DrawHotkeyBindRow(
            string label,
            RebindTarget target,
            BepInEx.Configuration.ConfigEntry<KeyCode> entry,
            ref KeyCode cachedKey,
            ref string cachedKeyName)
        {
            KeyCode currentKey = entry.Value;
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

            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label(label, _labelStyle, OptHotkeyLabel);
            if (GUILayout.Button(keyText, capturing ? _activeButtonStyle : _buttonStyle, OptH22))
                _rebindingTarget = capturing ? RebindTarget.None : target;
            GUILayout.Space(3f);
            if (GUILayout.Button("×", _smallButtonStyle, OptClearKeyBtn))
            {
                if (capturing)
                    _rebindingTarget = RebindTarget.None;
                entry.Value = KeyCode.None;
            }
            GUILayout.EndHorizontal();
        }

        private void DrawModeButton(string label, VisionSourceMode mode, VisionSourceMode current)
        {
            if (GUILayout.Button(label, mode == current ? _activeButtonStyle : _buttonStyle, OptH24) && mode != current)
                _settings.SourceMode.Value = mode;
        }

        private void DrawPcfButton(string label, PcfQuality quality, PcfQuality current)
        {
            if (GUILayout.Button(label, quality == current ? _activeButtonStyle : _buttonStyle, OptH24) && quality != current)
                _settings.PcfQualityMode.Value = quality;
        }

        private void DrawDragModeButton(string label, DragUpdateMode mode, DragUpdateMode current)
        {
            if (GUILayout.Button(label, mode == current ? _activeButtonStyle : _buttonStyle, OptH24) && mode != current)
                _settings.DragMode.Value = mode;
        }

        private void DrawResolutionButton(string label, CubemapResolutionOption res, CubemapResolutionOption current)
        {
            if (GUILayout.Button(label, res == current ? _activeButtonStyle : _buttonStyle, OptH24) && res != current)
                _settings.CubemapResolution.Value = res;
        }

        private void EnsureStyles()
        {
            if (_stylesInitialized)
                return;
            _stylesInitialized = true;

            _texWindow = MakeBorderedTex(new Color32(17, 22, 31, 248), new Color32(58, 76, 102, 255));
            _texCard = MakeBorderedTex(new Color32(26, 34, 46, 255), new Color32(44, 58, 78, 255));
            _texSubCard = MakeBorderedTex(new Color32(20, 27, 37, 255), new Color32(40, 52, 70, 255));
            _texBtn = MakeBorderedTex(new Color32(34, 45, 60, 255), new Color32(52, 68, 90, 255));
            _texBtnHover = MakeBorderedTex(new Color32(44, 58, 77, 255), new Color32(72, 95, 125, 255));
            _texAccent = MakeBorderedTex(new Color32(44, 96, 144, 255), new Color32(82, 146, 202, 255));
            _texAccentHover = MakeBorderedTex(new Color32(54, 112, 166, 255), new Color32(98, 164, 220, 255));
            _texDivider = MakeSolidTex(new Color32(52, 68, 90, 180));
            _texSliderTrack = MakeSliderTrackTex();
            _texSliderThumb = MakeSliderThumbTex(new Color32(110, 174, 228, 255), new Color32(190, 224, 252, 255));
            _texSliderThumbActive = MakeSliderThumbTex(new Color32(146, 202, 248, 255), new Color32(235, 246, 255, 255));
            _texField = MakeBorderedTex(new Color32(15, 20, 28, 255), new Color32(72, 96, 128, 255));
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Segoe UI", "Arial" }, 13);

            var border1 = new RectOffset(1, 1, 1, 1);

            _windowStyle = new GUIStyle(GUI.skin.window)
            {
                font = _font,
                border = border1,
                padding = new RectOffset(11, 11, 10, 11)
            };
            _windowStyle.normal.background = _texWindow;
            _windowStyle.onNormal.background = _texWindow;
            _windowStyle.focused.background = _texWindow;
            _windowStyle.onFocused.background = _texWindow;

            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                border = border1,
                padding = new RectOffset(9, 9, 8, 8),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _cardStyle.normal.background = _texCard;
            _cardStyle.focused.background = null;

            _subCardStyle = new GUIStyle(GUI.skin.box)
            {
                border = border1,
                padding = new RectOffset(8, 8, 6, 6),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _subCardStyle.normal.background = _texSubCard;
            _subCardStyle.focused.background = null;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 15,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _headerStyle.normal.textColor = new Color32(242, 247, 254, 255);

            _versionStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                margin = new RectOffset(0, 0, 2, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _versionStyle.normal.textColor = new Color32(130, 152, 178, 255);

            _sectionStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _sectionStyle.normal.textColor = new Color32(188, 208, 232, 255);

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                margin = new RectOffset(0, 0, 1, 1),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _labelStyle.normal.textColor = new Color32(226, 235, 245, 255);

            _valueStyle = new GUIStyle(_labelStyle)
            {
                alignment = TextAnchor.MiddleRight
            };
            _valueStyle.normal.textColor = new Color32(166, 188, 212, 255);

            _mutedStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 11,
                wordWrap = true,
                margin = new RectOffset(0, 0, 1, 1),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _mutedStyle.normal.textColor = new Color32(142, 162, 186, 255);

            _buttonStyle = new GUIStyle(GUI.skin.button)
            {
                font = _font,
                fontSize = 12,
                richText = false,
                border = border1,
                alignment = TextAnchor.MiddleCenter,
                clipping = TextClipping.Clip,
                padding = new RectOffset(6, 6, 2, 2),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _buttonStyle.normal.background = _texBtn;
            _buttonStyle.normal.textColor = new Color32(224, 234, 245, 255);
            _buttonStyle.hover.background = _texBtnHover;
            _buttonStyle.hover.textColor = Color.white;
            _buttonStyle.active.background = _texAccent;
            _buttonStyle.active.textColor = Color.white;
            _buttonStyle.focused.background = null;
            _buttonStyle.onNormal.background = null;
            _buttonStyle.onHover.background = null;
            _buttonStyle.onActive.background = null;
            _buttonStyle.onFocused.background = null;

            _activeButtonStyle = new GUIStyle(_buttonStyle);
            _activeButtonStyle.normal.background = _texAccent;
            _activeButtonStyle.normal.textColor = Color.white;
            _activeButtonStyle.hover.background = _texAccentHover;
            _activeButtonStyle.hover.textColor = Color.white;

            _smallButtonStyle = new GUIStyle(_buttonStyle)
            {
                fontSize = 11,
                padding = new RectOffset(6, 6, 2, 2)
            };

            _dividerStyle = new GUIStyle
            {
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _dividerStyle.normal.background = _texDivider;

            _sliderStyle = new GUIStyle(GUI.skin.horizontalSlider)
            {
                fixedHeight = 14f,
                margin = new RectOffset(4, 4, 3, 3),
                padding = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(1, 1, 0, 0),
                overflow = new RectOffset(0, 0, 0, 0)
            };
            _sliderStyle.normal.background = _texSliderTrack;
            _sliderStyle.focused.background = null;

            _sliderThumbStyle = new GUIStyle(GUI.skin.horizontalSliderThumb)
            {
                fixedWidth = 12f,
                fixedHeight = 14f,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(0, 0, 0, 0),
                overflow = new RectOffset(0, 0, 0, 0)
            };
            _sliderThumbStyle.normal.background = _texSliderThumb;
            _sliderThumbStyle.hover.background = _texSliderThumbActive;
            _sliderThumbStyle.active.background = _texSliderThumbActive;
            _sliderThumbStyle.focused.background = null;

            _nameFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                font = _font,
                fontSize = 12,
                richText = false,
                border = border1,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(6, 6, 3, 3),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _nameFieldStyle.normal.background = _texField;
            _nameFieldStyle.focused.background = _texField;
            _nameFieldStyle.normal.textColor = Color.white;
            _nameFieldStyle.focused.textColor = Color.white;
        }

        private static Texture2D MakeSolidTex(Color32 color)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeBorderedTex(Color32 fill, Color32 border)
        {
            var tex = new Texture2D(3, 3, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            for (int y = 0; y < 3; y++)
            {
                for (int x = 0; x < 3; x++)
                    tex.SetPixel(x, y, (x == 1 && y == 1) ? fill : border);
            }
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeSliderTrackTex()
        {
            var tex = new Texture2D(4, 14, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            var clear = new Color32(0, 0, 0, 0);
            var border = new Color32(52, 68, 90, 255);
            var fill = new Color32(15, 20, 28, 255);
            for (int y = 0; y < 14; y++)
            {
                Color32 c = (y == 5 || y == 8) ? border : ((y == 6 || y == 7) ? fill : clear);
                for (int x = 0; x < 4; x++)
                    tex.SetPixel(x, y, c);
            }
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeSliderThumbTex(Color32 fill, Color32 rim)
        {
            var tex = new Texture2D(12, 14, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            var clear = new Color32(0, 0, 0, 0);
            for (int y = 0; y < 14; y++)
            {
                for (int x = 0; x < 12; x++)
                {
                    float dx = (x - 5.5f) / 4.8f;
                    float dy = (y - 6.5f) / 5.4f;
                    float d2 = dx * dx + dy * dy;
                    if (d2 > 1.0f) tex.SetPixel(x, y, clear);
                    else if (d2 > 0.65f) tex.SetPixel(x, y, rim);
                    else tex.SetPixel(x, y, fill);
                }
            }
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

            DestroyObj(ref _texWindow);
            DestroyObj(ref _texCard);
            DestroyObj(ref _texSubCard);
            DestroyObj(ref _texBtn);
            DestroyObj(ref _texBtnHover);
            DestroyObj(ref _texAccent);
            DestroyObj(ref _texAccentHover);
            DestroyObj(ref _texDivider);
            DestroyObj(ref _texSliderTrack);
            DestroyObj(ref _texSliderThumb);
            DestroyObj(ref _texSliderThumbActive);
            DestroyObj(ref _texField);
            DestroyObj(ref _font);
            _stylesInitialized = false;
        }

        private static void DestroyObj<T>(ref T obj) where T : UnityEngine.Object
        {
            if (obj != null)
            {
                UnityEngine.Object.Destroy(obj);
                obj = null;
            }
        }
    }
}

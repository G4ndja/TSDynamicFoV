using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;
using TSDynamicFoV.Rendering;
using TSDynamicFoV.Net;
using TSDynamicFoV.Presets;
using TSDynamicFoV.TaleSpire;
using TSDynamicFoV.UI;
using UnityEngine;

namespace TSDynamicFoV
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [DefaultExecutionOrder(1000)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.akmen.talespire.dynamicfov";
        public const string PluginName = "TSDynamicFoV";
        public const string PluginVersion = "1.1.5";

        private readonly List<VisionCandidate> _candidates = new List<VisionCandidate>(32);
        private readonly List<ResolvedVisionSource> _activeSources = new List<ResolvedVisionSource>(FoVLogic.MaxSupportedSources);

        private FoVSettings _settings;
        private PresetStore _presetStore;
        private PresetSession _presets;
        private PresetPhotonSync _presetSync;
        private float _saveConfigAt = -1f;
        private bool _presetsDirty;
        private FoVShaderLoader _shaderLoader;
        private CubemapCaptureService _captureService;
        private ScreenSpaceFoVRenderer _renderer;
        private FoVSettingsWindow _settingsWindow;
        private MenuEscapeGuard _escapeGuard;

        private BoardPresentation _subscribedBoardPresentation;
        private bool _shaderReady;
        private bool _wasTargetEnabled;
        private float _currentWeight;

        public static Plugin Instance { get; private set; }
        internal static ManualLogSource LogSource { get; private set; }

        private void Awake()
        {
            Instance = this;
            LogSource = Logger;

            InjectionFlagHelper.Initialize(this, Logger);
            _settings = new FoVSettings(Config);
            _presetStore = new PresetStore(Config);
            _presets = new PresetSession(_presetStore.Load());

            // Debounce disk writes so dragging sliders in OnGUI never blocks on synchronous I/O.
            Config.SaveOnConfigSet = false;
            Config.SettingChanged += OnConfigSettingChanged;

            _presetSync = new PresetPhotonSync(_presets, Logger);

            _shaderLoader = new FoVShaderLoader();
            OccluderCaptureMeshes.Initialize(Logger);
            InteractiveZoneTracker.Initialize(Logger);
            _captureService = new CubemapCaptureService();
            _renderer = new ScreenSpaceFoVRenderer();
            _settingsWindow = new FoVSettingsWindow(_settings, _presets, EditPresets, InvalidateCapture);
            _escapeGuard = new MenuEscapeGuard(() => _settingsWindow?.SuppressEscape == true, Logger);

            if (_shaderLoader.Load(Logger))
                _shaderReady = _renderer.Initialize(_shaderLoader.FoVShader);

            BoardSessionManager.OnCurrentBoardChanged += OnCurrentBoardChanged;
            BoardSessionManager.OnBoardPresentationChanged += OnBoardPresentationChanged;
            RefreshBoardPresentationHook();

            Logger.LogInfo($"{PluginName} v{PluginVersion} initialized (shader={_shaderLoader.StatusMessage}).");
        }

        private void LateUpdate()
        {
            float now = Time.unscaledTime;
            _presetSync.Tick(now);
            if (_saveConfigAt >= 0f && now >= _saveConfigAt)
                FlushConfigToDisk();
            HandleHotkeys();

            if (!_shaderReady)
            {
                _currentWeight = 0f;
                _wasTargetEnabled = false;
                _renderer?.UpdateFrame(null, false, 0f, null, 0, null, null, _settings);
                _settingsWindow.UsesVisionLimit = false;
                return;
            }

            bool boardReady = TaleSpireVisionBridge.IsBoardReady();
            if (!boardReady)
            {
                _currentWeight = 0f;
                _wasTargetEnabled = false;
                _renderer.UpdateFrame(null, false, 0f, null, 0, null, null, _settings);
                _settingsWindow.UsesVisionLimit = false;
                return;
            }

            RefreshBoardPresentationHook();

            bool isGmMode = TaleSpireVisionBridge.IsLocalUserGm();
            int boardSyncCounter = TaleSpireVisionBridge.GetBoardSyncCounter();

            VisionSourceMode sourceMode = _settings.SourceMode.Value;
            TaleSpireVisionBridge.CollectVisionCandidates(
                sourceMode, isGmMode, 0f, _settingsWindow.IsOpen, _candidates);
            FoVLogic.SelectActiveSources(
                _candidates,
                sourceMode,
                isGmMode,
                _settings.GmPreviewSelected.Value,
                _settings.ClampedDefaultVisionRange,
                _settings.ClampedCaptureRange,
                FoVLogic.MaxSupportedSources,
                _activeSources);

            _settingsWindow.UsesVisionLimit = _settingsWindow.IsOpen &&
                _activeSources.Exists(source => source.UsingVisionLimitRange);

            bool hasActiveSources = _activeSources.Count > 0;
            bool targetEnabled = _settings.Enabled.Value && hasActiveSources;
            if (targetEnabled && !_wasTargetEnabled)
                InvalidateCapture();
            _wasTargetEnabled = targetEnabled;

            float targetWeight = targetEnabled ? 1f : 0f;
            _currentWeight = Mathf.MoveTowards(_currentWeight, targetWeight, Time.unscaledDeltaTime * _settings.ClampedFadeSpeed);

            if (targetEnabled)
            {
                BoardPresentation boardPresentation = TaleSpireVisionBridge.GetBoardPresentation();
                _captureService.UpdateCaptures(
                    _activeSources,
                    boardPresentation,
                    boardSyncCounter,
                    _settings.ClampedCaptureRange,
                    _settings.ClampedRangeFade,
                    _settings.ClampedSelfRevealRadius,
                    _settings.GetCubemapResolutionPixels(),
                    _settings.ClampedMaxCapturesPerFrame,
                    _settings.DragMode.Value,
                    Logger);
            }

            Camera mainCam = TaleSpireVisionBridge.GetMainCamera();
            bool shouldRender = _currentWeight > 0.0001f && _captureService.ValidSourceCount > 0;
            _renderer.UpdateFrame(
                mainCam,
                shouldRender,
                _currentWeight,
                _captureService.DepthCube,
                _captureService.ValidSourceCount,
                _captureService.PackedPosRange,
                _captureService.PackedParams,
                _settings,
                _presets.Current.Active,
                boardSyncCounter,
                _captureService.PackedSourceIds,
                _captureService.PackedLivePos);
        }

        private void OnConfigSettingChanged(object sender, SettingChangedEventArgs e)
        {
            _saveConfigAt = Time.unscaledTime + 0.4f;
        }

        private void EditPresets(PresetLibrary library)
        {
            if (_presets.Edit(library))
            {
                _presetsDirty = true;
                _saveConfigAt = Time.unscaledTime + 0.4f;
            }
        }

        private void FlushConfigToDisk()
        {
            try
            {
                if (_presetsDirty)
                {
                    _presetStore.Apply(_presets.Local);
                    _presetsDirty = false;
                }
                Config.Save();
                _saveConfigAt = -1f;
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                Logger.LogWarning("Could not save FoV configuration: " + ex.Message);
                _saveConfigAt = Time.unscaledTime + 10f;
            }
        }

        private void OnGUI()
        {
            _settingsWindow?.Draw();
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus)
                _settingsWindow?.OnFocusLost();
        }

        private void HandleHotkeys()
        {
            if ((_settingsWindow != null && _settingsWindow.IsCapturingHotkey) ||
                TaleSpireVisionBridge.IsTextInputFocused())
            {
                return;
            }

            KeyCode toggleKey = _settings.ToggleHotkey.Value;
            if (toggleKey != KeyCode.None && Input.GetKeyDown(toggleKey))
                _settings.Enabled.Value = !_settings.Enabled.Value;

            KeyCode settingsKey = _settings.SettingsHotkey.Value;
            if (settingsKey != KeyCode.None && Input.GetKeyDown(settingsKey) && _settingsWindow != null)
                _settingsWindow.IsOpen = !_settingsWindow.IsOpen;
        }

        private void OnCurrentBoardChanged()
        {
            _presetSync?.Dispose();
            _captureService?.ResetBoardCache();
            InteractiveZoneTracker.Clear();
            OccluderCaptureMeshes.Clear();
            TaleSpireVisionBridge.ClearCaches();
            _renderer?.InvalidateHistory();
            _wasTargetEnabled = false;
            RefreshBoardPresentationHook();
        }

        private void OnBoardPresentationChanged()
        {
            InvalidateCapture();
            RefreshBoardPresentationHook();
        }

        private void OnZoneHasPresented(ZonePresentation zone) => InvalidateCapture();

        private void InvalidateCapture()
        {
            _captureService?.MarkAllDirty();
            _renderer?.InvalidateHistory();
        }

        private void RefreshBoardPresentationHook()
        {
            BoardPresentation current = TaleSpireVisionBridge.GetBoardPresentation();
            if (ReferenceEquals(current, _subscribedBoardPresentation))
                return;

            if (_subscribedBoardPresentation != null)
            {
                try
                {
                    _subscribedBoardPresentation.OnZoneHasPresented -= OnZoneHasPresented;
                }
                catch
                {
                    // Ignore teardown unsubscribe errors
                }
                _subscribedBoardPresentation = null;
            }

            if (current != null)
            {
                try
                {
                    current.OnZoneHasPresented += OnZoneHasPresented;
                    _subscribedBoardPresentation = current;
                }
                catch
                {
                    _subscribedBoardPresentation = null;
                }
            }
        }

        private void OnDestroy()
        {
            try
            {
                BoardSessionManager.OnCurrentBoardChanged -= OnCurrentBoardChanged;
                BoardSessionManager.OnBoardPresentationChanged -= OnBoardPresentationChanged;
            }
            catch
            {
                // Ignore static unsubscribe errors during app shutdown
            }

            if (_subscribedBoardPresentation != null)
            {
                try
                {
                    _subscribedBoardPresentation.OnZoneHasPresented -= OnZoneHasPresented;
                }
                catch
                {
                    // Ignore teardown unsubscribe errors
                }
                _subscribedBoardPresentation = null;
            }

            Config.SettingChanged -= OnConfigSettingChanged;
            _presetSync?.Dispose();
            if (_saveConfigAt >= 0f || _presetsDirty)
                FlushConfigToDisk();
            _escapeGuard?.Dispose();
            _settingsWindow?.Dispose();
            _renderer?.Dispose();
            _captureService?.Dispose();
            InteractiveZoneTracker.Shutdown();
            OccluderCaptureMeshes.Shutdown();
            _shaderLoader?.Dispose();
            InjectionFlagHelper.Shutdown();

            if (Instance == this)
                Instance = null;
        }
    }
}

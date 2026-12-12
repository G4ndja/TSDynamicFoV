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
        public const string PluginVersion = "1.2.6";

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
        private NativeFoVRenderer _nativeRenderer;
        private FoVSettingsWindow _settingsWindow;
        private MenuEscapeGuard _escapeGuard;

        private BoardPresentation _subscribedBoardPresentation;
        private FoVRenderBackend? _activeBackend;
        private bool _shaderReady;
        private bool _wasTargetEnabled;
        private float _currentWeight;
        private float _releaseIdleAt = -1f;
        private bool _waitingForBoard;
        private bool _nativeFallback;
        private const float IdleReleaseDelay = 3f;

        public static Plugin Instance { get; private set; }
        internal static ManualLogSource LogSource { get; private set; }

        private void Awake()
        {
            Instance = this;
            LogSource = Logger;
            useGUILayout = false;

            InjectionFlagHelper.Initialize(this, Logger);

            // Disable automatic synchronous disk writes before binding/migrating config entries
            // so startup never stalls on repeated rewrites or throws unhandled I/O exceptions.
            Config.SaveOnConfigSet = false;
            _settings = new FoVSettings(Config);
            _presetStore = new PresetStore(Config);
            _presets = new PresetSession(_presetStore.Load());
            Config.SettingChanged += OnConfigSettingChanged;
            FlushConfigToDisk();

            _presetSync = new PresetPhotonSync(_presets, Logger);

            _shaderLoader = new FoVShaderLoader();
            OccluderCaptureMeshes.Initialize(Logger);
            InteractiveZoneTracker.Initialize(Logger);
            _captureService = new CubemapCaptureService();
            _renderer = new ScreenSpaceFoVRenderer();
            _nativeRenderer = new NativeFoVRenderer();
            _settingsWindow = new FoVSettingsWindow(_settings, _presets, EditPresets, InvalidateCapture);
            _escapeGuard = new MenuEscapeGuard(() => _settingsWindow?.SuppressEscape == true, Logger);

            if (_shaderLoader.Load(Logger))
            {
                _captureService.SetShader(_shaderLoader.FoVShader);
                _shaderReady = _renderer.Initialize(_shaderLoader.FoVShader) &&
                               _nativeRenderer.Initialize(_shaderLoader.FoVShader);
            }

            Logger.LogInfo($"{PluginName} v{PluginVersion} initialized (shader={_shaderLoader.StatusMessage}).");
        }

        private void OnEnable()
        {
            BoardSessionManager.OnCurrentBoardChanged += OnCurrentBoardChanged;
            BoardSessionManager.OnBoardPresentationChanged += OnBoardPresentationChanged;
            RefreshBoardPresentationHook();
        }

        private void LateUpdate()
        {
            float now = Time.unscaledTime;
            _presetSync.Tick(now);
            if (_saveConfigAt >= 0f && now >= _saveConfigAt)
                FlushConfigToDisk();
            HandleHotkeys();
            SyncGuiLayoutState();

            if (!_shaderReady || !TaleSpireVisionBridge.IsBoardReady())
            {
                if (!_waitingForBoard)
                {
                    _waitingForBoard = true;
                    ResetBoardRendering();
                }
                return;
            }
            _waitingForBoard = false;
            RefreshBoardPresentationHook();

            bool enabledFoV = _settings.Enabled.Value;
            ShadowPreset preset = _presets.Current.Active;
            if ((!enabledFoV && _currentWeight <= 0.0001f) ||
                (preset.Darkness == 0 && preset.Desaturation == 0 && preset.CoolTint == 0))
            {
                StopRendering();
                return;
            }

            bool isGmMode = TaleSpireVisionBridge.IsLocalUserGm();
            int boardSyncCounter = TaleSpireVisionBridge.GetBoardSyncCounter();

            VisionSourceMode sourceMode = _settings.SourceMode.Value;
            // Fade using the last valid capture. A disabled effect never needs a roster scan.
            if (enabledFoV && !(sourceMode == VisionSourceMode.Auto && isGmMode && !_settings.GmPreviewSelected.Value))
            {
                TaleSpireVisionBridge.CollectVisionCandidates(
                    sourceMode, isGmMode, 0f, includeNames: false, _candidates, boardSyncCounter);
                FoVLogic.SelectActiveSources(
                    _candidates, sourceMode, isGmMode, _settings.GmPreviewSelected.Value,
                    _settings.ClampedDefaultVisionRange, _settings.ClampedCaptureRange,
                    FoVLogic.MaxSupportedSources, _activeSources);
            }
            else
            {
                _activeSources.Clear();
            }

            _settingsWindow.UsesVisionLimit = _settingsWindow.IsOpen &&
                _activeSources.Exists(source => source.UsingVisionLimitRange);

            bool targetEnabled = enabledFoV && _activeSources.Count > 0;
            if (targetEnabled && !_wasTargetEnabled)
                InvalidateCapture();
            _wasTargetEnabled = targetEnabled;

            float targetWeight = targetEnabled ? 1f : 0f;
            _currentWeight = Mathf.MoveTowards(_currentWeight, targetWeight, Time.unscaledDeltaTime * _settings.ClampedFadeSpeed);

            if (!targetEnabled && _currentWeight <= 0.0001f)
            {
                if (!enabledFoV || (_releaseIdleAt >= 0f && now >= _releaseIdleAt))
                    StopRendering();
                else if (_activeBackend.HasValue && _releaseIdleAt < 0f)
                {
                    // Keep reusable captures briefly while the GM switches miniatures.
                    _releaseIdleAt = now + IdleReleaseDelay;
                    _renderer.Suspend();
                    _nativeRenderer.Clear();
                }
                return;
            }
            _releaseIdleAt = -1f;
            Camera mainCam = TaleSpireVisionBridge.GetMainCamera();
            FoVRenderBackend backend = _settings.RenderBackend.Value;
            bool fallback = backend == FoVRenderBackend.Native && !_nativeRenderer.CanRender(mainCam);
            if (fallback)
            {
                if (!_nativeFallback)
                    Logger.LogWarning("Native shadows unavailable. Using custom FoV until the camera supports them.");
                backend = FoVRenderBackend.Custom;
            }
            _nativeFallback = fallback;
            SwitchBackendIfNeeded(backend);

            if (backend == FoVRenderBackend.Native)
            {
                _nativeRenderer.Render(
                    mainCam,
                    targetEnabled,
                    _currentWeight,
                    _activeSources,
                    _settings,
                    preset);
                return;
            }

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
                    _settings.PcfQualityMode.Value == PcfQuality.Pcss,
                    Logger);
            }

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
                preset,
                boardSyncCounter,
                _captureService.PackedSourceIds,
                _captureService.PackedLivePos,
                _captureService.CoarseDepthCube,
                _captureService.CoarseResolution,
                _captureService.LowDepthCube,
                _captureService.LowResolution);
        }

        private void SwitchBackendIfNeeded(FoVRenderBackend backend)
        {
            if (_activeBackend == backend)
                return;

            _activeBackend = backend;
            Logger.LogInfo($"FoV render backend: {backend}");
            if (backend == FoVRenderBackend.Native)
            {
                _renderer.Suspend();
                _captureService.ReleaseGpuCache();
            }
            else
            {
                _nativeRenderer.Clear();
                InvalidateCapture();
            }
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

        private void SyncGuiLayoutState()
        {
            bool needsGui = _settingsWindow != null && _settingsWindow.NeedsGuiPass;
            if (useGUILayout != needsGui)
                useGUILayout = needsGui;
        }

        private void OnGUI()
        {
            if (_settingsWindow == null || !_settingsWindow.NeedsGuiPass)
            {
                if (useGUILayout)
                    useGUILayout = false;
                return;
            }

            _settingsWindow.Draw();
            SyncGuiLayoutState();
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus)
                _settingsWindow?.OnFocusLost();
        }

        private void HandleHotkeys()
        {
            if (_settingsWindow != null && _settingsWindow.IsCapturingHotkey) return;

            KeyCode toggleKey = _settings.ToggleHotkey.Value;
            KeyCode settingsKey = _settings.SettingsHotkey.Value;
            bool toggle = toggleKey != KeyCode.None && Input.GetKeyDown(toggleKey);
            bool menu = settingsKey != KeyCode.None && Input.GetKeyDown(settingsKey);
            if ((!toggle && !menu) || TaleSpireVisionBridge.IsTextInputFocused()) return;

            if (menu && _settingsWindow != null)
                _settingsWindow.IsOpen = !_settingsWindow.IsOpen;
            else if (toggle)
                _settings.Enabled.Value = !_settings.Enabled.Value;
        }

        private void StopRendering()
        {
            _wasTargetEnabled = false;
            _currentWeight = 0f;
            _releaseIdleAt = -1f;
            if (_settingsWindow != null) _settingsWindow.UsesVisionLimit = false;
            if (!_activeBackend.HasValue) return;
            _renderer.Suspend();
            _nativeRenderer.Clear();
            _captureService.ReleaseGpuCache();
            _activeBackend = null;
            _nativeFallback = false;
            _activeSources.Clear();
            _candidates.Clear();
        }

        private void ResetBoardRendering()
        {
            StopRendering();
            _captureService?.ResetBoardCache();
            InteractiveZoneTracker.Clear();
            OccluderCaptureMeshes.Clear();
            TaleSpireVisionBridge.ClearCaches();
        }

        private void OnCurrentBoardChanged()
        {
            _presetSync?.Dispose();
            ResetBoardRendering();
            RefreshBoardPresentationHook();
        }

        private void OnBoardPresentationChanged()
        {
            // A new presentation can reuse the board id and camera.
            ResetBoardRendering();
            RefreshBoardPresentationHook();
        }

        private void OnZoneHasPresented(ZonePresentation zone)
        {
            if (zone == null)
            {
                InvalidateCapture();
                return;
            }

            if (_captureService != null && _captureService.MarkDirtyIntersecting(zone.ZoneBoundsWithOverlap))
                _renderer?.InvalidateHistory();
        }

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

        private void OnDisable()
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

            if (_settingsWindow != null) _settingsWindow.IsOpen = false;
            useGUILayout = false;
            _presetSync?.Dispose();
            ResetBoardRendering();
            if (_saveConfigAt >= 0f || _presetsDirty)
                FlushConfigToDisk();
        }

        private void OnDestroy()
        {
            Config.SettingChanged -= OnConfigSettingChanged;
            _escapeGuard?.Dispose();
            _settingsWindow?.Dispose();
            _nativeRenderer?.Dispose();
            _renderer?.Dispose();
            _captureService?.Dispose();
            InteractiveZoneTracker.Shutdown();
            OccluderCaptureMeshes.Shutdown();
            _shaderLoader?.Dispose();
            InjectionFlagHelper.Shutdown();

            if (Instance == this)
            {
                Instance = null;
                LogSource = null;
            }
        }
    }
}

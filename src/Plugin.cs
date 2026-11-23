using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;
using TSDynamicFoV.Rendering;
using TSDynamicFoV.TaleSpire;
using TSDynamicFoV.UI;
using UnityEngine;

namespace TSDynamicFoV
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.akmen.talespire.dynamicfov";
        public const string PluginName = "TSDynamicFoV";
        public const string PluginVersion = "0.2.4";

        private readonly List<VisionCandidate> _candidates = new List<VisionCandidate>(32);
        private readonly List<ResolvedVisionSource> _activeSources = new List<ResolvedVisionSource>(FoVLogic.MaxSupportedSources);
        private readonly FoVDiagnosticsSnapshot _diagnostics = new FoVDiagnosticsSnapshot();

        private FoVSettings _settings;
        private FoVShaderLoader _shaderLoader;
        private CubemapCaptureService _captureService;
        private ScreenSpaceFoVRenderer _renderer;
        private FoVSettingsWindow _settingsWindow;

        private BoardPresentation _subscribedBoardPresentation;
        private bool _shaderReady;
        private float _currentWeight;

        public static Plugin Instance { get; private set; }
        internal static ManualLogSource LogSource { get; private set; }

        private void Awake()
        {
            Instance = this;
            LogSource = Logger;

            InjectionFlagHelper.Initialize(this, Logger);
            _settings = new FoVSettings(Config);

            _shaderLoader = new FoVShaderLoader();
            RoofCapturePatch.Initialize(Logger);
            _captureService = new CubemapCaptureService();
            _renderer = new ScreenSpaceFoVRenderer();
            _settingsWindow = new FoVSettingsWindow(_settings, InvalidateCapture);

            if (_shaderLoader.Load(Logger))
                _shaderReady = _renderer.Initialize(_shaderLoader.FoVShader);

            BoardSessionManager.OnCurrentBoardChanged += OnCurrentBoardChanged;
            BoardSessionManager.OnBoardPresentationChanged += OnBoardPresentationChanged;
            RefreshBoardPresentationHook();

            Logger.LogInfo($"{PluginName} v{PluginVersion} initialized (shader={_shaderLoader.StatusMessage}).");
        }

        private void Update()
        {
            HandleHotkeys();

            if (!_shaderReady)
            {
                _currentWeight = 0f;
                _renderer?.UpdateFrame(null, false, 0f, null, 0, null, null, _settings);
                UpdateDiagnostics(false, false, 0);
                return;
            }

            bool boardReady = TaleSpireVisionBridge.IsBoardReady();
            if (!boardReady)
            {
                _currentWeight = 0f;
                _renderer.UpdateFrame(null, false, 0f, null, 0, null, null, _settings);
                UpdateDiagnostics(false, false, 0);
                return;
            }

            RefreshBoardPresentationHook();

            bool isGmMode = TaleSpireVisionBridge.IsLocalUserGm();
            int boardSyncCounter = TaleSpireVisionBridge.GetBoardSyncCounter();

            VisionSourceMode sourceMode = _settings.SourceMode.Value;
            TaleSpireVisionBridge.CollectVisionCandidates(
                sourceMode, isGmMode, _settings.ClampedEyeHeightOffset, _settingsWindow.IsOpen, _candidates);
            FoVLogic.SelectActiveSources(
                _candidates,
                sourceMode,
                isGmMode,
                _settings.GmPreviewSelected.Value,
                _settings.ClampedDefaultVisionRange,
                _settings.ClampedCaptureRange,
                FoVLogic.MaxSupportedSources,
                _activeSources);

            bool hasActiveSources = _activeSources.Count > 0;
            bool targetEnabled = _settings.Enabled.Value && hasActiveSources;
            float targetWeight = targetEnabled ? 1f : 0f;
            _currentWeight = Mathf.MoveTowards(_currentWeight, targetWeight, Time.unscaledDeltaTime * _settings.ClampedFadeSpeed);

            if (targetEnabled)
            {
                BoardPresentation boardPresentation = TaleSpireVisionBridge.GetBoardPresentation();
                _captureService.SimplifyRoofs = _settings.SimplifyRoofs.Value;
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
                boardSyncCounter,
                _captureService.PackedSourceIds);

            UpdateDiagnostics(true, isGmMode, boardSyncCounter);
        }

        private void OnGUI()
        {
            _settingsWindow?.Draw();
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
            RoofCapturePatch.Clear();
            TaleSpireVisionBridge.ClearCaches();
            _captureService?.ResetBoardCache();
            _renderer?.InvalidateHistory();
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

        private void UpdateDiagnostics(bool boardReady, bool isGmMode, int boardSyncCounter)
        {
            if (_settingsWindow == null || !_settingsWindow.IsOpen)
                return;

            _diagnostics.BoardReady = boardReady;
            _diagnostics.IsGmMode = isGmMode;
            _diagnostics.BoardSyncCounter = boardSyncCounter;
            _diagnostics.ShaderStatus = _shaderLoader != null ? _shaderLoader.StatusMessage : "null";
            _diagnostics.RendererAttached = _renderer != null && _renderer.IsAttached;
            _diagnostics.CurrentWeight = _currentWeight;
            _diagnostics.ActiveSourceCount = boardReady ? _activeSources.Count : 0;
            _diagnostics.UsesVisionLimit = boardReady && _activeSources.Exists(source => source.UsingVisionLimitRange);
            _diagnostics.CaptureResolution = _captureService?.CaptureResolution ?? 0;
            _diagnostics.CaptureResolutionNote = _captureService?.ResolutionNote ?? string.Empty;
            _diagnostics.LastCaptureMs = _captureService != null ? _captureService.LastCaptureMs : 0d;
            _diagnostics.TotalCaptures = _captureService != null ? _captureService.TotalCaptures : 0;
            _diagnostics.PendingDirtyCount = _captureService != null ? _captureService.PendingDirtyCount : 0;
            _diagnostics.LastCaptureError = _captureService != null ? _captureService.LastError : string.Empty;

            if (_activeSources.Count == 0)
            {
                _diagnostics.ActiveSourceNames = "—";
            }
            else
            {
                int shown = Math.Min(3, _activeSources.Count);
                var parts = new string[shown];
                for (int i = 0; i < shown; i++)
                    parts[i] = _activeSources[i].Name;
                _diagnostics.ActiveSourceNames = _activeSources.Count > 3
                    ? string.Join(", ", parts) + $" (+{_activeSources.Count - 3})"
                    : string.Join(", ", parts);
            }

            _settingsWindow.UpdateDiagnostics(_diagnostics);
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

            _settingsWindow?.Dispose();
            _renderer?.Dispose();
            _captureService?.Dispose();
            RoofCapturePatch.Shutdown();
            _shaderLoader?.Dispose();
            InjectionFlagHelper.Shutdown();

            if (Instance == this)
                Instance = null;
        }
    }
}

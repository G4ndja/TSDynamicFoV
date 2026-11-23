using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Logging;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    /// <summary>
    /// Captures TaleSpire's native occluders into a floating-point cubemap
    /// strictly during Update() using BoardPresentation.CullAndRenderOccludersToCubemap.
    /// </summary>
    public sealed class CubemapCaptureService : IDisposable
    {
        public const int MaxSlots = FoVLogic.MaxSupportedSources;
        public const int OccluderLayerId = 7;

        private sealed class SlotState
        {
            public string CreatureId;
            public Vector3 CapturedEyePos;
            public int CapturedBoardCounter;
            public float CapturedRange;
            public Vector3 LastLiveEyePos;
            public double LastMotionTime;
            public double LastAttemptTime;
            public double NextMovementCaptureTime;
            public bool IsValid;
            public bool Dirty;
            public int LastUsedFrame;
        }

        private readonly SlotState[] _slots = new SlotState[MaxSlots];
        private readonly int[] _sourceToSlot = new int[MaxSlots];
        private readonly bool[] _slotClaimed = new bool[MaxSlots];
        private readonly List<int> _dirtyCaptureOrder = new List<int>(MaxSlots);
        private readonly List<int> _movingCaptureOrder = new List<int>(MaxSlots);
        private readonly Comparison<int> _compareCapturePriority;
        private readonly float[] _captureRanges = new float[MaxSlots];
        private readonly Stopwatch _stopwatch = new Stopwatch();

        private Camera _captureCamera;
        private GameObject _captureCameraObj;
        private GameObject _dummyCubeObj;
        private Mesh _dummyFloorMesh;
        private Material _tilePropOccluderMaterial;
        private Material _standardOccluderMaterial;

        private RenderTexture _scratchCubemap;
        private RenderTexture _cubeArray;
        private int _currentResolution;
        private int _requestedResolution;
        private int _requestedCapacity;
        private double _nextAllocationAttempt;
        private int _slotCapacity;
        private int _frameCounter;
        private DragUpdateMode _lastDragMode;
        private bool _resourcesInitialized;

        public bool SimplifyRoofs { get; set; }
        public RenderTexture DepthCube => _cubeArray != null ? _cubeArray : _scratchCubemap;
        public int CaptureResolution => _currentResolution;
        public string ResolutionNote { get; private set; } = string.Empty;
        public Vector4[] PackedPosRange { get; } = new Vector4[MaxSlots];
        public Vector4[] PackedParams { get; } = new Vector4[MaxSlots];
        public string[] PackedSourceIds { get; } = new string[MaxSlots];
        public int ValidSourceCount { get; private set; }
        public int PendingDirtyCount { get; private set; }
        public double LastCaptureMs { get; private set; }
        public int TotalCaptures { get; private set; }
        public string LastError { get; private set; } = string.Empty;

        public CubemapCaptureService()
        {
            _compareCapturePriority = CompareCapturePriority;
            for (int i = 0; i < MaxSlots; i++)
                _slots[i] = new SlotState();
        }

        public void MarkAllDirty()
        {
            for (int i = 0; i < MaxSlots; i++)
                _slots[i].Dirty = true;
        }

        public void ResetBoardCache()
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                _slots[i].CreatureId = null;
                _slots[i].IsValid = false;
                _slots[i].Dirty = true;
                _slots[i].LastUsedFrame = 0;
            }

            ValidSourceCount = 0;
            PendingDirtyCount = 0;
        }

        public void UpdateCaptures(
            IReadOnlyList<ResolvedVisionSource> activeSources,
            BoardPresentation boardPresentation,
            int boardCounter,
            float captureRange,
            float rangeFadeTiles,
            float selfRevealRadius,
            int resolution,
            int maxCapturesPerFrame,
            DragUpdateMode dragMode,
            ManualLogSource logger)
        {
            _frameCounter++;
            ValidSourceCount = 0;
            PendingDirtyCount = 0;

            if (activeSources == null || activeSources.Count == 0 || boardPresentation == null)
                return;

            int sourceCount = Math.Min(activeSources.Count, MaxSlots);
            if (!EnsureResources(resolution, sourceCount, logger))
                return;

            AssignStableSlots(activeSources, sourceCount);

            double now = Time.unscaledTimeAsDouble;
            double movementInterval = FoVLogic.GetMovementCaptureInterval(dragMode);
            bool useFixedCadence = dragMode == DragUpdateMode.Smooth60Hz;
            if (_lastDragMode != dragMode)
            {
                foreach (SlotState slot in _slots)
                    slot.NextMovementCaptureTime = slot.LastAttemptTime + movementInterval;
                _lastDragMode = dragMode;
            }
            _dirtyCaptureOrder.Clear();
            _movingCaptureOrder.Clear();
            for (int i = 0; i < sourceCount; i++)
            {
                int slotIdx = _sourceToSlot[i];
                SlotState slot = _slots[slotIdx];
                ResolvedVisionSource src = activeSources[i];

                Vector3 liveEyePos = new Vector3(src.EyeX, src.EyeY, src.EyeZ);
                if (!slot.IsValid || (slot.LastLiveEyePos - liveEyePos).sqrMagnitude > 0.000001f)
                {
                    slot.LastMotionTime = now;
                    slot.LastLiveEyePos = liveEyePos;
                }

                float sourceCaptureRange = FoVLogic.ComputeEffectiveCaptureRange(captureRange, src.EffectiveRangeTiles);
                _captureRanges[i] = sourceCaptureRange;
                if (!slot.IsValid || slot.Dirty || slot.CapturedBoardCounter != boardCounter ||
                    Math.Abs(slot.CapturedRange - sourceCaptureRange) > 0.01f)
                {
                    _dirtyCaptureOrder.Add(i);
                }
                else
                {
                    double deadline = useFixedCadence
                        ? slot.NextMovementCaptureTime
                        : slot.LastAttemptTime + movementInterval;
                    if (FoVLogic.ShouldCaptureMovement(
                        dragMode, (slot.CapturedEyePos - liveEyePos).sqrMagnitude,
                        now - slot.LastMotionTime, deadline - now))
                    {
                        _movingCaptureOrder.Add(i);
                    }
                }
            }

            _dirtyCaptureOrder.Sort(_compareCapturePriority);
            _movingCaptureOrder.Sort(_compareCapturePriority);
            PendingDirtyCount = _dirtyCaptureOrder.Count + _movingCaptureOrder.Count;
            // Limit movement work to one full cubemap per frame in the throttled modes.
            if (dragMode == DragUpdateMode.Immediate)
                _dirtyCaptureOrder.AddRange(_movingCaptureOrder);
            else if (_dirtyCaptureOrder.Count == 0 && _movingCaptureOrder.Count > 0)
                _dirtyCaptureOrder.Add(_movingCaptureOrder[0]);
            int budget = Math.Max(1, maxCapturesPerFrame);
            int capturesToRun = Math.Min(budget, _dirtyCaptureOrder.Count);

            if (capturesToRun > 0)
            {
                _stopwatch.Restart();
                for (int k = 0; k < capturesToRun; k++)
                {
                    int srcIdx = _dirtyCaptureOrder[k];
                    int slotIdx = _sourceToSlot[srcIdx];
                    ResolvedVisionSource src = activeSources[srcIdx];
                    SlotState slot = _slots[slotIdx];
                    slot.LastAttemptTime = now;
                    if (useFixedCadence)
                    {
                        slot.NextMovementCaptureTime = FoVLogic.AdvanceMovementCaptureDeadline(
                            slot.NextMovementCaptureTime, now, movementInterval);
                    }
                    if (CaptureSlot(slotIdx, src, boardPresentation, boardCounter, _captureRanges[srcIdx], logger))
                    {
                        TotalCaptures++;
                        PendingDirtyCount--;
                    }
                }
                _stopwatch.Stop();
                LastCaptureMs = _stopwatch.Elapsed.TotalMilliseconds;
            }

            int packed = 0;
            for (int i = 0; i < sourceCount; i++)
            {
                int slotIdx = _sourceToSlot[i];
                SlotState slot = _slots[slotIdx];
                if (!slot.IsValid)
                    continue;

                ResolvedVisionSource src = activeSources[i];
                PackedPosRange[packed] = new Vector4(
                    slot.CapturedEyePos.x,
                    slot.CapturedEyePos.y,
                    slot.CapturedEyePos.z,
                    Mathf.Min(src.EffectiveRangeTiles, slot.CapturedRange));

                PackedParams[packed] = new Vector4(
                    slotIdx,
                    rangeFadeTiles,
                    selfRevealRadius,
                    1f);

                PackedSourceIds[packed] = src.Id;
                packed++;
            }

            ValidSourceCount = packed;
        }

        private int CompareCapturePriority(int left, int right)
        {
            SlotState a = _slots[_sourceToSlot[left]];
            SlotState b = _slots[_sourceToSlot[right]];
            int validity = a.IsValid.CompareTo(b.IsValid);
            return validity != 0 ? validity : a.LastAttemptTime.CompareTo(b.LastAttemptTime);
        }

        private void AssignStableSlots(IReadOnlyList<ResolvedVisionSource> activeSources, int sourceCount)
        {
            for (int s = 0; s < _slotCapacity; s++)
                _slotClaimed[s] = false;

            for (int i = 0; i < sourceCount; i++)
            {
                _sourceToSlot[i] = -1;
                string id = activeSources[i].Id;
                for (int s = 0; s < _slotCapacity; s++)
                {
                    if (!_slotClaimed[s] &&
                        string.Equals(_slots[s].CreatureId, id, StringComparison.OrdinalIgnoreCase))
                    {
                        _sourceToSlot[i] = s;
                        _slotClaimed[s] = true;
                        _slots[s].LastUsedFrame = _frameCounter;
                        break;
                    }
                }
            }

            for (int i = 0; i < sourceCount; i++)
            {
                if (_sourceToSlot[i] >= 0)
                    continue;

                int chosen = FindFreeOrLruSlot();
                _sourceToSlot[i] = chosen;
                _slotClaimed[chosen] = true;

                SlotState slot = _slots[chosen];
                slot.CreatureId = activeSources[i].Id;
                slot.IsValid = false;
                slot.Dirty = true;
                slot.LastUsedFrame = _frameCounter;
                slot.LastAttemptTime = double.NegativeInfinity;
                slot.NextMovementCaptureTime = double.NegativeInfinity;
            }
        }

        private int FindFreeOrLruSlot()
        {
            for (int s = 0; s < _slotCapacity; s++)
            {
                if (!_slotClaimed[s] && string.IsNullOrEmpty(_slots[s].CreatureId))
                    return s;
            }

            int bestSlot = 0;
            int oldestFrame = int.MaxValue;
            for (int s = 0; s < _slotCapacity; s++)
            {
                if (_slotClaimed[s])
                    continue;

                if (!_slots[s].IsValid)
                    return s;

                if (_slots[s].LastUsedFrame < oldestFrame)
                {
                    oldestFrame = _slots[s].LastUsedFrame;
                    bestSlot = s;
                }
            }

            return bestSlot;
        }

        private bool CaptureSlot(
            int slotIdx,
            ResolvedVisionSource source,
            BoardPresentation boardPresentation,
            int boardCounter,
            float captureRange,
            ManualLogSource logger)
        {
            float savedShadowDistance = QualitySettings.shadowDistance;
            try
            {
                _captureCamera.farClipPlane = captureRange;
                _captureCamera.backgroundColor = new Color(
                    FoVLogic.ComputeClearColorChannel(captureRange),
                    0f,
                    0f,
                    0f);

                SharedBatchRenderer.SetBatchShadowRenderingState(false);
                QualitySettings.shadowDistance = 0f;

                var eyePos = new float3(source.EyeX, source.EyeY, source.EyeZ);
                RoofCapturePatch.CaptureCamera = SimplifyRoofs ? _captureCamera : null;
                boardPresentation.CullAndRenderOccludersToCubemap(
                    _captureCamera,
                    eyePos,
                    captureRange,
                    _scratchCubemap,
                    _tilePropOccluderMaterial,
                    _dummyFloorMesh,
                    _standardOccluderMaterial,
                    OccluderLayerId);

                if (_cubeArray != null)
                {
                    for (int face = 0; face < 6; face++)
                        Graphics.CopyTexture(_scratchCubemap, face, 0, _cubeArray, slotIdx * 6 + face, 0);
                }

                SlotState slot = _slots[slotIdx];
                slot.CreatureId = source.Id;
                slot.CapturedEyePos = new Vector3(source.EyeX, source.EyeY, source.EyeZ);
                slot.CapturedBoardCounter = boardCounter;
                slot.CapturedRange = captureRange;
                slot.IsValid = true;
                slot.Dirty = false;
                slot.LastUsedFrame = _frameCounter;
                LastError = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                if (_cubeArray == null)
                    _slots[slotIdx].IsValid = false;
                LastError = ex.Message;
                logger?.LogWarning($"FoV cubemap capture failed for '{source.Name}': {ex.Message}");
                return false;
            }
            finally
            {
                RoofCapturePatch.CaptureCamera = null;
                QualitySettings.shadowDistance = savedShadowDistance;
                SharedBatchRenderer.SetBatchShadowRenderingState(true);
            }
        }

        private bool EnsureResources(int resolution, int sourceCount, ManualLogSource logger)
        {
            if (!_resourcesInitialized)
            {
                if (!ViewPointManager.HasInstance)
                    return false;

                ViewPointManager vpm = ViewPointManager.Instance;
                if (vpm == null || vpm.StandardOccluderShader == null || vpm.TilePropOccluderShader == null)
                {
                    LastError = "ViewPointManager occluder shaders недоступны";
                    return false;
                }

                _captureCameraObj = new GameObject("TSDynamicFoV_CaptureCamera")
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                _captureCameraObj.SetActive(false);

                _captureCamera = _captureCameraObj.AddComponent<Camera>();
                _captureCamera.nearClipPlane = 0.1f;
                _captureCamera.farClipPlane = 30f;
                _captureCamera.aspect = 1f;
                _captureCamera.fieldOfView = 90f;
                _captureCamera.renderingPath = RenderingPath.Forward;
                _captureCamera.depthTextureMode = DepthTextureMode.None;
                _captureCamera.clearFlags = CameraClearFlags.SolidColor;
                _captureCamera.backgroundColor = new Color(FoVLogic.ComputeClearColorChannel(_captureCamera.farClipPlane), 0f, 0f, 0f);
                _captureCamera.allowHDR = true;
                _captureCamera.cullingMask = 1 << OccluderLayerId;

                _dummyCubeObj = GameObject.CreatePrimitive(PrimitiveType.Cube);
                _dummyCubeObj.SetActive(false);
                _dummyCubeObj.hideFlags = HideFlags.HideAndDontSave;
                var collider = _dummyCubeObj.GetComponent<Collider>();
                if (collider != null)
                    UnityEngine.Object.Destroy(collider);
                _dummyFloorMesh = _dummyCubeObj.GetComponent<MeshFilter>().sharedMesh;

                _standardOccluderMaterial = new Material(vpm.StandardOccluderShader)
                {
                    hideFlags = HideFlags.HideAndDontSave
                };

                _tilePropOccluderMaterial = new Material(vpm.TilePropOccluderShader)
                {
                    enableInstancing = true,
                    hideFlags = HideFlags.HideAndDontSave
                };

                _resourcesInitialized = true;
                logger?.LogInfo("Initialized TSDynamicFoV occluder capture camera and materials.");
            }

            int capacity = sourceCount == 1 || resolution != _requestedResolution
                ? sourceCount : Math.Max(_slotCapacity, sourceCount);
            bool sameRequest = resolution == _requestedResolution && capacity == _requestedCapacity;
            if (sameRequest && _scratchCubemap != null && _scratchCubemap.IsCreated() &&
                (capacity == 1 || (_cubeArray != null && _cubeArray.IsCreated())))
                return true;

            double now = Time.unscaledTimeAsDouble;
            if (sameRequest && now < _nextAllocationAttempt)
                return false;

            _requestedResolution = resolution;
            _requestedCapacity = capacity;
            _nextAllocationAttempt = now + 1.0;
            ReleaseRenderTextures();
            ResetBoardCache();
            int maxSize = SystemInfo.maxCubemapSize;
            for (int candidate = resolution; candidate >= 256; candidate /= 2)
            {
                if (candidate > maxSize)
                    continue;
                try
                {
                    if (TryCreateRenderTextures(candidate, capacity))
                    {
                        ResolutionNote = candidate < resolution
                            ? $"Запрошено {resolution}, доступно {candidate} (источников: {capacity})"
                            : string.Empty;
                        LastError = string.Empty;
                        return true;
                    }
                }
                catch (UnityException ex)
                {
                    logger?.LogWarning($"Could not allocate FoV cubemap {candidate}: {ex.Message}");
                }
                ReleaseRenderTextures();
            }
            LastError = $"Не удалось выделить cubemap {resolution} для {capacity} источников";
            ResolutionNote = string.Empty;
            return false;
        }

        private bool TryCreateRenderTextures(int resolution, int capacity)
        {
            // Both native occluder materials write squared radial depth in red.
            var format = SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Render) &&
                         SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Sample)
                ? GraphicsFormat.R32_SFloat : GraphicsFormat.R32G32_SFloat;
            _scratchCubemap = new RenderTexture(resolution, resolution, 24, format, 0)
            {
                name = "TSDynamicFoV_ScratchCube",
                dimension = TextureDimension.Cube,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false,
                useDynamicScale = false,
                bindTextureMS = false,
                antiAliasing = 1
            };
            if (!_scratchCubemap.Create())
                return false;

            // The camera cubemap already contains the entire cache with one
            // source. Keep an array only when several captures must coexist.
            if (capacity > 1)
            {
                var arrayDesc = new RenderTextureDescriptor(resolution, resolution)
                {
                    graphicsFormat = format,
                    depthBufferBits = 0,
                    dimension = TextureDimension.CubeArray,
                    volumeDepth = capacity * 6,
                    msaaSamples = 1,
                    sRGB = false,
                    useMipMap = false,
                    autoGenerateMips = false,
                    useDynamicScale = false
                };
                _cubeArray = new RenderTexture(arrayDesc)
                {
                    name = "TSDynamicFoV_CubeArray",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                if (!_cubeArray.Create())
                    return false;
            }

            _currentResolution = resolution;
            _slotCapacity = capacity;
            return true;
        }

        private void ReleaseRenderTextures()
        {
            _currentResolution = 0;
            _slotCapacity = 0;
            if (_scratchCubemap != null)
            {
                _scratchCubemap.Release();
                UnityEngine.Object.Destroy(_scratchCubemap);
                _scratchCubemap = null;
            }

            if (_cubeArray != null)
            {
                _cubeArray.Release();
                UnityEngine.Object.Destroy(_cubeArray);
                _cubeArray = null;
            }
        }

        public void Dispose()
        {
            ReleaseRenderTextures();

            if (_standardOccluderMaterial != null)
            {
                UnityEngine.Object.Destroy(_standardOccluderMaterial);
                _standardOccluderMaterial = null;
            }

            if (_tilePropOccluderMaterial != null)
            {
                UnityEngine.Object.Destroy(_tilePropOccluderMaterial);
                _tilePropOccluderMaterial = null;
            }

            if (_dummyCubeObj != null)
            {
                UnityEngine.Object.Destroy(_dummyCubeObj);
                _dummyCubeObj = null;
            }

            if (_captureCameraObj != null)
            {
                UnityEngine.Object.Destroy(_captureCameraObj);
                _captureCameraObj = null;
            }

            _captureCamera = null;
            _dummyFloorMesh = null;
            _resourcesInitialized = false;
        }
    }
}

using System;
using System.Collections.Generic;
using BepInEx.Logging;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;
using TSDynamicFoV.TaleSpire;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    /// <summary>
    /// Captures TaleSpire's native occluders into a floating-point cubemap during LateUpdate().
    /// Each slot keeps its own GPU indirect draw layout so multi-source FoV across different
    /// board zones never thrashes command buffers or GPU uploads.
    /// </summary>
    public sealed class CubemapCaptureService : IDisposable
    {
        public const int MaxSlots = FoVLogic.MaxSupportedSources;
        public const int OccluderLayerId = 7;
        private const int IdleCaptureReleaseFrames = 300;

        private sealed class SlotState
        {
            public string CreatureId;
            public Vector3 CapturedEyePos;
            public int CapturedBoardCounter;
            public int CapturedInteractiveTrigger;
            public float CapturedRange;
            public Vector3 LastLiveEyePos;
            public double LastMotionTime;
            public double LastAttemptTime;
            public double NextMovementCaptureTime;
            public bool IsValid;
            public bool HasCoarse;
            public bool Dirty;
            public int LastUsedFrame;
        }

        private readonly SlotState[] _slots = new SlotState[MaxSlots];
        private readonly BoardOccluderCapture[] _slotCaptures = new BoardOccluderCapture[MaxSlots];
        private readonly int[] _sourceToSlot = new int[MaxSlots];
        private readonly bool[] _slotClaimed = new bool[MaxSlots];
        private readonly List<int> _dirtyCaptureOrder = new List<int>(MaxSlots);
        private readonly List<int> _movingCaptureOrder = new List<int>(MaxSlots);
        private readonly Comparison<int> _compareCapturePriority;
        private readonly float[] _captureRanges = new float[MaxSlots];

        private BoardPresentation _captureBoard;
        private bool _loggedCaptureMode;
        private bool _useNativeFallback;
        private Camera _captureCamera;
        private GameObject _captureCameraObj;
        private GameObject _dummyCubeObj;
        private Mesh _dummyFloorMesh;
        private Material _tilePropOccluderMaterial;
        private Material _standardOccluderMaterial;

        private RenderTexture _scratchCubemap;
        private RenderTexture _cubeArray;
        private RenderTexture _lowScratchCubemap;
        private RenderTexture _lowCubeArray;
        private RenderTexture _coarseScratchCubemap;
        private RenderTexture _coarseCubeArray;
        private Material _coarseMaterial;
        private int _requestedResolution;
        private int _requestedCapacity;
        private double _nextAllocationAttempt;
        private int _slotCapacity;
        private int _lowResolution;
        private int _coarseResolution;
        private int _frameCounter;
        private DragUpdateMode _lastDragMode;
        private bool _resourcesInitialized;

        private static readonly int ScratchCubeId = Shader.PropertyToID("_FoVScratchCube");
        private static readonly int CubeSizeId = Shader.PropertyToID("_FoVCubeSize");
        private static readonly int LowSizeId = Shader.PropertyToID("_FoVLowSize");
        private static readonly int CoarseSizeId = Shader.PropertyToID("_FoVCoarseSize");
        private static readonly int CoarseFaceNormalId = Shader.PropertyToID("_FoVCoarseFaceNormal");
        private static readonly int CoarseFaceUId = Shader.PropertyToID("_FoVCoarseFaceU");
        private static readonly int CoarseFaceVId = Shader.PropertyToID("_FoVCoarseFaceV");

        private static readonly Vector3[] CoarseNormals = {
            Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back
        };
        private static readonly Vector3[] CoarseUs = {
            Vector3.back, Vector3.forward, Vector3.right, Vector3.right, Vector3.right, Vector3.left
        };
        private static readonly Vector3[] CoarseVs = {
            Vector3.down, Vector3.down, Vector3.forward, Vector3.back, Vector3.down, Vector3.down
        };

        public RenderTexture DepthCube => _cubeArray != null ? _cubeArray : _scratchCubemap;
        public RenderTexture LowDepthCube => _lowCubeArray != null ? _lowCubeArray : _lowScratchCubemap;
        public int LowResolution => _lowResolution;
        public RenderTexture CoarseDepthCube => _coarseCubeArray != null ? _coarseCubeArray : _coarseScratchCubemap;
        public int CoarseResolution => _coarseResolution;
        public Vector4[] PackedPosRange { get; } = new Vector4[MaxSlots];
        public Vector4[] PackedParams { get; } = new Vector4[MaxSlots];
        public Vector4[] PackedLivePos { get; } = new Vector4[MaxSlots];
        public string[] PackedSourceIds { get; } = new string[MaxSlots];
        public int ValidSourceCount { get; private set; }

        public CubemapCaptureService()
        {
            _compareCapturePriority = CompareCapturePriority;
            for (int i = 0; i < MaxSlots; i++)
                _slots[i] = new SlotState();
        }

        public void SetShader(Shader fovShader)
        {
            if (_coarseMaterial != null)
            {
                UnityEngine.Object.Destroy(_coarseMaterial);
                _coarseMaterial = null;
            }

            if (fovShader != null && fovShader.isSupported)
            {
                _coarseMaterial = new Material(fovShader)
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
            }
        }

        public void ReleaseGpuCache()
        {
            DisposeSlotCaptures();
            ReleaseRenderTextures();
            _requestedResolution = 0;
            _requestedCapacity = 0;
            ResetSlots();
        }

        public void MarkAllDirty()
        {
            for (int i = 0; i < MaxSlots; i++)
                _slots[i].Dirty = true;
        }

        public void ResetBoardCache()
        {
            DisposeSlotCaptures();
            _captureBoard = null;
            _loggedCaptureMode = false;
            _useNativeFallback = false;
            ResetSlots();
        }

        private void DisposeSlotCaptures()
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                _slotCaptures[i]?.Dispose();
                _slotCaptures[i] = null;
            }
        }

        private void PruneIdleSlotCaptures()
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                if (_slotCaptures[i] != null && !_slotClaimed[i] &&
                    _frameCounter - _slots[i].LastUsedFrame > IdleCaptureReleaseFrames)
                {
                    _slotCaptures[i].Dispose();
                    _slotCaptures[i] = null;
                }
            }
        }

        private void ResetSlots()
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                _slots[i].CreatureId = null;
                _slots[i].IsValid = false;
                _slots[i].HasCoarse = false;
                _slots[i].Dirty = true;
                _slots[i].CapturedInteractiveTrigger = 0;
                _slots[i].LastUsedFrame = 0;
            }

            ValidSourceCount = 0;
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
            bool needCoarseCube,
            ManualLogSource logger)
        {
            _frameCounter++;
            ValidSourceCount = 0;

            double now = Time.unscaledTimeAsDouble;
            InteractiveZoneTracker.Update(now, out bool anyZoneSettled);

            if (activeSources == null || activeSources.Count == 0 || boardPresentation == null)
                return;

            if (!ReferenceEquals(_captureBoard, boardPresentation))
            {
                ResetBoardCache();
                _captureBoard = boardPresentation;
            }
            int sourceCount = Math.Min(activeSources.Count, MaxSlots);
            if (!EnsureResources(resolution, sourceCount, logger))
                return;

            if (FloorCaptureMeshes.ResolvePending())
                MarkAllDirty();
            AssignStableSlots(activeSources, sourceCount);
            PruneIdleSlotCaptures();

            double movementInterval = FoVLogic.GetMovementCaptureInterval(dragMode);
            double interactiveInterval = movementInterval > 0.0 ? movementInterval : (1.0 / 30.0);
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
                var captureBounds = new Bounds(liveEyePos, Vector3.one * (2f * sourceCaptureRange));

                if (anyZoneSettled && InteractiveZoneTracker.IntersectsSettledZone(in captureBounds))
                    slot.Dirty = true;

                bool inActiveInteractiveZone = InteractiveZoneTracker.IntersectsActiveZone(in captureBounds, out int triggerId);
                if (inActiveInteractiveZone && triggerId > slot.CapturedInteractiveTrigger)
                {
                    slot.CapturedInteractiveTrigger = triggerId;
                    slot.Dirty = true;
                }

                if (!slot.IsValid || slot.Dirty || slot.CapturedBoardCounter != boardCounter ||
                    Math.Abs(slot.CapturedRange - sourceCaptureRange) > 0.01f ||
                    (needCoarseCube && _coarseResolution > 0 && !slot.HasCoarse))
                {
                    _dirtyCaptureOrder.Add(i);
                }
                else
                {
                    double deadline = useFixedCadence
                        ? slot.NextMovementCaptureTime
                        : slot.LastAttemptTime + movementInterval;
                    bool shouldMoveCapture = FoVLogic.ShouldCaptureMovement(
                        dragMode, (slot.CapturedEyePos - liveEyePos).sqrMagnitude,
                        now - slot.LastMotionTime, deadline - now);
                    bool shouldAnimateCapture = inActiveInteractiveZone &&
                        (dragMode == DragUpdateMode.Immediate || now - slot.LastAttemptTime >= interactiveInterval - 0.0005);

                    if (shouldMoveCapture || shouldAnimateCapture)
                        _movingCaptureOrder.Add(i);
                }
            }

            _dirtyCaptureOrder.Sort(_compareCapturePriority);
            _movingCaptureOrder.Sort(_compareCapturePriority);

            int budget = Math.Max(1, maxCapturesPerFrame);
            for (int m = 0; m < _movingCaptureOrder.Count && _dirtyCaptureOrder.Count < budget; m++)
                _dirtyCaptureOrder.Add(_movingCaptureOrder[m]);

            int capturesToRun = Math.Min(budget, _dirtyCaptureOrder.Count);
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
                CaptureSlot(slotIdx, src, boardPresentation, boardCounter, _captureRanges[srcIdx], needCoarseCube, logger);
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

                PackedLivePos[packed] = new Vector4(
                    src.EyeX,
                    src.EyeY,
                    src.EyeZ,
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
            for (int s = 0; s < MaxSlots; s++)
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
                slot.HasCoarse = false;
                slot.Dirty = true;
                slot.CapturedInteractiveTrigger = 0;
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

        private void CaptureSlot(
            int slotIdx,
            ResolvedVisionSource source,
            BoardPresentation boardPresentation,
            int boardCounter,
            float captureRange,
            bool needCoarseCube,
            ManualLogSource logger)
        {
            try
            {
                _captureCamera.farClipPlane = captureRange;
                _captureCamera.backgroundColor = new Color(
                    FoVLogic.ComputeClearColorChannel(captureRange),
                    0f,
                    0f,
                    0f);

                var eyePos = new float3(source.EyeX, source.EyeY, source.EyeZ);
                if (!_useNativeFallback)
                {
                    try
                    {
                        BoardOccluderCapture slotCapture = _slotCaptures[slotIdx];
                        if (slotCapture == null)
                        {
                            slotCapture = new BoardOccluderCapture(boardPresentation, CameraController.Instance.CullingComputeShader);
                            _slotCaptures[slotIdx] = slotCapture;
                            if (!_loggedCaptureMode)
                            {
                                _loggedCaptureMode = true;
                                logger?.LogInfo(slotCapture.UsesCamera
                                    ? "FoV capture uses the cubemap camera."
                                    : "FoV capture renders directly into cubemap faces.");
                            }
                        }

                        if (slotCapture.UsesCamera)
                            CaptureWithCamera(boardPresentation, slotCapture, eyePos, captureRange);
                        else
                            DrawBoardCubemap(boardPresentation, slotCapture, eyePos, captureRange);
                    }
                    catch (Exception ex)
                    {
                        _useNativeFallback = true;
                        DisposeSlotCaptures();
                        logger?.LogWarning($"FoV capture using native fallback on this board: {ex.Message}");
                    }
                }
                if (_useNativeFallback)
                    CaptureWithCamera(boardPresentation, null, eyePos, captureRange);

                if (_cubeArray != null)
                {
                    for (int face = 0; face < 6; face++)
                        Graphics.CopyTexture(_scratchCubemap, face, 0, _cubeArray, slotIdx * 6 + face, 0);
                }

                if (needCoarseCube)
                    UpdateCoarseCubemap(slotIdx, captureRange);

                SlotState slot = _slots[slotIdx];
                slot.CreatureId = source.Id;
                slot.CapturedEyePos = new Vector3(source.EyeX, source.EyeY, source.EyeZ);
                slot.CapturedBoardCounter = boardCounter;
                slot.CapturedRange = captureRange;
                slot.IsValid = true;
                slot.HasCoarse = needCoarseCube && _coarseResolution > 0;
                slot.Dirty = false;
                slot.LastUsedFrame = _frameCounter;
            }
            catch (Exception ex)
            {
                if (_cubeArray == null)
                    _slots[slotIdx].IsValid = false;
                logger?.LogWarning($"FoV cubemap capture failed for '{source.Name}': {ex.Message}");
            }
        }

        private void UpdateCoarseCubemap(int slotIdx, float captureRange)
        {
            if (_coarseMaterial == null || _scratchCubemap == null)
                return;

            float clearSq = 3f * captureRange * captureRange + 0.5f;
            _coarseMaterial.SetTexture(ScratchCubeId, _scratchCubemap);
            _coarseMaterial.SetFloat(CubeSizeId, _scratchCubemap.width);
            _coarseMaterial.SetFloat(LowSizeId, _lowResolution);
            _coarseMaterial.SetFloat(CoarseSizeId, _coarseResolution);

            RenderTexture prev = RenderTexture.active;
            try
            {
                if (_lowScratchCubemap != null && _lowResolution > 0)
                {
                    for (int face = 0; face < 6; face++)
                    {
                        Vector3 fn = CoarseNormals[face];
                        _coarseMaterial.SetVector(CoarseFaceNormalId, new Vector4(fn.x, fn.y, fn.z, clearSq));
                        _coarseMaterial.SetVector(CoarseFaceUId, CoarseUs[face]);
                        _coarseMaterial.SetVector(CoarseFaceVId, CoarseVs[face]);
                        Graphics.SetRenderTarget(_lowScratchCubemap, 0, (CubemapFace)face);
                        GL.PushMatrix();
                        GL.LoadOrtho();
                        _coarseMaterial.SetPass(9);
                        GL.Begin(GL.QUADS);
                        GL.TexCoord2(0f, 0f); GL.Vertex3(0f, 0f, 0f);
                        GL.TexCoord2(0f, 1f); GL.Vertex3(0f, 1f, 0f);
                        GL.TexCoord2(1f, 1f); GL.Vertex3(1f, 1f, 0f);
                        GL.TexCoord2(1f, 0f); GL.Vertex3(1f, 0f, 0f);
                        GL.End();
                        GL.PopMatrix();
                    }
                    if (_lowCubeArray != null)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_lowScratchCubemap, face, 0, _lowCubeArray, slotIdx * 6 + face, 0);
                    }
                }

                if (_coarseScratchCubemap != null && _coarseResolution > 0)
                {
                    for (int face = 0; face < 6; face++)
                    {
                        Vector3 fn = CoarseNormals[face];
                        _coarseMaterial.SetVector(CoarseFaceNormalId, new Vector4(fn.x, fn.y, fn.z, clearSq));
                        _coarseMaterial.SetVector(CoarseFaceUId, CoarseUs[face]);
                        _coarseMaterial.SetVector(CoarseFaceVId, CoarseVs[face]);
                        Graphics.SetRenderTarget(_coarseScratchCubemap, 0, (CubemapFace)face);
                        GL.PushMatrix();
                        GL.LoadOrtho();
                        _coarseMaterial.SetPass(5);
                        GL.Begin(GL.QUADS);
                        GL.TexCoord2(0f, 0f); GL.Vertex3(0f, 0f, 0f);
                        GL.TexCoord2(0f, 1f); GL.Vertex3(0f, 1f, 0f);
                        GL.TexCoord2(1f, 1f); GL.Vertex3(1f, 1f, 0f);
                        GL.TexCoord2(1f, 0f); GL.Vertex3(1f, 0f, 0f);
                        GL.End();
                        GL.PopMatrix();
                    }
                    if (_coarseCubeArray != null)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_coarseScratchCubemap, face, 0, _coarseCubeArray, slotIdx * 6 + face, 0);
                    }
                }
            }
            finally
            {
                RenderTexture.active = prev;
            }
        }

        private void DrawBoardCubemap(BoardPresentation board, BoardOccluderCapture slotCapture, float3 eye, float range) =>
            slotCapture.Capture(board, _captureCamera, eye, range, _scratchCubemap,
                _tilePropOccluderMaterial, _dummyFloorMesh, _standardOccluderMaterial);

        private void CaptureWithCamera(BoardPresentation board, BoardOccluderCapture slotCapture, float3 eye, float range)
        {
            float savedShadowDistance = QualitySettings.shadowDistance;
            try
            {
                SharedBatchRenderer.SetBatchShadowRenderingState(false);
                QualitySettings.shadowDistance = 0f;
                if (slotCapture != null)
                {
                    DrawBoardCubemap(board, slotCapture, eye, range);
                    return;
                }

                OccluderCaptureMeshes.CaptureCamera = _captureCamera;
                board.CullAndRenderOccludersToCubemap(_captureCamera, eye, range,
                    _scratchCubemap, _tilePropOccluderMaterial, _dummyFloorMesh, _standardOccluderMaterial, OccluderLayerId);
            }
            finally
            {
                OccluderCaptureMeshes.CaptureCamera = null;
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

            // Keep existing array capacity when temporarily dropping from 2+ sources to 1
            // so selecting/deselecting a second miniature never destroys textures or slot caches.
            int capacity = resolution != _requestedResolution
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
            ResetSlots();
            int maxSize = SystemInfo.maxCubemapSize;
            for (int candidate = resolution; candidate >= 256; candidate /= 2)
            {
                if (candidate > maxSize)
                    continue;
                try
                {
                    if (TryCreateRenderTextures(candidate, capacity))
                    {
                        if (candidate < resolution)
                            logger?.LogWarning($"FoV cubemap: {candidate} instead of {resolution} for {capacity} sources.");
                        return true;
                    }
                }
                catch (UnityException ex)
                {
                    logger?.LogWarning($"Could not allocate FoV cubemap {candidate}: {ex.Message}");
                }
                ReleaseRenderTextures();
            }
            if (!sameRequest)
                logger?.LogWarning($"Could not allocate a FoV cubemap for {capacity} sources at {resolution} or below.");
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

            _slotCapacity = capacity;

            // Fixed 256x256 wide-penumbra cubemap when fine resolution > 256 so distant penumbras run
            // O(1) 3x3 = 9 Gathers at both 512 and 1024 instead of 36..144 Gathers!
            if (_coarseMaterial != null && resolution > 256)
            {
                const int lowRes = 256;
                _lowScratchCubemap = new RenderTexture(lowRes, lowRes, 0, format, 0)
                {
                    name = "TSDynamicFoV_LowScratch",
                    dimension = TextureDimension.Cube,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    useMipMap = false,
                    autoGenerateMips = false,
                    useDynamicScale = false,
                    antiAliasing = 1
                };
                if (_lowScratchCubemap.Create())
                {
                    bool lowReady = true;
                    if (capacity > 1)
                    {
                        var lowArrayDesc = new RenderTextureDescriptor(lowRes, lowRes)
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
                        _lowCubeArray = new RenderTexture(lowArrayDesc)
                        {
                            name = "TSDynamicFoV_LowArray",
                            filterMode = FilterMode.Point,
                            wrapMode = TextureWrapMode.Clamp
                        };
                        lowReady = _lowCubeArray.Create();
                    }
                    if (lowReady)
                        _lowResolution = lowRes;
                    else
                        ReleaseLowTextures();
                }
                else
                {
                    ReleaseLowTextures();
                }
            }

            int coarseRes = resolution >= 512 ? 64 : 32;
            var coarseFormat = SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.Render) &&
                               SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.Sample)
                ? GraphicsFormat.R16G16B16A16_SFloat
                : GraphicsFormat.R32G32B32A32_SFloat;
            if (_coarseMaterial != null &&
                SystemInfo.IsFormatSupported(coarseFormat, FormatUsage.Render) &&
                SystemInfo.IsFormatSupported(coarseFormat, FormatUsage.Sample))
            {
                _coarseScratchCubemap = new RenderTexture(coarseRes, coarseRes, 0, coarseFormat, 0)
                {
                    name = "TSDynamicFoV_CoarseScratch",
                    dimension = TextureDimension.Cube,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    useMipMap = false,
                    autoGenerateMips = false,
                    useDynamicScale = false,
                    antiAliasing = 1
                };
                if (_coarseScratchCubemap.Create())
                {
                    bool coarseReady = true;
                    if (capacity > 1)
                    {
                        var coarseArrayDesc = new RenderTextureDescriptor(coarseRes, coarseRes)
                        {
                            graphicsFormat = coarseFormat,
                            depthBufferBits = 0,
                            dimension = TextureDimension.CubeArray,
                            volumeDepth = capacity * 6,
                            msaaSamples = 1,
                            sRGB = false,
                            useMipMap = false,
                            autoGenerateMips = false,
                            useDynamicScale = false
                        };
                        _coarseCubeArray = new RenderTexture(coarseArrayDesc)
                        {
                            name = "TSDynamicFoV_CoarseArray",
                            filterMode = FilterMode.Point,
                            wrapMode = TextureWrapMode.Clamp
                        };
                        coarseReady = _coarseCubeArray.Create();
                    }

                    if (coarseReady)
                        _coarseResolution = coarseRes;
                    else
                        ReleaseCoarseTextures();
                }
                else
                {
                    ReleaseCoarseTextures();
                }
            }

            return true;
        }

        private void ReleaseLowTextures()
        {
            _lowResolution = 0;
            if (_lowScratchCubemap != null)
            {
                _lowScratchCubemap.Release();
                UnityEngine.Object.Destroy(_lowScratchCubemap);
                _lowScratchCubemap = null;
            }
            if (_lowCubeArray != null)
            {
                _lowCubeArray.Release();
                UnityEngine.Object.Destroy(_lowCubeArray);
                _lowCubeArray = null;
            }
        }

        private void ReleaseCoarseTextures()
        {
            ReleaseLowTextures();
            _coarseResolution = 0;
            if (_coarseScratchCubemap != null)
            {
                _coarseScratchCubemap.Release();
                UnityEngine.Object.Destroy(_coarseScratchCubemap);
                _coarseScratchCubemap = null;
            }
            if (_coarseCubeArray != null)
            {
                _coarseCubeArray.Release();
                UnityEngine.Object.Destroy(_coarseCubeArray);
                _coarseCubeArray = null;
            }
        }

        private void ReleaseRenderTextures()
        {
            _slotCapacity = 0;
            ReleaseCoarseTextures();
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
            ResetBoardCache();
            ReleaseRenderTextures();

            if (_coarseMaterial != null)
            {
                UnityEngine.Object.Destroy(_coarseMaterial);
                _coarseMaterial = null;
            }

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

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
    /// Each slot keeps its own lightweight indirect draw layout while sharing a single transient
    /// transform scratch buffer and quantized CubeArray capacity across active sources.
    /// </summary>
    public sealed class CubemapCaptureService : IDisposable
    {
        public const int MaxSlots = FoVLogic.MaxSupportedSources;
        public const int OccluderLayerId = 7;
        private const int IdleCaptureReleaseFrames = 300;
        private const int CoarsePass = 5;
        private const int LowPass = 9;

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
            public bool HasLow;
            public bool HasCoarse;
            public bool Dirty;
            public int LastUsedFrame;
        }

        private readonly SlotState[] _slots = new SlotState[MaxSlots];
        private readonly BoardOccluderCapture[] _slotCaptures = new BoardOccluderCapture[MaxSlots];
        private readonly SharedTransformBuffer _sharedTransforms = new SharedTransformBuffer();
        private readonly int[] _sourceToSlot = new int[MaxSlots];
        private readonly bool[] _slotClaimed = new bool[MaxSlots];
        private readonly List<int> _dirtyCaptureOrder = new List<int>(MaxSlots);
        private readonly List<int> _movingCaptureOrder = new List<int>(MaxSlots);
        private readonly Comparison<int> _compareCapturePriority;
        private readonly float[] _captureRanges = new float[MaxSlots];
        private readonly MaterialPropertyBlock[] _faceBlocks = new MaterialPropertyBlock[6];

        private BoardPresentation _captureBoard;
        private bool _loggedCaptureMode;
        private bool _useNativeFallback;
        private Camera _captureCamera;
        private GameObject _captureCameraObj;
        private GameObject _dummyCubeObj;
        private Mesh _dummyFloorMesh;
        private Mesh _quadMesh;
        private CommandBuffer _auxCmd;
        private Material _tilePropOccluderMaterial;
        private Material _standardOccluderMaterial;

        private RenderTexture _scratchCubemap;
        private RenderTexture _cubeArray;
        private RenderTexture _lowScratchCubemap;
        private RenderTexture _lowCubeArray;
        private RenderTexture _coarseScratchCubemap;
        private RenderTexture _coarseCubeArray;
        private Material _coarseMaterial;
        private GraphicsFormat _depthFormat;
        private GraphicsFormat _coarseFormat;
        private int _requestedResolution;
        private int _actualResolution;
        private int _requestedCapacity;
        private double _nextAllocationAttempt;
        private int _slotCapacity;
        private int _lowResolution;
        private int _coarseResolution;
        private int _frameCounter;
        private int _shrinkEligibleFrames;
        private DragUpdateMode _lastDragMode;
        private bool _resourcesInitialized;

        private static readonly int ScratchCubeId = Shader.PropertyToID("_FoVScratchCube");
        private static readonly int CubeSizeId = Shader.PropertyToID("_FoVCubeSize");
        private static readonly int LowSizeId = Shader.PropertyToID("_FoVLowSize");
        private static readonly int CoarseSizeId = Shader.PropertyToID("_FoVCoarseSize");
        private static readonly int CoarseFaceNormalId = Shader.PropertyToID("_FoVCoarseFaceNormal");
        private static readonly int CoarseFaceUId = Shader.PropertyToID("_FoVCoarseFaceU");
        private static readonly int CoarseFaceVId = Shader.PropertyToID("_FoVCoarseFaceV");

        private static readonly Matrix4x4 OrthoZeroToOne = Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f);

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
            for (int face = 0; face < 6; face++)
            {
                var block = new MaterialPropertyBlock();
                block.SetVector(CoarseFaceUId, CoarseUs[face]);
                block.SetVector(CoarseFaceVId, CoarseVs[face]);
                _faceBlocks[face] = block;
            }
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
            _actualResolution = 0;
            _requestedCapacity = 0;
            _shrinkEligibleFrames = 0;
            ResetSlots();
        }

        public void MarkAllDirty()
        {
            for (int i = 0; i < MaxSlots; i++)
                _slots[i].Dirty = true;
        }

        public bool MarkDirtyIntersecting(in Bounds zoneBounds)
        {
            bool anyMatched = false;
            for (int i = 0; i < MaxSlots; i++)
            {
                SlotState slot = _slots[i];
                if (!slot.IsValid)
                {
                    slot.Dirty = true;
                    continue;
                }

                float extent = Math.Max(1f, slot.CapturedRange);
                var slotBounds = new Bounds(slot.CapturedEyePos, Vector3.one * (2f * extent));
                if (slotBounds.Intersects(zoneBounds))
                {
                    slot.Dirty = true;
                    anyMatched = true;
                }
            }
            return anyMatched;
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
            _sharedTransforms.Dispose();
        }

        private void PruneIdleSlotCaptures()
        {
            bool anyRemaining = false;
            for (int i = 0; i < MaxSlots; i++)
            {
                if (_slotCaptures[i] != null && !_slotClaimed[i] &&
                    _frameCounter - _slots[i].LastUsedFrame > IdleCaptureReleaseFrames)
                {
                    _slotCaptures[i].Dispose();
                    _slotCaptures[i] = null;
                }
                if (_slotCaptures[i] != null)
                    anyRemaining = true;
            }
            if (!anyRemaining)
                _sharedTransforms.Dispose();
        }

        private void ResetSlots()
        {
            for (int i = 0; i < MaxSlots; i++)
                ClearSlotState(_slots[i]);

            ValidSourceCount = 0;
        }

        private static void ClearSlotState(SlotState slot)
        {
            slot.CreatureId = null;
            slot.IsValid = false;
            slot.HasLow = false;
            slot.HasCoarse = false;
            slot.Dirty = true;
            slot.CapturedInteractiveTrigger = 0;
            slot.LastUsedFrame = 0;
        }

        private static int QuantizeCapacity(int sourceCount)
        {
            if (sourceCount <= 1) return 1;
            if (sourceCount <= 4) return 4;
            if (sourceCount <= 8) return 8;
            return MaxSlots;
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
            if (!EnsureResources(resolution, sourceCount, needCoarseCube, logger))
                return;

            if (FloorCaptureMeshes.ResolvePending())
                MarkAllDirty();

            AssignStableSlots(activeSources, sourceCount);
            TryShrinkIdleCapacity(sourceCount);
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
                float quantizedCaptureRange = Mathf.Max(
                    sourceCaptureRange,
                    Mathf.Min(captureRange, Mathf.Ceil(sourceCaptureRange / 8f) * 8f));
                _captureRanges[i] = quantizedCaptureRange;
                var captureBounds = new Bounds(liveEyePos, Vector3.one * (2f * sourceCaptureRange));

                if (anyZoneSettled && InteractiveZoneTracker.IntersectsSettledZone(in captureBounds))
                    slot.Dirty = true;

                bool inActiveInteractiveZone = InteractiveZoneTracker.IntersectsActiveZone(in captureBounds, out int triggerId);
                if (inActiveInteractiveZone && triggerId > slot.CapturedInteractiveTrigger)
                {
                    slot.CapturedInteractiveTrigger = triggerId;
                    slot.Dirty = true;
                }

                // Cubemaps store world-space squared distance, so a wider capture remains exact when range shrinks.
                // Only recapture on range growth (quantized to 8-tile steps to avoid recapture storms while dragging sliders).
                bool needsSceneCapture = !slot.IsValid || slot.Dirty || slot.CapturedBoardCounter != boardCounter ||
                    sourceCaptureRange > slot.CapturedRange + 0.01f;

                if (needsSceneCapture)
                {
                    _dirtyCaptureOrder.Add(i);
                }
                else
                {
                    // If the fine depth capture is already clean and only the PCSS auxiliary cubes
                    // are missing (e.g., user just switched filter quality to PCSS), downsample directly
                    // from the cached fine slice without re-rendering the 3D scene or spending capture budget.
                    bool needsAuxOnly = needCoarseCube &&
                        ((_coarseResolution > 0 && !slot.HasCoarse) || (_lowResolution > 0 && !slot.HasLow));
                    if (needsAuxOnly)
                    {
                        RebuildAuxFromExistingSlot(slotIdx, slot.CapturedRange);
                    }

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
                if (needCoarseCube &&
                    ((_coarseResolution > 0 && !slot.HasCoarse) || (_lowResolution > 0 && !slot.HasLow)))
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

        private void RebuildAuxFromExistingSlot(int slotIdx, float captureRange)
        {
            if (_scratchCubemap == null)
                return;

            if (_cubeArray != null)
            {
                for (int face = 0; face < 6; face++)
                    Graphics.CopyTexture(_cubeArray, slotIdx * 6 + face, 0, _scratchCubemap, face, 0);
            }

            UpdateCoarseCubemap(slotIdx, captureRange);
            SlotState slot = _slots[slotIdx];
            slot.HasLow = _lowResolution > 0;
            slot.HasCoarse = _coarseResolution > 0;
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
                slot.HasLow = false;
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
                            slotCapture = new BoardOccluderCapture(
                                boardPresentation,
                                CameraController.Instance.CullingComputeShader,
                                _sharedTransforms);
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
                slot.HasLow = needCoarseCube && _lowResolution > 0;
                slot.HasCoarse = needCoarseCube && _coarseResolution > 0;
                slot.Dirty = false;
                slot.LastUsedFrame = _frameCounter;
            }
            catch (Exception ex)
            {
                if (_cubeArray == null)
                    _slots[slotIdx].IsValid = false;
                string label = string.IsNullOrEmpty(source.Name) ? source.Id : source.Name;
                logger?.LogWarning($"FoV cubemap capture failed for '{label}': {ex.Message}");
            }
        }

        private void UpdateCoarseCubemap(int slotIdx, float captureRange)
        {
            if (_coarseMaterial == null || _scratchCubemap == null || _auxCmd == null || _quadMesh == null)
                return;

            float clearSq = 3f * captureRange * captureRange + 0.5f;
            _coarseMaterial.SetTexture(ScratchCubeId, _scratchCubemap);
            _coarseMaterial.SetFloat(CubeSizeId, _scratchCubemap.width);
            _coarseMaterial.SetFloat(LowSizeId, _lowResolution);
            _coarseMaterial.SetFloat(CoarseSizeId, _coarseResolution);

            for (int face = 0; face < 6; face++)
            {
                Vector3 fn = CoarseNormals[face];
                _faceBlocks[face].SetVector(CoarseFaceNormalId, new Vector4(fn.x, fn.y, fn.z, clearSq));
            }

            RenderTexture lowTarget = _lowCubeArray != null ? _lowCubeArray : _lowScratchCubemap;
            RenderTexture coarseTarget = _coarseCubeArray != null ? _coarseCubeArray : _coarseScratchCubemap;
            if ((lowTarget == null || _lowResolution <= 0) && (coarseTarget == null || _coarseResolution <= 0))
                return;

            _auxCmd.Clear();
            _auxCmd.SetViewProjectionMatrices(Matrix4x4.identity, OrthoZeroToOne);

            if (lowTarget != null && _lowResolution > 0)
            {
                bool isArray = lowTarget.dimension == TextureDimension.CubeArray;
                for (int face = 0; face < 6; face++)
                {
                    if (isArray)
                        _auxCmd.SetRenderTarget(lowTarget, 0, CubemapFace.Unknown, slotIdx * 6 + face);
                    else
                        _auxCmd.SetRenderTarget(lowTarget, 0, (CubemapFace)face);
                    _auxCmd.DrawMesh(_quadMesh, Matrix4x4.identity, _coarseMaterial, 0, LowPass, _faceBlocks[face]);
                }
            }

            if (coarseTarget != null && _coarseResolution > 0)
            {
                bool isArray = coarseTarget.dimension == TextureDimension.CubeArray;
                for (int face = 0; face < 6; face++)
                {
                    if (isArray)
                        _auxCmd.SetRenderTarget(coarseTarget, 0, CubemapFace.Unknown, slotIdx * 6 + face);
                    else
                        _auxCmd.SetRenderTarget(coarseTarget, 0, (CubemapFace)face);
                    _auxCmd.DrawMesh(_quadMesh, Matrix4x4.identity, _coarseMaterial, 0, CoarsePass, _faceBlocks[face]);
                }
            }

            RenderTexture previousActive = RenderTexture.active;
            try
            {
                Graphics.ExecuteCommandBuffer(_auxCmd);
            }
            finally
            {
                RenderTexture.active = previousActive;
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

        private bool EnsureResources(int resolution, int sourceCount, bool needCoarseCube, ManualLogSource logger)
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

                _quadMesh = CreateFullscreenQuadMesh();
                _auxCmd = new CommandBuffer { name = "TSDynamicFoV_AuxCubeDownsample" };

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

            int neededTier = QuantizeCapacity(sourceCount);
            bool hasReadyTextures = _scratchCubemap != null && _scratchCubemap.IsCreated() &&
                (_slotCapacity == 1 || (_cubeArray != null && _cubeArray.IsCreated()));

            if (resolution == _requestedResolution && hasReadyTextures)
            {
                if (neededTier <= _slotCapacity)
                {
                    SyncAuxTextures(needCoarseCube);
                    return true;
                }

                // Growing capacity at the same resolution: copy existing valid slices so stationary
                // party miniatures never flash black when another source joins.
                if (TryGrowCapacityPreservingSlots(neededTier))
                {
                    _requestedCapacity = neededTier;
                    _shrinkEligibleFrames = 0;
                    SyncAuxTextures(needCoarseCube);
                    return true;
                }
            }

            int capacity = neededTier;
            bool sameRequest = resolution == _requestedResolution && capacity == _requestedCapacity;
            if (sameRequest && hasReadyTextures)
            {
                SyncAuxTextures(needCoarseCube);
                return true;
            }

            double now = Time.unscaledTimeAsDouble;
            if (sameRequest && now < _nextAllocationAttempt)
                return false;

            _requestedResolution = resolution;
            _requestedCapacity = capacity;
            _shrinkEligibleFrames = 0;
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
                    if (TryCreateRenderTextures(candidate, capacity, needCoarseCube))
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

        private bool TryGrowCapacityPreservingSlots(int newCapacity)
        {
            if (_scratchCubemap == null || _actualResolution <= 0 || newCapacity <= _slotCapacity)
                return false;

            RenderTexture newCubeArray = CreateCubeArray(_actualResolution, newCapacity, _depthFormat, "TSDynamicFoV_CubeArray");
            if (newCubeArray == null)
                return false;

            RenderTexture newLowArray = null;
            if (_lowResolution > 0)
            {
                newLowArray = CreateCubeArray(_lowResolution, newCapacity, _depthFormat, "TSDynamicFoV_LowArray");
                if (newLowArray == null)
                {
                    DestroyRenderTexture(ref newCubeArray);
                    return false;
                }
            }

            RenderTexture newCoarseArray = null;
            if (_coarseResolution > 0)
            {
                newCoarseArray = CreateCubeArray(_coarseResolution, newCapacity, _coarseFormat, "TSDynamicFoV_CoarseArray");
                if (newCoarseArray == null)
                {
                    DestroyRenderTexture(ref newCubeArray);
                    DestroyRenderTexture(ref newLowArray);
                    return false;
                }
            }

            int oldCapacity = _slotCapacity;
            for (int s = 0; s < oldCapacity; s++)
            {
                SlotState slot = _slots[s];
                if (!slot.IsValid)
                    continue;

                if (oldCapacity == 1)
                {
                    for (int face = 0; face < 6; face++)
                        Graphics.CopyTexture(_scratchCubemap, face, 0, newCubeArray, face, 0);
                    if (newLowArray != null && _lowScratchCubemap != null && slot.HasLow)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_lowScratchCubemap, face, 0, newLowArray, face, 0);
                    }
                    if (newCoarseArray != null && _coarseScratchCubemap != null && slot.HasCoarse)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_coarseScratchCubemap, face, 0, newCoarseArray, face, 0);
                    }
                }
                else
                {
                    for (int face = 0; face < 6; face++)
                        Graphics.CopyTexture(_cubeArray, s * 6 + face, 0, newCubeArray, s * 6 + face, 0);
                    if (newLowArray != null && _lowCubeArray != null && slot.HasLow)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_lowCubeArray, s * 6 + face, 0, newLowArray, s * 6 + face, 0);
                    }
                    if (newCoarseArray != null && _coarseCubeArray != null && slot.HasCoarse)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_coarseCubeArray, s * 6 + face, 0, newCoarseArray, s * 6 + face, 0);
                    }
                }
            }

            DestroyRenderTexture(ref _cubeArray);
            DestroyRenderTexture(ref _lowCubeArray);
            DestroyRenderTexture(ref _coarseCubeArray);
            DestroyRenderTexture(ref _lowScratchCubemap);
            DestroyRenderTexture(ref _coarseScratchCubemap);

            _cubeArray = newCubeArray;
            _lowCubeArray = newLowArray;
            _coarseCubeArray = newCoarseArray;
            _slotCapacity = newCapacity;
            return true;
        }

        private void TryShrinkIdleCapacity(int sourceCount)
        {
            int targetTier = QuantizeCapacity(sourceCount);
            if (targetTier >= _slotCapacity || _actualResolution <= 0)
            {
                _shrinkEligibleFrames = 0;
                return;
            }

            _shrinkEligibleFrames++;
            if (_shrinkEligibleFrames <= IdleCaptureReleaseFrames)
                return;
            _shrinkEligibleFrames = 0;

            // Compact any active sources sitting at indices >= targetTier into unclaimed lower slots.
            int oldCapacity = _slotCapacity;
            for (int i = 0; i < sourceCount; i++)
            {
                int srcSlot = _sourceToSlot[i];
                if (srcSlot < targetTier)
                    continue;

                int dstSlot = -1;
                for (int s = 0; s < targetTier; s++)
                {
                    if (!_slotClaimed[s])
                    {
                        dstSlot = s;
                        break;
                    }
                }
                if (dstSlot < 0)
                    return;

                if (_cubeArray != null && _slots[srcSlot].IsValid)
                {
                    for (int face = 0; face < 6; face++)
                        Graphics.CopyTexture(_cubeArray, srcSlot * 6 + face, 0, _cubeArray, dstSlot * 6 + face, 0);
                    if (_lowCubeArray != null && _slots[srcSlot].HasLow)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_lowCubeArray, srcSlot * 6 + face, 0, _lowCubeArray, dstSlot * 6 + face, 0);
                    }
                    if (_coarseCubeArray != null && _slots[srcSlot].HasCoarse)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_coarseCubeArray, srcSlot * 6 + face, 0, _coarseCubeArray, dstSlot * 6 + face, 0);
                    }
                }

                SlotState tmpSlot = _slots[dstSlot];
                _slots[dstSlot] = _slots[srcSlot];
                _slots[srcSlot] = tmpSlot;
                BoardOccluderCapture tmpCapture = _slotCaptures[dstSlot];
                _slotCaptures[dstSlot] = _slotCaptures[srcSlot];
                _slotCaptures[srcSlot] = tmpCapture;

                _slotClaimed[srcSlot] = false;
                _slotClaimed[dstSlot] = true;
                _sourceToSlot[i] = dstSlot;
            }

            if (targetTier == 1)
            {
                RenderTexture newLowCube = _lowResolution > 0
                    ? CreateCube(_lowResolution, 0, _depthFormat, "TSDynamicFoV_LowScratch")
                    : null;
                RenderTexture newCoarseCube = _coarseResolution > 0
                    ? CreateCube(_coarseResolution, 0, _coarseFormat, "TSDynamicFoV_CoarseScratch")
                    : null;
                if ((_lowResolution > 0 && newLowCube == null) || (_coarseResolution > 0 && newCoarseCube == null))
                {
                    DestroyRenderTexture(ref newLowCube);
                    DestroyRenderTexture(ref newCoarseCube);
                    return;
                }

                if (_slots[0].IsValid && _cubeArray != null)
                {
                    for (int face = 0; face < 6; face++)
                        Graphics.CopyTexture(_cubeArray, face, 0, _scratchCubemap, face, 0);
                    if (newLowCube != null && _lowCubeArray != null && _slots[0].HasLow)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_lowCubeArray, face, 0, newLowCube, face, 0);
                    }
                    if (newCoarseCube != null && _coarseCubeArray != null && _slots[0].HasCoarse)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_coarseCubeArray, face, 0, newCoarseCube, face, 0);
                    }
                }

                DestroyRenderTexture(ref _cubeArray);
                DestroyRenderTexture(ref _lowCubeArray);
                DestroyRenderTexture(ref _coarseCubeArray);
                _lowScratchCubemap = newLowCube;
                _coarseScratchCubemap = newCoarseCube;
            }
            else
            {
                RenderTexture newCubeArray = CreateCubeArray(_actualResolution, targetTier, _depthFormat, "TSDynamicFoV_CubeArray");
                if (newCubeArray == null)
                    return;

                RenderTexture newLowArray = _lowResolution > 0
                    ? CreateCubeArray(_lowResolution, targetTier, _depthFormat, "TSDynamicFoV_LowArray")
                    : null;
                RenderTexture newCoarseArray = _coarseResolution > 0
                    ? CreateCubeArray(_coarseResolution, targetTier, _coarseFormat, "TSDynamicFoV_CoarseArray")
                    : null;
                if ((_lowResolution > 0 && newLowArray == null) || (_coarseResolution > 0 && newCoarseArray == null))
                {
                    DestroyRenderTexture(ref newCubeArray);
                    DestroyRenderTexture(ref newLowArray);
                    DestroyRenderTexture(ref newCoarseArray);
                    return;
                }

                for (int s = 0; s < targetTier; s++)
                {
                    if (!_slots[s].IsValid)
                        continue;
                    for (int face = 0; face < 6; face++)
                        Graphics.CopyTexture(_cubeArray, s * 6 + face, 0, newCubeArray, s * 6 + face, 0);
                    if (newLowArray != null && _lowCubeArray != null && _slots[s].HasLow)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_lowCubeArray, s * 6 + face, 0, newLowArray, s * 6 + face, 0);
                    }
                    if (newCoarseArray != null && _coarseCubeArray != null && _slots[s].HasCoarse)
                    {
                        for (int face = 0; face < 6; face++)
                            Graphics.CopyTexture(_coarseCubeArray, s * 6 + face, 0, newCoarseArray, s * 6 + face, 0);
                    }
                }

                DestroyRenderTexture(ref _cubeArray);
                DestroyRenderTexture(ref _lowCubeArray);
                DestroyRenderTexture(ref _coarseCubeArray);
                _cubeArray = newCubeArray;
                _lowCubeArray = newLowArray;
                _coarseCubeArray = newCoarseArray;
            }

            for (int s = targetTier; s < oldCapacity; s++)
            {
                ClearSlotState(_slots[s]);
                _slotCaptures[s]?.Dispose();
                _slotCaptures[s] = null;
            }

            _slotCapacity = targetTier;
            _requestedCapacity = targetTier;
        }

        private bool TryCreateRenderTextures(int resolution, int capacity, bool needCoarseCube)
        {
            // Both native occluder materials write squared radial depth in red.
            _depthFormat = SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Render) &&
                           SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Sample)
                ? GraphicsFormat.R32_SFloat : GraphicsFormat.R32G32_SFloat;

            _scratchCubemap = CreateCube(resolution, 24, _depthFormat, "TSDynamicFoV_ScratchCube");
            if (_scratchCubemap == null)
                return false;

            // The camera cubemap already contains the entire cache with one
            // source. Keep an array only when several captures must coexist.
            if (capacity > 1)
            {
                _cubeArray = CreateCubeArray(resolution, capacity, _depthFormat, "TSDynamicFoV_CubeArray");
                if (_cubeArray == null)
                    return false;
            }

            _actualResolution = resolution;
            _slotCapacity = capacity;

            if (needCoarseCube)
                EnsureAuxTextures();

            return true;
        }

        private void SyncAuxTextures(bool needCoarseCube)
        {
            if (needCoarseCube)
            {
                if (_coarseMaterial != null && (_coarseResolution == 0 || (_actualResolution > 256 && _lowResolution == 0)))
                    EnsureAuxTextures();
            }
            else if (_lowResolution > 0 || _coarseResolution > 0)
            {
                ReleaseLowTextures();
                ReleaseCoarseTextures();
                for (int i = 0; i < MaxSlots; i++)
                {
                    _slots[i].HasLow = false;
                    _slots[i].HasCoarse = false;
                }
            }
        }

        private void EnsureAuxTextures()
        {
            if (_coarseMaterial == null || _actualResolution <= 0 || _slotCapacity <= 0)
                return;

            // Fixed 256x256 wide-penumbra cubemap when fine resolution > 256 so distant penumbras run
            // O(1) 3x3 = 9 Gathers at both 512 and 1024 instead of 36..144 Gathers!
            if (_actualResolution > 256 && _lowResolution == 0)
            {
                const int lowRes = 256;
                bool lowReady;
                if (_slotCapacity > 1)
                {
                    _lowCubeArray = CreateCubeArray(lowRes, _slotCapacity, _depthFormat, "TSDynamicFoV_LowArray");
                    lowReady = _lowCubeArray != null;
                }
                else
                {
                    _lowScratchCubemap = CreateCube(lowRes, 0, _depthFormat, "TSDynamicFoV_LowScratch");
                    lowReady = _lowScratchCubemap != null;
                }

                if (lowReady)
                    _lowResolution = lowRes;
                else
                    ReleaseLowTextures();
            }

            if (_coarseResolution == 0)
            {
                int coarseRes = _actualResolution >= 512 ? 64 : 32;
                _coarseFormat = SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.Render) &&
                                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.Sample)
                    ? GraphicsFormat.R16G16B16A16_SFloat
                    : GraphicsFormat.R32G32B32A32_SFloat;
                if (SystemInfo.IsFormatSupported(_coarseFormat, FormatUsage.Render) &&
                    SystemInfo.IsFormatSupported(_coarseFormat, FormatUsage.Sample))
                {
                    bool coarseReady;
                    if (_slotCapacity > 1)
                    {
                        _coarseCubeArray = CreateCubeArray(coarseRes, _slotCapacity, _coarseFormat, "TSDynamicFoV_CoarseArray");
                        coarseReady = _coarseCubeArray != null;
                    }
                    else
                    {
                        _coarseScratchCubemap = CreateCube(coarseRes, 0, _coarseFormat, "TSDynamicFoV_CoarseScratch");
                        coarseReady = _coarseScratchCubemap != null;
                    }

                    if (coarseReady)
                        _coarseResolution = coarseRes;
                    else
                        ReleaseCoarseTextures();
                }
            }
        }

        private static RenderTexture CreateCube(int resolution, int depthBits, GraphicsFormat format, string name)
        {
            var rt = new RenderTexture(resolution, resolution, depthBits, format, 0)
            {
                name = name,
                dimension = TextureDimension.Cube,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false,
                useDynamicScale = false,
                bindTextureMS = false,
                antiAliasing = 1
            };
            try
            {
                if (!rt.Create())
                {
                    UnityEngine.Object.Destroy(rt);
                    return null;
                }
                return rt;
            }
            catch (UnityException)
            {
                UnityEngine.Object.Destroy(rt);
                return null;
            }
        }

        private static RenderTexture CreateCubeArray(int resolution, int capacity, GraphicsFormat format, string name)
        {
            var desc = new RenderTextureDescriptor(resolution, resolution)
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
            var rt = new RenderTexture(desc)
            {
                name = name,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            try
            {
                if (!rt.Create())
                {
                    UnityEngine.Object.Destroy(rt);
                    return null;
                }
                return rt;
            }
            catch (UnityException)
            {
                UnityEngine.Object.Destroy(rt);
                return null;
            }
        }

        private static Mesh CreateFullscreenQuadMesh()
        {
            var mesh = new Mesh
            {
                name = "TSDynamicFoV_FullscreenQuad",
                hideFlags = HideFlags.HideAndDontSave,
                vertices = new[]
                {
                    new Vector3(0f, 0f, 0f),
                    new Vector3(0f, 1f, 0f),
                    new Vector3(1f, 1f, 0f),
                    new Vector3(1f, 0f, 0f)
                },
                uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f),
                    new Vector2(1f, 0f)
                },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            mesh.UploadMeshData(true);
            return mesh;
        }

        private static void DestroyRenderTexture(ref RenderTexture rt)
        {
            if (rt != null)
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                rt = null;
            }
        }

        private void ReleaseLowTextures()
        {
            _lowResolution = 0;
            DestroyRenderTexture(ref _lowScratchCubemap);
            DestroyRenderTexture(ref _lowCubeArray);
        }

        private void ReleaseCoarseTextures()
        {
            _coarseResolution = 0;
            DestroyRenderTexture(ref _coarseScratchCubemap);
            DestroyRenderTexture(ref _coarseCubeArray);
        }

        private void ReleaseRenderTextures()
        {
            _slotCapacity = 0;
            _actualResolution = 0;
            ReleaseLowTextures();
            ReleaseCoarseTextures();
            DestroyRenderTexture(ref _scratchCubemap);
            DestroyRenderTexture(ref _cubeArray);
        }

        public void Dispose()
        {
            ResetBoardCache();
            ReleaseRenderTextures();

            if (_auxCmd != null)
            {
                _auxCmd.Dispose();
                _auxCmd = null;
            }

            if (_quadMesh != null)
            {
                UnityEngine.Object.Destroy(_quadMesh);
                _quadMesh = null;
            }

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

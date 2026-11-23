using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Logging;
using TSDynamicFoV.Core;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    /// <summary>
    /// Captures TaleSpire's native occluders into a 12-slot R32G32_SFloat CubeArray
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
            public bool IsValid;
            public bool Dirty;
            public int LastUsedFrame;
        }

        private readonly SlotState[] _slots = new SlotState[MaxSlots];
        private readonly int[] _sourceToSlot = new int[MaxSlots];
        private readonly bool[] _slotClaimed = new bool[MaxSlots];
        private readonly List<int> _dirtyCaptureOrder = new List<int>(MaxSlots);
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
        private int _frameCounter;
        private bool _resourcesInitialized;

        public RenderTexture CubeArray => _cubeArray;
        public Vector4[] PackedPosRange { get; } = new Vector4[MaxSlots];
        public Vector4[] PackedParams { get; } = new Vector4[MaxSlots];
        public int ValidSourceCount { get; private set; }
        public int PendingDirtyCount { get; private set; }
        public double LastCaptureMs { get; private set; }
        public int TotalCaptures { get; private set; }
        public string LastError { get; private set; } = string.Empty;

        public CubemapCaptureService()
        {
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
            ManualLogSource logger)
        {
            _frameCounter++;
            ValidSourceCount = 0;
            PendingDirtyCount = 0;

            if (activeSources == null || activeSources.Count == 0 || boardPresentation == null)
                return;

            if (!EnsureResources(resolution, logger))
                return;

            int sourceCount = Math.Min(activeSources.Count, MaxSlots);
            AssignStableSlots(activeSources, sourceCount);

            _dirtyCaptureOrder.Clear();
            for (int i = 0; i < sourceCount; i++)
            {
                int slotIdx = _sourceToSlot[i];
                SlotState slot = _slots[slotIdx];
                ResolvedVisionSource src = activeSources[i];

                bool dirty = !slot.IsValid
                    || slot.Dirty
                    || !string.Equals(slot.CreatureId, src.Id, StringComparison.OrdinalIgnoreCase)
                    || FoVLogic.NeedsRecapture(
                        slot.CapturedEyePos.x, slot.CapturedEyePos.y, slot.CapturedEyePos.z,
                        src.EyeX, src.EyeY, src.EyeZ,
                        slot.CapturedBoardCounter, boardCounter,
                        slot.CapturedRange, captureRange);

                if (dirty)
                    _dirtyCaptureOrder.Add(i);
            }

            // Capture never-validated slots first so newly visible sources appear immediately
            _dirtyCaptureOrder.Sort((a, b) =>
            {
                bool aValid = _slots[_sourceToSlot[a]].IsValid;
                bool bValid = _slots[_sourceToSlot[b]].IsValid;
                if (aValid == bValid)
                    return a.CompareTo(b);
                return aValid ? 1 : -1;
            });

            PendingDirtyCount = _dirtyCaptureOrder.Count;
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
                    if (CaptureSlot(slotIdx, src, boardPresentation, boardCounter, captureRange, logger))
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
                    src.EffectiveRangeTiles);

                PackedParams[packed] = new Vector4(
                    slotIdx,
                    rangeFadeTiles,
                    selfRevealRadius,
                    1f);

                packed++;
            }

            ValidSourceCount = packed;
        }

        private void AssignStableSlots(IReadOnlyList<ResolvedVisionSource> activeSources, int sourceCount)
        {
            for (int s = 0; s < MaxSlots; s++)
                _slotClaimed[s] = false;

            for (int i = 0; i < sourceCount; i++)
            {
                _sourceToSlot[i] = -1;
                string id = activeSources[i].Id;
                for (int s = 0; s < MaxSlots; s++)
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
            }
        }

        private int FindFreeOrLruSlot()
        {
            for (int s = 0; s < MaxSlots; s++)
            {
                if (!_slotClaimed[s] && string.IsNullOrEmpty(_slots[s].CreatureId))
                    return s;
            }

            int bestSlot = 0;
            int oldestFrame = int.MaxValue;
            for (int s = 0; s < MaxSlots; s++)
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
                boardPresentation.CullAndRenderOccludersToCubemap(
                    _captureCamera,
                    eyePos,
                    captureRange,
                    _scratchCubemap,
                    _tilePropOccluderMaterial,
                    _dummyFloorMesh,
                    _standardOccluderMaterial,
                    OccluderLayerId);

                for (int face = 0; face < 6; face++)
                    Graphics.CopyTexture(_scratchCubemap, face, 0, _cubeArray, slotIdx * 6 + face, 0);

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
                LastError = ex.Message;
                logger?.LogWarning($"FoV cubemap capture failed for '{source.Name}': {ex.Message}");
                return false;
            }
            finally
            {
                QualitySettings.shadowDistance = savedShadowDistance;
                SharedBatchRenderer.SetBatchShadowRenderingState(true);
            }
        }

        private bool EnsureResources(int resolution, ManualLogSource logger)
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
                _captureCamera.backgroundColor = new Color(45f, 0f, 0f, 0f);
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

            if (_currentResolution != resolution || _scratchCubemap == null || _cubeArray == null)
                RebuildRenderTextures(resolution);

            return _scratchCubemap != null && _cubeArray != null;
        }

        private void RebuildRenderTextures(int resolution)
        {
            ReleaseRenderTextures();

            _scratchCubemap = new RenderTexture(resolution, resolution, 24, GraphicsFormat.R32G32_SFloat, 0)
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
            _scratchCubemap.Create();

            var arrayDesc = new RenderTextureDescriptor(resolution, resolution)
            {
                graphicsFormat = GraphicsFormat.R32G32_SFloat,
                depthBufferBits = 0,
                dimension = TextureDimension.CubeArray,
                volumeDepth = MaxSlots * 6,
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
            _cubeArray.Create();

            _currentResolution = resolution;
            MarkAllDirty();
            for (int i = 0; i < MaxSlots; i++)
                _slots[i].IsValid = false;
        }

        private void ReleaseRenderTextures()
        {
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

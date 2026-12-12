using System;
using TSDynamicFoV.Config;
using TSDynamicFoV.Presets;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    /// <summary>
    /// Injects the screen-space FoV post-process pass at CameraEvent.AfterForwardAlpha
    /// and keeps inverse projection / camera-to-world matrices synced per frame in OnPreRender.
    /// </summary>
    public sealed class ScreenSpaceFoVRenderer : IDisposable
    {
        private static readonly int TempColorId = Shader.PropertyToID("_TSDynamicFoVTempColor");
        private static readonly int FrameSizeId = Shader.PropertyToID("_FoVFrameSize");
        private static readonly int MaskId = Shader.PropertyToID("_FoVMask");
        private static readonly int MaskPhaseId = Shader.PropertyToID("_FoVMaskPhase");
        private static readonly int MaskSizeId = Shader.PropertyToID("_FoVMaskSize");
        private static readonly int CubeId = Shader.PropertyToID("_FoVCube");
        private static readonly int CubeArrayId = Shader.PropertyToID("_FoVCubeArray");
        private static readonly int LowCubeId = Shader.PropertyToID("_FoVLowCube");
        private static readonly int LowCubeArrayId = Shader.PropertyToID("_FoVLowCubeArray");
        private static readonly int LowSizeId = Shader.PropertyToID("_FoVLowSize");
        private static readonly int CoarseCubeId = Shader.PropertyToID("_FoVCoarseCube");
        private static readonly int CoarseCubeArrayId = Shader.PropertyToID("_FoVCoarseCubeArray");
        private static readonly int CoarseSizeId = Shader.PropertyToID("_FoVCoarseSize");
        private static readonly int InvProjId = Shader.PropertyToID("_FoVInvProj");
        private static readonly int CamToWorldId = Shader.PropertyToID("_FoVCamToWorld");
        private static readonly int ViewProjId = Shader.PropertyToID("_FoVViewProj");
        private static readonly int SourceCountId = Shader.PropertyToID("_FoVSourceCount");
        private static readonly int SourcePosRangeId = Shader.PropertyToID("_FoVSourcePosRange");
        private static readonly int SourceParamsId = Shader.PropertyToID("_FoVSourceParams");
        private static readonly int SourceLivePosId = Shader.PropertyToID("_FoVSourceLivePos");
        private static readonly int EnabledWeightId = Shader.PropertyToID("_FoVEnabledWeight");
        private static readonly int ShadowStyleId = Shader.PropertyToID("_FoVShadowStyle");
        private static readonly int DepthBiasId = Shader.PropertyToID("_FoVDepthBias");
        private static readonly int SlopeBiasId = Shader.PropertyToID("_FoVSlopeBias");
        private static readonly int EdgeSoftnessId = Shader.PropertyToID("_FoVEdgeSoftness");
        private static readonly int PcfRadiusId = Shader.PropertyToID("_FoVPcfRadius");
        private static readonly int CubeSizeId = Shader.PropertyToID("_FoVCubeSize");
        private static readonly int PcssRadiusId = Shader.PropertyToID("_FoVPcssSourceRadius");
        private static readonly int QualityId = Shader.PropertyToID("_FoVQuality");

        private readonly FoVShadowHistory _history = new FoVShadowHistory();
        private Material _material;
        private CommandBuffer _cmdBuffer;
        private Camera _attachedCamera;
        private bool _cmdAttached;
        private bool _lastCameraHdr;
        private bool _subscribedCameraEvents;
        private bool _pcssEnabled;
        private bool _singleCubeEnabled;
        private bool _directMultiplyMode;
        private Vector2Int _maskSize;

        // Cached uniform state to skip redundant Material.Set* calls each frame.
        private Vector2Int _lastFrameSize;
        private RenderTexture _lastDepthCube;
        private RenderTexture _lastLowCube;
        private RenderTexture _lastCoarseCube;
        private float _lastLowSize = -1f;
        private float _lastCoarseSize = -1f;
        private float _lastCubeSize = -1f;
        private int _lastSourceCount = -1;
        private float _lastEnabledWeight = -1f;
        private Vector4 _lastShadowStyle = new Vector4(-1f, -1f, -1f, -1f);
        private int _lastQuality = -1;
        private readonly Vector4[] _lastPosRange = new Vector4[Core.FoVLogic.MaxSupportedSources];
        private readonly Vector4[] _lastSourceParams = new Vector4[Core.FoVLogic.MaxSupportedSources];
        private readonly Vector4[] _lastLivePos = new Vector4[Core.FoVLogic.MaxSupportedSources];
        private bool _arraysUploaded;

        internal static bool SupportsHalfResolution { get; } = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf);

        public bool Initialize(Shader fovShader)
        {
            Dispose();

            if (fovShader == null || !fovShader.isSupported)
                return false;

            _pcssEnabled = false;
            _singleCubeEnabled = false;
            ResetUniformCache();
            _material = new Material(fovShader)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            // Upload compile-time shader constants once instead of every frame.
            _material.SetFloat(DepthBiasId, FoVSettings.DepthBias);
            _material.SetFloat(SlopeBiasId, FoVSettings.SlopeBias);
            _material.SetFloat(EdgeSoftnessId, FoVSettings.EdgeSoftness);
            _material.SetFloat(PcfRadiusId, FoVSettings.PcfRadius);
            _material.SetFloat(PcssRadiusId, FoVSettings.PcssSourceRadius);

            _cmdBuffer = new CommandBuffer
            {
                name = "TSDynamicFoV_ShadowPass"
            };

            Camera.onPreRender += OnCameraPreRender;
            Camera.onPostRender += OnCameraPostRender;
            _subscribedCameraEvents = true;
            return true;
        }

        internal void Suspend()
        {
            DetachCommandBuffer();
            _history.Dispose();
            _cmdBuffer?.Clear();
            if (_material == null || _lastDepthCube == null) return;
            _material.SetTexture(_singleCubeEnabled ? CubeId : CubeArrayId, null);
            _material.SetTexture(_singleCubeEnabled ? LowCubeId : LowCubeArrayId, null);
            _material.SetTexture(_singleCubeEnabled ? CoarseCubeId : CoarseCubeArrayId, null);
            ResetUniformCache();
        }

        internal void UpdateFrame(
            Camera camera,
            bool shouldRender,
            float effectiveWeight,
            RenderTexture depthCube,
            int sourceCount,
            Vector4[] posRange,
            Vector4[] sourceParams,
            FoVSettings settings,
            ShadowPreset preset = null,
            int boardCounter = 0,
            string[] sourceIds = null,
            Vector4[] livePos = null,
            RenderTexture coarseCube = null,
            int coarseResolution = 0,
            RenderTexture lowCube = null,
            int lowResolution = 0)
        {
            if (!shouldRender ||
                camera == null ||
                _material == null ||
                _cmdBuffer == null ||
                depthCube == null ||
                sourceCount <= 0 ||
                effectiveWeight <= 0.0001f ||
                settings == null || preset == null)
            {
                if (_cmdAttached || _history.Active)
                    Suspend();
                return;
            }

            var quality = settings.PcfQualityMode.Value;
            bool usePcss = quality == PcfQuality.Pcss;
            bool useHalfResolution = usePcss && settings.PcssResolution.Value == PcssRenderResolution.Half && SupportsHalfResolution;
            // Temporal reprojection is only needed to reconstruct 2x2 subpixel phase jitter in Half-res mode;
            // Full (100%) mode is 100% deterministic, so skipping history eliminates 3 extra fullscreen passes!
            bool useTemporal = useHalfResolution;
            var frameSize = new Vector2Int(Math.Max(1, camera.scaledPixelWidth), Math.Max(1, camera.scaledPixelHeight));
            var maskSize = useHalfResolution
                ? new Vector2Int((frameSize.x + 1) / 2, (frameSize.y + 1) / 2)
                : Vector2Int.zero;
            bool historyChanged = _history.Resize(useTemporal ? frameSize : Vector2Int.zero);
            bool canDirectMultiply = (preset.Desaturation == 0 || preset.Darkness >= 100) &&
                                     (!useHalfResolution || _history.Active);
            if (camera != _attachedCamera || camera.allowHDR != _lastCameraHdr || !_cmdAttached ||
                maskSize != _maskSize || _directMultiplyMode != canDirectMultiply || historyChanged)
            {
                AttachToCamera(camera, maskSize, canDirectMultiply);
            }

            if (_history.Active)
            {
                _history.ObserveSources(depthCube, boardCounter, sourceCount, sourceIds, posRange, sourceParams, livePos);
            }

            if ((camera.depthTextureMode & DepthTextureMode.Depth) == 0)
                camera.depthTextureMode |= DepthTextureMode.Depth;

            if (_lastFrameSize != frameSize)
            {
                _material.SetVector(FrameSizeId, new Vector4(frameSize.x, frameSize.y, 1f / frameSize.x, 1f / frameSize.y));
                _lastFrameSize = frameSize;
            }

            bool singleCube = depthCube.dimension == TextureDimension.Cube;
            if (_singleCubeEnabled != singleCube)
            {
                if (singleCube)
                    _material.EnableKeyword("FOV_SINGLE_CUBE");
                else
                    _material.DisableKeyword("FOV_SINGLE_CUBE");
                _material.SetTexture(singleCube ? CubeArrayId : CubeId, null);
                _material.SetTexture(singleCube ? LowCubeArrayId : LowCubeId, null);
                _material.SetTexture(singleCube ? CoarseCubeArrayId : CoarseCubeId, null);
                _lastDepthCube = null;
                _lastLowCube = null;
                _lastCoarseCube = null;
                _singleCubeEnabled = singleCube;
            }

            if (!ReferenceEquals(_lastDepthCube, depthCube))
            {
                _material.SetTexture(singleCube ? CubeId : CubeArrayId, depthCube);
                _lastDepthCube = depthCube;
            }

            // Always bind a dimension-matching texture to auxiliary cube/array SRVs so D3D11
            // never receives a 2D whiteTexture fallback in a TextureCubeArray slot.
            bool bindLow = usePcss && lowCube != null && lowResolution > 0;
            RenderTexture effectiveLow = bindLow ? lowCube : depthCube;
            float effectiveLowSize = bindLow ? lowResolution : 0f;
            if (!ReferenceEquals(_lastLowCube, effectiveLow))
            {
                _material.SetTexture(singleCube ? LowCubeId : LowCubeArrayId, effectiveLow);
                _lastLowCube = effectiveLow;
            }
            if (_lastLowSize != effectiveLowSize)
            {
                _material.SetFloat(LowSizeId, effectiveLowSize);
                _lastLowSize = effectiveLowSize;
            }

            bool bindCoarse = usePcss && coarseCube != null && coarseResolution > 0;
            RenderTexture effectiveCoarse = bindCoarse ? coarseCube : depthCube;
            float effectiveCoarseSize = bindCoarse ? coarseResolution : 0f;
            if (!ReferenceEquals(_lastCoarseCube, effectiveCoarse))
            {
                _material.SetTexture(singleCube ? CoarseCubeId : CoarseCubeArrayId, effectiveCoarse);
                _lastCoarseCube = effectiveCoarse;
            }
            if (_lastCoarseSize != effectiveCoarseSize)
            {
                _material.SetFloat(CoarseSizeId, effectiveCoarseSize);
                _lastCoarseSize = effectiveCoarseSize;
            }

            bool countChanged = _lastSourceCount != sourceCount;
            if (countChanged)
            {
                _material.SetInt(SourceCountId, sourceCount);
                _lastSourceCount = sourceCount;
            }

            Vector4[] effectiveLive = livePos ?? posRange;
            if (!_arraysUploaded || countChanged || VectorArrayChanged(_lastPosRange, posRange, sourceCount))
            {
                _material.SetVectorArray(SourcePosRangeId, posRange);
                Array.Copy(posRange, _lastPosRange, sourceCount);
            }
            if (!_arraysUploaded || countChanged || VectorArrayChanged(_lastSourceParams, sourceParams, sourceCount))
            {
                _material.SetVectorArray(SourceParamsId, sourceParams);
                Array.Copy(sourceParams, _lastSourceParams, sourceCount);
            }
            if (!_arraysUploaded || countChanged || VectorArrayChanged(_lastLivePos, effectiveLive, sourceCount))
            {
                _material.SetVectorArray(SourceLivePosId, effectiveLive);
                Array.Copy(effectiveLive, _lastLivePos, sourceCount);
            }
            _arraysUploaded = true;

            float clampedWeight = Mathf.Clamp01(effectiveWeight);
            if (_lastEnabledWeight != clampedWeight)
            {
                _material.SetFloat(EnabledWeightId, clampedWeight);
                _lastEnabledWeight = clampedWeight;
            }

            var style = new Vector4(preset.Darkness * 0.01f, preset.Desaturation * 0.01f, preset.CoolTint * 0.01f, 0f);
            if (_lastShadowStyle != style)
            {
                _material.SetVector(ShadowStyleId, style);
                _lastShadowStyle = style;
            }

            float cubeWidth = depthCube.width;
            if (_lastCubeSize != cubeWidth)
            {
                _material.SetFloat(CubeSizeId, cubeWidth);
                _lastCubeSize = cubeWidth;
            }

            if (_pcssEnabled != usePcss)
            {
                if (usePcss)
                    _material.EnableKeyword("FOV_PCSS");
                else
                    _material.DisableKeyword("FOV_PCSS");
                _pcssEnabled = usePcss;
            }

            int qualityInt = (int)quality;
            if (_lastQuality != qualityInt)
            {
                _material.SetInt(QualityId, qualityInt);
                _lastQuality = qualityInt;
            }
        }

        private void ResetUniformCache()
        {
            _lastFrameSize = Vector2Int.zero;
            _lastDepthCube = null;
            _lastLowCube = null;
            _lastCoarseCube = null;
            _lastLowSize = -1f;
            _lastCoarseSize = -1f;
            _lastCubeSize = -1f;
            _lastSourceCount = -1;
            _lastEnabledWeight = -1f;
            _lastShadowStyle = new Vector4(-1f, -1f, -1f, -1f);
            _lastQuality = -1;
            _arraysUploaded = false;
        }

        private static bool VectorArrayChanged(Vector4[] cached, Vector4[] current, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (cached[i] != current[i])
                    return true;
            }
            return false;
        }

        private void AttachToCamera(Camera camera, Vector2Int maskSize, bool directMultiply)
        {
            DetachCommandBuffer();
            if (camera == null || _cmdBuffer == null || _material == null)
                return;

            _maskSize = maskSize;
            _directMultiplyMode = directMultiply;
            bool halfResolution = maskSize.x > 0;
            _material.SetVector(MaskPhaseId, Vector4.zero);
            _material.SetVector(MaskSizeId, halfResolution
                ? new Vector4(maskSize.x, maskSize.y, 1f / maskSize.x, 1f / maskSize.y)
                : Vector4.zero);

            RecordCommandBuffer(camera.allowHDR);

            if ((camera.depthTextureMode & DepthTextureMode.Depth) == 0)
                camera.depthTextureMode |= DepthTextureMode.Depth;

            camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _cmdBuffer);
            _attachedCamera = camera;
            _lastCameraHdr = camera.allowHDR;
            _cmdAttached = true;
        }

        private void RecordCommandBuffer(bool allowHdr)
        {
            _cmdBuffer.Clear();
            bool halfResolution = _maskSize.x > 0;

            if (_directMultiplyMode)
            {
                if (halfResolution && _history.Active)
                {
                    // Half-res temporal PCSS direct multiply: zero TempColorId copy, zero CopyTexture!
                    _cmdBuffer.GetTemporaryRT(MaskId, _maskSize.x, _maskSize.y, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
                    _cmdBuffer.Blit(Texture2D.whiteTexture, MaskId, _material, 1);
                    _history.Record(_cmdBuffer, Texture2D.whiteTexture, _material, directMultiply: true);
                    _cmdBuffer.ReleaseTemporaryRT(MaskId);
                }
                else
                {
                    // Zero temporary RenderTextures and zero Blit copies: attenuate CameraTarget in-place!
                    _cmdBuffer.Blit(Texture2D.whiteTexture, BuiltinRenderTextureType.CameraTarget, _material, 8);
                }
            }
            else
            {
                RenderTextureFormat fmt = allowHdr ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default;
                _cmdBuffer.GetTemporaryRT(TempColorId, -1, -1, 0, FilterMode.Bilinear, fmt);
                _cmdBuffer.Blit(BuiltinRenderTextureType.CameraTarget, TempColorId);
                if (halfResolution)
                {
                    _cmdBuffer.GetTemporaryRT(MaskId, _maskSize.x, _maskSize.y, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
                    _cmdBuffer.Blit(TempColorId, MaskId, _material, 1);
                }
                if (_history.Active)
                    _history.Record(_cmdBuffer, TempColorId, _material, directMultiply: false);
                else
                    _cmdBuffer.Blit(TempColorId, BuiltinRenderTextureType.CameraTarget, _material, halfResolution ? 2 : 0);
                if (halfResolution)
                    _cmdBuffer.ReleaseTemporaryRT(MaskId);
                _cmdBuffer.ReleaseTemporaryRT(TempColorId);
            }
        }

        private void DetachCommandBuffer()
        {
            if (_cmdAttached && _attachedCamera != null && _cmdBuffer != null)
            {
                try
                {
                    _attachedCamera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _cmdBuffer);
                }
                catch
                {
                    // Ignore errors if camera was destroyed during scene unload
                }
            }

            _attachedCamera = null;
            _cmdAttached = false;
            _history.Invalidate();
        }

        private void OnCameraPreRender(Camera cam)
        {
            if (_cmdAttached && cam == _attachedCamera && _material != null)
            {
                var projection = cam.projectionMatrix;
                _material.SetMatrix(InvProjId, projection.inverse);
                _material.SetMatrix(CamToWorldId, cam.cameraToWorldMatrix);
                if (_pcssEnabled)
                    _material.SetMatrix(ViewProjId, projection * cam.worldToCameraMatrix);
                if (_history.Active)
                {
                    _history.BeginFrame(cam, _material, _maskSize.x > 0);
                    RecordCommandBuffer(cam.allowHDR);
                }
            }
        }

        private void OnCameraPostRender(Camera cam)
        {
            if (_cmdAttached && cam == _attachedCamera && _history.Active)
                _history.EndFrame();
        }

        public void InvalidateHistory() => _history.Invalidate();

        public void Dispose()
        {
            if (_subscribedCameraEvents)
            {
                Camera.onPreRender -= OnCameraPreRender;
                Camera.onPostRender -= OnCameraPostRender;
                _subscribedCameraEvents = false;
            }

            DetachCommandBuffer();
            _history.Dispose();

            if (_cmdBuffer != null)
            {
                _cmdBuffer.Dispose();
                _cmdBuffer = null;
            }

            if (_material != null)
            {
                UnityEngine.Object.Destroy(_material);
                _material = null;
            }
        }
    }
}

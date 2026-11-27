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

        internal static bool SupportsHalfResolution { get; } = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf);

        public bool Initialize(Shader fovShader)
        {
            Dispose();

            if (fovShader == null || !fovShader.isSupported)
                return false;

            _pcssEnabled = false;
            _singleCubeEnabled = false;
            _material = new Material(fovShader)
            {
                hideFlags = HideFlags.HideAndDontSave
            };

            _cmdBuffer = new CommandBuffer
            {
                name = "TSDynamicFoV_ShadowPass"
            };

            Camera.onPreRender += OnCameraPreRender;
            Camera.onPostRender += OnCameraPostRender;
            _subscribedCameraEvents = true;
            return true;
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
                DetachCommandBuffer();
                _history.Dispose();
                return;
            }

            var quality = settings.PcfQualityMode.Value;
            bool usePcss = quality == PcfQuality.Pcss;
            bool useHalfResolution = usePcss && settings.PcssResolution.Value == PcssRenderResolution.Half && SupportsHalfResolution;
            // Temporal reprojection is only needed to reconstruct 2x2 subpixel phase jitter in Half-res mode;
            // Full (100%) mode is 100% deterministic, so skipping history eliminates 3 extra fullscreen passes!
            bool useTemporal = useHalfResolution;
            bool canDirectMultiply = !useHalfResolution && (preset.Desaturation == 0 || preset.Darkness >= 100);
            var frameSize = new Vector2Int(Math.Max(1, camera.scaledPixelWidth), Math.Max(1, camera.scaledPixelHeight));
            var maskSize = useHalfResolution
                ? new Vector2Int((frameSize.x + 1) / 2, (frameSize.y + 1) / 2)
                : Vector2Int.zero;
            bool historyChanged = _history.Resize(useTemporal ? frameSize : Vector2Int.zero);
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
                _singleCubeEnabled = singleCube;
            }
            _material.SetTexture(singleCube ? CubeId : CubeArrayId, depthCube);
            if (usePcss && lowCube != null && lowResolution > 0)
            {
                _material.SetTexture(singleCube ? LowCubeId : LowCubeArrayId, lowCube);
                _material.SetFloat(LowSizeId, lowResolution);
            }
            else
            {
                _material.SetFloat(LowSizeId, 0f);
            }
            if (usePcss && coarseCube != null && coarseResolution > 0)
            {
                _material.SetTexture(singleCube ? CoarseCubeId : CoarseCubeArrayId, coarseCube);
                _material.SetFloat(CoarseSizeId, coarseResolution);
            }
            else
            {
                _material.SetFloat(CoarseSizeId, 0f);
            }
            _material.SetInt(SourceCountId, sourceCount);
            _material.SetVectorArray(SourcePosRangeId, posRange);
            _material.SetVectorArray(SourceParamsId, sourceParams);
            _material.SetVectorArray(SourceLivePosId, livePos ?? posRange);
            _material.SetFloat(EnabledWeightId, Mathf.Clamp01(effectiveWeight));
            _material.SetVector(ShadowStyleId, new Vector4(preset.Darkness * 0.01f, preset.Desaturation * 0.01f, preset.CoolTint * 0.01f, 0));
            _material.SetFloat(DepthBiasId, FoVSettings.DepthBias);
            _material.SetFloat(SlopeBiasId, FoVSettings.SlopeBias);
            _material.SetFloat(EdgeSoftnessId, FoVSettings.EdgeSoftness);
            _material.SetFloat(PcfRadiusId, FoVSettings.PcfRadius);
            _material.SetFloat(CubeSizeId, depthCube.width);
            if (_pcssEnabled != usePcss)
            {
                if (usePcss)
                    _material.EnableKeyword("FOV_PCSS");
                else
                    _material.DisableKeyword("FOV_PCSS");
                _pcssEnabled = usePcss;
            }
            if (usePcss)
                _material.SetFloat(PcssRadiusId, FoVSettings.PcssSourceRadius);
            _material.SetInt(QualityId, (int)quality);
        }

        private void AttachToCamera(Camera camera, Vector2Int maskSize, bool directMultiply)
        {
            DetachCommandBuffer();
            if (camera == null || _cmdBuffer == null || _material == null)
                return;

            _cmdBuffer.Clear();
            _maskSize = maskSize;
            _directMultiplyMode = directMultiply;
            bool halfResolution = maskSize.x > 0;
            _material.SetVector(MaskPhaseId, Vector4.zero);
            _material.SetVector(MaskSizeId, halfResolution
                ? new Vector4(maskSize.x, maskSize.y, 1f / maskSize.x, 1f / maskSize.y)
                : Vector4.zero);

            if (directMultiply)
            {
                // Zero temporary RenderTextures and zero Blit copies: attenuate CameraTarget in-place!
                _cmdBuffer.Blit(Texture2D.whiteTexture, BuiltinRenderTextureType.CameraTarget, _material, 8);
            }
            else
            {
                RenderTextureFormat fmt = camera.allowHDR ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default;
                _cmdBuffer.GetTemporaryRT(TempColorId, -1, -1, 0, FilterMode.Bilinear, fmt);
                _cmdBuffer.Blit(BuiltinRenderTextureType.CameraTarget, TempColorId);
                if (halfResolution)
                {
                    _cmdBuffer.GetTemporaryRT(MaskId, maskSize.x, maskSize.y, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
                    _cmdBuffer.Blit(TempColorId, MaskId, _material, 1);
                }
                if (_history.Active)
                    _history.Record(_cmdBuffer, TempColorId, _material);
                else
                    _cmdBuffer.Blit(TempColorId, BuiltinRenderTextureType.CameraTarget, _material, halfResolution ? 2 : 0);
                if (halfResolution)
                    _cmdBuffer.ReleaseTemporaryRT(MaskId);
                _cmdBuffer.ReleaseTemporaryRT(TempColorId);
            }

            if ((camera.depthTextureMode & DepthTextureMode.Depth) == 0)
                camera.depthTextureMode |= DepthTextureMode.Depth;

            camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _cmdBuffer);
            _attachedCamera = camera;
            _lastCameraHdr = camera.allowHDR;
            _cmdAttached = true;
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
                    _history.BeginFrame(cam, _material, _maskSize.x > 0);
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

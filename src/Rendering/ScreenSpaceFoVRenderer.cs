using System;
using TSDynamicFoV.Config;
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
        private static readonly int MaskSizeId = Shader.PropertyToID("_FoVMaskSize");
        private static readonly int CubeArrayId = Shader.PropertyToID("_FoVCubeArray");
        private static readonly int InvProjId = Shader.PropertyToID("_FoVInvProj");
        private static readonly int CamToWorldId = Shader.PropertyToID("_FoVCamToWorld");
        private static readonly int SourceCountId = Shader.PropertyToID("_FoVSourceCount");
        private static readonly int SourcePosRangeId = Shader.PropertyToID("_FoVSourcePosRange");
        private static readonly int SourceParamsId = Shader.PropertyToID("_FoVSourceParams");
        private static readonly int EnabledWeightId = Shader.PropertyToID("_FoVEnabledWeight");
        private static readonly int ShadowDarknessId = Shader.PropertyToID("_FoVShadowDarkness");
        private static readonly int DesaturationId = Shader.PropertyToID("_FoVDesaturation");
        private static readonly int ShadowTintId = Shader.PropertyToID("_FoVShadowTint");
        private static readonly int DepthBiasId = Shader.PropertyToID("_FoVDepthBias");
        private static readonly int SlopeBiasId = Shader.PropertyToID("_FoVSlopeBias");
        private static readonly int EdgeSoftnessId = Shader.PropertyToID("_FoVEdgeSoftness");
        private static readonly int PcfRadiusId = Shader.PropertyToID("_FoVPcfRadius");
        private static readonly int CubeSizeId = Shader.PropertyToID("_FoVCubeSize");
        private static readonly int PcssRadiusId = Shader.PropertyToID("_FoVPcssSourceRadius");
        private static readonly int QualityId = Shader.PropertyToID("_FoVQuality");

        private Material _material;
        private CommandBuffer _cmdBuffer;
        private Camera _attachedCamera;
        private bool _cmdAttached;
        private bool _lastCameraHdr;
        private bool _subscribedPreRender;
        private bool _pcssEnabled;
        private Vector2Int _maskSize;

        internal static bool SupportsHalfResolution { get; } = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf);

        public bool IsAttached => _cmdAttached && _attachedCamera != null;

        public bool Initialize(Shader fovShader)
        {
            Dispose();

            if (fovShader == null || !fovShader.isSupported)
                return false;

            _pcssEnabled = false;
            _material = new Material(fovShader)
            {
                hideFlags = HideFlags.HideAndDontSave
            };

            _cmdBuffer = new CommandBuffer
            {
                name = "TSDynamicFoV_ShadowPass"
            };

            Camera.onPreRender += OnCameraPreRender;
            _subscribedPreRender = true;
            return true;
        }

        public void UpdateFrame(
            Camera camera,
            bool shouldRender,
            float effectiveWeight,
            RenderTexture cubeArray,
            int sourceCount,
            Vector4[] posRange,
            Vector4[] sourceParams,
            FoVSettings settings)
        {
            if (!shouldRender ||
                camera == null ||
                _material == null ||
                _cmdBuffer == null ||
                cubeArray == null ||
                sourceCount <= 0 ||
                effectiveWeight <= 0.0001f ||
                settings == null)
            {
                DetachCommandBuffer();
                return;
            }

            var quality = settings.PcfQualityMode.Value;
            bool usePcss = quality == PcfQuality.Pcss;
            bool useHalfResolution = usePcss && settings.PcssResolution.Value == PcssRenderResolution.Half && SupportsHalfResolution;
            var maskSize = useHalfResolution
                ? new Vector2Int(Math.Max(1, (camera.scaledPixelWidth + 1) / 2), Math.Max(1, (camera.scaledPixelHeight + 1) / 2))
                : Vector2Int.zero;
            if (camera != _attachedCamera || camera.allowHDR != _lastCameraHdr || !_cmdAttached || maskSize != _maskSize)
                AttachToCamera(camera, maskSize);

            if ((camera.depthTextureMode & DepthTextureMode.Depth) == 0)
                camera.depthTextureMode |= DepthTextureMode.Depth;

            _material.SetTexture(CubeArrayId, cubeArray);
            _material.SetInt(SourceCountId, sourceCount);
            _material.SetVectorArray(SourcePosRangeId, posRange);
            _material.SetVectorArray(SourceParamsId, sourceParams);
            _material.SetFloat(EnabledWeightId, Mathf.Clamp01(effectiveWeight));
            _material.SetFloat(ShadowDarknessId, settings.ClampedDarkness);
            _material.SetFloat(DesaturationId, settings.ClampedDesaturation);
            _material.SetColor(ShadowTintId, settings.GetShadowTint());
            _material.SetFloat(DepthBiasId, settings.ClampedDepthBias);
            _material.SetFloat(SlopeBiasId, settings.ClampedSlopeBias);
            _material.SetFloat(EdgeSoftnessId, settings.ClampedEdgeSoftness);
            _material.SetFloat(PcfRadiusId, settings.ClampedPcfRadius);
            _material.SetFloat(CubeSizeId, cubeArray.width);
            if (_pcssEnabled != usePcss)
            {
                if (usePcss)
                    _material.EnableKeyword("FOV_PCSS");
                else
                    _material.DisableKeyword("FOV_PCSS");
                _pcssEnabled = usePcss;
            }
            if (usePcss)
                _material.SetFloat(PcssRadiusId, settings.PcssSourceRadius.Value);
            _material.SetInt(QualityId, (int)quality);
        }

        private void AttachToCamera(Camera camera, Vector2Int maskSize)
        {
            DetachCommandBuffer();
            if (camera == null || _cmdBuffer == null || _material == null)
                return;

            _cmdBuffer.Clear();
            RenderTextureFormat fmt = camera.allowHDR ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default;
            _cmdBuffer.GetTemporaryRT(TempColorId, -1, -1, 0, FilterMode.Bilinear, fmt);
            _cmdBuffer.Blit(BuiltinRenderTextureType.CameraTarget, TempColorId);
            _maskSize = maskSize;
            if (maskSize.x > 0)
            {
                _material.SetVector(MaskSizeId, new Vector4(maskSize.x, maskSize.y, 1f / maskSize.x, 1f / maskSize.y));
                _cmdBuffer.GetTemporaryRT(MaskId, maskSize.x, maskSize.y, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
                _cmdBuffer.Blit(TempColorId, MaskId, _material, 1);
                _cmdBuffer.Blit(TempColorId, BuiltinRenderTextureType.CameraTarget, _material, 2);
                _cmdBuffer.ReleaseTemporaryRT(MaskId);
            }
            else
            {
                _cmdBuffer.Blit(TempColorId, BuiltinRenderTextureType.CameraTarget, _material, 0);
            }
            _cmdBuffer.ReleaseTemporaryRT(TempColorId);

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
        }

        private void OnCameraPreRender(Camera cam)
        {
            if (_cmdAttached && cam == _attachedCamera && _material != null)
            {
                _material.SetMatrix(InvProjId, cam.projectionMatrix.inverse);
                _material.SetMatrix(CamToWorldId, cam.cameraToWorldMatrix);
            }
        }

        public void Dispose()
        {
            if (_subscribedPreRender)
            {
                Camera.onPreRender -= OnCameraPreRender;
                _subscribedPreRender = false;
            }

            DetachCommandBuffer();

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

using System;
using System.Collections.Generic;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;
using TSDynamicFoV.Presets;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    /// <summary>
    /// Native shadow-map backend for TSDynamicFoV (analogous to NativeLightRenderer in TSDynamicLights).
    /// Uses Unity's C++ view-frustum-culled Point Light shadow pipeline (SharedBatchRenderer + hardware
    /// comparison PCF) via LightEvent.AfterShadowMap, accumulating multi-source visibility without adding
    /// visible scene illumination or allocating custom cubemap caches.
    /// </summary>
    internal sealed class NativeFoVRenderer : IDisposable
    {
        private const int MaxSlots = FoVLogic.MaxSupportedSources;
        private const int NativeAccumulatePass = 6;
        private const int NativeCompositePass = 7;
        private const int NativeMultiplyPass = 10;

        private static readonly int TempColorId = Shader.PropertyToID("_TSDynamicFoVNativeTempColor");
        private static readonly int NativeMaskId = Shader.PropertyToID("_FoVNativeMask");
        private static readonly int NativeShadowCubeId = Shader.PropertyToID("_FoVNativeShadowCube");
        private static readonly int NativeSourcePosRangeId = Shader.PropertyToID("_FoVNativeSourcePosRange");
        private static readonly int NativeSourceParamsId = Shader.PropertyToID("_FoVNativeSourceParams");
        private static readonly int NativeSourceLivePosId = Shader.PropertyToID("_FoVNativeSourceLivePos");
        private static readonly int InvProjId = Shader.PropertyToID("_FoVInvProj");
        private static readonly int CamToWorldId = Shader.PropertyToID("_FoVCamToWorld");
        private static readonly int EnabledWeightId = Shader.PropertyToID("_FoVEnabledWeight");
        private static readonly int ShadowStyleId = Shader.PropertyToID("_FoVShadowStyle");

        private sealed class NativeSlot
        {
            public string CreatureId;
            public GameObject Host;
            public Light Light;
            public CommandBuffer Command;
            public RenderTexture BoundMask;
            public Vector4 LastPosRange;
            public Vector4 LastParams;
            public Vector4 LastLivePos;
        }

        private readonly NativeSlot[] _slots = new NativeSlot[MaxSlots];
        private readonly bool[] _slotUsed = new bool[MaxSlots];
        private readonly int[] _sourceToSlot = new int[MaxSlots];
        private readonly List<ResolvedVisionSource> _retainedSources = new List<ResolvedVisionSource>(MaxSlots);
        private Material _material;
        private CommandBuffer _beforeLightingCmd;
        private CommandBuffer _compositeCmd;
        private RenderTexture _maskTexture;
        private Vector2Int _maskSize;
        private Camera _attachedCamera;
        private bool _cameraAttached;
        private bool _lastCameraHdr;
        private bool _directMultiplyMode;
        private bool _subscribedPreRender;
        private Light _torchTemplate;
        private bool _templateLoaded;
        private RenderTexture _lastBoundMask;
        private float _lastEnabledWeight = -1f;
        private Vector4 _lastShadowStyle = new Vector4(-1f, -1f, -1f, -1f);

        public int ActiveCount { get; private set; }
        public int ShadowedCount { get; private set; }

        public bool Initialize(Shader fovShader)
        {
            Dispose();
            if (fovShader == null || !fovShader.isSupported)
                return false;

            _material = new Material(fovShader)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            _beforeLightingCmd = new CommandBuffer { name = "TSDynamicFoV_NativeClearMask" };
            _compositeCmd = new CommandBuffer { name = "TSDynamicFoV_NativeComposite" };

            Camera.onPreRender += OnCameraPreRender;
            _subscribedPreRender = true;
            return true;
        }

        private float _retryMaskAt;

        internal bool CanRender(Camera camera) =>
            Time.unscaledTime >= _retryMaskAt &&
            camera != null && camera.actualRenderingPath == RenderingPath.DeferredShading &&
            QualitySettings.shadows != ShadowQuality.Disable && QualitySettings.shadowDistance > 0.01f;

        public void Render(
            Camera camera,
            bool targetEnabled,
            float effectiveWeight,
            IReadOnlyList<ResolvedVisionSource> activeSources,
            FoVSettings settings,
            ShadowPreset preset)
        {
            if (targetEnabled && activeSources != null && activeSources.Count > 0)
            {
                _retainedSources.Clear();
                int copyCount = Math.Min(activeSources.Count, MaxSlots);
                for (int i = 0; i < copyCount; i++)
                    _retainedSources.Add(activeSources[i]);
            }

            IReadOnlyList<ResolvedVisionSource> sources = targetEnabled ? activeSources : _retainedSources;
            if (_material == null ||
                camera == null ||
                settings == null ||
                preset == null ||
                effectiveWeight <= 0.0001f ||
                sources == null ||
                sources.Count == 0 ||
                QualitySettings.shadows == ShadowQuality.Disable ||
                camera.actualRenderingPath != RenderingPath.DeferredShading)
            {
                DisableAllLights();
                DetachFromCamera();
                if (effectiveWeight <= 0.0001f)
                    _retainedSources.Clear();
                ActiveCount = ShadowedCount = 0;
                return;
            }

            var frameSize = new Vector2Int(Math.Max(1, camera.scaledPixelWidth), Math.Max(1, camera.scaledPixelHeight));
            bool maskRecreated = EnsureMaskTexture(frameSize);
            if (_maskTexture == null)
            {
                DisableAllLights();
                DetachFromCamera();
                ActiveCount = ShadowedCount = 0;
                return;
            }

            Vector3 camPos = camera.transform.position;
            float shadowDistance = QualitySettings.shadowDistance;
            float rangeFade = settings.ClampedRangeFade;
            float selfReveal = settings.ClampedSelfRevealRadius;
            bool softShadows = settings.NativeShadows.Value == NativeShadowQuality.Soft;
            int count = Math.Min(sources.Count, MaxSlots);

            ActiveCount = count;
            for (int s = 0; s < MaxSlots; s++)
                _slotUsed[s] = false;

            // Match existing slots by CreatureId first so sources crossing shadowDistance
            // do not shift slot indices and force LightEvent CommandBuffer rebuilds.
            int shadowed = 0;
            for (int i = 0; i < count; i++)
            {
                _sourceToSlot[i] = -1;
                ResolvedVisionSource src = sources[i];
                var eyePos = new Vector3(src.EyeX, src.EyeY, src.EyeZ);
                float effectiveRange = Mathf.Clamp(src.EffectiveRangeTiles, 1f, 60f);
                float farPlane = Mathf.Clamp(effectiveRange + 1f, 4f, 60f);

                // Skip lights completely beyond Unity's shadowDistance where Unity skips shadow map rendering.
                float distToSphere = Mathf.Max(0f, Vector3.Distance(camPos, eyePos) - farPlane);
                if (shadowDistance > 0.01f && distToSphere >= shadowDistance)
                    continue;

                int matched = -1;
                for (int s = 0; s < MaxSlots; s++)
                {
                    if (!_slotUsed[s] && _slots[s] != null &&
                        string.Equals(_slots[s].CreatureId, src.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = s;
                        break;
                    }
                }
                if (matched >= 0)
                {
                    _slotUsed[matched] = true;
                    _sourceToSlot[i] = matched;
                }
                else
                {
                    // Mark as needing a free slot in the second pass (-2).
                    _sourceToSlot[i] = -2;
                }
            }

            for (int i = 0; i < count; i++)
            {
                int slotIdx = _sourceToSlot[i];
                if (slotIdx == -1)
                    continue;

                if (slotIdx == -2)
                {
                    for (int s = 0; s < MaxSlots; s++)
                    {
                        if (!_slotUsed[s])
                        {
                            slotIdx = s;
                            _slotUsed[s] = true;
                            break;
                        }
                    }
                }
                if (slotIdx < 0)
                    continue;

                ResolvedVisionSource src = sources[i];
                var eyePos = new Vector3(src.EyeX, src.EyeY, src.EyeZ);
                float effectiveRange = Mathf.Clamp(src.EffectiveRangeTiles, 1f, 60f);
                float farPlane = Mathf.Clamp(effectiveRange + 1f, 4f, 60f);
                NativeSlot slot = EnsureSlot(slotIdx);
                slot.CreatureId = src.Id;
                ConfigureSlot(slot, eyePos, effectiveRange, farPlane, rangeFade, selfReveal, softShadows);
                shadowed++;
            }

            for (int s = 0; s < MaxSlots; s++)
            {
                if (!_slotUsed[s] && _slots[s]?.Light != null && _slots[s].Light.enabled)
                    _slots[s].Light.enabled = false;
            }

            ShadowedCount = shadowed;
            // Even when shadowed == 0 (all active sources are beyond shadowDistance), keep
            // _beforeLightingCmd (clears _maskTexture to black / vis=0) and _compositeCmd attached
            // so panning away from miniatures never exposes the board unshadowed.
            if ((camera.depthTextureMode & DepthTextureMode.Depth) == 0)
                camera.depthTextureMode |= DepthTextureMode.Depth;

            bool canDirectMultiply = preset.Desaturation == 0 || preset.Darkness >= 100;
            if (!_cameraAttached || _attachedCamera != camera || camera.allowHDR != _lastCameraHdr ||
                maskRecreated || _directMultiplyMode != canDirectMultiply)
            {
                AttachToCamera(camera, canDirectMultiply);
            }

            if (!ReferenceEquals(_lastBoundMask, _maskTexture))
            {
                _material.SetTexture(NativeMaskId, _maskTexture);
                _lastBoundMask = _maskTexture;
            }
            float clampedWeight = Mathf.Clamp01(effectiveWeight);
            if (_lastEnabledWeight != clampedWeight)
            {
                _material.SetFloat(EnabledWeightId, clampedWeight);
                _lastEnabledWeight = clampedWeight;
            }
            var style = new Vector4(
                preset.Darkness * 0.01f,
                preset.Desaturation * 0.01f,
                preset.CoolTint * 0.01f,
                0f);
            if (_lastShadowStyle != style)
            {
                _material.SetVector(ShadowStyleId, style);
                _lastShadowStyle = style;
            }
        }

        private NativeSlot EnsureSlot(int index)
        {
            NativeSlot slot = _slots[index];
            if (slot != null && slot.Light != null)
                return slot;

            if (!_templateLoaded)
            {
                var prefab = Resources.Load<GameObject>("CreatureTorch");
                if (prefab != null)
                    _torchTemplate = prefab.GetComponent<Light>();
                _templateLoaded = true;
            }

            var host = new GameObject($"TSDynamicFoV_NativeCaster_{index}")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            UnityEngine.Object.DontDestroyOnLoad(host);
            if (_torchTemplate != null)
                host.layer = _torchTemplate.gameObject.layer;

            var light = host.AddComponent<Light>();
            light.enabled = false;
            light.type = LightType.Point;
            // Exclude miniature, dice, selection, and floating UI layers so miniatures never cast
            // self-shadows onto the board in Native mode (matching Shadow Map / PCSS behavior).
            int excludedLayers = LayerMask.GetMask(
                "Character",
                "CreatureSelection",
                "Dice",
                "FloatingUI",
                "PlacementTools",
                "ToolSelection",
                "OffscreenUiCapture");
            int baseMask = _torchTemplate != null
                ? _torchTemplate.cullingMask
                : ~LayerMask.GetMask("OffscreenUiCapture", "GameMatNoCreatureLights", "TileAndPropsNoCreatureLights");
            light.cullingMask = baseMask & ~excludedLayers;
            light.shadowBias = _torchTemplate != null ? _torchTemplate.shadowBias : 0.04f;
            light.shadowNormalBias = _torchTemplate != null ? _torchTemplate.shadowNormalBias : 0.35f;
            light.useViewFrustumForShadowCasterCull = true;
            light.renderMode = LightRenderMode.ForcePixel;
            light.color = new Color(1f / 255f, 1f / 255f, 1f / 255f, 1f);
            light.intensity = 0.004f;

            var cmd = new CommandBuffer { name = $"TSDynamicFoV_NativeAccum_{index}" };
            light.AddCommandBuffer(LightEvent.AfterShadowMap, cmd);

            slot = new NativeSlot
            {
                Host = host,
                Light = light,
                Command = cmd
            };
            _slots[index] = slot;
            return slot;
        }

        private void ConfigureSlot(
            NativeSlot slot,
            Vector3 eyePos,
            float effectiveRange,
            float farPlane,
            float rangeFade,
            float selfReveal,
            bool softShadows)
        {
            Light light = slot.Light;
            // Clip the miniature's own head/helmet inside its 1x1 base while preserving adjacent walls (>= 0.45 tiles).
            float nearPlane = Mathf.Clamp(Mathf.Min(0.34f, selfReveal * 0.55f), 0.15f, 0.38f);

            Transform tr = light.transform;
            if (tr.position != eyePos)
                tr.position = eyePos;
            if (light.range != farPlane)
                light.range = farPlane;
            if (light.shadowNearPlane != nearPlane)
                light.shadowNearPlane = nearPlane;

            var desiredShadows = softShadows ? LightShadows.Soft : LightShadows.Hard;
            if (light.shadows != desiredShadows)
                light.shadows = desiredShadows;
            if (light.shadowStrength != 1f)
                light.shadowStrength = 1f;
            if (!light.enabled)
                light.enabled = true;

            var posRange = new Vector4(eyePos.x, eyePos.y, eyePos.z, effectiveRange);
            var prms = new Vector4(nearPlane, farPlane, rangeFade, selfReveal);
            var livePos = new Vector4(eyePos.x, eyePos.y, eyePos.z, softShadows ? 1f : 0f);
            if (ReferenceEquals(slot.BoundMask, _maskTexture) &&
                slot.LastPosRange == posRange &&
                slot.LastParams == prms &&
                slot.LastLivePos == livePos)
            {
                return;
            }

            slot.BoundMask = _maskTexture;
            slot.LastPosRange = posRange;
            slot.LastParams = prms;
            slot.LastLivePos = livePos;

            CommandBuffer cmd = slot.Command;
            cmd.Clear();
            cmd.SetShadowSamplingMode(BuiltinRenderTextureType.CurrentActive, ShadowSamplingMode.CompareDepths);
            cmd.SetGlobalTexture(NativeShadowCubeId, BuiltinRenderTextureType.CurrentActive);
            cmd.SetGlobalVector(NativeSourcePosRangeId, posRange);
            cmd.SetGlobalVector(NativeSourceParamsId, prms);
            cmd.SetGlobalVector(NativeSourceLivePosId, livePos);
            cmd.Blit(Texture2D.whiteTexture, _maskTexture, _material, NativeAccumulatePass);
        }

        private bool EnsureMaskTexture(Vector2Int size)
        {
            if (_maskTexture != null && _maskTexture.IsCreated() && _maskSize == size)
                return false;

            ReleaseMaskTexture();
            // Do not allocate the same failed mask every frame. The plugin uses
            // the custom backend while native lighting or its mask is unavailable.
            _maskTexture = TryCreateMask(size, RenderTextureFormat.R8) ?? TryCreateMask(size, RenderTextureFormat.RHalf);
            if (_maskTexture == null)
            {
                _retryMaskAt = Time.unscaledTime + 5f;
                return false;
            }
            _maskSize = size;
            return true;
        }

        private static RenderTexture TryCreateMask(Vector2Int size, RenderTextureFormat format)
        {
            if (!SystemInfo.SupportsRenderTextureFormat(format)) return null;
            RenderTexture tex = null;
            try
            {
                tex = new RenderTexture(size.x, size.y, 0, format, RenderTextureReadWrite.Linear)
                {
                    name = "TSDynamicFoV_NativeMask",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
                if (tex.Create()) return tex;
            }
            catch (UnityException) { /* Try the next format. */ }
            if (tex != null) UnityEngine.Object.Destroy(tex);
            return null;
        }

        private void AttachToCamera(Camera camera, bool directMultiply)
        {
            DetachFromCamera();
            if (camera == null || _beforeLightingCmd == null || _compositeCmd == null || _maskTexture == null)
                return;

            _beforeLightingCmd.Clear();
            _beforeLightingCmd.SetRenderTarget(_maskTexture);
            _beforeLightingCmd.ClearRenderTarget(false, true, Color.black);

            _compositeCmd.Clear();
            _directMultiplyMode = directMultiply;
            if (directMultiply)
            {
                _compositeCmd.Blit(Texture2D.whiteTexture, BuiltinRenderTextureType.CameraTarget, _material, NativeMultiplyPass);
            }
            else
            {
                RenderTextureFormat fmt = camera.allowHDR ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default;
                _compositeCmd.GetTemporaryRT(TempColorId, -1, -1, 0, FilterMode.Bilinear, fmt);
                _compositeCmd.Blit(BuiltinRenderTextureType.CameraTarget, TempColorId);
                _compositeCmd.Blit(TempColorId, BuiltinRenderTextureType.CameraTarget, _material, NativeCompositePass);
                _compositeCmd.ReleaseTemporaryRT(TempColorId);
            }

            camera.AddCommandBuffer(CameraEvent.BeforeLighting, _beforeLightingCmd);
            camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _compositeCmd);
            _attachedCamera = camera;
            _lastCameraHdr = camera.allowHDR;
            _cameraAttached = true;
        }

        private void DetachFromCamera()
        {
            if (_cameraAttached && _attachedCamera != null)
            {
                try
                {
                    if (_beforeLightingCmd != null)
                        _attachedCamera.RemoveCommandBuffer(CameraEvent.BeforeLighting, _beforeLightingCmd);
                    if (_compositeCmd != null)
                        _attachedCamera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _compositeCmd);
                }
                catch
                {
                    // Ignore if camera was destroyed during scene unload
                }
            }
            _attachedCamera = null;
            _cameraAttached = false;
        }

        private void DisableAllLights()
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                if (_slots[i]?.Light != null && _slots[i].Light.enabled)
                    _slots[i].Light.enabled = false;
            }
        }

        private void OnCameraPreRender(Camera cam)
        {
            if (_cameraAttached && cam == _attachedCamera && _material != null)
            {
                _material.SetMatrix(InvProjId, cam.projectionMatrix.inverse);
                _material.SetMatrix(CamToWorldId, cam.cameraToWorldMatrix);
            }
        }

        public void Clear()
        {
            DetachFromCamera();
            _beforeLightingCmd?.Clear();
            _compositeCmd?.Clear();
            if (_material != null && _lastBoundMask != null)
                _material.SetTexture(NativeMaskId, null);
            ReleaseMaskTexture();
            _retainedSources.Clear();
            _lastBoundMask = null;
            _lastEnabledWeight = -1f;
            _lastShadowStyle = new Vector4(-1f, -1f, -1f, -1f);
            ActiveCount = ShadowedCount = 0;

            for (int i = 0; i < MaxSlots; i++)
            {
                NativeSlot slot = _slots[i];
                if (slot == null)
                    continue;
                if (slot.Light != null && slot.Command != null)
                {
                    try { slot.Light.RemoveCommandBuffer(LightEvent.AfterShadowMap, slot.Command); } catch { }
                    slot.Light.enabled = false;
                }
                slot.Command?.Dispose();
                if (slot.Host != null)
                    UnityEngine.Object.Destroy(slot.Host);
                _slots[i] = null;
            }
        }

        private void ReleaseMaskTexture()
        {
            _maskSize = Vector2Int.zero;
            if (_maskTexture != null)
            {
                _maskTexture.Release();
                UnityEngine.Object.Destroy(_maskTexture);
                _maskTexture = null;
            }
        }

        public void Dispose()
        {
            if (_subscribedPreRender)
            {
                Camera.onPreRender -= OnCameraPreRender;
                _subscribedPreRender = false;
            }

            Clear();

            if (_beforeLightingCmd != null)
            {
                _beforeLightingCmd.Dispose();
                _beforeLightingCmd = null;
            }
            if (_compositeCmd != null)
            {
                _compositeCmd.Dispose();
                _compositeCmd = null;
            }
            if (_material != null)
            {
                UnityEngine.Object.Destroy(_material);
                _material = null;
            }
        }
    }
}

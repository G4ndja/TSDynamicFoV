using System;
using TSDynamicFoV.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    // Double-buffered persistent frames of visibility and eye depth. Each frame reads
    // the previous frame's buffer while writing directly into the alternate buffer,
    // eliminating per-frame temporary RenderTextures and CopyTexture overhead.
    internal sealed class FoVShadowHistory : IDisposable
    {
        private static readonly int HistoryId = Shader.PropertyToID("_FoVHistory");
        private static readonly int OutputId = Shader.PropertyToID("_FoVHistoryOutput");
        private static readonly int PreviousProjectionId = Shader.PropertyToID("_FoVPrevViewProjection");
        private static readonly int PreviousDepthId = Shader.PropertyToID("_FoVPrevViewDepth");
        private static readonly int BlendId = Shader.PropertyToID("_FoVHistoryBlend");
        private static readonly int MaskPhaseId = Shader.PropertyToID("_FoVMaskPhase");

        private readonly string[] _sourceIds = new string[FoVLogic.MaxSupportedSources];
        private readonly Vector4[] _sourcePositions = new Vector4[FoVLogic.MaxSupportedSources];
        private readonly Vector4[] _sourceLivePositions = new Vector4[FoVLogic.MaxSupportedSources];
        private readonly Vector4[] _sourceParams = new Vector4[FoVLogic.MaxSupportedSources];
        private readonly RenderTexture[] _textures = new RenderTexture[2];
        private int _readIndex;
        private float _retryAt;
        private RenderTexture _depthCube;
        private Vector2Int _size;
        private int _boardCounter;
        private int _sourceCount;
        private float _sourceMotion;

        private Matrix4x4 _previousViewProjection;
        private Vector4 _previousViewDepth;
        private Matrix4x4 _renderedViewProjection;
        private Vector4 _renderedViewDepth;
        private int _previousFrame = -1;
        private int _samplePhase;

        public bool Active => _textures[0] != null && _textures[1] != null;

        public bool Resize(Vector2Int size)
        {
            if (size.x > 0 && Time.unscaledTime < _retryAt) return false;
            if (size == _size && (size.x == 0 || (Active && _textures[0].IsCreated() && _textures[1].IsCreated())))
            {
                return false;
            }

            Dispose();
            _size = size;
            if (size.x == 0)
                return true;

            try
            {
                for (int i = 0; i < _textures.Length; i++)
                {
                    _textures[i] = new RenderTexture(size.x, size.y, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear)
                    {
                        name = i == 0 ? "TSDynamicFoV_ShadowHistoryA" : "TSDynamicFoV_ShadowHistoryB",
                        hideFlags = HideFlags.HideAndDontSave,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    if (!_textures[i].Create()) return RetryLater();
                }
            }
            catch (UnityException) { return RetryLater(); }
            _readIndex = 0;
            return true;
        }

        private bool RetryLater()
        {
            Dispose();
            _retryAt = Time.unscaledTime + 2f;
            return true;
        }

        public void ObserveSources(RenderTexture depthCube, int boardCounter, int count, string[] ids,
            Vector4[] positions, Vector4[] parameters, Vector4[] livePositions = null)
        {
            bool changed = _depthCube != depthCube || _boardCounter != boardCounter ||
                _sourceCount != count;
            float maxMotionSq = 0f;
            for (int idx = 0; idx < count; ++idx)
            {
                Vector4 previous = _sourcePositions[idx];
                Vector4 current = positions[idx];
                Vector4 currentLive = livePositions != null ? livePositions[idx] : current;
                Vector4 previousLive = _sourceIds[idx] == ids?[idx] ? _sourceLivePositions[idx] : currentLive;
                string id = ids?[idx];
                changed |= _sourceIds[idx] != id || previous.w != current.w || _sourceParams[idx] != parameters[idx];
                Vector3 capturedDelta = (Vector3)(current - previous);
                Vector3 liveDelta = (Vector3)(currentLive - previousLive);
                maxMotionSq = Mathf.Max(maxMotionSq, Mathf.Max(capturedDelta.sqrMagnitude, liveDelta.sqrMagnitude));
                _sourceIds[idx] = id;
                _sourcePositions[idx] = current;
                _sourceLivePositions[idx] = currentLive;
                _sourceParams[idx] = parameters[idx];
            }
            _sourceMotion = Mathf.Sqrt(maxMotionSq);
            _depthCube = depthCube;
            _boardCounter = boardCounter;
            _sourceCount = count;
            if (changed || _sourceMotion > 0.5f)
                Invalidate();
        }

        public void BeginFrame(Camera camera, Material material, bool halfResolution)
        {
            var view = camera.worldToCameraMatrix;
            _renderedViewProjection = camera.projectionMatrix * view;
            _renderedViewDepth = -view.GetRow(2);
            float weight = 0f;
            if (_previousFrame >= 0 && Time.frameCount - _previousFrame <= 1)
            {
                float seconds = Mathf.Max(0.001f, Time.unscaledDeltaTime);
                weight = Mathf.Min(0.88f, Mathf.Exp(-18f * seconds - 4f * _sourceMotion));
            }

            // A new visibility result always contributes, and large differences
            // are bounded more tightly while the source moves.
            float limit = Mathf.Lerp(0.65f, 0.26f, Mathf.Clamp01(_sourceMotion * 8f));
            material.SetVector(BlendId, new Vector4(weight, limit, 0f, 0f));
            material.SetMatrix(PreviousProjectionId, _previousViewProjection);
            material.SetVector(PreviousDepthId, _previousViewDepth);
            material.SetVector(MaskPhaseId, halfResolution
                ? new Vector4(_samplePhase & 1, (_samplePhase >> 1) & 1, 0f, 0f)
                : Vector4.zero);
        }

        public void EndFrame()
        {
            _previousViewProjection = _renderedViewProjection;
            _previousViewDepth = _renderedViewDepth;
            _previousFrame = Time.frameCount;
            _samplePhase = (_samplePhase + 1) & 3;
            _readIndex = 1 - _readIndex;
        }

        public void Record(CommandBuffer command, RenderTargetIdentifier source, Material material, bool directMultiply)
        {
            RenderTexture readTex = _textures[_readIndex];
            RenderTexture writeTex = _textures[1 - _readIndex];
            command.SetGlobalTexture(HistoryId, readTex);
            command.Blit(source, writeTex, material, 3);
            command.SetGlobalTexture(OutputId, writeTex);
            command.Blit(source, BuiltinRenderTextureType.CameraTarget, material, directMultiply ? 11 : 4);
        }

        public void Invalidate()
        {
            _previousFrame = -1;
            _samplePhase = 0;
        }

        public void Dispose()
        {
            Invalidate();
            _depthCube = null;
            _sourceCount = 0;
            _size = Vector2Int.zero;
            _readIndex = 0;
            if (ReferenceEquals(_textures[0], null) && ReferenceEquals(_textures[1], null)) return;
            Shader.SetGlobalTexture(HistoryId, null);
            Shader.SetGlobalTexture(OutputId, null);
            for (int i = 0; i < 2; i++)
            {
                if (_textures[i] != null)
                {
                    _textures[i].Release();
                    UnityEngine.Object.Destroy(_textures[i]);
                    _textures[i] = null;
                }
            }
        }
    }
}

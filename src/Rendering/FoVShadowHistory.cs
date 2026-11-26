using System;
using TSDynamicFoV.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    // One persistent frame of visibility and eye depth. The command buffer writes
    // to a temporary target first so it can safely read the previous frame.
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
        private RenderTexture _texture;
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

        public bool Active => _texture != null;

        public bool Resize(Vector2Int size)
        {
            if (size == _size && (_texture == null || _texture.IsCreated()))
                return false;

            Dispose();
            _size = size;
            if (size.x == 0)
                return true;

            var texture = new RenderTexture(size.x, size.y, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear)
            {
                name = "TSDynamicFoV_ShadowHistory",
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            if (texture.Create())
                _texture = texture;
            else
                UnityEngine.Object.Destroy(texture);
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
        }

        public void Record(CommandBuffer command, int color, Material material)
        {
            command.SetGlobalTexture(HistoryId, _texture);
            command.GetTemporaryRT(OutputId, _size.x, _size.y, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
            command.Blit(color, OutputId, material, 3);
            command.Blit(color, BuiltinRenderTextureType.CameraTarget, material, 4);
            if ((SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0)
                command.CopyTexture(new RenderTargetIdentifier(OutputId), new RenderTargetIdentifier(_texture));
            else
                command.Blit(OutputId, _texture);
            command.ReleaseTemporaryRT(OutputId);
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
            if (_texture != null)
            {
                _texture.Release();
                UnityEngine.Object.Destroy(_texture);
                _texture = null;
            }
        }
    }
}

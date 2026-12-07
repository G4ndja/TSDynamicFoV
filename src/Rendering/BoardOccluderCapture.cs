using System;
using System.Collections.Generic;
using System.Reflection;
using Bounce.ManagedCollections;
using Bouncyrock.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TSDynamicFoV.Rendering
{
    /// <summary>
    /// Transient scratch buffer for TS_Zone_MasterTransformBuffer shared across all capture slots.
    /// Because CaptureSlot runs zone.Cull and _draw.Render synchronously, one growing buffer serves
    /// all 12 slots instead of allocating up to 12 full-board structured buffers in VRAM.
    /// </summary>
    internal sealed class SharedTransformBuffer : IDisposable
    {
        public ComputeBuffer Buffer { get; private set; }
        public int Generation { get; private set; }

        public void EnsureCapacity(int required)
        {
            if (Buffer != null && required <= Buffer.count)
                return;

            Buffer?.Release();
            int count = checked((required + 1023) / 1024 * 1024);
            Buffer = new ComputeBuffer(count, 64, ComputeBufferType.Structured);
            Generation++;
        }

        public void Dispose()
        {
            if (Buffer != null)
            {
                Buffer.Release();
                Buffer = null;
                Generation++;
            }
        }
    }

    // Read live board geometry with the same culling kernel as native view maps, but keep
    // the capture's counters, offsets, and draw commands separate from board rendering while
    // sharing the transient master transform scratch buffer across slots.
    internal sealed class BoardOccluderCapture : IDisposable
    {
        private static readonly int MasterTransforms = Shader.PropertyToID("TS_Zone_MasterTransformBuffer");
        private static readonly int DrawArgs = Shader.PropertyToID("TS_Zone_Draw_IndirectArgsBuffer");
        private static readonly int Offsets = Shader.PropertyToID("TS_Zone_AssetMeshRendererOffsetBuffer");
        private static readonly int ShaderState = Shader.PropertyToID("TS_Zone_ShaderStateBuffer");
        private static readonly int FaceStride = Shader.PropertyToID("TS_Zone_CubeCullSectionSize");
        private static readonly int EyePosition = Shader.PropertyToID("TS_Zone_CameraPosition");
        private readonly List<ZoneGpuState> _visible = new List<ZoneGpuState>();
        private readonly BList<ZonePresentation> _zones;
        private readonly ComputeShader _cull;
        private readonly int _kernel;
        private readonly CubemapFaceCommands _draw;
        private readonly SharedTransformBuffer _sharedTransforms;
        private int[] _counts = Array.Empty<int>();
        private int[] _lastCounts = Array.Empty<int>();
        private int[] _offsets;
        private IndirectInstancingArgs[] _initialArgs;
        private ComputeBuffer _offsetBuffer;
        private GraphicsBuffer _template, _args;
        private int _transformsGeneration = -1;
        private bool _layoutDirty = true;
        private int _floorRevision;

        public BoardOccluderCapture(BoardPresentation board, ComputeShader prototype, SharedTransformBuffer sharedTransforms)
        {
            // TaleSpire exposes lookup by zone coordinate, but large placeables can extend outside
            // their owning zone. Read the live list once and use the native overlap bounds every capture.
            var field = typeof(BoardPresentation).GetField("_zonePresentations", BindingFlags.Instance | BindingFlags.NonPublic);
            var zones = field?.GetValue(board);
            _zones = zones?.GetType().GetField("List")?.GetValue(zones) as BList<ZonePresentation>
                ?? throw new NotSupportedException("Board zone list unavailable.");
            _sharedTransforms = sharedTransforms ?? throw new ArgumentNullException(nameof(sharedTransforms));
            _kernel = prototype.FindKernel("TS_Zone_CullToFace");
            _cull = Object.Instantiate(prototype);
            _draw = new CubemapFaceCommands();
        }

        public bool UsesCamera => _draw.UsesCamera;

        public void Capture(BoardPresentation board, Camera camera, Vector3 eye, float range,
            RenderTexture target, Material occluder, Mesh floor, Material floorMaterial)
        {
            int meshCount = PlaceableManager.AssetMeshRendererCount;
            if (meshCount > _counts.Length) ResizeCatalog(meshCount);
            Array.Clear(_counts, 0, meshCount);
            _visible.Clear();
            var bounds = new Bounds(eye, Vector3.one * (2f * range));
            var zones = _zones.GetBufferUnsafe(out int length);
            int total = 0;
            for (int z = 0; z < length; ++z)
            {
                var zone = zones[z];
                if (!bounds.Intersects(zone.ZoneBoundsWithOverlap)) continue;
                var batches = zone.TsBatches;
                for (int b = 0; b < batches.Length; ++b)
                {
                    var batch = batches[b];
                    _counts[batch.MeshRendererIndex.AsInt] += batch.InstanceCount;
                    total += batch.InstanceCount;
                }
                if (zone.ZoneGpuState.MostRecentTotalInstanceCount > 0)
                    _visible.Add(zone.ZoneGpuState);
            }
            if (total == 0)
            {
                _draw.Render(camera, eye, range, target, null, floorMaterial);
                return;
            }

            // Match the native kernel's capacity for two matrices per face instance.
            int required = checked(2 * 6 * total);
            _sharedTransforms.EnsureCapacity(required);
            if (_transformsGeneration != _sharedTransforms.Generation)
            {
                _draw.Clear();
                _cull.SetBuffer(_kernel, MasterTransforms, _sharedTransforms.Buffer);
                _transformsGeneration = _sharedTransforms.Generation;
                _layoutDirty = true;
            }
            if (_layoutDirty || _floorRevision != FloorCaptureMeshes.Revision || CountsChanged(meshCount))
                RecordLayout(meshCount, total, occluder);

            // Reset only our arguments. Layout changes upload the immutable template once;
            // moving the eye then requires a GPU copy and fresh visibility, with no GPU readback.
            Graphics.CopyBuffer(_template, _args);
            board.ShaderStateManager.GetGpuStateInternals(out var state);
            _cull.SetBuffer(_kernel, ShaderState, state);
            _cull.SetVector(EyePosition, new Vector4(eye.x, eye.y, eye.z, 1f));
            _cull.SetInt(FaceStride, total);
            foreach (var zone in _visible) zone.Cull(_kernel, _cull, null);
            _draw.Render(camera, eye, range, target, floor, floorMaterial);
        }

        private bool CountsChanged(int meshCount)
        {
            for (int i = 0; i < meshCount; ++i)
                if (_counts[i] != _lastCounts[i]) return true;
            return false;
        }

        private void ResizeCatalog(int count)
        {
            _draw.Clear();
            _offsetBuffer?.Release();
            _template?.Dispose();
            _args?.Dispose();
            int capacity = (count + 63) / 64 * 64;
            _counts = new int[capacity];
            _lastCounts = new int[capacity];
            _offsets = new int[capacity];
            _initialArgs = new IndirectInstancingArgs[capacity * 6];
            int stride = GraphicsBuffer.IndirectDrawIndexedArgs.size;
            _template = new GraphicsBuffer(GraphicsBuffer.Target.CopySource, capacity * 6, stride);
            _args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.CopyDestination, capacity * 6, stride);
            _offsetBuffer = new ComputeBuffer(capacity, sizeof(int), ComputeBufferType.Structured);
            _cull.SetBuffer(_kernel, DrawArgs, _args);
            _cull.SetBuffer(_kernel, Offsets, _offsetBuffer);
            _layoutDirty = true;
        }

        private void RecordLayout(int meshCount, int faceStride, Material material)
        {
            _draw.Clear();
            int offset = 0;
            for (int i = 0; i < meshCount; ++i)
            {
                _offsets[i] = offset;
                if (_counts[i] == 0) continue;
                var renderer = PlaceableManager.GetAssetMeshRendererByGlobalIndex(i);
                var mesh = OccluderCaptureMeshes.CaptureMesh(renderer, out uint proxyIndexCount);
                if (mesh != null)
                {
                    // TaleSpire uses the visual submesh layout even for authored alternate occluders.
                    var args = new IndirectInstancingArgs(renderer.Mesh, renderer.SubMeshIndex);
                    if (proxyIndexCount != 0)
                        args.IndexCountPerInstance = proxyIndexCount;
                    for (int face = 0; face < 6; ++face)
                        _initialArgs[6 * i + face] = args;
                    _draw.AddMesh(mesh, renderer.SubMeshIndex, material, i, offset, faceStride, _sharedTransforms.Buffer, _args);
                }
                else
                {
                    for (int face = 0; face < 6; ++face)
                        _initialArgs[6 * i + face] = default;
                }
                offset += _counts[i];
            }
            _template.SetData(_initialArgs);
            _offsetBuffer.SetData(_offsets);
            Array.Copy(_counts, _lastCounts, meshCount);
            _floorRevision = FloorCaptureMeshes.Revision;
            _layoutDirty = false;
        }

        public void Dispose()
        {
            _draw.Dispose();
            _offsetBuffer?.Release();
            _template?.Dispose();
            _args?.Dispose();
            Object.Destroy(_cull);
        }
    }
}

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
    /// Transient scratch resources shared across all up-to-12 capture slots:
    /// TS_Zone_MasterTransformBuffer, TS_Zone_Draw_IndirectArgsBuffer, and one ComputeShader instance.
    /// Because CaptureSlot runs CopyBuffer -> zone.Cull -> _draw.Render synchronously per slot,
    /// sharing these transient buffers saves ~100-250 MB of structured/indirect VRAM on large boards.
    /// </summary>
    internal sealed class SharedTransformBuffer : IDisposable
    {
        public ComputeBuffer Buffer { get; private set; }
        public int Generation { get; private set; }
        public GraphicsBuffer Args { get; private set; }
        public int ArgsCapacity { get; private set; }
        public int ArgsGeneration { get; private set; }
        public ComputeShader Cull { get; private set; }
        public int Kernel { get; private set; }

        public void EnsureCull(ComputeShader prototype)
        {
            if (Cull != null)
                return;

            Kernel = prototype.FindKernel("TS_Zone_CullToFace");
            Cull = Object.Instantiate(prototype);
        }

        public void EnsureCapacity(int required)
        {
            if (Buffer != null && required <= Buffer.count)
                return;

            Buffer?.Release();
            int count = checked((required + 1023) / 1024 * 1024);
            Buffer = new ComputeBuffer(count, 64, ComputeBufferType.Structured);
            Generation++;
        }

        public void EnsureArgsCapacity(int catalogCapacity)
        {
            if (Args != null && catalogCapacity <= ArgsCapacity)
                return;

            Args?.Dispose();
            int stride = GraphicsBuffer.IndirectDrawIndexedArgs.size;
            Args = new GraphicsBuffer(
                GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.CopyDestination,
                catalogCapacity * 6,
                stride);
            ArgsCapacity = catalogCapacity;
            ArgsGeneration++;
        }

        public void Dispose()
        {
            if (Buffer != null)
            {
                Buffer.Release();
                Buffer = null;
                Generation++;
            }
            if (Args != null)
            {
                Args.Dispose();
                Args = null;
                ArgsCapacity = 0;
                ArgsGeneration++;
            }
            if (Cull != null)
            {
                Object.Destroy(Cull);
                Cull = null;
                Kernel = 0;
            }
        }
    }

    // Read live board geometry with the same culling kernel as native view maps, keeping per-slot
    // immutable _template / _draw CommandBuffers while sharing transient transform/args/cull resources.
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
        private readonly CubemapFaceCommands _draw;
        private readonly SharedTransformBuffer _sharedTransforms;
        private int[] _counts = Array.Empty<int>();
        private int[] _lastCounts = Array.Empty<int>();
        private int[] _offsets;
        private IndirectInstancingArgs[] _initialArgs;
        private ComputeBuffer _offsetBuffer;
        private GraphicsBuffer _template;
        private int _transformsGeneration = -1;
        private int _argsGeneration = -1;
        private bool _layoutDirty = true;
        private int _floorRevision;
        private int _recordedMeshCount = -1;

        public BoardOccluderCapture(BoardPresentation board, ComputeShader prototype, SharedTransformBuffer sharedTransforms)
        {
            // TaleSpire exposes lookup by zone coordinate, but large placeables can extend outside
            // their owning zone. Read the live list once and use the native overlap bounds every capture.
            var field = typeof(BoardPresentation).GetField("_zonePresentations", BindingFlags.Instance | BindingFlags.NonPublic);
            var zones = field?.GetValue(board);
            _zones = zones?.GetType().GetField("List")?.GetValue(zones) as BList<ZonePresentation>
                ?? throw new NotSupportedException("Board zone list unavailable.");
            _sharedTransforms = sharedTransforms ?? throw new ArgumentNullException(nameof(sharedTransforms));
            _sharedTransforms.EnsureCull(prototype);
            _draw = new CubemapFaceCommands();
        }

        public bool UsesCamera => _draw.UsesCamera;

        public void Capture(BoardPresentation board, Camera camera, Vector3 eye, float range,
            RenderTexture target, Material occluder, Mesh floor, Material floorMaterial)
        {
            int meshCount = PlaceableManager.AssetMeshRendererCount;
            int requiredCatalog = Math.Max(meshCount, _sharedTransforms.ArgsCapacity);
            if (requiredCatalog > _counts.Length || _sharedTransforms.Args == null)
                ResizeCatalog(requiredCatalog);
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
            if (_transformsGeneration != _sharedTransforms.Generation || _argsGeneration != _sharedTransforms.ArgsGeneration)
            {
                _draw.Clear();
                _transformsGeneration = _sharedTransforms.Generation;
                _argsGeneration = _sharedTransforms.ArgsGeneration;
                _layoutDirty = true;
            }
            if (_layoutDirty || _recordedMeshCount != meshCount ||
                _floorRevision != FloorCaptureMeshes.Revision || CountsChanged(meshCount))
                RecordLayout(meshCount, total, occluder);

            // Reset shared indirect args from this slot's immutable template, bind this slot's offsets,
            // run visibility culling, and submit cached face command buffers synchronously.
            ComputeShader cull = _sharedTransforms.Cull;
            int kernel = _sharedTransforms.Kernel;
            Graphics.CopyBuffer(_template, _sharedTransforms.Args);
            board.ShaderStateManager.GetGpuStateInternals(out var state);
            cull.SetBuffer(kernel, MasterTransforms, _sharedTransforms.Buffer);
            cull.SetBuffer(kernel, DrawArgs, _sharedTransforms.Args);
            cull.SetBuffer(kernel, Offsets, _offsetBuffer);
            cull.SetBuffer(kernel, ShaderState, state);
            cull.SetVector(EyePosition, new Vector4(eye.x, eye.y, eye.z, 1f));
            cull.SetInt(FaceStride, total);
            foreach (var zone in _visible) zone.Cull(kernel, cull, null);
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
            int capacity = Math.Max(64, (count + 63) / 64 * 64);
            _sharedTransforms.EnsureArgsCapacity(capacity);
            // Match shared ArgsCapacity exactly so Graphics.CopyBuffer(_template, _sharedTransforms.Args)
            // always sees identical buffer byte sizes across all slots.
            capacity = _sharedTransforms.ArgsCapacity;
            _counts = new int[capacity];
            _lastCounts = new int[capacity];
            _offsets = new int[capacity];
            _initialArgs = new IndirectInstancingArgs[capacity * 6];
            int stride = GraphicsBuffer.IndirectDrawIndexedArgs.size;
            _template = new GraphicsBuffer(GraphicsBuffer.Target.CopySource, capacity * 6, stride);
            _offsetBuffer = new ComputeBuffer(capacity, sizeof(int), ComputeBufferType.Structured);
            _argsGeneration = _sharedTransforms.ArgsGeneration;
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
                var entry = OccluderCaptureMeshes.GetCaptureArgs(renderer);
                if (entry.Mesh != null)
                {
                    for (int face = 0; face < 6; ++face)
                        _initialArgs[6 * i + face] = entry.Args;
                    _draw.AddMesh(entry.Mesh, entry.SubMeshIndex, material, i, offset, faceStride,
                        _sharedTransforms.Buffer, _sharedTransforms.Args);
                }
                else
                {
                    for (int face = 0; face < 6; ++face)
                        _initialArgs[6 * i + face] = default;
                }
                offset += _counts[i];
            }
            if (meshCount > 0)
            {
                _template.SetData(_initialArgs, 0, 0, meshCount * 6);
                _offsetBuffer.SetData(_offsets, 0, 0, meshCount);
                Array.Copy(_counts, _lastCounts, meshCount);
            }
            _floorRevision = FloorCaptureMeshes.Revision;
            _recordedMeshCount = meshCount;
            _layoutDirty = false;
        }

        public void Dispose()
        {
            _draw.Dispose();
            _offsetBuffer?.Release();
            _template?.Dispose();
        }
    }
}

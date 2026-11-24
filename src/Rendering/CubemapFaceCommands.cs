using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicFoV.Rendering
{
    // The instance offsets and mesh list usually stay the same while the eye moves inside a zone.
    // The commands keep references to the buffers. Their counts and transforms are filled anew on GPU.
    internal sealed class CubemapFaceCommands : IDisposable
    {
        private static readonly int MasterTransforms = Shader.PropertyToID("TS_Zone_MasterTransformBuffer");
        private static readonly int MeshOffset = Shader.PropertyToID("TS_Zone_AssetMeshRendererOffset");
        private static readonly Quaternion[] Rotations = {
            Quaternion.Euler(0, 90, 0), Quaternion.Euler(0, -90, 0),
            Quaternion.Euler(-90, 0, 0), Quaternion.Euler(90, 0, 0),
            Quaternion.identity, Quaternion.Euler(0, -180, 0)
        };
        private readonly CommandBuffer[] _faces = new CommandBuffer[6];
        private readonly CommandBuffer _floor = new CommandBuffer { name = "FoV capture floor" };
        private readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();

        public CubemapFaceCommands()
        {
            for (int i = 0; i < _faces.Length; ++i)
                _faces[i] = new CommandBuffer { name = "FoV capture face " + i };
        }

        public void Clear()
        {
            foreach (var face in _faces) face.Clear();
        }

        public void AddMesh(Mesh mesh, int submesh, Material material, int rendererIndex, int offset,
            int faceStride, ComputeBuffer transforms, GraphicsBuffer args)
        {
            _properties.SetBuffer(MasterTransforms, transforms);
            for (int face = 0; face < 6; ++face)
            {
                _properties.SetInt(MeshOffset, offset + face * faceStride);
                _faces[face].DrawMeshInstancedIndirect(mesh, submesh, material, 0, args,
                    (rendererIndex * 6 + face) * GraphicsBuffer.IndirectDrawIndexedArgs.size, _properties);
            }
        }

        public void Render(Camera camera, Vector3 eye, float range, RenderTexture target, Mesh floor, Material floorMaterial)
        {
            _floor.Clear();
            _floor.DrawMesh(floor, Matrix4x4.TRS(new Vector3(eye.x, -0.5f, eye.z), Quaternion.identity,
                new Vector3(range * 4f, 1f, range * 4f)), floorMaterial, 0, 0);
            for (int face = 0; face < 6; ++face)
            {
                camera.transform.SetPositionAndRotation(eye, Rotations[face]);
                var pass = _faces[face];
                camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, pass);
                try
                {
                    camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor);
                    try
                    {
                        if (!camera.RenderToCubemap(target, 1 << face))
                            throw new InvalidOperationException("Rendering the FoV cubemap face failed.");
                    }
                    finally { camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor); }
                }
                finally { camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, pass); }
            }
        }

        public void Dispose()
        {
            foreach (var face in _faces) face.Release();
            _floor.Release();
        }
    }
}

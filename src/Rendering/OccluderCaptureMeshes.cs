using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using BepInEx.Logging;
using Bouncyrock.Rendering;
using HarmonyLib;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    internal static class OccluderCaptureMeshes
    {
        internal readonly struct CachedCaptureArgs
        {
            public readonly Mesh Mesh;
            public readonly int SubMeshIndex;
            public readonly IndirectInstancingArgs Args;

            public CachedCaptureArgs(Mesh mesh, int subMeshIndex, IndirectInstancingArgs args)
            {
                Mesh = mesh;
                SubMeshIndex = subMeshIndex;
                Args = args;
            }
        }

        private static readonly Dictionary<Mesh, Mesh> Cache = new Dictionary<Mesh, Mesh>();
        private static readonly Dictionary<AssetMeshRenderer, CachedCaptureArgs> ArgsCache =
            new Dictionary<AssetMeshRenderer, CachedCaptureArgs>();
        private static int _argsCacheFloorRevision = -1;
        private static Harmony _patch;
        public static Camera CaptureCamera;

        public static void Initialize(ManualLogSource log)
        {
            try
            {
                _patch = new Harmony(Plugin.PluginGuid + ".occluders");
                _patch.Patch(AccessTools.Method(typeof(BoardPresentation), nameof(BoardPresentation.CullAndRenderOccludersToCubemap)),
                    transpiler: new HarmonyMethod(typeof(OccluderCaptureMeshes), nameof(UseCaptureMesh)));
            }
            catch (Exception ex) { log.LogWarning("FoV native capture mesh patch unavailable: " + ex.Message); }

            if (_patch != null)
                FloorCaptureMeshes.Initialize(_patch, log);
        }

        private static IEnumerable<CodeInstruction> UseCaptureMesh(IEnumerable<CodeInstruction> original)
        {
            var field = AccessTools.Field(typeof(AssetMeshRenderer), nameof(AssetMeshRenderer.OccluderMesh));
            bool found = false;
            foreach (var op in original)
            {
                if (op.opcode == OpCodes.Ldfld && Equals(op.operand, field))
                {
                    op.opcode = OpCodes.Ldarg_1; // Capture camera, after the renderer on the stack.
                    op.operand = null;
                    yield return op;
                    yield return CodeInstruction.Call(typeof(OccluderCaptureMeshes), nameof(Resolve));
                    found = true;
                }
                else yield return op;
            }
            if (!found) throw new InvalidOperationException("Native cubemap mesh access changed.");
        }

        private static Mesh Resolve(AssetMeshRenderer renderer, Camera camera)
        {
            return ReferenceEquals(camera, CaptureCamera) ? CaptureMesh(renderer, out _) : renderer.OccluderMesh;
        }

        internal static Mesh CaptureMesh(AssetMeshRenderer renderer, out uint proxyIndexCount)
        {
            proxyIndexCount = 0;
            Mesh source = renderer.Mesh;
            if (source == null) return renderer.OccluderMesh;
            if (!Cache.TryGetValue(source, out Mesh proxy))
            {
                proxy = RoofProxyMesh.IsCandidate(source.name) ? RoofProxyMesh.Build(source) : null;
                Cache.Add(source, proxy);
            }
            if (proxy != null)
            {
                proxyIndexCount = RoofProxyMesh.ProxyIndexCount;
                return proxy;
            }
            return FloorCaptureMeshes.Get(renderer) ?? renderer.OccluderMesh;
        }

        internal static CachedCaptureArgs GetCaptureArgs(AssetMeshRenderer renderer)
        {
            int floorRev = FloorCaptureMeshes.Revision;
            if (_argsCacheFloorRevision != floorRev)
            {
                ArgsCache.Clear();
                _argsCacheFloorRevision = floorRev;
            }

            if (ArgsCache.TryGetValue(renderer, out CachedCaptureArgs cached))
                return cached;

            Mesh mesh = CaptureMesh(renderer, out uint proxyIndexCount);
            if (mesh == null)
            {
                cached = default;
            }
            else
            {
                Mesh argsMesh = renderer.Mesh != null ? renderer.Mesh : mesh;
                int subMesh = Mathf.Clamp(renderer.SubMeshIndex, 0, Math.Max(0, argsMesh.subMeshCount - 1));
                var args = new IndirectInstancingArgs(argsMesh, subMesh);
                if (proxyIndexCount != 0)
                    args.IndexCountPerInstance = proxyIndexCount;
                cached = new CachedCaptureArgs(mesh, subMesh, args);
            }

            ArgsCache[renderer] = cached;
            return cached;
        }

        public static void Clear()
        {
            CaptureCamera = null;
            foreach (var mesh in Cache.Values)
                if (mesh != null) UnityEngine.Object.Destroy(mesh);
            Cache.Clear();
            ArgsCache.Clear();
            _argsCacheFloorRevision = -1;
            FloorCaptureMeshes.ClearProxies();
        }

        public static void Shutdown()
        {
            Clear();
            _patch?.UnpatchSelf();
            _patch = null;
            FloorCaptureMeshes.Shutdown();
        }
    }
}

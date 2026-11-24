using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    internal static class OccluderCaptureMeshes
    {
        private static readonly Dictionary<Mesh, Mesh> Cache = new Dictionary<Mesh, Mesh>();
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

        public static void Clear()
        {
            CaptureCamera = null;
            foreach (var mesh in Cache.Values)
                if (mesh != null) UnityEngine.Object.Destroy(mesh);
            Cache.Clear();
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

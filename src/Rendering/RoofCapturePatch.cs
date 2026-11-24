using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    internal static class RoofCapturePatch
    {
        private static readonly Dictionary<Mesh, Mesh> Cache = new Dictionary<Mesh, Mesh>();
        private static Harmony _patch;
        public static Camera CaptureCamera;

        public static void Initialize(ManualLogSource log)
        {
            try
            {
                _patch = new Harmony(Plugin.PluginGuid + ".roof");
                _patch.Patch(AccessTools.Method(typeof(BoardPresentation), nameof(BoardPresentation.CullAndRenderOccludersToCubemap)),
                    transpiler: new HarmonyMethod(typeof(RoofCapturePatch), nameof(UseCaptureMesh)));
            }
            catch (Exception ex) { log.LogWarning("FoV roof proxy unavailable: " + ex.Message); }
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
                    yield return CodeInstruction.Call(typeof(RoofCapturePatch), nameof(Resolve));
                    found = true;
                }
                else yield return op;
            }
            if (!found) throw new InvalidOperationException("Native cubemap mesh access changed.");
        }

        private static Mesh Resolve(AssetMeshRenderer renderer, Camera camera)
        {
            return ReferenceEquals(camera, CaptureCamera) ? CaptureMesh(renderer) : renderer.OccluderMesh;
        }

        internal static Mesh CaptureMesh(AssetMeshRenderer renderer)
        {
            Mesh source = renderer.Mesh;
            if (source == null) return renderer.OccluderMesh;
            if (!Cache.TryGetValue(source, out Mesh proxy))
            {
                proxy = RoofProxyMesh.IsCandidate(source.name) ? RoofProxyMesh.Build(source) : null;
                Cache.Add(source, proxy);
            }
            return proxy != null ? proxy : renderer.OccluderMesh;
        }

        public static void Clear()
        {
            CaptureCamera = null;
            foreach (var mesh in Cache.Values)
                if (mesh != null) UnityEngine.Object.Destroy(mesh);
            Cache.Clear();
        }

        public static void Shutdown()
        {
            Clear();
            _patch?.UnpatchSelf();
            _patch = null;
        }
    }
}

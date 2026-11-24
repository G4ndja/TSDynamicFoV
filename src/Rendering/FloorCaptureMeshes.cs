using System;
using System.Collections.Generic;
using Bounce.TaleSpire.AssetManagement;
using BepInEx.Logging;
using HarmonyLib;
using TaleSpire.ContentManagement;
using Unity.Mathematics;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    internal static class FloorCaptureMeshes
    {
        private static readonly Dictionary<AssetMeshRenderer, (int Up, float Scale)> TileAxes =
            new Dictionary<AssetMeshRenderer, (int, float)>();
        private static readonly Dictionary<AssetMeshRenderer, Mesh> Cache = new Dictionary<AssetMeshRenderer, Mesh>();
        private static readonly List<Mesh> Retired = new List<Mesh>();
        private static ManualLogSource _log;
        private static bool _loggedFailure;

        public static int Revision { get; private set; }

        public static void Initialize(Harmony patch, ManualLogSource log)
        {
            _log = log;
            try
            {
                patch.Patch(AccessTools.Method(typeof(PlaceableManager), "CompletePlaceableRegistration"),
                    postfix: new HarmonyMethod(typeof(FloorCaptureMeshes), nameof(RegisterTileGeometry)));
            }
            catch (Exception ex)
            {
                log.LogWarning($"FoV floor proxy registration unavailable: {ex.Message}");
            }
        }

        // The catalogue is append-only. Inspect the tile transforms once, when a placeable
        // resolves its assets. Some Taleweaver meshes use local Y up and others local Â±Z.
        private static void RegisterTileGeometry(ContentGuid placeableId)
        {
            try
            {
                if (!InternalPackManager.TryGetPlaceableData(in placeableId, out var content) ||
                    !PlaceableManager.TryGetAssetDataIndexForPlaceable(placeableId, out var handle))
                    return;

                bool tile = content.Value.Kind == PlaceableKind.Tile;
                PlaceableManager.GetInternalPlaceableData(out var assets, out _, out _);
                var view = handle.GetView(assets.AsArray());
                for (int a = 0; a < view.Length; ++a)
                {
                    var asset = view[a];
                    if (!asset.IsCreated)
                        continue;

                    float4x4 root = asset.CalcPlaceableLocalTransform();
                    ref var packed = ref asset.Resources;
                    ref var statics = ref packed.StaticSubAssets;
                    for (int i = 0; i < statics.Length; ++i)
                    {
                        ref var part = ref statics[i];
                        if (!part.RendererIndex.Equals(MeshRendererIndex.NONE))
                            Observe(part.RendererIndex, tile, math.mul(root, part.TransformFromRoot));
                    }
                    ref var dynamics = ref packed.DynamicSubAssets;
                    for (int i = 0; i < dynamics.Length; ++i)
                    {
                        var index = dynamics[i].RendererIndex;
                        if (!index.Equals(MeshRendererIndex.NONE))
                            Observe(index, false, default);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_loggedFailure)
                    return;
                _loggedFailure = true;
                _log?.LogWarning($"Could not classify a tile for FoV capture: {ex.Message}");
            }
        }

        private static void Observe(MeshRendererIndex index, bool tile, float4x4 localToPlaceable)
        {
            int up = 0;
            float scale = 0f;
            if (tile)
            {
                for (int axis = 0; axis < 3; ++axis)
                {
                    float3 direction = localToPlaceable[axis].xyz;
                    float length = math.length(direction);
                    if (length > 0.0001f && math.abs(direction.y) >= 0.999f * length)
                    {
                        up = (axis + 1) * (direction.y > 0f ? 1 : -1);
                        scale = length;
                        break;
                    }
                }
            }

            var renderer = PlaceableManager.GetAssetMeshRendererByIndex(index);
            if (TileAxes.TryGetValue(renderer, out var existing))
            {
                if (existing.Up == 0 || existing.Up == up)
                    return;
                // If a prototype is also used upright or as a prop, keep its authored caster.
                up = 0;
            }
            TileAxes[renderer] = (up, scale);
            if (Cache.Remove(renderer, out var oldProxy))
            {
                if (oldProxy != null)
                    Retired.Add(oldProxy); // A cached command buffer can still reference it.
                ++Revision;
            }
        }

        public static Mesh Get(AssetMeshRenderer renderer)
        {
            if (!TileAxes.TryGetValue(renderer, out var orientation) || orientation.Up == 0)
                return null;

            if (!Cache.TryGetValue(renderer, out var proxy))
            {
                proxy = FloorProxyMesh.Build(renderer.Mesh, renderer.SubMeshIndex, orientation.Up, orientation.Scale);
                Cache.Add(renderer, proxy);
            }
            return proxy;
        }

        public static void ClearProxies()
        {
            foreach (var proxy in Cache.Values)
                if (proxy != null) UnityEngine.Object.Destroy(proxy);
            foreach (var proxy in Retired)
                UnityEngine.Object.Destroy(proxy);
            Cache.Clear();
            Retired.Clear();
        }

        public static void Shutdown()
        {
            ClearProxies();
            TileAxes.Clear();
            _log = null;
            _loggedFailure = false;
        }
    }
}

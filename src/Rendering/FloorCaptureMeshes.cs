using System;
using System.Collections.Generic;
using Bounce.TaleSpire.AssetManagement;
using BepInEx.Logging;
using HarmonyLib;
using TaleSpire.ContentManagement;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    internal static class FloorCaptureMeshes
    {
        private const byte MaxResolveRetries = 30;

        private static readonly Dictionary<AssetMeshRenderer, (int Up, float Scale)> TileAxes =
            new Dictionary<AssetMeshRenderer, (int, float)>();
        private static readonly Dictionary<AssetMeshRenderer, Mesh> Cache = new Dictionary<AssetMeshRenderer, Mesh>();
        private static readonly List<Mesh> Retired = new List<Mesh>();
        private static readonly HashSet<ContentGuid> ClassifiedPlaceables = new HashSet<ContentGuid>();
        private static readonly Dictionary<ContentGuid, byte> PendingPlaceables = new Dictionary<ContentGuid, byte>();
        private static readonly List<ContentGuid> PendingSnapshot = new List<ContentGuid>();
        private static ManualLogSource _log;
        private static bool _loggedFailure;
        private static bool _seededExisting;

        public static int Revision { get; private set; }

        public static void Initialize(Harmony patch, ManualLogSource log)
        {
            _log = log;
            _seededExisting = false;
            try
            {
                patch.Patch(AccessTools.Method(typeof(PlaceableManager), "CompletePlaceableRegistration"),
                    postfix: new HarmonyMethod(typeof(FloorCaptureMeshes), nameof(QueuePlaceable)));
            }
            catch (Exception ex)
            {
                log.LogWarning($"FoV floor proxy registration unavailable: {ex.Message}");
            }
        }

        private static void QueuePlaceable(ContentGuid placeableId)
        {
            if (!ClassifiedPlaceables.Contains(placeableId) && !PendingPlaceables.ContainsKey(placeableId))
                PendingPlaceables[placeableId] = 0;
        }

        public static bool ResolvePending()
        {
            if (_seededExisting && PendingPlaceables.Count == 0)
                return false;

            int previousRevision = Revision;
            try
            {
                // This game API can finish other placeables and invoke our postfix.
                // Call it from the capture update, after the loader has left the callback.
                PlaceableManager.GetInternalPlaceableData(out var assets, out var placeables, out _);
                var assetsArray = assets.AsArray();

                if (!_seededExisting && placeables.IsCreated)
                {
                    using (NativeArray<ContentGuid> existingIds = placeables.GetKeyArray(Allocator.Temp))
                    {
                        for (int i = 0; i < existingIds.Length; i++)
                        {
                            ContentGuid id = existingIds[i];
                            if (!ClassifiedPlaceables.Contains(id) && TryClassifyPlaceable(id, placeables, assetsArray))
                            {
                                ClassifiedPlaceables.Add(id);
                                PendingPlaceables.Remove(id);
                            }
                            else if (!ClassifiedPlaceables.Contains(id) && !PendingPlaceables.ContainsKey(id))
                            {
                                PendingPlaceables[id] = 0;
                            }
                        }
                    }
                    _seededExisting = true;
                }

                if (PendingPlaceables.Count > 0)
                {
                    PendingSnapshot.Clear();
                    foreach (var kv in PendingPlaceables)
                        PendingSnapshot.Add(kv.Key);

                    for (int i = 0; i < PendingSnapshot.Count; i++)
                    {
                        ContentGuid id = PendingSnapshot[i];
                        if (TryClassifyPlaceable(id, placeables, assetsArray))
                        {
                            ClassifiedPlaceables.Add(id);
                            PendingPlaceables.Remove(id);
                        }
                        else if (PendingPlaceables.TryGetValue(id, out byte attempts))
                        {
                            attempts++;
                            if (attempts >= MaxResolveRetries)
                                PendingPlaceables.Remove(id);
                            else
                                PendingPlaceables[id] = attempts;
                        }
                    }
                    PendingSnapshot.Clear();
                }
            }
            catch (Exception ex)
            {
                if (!_loggedFailure)
                {
                    _loggedFailure = true;
                    _log?.LogWarning($"Could not classify tiles for FoV capture: {ex.Message}");
                }
            }

            return Revision != previousRevision;
        }

        private static bool TryClassifyPlaceable(
            ContentGuid id,
            NativeParallelHashMap<ContentGuid, PlaceableLoadState> placeables,
            NativeArray<PlaceableLocalAssetData> assets)
        {
            if (!placeables.TryGetValue(id, out var state) || !state.IsRegistered ||
                !InternalPackManager.TryGetPlaceableData(in id, out var content))
                return false;

            var view = state.AssetDataHandle.GetView(assets);
            ObserveAssets(view, content.Value.Kind == PlaceableKind.Tile);
            return true;
        }

        private static void ObserveAssets(AssetsDataView view, bool tile)
        {
            // Taleweaver meshes can use different local axes for world up.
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
                if (existing.Up == 0 || (existing.Up == up && math.abs(existing.Scale - scale) < 0.0001f))
                    return;
                // A proxy is cached by renderer. Its inset depends on scale as well as
                // orientation, so mixed uses must keep the authored caster.
                TileAxes[renderer] = default;
            }
            else
            {
                TileAxes.Add(renderer, (up, scale));
                if (up == 0)
                    return;
            }

            if (Cache.Remove(renderer, out var oldProxy) && oldProxy != null)
                Retired.Add(oldProxy); // A cached command buffer can still reference it.
            ++Revision;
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
                if (proxy != null) UnityEngine.Object.Destroy(proxy);
            Cache.Clear();
            Retired.Clear();
            // Drop references to unloaded board/pack AssetMeshRenderer objects and re-seed on the next board.
            TileAxes.Clear();
            ClassifiedPlaceables.Clear();
            PendingPlaceables.Clear();
            PendingSnapshot.Clear();
            _seededExisting = false;
            ++Revision;
        }

        public static void Shutdown()
        {
            ClearProxies();
            TileAxes.Clear();
            ClassifiedPlaceables.Clear();
            PendingPlaceables.Clear();
            PendingSnapshot.Clear();
            _seededExisting = false;
            _log = null;
            _loggedFailure = false;
        }
    }
}

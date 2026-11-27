using Bounce.Unmanaged;
using System.Collections.Generic;
using TSDynamicFoV.Config;
using TMPro;
using TSDynamicFoV.Core;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace TSDynamicFoV.TaleSpire
{
    /// <summary>
    /// Isolates runtime calls to TaleSpire singletons, creature state, and input-focus detection.
    /// </summary>
    public static class TaleSpireVisionBridge
    {
        public static bool IsBoardReady()
        {
            try
            {
                return BoardSessionManager.HasBoardAndIsInNominalState
                    && BoardSessionManager.Board != null
                    && BoardSessionManager.BoardPresentation != null
                    && ViewPointManager.HasInstance
                    && CameraController.HasInstance
                    && CameraController.GetCamera() != null
                    && CreaturePresenter.HasInstance;
            }
            catch
            {
                return false;
            }
        }

        public static BoardPresentation GetBoardPresentation()
        {
            try
            {
                return BoardSessionManager.BoardPresentation;
            }
            catch
            {
                return null;
            }
        }

        public static int GetBoardSyncCounter()
        {
            try
            {
                var board = BoardSessionManager.Board;
                return board != null ? board.SyncworthyGameEventsCounter : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static bool IsLocalUserGm()
        {
            try
            {
                return LocalClient.HasInstance && LocalClient.IsInGmMode;
            }
            catch
            {
                return false;
            }
        }

        public static Camera GetMainCamera()
        {
            try
            {
                return CameraController.HasInstance ? CameraController.GetCamera() : null;
            }
            catch
            {
                return null;
            }
        }

        private struct EyeHeightCacheEntry
        {
            public Vector3 BasePos;
            public float Scale;
            public CreatureMorph Morph;
            public float HeightAboveBase;
        }

        private static readonly Dictionary<NGuid, string> CreatureIds = new Dictionary<NGuid, string>();
        private static readonly Dictionary<NGuid, EyeHeightCacheEntry> EyeHeightCache = new Dictionary<NGuid, EyeHeightCacheEntry>();
        private static readonly System.Reflection.FieldInfo CreatureOwnersField =
            typeof(CreatureManager).GetField("_creatureToOwnersMap",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        public static void ClearCaches()
        {
            CreatureIds.Clear();
            EyeHeightCache.Clear();
        }

        public static void CollectVisionCandidates(
            VisionSourceMode mode, bool isGmMode, float eyeHeightOffset, bool includeNames, List<VisionCandidate> buffer)
        {
            buffer.Clear();
            if (!CreaturePresenter.HasInstance || !LocalClient.HasInstance)
                return;

            try
            {
                CreatureGuid selected = LocalClient.SelectedCreatureId;
                PlayerGuid player = LocalPlayer.Id;
                VisionLimitManager.TryGetInstance(out var visionLimit);
                bool localLimited = visionLimit != null && visionLimit.GetPlayerVisionLimitState(player);
                var owners = isGmMode && visionLimit != null && !localLimited
                    ? CreatureOwnersField?.GetValue(null) as Dictionary<CreatureGuid, HashSet<PlayerGuid>>
                    : null;

                if (mode == VisionSourceMode.SelectedOnly || (mode == VisionSourceMode.Auto && isGmMode))
                {
                    if (selected.Value != NGuid.Empty && CreaturePresenter.TryGetAsset(selected, out var asset))
                        AddCandidate(asset, selected, player, mode, isGmMode, visionLimit, localLimited,
                            owners, eyeHeightOffset, includeNames, buffer);
                    return;
                }

                foreach (var asset in CreaturePresenter.GetTempReadOnlyViewOfAllCreatureAssets())
                {
                    AddCandidate(asset, selected, player, mode, isGmMode, visionLimit, localLimited,
                        owners, eyeHeightOffset, includeNames, buffer);
                }
            }
            catch
            {
                // Board data may be unavailable while a board is loading or unloading.
            }
        }

        private static void AddCandidate(
            CreatureBoardAsset asset, CreatureGuid selected, PlayerGuid player, VisionSourceMode mode,
            bool isGmMode, VisionLimitManager visionLimit, bool localLimited,
            Dictionary<CreatureGuid, HashSet<PlayerGuid>> owners, float eyeHeightOffset, bool includeNames,
            List<VisionCandidate> buffer)
        {
            if (asset == null || asset.CreatureId.Value == NGuid.Empty)
                return;

            CreatureGuid id = asset.CreatureId;
            bool isSelected = id == selected;
            bool isOwned = (mode == VisionSourceMode.OwnedCreatures || (mode == VisionSourceMode.Auto && !isGmMode)) &&
                (LocalClient.HasControlOfCreature(id) || (player.Value != NGuid.Empty &&
                    (CreatureManager.PlayerCanControlCreature(player, id) || CreatureManager.DoesPlayerOwnCreature(player, id))));
            bool isParty = mode == VisionSourceMode.ActiveParty && CreatureManager.CreatureIsInActiveParty(id);
            if (!isSelected && !isOwned && !isParty)
                return;

            bool limited = localLimited || (isGmMode && visionLimit != null && AnyOwnerLimited(id, owners, visionLimit));
            bool isHidden = false;
            bool hasNativeRange = false;
            float nativeRange = 0f;
            if (CreatureManager.HasInstance && CreatureManager.TryGetCreatureData(id, out CreatureDataV4 data))
            {
                isHidden = data.StateFlags.ExplicitlyHidden;
                if (limited)
                {
                    nativeRange = data.GetRangeForActiveMorph().ToFloat();
                    hasNativeRange = nativeRange >= 0f && !float.IsInfinity(nativeRange);
                }
            }

            Vector3 eye = ComputeEyeWorldPosition(asset, eyeHeightOffset);
            if (!CreatureIds.TryGetValue(id.Value, out string textId))
            {
                if (CreatureIds.Count >= 1024)
                    CreatureIds.Clear();
                textId = id.Value.ToString();
                CreatureIds.Add(id.Value, textId);
            }

            string displayName = includeNames ? asset.Name : null;
            if (includeNames)
                displayName = string.IsNullOrWhiteSpace(displayName) ? "Существо" : displayName.Trim();

            buffer.Add(new VisionCandidate(textId, displayName, eye.x, eye.y, eye.z, isSelected, isOwned,
                isParty, isHidden, nativeRange, hasNativeRange, limited));
        }

        private static bool AnyOwnerLimited(
            CreatureGuid id, Dictionary<CreatureGuid, HashSet<PlayerGuid>> owners, VisionLimitManager visionLimit)
        {
            if (owners != null)
            {
                if (!owners.TryGetValue(id, out var keys))
                    return false;

                foreach (PlayerGuid key in keys)
                {
                    if (visionLimit.GetPlayerVisionLimitState(key))
                        return true;
                }
            }
            else if (CreatureManager.TryGetCreaturesKeysIds(id, out PlayerGuid[] fallbackKeys))
            {
                foreach (PlayerGuid key in fallbackKeys)
                {
                    if (visionLimit.GetPlayerVisionLimitState(key))
                        return true;
                }
            }

            return false;
        }

        private static Vector3 ComputeEyeWorldPosition(CreatureBoardAsset asset, float eyeHeightOffset)
        {
            Vector3 basePos = asset.transform.position;
            float scale = 1f;
            try
            {
                scale = Mathf.Max(0.25f, asset.Scale);
            }
            catch
            {
                scale = 1f;
            }

            CreatureMorph activeMorph = null;
            try
            {
                asset.TryGetActiveMorph(out activeMorph);
            }
            catch
            {
                activeMorph = null;
            }

            Transform hookHead = null;
            try
            {
                hookHead = asset.HookHead;
            }
            catch
            {
                hookHead = null;
            }

            if (hookHead != null)
            {
                NGuid guid = asset.CreatureId.Value;
                float heightAboveBase;
                // Freeze head-bone height while the miniature's base, scale, and morph are stationary so
                // idle breathing/bobbing animations never trigger 60 Hz full-board cubemap re-captures.
                if (EyeHeightCache.TryGetValue(guid, out EyeHeightCacheEntry cached) &&
                    ReferenceEquals(cached.Morph, activeMorph) &&
                    Mathf.Abs(cached.Scale - scale) <= 0.001f &&
                    (cached.BasePos - basePos).sqrMagnitude <= 0.0004f)
                {
                    heightAboveBase = cached.HeightAboveBase;
                }
                else
                {
                    if (EyeHeightCache.Count >= 1024)
                        EyeHeightCache.Clear();
                    heightAboveBase = Mathf.Max(0.2f, hookHead.position.y - basePos.y);
                    EyeHeightCache[guid] = new EyeHeightCacheEntry
                    {
                        BasePos = basePos,
                        Scale = scale,
                        Morph = activeMorph,
                        HeightAboveBase = heightAboveBase
                    };
                }

                float y = basePos.y + heightAboveBase + eyeHeightOffset;
                // Keep 1x1 minis centered on their base so idle animations cannot poke the eye
                // inside an adjacent wall, while letting 2x2+ creatures follow their head offset
                // within their safe base footprint (only updated when actually moving).
                float maxHorizontalOffset = Mathf.Max(0f, (scale - 1f) * 0.35f);
                if (maxHorizontalOffset > 0f && (cached.BasePos - basePos).sqrMagnitude > 0.0004f)
                {
                    Vector3 headPos = hookHead.position;
                    Vector2 horizontal = new Vector2(headPos.x - basePos.x, headPos.z - basePos.z);
                    horizontal = Vector2.ClampMagnitude(horizontal, maxHorizontalOffset);
                    return new Vector3(basePos.x + horizontal.x, y, basePos.z + horizontal.y);
                }

                return new Vector3(basePos.x, y, basePos.z);
            }

            return basePos + Vector3.up * (1.25f * scale + eyeHeightOffset);
        }

        public static bool IsTextInputFocused()
        {
            try
            {
                EventSystem current = EventSystem.current;
                if (current == null)
                    return false;

                GameObject selected = current.currentSelectedGameObject;
                if (selected == null)
                    return false;

                var tmpInput = selected.GetComponent<TMP_InputField>();
                if (tmpInput != null && tmpInput.isFocused)
                    return true;

                var uiInput = selected.GetComponent<InputField>();
                if (uiInput != null && uiInput.isFocused)
                    return true;
            }
            catch
            {
                // Ignore input inspection failures
            }

            return false;
        }
    }
}

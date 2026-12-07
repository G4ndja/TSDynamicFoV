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
            public Quaternion Rotation;
            public float Scale;
            public CreatureMorph Morph;
            public float HeightAboveBase;
            public Vector2 HorizontalOffset;
            public float SettleAt;
            public bool Settled;
            public float NextProneCheckAt;
        }

        private struct CachedCandidateEntry
        {
            public CreatureBoardAsset Asset;
            public string TextId;
            public bool IsSelected;
            public bool IsOwned;
            public bool IsParty;
            public bool IsHidden;
            public float NativeRange;
            public bool HasNativeRange;
            public bool Limited;
        }

        private const float CandidateRosterTtlSeconds = 0.15f;

        private static readonly Dictionary<NGuid, string> CreatureIds = new Dictionary<NGuid, string>();
        private static readonly Dictionary<NGuid, EyeHeightCacheEntry> EyeHeightCache = new Dictionary<NGuid, EyeHeightCacheEntry>();
        private static readonly List<CachedCandidateEntry> CachedRoster = new List<CachedCandidateEntry>(32);
        private static readonly System.Reflection.FieldInfo CreatureOwnersField =
            typeof(CreatureManager).GetField("_creatureToOwnersMap",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        private static float _rosterValidUntil = -1f;
        private static int _rosterBoardCounter = int.MinValue;
        private static CreatureGuid _rosterSelected;
        private static VisionSourceMode _rosterMode;
        private static bool _rosterGmMode;
        private static bool _rosterLocalLimited;

        public static void ClearCaches()
        {
            CreatureIds.Clear();
            EyeHeightCache.Clear();
            CachedRoster.Clear();
            _rosterValidUntil = -1f;
            _rosterBoardCounter = int.MinValue;
        }

        public static void CollectVisionCandidates(
            VisionSourceMode mode, bool isGmMode, float eyeHeightOffset, bool includeNames, List<VisionCandidate> buffer,
            int boardSyncCounter = 0)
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

                if (mode == VisionSourceMode.SelectedOnly || (mode == VisionSourceMode.Auto && isGmMode))
                {
                    var owners = isGmMode && visionLimit != null && !localLimited
                        ? CreatureOwnersField?.GetValue(null) as Dictionary<CreatureGuid, HashSet<PlayerGuid>>
                        : null;
                    if (selected.Value != NGuid.Empty && CreaturePresenter.TryGetAsset(selected, out var asset))
                        AddCandidate(asset, selected, player, mode, isGmMode, visionLimit, localLimited,
                            owners, eyeHeightOffset, includeNames, buffer);
                    return;
                }

                float now = Time.unscaledTime;
                bool cacheValid = !includeNames &&
                    now < _rosterValidUntil &&
                    _rosterBoardCounter == boardSyncCounter &&
                    _rosterSelected == selected &&
                    _rosterMode == mode &&
                    _rosterGmMode == isGmMode &&
                    _rosterLocalLimited == localLimited;

                if (cacheValid)
                {
                    for (int i = 0; i < CachedRoster.Count; i++)
                    {
                        if (CachedRoster[i].Asset == null)
                        {
                            cacheValid = false;
                            break;
                        }
                    }
                }

                if (!cacheValid)
                {
                    CachedRoster.Clear();
                    var owners = isGmMode && visionLimit != null && !localLimited
                        ? CreatureOwnersField?.GetValue(null) as Dictionary<CreatureGuid, HashSet<PlayerGuid>>
                        : null;
                    foreach (var asset in CreaturePresenter.GetTempReadOnlyViewOfAllCreatureAssets())
                    {
                        TryCacheCandidate(asset, selected, player, mode, isGmMode, visionLimit, localLimited, owners);
                    }
                    _rosterValidUntil = now + CandidateRosterTtlSeconds;
                    _rosterBoardCounter = boardSyncCounter;
                    _rosterSelected = selected;
                    _rosterMode = mode;
                    _rosterGmMode = isGmMode;
                    _rosterLocalLimited = localLimited;
                }

                for (int i = 0; i < CachedRoster.Count; i++)
                {
                    CachedCandidateEntry entry = CachedRoster[i];
                    if (entry.Asset == null)
                        continue;

                    Vector3 eye = ComputeEyeWorldPosition(entry.Asset, eyeHeightOffset);
                    string displayName = null;
                    if (includeNames)
                    {
                        displayName = entry.Asset.Name;
                        displayName = string.IsNullOrWhiteSpace(displayName) ? "Creature" : displayName.Trim();
                    }

                    buffer.Add(new VisionCandidate(entry.TextId, displayName, eye.x, eye.y, eye.z,
                        entry.IsSelected, entry.IsOwned, entry.IsParty, entry.IsHidden,
                        entry.NativeRange, entry.HasNativeRange, entry.Limited));
                }
            }
            catch
            {
                // Board data may be unavailable while a board is loading or unloading.
            }
        }

        private static void TryCacheCandidate(
            CreatureBoardAsset asset, CreatureGuid selected, PlayerGuid player, VisionSourceMode mode,
            bool isGmMode, VisionLimitManager visionLimit, bool localLimited,
            Dictionary<CreatureGuid, HashSet<PlayerGuid>> owners)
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

            if (!CreatureIds.TryGetValue(id.Value, out string textId))
            {
                if (CreatureIds.Count >= 1024)
                    CreatureIds.Clear();
                textId = id.Value.ToString();
                CreatureIds.Add(id.Value, textId);
            }

            CachedRoster.Add(new CachedCandidateEntry
            {
                Asset = asset,
                TextId = textId,
                IsSelected = isSelected,
                IsOwned = isOwned,
                IsParty = isParty,
                IsHidden = isHidden,
                NativeRange = nativeRange,
                HasNativeRange = hasNativeRange,
                Limited = limited
            });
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
                displayName = string.IsNullOrWhiteSpace(displayName) ? "Creature" : displayName.Trim();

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
                Quaternion rotation = asset.transform.rotation;
                float maxHorizontalOffset = Mathf.Max(0f, (scale - 1f) * 0.35f);
                float now = Time.unscaledTime;
                float heightAboveBase;
                Vector2 horizontalOffset;

                // Freeze head-bone height & horizontal offset while the miniature is stationary so
                // idle breathing never triggers cubemap recaptures, re-sample once after landing
                // settles (~0.35s post-drop), and detect large in-place height jumps (Knockdown/Prone) at 2 Hz.
                bool hasCached = EyeHeightCache.TryGetValue(guid, out EyeHeightCacheEntry cached);
                bool transformStationary = hasCached &&
                    ReferenceEquals(cached.Morph, activeMorph) &&
                    Mathf.Abs(cached.Scale - scale) <= 0.001f &&
                    (cached.BasePos - basePos).sqrMagnitude <= 0.0004f &&
                    (maxHorizontalOffset <= 0f || Quaternion.Angle(cached.Rotation, rotation) <= 1f);

                if (transformStationary)
                {
                    if (!cached.Settled && now >= cached.SettleAt)
                    {
                        Vector3 headPos = hookHead.position;
                        cached.HeightAboveBase = Mathf.Max(0.2f, headPos.y - basePos.y);
                        cached.HorizontalOffset = maxHorizontalOffset > 0f
                            ? Vector2.ClampMagnitude(new Vector2(headPos.x - basePos.x, headPos.z - basePos.z), maxHorizontalOffset)
                            : Vector2.zero;
                        cached.Settled = true;
                        cached.NextProneCheckAt = now + 0.5f;
                        EyeHeightCache[guid] = cached;
                    }
                    else if (cached.Settled && now >= cached.NextProneCheckAt)
                    {
                        cached.NextProneCheckAt = now + 0.5f;
                        Vector3 headPos = hookHead.position;
                        float liveHeight = Mathf.Max(0.2f, headPos.y - basePos.y);
                        if (Mathf.Abs(liveHeight - cached.HeightAboveBase) > 0.22f)
                        {
                            cached.HeightAboveBase = liveHeight;
                            cached.HorizontalOffset = maxHorizontalOffset > 0f
                                ? Vector2.ClampMagnitude(new Vector2(headPos.x - basePos.x, headPos.z - basePos.z), maxHorizontalOffset)
                                : Vector2.zero;
                        }
                        EyeHeightCache[guid] = cached;
                    }

                    heightAboveBase = cached.HeightAboveBase;
                    horizontalOffset = cached.HorizontalOffset;
                }
                else
                {
                    if (EyeHeightCache.Count >= 1024)
                        EyeHeightCache.Clear();
                    Vector3 headPos = hookHead.position;
                    heightAboveBase = Mathf.Max(0.2f, headPos.y - basePos.y);
                    horizontalOffset = maxHorizontalOffset > 0f
                        ? Vector2.ClampMagnitude(new Vector2(headPos.x - basePos.x, headPos.z - basePos.z), maxHorizontalOffset)
                        : Vector2.zero;

                    EyeHeightCache[guid] = new EyeHeightCacheEntry
                    {
                        BasePos = basePos,
                        Rotation = rotation,
                        Scale = scale,
                        Morph = activeMorph,
                        HeightAboveBase = heightAboveBase,
                        HorizontalOffset = horizontalOffset,
                        SettleAt = now + 0.35f,
                        Settled = false,
                        NextProneCheckAt = now + 0.5f
                    };
                }

                float y = basePos.y + heightAboveBase + eyeHeightOffset;
                return new Vector3(basePos.x + horizontalOffset.x, y, basePos.z + horizontalOffset.y);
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

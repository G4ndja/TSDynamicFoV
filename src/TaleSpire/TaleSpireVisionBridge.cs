using System;
using System.Collections.Generic;
using Bounce.Unmanaged;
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

        public static void CollectVisionCandidates(float eyeHeightOffset, List<VisionCandidate> buffer)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));

            buffer.Clear();

            try
            {
                if (!CreaturePresenter.HasInstance)
                    return;

                bool hasLocalClient = LocalClient.HasInstance;
                CreatureGuid selectedId = hasLocalClient ? LocalClient.SelectedCreatureId : default;
                PlayerGuid localPlayerId = default;
                try
                {
                    localPlayerId = LocalPlayer.Id;
                }
                catch
                {
                    localPlayerId = default;
                }

                bool hasCreatureManager = CreatureManager.HasInstance;
                var assets = CreaturePresenter.GetTempReadOnlyViewOfAllCreatureAssets();

                foreach (var asset in assets)
                {
                    if (asset == null || asset.CreatureId.Value == NGuid.Empty)
                        continue;

                    CreatureGuid cid = asset.CreatureId;
                    bool isSelected = selectedId.Value != NGuid.Empty && cid == selectedId;

                    bool isOwned = false;
                    try
                    {
                        if (hasLocalClient && LocalClient.HasControlOfCreature(cid))
                            isOwned = true;
                        else if (localPlayerId.Value != NGuid.Empty &&
                                 (CreatureManager.PlayerCanControlCreature(localPlayerId, cid) ||
                                  CreatureManager.DoesPlayerOwnCreature(localPlayerId, cid)))
                            isOwned = true;
                    }
                    catch
                    {
                        isOwned = false;
                    }

                    bool isParty = false;
                    try
                    {
                        isParty = CreatureManager.CreatureIsInActiveParty(cid);
                    }
                    catch
                    {
                        isParty = false;
                    }

                    bool isHidden = false;
                    float nativeRange = 0f;
                    bool hasNativeRange = false;

                    if (hasCreatureManager)
                    {
                        try
                        {
                            if (CreatureManager.TryGetCreatureData(cid, out CreatureDataV4 data))
                            {
                                isHidden = data.StateFlags.ExplicitlyHidden;
                                nativeRange = data.GetRangeForActiveMorph().ToFloat();
                                hasNativeRange = nativeRange > 0.1f;
                            }
                        }
                        catch
                        {
                            // Ignore transient board-sync lookup errors
                        }
                    }

                    Vector3 eyePos = ComputeEyeWorldPosition(asset, eyeHeightOffset);
                    string idStr = cid.Value.ToString();
                    string name = string.IsNullOrWhiteSpace(asset.Name) ? "Существо" : asset.Name.Trim();

                    buffer.Add(new VisionCandidate(
                        idStr,
                        name,
                        eyePos.x,
                        eyePos.y,
                        eyePos.z,
                        isSelected,
                        isOwned,
                        isParty,
                        isHidden,
                        nativeRange,
                        hasNativeRange));
                }
            }
            catch
            {
                // Ignore transient state during board load/unload
            }
        }

        private static Vector3 ComputeEyeWorldPosition(CreatureBoardAsset asset, float eyeHeightOffset)
        {
            Vector3 basePos = asset.transform.position;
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
                float y = hookHead.position.y + eyeHeightOffset;
                return new Vector3(basePos.x, y, basePos.z);
            }

            float scale = 1f;
            try
            {
                scale = Mathf.Max(0.25f, asset.Scale);
            }
            catch
            {
                scale = 1f;
            }

            return basePos + Vector3.up * (1.25f * scale + eyeHeightOffset);
        }

        public static bool IsTextInputFocused()
        {
            try
            {
                if (GUIUtility.keyboardControl != 0)
                    return true;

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

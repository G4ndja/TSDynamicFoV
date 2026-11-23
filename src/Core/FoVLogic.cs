using System;
using System.Collections.Generic;
using TSDynamicFoV.Config;

namespace TSDynamicFoV.Core
{
    public readonly struct VisionCandidate
    {
        public readonly string Id;
        public readonly string Name;
        public readonly float EyeX;
        public readonly float EyeY;
        public readonly float EyeZ;
        public readonly bool IsSelected;
        public readonly bool IsOwnedOrControlled;
        public readonly bool IsInActiveParty;
        public readonly bool IsHidden;
        public readonly float NativeRangeTiles;
        public readonly bool HasNativeRange;

        public VisionCandidate(
            string id,
            string name,
            float eyeX,
            float eyeY,
            float eyeZ,
            bool isSelected,
            bool isOwnedOrControlled,
            bool isInActiveParty,
            bool isHidden,
            float nativeRangeTiles,
            bool hasNativeRange)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            EyeX = eyeX;
            EyeY = eyeY;
            EyeZ = eyeZ;
            IsSelected = isSelected;
            IsOwnedOrControlled = isOwnedOrControlled;
            IsInActiveParty = isInActiveParty;
            IsHidden = isHidden;
            NativeRangeTiles = nativeRangeTiles;
            HasNativeRange = hasNativeRange;
        }
    }

    public readonly struct ResolvedVisionSource
    {
        public readonly string Id;
        public readonly string Name;
        public readonly float EyeX;
        public readonly float EyeY;
        public readonly float EyeZ;
        public readonly float EffectiveRangeTiles;

        public ResolvedVisionSource(
            string id,
            string name,
            float eyeX,
            float eyeY,
            float eyeZ,
            float effectiveRangeTiles)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            EyeX = eyeX;
            EyeY = eyeY;
            EyeZ = eyeZ;
            EffectiveRangeTiles = effectiveRangeTiles;
        }
    }

    /// <summary>
    /// Pure C# vision-source resolution, recapture dirty detection, and login mod-list formatting.
    /// Kept free of UnityEngine/TaleSpire dependencies so unit tests can exercise it directly.
    /// </summary>
    public static class FoVLogic
    {
        public const int MaxSupportedSources = 12;

        public static void SelectActiveSources(
            IReadOnlyList<VisionCandidate> candidates,
            VisionSourceMode mode,
            bool isGmMode,
            bool gmPreviewSelected,
            bool useCreatureVisionRange,
            float defaultRangeTiles,
            float captureRangeTiles,
            int maxSources,
            List<ResolvedVisionSource> output)
        {
            if (output == null)
                throw new ArgumentNullException(nameof(output));

            output.Clear();
            if (candidates == null || candidates.Count == 0 || maxSources <= 0)
                return;

            int cap = Math.Min(maxSources, MaxSupportedSources);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            switch (mode)
            {
                case VisionSourceMode.SelectedOnly:
                    AddMatching(candidates, seenIds, output, cap, useCreatureVisionRange, defaultRangeTiles, captureRangeTiles, c => c.IsSelected);
                    break;

                case VisionSourceMode.OwnedCreatures:
                    AddMatchingPrioritizingSelected(
                        candidates,
                        seenIds,
                        output,
                        cap,
                        useCreatureVisionRange,
                        defaultRangeTiles,
                        captureRangeTiles,
                        c => c.IsOwnedOrControlled && (!c.IsHidden || isGmMode));

                    if (output.Count == 0 && isGmMode && gmPreviewSelected)
                        AddMatching(candidates, seenIds, output, cap, useCreatureVisionRange, defaultRangeTiles, captureRangeTiles, c => c.IsSelected);
                    break;

                case VisionSourceMode.ActiveParty:
                    AddMatchingPrioritizingSelected(
                        candidates,
                        seenIds,
                        output,
                        cap,
                        useCreatureVisionRange,
                        defaultRangeTiles,
                        captureRangeTiles,
                        c => c.IsInActiveParty && (!c.IsHidden || isGmMode));
                    break;

                case VisionSourceMode.Auto:
                default:
                    if (isGmMode)
                    {
                        if (gmPreviewSelected)
                            AddMatching(candidates, seenIds, output, cap, useCreatureVisionRange, defaultRangeTiles, captureRangeTiles, c => c.IsSelected);
                    }
                    else
                    {
                        AddMatchingPrioritizingSelected(
                            candidates,
                            seenIds,
                            output,
                            cap,
                            useCreatureVisionRange,
                            defaultRangeTiles,
                            captureRangeTiles,
                            c => c.IsOwnedOrControlled && !c.IsHidden);

                        if (output.Count == 0)
                            AddMatching(candidates, seenIds, output, cap, useCreatureVisionRange, defaultRangeTiles, captureRangeTiles, c => c.IsSelected && !c.IsHidden);
                    }
                    break;
            }
        }

        private static void AddMatchingPrioritizingSelected(
            IReadOnlyList<VisionCandidate> candidates,
            HashSet<string> seenIds,
            List<ResolvedVisionSource> output,
            int maxSources,
            bool useCreatureVisionRange,
            float defaultRangeTiles,
            float captureRangeTiles,
            Func<VisionCandidate, bool> predicate)
        {
            AddMatching(candidates, seenIds, output, maxSources, useCreatureVisionRange, defaultRangeTiles, captureRangeTiles, c => c.IsSelected && predicate(c));
            if (output.Count < maxSources)
                AddMatching(candidates, seenIds, output, maxSources, useCreatureVisionRange, defaultRangeTiles, captureRangeTiles, predicate);
        }

        private static void AddMatching(
            IReadOnlyList<VisionCandidate> candidates,
            HashSet<string> seenIds,
            List<ResolvedVisionSource> output,
            int maxSources,
            bool useCreatureVisionRange,
            float defaultRangeTiles,
            float captureRangeTiles,
            Func<VisionCandidate, bool> predicate)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (output.Count >= maxSources)
                    break;

                VisionCandidate candidate = candidates[i];
                if (string.IsNullOrWhiteSpace(candidate.Id) || !predicate(candidate))
                    continue;

                if (!seenIds.Add(candidate.Id))
                    continue;

                float range = useCreatureVisionRange && candidate.HasNativeRange && candidate.NativeRangeTiles > 0.1f
                    ? candidate.NativeRangeTiles
                    : defaultRangeTiles;

                float clampedCapture = Math.Max(1.0f, captureRangeTiles);
                float effectiveRange = Math.Clamp(range, 1.0f, clampedCapture);

                output.Add(new ResolvedVisionSource(
                    candidate.Id,
                    candidate.Name,
                    candidate.EyeX,
                    candidate.EyeY,
                    candidate.EyeZ,
                    effectiveRange));
            }
        }

        public static bool NeedsRecapture(
            float oldX,
            float oldY,
            float oldZ,
            float newX,
            float newY,
            float newZ,
            int oldBoardCounter,
            int newBoardCounter,
            float oldCaptureRange,
            float newCaptureRange,
            float moveThresholdSq = 0.0025f)
        {
            if (oldBoardCounter != newBoardCounter)
                return true;

            if (Math.Abs(oldCaptureRange - newCaptureRange) > 0.01f)
                return true;

            float dx = newX - oldX;
            float dy = newY - oldY;
            float dz = newZ - oldZ;
            float distSq = dx * dx + dy * dy + dz * dz;
            return distSq > moveThresholdSq;
        }

        public static float ComputeEffectiveCaptureRange(float configuredCaptureRange, float maxActiveSourceRange)
        {
            float target = Math.Max(configuredCaptureRange, maxActiveSourceRange + 2.0f);
            return Math.Clamp(target, 10.0f, 60.0f);
        }

        public static float ComputeClearColorChannel(float captureRange)
        {
            return Math.Max(30.0f, captureRange * 1.5f);
        }
    }

    /// <summary>
    /// Resolves single-key hotkey rebinding, Escape cancellation, disallowed-key filtering, and conflict swapping.
    /// </summary>
    public static class HotkeyRebindHelper
    {
        public static void ResolveRebind(
            int pressedKey,
            int currentTargetKey,
            int currentOtherKey,
            int escapeKey,
            int noneKey,
            Func<int, bool> isDisallowedKey,
            out int newTargetKey,
            out int newOtherKey,
            out bool cancelled,
            out bool accepted)
        {
            newTargetKey = currentTargetKey;
            newOtherKey = currentOtherKey;
            cancelled = false;
            accepted = false;

            if (pressedKey == noneKey)
                return;

            if (pressedKey == escapeKey)
            {
                cancelled = true;
                return;
            }

            if (isDisallowedKey != null && isDisallowedKey(pressedKey))
                return;

            accepted = true;
            newTargetKey = pressedKey;

            if (currentOtherKey == pressedKey && currentOtherKey != noneKey)
                newOtherKey = currentTargetKey;
        }
    }

    /// <summary>
    /// Formats and manages the mod entry shown on TaleSpire's Login screen.
    /// </summary>
    public static class LoginModListFormatter
    {
        public const string InstalledModsHeader = "Installed Mods:";

        public static string FormatEntryLine(string modName, string modVersion)
        {
            if (string.IsNullOrWhiteSpace(modName))
                return string.Empty;

            string normalizedName = modName.Trim();
            string normalizedVersion = string.IsNullOrWhiteSpace(modVersion)
                ? string.Empty
                : modVersion.Trim();

            return $"\n<indent=5%>{normalizedName} - {normalizedVersion}</indent>";
        }

        public static string AppendModEntry(
            string existingText,
            string modName,
            string modVersion,
            out bool addedHeader,
            out bool modified)
        {
            addedHeader = false;
            modified = false;

            string baseText = existingText ?? string.Empty;
            if (string.IsNullOrWhiteSpace(modName))
                return baseText;

            string normalizedName = modName.Trim();
            string entryLine = FormatEntryLine(normalizedName, modVersion);
            if (string.IsNullOrEmpty(entryLine))
                return baseText;

            string entryNoNewline = entryLine.Substring(1);
            string entryTagPrefix = $"<indent=5%>{normalizedName} - ";

            if (baseText.IndexOf(entryNoNewline, StringComparison.OrdinalIgnoreCase) >= 0 ||
                baseText.IndexOf(entryTagPrefix, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return baseText;
            }

            modified = true;

            if (baseText.IndexOf(InstalledModsHeader, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                addedHeader = false;
                return baseText + entryLine;
            }

            addedHeader = true;
            return baseText + $"\n\n{InstalledModsHeader}{entryLine}";
        }

        public static string RemoveModEntry(
            string existingText,
            string modName,
            string modVersion,
            bool removeEmptyHeader)
        {
            if (string.IsNullOrEmpty(existingText) || string.IsNullOrWhiteSpace(modName))
                return existingText ?? string.Empty;

            string entryWithLf = FormatEntryLine(modName, modVersion);
            if (string.IsNullOrEmpty(entryWithLf))
                return existingText;

            string entryNoNewline = entryWithLf.Substring(1);
            string entryWithCrLf = "\r\n" + entryNoNewline;

            string result = existingText;
            bool removed = false;

            if (TryRemoveFirst(ref result, entryWithCrLf) ||
                TryRemoveFirst(ref result, entryWithLf) ||
                TryRemoveFirst(ref result, entryNoNewline + "\r\n") ||
                TryRemoveFirst(ref result, entryNoNewline + "\n") ||
                TryRemoveFirst(ref result, entryNoNewline))
            {
                removed = true;
            }

            if (removed && removeEmptyHeader)
            {
                string crlfHeader = "\r\n\r\n" + InstalledModsHeader;
                string lfHeader = "\n\n" + InstalledModsHeader;
                if (result.EndsWith(crlfHeader, StringComparison.OrdinalIgnoreCase))
                {
                    result = result.Substring(0, result.Length - crlfHeader.Length);
                }
                else if (result.EndsWith(lfHeader, StringComparison.OrdinalIgnoreCase))
                {
                    result = result.Substring(0, result.Length - lfHeader.Length);
                }
                else if (string.Equals(result, InstalledModsHeader, StringComparison.OrdinalIgnoreCase))
                {
                    result = string.Empty;
                }
            }

            return result;
        }

        private static bool TryRemoveFirst(ref string text, string token)
        {
            int idx = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return false;

            text = text.Remove(idx, token.Length);
            return true;
        }
    }
}

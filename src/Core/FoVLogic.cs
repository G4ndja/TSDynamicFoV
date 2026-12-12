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
        public readonly bool IsVisionLimitActive;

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
            bool hasNativeRange,
            bool isVisionLimitActive = false)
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
            IsVisionLimitActive = isVisionLimitActive;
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
        public readonly bool UsingVisionLimitRange;

        public ResolvedVisionSource(
            string id,
            string name,
            float eyeX,
            float eyeY,
            float eyeZ,
            float effectiveRangeTiles,
            bool usingVisionLimitRange)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            EyeX = eyeX;
            EyeY = eyeY;
            EyeZ = eyeZ;
            EffectiveRangeTiles = effectiveRangeTiles;
            UsingVisionLimitRange = usingVisionLimitRange;
        }
    }

    /// <summary>
    /// Pure C# vision-source resolution, recapture dirty detection, and login mod-list formatting.
    /// Kept free of UnityEngine/TaleSpire dependencies so unit tests can exercise it directly.
    /// </summary>
    public static class FoVLogic
    {
        public const int MaxSupportedSources = 12;

        private enum CandidateFilter
        {
            SelectedOnly,
            Owned,
            Party,
            SelectedNonHidden
        }

        public static void SelectActiveSources(
            IReadOnlyList<VisionCandidate> candidates,
            VisionSourceMode mode,
            bool isGmMode,
            bool gmPreviewSelected,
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

            switch (mode)
            {
                case VisionSourceMode.SelectedOnly:
                    AddMatching(candidates, output, cap, defaultRangeTiles, captureRangeTiles,
                        CandidateFilter.SelectedOnly, onlySelected: false, includeHidden: isGmMode);
                    break;

                case VisionSourceMode.OwnedCreatures:
                    AddMatchingPrioritizingSelected(
                        candidates,
                        output,
                        cap,
                        defaultRangeTiles,
                        captureRangeTiles,
                        CandidateFilter.Owned,
                        includeHidden: isGmMode);

                    if (output.Count == 0 && isGmMode && gmPreviewSelected)
                        AddMatching(candidates, output, cap, defaultRangeTiles, captureRangeTiles,
                            CandidateFilter.SelectedOnly, onlySelected: false, includeHidden: isGmMode);
                    break;

                case VisionSourceMode.ActiveParty:
                    AddMatchingPrioritizingSelected(
                        candidates,
                        output,
                        cap,
                        defaultRangeTiles,
                        captureRangeTiles,
                        CandidateFilter.Party,
                        includeHidden: isGmMode);
                    break;

                case VisionSourceMode.Auto:
                default:
                    if (isGmMode)
                    {
                        if (gmPreviewSelected)
                            AddMatching(candidates, output, cap, defaultRangeTiles, captureRangeTiles,
                                CandidateFilter.SelectedOnly, onlySelected: false, includeHidden: isGmMode);
                    }
                    else
                    {
                        AddMatchingPrioritizingSelected(
                            candidates,
                            output,
                            cap,
                            defaultRangeTiles,
                            captureRangeTiles,
                            CandidateFilter.Owned,
                            includeHidden: false);

                        if (output.Count == 0)
                            AddMatching(candidates, output, cap, defaultRangeTiles, captureRangeTiles,
                                CandidateFilter.SelectedNonHidden, onlySelected: false, includeHidden: false);
                    }
                    break;
            }
        }

        private static bool MatchesFilter(in VisionCandidate c, CandidateFilter filter, bool onlySelected, bool includeHidden)
        {
            if (onlySelected && !c.IsSelected)
                return false;

            return filter switch
            {
                CandidateFilter.SelectedOnly => c.IsSelected && (!c.IsHidden || includeHidden),
                CandidateFilter.Owned => c.IsOwnedOrControlled && (!c.IsHidden || includeHidden),
                CandidateFilter.Party => c.IsInActiveParty && (!c.IsHidden || includeHidden),
                CandidateFilter.SelectedNonHidden => c.IsSelected && !c.IsHidden,
                _ => false
            };
        }

        private static void AddMatchingPrioritizingSelected(
            IReadOnlyList<VisionCandidate> candidates,
            List<ResolvedVisionSource> output,
            int maxSources,
            float defaultRangeTiles,
            float captureRangeTiles,
            CandidateFilter filter,
            bool includeHidden)
        {
            AddMatching(candidates, output, maxSources, defaultRangeTiles, captureRangeTiles, filter, onlySelected: true, includeHidden);
            if (output.Count < maxSources)
                AddMatching(candidates, output, maxSources, defaultRangeTiles, captureRangeTiles, filter, onlySelected: false, includeHidden);
        }

        private static void AddMatching(
            IReadOnlyList<VisionCandidate> candidates,
            List<ResolvedVisionSource> output,
            int maxSources,
            float defaultRangeTiles,
            float captureRangeTiles,
            CandidateFilter filter,
            bool onlySelected,
            bool includeHidden)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (output.Count >= maxSources)
                    break;

                VisionCandidate candidate = candidates[i];
                if (string.IsNullOrWhiteSpace(candidate.Id) || !MatchesFilter(in candidate, filter, onlySelected, includeHidden) ||
                    !float.IsFinite(candidate.EyeX) || !float.IsFinite(candidate.EyeY) || !float.IsFinite(candidate.EyeZ))
                    continue;

                bool seen = false;
                for (int j = 0; j < output.Count; j++)
                {
                    if (string.Equals(output[j].Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        seen = true;
                        break;
                    }
                }
                if (seen)
                    continue;

                bool useNative = candidate.IsVisionLimitActive && candidate.HasNativeRange &&
                    float.IsFinite(candidate.NativeRangeTiles) && candidate.NativeRangeTiles >= 0f;
                float range = useNative ? candidate.NativeRangeTiles : defaultRangeTiles;

                float clampedCapture = Math.Max(1.0f, captureRangeTiles);
                float effectiveRange = Math.Clamp(range, 1.0f, clampedCapture);

                output.Add(new ResolvedVisionSource(
                    candidate.Id,
                    candidate.Name,
                    candidate.EyeX,
                    candidate.EyeY,
                    candidate.EyeZ,
                    effectiveRange,
                    useNative));
            }
        }

        public static float ComputeEffectiveCaptureRange(float configuredCaptureRange, float maxActiveSourceRange)
        {
            return Math.Clamp(maxActiveSourceRange + 2f, 10f, Math.Clamp(configuredCaptureRange, 10f, 60f));
        }

        // Permit sub-millisecond frame jitter without dropping every other frame at the target rate.
        private const double CaptureTimeTolerance = 0.0005;

        public static double GetMovementCaptureInterval(DragUpdateMode mode) => mode switch
        {
            DragUpdateMode.Smooth60Hz => 1.0 / 60.0,
            DragUpdateMode.Smooth => 1.0 / 30.0,
            DragUpdateMode.Reduced => 1.0 / 15.0,
            _ => 0.0
        };

        public static bool ShouldCaptureMovement(
            DragUpdateMode mode, float distanceSq, double secondsSinceMotion, double secondsUntilCapture)
        {
            // Every mode must settle on the final position, even for a short drag.
            if (secondsSinceMotion >= 0.08)
                return distanceSq > 0.0001f;

            if (mode == DragUpdateMode.Immediate)
                return distanceSq > 0.0025f;

            double tolerance = mode == DragUpdateMode.Smooth60Hz ? CaptureTimeTolerance : 0.0;
            if (secondsUntilCapture > tolerance)
                return false;

            return mode switch
            {
                DragUpdateMode.Smooth60Hz => distanceSq > 0.0001f,
                DragUpdateMode.Smooth => distanceSq > 0.01f,
                DragUpdateMode.Reduced => distanceSq > 0.0289f,
                _ => false
            };
        }

        public static double AdvanceMovementCaptureDeadline(double deadline, double now, double interval)
        {
            // Preserve the cadence through ordinary frame delays. Start a fresh interval after idle
            // time or a capture forced by a board change, so missed captures are never queued.
            if (deadline > now - interval && deadline <= now + CaptureTimeTolerance)
                return deadline + interval;

            return now + interval;
        }

        public static float ComputeClearColorChannel(float captureRange)
        {
            // The native occluder shader encodes squared radial distance. A cube corner
            // is sqrt(3) times farther away than the face's far plane.
            return 3f * captureRange * captureRange + 1f;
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

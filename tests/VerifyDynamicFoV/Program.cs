using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using TSDynamicFoV.Config;
using TSDynamicFoV.Core;

namespace VerifyDynamicFoV
{
    internal static class Program
    {
        private static int _checks;

        private static void Assert(bool condition, string message)
        {
            _checks++;
            if (!condition)
                throw new InvalidOperationException("ASSERTION FAILED: " + message);
        }

        private static void Main(string[] args)
        {
            TestAutoPlayerAndGmModes();
            TestOwnedPartySelectedModesAndHidden();
            TestMaxSourcesCapAndDedup();
            TestRangeClampingAndHelpers();
            TestMovementCapture();
            TestSelectionAndMotionEdges();
            TestHotkeyRebindHelper();
            TestLoginFormatter();
            PresetChecks.Run(Assert);
            TestBuiltAssemblyEmbeddedBundle(args);

            Console.WriteLine($"ALL VERIFICATION CHECKS PASSED! ({_checks} assertions)");
        }

        private static List<VisionCandidate> BuildSampleCandidates()
        {
            return new List<VisionCandidate>
            {
                new VisionCandidate("id-1", "Hero 1", 1f, 1.5f, 2f, isSelected: false, isOwnedOrControlled: true, isInActiveParty: true, isHidden: false, nativeRangeTiles: 12f, hasNativeRange: true),
                new VisionCandidate("id-2", "Hero 2 (Selected)", 5f, 1.5f, 3f, isSelected: true, isOwnedOrControlled: true, isInActiveParty: true, isHidden: false, nativeRangeTiles: 18f, hasNativeRange: true),
                new VisionCandidate("id-3", "Hidden Familiar", 6f, 1.5f, 4f, isSelected: false, isOwnedOrControlled: true, isInActiveParty: true, isHidden: true, nativeRangeTiles: 10f, hasNativeRange: true),
                new VisionCandidate("id-4", "Ally", 9f, 1.5f, 1f, isSelected: false, isOwnedOrControlled: false, isInActiveParty: true, isHidden: false, nativeRangeTiles: 20f, hasNativeRange: true),
                new VisionCandidate("id-5", "Goblin", 12f, 1.5f, 8f, isSelected: false, isOwnedOrControlled: false, isInActiveParty: false, isHidden: false, nativeRangeTiles: 12f, hasNativeRange: true),
            };
        }

        private static void TestAutoPlayerAndGmModes()
        {
            var candidates = BuildSampleCandidates();
            var output = new List<ResolvedVisionSource>();

            // Player Auto: selects visible owned creatures, prioritizing selected
            FoVLogic.SelectActiveSources(candidates, VisionSourceMode.Auto, isGmMode: false, gmPreviewSelected: true, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(output.Count == 2, "Player Auto should select 2 visible owned creatures");
            Assert(output[0].Id == "id-2", "Selected owned creature should come first");
            Assert(output[1].Id == "id-1", "Second owned creature should be id-1");
            Assert(Math.Abs(output[0].EffectiveRangeTiles - 24f) < 0.001f, "Default range should be used when UseCreatureVisionRange is false");

            // Player Auto fallback when player owns no creatures
            var nonOwned = new List<VisionCandidate>
            {
                new VisionCandidate("id-a", "NPC", 0f, 1f, 0f, isSelected: true, isOwnedOrControlled: false, isInActiveParty: false, isHidden: false, nativeRangeTiles: 12f, hasNativeRange: true, isVisionLimitActive: true)
            };
            FoVLogic.SelectActiveSources(nonOwned, VisionSourceMode.Auto, isGmMode: false, gmPreviewSelected: true, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(output.Count == 1 && output[0].Id == "id-a", "Player Auto fallback should use selected non-hidden creature");
            Assert(Math.Abs(output[0].EffectiveRangeTiles - 12f) < 0.001f, "Native range should apply when UseCreatureVisionRange is true");

            // GM Auto with GmPreviewSelected = true -> only selected
            FoVLogic.SelectActiveSources(candidates, VisionSourceMode.Auto, isGmMode: true, gmPreviewSelected: true, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(output.Count == 1 && output[0].Id == "id-2", "GM Auto preview should select only selected creature");

            // GM Auto with GmPreviewSelected = false -> empty
            FoVLogic.SelectActiveSources(candidates, VisionSourceMode.Auto, isGmMode: true, gmPreviewSelected: false, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(output.Count == 0, "GM Auto without preview should yield 0 sources");
        }

        private static void TestOwnedPartySelectedModesAndHidden()
        {
            var candidates = BuildSampleCandidates();
            var output = new List<ResolvedVisionSource>();

            // SelectedOnly
            FoVLogic.SelectActiveSources(candidates, VisionSourceMode.SelectedOnly, isGmMode: false, gmPreviewSelected: false, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(output.Count == 1 && output[0].Id == "id-2", "SelectedOnly should select id-2");

            // OwnedCreatures in GM mode includes hidden owned creature
            FoVLogic.SelectActiveSources(candidates, VisionSourceMode.OwnedCreatures, isGmMode: true, gmPreviewSelected: true, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(output.Count == 3 && output[0].Id == "id-2", "OwnedCreatures in GM mode includes hidden owned id-3");

            // ActiveParty in Player mode skips hidden
            FoVLogic.SelectActiveSources(candidates, VisionSourceMode.ActiveParty, isGmMode: false, gmPreviewSelected: true, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(output.Count == 3, "ActiveParty in Player mode should include 3 visible party members (id-2, id-1, id-4)");
            Assert(output[0].Id == "id-2", "Selected party member should be prioritized first");
        }

        private static void TestMaxSourcesCapAndDedup()
        {
            var list = new List<VisionCandidate>();
            for (int i = 0; i < 16; i++)
            {
                list.Add(new VisionCandidate(
                    $"m-{i % 15}", // intentional duplicate on i=15 -> m-0
                    $"Mini {i}",
                    i, 1.5f, 0f,
                    isSelected: i == 14,
                    isOwnedOrControlled: true,
                    isInActiveParty: true,
                    isHidden: false,
                    nativeRangeTiles: 20f,
                    hasNativeRange: true));
            }

            var output = new List<ResolvedVisionSource>();
            FoVLogic.SelectActiveSources(list, VisionSourceMode.Auto, isGmMode: false, gmPreviewSelected: true, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 20, output);
            Assert(output.Count == 12, $"Sources must be capped at {FoVLogic.MaxSupportedSources}, got {output.Count}");
            Assert(output[0].Id == "m-14", "Selected m-14 must survive 12-source cap at index 0");

            var ids = new HashSet<string>();
            foreach (var s in output)
                Assert(ids.Add(s.Id), $"Duplicate source ID detected: {s.Id}");
        }

        private static void TestRangeClampingAndHelpers()
        {
            var list = new List<VisionCandidate>
            {
                new VisionCandidate("r-1", "Far Sight", 0f, 1f, 0f, isSelected: true, isOwnedOrControlled: true, isInActiveParty: true, isHidden: false, nativeRangeTiles: 50f, hasNativeRange: true, isVisionLimitActive: true),
                new VisionCandidate("r-2", "Blind", 1f, 1f, 0f, isSelected: false, isOwnedOrControlled: true, isInActiveParty: true, isHidden: false, nativeRangeTiles: 0.2f, hasNativeRange: true, isVisionLimitActive: true),
                new VisionCandidate("r-3", "Unlimited", 2f, 1f, 0f, false, true, true, false, 12f, true)
            };

            var output = new List<ResolvedVisionSource>();
            FoVLogic.SelectActiveSources(list, VisionSourceMode.Auto, isGmMode: false, gmPreviewSelected: true, defaultRangeTiles: 24f, captureRangeTiles: 30f, maxSources: 12, output);
            Assert(Math.Abs(output[0].EffectiveRangeTiles - 30f) < 0.001f, "Vision range must clamp to captureRangeTiles");
            Assert(Math.Abs(output[1].EffectiveRangeTiles - 1.0f) < 0.001f, "Minimum clamped range should be 1.0");

            Assert(output[0].UsingVisionLimitRange, "Active Vision Limit uses native range");
            Assert(!output[2].UsingVisionLimitRange && output[2].EffectiveRangeTiles == 24f, "Inactive Vision Limit uses default range");
            Assert(FoVLogic.ComputeEffectiveCaptureRange(60f, 12f) == 14f, "Capture adds two tiles of padding");
            Assert(FoVLogic.ComputeEffectiveCaptureRange(20f, 28f) == 20f, "Capture range honors the configured cap");
            Assert(Math.Abs(FoVLogic.ComputeEffectiveCaptureRange(5f, 5f) - 10f) < 0.001f, "Capture range min clamp is 10");
            Assert(Math.Abs(FoVLogic.ComputeEffectiveCaptureRange(60f, 60f) - 60f) < 0.001f, "Capture range max clamp is 60");

            foreach (float range in new[] { 10f, 14f, 30f, 60f })
            {
                Assert(FoVLogic.ComputeClearColorChannel(range) > 3f * range * range,
                    "Empty cubemap texels must be beyond the farthest cube corner, in squared distance");
            }
        }

        private static void TestMovementCapture()
        {
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.Smooth, 1f, 0, 0.02), "Smooth mode waits for its interval");
            Assert(FoVLogic.ShouldCaptureMovement(DragUpdateMode.Smooth, 1f, 0, -0.007), "Smooth mode updates during movement");
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.Smooth, 1f, 0, 0.0002), "30 Hz mode keeps the original interval from the last capture");
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.Reduced, 1f, 0, 0.04), "Reduced mode uses a longer interval");
            Assert(FoVLogic.ShouldCaptureMovement(DragUpdateMode.Reduced, 1f, 0, -0.003), "Reduced mode eventually updates");
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.OnStop, 1f, 0.04, 1), "OnStop skips active movement");
            Assert(FoVLogic.ShouldCaptureMovement(DragUpdateMode.OnStop, 0.001f, 0.09, 1), "OnStop refreshes the final position");
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.OnStop, 0, 0.09, 1), "OnStop skips a position already captured");
            Assert(FoVLogic.ShouldCaptureMovement(DragUpdateMode.Immediate, 1f, 0, 0), "Immediate mode has no interval");
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.Smooth60Hz, 1f, 0, 0.001), "60 Hz mode waits for its deadline");
            Assert(FoVLogic.ShouldCaptureMovement(DragUpdateMode.Smooth60Hz, 0.00025f, 0, 0.0002), "60 Hz mode accepts small movements and sub-millisecond jitter");
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.Smooth60Hz, 0.00001f, 0, 0), "60 Hz mode filters movement below its threshold");

            double interval = FoVLogic.GetMovementCaptureInterval(DragUpdateMode.Smooth60Hz);
            double deadline = interval;
            int captures = 0;
            for (int frame = 1; frame <= 144; frame++)
            {
                double now = frame / 144.0;
                if (!FoVLogic.ShouldCaptureMovement(DragUpdateMode.Smooth60Hz, 1f, 0, deadline - now))
                    continue;

                captures++;
                deadline = FoVLogic.AdvanceMovementCaptureDeadline(deadline, now, interval);
            }
            Assert(captures == 60, "60 Hz cadence does not round down to 48 Hz at 144 FPS");
            Assert(FoVLogic.AdvanceMovementCaptureDeadline(deadline, 5, interval) == 5 + interval,
                "Cadence discards elapsed intervals after idling");
        }

        private static void TestHotkeyRebindHelper()
        {
            const int none = 0;
            const int escape = 27;
            const int home = 278;
            const int end = 279;
            const int f10 = 291;
            const int leftShift = 304;
            const int mouse0 = 323;

            bool IsDisallowed(int code) => code == leftShift || code == mouse0;

            // 1. Normal assignment (Home -> F10)
            HotkeyRebindHelper.ResolveRebind(f10, home, end, escape, none, IsDisallowed, out int t1, out int o1, out bool c1, out bool a1);
            Assert(a1 && !c1 && t1 == f10 && o1 == end, "Normal assignment should update target and keep other key");

            // 2. Escape cancels without modifying keys
            HotkeyRebindHelper.ResolveRebind(escape, home, end, escape, none, IsDisallowed, out int t2, out int o2, out bool c2, out bool a2);
            Assert(!a2 && c2 && t2 == home && o2 == end, "Escape should cancel and keep original keys");

            // 3. Disallowed key (modifier / mouse) ignored without accepting or cancelling
            HotkeyRebindHelper.ResolveRebind(leftShift, home, end, escape, none, IsDisallowed, out int t3, out int o3, out bool c3, out bool a3);
            Assert(!a3 && !c3 && t3 == home && o3 == end, "Modifier key should be ignored cleanly");
            HotkeyRebindHelper.ResolveRebind(mouse0, home, end, escape, none, IsDisallowed, out int t4, out int o4, out bool c4, out bool a4);
            Assert(!a4 && !c4 && t4 == home && o4 == end, "Mouse button should be ignored cleanly");

            // 4. Conflict swap: binding Toggle (Home) to End swaps Settings (End) to Home
            HotkeyRebindHelper.ResolveRebind(end, home, end, escape, none, IsDisallowed, out int t5, out int o5, out bool c5, out bool a5);
            Assert(a5 && !c5 && t5 == end && o5 == home, "Conflicting assignment should swap keys");

            // 5. Binding when target is None and other is End -> no unexpected swap
            HotkeyRebindHelper.ResolveRebind(f10, none, end, escape, none, IsDisallowed, out int t6, out int o6, out bool c6, out bool a6);
            Assert(a6 && !c6 && t6 == f10 && o6 == end, "Rebinding from None to F10 should leave other key intact");

            // 6. Rebinding to a key when other is None -> no swap
            HotkeyRebindHelper.ResolveRebind(f10, home, none, escape, none, IsDisallowed, out int t7, out int o7, out bool c7, out bool a7);
            Assert(a7 && !c7 && t7 == f10 && o7 == none, "Rebinding when other key is None should keep other as None");
        }

        private static void TestLoginFormatter()
        {
            string baseText = "Copyright 2026 Bouncyrock";
            string withMod = LoginModListFormatter.AppendModEntry(baseText, "TSDynamicFoV", "0.1.0", out bool addedHeader, out bool modified);
            Assert(addedHeader && modified, "First append should add header and modify");
            Assert(withMod.Contains("Installed Mods:") && withMod.Contains("TSDynamicFoV - 0.1.0"), "Appended text should contain header and entry");

            string doubleAppend = LoginModListFormatter.AppendModEntry(withMod, "TSDynamicFoV", "0.1.0", out bool added2, out bool mod2);
            Assert(!added2 && !mod2 && doubleAppend == withMod, "Second append should be idempotent");

            string removed = LoginModListFormatter.RemoveModEntry(withMod, "TSDynamicFoV", "0.1.0", removeEmptyHeader: true);
            Assert(removed == baseText, "Remove with empty header cleanup should restore exact original text");
        }

        private static void TestSelectionAndMotionEdges()
        {
            var candidates = new[] {
                new VisionCandidate("hidden", "", 1,1,1, true,true,true,true, 5,true),
                new VisionCandidate("invalid", "", float.NaN,1,1, true,true,true,false, 5,true)
            };
            var output = new List<ResolvedVisionSource>();
            foreach (VisionSourceMode mode in Enum.GetValues<VisionSourceMode>())
            {
                FoVLogic.SelectActiveSources(candidates, mode, false, true, 10, 60, 12, output);
                Assert(output.Count == 0, $"Player skips hidden and invalid eyes in {mode}");
            }
            FoVLogic.SelectActiveSources(candidates, VisionSourceMode.SelectedOnly, true, true, 10, 60, 12, output);
            Assert(output.Count == 1 && output[0].Id == "hidden", "GM preview can still use hidden minis");
            Assert(FoVLogic.ShouldCaptureMovement(DragUpdateMode.Immediate, 0.0009f, 0.1, 0),
                "Immediate capture resolves the last three-hundredths of a tile");
            Assert(!FoVLogic.ShouldCaptureMovement(DragUpdateMode.Immediate, 0.0009f, 0.01, 0),
                "Subthreshold jitter while moving does not trigger a capture");
        }

        private static void TestBuiltAssemblyEmbeddedBundle(string[] args)
        {
            if (args == null || args.Length == 0)
                return;

            string dllPath = args[0];
            string expectedBundlePath = args.Length > 1 ? args[1] : null;
            Assert(File.Exists(dllPath), $"Built DLL not found at {dllPath}");

            byte[] dllBytes = File.ReadAllBytes(dllPath);
            Assembly asm = Assembly.Load(dllBytes);
            string[] names = asm.GetManifestResourceNames();
            string bundleRes = null;
            foreach (string n in names)
            {
                if (n.EndsWith("tsdynamicfov_shaders.bundle", StringComparison.OrdinalIgnoreCase))
                {
                    bundleRes = n;
                    break;
                }
            }

            Assert(!string.IsNullOrEmpty(bundleRes), "Embedded AssetBundle resource missing from TSDynamicFoV.dll");
            using var stream = asm.GetManifestResourceStream(bundleRes);
            Assert(stream != null, "Failed to open embedded AssetBundle resource stream");

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            byte[] embeddedBytes = ms.ToArray();
            Assert(embeddedBytes.Length > 1024, "Embedded AssetBundle unexpectedly small");

            string header = Encoding.ASCII.GetString(embeddedBytes, 0, 7);
            Assert(header == "UnityFS", $"Expected UnityFS header in embedded AssetBundle, got '{header}'");

            if (!string.IsNullOrEmpty(expectedBundlePath))
            {
                byte[] diskBytes = File.ReadAllBytes(expectedBundlePath);
                Assert(embeddedBytes.AsSpan().SequenceEqual(diskBytes), "Embedded AssetBundle differs from disk bundle");
            }
        }
    }
}

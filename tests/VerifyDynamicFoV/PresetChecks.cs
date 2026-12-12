using System;
using System.IO;
using System.IO.Compression;
using TSDynamicFoV.Net;
using TSDynamicFoV.Presets;

namespace VerifyDynamicFoV
{
    internal static class PresetChecks
    {
        public static void Run(Action<bool, string> check)
        {
            var board = Guid.NewGuid();
            var local = PresetLibrary.Defaults();
            var master = new PresetSession(local);
            var player = new PresetSession(local.Select(1));
            var late = new PresetSession(local);
            master.SetRoom(board, 7, 7);
            player.SetRoom(board, 12, 7);

            byte[] first = null, latest = null, request = null;
            int writes = 0;
            bool Publish(int target, byte[] data)
            {
                check(target == 0, "GM publishes to the room");
                writes++;
                first ??= data;
                latest = data;
                player.Receive(7, data);
                return true;
            }
            master.Tick(0, Publish);
            check(player.HasRemote && player.Current.Selected == 2 && player.Local.Selected == 1, "Initial GM state overlays private library");
            check(!player.Edit(local), "Follower cannot publish local edits");
            var named = new ShadowPreset("Подземный рынок", 32, 14, 5);
            master.Edit(master.Local.Select(0).EditActive(named));
            master.Edit(master.Local.EditActive(new ShadowPreset(named.Name, 37, 16, 0)));
            master.Tick(0.01f, Publish);
            check(writes == 1, "Coalesces close slider events");
            master.Tick(0.2f, Publish);
            var result = player.Current.Active;
            check(writes == 2 && result.Name == named.Name && result.Darkness == 37 && result.Desaturation == 16 && result.CoolTint == 0,
                "Latest name, selection and all percentages applied");
            check(player.Current[1].Name == local[1].Name && player.Current[2].Darkness == local[2].Darkness, "Slots remain independent");
            player.Receive(7, first);
            check(player.Current.Active.Darkness == 37, "Stale update cannot roll back sliders");
            byte[] fake = PresetPacket.Encode(board, 99, local);
            player.Receive(12, fake);
            player.Receive(9, fake);
            master.Receive(12, fake);
            check(player.Current.Active.Darkness == 37 && master.Current.Active.Darkness == 37, "Player-authored snapshots ignored");

            late.SetRoom(board, 15, 7);
            check(late.Edit(local.Select(0)), "Local presets still work before a modded GM replies");
            late.Tick(1, (target, data) => { check(target == 7, "Queries the board GM"); request = data; return true; });
            check(request != null && !late.HasRemote, "Late client requests snapshot");
            int repeats = 0;
            late.Tick(2, (target, data) => { repeats++; return true; });
            late.Tick(3.1f, (target, data) => { repeats++; master.Receive(15, data); return true; });
            check(repeats == 1, "Unanswered join request retried after interval");
            master.Tick(3.1f, (target, data) => false);
            master.Tick(3.4f, (target, data) => { late.Receive(7, data); return true; });
            check(late.HasRemote && late.Current.Active.Name == named.Name, "Failed publish retried and late join applied");
            late.Tick(8, (target, data) => throw new Exception("Unexpected idle network traffic"));
            master.Tick(8, (target, data) => throw new Exception("Unexpected idle publish"));

            player.SetRoom(board, 12, 15);
            player.Receive(7, latest);
            check(!player.HasRemote && player.Current.Selected == 1, "Re-election rejects previous GM and preserves local data");
            player.Receive(15, PresetPacket.Encode(board, 1, local.Select(0)));
            check(player.HasRemote && player.Current.Selected == 0, "New GM can start at revision one");
            var nextBoard = Guid.NewGuid();
            player.SetRoom(nextBoard, 12, 15);
            player.Receive(15, fake);
            check(!player.HasRemote, "Delayed message for another board rejected");
            player.SetRoom(Guid.Empty, 0, 0);
            check(!player.Following && player.Edit(player.Local.Select(2)), "Offline selection restored and editable");

            var longName = new string('Я', ShadowPreset.MaxNameLength - 2) + "🌙";
            var longSlot = new ShadowPreset(longName, 0, 100, 1);
            var library = new PresetLibrary(1, longSlot, longSlot, longSlot);
            byte[] zipped = PresetPacket.Encode(board, 2, library);
            check(zipped[6] == 1 && first[6] == 0, "Both compressed and raw payload paths");
            check(PresetPacket.TryRead(zipped, board, true, out var revision, out var decoded) && revision == 2 &&
                decoded[2].Name == longName && decoded.Active.Desaturation == 100, "Compressed Unicode roundtrip");
            check(!PresetPacket.TryRead(null, board, true, out _, out _), "Null payload");
            check(!PresetPacket.TryRead(new byte[PresetPacket.MaxBytes + 1], board, true, out _, out _), "Oversized payload");
            for (int i = 0; i < first.Length; ++i)
                check(!PresetPacket.TryRead(first.AsSpan(0, i).ToArray(), board, true, out _, out _), "Truncated snapshot " + i);
            foreach (int index in new[] { 0, 4, 5, 6, 7, 27, 28, first.Length - 1 })
            {
                byte[] bad = (byte[])first.Clone();
                bad[index] = index == 7 ? (byte)(bad[index] ^ 1) : (byte)255;
                check(!PresetPacket.TryRead(bad, board, true, out _, out _), "Invalid packet field " + index);
            }
            using var bomb = new MemoryStream();
            bomb.Write(zipped, 0, 27);
            using (var deflate = new DeflateStream(bomb, CompressionLevel.Optimal, true))
                deflate.Write(new byte[4096], 0, 4096);
            check(!PresetPacket.TryRead(bomb.ToArray(), board, true, out _, out _), "Inflated size bounded");
            check(!ShadowPreset.IsValidName(" ") && !ShadowPreset.IsValidName("a\nb") && !ShadowPreset.IsValidName("a\uD800") &&
                !ShadowPreset.IsValidName(new string('x', 29)), "Invalid names rejected");

            // Modless lower-ID co-GM (actor 3) must not block modded co-GM (actor 9) from publishing to players (actor 20),
            // while frame 0 defers broadcasting by one probe RTT so a modded lower-ID co-GM can preempt without flicker.
            var coGmBoard = Guid.NewGuid();
            var moddedCoGm = new PresetSession(local.Select(0));
            var follower = new PresetSession(local.Select(1));
            int[] gmSet = { 3, 9 };
            int[] roomSet = { 3, 9, 20 };
            moddedCoGm.SetRoom(coGmBoard, 9, true, gmSet, roomSet);
            follower.SetRoom(coGmBoard, 20, false, gmSet, roomSet);
            check(moddedCoGm.IsPublisher && !moddedCoGm.HasRemote, "Modded co-GM publishes when lower-ID co-GM has no mod");
            bool probedLowerGm = false;
            bool broadcastOnFrameZero = false;
            moddedCoGm.Tick(0f, (target, data) =>
            {
                if (target == 3) probedLowerGm = true;
                if (target == 0)
                {
                    broadcastOnFrameZero = true;
                    follower.Receive(9, data);
                }
                return true;
            });
            check(probedLowerGm && !broadcastOnFrameZero && !follower.HasRemote,
                "Higher-ID co-GM probes lower-ID GM and defers broadcast on frame 0");
            moddedCoGm.Tick(0.40f, (target, data) =>
            {
                if (target == 0) follower.Receive(9, data);
                return true;
            });
            check(follower.HasRemote && follower.Current.Selected == 0, "Player accepts modded co-GM snapshot after silent lower-ID probe timeout");

            // If lower-ID co-GM (actor 3) actually has the mod and replies during the probe window, actor 9 never broadcasts.
            var preemptBoard = Guid.NewGuid();
            var lateCoGm = new PresetSession(local.Select(0));
            var preemptFollower = new PresetSession(local.Select(1));
            lateCoGm.SetRoom(preemptBoard, 9, true, gmSet, roomSet);
            preemptFollower.SetRoom(preemptBoard, 20, false, gmSet, roomSet);
            bool lateBroadcast = false;
            lateCoGm.Tick(0f, (target, data) => { if (target == 0) lateBroadcast = true; return true; });
            byte[] preemptSnap = PresetPacket.Encode(preemptBoard, 1, local.Select(2));
            lateCoGm.Receive(3, preemptSnap);
            preemptFollower.Receive(3, preemptSnap);
            lateCoGm.Tick(0.40f, (target, data) => { if (target == 0) lateBroadcast = true; return true; });
            check(!lateBroadcast && !lateCoGm.IsPublisher && lateCoGm.Current.Selected == 2,
                "Lower-ID modded co-GM preempts higher-ID co-GM before any conflicting broadcast");

            // If lower-ID co-GM (actor 3) joins/replies later, both actor 9 and actor 20 yield to actor 3.
            byte[] lowerGmSnap = PresetPacket.Encode(coGmBoard, 1, local.Select(2));
            moddedCoGm.Receive(3, lowerGmSnap);
            follower.Receive(3, lowerGmSnap);
            check(!moddedCoGm.IsPublisher && moddedCoGm.HasRemote && moddedCoGm.Current.Selected == 2, "Higher-ID co-GM yields to lower-ID modded GM");
            check(follower.HasRemote && follower.Current.Selected == 2, "Player switches authority to lower-ID modded GM");

            // Solo GM temporarily toggling Player Mode preserves remote preset for players while GM stays in the room.
            var previewBoard = Guid.NewGuid();
            var soloGm = new PresetSession(local.Select(0));
            var previewPlayer = new PresetSession(local.Select(1));
            soloGm.SetRoom(previewBoard, 7, true, new[] { 7 }, new[] { 7, 12 });
            previewPlayer.SetRoom(previewBoard, 12, false, new[] { 7 }, new[] { 7, 12 });
            soloGm.Tick(0f, (target, data) => { previewPlayer.Receive(7, data); return true; });
            check(previewPlayer.HasRemote && previewPlayer.Current.Selected == 0, "Player receives GM preset before preview");

            // GM switches to Player Mode (gmActors empty, actor 7 still in roomActors).
            soloGm.SetRoom(previewBoard, 7, false, Array.Empty<int>(), new[] { 7, 12 });
            previewPlayer.SetRoom(previewBoard, 12, false, Array.Empty<int>(), new[] { 7, 12 });
            check(previewPlayer.HasRemote && previewPlayer.Current.Selected == 0, "Player retains GM preset while GM previews in Player Mode");

            previewPlayer.Receive(7, PresetPacket.Encode(previewBoard, 999, local.Select(1)));
            check(previewPlayer.Current.Selected == 0, "Preview retains state without granting new GM writes");

            var retry = new PresetSession(local);
            retry.SetRoom(board, 19, 3);
            int attempts = 0;
            for (int i = 0; i < 7; i++)
                retry.Tick(15f * i, (target, data) => { attempts++; return false; });
            check(attempts == 7, "Failed deliveries do not exhaust successful request budget");
            retry.SetRoom(board, 19, 9);
            int queried = 0;
            retry.Tick(90.1f, (target, data) => { queried = target; return true; });
            check(queried == 9, "A replacement GM is queried without waiting on the old timer");
            for (int i = 1; i < 14; i++)
                retry.Tick(90.1f + i * 15, (target, data) => { queried++; return true; });
            check(queried == 14, "Six unanswered successful requests still stop retries");

            // GM returns to GM Mode and selects slot 2 -> player updates cleanly.
            soloGm.Edit(soloGm.Local.Select(2));
            soloGm.SetRoom(previewBoard, 7, true, new[] { 7 }, new[] { 7, 12 });
            previewPlayer.SetRoom(previewBoard, 12, false, new[] { 7 }, new[] { 7, 12 });
            soloGm.Tick(1f, (target, data) => { previewPlayer.Receive(7, data); return true; });
            check(previewPlayer.HasRemote && previewPlayer.Current.Selected == 2, "Player receives updated preset when GM exits Player Mode");

            // GM leaves the room -> player restores personal local preset (slot 1).
            previewPlayer.SetRoom(previewBoard, 12, false, Array.Empty<int>(), new[] { 12 });
            check(!previewPlayer.HasRemote && previewPlayer.Current.Selected == 1, "Player restores local preset when GM leaves the room");
        }
    }
}

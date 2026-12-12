using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using TSDynamicFoV.Presets;

namespace TSDynamicFoV.Net
{
    // All three slots fit in one reliable Photon event, including worst-case UTF-8 names.
    internal static class PresetPacket
    {
        private const int HeaderSize = 27;
        private const int MaxBody = 1 + PresetLibrary.Count * (4 + ShadowPreset.MaxNameLength * 3);
        public const int MaxBytes = HeaderSize + MaxBody;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private const uint Magic = 0x564F4654; // TFOV
        public const byte Request = 1, Snapshot = 2;

        public static byte[] Encode(Guid board, uint revision, PresetLibrary library)
        {
            byte[] body = Array.Empty<byte>();
            bool compressed = false;
            if (library != null)
            {
                using var raw = new MemoryStream();
                raw.WriteByte((byte)library.Selected);
                for (int i = 0; i < PresetLibrary.Count; i++)
                {
                    var slot = library[i];
                    byte[] name = Utf8.GetBytes(slot.Name);
                    raw.WriteByte((byte)name.Length);
                    raw.Write(name, 0, name.Length);
                    raw.WriteByte((byte)slot.Darkness);
                    raw.WriteByte((byte)slot.Desaturation);
                    raw.WriteByte((byte)slot.CoolTint);
                }
                body = raw.ToArray();
                if (body.Length >= 96)
                {
                    using var packed = new MemoryStream();
                    using (var stream = new DeflateStream(packed, CompressionLevel.Fastest, true))
                        stream.Write(body, 0, body.Length);
                    if (packed.Length < body.Length)
                    {
                        body = packed.ToArray();
                        compressed = true;
                    }
                }
            }
            using var output = new MemoryStream(HeaderSize + body.Length);
            using var writer = new BinaryWriter(output);
            writer.Write(Magic);
            writer.Write((byte)1);
            writer.Write(library == null ? Request : Snapshot);
            writer.Write((byte)(compressed ? 1 : 0));
            writer.Write(board.ToByteArray());
            writer.Write(revision);
            writer.Write(body);
            return output.ToArray();
        }

        public static bool TryRead(byte[] packet, Guid board, bool expectSnapshot, out uint revision, out PresetLibrary library)
        {
            revision = 0;
            library = null;
            if (packet == null || packet.Length < HeaderSize || packet.Length > MaxBytes ||
                packet[5] != (expectSnapshot ? Snapshot : Request)) return false;
            try
            {
                using var input = new MemoryStream(packet, false);
                using var reader = new BinaryReader(input);
                if (reader.ReadUInt32() != Magic || reader.ReadByte() != 1 ||
                    reader.ReadByte() != (expectSnapshot ? Snapshot : Request)) return false;
                byte flags = reader.ReadByte();
                if (flags > 1 || new Guid(reader.ReadBytes(16)) != board) return false;
                revision = reader.ReadUInt32();
                if (!expectSnapshot)
                    return revision == 0 && flags == 0 && input.Position == input.Length;
                if (revision == 0) return false;
                using var inflated = new MemoryStream();
                if (flags == 1)
                {
                    using var deflate = new DeflateStream(input, CompressionMode.Decompress, true);
                    byte[] buffer = new byte[MaxBody + 1];
                    int count;
                    while ((count = deflate.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (inflated.Length + count > MaxBody) return false;
                        inflated.Write(buffer, 0, count);
                    }
                    inflated.Position = 0;
                }
                using var body = new BinaryReader(flags == 1 ? inflated : input, Utf8, true);
                int selected = body.ReadByte();
                if (selected >= PresetLibrary.Count) return false;
                ShadowPreset ReadSlot()
                {
                    int length = body.ReadByte();
                    if (length == 0 || length > ShadowPreset.MaxNameLength * 3) throw new InvalidDataException();
                    string name = Utf8.GetString(body.ReadBytes(length));
                    return new ShadowPreset(name, body.ReadByte(), body.ReadByte(), body.ReadByte());
                }
                var result = new PresetLibrary(selected, ReadSlot(), ReadSlot(), ReadSlot());
                if (body.BaseStream.Position != body.BaseStream.Length) return false;
                library = result;
                return true;
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (ArgumentException) { return false; }
        }
    }
}

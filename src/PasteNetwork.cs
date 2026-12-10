using System.IO.Compression;
using System.Text;
using ProtoBuf;

namespace SchematicaPlusBuilder
{
    /// <summary>Client to server: paste this schematic with its minimum corner at (X, Y, Z).</summary>
    [ProtoContract]
    public sealed class PasteRequest
    {
        /// <summary>A vanilla BlockSchematic as JSON, gzip-compressed.</summary>
        [ProtoMember(1)]
        public byte[] SchematicGzip { get; set; } = Array.Empty<byte>();

        [ProtoMember(2)]
        public int X { get; set; }

        [ProtoMember(3)]
        public int Y { get; set; }

        [ProtoMember(4)]
        public int Z { get; set; }

        /// <summary>True keeps world blocks where the schematic has air; false clears the whole schematic box first.</summary>
        [ProtoMember(5)]
        public bool KeepExisting { get; set; }

        public static byte[] Compress(string json)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                gzip.Write(bytes, 0, bytes.Length);
            }

            return output.ToArray();
        }

        public static string Decompress(byte[] data)
        {
            using var input = new MemoryStream(data);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }

    /// <summary>Client to server: revert the last paste.</summary>
    [ProtoContract]
    public sealed class UndoPasteRequest
    {
        // Protobuf needs at least one member to send a non-empty message.
        [ProtoMember(1)]
        public int Steps { get; set; } = 1;
    }
}

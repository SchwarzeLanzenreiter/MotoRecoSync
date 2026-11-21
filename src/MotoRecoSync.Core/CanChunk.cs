using System.Buffers.Binary;
using System.IO.Compression;

namespace MotoRecoSync.Core;

/// <summary>
/// The server's "can" chunk (MotoRecoCloud docs/data-format.md, tools/mrcloud/codec.py): up to 300,000 records of a Pico .dat laid out by
/// CAN id and deflated. <see cref="Decode"/> gives back exactly the 16-byte records (u32 second, u16 mirisecond, u16 id, u8 data[8], little endian).
/// </summary>
public static class CanChunk
{
    public const int RecordSize = 16;
    public const int ChunkRecords = 300_000;
    private const int HeaderSize = 26; // "MRC1" u8 u8 u16 u32 u32 u16 u64
    private const long MaxInflated = 64L * 1024 * 1024;
    private const ulong Mask48 = (1UL << 48) - 1;

    public static byte[] Inflate(ReadOnlySpan<byte> z)
    {
        using var input = new MemoryStream(z.ToArray(), writable: false);
        using var zs = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = zs.Read(buf, 0, buf.Length)) > 0)
        {
            output.Write(buf, 0, n);
            if (output.Length > MaxInflated) throw new InvalidDataException("chunk is too large after inflating");
        }
        return output.ToArray();
    }

    /// <summary>raw (inflated) chunk -> (record number of its first record, the records in file order)</summary>
    public static (uint First, byte[] Records) Decode(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < HeaderSize) throw new InvalidDataException("chunk is too short");
        if (raw[0] != (byte)'M' || raw[1] != (byte)'R' || raw[2] != (byte)'C' || raw[3] != (byte)'1' || raw[4] != 1 || raw[5] != 1)
            throw new InvalidDataException("not a can chunk this tool reads");
        uint first = BinaryPrimitives.ReadUInt32LittleEndian(raw[8..]);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(raw[12..]);
        int nIds = BinaryPrimitives.ReadUInt16LittleEndian(raw[16..]);
        ulong t0 = BinaryPrimitives.ReadUInt64LittleEndian(raw[18..]);
        if (n == 0 || n > ChunkRecords) throw new InvalidDataException("chunk has a bad record count");
        int count = (int)n;

        long expected = HeaderSize + 6L * nIds + 6L * (count - 1) + 2L * count + 8L * count;
        if (raw.Length != expected) throw new InvalidDataException("chunk is inconsistent (size)");

        int pos = HeaderSize;
        var tableCount = new int[nIds];
        var tableOf = new int[65536];
        Array.Fill(tableOf, -1);
        long sum = 0;
        for (int i = 0; i < nIds; i++)
        {
            int id = BinaryPrimitives.ReadUInt16LittleEndian(raw[pos..]);
            uint c = BinaryPrimitives.ReadUInt32LittleEndian(raw[(pos + 2)..]);
            pos += 6;
            if (tableOf[id] != -1 || c > n) throw new InvalidDataException("chunk is inconsistent (id table)");
            tableCount[i] = (int)c;
            tableOf[id] = i;
            sum += c;
        }
        if (sum != count) throw new InvalidDataException("chunk is inconsistent (id counts)");

        int deltaPos = pos;
        int idsPos = deltaPos + 6 * (count - 1);
        int dataPos = idsPos + 2 * count;

        var blockStart = new int[nIds];
        int acc = dataPos;
        for (int i = 0; i < nIds; i++)
        {
            blockStart[i] = acc;
            acc += 8 * tableCount[i];
        }
        var seen = new int[nIds];

        var recs = new byte[count * RecordSize];
        ulong t = t0 & Mask48;
        int planeLen = count - 1;
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                ulong d = 0;
                for (int p = 0; p < 6; p++) d |= (ulong)raw[deltaPos + p * planeLen + (i - 1)] << (8 * p);
                t = (t + d) & Mask48;
            }
            int id = raw[idsPos + i] | (raw[idsPos + count + i] << 8);
            int k = tableOf[id];
            if (k < 0) throw new InvalidDataException("chunk is inconsistent (id not in table)");
            int r = seen[k]++;
            int o = i * RecordSize;
            BinaryPrimitives.WriteUInt32LittleEndian(recs.AsSpan(o), (uint)(t >> 16));
            BinaryPrimitives.WriteUInt16LittleEndian(recs.AsSpan(o + 4), (ushort)(t & 0xFFFF));
            BinaryPrimitives.WriteUInt16LittleEndian(recs.AsSpan(o + 6), (ushort)id);
            int bs = blockStart[k];
            int c = tableCount[k];
            for (int j = 0; j < 8; j++) recs[o + 8 + j] = raw[bs + j * c + r];
        }
        for (int i = 0; i < nIds; i++)
            if (seen[i] != tableCount[i]) throw new InvalidDataException("chunk is inconsistent (id table does not match the id sequence)");
        return (first, recs);
    }
}

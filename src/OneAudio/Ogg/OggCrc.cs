using System.Buffers.Binary;

namespace OneAudio.Ogg;

/// <summary>
/// The Ogg page checksum (RFC 3533 section 6): CRC-32 with polynomial 0x04C11DB7, initial value 0, no bit reflection
/// and no final XOR, computed over the whole page with the checksum field itself set to zero.
/// </summary>
internal static class OggCrc
{
    // Eight tables, one after the other: table k advances the checksum of a byte by k more zero bytes ("slicing by 8"),
    // because a stream of false page headers makes the reader check up to 64 KiB for every one of them.
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint r = i << 24;
            for (int k = 0; k < 8; k++) r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1;
            t[i] = r;
        }
        for (int i = 256; i < t.Length; i++) t[i] = (t[i - 256] << 8) ^ t[t[i - 256] >> 24];
        return t;
    }

    /// <summary>Continues a checksum over <paramref name="data"/>.</summary>
    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        var table = Table;
        while (data.Length >= 8)
        {
            uint a = crc ^ BinaryPrimitives.ReadUInt32BigEndian(data);
            uint b = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
            crc = table[1792 + (a >> 24)] ^ table[1536 + (byte)(a >> 16)] ^ table[1280 + (byte)(a >> 8)] ^ table[1024 + (byte)a]
                ^ table[768 + (b >> 24)] ^ table[512 + (byte)(b >> 16)] ^ table[256 + (byte)(b >> 8)] ^ table[(byte)b];
            data = data[8..];
        }
        foreach (byte b in data) crc = (crc << 8) ^ table[(byte)(crc >> 24) ^ b];
        return crc;
    }
}

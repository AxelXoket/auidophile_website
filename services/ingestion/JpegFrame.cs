using System.Buffers.Binary;

namespace Catalog.Ingestion;

// Check the frame before ranking or storing a file. Review also decodes all pixels.
internal static class JpegFrame
{
    public static bool Matches(ReadOnlySpan<byte> bytes, int width, int height)
    {
        if (bytes.Length is < 4 or > PhotoLibrary.MaximumBytes || bytes[0] != 255 || bytes[1] != 216)
            return false;
        var frame = false;
        var scan = false;
        int payload = 0;
        // Each MCU spans at most 32 by 32 pixels and needs at least one Huffman bit.
        long minimumBits = ((width + 31L) / 32) * ((height + 31L) / 32);
        var quantized = false;
        int pos = 2;
        while (pos < bytes.Length)
        {
            if (bytes[pos++] != 255) return false;
            while (pos < bytes.Length && bytes[pos] == 255) pos++;
            if (pos == bytes.Length) return false;
            var marker = bytes[pos++];
            if (marker == 217) return scan && pos == bytes.Length && 8L * payload >= minimumBits;
            if (marker is 0 or >= 208 and <= 216 || pos + 2 > bytes.Length) return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[pos..]);
            if (length < 2 || pos + length > bytes.Length) return false;
            var data = bytes.Slice(pos + 2, length - 2);
            pos += length;

            if (marker == 225 && data.StartsWith("Exif\0\0"u8) && !Upright(data[6..])) return false;
            if (marker == 219) quantized = data.Length >= 65;
            if (marker is >= 192 and <= 207 and not 196)
            {
                if (frame || marker is not (192 or 193 or 194) || data.Length < 9 || data[0] != 8 ||
                    data.Length != 6 + 3 * data[5] || BinaryPrimitives.ReadUInt16BigEndian(data[1..]) != height ||
                    BinaryPrimitives.ReadUInt16BigEndian(data[3..]) != width) return false;
                frame = true;
            }
            if (marker != 218) continue;
            if (!frame || !quantized || data.Length < 6 || data.Length != 4 + 2 * data[0]) return false;
            scan = true;
            var start = pos;
            while (pos + 1 < bytes.Length)
            {
                if (bytes[pos] != 255) pos++;
                else if (bytes[pos + 1] is 0 or >= 208 and <= 215) pos += 2;
                else break;
            }
            if (pos == start) return false;
            payload += pos - start;
        }
        return false;
    }

    // Do not strip EXIF from an image that relies on it for its displayed orientation.
    private static bool Upright(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8) return false;
        var little = tiff.StartsWith("II"u8);
        if (!little && !tiff.StartsWith("MM"u8)) return false;
        int Short(ReadOnlySpan<byte> value) => little ? BinaryPrimitives.ReadUInt16LittleEndian(value)
            : BinaryPrimitives.ReadUInt16BigEndian(value);
        uint Long(ReadOnlySpan<byte> value) => little ? BinaryPrimitives.ReadUInt32LittleEndian(value)
            : BinaryPrimitives.ReadUInt32BigEndian(value);
        var offset = Long(tiff[4..]);
        if (Short(tiff[2..]) != 42 || offset < 8 || offset > tiff.Length - 2) return false;
        var directory = tiff[(int)offset..];
        var count = Short(directory);
        if (directory.Length < 2 + count * 12 + 4) return false;
        for (int i = 0; i < count; i++)
        {
            var field = directory[(2 + i * 12)..];
            var tag = Short(field);
            if (tag == 34853 || tag == 274 &&
                (Short(field[2..]) != 3 || Long(field[4..]) != 1 || Short(field[8..]) != 1)) return false;
        }
        return true;
    }
}

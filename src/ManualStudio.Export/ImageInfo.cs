using System.Buffers.Binary;

namespace ManualStudio.Export;

/// <summary>Reads display pixel dimensions from PNG, JPEG, GIF and BMP headers, respecting JPEG EXIF orientation.</summary>
public static class ImageInfo
{
    public static (int Width, int Height)? TryRead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var probe = new byte[Math.Min(stream.Length, 32)];
            if (probe.Length < 4)
                return null;
            stream.ReadExactly(probe);
            if (probe[0] == 0xFF && probe[1] == 0xD8)
                return ReadJpegStream(stream);
            return TryRead(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static (int Width, int Height)? TryRead(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return Valid(BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));

        if (data.Length >= 10 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F')
            return Valid(BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]));

        if (data.Length >= 26 && data[0] == 'B' && data[1] == 'M')
        {
            var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(data[14..]);
            if (dibSize == 12)
                return Valid(BinaryPrimitives.ReadUInt16LittleEndian(data[18..]), BinaryPrimitives.ReadUInt16LittleEndian(data[20..]));
            var width = BinaryPrimitives.ReadInt32LittleEndian(data[18..]);
            var height = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
            var absHeight = height == int.MinValue ? 0 : Math.Abs(height);
            return Valid(width, absHeight);
        }

        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
            return ReadJpeg(data);

        return null;
    }

    /// <summary>Returns the EXIF Orientation tag (1..8) of a JPEG payload, or 1 when absent/unreadable.</summary>
    public static int ReadJpegExifOrientation(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return 1;
        var i = 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF)
                return 1;
            var marker = data[i + 1];
            if (marker == 0xFF)
            {
                i++;
                continue;
            }
            if (marker is 0xD9 or 0xDA)
                return 1;
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                i += 2;
                continue;
            }
            if (i + 4 > data.Length)
                return 1;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            if (length < 2)
                return 1;
            var payloadStart = i + 4;
            var payloadLength = Math.Min(length - 2, data.Length - payloadStart);
            if (marker == 0xE1 && payloadLength >= 14)
            {
                var orientation = ParseExifOrientation(data.Slice(payloadStart, payloadLength));
                if (orientation is >= 1 and <= 8)
                    return orientation;
            }
            i += 2 + length;
        }
        return 1;
    }

    internal static bool SwapsAxes(int orientation) => orientation is 5 or 6 or 7 or 8;

    private static (int Width, int Height)? Valid(int width, int height) =>
        width > 0 && height > 0 ? (width, height) : null;

    private static (int, int)? ApplyOrientation(int width, int height, int orientation) =>
        SwapsAxes(orientation) ? Valid(height, width) : Valid(width, height);

    private static (int, int)? ReadJpeg(ReadOnlySpan<byte> data)
    {
        var orientation = 1;
        var i = 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF)
                return null;
            var marker = data[i + 1];
            if (marker == 0xFF)
            {
                i++;
                continue;
            }
            if (marker is 0xD9 or 0xDA)
                return null;
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                i += 2;
                continue;
            }
            if (i + 4 > data.Length)
                return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            if (length < 2)
                return null;
            if (marker == 0xE1 && orientation == 1 && i + 4 < data.Length)
            {
                var available = Math.Min(length - 2, data.Length - (i + 4));
                var parsed = ParseExifOrientation(data.Slice(i + 4, available));
                if (parsed is >= 1 and <= 8)
                    orientation = parsed;
            }
            // SOF0..SOF15 carry the frame size; C4 (DHT), C8 (JPG) and CC (DAC) are not frames.
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                return i + 9 <= data.Length
                    ? ApplyOrientation(BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]),
                        BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]), orientation)
                    : null;
            i += 2 + length;
        }
        return null;
    }

    /// <summary>Walks JPEG segments directly over the stream so large EXIF/ICC profiles (&gt; 64 KB) still locate SOF and EXIF orientation.</summary>
    private static (int, int)? ReadJpegStream(Stream stream)
    {
        stream.Position = 2;
        var orientation = 1;
        Span<byte> lenBytes = stackalloc byte[2];
        Span<byte> sof = stackalloc byte[7];
        while (stream.Position < stream.Length)
        {
            var b = stream.ReadByte();
            if (b != 0xFF)
                return null;
            int marker;
            do { marker = stream.ReadByte(); } while (marker == 0xFF);
            if (marker < 0 || marker == 0xD9 || marker == 0xDA)
                return null;
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
                continue;
            if (stream.ReadAtLeast(lenBytes, 2, throwOnEndOfStream: false) < 2)
                return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(lenBytes);
            if (length < 2)
                return null;
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (stream.ReadAtLeast(sof, 7, throwOnEndOfStream: false) < 7)
                    return null;
                return ApplyOrientation(BinaryPrimitives.ReadUInt16BigEndian(sof[3..]),
                    BinaryPrimitives.ReadUInt16BigEndian(sof[1..]), orientation);
            }
            var skip = length - 2;
            if (stream.Position + skip > stream.Length)
                return null;
            if (marker == 0xE1 && orientation == 1 && skip >= 14)
            {
                var segmentEnd = stream.Position + skip;
                var toRead = Math.Min(skip, 65_536);
                var app1 = new byte[toRead];
                var read = stream.ReadAtLeast(app1, toRead, throwOnEndOfStream: false);
                var parsed = ParseExifOrientation(app1.AsSpan(0, read));
                if (parsed is >= 1 and <= 8)
                    orientation = parsed;
                stream.Position = segmentEnd;
            }
            else
            {
                stream.Position += skip;
            }
        }
        return null;
    }

    /// <summary>Parses EXIF TIFF IFD0 tag 0x0112 (Orientation) from an APP1 payload.</summary>
    private static int ParseExifOrientation(ReadOnlySpan<byte> app1)
    {
        if (app1.Length < 14 || !app1[..6].SequenceEqual("Exif\0\0"u8))
            return 0;
        var tiff = app1[6..];
        if (tiff.Length < 8)
            return 0;
        var littleEndian = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
        var bigEndian = tiff[0] == (byte)'M' && tiff[1] == (byte)'M';
        if (!littleEndian && !bigEndian)
            return 0;

        static ushort ReadU16(ReadOnlySpan<byte> buf, int offset, bool le) => le
            ? BinaryPrimitives.ReadUInt16LittleEndian(buf[offset..])
            : BinaryPrimitives.ReadUInt16BigEndian(buf[offset..]);
        static uint ReadU32(ReadOnlySpan<byte> buf, int offset, bool le) => le
            ? BinaryPrimitives.ReadUInt32LittleEndian(buf[offset..])
            : BinaryPrimitives.ReadUInt32BigEndian(buf[offset..]);

        if (ReadU16(tiff, 2, littleEndian) != 42)
            return 0;
        var ifdOffset = ReadU32(tiff, 4, littleEndian);
        if (ifdOffset > (uint)(tiff.Length - 2))
            return 0;
        var pos = (int)ifdOffset;
        var entries = ReadU16(tiff, pos, littleEndian);
        pos += 2;
        for (var i = 0; i < entries; i++)
        {
            var entry = pos + i * 12;
            if (entry + 12 > tiff.Length)
                break;
            var tag = ReadU16(tiff, entry, littleEndian);
            if (tag != 0x0112)
                continue;
            var type = ReadU16(tiff, entry + 2, littleEndian);
            var count = ReadU32(tiff, entry + 4, littleEndian);
            if (type == 3 && count >= 1)
                return ReadU16(tiff, entry + 8, littleEndian);
            return 0;
        }
        return 0;
    }
}

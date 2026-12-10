using System.Buffers.Binary;
using SkiaSharp;

namespace ManualStudio.Export;

/// <summary>
/// Normalizes uploaded images so EXIF orientation is baked into pixel order and private EXIF/XMP/IPTC/comment metadata
/// (GPS, camera serials, timestamps) is stripped before storage or export.
/// </summary>
public static class ImageNormalizer
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Decodes an image file and rotates/flips pixels according to its EXIF orientation so coordinates always match
    /// upright display (consistent with OpenCV / PaddleOCR).
    /// </summary>
    public static SKBitmap? DecodeOriented(string path)
    {
        if (!File.Exists(path))
            return null;
        return DecodeOriented(File.ReadAllBytes(path));
    }

    /// <summary>Decodes image bytes into an upright <see cref="SKBitmap"/> applying any EXIF orientation transform.</summary>
    public static SKBitmap? DecodeOriented(byte[] data) => Decode(data, forStorage: false);

    /// <summary>
    /// Storage decoding, whose re-encoded result replaces the original bytes, keeps the embedded colour profile so a
    /// non-sRGB photo does not shift colour; display decoding works in the untagged legacy colour space as before.
    /// </summary>
    private static SKBitmap? Decode(byte[] data, bool forStorage)
    {
        using var skData = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(skData);
        if (codec is null)
            return SKBitmap.Decode(data);
        var origin = codec.EncodedOrigin;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul,
            forStorage ? codec.Info.ColorSpace : null);
        var raw = new SKBitmap(info);
        if (codec.GetPixels(raw.Info, raw.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            raw.Dispose();
            return SKBitmap.Decode(data);
        }
        if (origin == SKEncodedOrigin.TopLeft)
            return raw;
        try
        {
            return ApplyOrigin(raw, origin);
        }
        finally
        {
            raw.Dispose();
        }
    }

    /// <summary>
    /// Prepares image bytes for asset storage:
    /// <list type="bullet">
    /// <item>Rotated/mirrored JPEGs are decoded, uprighted, and re-encoded as clean EXIF-free JPEGs.</item>
    /// <item>Upright JPEGs carrying APP1 (EXIF/XMP), APP13 (IPTC) or COM segments have those segments stripped losslessly.</item>
    /// <item>PNGs carrying an <c>eXIf</c> chunk have that chunk stripped losslessly without re-encoding pixels.</item>
    /// <item>Clean images are returned unchanged.</item>
    /// </list>
    /// </summary>
    public static byte[] NormalizeForStorage(byte[] data, string extension)
    {
        if (data.Length < 4)
            return data;

        if (data[0] == 0xFF && data[1] == 0xD8)
            return NormalizeJpeg(data);

        if (data.Length >= 24 && data.AsSpan(0, 8).SequenceEqual(PngSignature))
            return StripPngExifChunk(data);

        return data;
    }

    private static byte[] NormalizeJpeg(byte[] data)
    {
        var orientation = ImageInfo.ReadJpegExifOrientation(data);
        if (orientation is >= 2 and <= 8)
        {
            using var oriented = Decode(data, forStorage: true);
            if (oriented is not null)
            {
                using var image = SKImage.FromBitmap(oriented);
                using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 92);
                if (encoded is not null)
                    return encoded.ToArray();
            }
        }
        return StripJpegMetadataSegments(data);
    }

    /// <summary>Losslessly removes APP1 (EXIF/XMP), APP13 (IPTC/Photoshop) and COM segments from a JPEG stream.</summary>
    internal static byte[] StripJpegMetadataSegments(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return data;

        var hasRemovable = false;
        var scan = 2;
        while (scan + 1 < data.Length)
        {
            if (data[scan] != 0xFF)
                return data;
            var markerPos = scan + 1;
            while (markerPos < data.Length && data[markerPos] == 0xFF)
                markerPos++;
            if (markerPos >= data.Length)
                return data;
            var marker = data[markerPos];
            if (marker is 0xD9 or 0xDA)
                break;
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                scan = markerPos + 1;
                continue;
            }
            if (markerPos + 2 >= data.Length)
                return data;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(markerPos + 1, 2));
            if (length < 2 || markerPos + 1 + length > data.Length)
                return data;
            if (IsRemovableJpegMetadata(marker))
                hasRemovable = true;
            scan = markerPos + 1 + length;
        }

        if (!hasRemovable)
            return data;

        using var output = new MemoryStream(data.Length);
        output.Write(data, 0, 2); // SOI
        var pos = 2;
        while (pos + 1 < data.Length)
        {
            if (data[pos] != 0xFF)
            {
                output.Write(data, pos, data.Length - pos);
                break;
            }
            var markerPos = pos + 1;
            while (markerPos < data.Length && data[markerPos] == 0xFF)
                markerPos++;
            if (markerPos >= data.Length)
            {
                output.Write(data, pos, data.Length - pos);
                break;
            }
            var marker = data[markerPos];
            if (marker is 0xD9 or 0xDA)
            {
                output.Write(data, pos, data.Length - pos);
                break;
            }
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                output.Write(data, pos, markerPos + 1 - pos);
                pos = markerPos + 1;
                continue;
            }
            if (markerPos + 2 >= data.Length)
            {
                output.Write(data, pos, data.Length - pos);
                break;
            }
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(markerPos + 1, 2));
            var next = markerPos + 1 + length;
            if (length < 2 || next > data.Length)
                return data;
            if (!IsRemovableJpegMetadata(marker))
                output.Write(data, pos, next - pos);
            pos = next;
        }
        return output.ToArray();
    }

    private static bool IsRemovableJpegMetadata(byte marker) => marker is 0xE1 or 0xED or 0xFE;

    /// <summary>Losslessly removes any PNG <c>eXIf</c> chunk while keeping pixel chunks byte-identical.</summary>
    internal static byte[] StripPngExifChunk(byte[] data)
    {
        if (data.Length < 20 || !data.AsSpan(0, 8).SequenceEqual(PngSignature))
            return data;

        var hasExif = false;
        var pos = 8;
        while (pos + 12 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            var chunkEnd = (long)pos + 12 + length;
            if (chunkEnd > data.Length)
                return data; // Not a full standard PNG stream (e.g. minimal header fixture); keep unchanged.
            if (data.AsSpan(pos + 4, 4).SequenceEqual("eXIf"u8))
                hasExif = true;
            pos = (int)chunkEnd;
        }
        if (!hasExif)
            return data;

        using var output = new MemoryStream(data.Length);
        output.Write(data, 0, 8);
        pos = 8;
        while (pos + 12 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            var total = checked((int)(12L + length));
            if (!data.AsSpan(pos + 4, 4).SequenceEqual("eXIf"u8))
                output.Write(data, pos, total);
            pos += total;
        }
        if (pos < data.Length)
            output.Write(data, pos, data.Length - pos);
        return output.ToArray();
    }

    private static SKBitmap ApplyOrigin(SKBitmap source, SKEncodedOrigin origin)
    {
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var width = swap ? source.Height : source.Width;
        var height = swap ? source.Width : source.Height;
        var target = new SKBitmap(new SKImageInfo(width, height, source.ColorType, source.AlphaType, source.ColorSpace));
        using var canvas = new SKCanvas(target);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1);
                canvas.Translate(-width, 0);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, width / 2f, height / 2f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1);
                canvas.Translate(0, -height);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(width, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(width, height);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, height);
                canvas.RotateDegrees(270);
                break;
        }
        canvas.DrawBitmap(source, 0, 0);
        canvas.Flush();
        return target;
    }
}

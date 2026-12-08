using ManualStudio.Core.Content;
using SkiaSharp;

namespace ManualStudio.Capture;

/// <summary>
/// A coarse grid of a screenshot: brightness and contrast of each cell. Two captures of the same HMI screen differ only in a
/// few cells (counters, clock, lamps), while two different screens differ in many, even when they share a layout and differ
/// only in their texts (contrast changes where text is). Screens can so be told apart without running OCR.
/// </summary>
public sealed class ImageSignature
{
    public const int Columns = 40;
    public const int Rows = 24;
    private const int Samples = 4;
    private const double MeanTolerance = 12;
    private const double ContrastTolerance = 8;

    private readonly double[] _mean;
    private readonly double[] _contrast;

    private ImageSignature(double[] mean, double[] contrast, int width, int height)
    {
        _mean = mean;
        _contrast = contrast;
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }

    public static ImageSignature Of(byte[] image)
    {
        using var bitmap = SKBitmap.Decode(image) ?? throw new InvalidDataException("无法解码图片。");
        const int width = Columns * Samples, height = Rows * Samples;
        using var small = bitmap.Resize(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidDataException("无法缩放图片。");
        var mean = new double[Columns * Rows];
        var contrast = new double[Columns * Rows];
        var values = new double[Samples * Samples];
        for (var row = 0; row < Rows; row++)
            for (var column = 0; column < Columns; column++)
            {
                for (var y = 0; y < Samples; y++)
                    for (var x = 0; x < Samples; x++)
                    {
                        var c = small.GetPixel(column * Samples + x, row * Samples + y);
                        values[y * Samples + x] = (c.Red * 299 + c.Green * 587 + c.Blue * 114) / 1000.0;
                    }
                var average = values.Average();
                mean[row * Columns + column] = average;
                contrast[row * Columns + column] = Math.Sqrt(values.Sum(v => (v - average) * (v - average)) / values.Length);
            }
        return new ImageSignature(mean, contrast, bitmap.Width, bitmap.Height);
    }

    /// <summary>Share of cells that differ noticeably (0 = identical, 1 = completely different).</summary>
    public double DifferenceTo(ImageSignature other)
    {
        if (Math.Abs((long)Width * other.Height - (long)other.Width * Height) > Math.Max(Width, other.Width) * 2L)
            return 1;
        var changed = 0;
        for (var i = 0; i < _mean.Length; i++)
            if (Math.Abs(_mean[i] - other._mean[i]) > MeanTolerance || Math.Abs(_contrast[i] - other._contrast[i]) > ContrastTolerance)
                changed++;
        return changed / (double)_mean.Length;
    }
}

public static class Images
{
    /// <summary>Cuts a region out of an image (clamped to the image) and returns it as PNG.</summary>
    public static byte[] Crop(byte[] image, PixelBox area)
    {
        using var bitmap = SKBitmap.Decode(image) ?? throw new InvalidDataException("无法解码图片。");
        var rect = SKRectI.Intersect(new SKRectI(area.X, area.Y, area.X + area.Width, area.Y + area.Height), new SKRectI(0, 0, bitmap.Width, bitmap.Height));
        if (rect.Width <= 0 || rect.Height <= 0)
            throw new InvalidOperationException($"画面区域 {area.X},{area.Y},{area.Width}×{area.Height} 不在窗口内（窗口为 {bitmap.Width}×{bitmap.Height}）。");
        using var cropped = new SKBitmap(rect.Width, rect.Height);
        if (!bitmap.ExtractSubset(cropped, rect))
            throw new InvalidOperationException($"无法裁剪画面区域（{rect.Width}×{rect.Height}）。");
        return Encode(cropped);
    }

    public static byte[] Encode(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("无法编码 PNG 图片。");
        return data.ToArray();
    }

    public static (int Width, int Height) SizeOf(byte[] image)
    {
        using var stream = new SKMemoryStream(image);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("无法解码图片。");
        return (codec.Info.Width, codec.Info.Height);
    }
}

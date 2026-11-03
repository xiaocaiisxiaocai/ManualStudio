using ManualStudio.Core.Content;
using SkiaSharp;

namespace ManualStudio.Export;

/// <summary>Draws numbered markers on a screenshot so readers can match the element table to the screen.</summary>
public static class CalloutRenderer
{
    /// <summary>
    /// Writes a PNG with a red numbered circle at the top-left of each box. Numbers follow the element order (1-based).
    /// </summary>
    public static void Render(string imagePath, IReadOnlyList<(int Number, PixelBox Box)> callouts, string outputPath)
    {
        using var source = SKBitmap.Decode(imagePath) ?? throw new InvalidOperationException($"无法读取图片：{imagePath}");
        using var surface = SKSurface.Create(new SKImageInfo(source.Width, source.Height));
        var canvas = surface.Canvas;
        canvas.DrawBitmap(source, 0, 0);

        var radius = Math.Clamp(Math.Min(source.Width, source.Height) / 40f, 8f, 18f);
        using var fill = new SKPaint { Color = new SKColor(0xD3, 0x2F, 0x2F), IsAntialias = true };
        using var outline = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
        using var font = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold), radius * 1.15f);
        using var text = new SKPaint { Color = SKColors.White, IsAntialias = true };

        foreach (var (number, box) in callouts)
        {
            // Sit on the box's top-left corner, kept inside the image.
            var cx = Math.Clamp(box.X, radius + 1, source.Width - radius - 1);
            var cy = Math.Clamp(box.Y, radius + 1, source.Height - radius - 1);
            canvas.DrawCircle(cx, cy, radius, fill);
            canvas.DrawCircle(cx, cy, radius, outline);
            var label = number.ToString();
            var width = font.MeasureText(label);
            font.GetFontMetrics(out var metrics);
            canvas.DrawText(label, cx - width / 2, cy - (metrics.Ascent + metrics.Descent) / 2, font, text);
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        using var stream = File.Create(outputPath);
        data.SaveTo(stream);
    }
}

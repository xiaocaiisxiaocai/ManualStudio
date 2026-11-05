using ManualStudio.Core.Content;
using OpenCvSharp;

namespace ManualStudio.Ocr;

/// <summary>Control boundaries are independent of the number of OCR text lines inside each control.</summary>
public static class HmiRegionSegmenter
{
    public static IReadOnlyList<PixelBox> FindRegions(Mat source)
    {
        if (source.Empty()) return [];
        using var gray = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.MeanStdDev(gray, out _, out var deviation);
        if (deviation.Val0 < 2) return [];
        if (source.Width >= source.Height * 2 && source.Height >= 12)
        {
            var cuts = AccentRails(source);
            if (cuts.Count == 0) cuts = VerticalBorders(gray);
            if (cuts.Count > 0)
            {
                var edges = new[] { 0 }.Concat(cuts).Append(source.Width).ToArray();
                return edges.Zip(edges.Skip(1), (a, b) => new PixelBox(a, 0, b - a, source.Height)).ToList();
            }
        }

        // Enclosing rectangular controls in other layouts; do not dilate letters into arbitrary chunks.
        using var edgesImage = new Mat();
        Cv2.Canny(gray, edgesImage, 40, 120);
        Cv2.FindContours(edgesImage, out var contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        var candidates = new List<Rect>();
        foreach (var contour in contours)
        {
            var polygon = Cv2.ApproxPolyDP(contour, Cv2.ArcLength(contour, true) * 0.025, true);
            if (polygon.Length != 4 || !Cv2.IsContourConvex(polygon)) continue;
            var r = Cv2.BoundingRect(polygon);
            if (r.Width < 20 || r.Height < 12 || r.Width * (double)r.Height < 300) continue;
            if (r.Width * (double)r.Height > source.Width * (double)source.Height * 0.9) continue;
            if (Math.Abs(Cv2.ContourArea(polygon)) < r.Width * (double)r.Height * 0.75) continue;
            candidates.Add(r);
        }
        var accepted = new List<Rect>();
        foreach (var r in candidates.OrderByDescending(r => r.Width * (long)r.Height))
        {
            if (accepted.Any(a => a.X <= r.X + 2 && a.Y <= r.Y + 2 && a.Right >= r.Right - 2 && a.Bottom >= r.Bottom - 2)) continue;
            accepted.Add(r);
            if (accepted.Count >= 128) break;
        }
        if (accepted.Count == 0) return [new PixelBox(0, 0, source.Width, source.Height)];
        return accepted.OrderBy(r => r.Y).ThenBy(r => r.X).Select(r => new PixelBox(r.X, r.Y, r.Width, r.Height)).ToList();
    }

    private static List<int> AccentRails(Mat source)
    {
        // Red/pink rails in the supplied HMI skin. No fixed count or screen coordinates.
        using var hsv = new Mat();
        Cv2.CvtColor(source, hsv, ColorConversionCodes.BGR2HSV);
        using var low = new Mat();
        using var high = new Mat();
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 70, 100), new Scalar(12, 255, 255), low);
        Cv2.InRange(hsv, new Scalar(168, 70, 100), new Scalar(179, 255, 255), high);
        Cv2.BitwiseOr(low, high, mask);
        return ValidateCuts(Runs(SustainedColumns(mask)).Where(r => r.End - r.Start + 1 <= Math.Max(8, source.Height / 3))
            .Select(r => r.Start), source.Width, source.Height);
    }

    private static List<int> VerticalBorders(Mat gray)
    {
        using var gradient = new Mat();
        using var absolute = new Mat();
        using var mask = new Mat();
        Cv2.Sobel(gray, gradient, MatType.CV_16S, 1, 0);
        Cv2.ConvertScaleAbs(gradient, absolute);
        Cv2.Threshold(absolute, mask, 100, 255, ThresholdTypes.Binary);
        var grouped = new List<int>();
        foreach (var run in Runs(SustainedColumns(mask)))
        {
            var x = (run.Start + run.End) / 2;
            if (grouped.Count > 0 && x - grouped[^1] <= Math.Max(6, gray.Height / 5)) continue;
            grouped.Add(x);
        }
        return ValidateCuts(grouped, gray.Width, gray.Height);
    }

    private static List<int> SustainedColumns(Mat mask)
    {
        var margin = Math.Max(2, mask.Height / 12);
        var columns = new List<int>();
        for (var x = 0; x < mask.Width; x++)
        {
            var count = 0;
            for (var y = margin; y < mask.Height - margin; y++)
                if (mask.At<byte>(y, x) != 0) count++;
            if (count >= (mask.Height - 2 * margin) * 0.72) columns.Add(x);
        }
        return columns;
    }

    private static List<(int Start, int End)> Runs(IReadOnlyList<int> columns)
    {
        var result = new List<(int, int)>();
        foreach (var x in columns)
        {
            if (result.Count > 0 && x == result[^1].Item2 + 1) result[^1] = (result[^1].Item1, x);
            else result.Add((x, x));
        }
        return result;
    }

    private static List<int> ValidateCuts(IEnumerable<int> candidates, int width, int height)
    {
        var minimumWidth = Math.Max(16, height / 2);
        var result = new List<int>();
        foreach (var x in candidates.Order())
        {
            if (x < minimumWidth || width - x < minimumWidth) continue;
            if (result.Count > 0 && x - result[^1] < minimumWidth) continue;
            result.Add(x);
        }
        return result;
    }
}

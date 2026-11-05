using ManualStudio.Core.Content;
using ManualStudio.Language;

namespace ManualStudio.Ocr;

/// <summary>
/// One detection with the transform of the image variant it came from (uniform scale plus a crop offset),
/// so boxes can be mapped back to the original image.
/// </summary>
public sealed record OcrDetection(OcrText Text, double Scale, int OffsetX = 0, int OffsetY = 0);

/// <summary>
/// Merges OCR results from several preprocessed variants of the same image (original, upscaled, contrast enhanced).
/// Boxes are mapped back to the original image coordinates first; detections of the same physical text (similar
/// normalised text in the same region) keep the best score and the longest reading.
/// </summary>
public static class OcrResultMerger
{
    public static IReadOnlyList<OcrText> Merge(IEnumerable<OcrDetection> detections)
    {
        var candidates = detections
            .Select(d => d.Text with
            {
                // Map boxes back to original-image coordinates (undo the variant scale, then add the crop offset).
                Box = new PixelBox(
                    (int)Math.Round(d.Text.Box.X / d.Scale) + d.OffsetX,
                    (int)Math.Round(d.Text.Box.Y / d.Scale) + d.OffsetY,
                    (int)Math.Max(1, Math.Round(d.Text.Box.Width / d.Scale)),
                    (int)Math.Max(1, Math.Round(d.Text.Box.Height / d.Scale))),
            })
            .Where(t => t.Text.Trim().Length > 0)
            .OrderBy(t => t.Box.Y).ThenBy(t => t.Box.X)
            .ToList();

        var accepted = new List<OcrText>();
        foreach (var candidate in candidates)
        {
            var index = accepted.FindIndex(a => SameText(a, candidate) && SameRegion(a, candidate));
            if (index < 0)
            {
                accepted.Add(candidate);
                continue;
            }
            var existing = accepted[index];
            accepted[index] = Better(existing, candidate);
        }
        return accepted.OrderBy(t => t.Box.Y).ThenBy(t => t.Box.X).ToList();
    }

    private static OcrText Better(OcrText left, OcrText right) =>
        right.Text.Length > left.Text.Length ? right
            : right.Text.Length == left.Text.Length && right.Score > left.Score ? right
            : left;

    /// <summary>Same physical region: vertical centres close and horizontal ranges overlapping.</summary>
    private static bool SameRegion(OcrText left, OcrText right)
    {
        var leftCenterY = left.Box.Y + left.Box.Height / 2.0;
        var rightCenterY = right.Box.Y + right.Box.Height / 2.0;
        if (Math.Abs(leftCenterY - rightCenterY) > Math.Max(left.Box.Height, right.Box.Height) * 0.6)
            return false;
        var leftEnd = left.Box.X + left.Box.Width;
        var rightStart = right.Box.X;
        var rightEnd = right.Box.X + right.Box.Width;
        return Math.Min(leftEnd, rightEnd) - Math.Max(left.Box.X, rightStart)
            > -Math.Max(left.Box.Width, right.Box.Width) * 0.5;
    }

    private static bool SameText(OcrText left, OcrText right)
    {
        var a = TextMatching.Normalize(left.Text);
        var b = TextMatching.Normalize(right.Text);
        if (a.Length == 0 || b.Length == 0) return false;
        return a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal);
    }
}

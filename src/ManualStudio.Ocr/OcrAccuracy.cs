using ManualStudio.Core.Content;
using ManualStudio.Language;

namespace ManualStudio.Ocr;

/// <summary>One aligned line of the accuracy report.</summary>
public sealed record OcrAccuracyLine(string Status, string Expected, string Recognized, double Similarity)
{
    public string Display => Status switch
    {
        "match" => $"✓ {Expected}",
        "partial" => $"≈ 相似度 {Similarity:P0}　期望：{Expected}　识别：{Recognized}",
        "miss" => $"✗ 漏识：{Expected}",
        "extra" => $"+ 误识：{Recognized}",
        _ => Expected,
    };
}

/// <summary>The whole picture: how well the current OCR engine reads this image against the expected text.</summary>
public sealed record OcrAccuracyReport(
    int ExpectedLines,
    int RecognizedLines,
    int Matched,
    int Partial,
    int Missed,
    int Extra,
    double CharacterAccuracy,
    double AverageConfidence,
    IReadOnlyList<OcrAccuracyLine> Lines)
{
    public string Headline =>
        $"字符准确率 {CharacterAccuracy:P1}　行对齐：完全匹配 {Matched} / 部分 {Partial} / 漏识 {Missed} / 误识 {Extra}"
        + $"　平均置信度 {AverageConfidence:P0}";
}

/// <summary>
/// Measures how accurately the current OCR engine reads an image against a human-typed expectation. Line order is
/// aligned by longest common subsequence on normalised text, so reading order differences do not count as errors.
/// </summary>
public static class OcrAccuracy
{
    public static OcrAccuracyReport Evaluate(IReadOnlyList<string> expectedLines, IReadOnlyList<OcrText> recognized)
    {
        var expected = expectedLines
            .Select(l => l.Replace('\r', ' ').Replace('\n', ' ').Trim())
            .Where(l => l.Length > 0).ToList();
        var recognizedLines = recognized
            .OrderBy(t => t.Box.Y).ThenBy(t => t.Box.X)
            .Select(t => t.Text.Replace('\n', ' ').Trim())
            .Where(t => t.Length > 0).ToList();

        // Align on normalised keys: full-width folding and whitespace removal, same as the HMI label matching.
        var expectedKeys = expected.Select(TextMatching.Normalize).ToList();
        var recognizedKeys = recognizedLines.Select(TextMatching.Normalize).ToList();

        var alignment = Align(expectedKeys, recognizedKeys);
        var lines = new List<OcrAccuracyLine>();
        var totalDistance = 0;
        var totalExpectedChars = 0;
        int matched = 0, partial = 0, missed = 0, extra = 0;
        double confidenceSum = 0;
        var confidenceCount = 0;
        var confidenceByLine = recognized
            .Where(t => t.Text.Trim().Length > 0)
            .Select(t => t.Score).ToList();

        foreach (var (expectedIndex, recognizedIndex) in alignment)
        {
            if (expectedIndex < 0)
            {
                // Recognised text outside the expectation (values, statuses, other labels on the screen) is
                // reported as extra lines but does not punish character accuracy: the expectation simply
                // did not ask for it.
                extra++;
                lines.Add(new OcrAccuracyLine("extra", "", recognizedLines[recognizedIndex], 0));
                continue;
            }
            if (recognizedIndex < 0)
            {
                // An expected line the engine never produced: the full line counts as deleted.
                var text = expected[expectedIndex];
                missed++;
                totalDistance += text.Length;
                totalExpectedChars += text.Length;
                lines.Add(new OcrAccuracyLine("miss", text, "", 0));
                continue;
            }
            var expectedText = expected[expectedIndex];
            var recognizedText = recognizedLines[recognizedIndex];
            var distance = Levenshtein(TextMatching.Normalize(expectedText), TextMatching.Normalize(recognizedText));
            var maxLength = Math.Max(expectedText.Length, 1);
            var similarity = 1.0 - (double)distance / maxLength;
            totalDistance += distance;
            totalExpectedChars += expectedText.Length;
            if (distance == 0)
            {
                matched++;
                lines.Add(new OcrAccuracyLine("match", expectedText, recognizedText, 1));
            }
            else
            {
                partial++;
                lines.Add(new OcrAccuracyLine("partial", expectedText, recognizedText, similarity));
            }
        }

        var characterAccuracy = totalExpectedChars == 0
            ? (expected.Count == 0 && recognizedLines.Count == 0 ? 1.0 : 0.0)
            : 1.0 - (double)totalDistance / totalExpectedChars;
        if (confidenceByLine.Count > 0)
        {
            confidenceSum = confidenceByLine.Sum();
            confidenceCount = confidenceByLine.Count;
        }

        return new OcrAccuracyReport(expected.Count, recognizedLines.Count, matched, partial, missed, extra,
            Math.Clamp(characterAccuracy, 0, 1),
            confidenceCount == 0 ? 0 : confidenceSum / confidenceCount,
            lines);
    }

    /// <summary>
    /// Longest-common-subsequence alignment of the two line lists; pairs are (expectedIndex, recognizedIndex), and -1
    /// marks an unmatched line on the respective side. Lines count as the same when equal or similar enough (≤50%
    /// edit distance), so a misread character still aligns as a partial match instead of miss+extra.
    /// </summary>
    public static IReadOnlyList<(int Expected, int Recognized)> Align(IReadOnlyList<string> expected,
        IReadOnlyList<string> recognized)
    {
        bool Same(string a, string b) =>
            a.Length > 0 && b.Length > 0 && Levenshtein(a, b) <= Math.Max(a.Length, b.Length) * 0.5;

        var table = new int[expected.Count + 1, recognized.Count + 1];
        for (var i = expected.Count - 1; i >= 0; i--)
            for (var j = recognized.Count - 1; j >= 0; j--)
                table[i, j] = Same(expected[i], recognized[j])
                    ? table[i + 1, j + 1] + 1
                    : Math.Max(table[i + 1, j], table[i, j + 1]);
        var pairs = new List<(int, int)>();
        var x = 0;
        var y = 0;
        while (x < expected.Count && y < recognized.Count)
        {
            if (Same(expected[x], recognized[y]))
            {
                pairs.Add((x, y));
                x++;
                y++;
            }
            else if (table[x + 1, y] >= table[x, y + 1])
            {
                pairs.Add((x, -1));
                x++;
            }
            else
            {
                pairs.Add((-1, y));
                y++;
            }
        }
        while (x < expected.Count) { pairs.Add((x, -1)); x++; }
        while (y < recognized.Count) { pairs.Add((-1, y)); y++; }
        return pairs;
    }

    /// <summary>Classic Levenshtein distance with a single rolling row.</summary>
    public static int Levenshtein(string left, string right)
    {
        if (left == right) return 0;
        if (left.Length == 0) return right.Length;
        if (right.Length == 0) return left.Length;
        var previous = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++) previous[j] = j;
        for (var i = 1; i <= left.Length; i++)
        {
            var current = new int[right.Length + 1];
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[right.Length];
    }
}

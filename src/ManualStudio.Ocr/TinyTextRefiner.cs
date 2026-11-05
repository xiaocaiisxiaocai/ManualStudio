using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models;

namespace ManualStudio.Ocr;

public sealed record RefinedReadings(IReadOnlyList<OcrText> Texts, string? Warning);

/// <summary>Bounded, local second pass on tiny Latin/numeric lines. No dictionaries or expected strings are substituted.</summary>
internal sealed class TinyTextRefiner : IDisposable
{
    private readonly Lazy<PaddleOcrRecognizer?> _recognizer;
    private int _remaining = 12;
    public int LinesRead { get; private set; }
    public bool ModelMissing { get; private set; }
    public TinyTextRefiner(string? modelDirectory = null) => _recognizer = new(() => LoadRecognizer(modelDirectory));

    public void BeginImage() { _remaining = 12; LinesRead = 0; ModelMissing = false; }

    public RefinedReadings Refine(Mat original, PixelBox region, IReadOnlyList<OcrText> readings, CancellationToken ct)
    {
        var result = new List<OcrText>();
        string? warning = null;
        foreach (var line in OcrRegionText.Lines(readings))
        {
            var ordered = line.OrderBy(t => t.Box.X).ToList();
            var raw = string.Join(" ", ordered.Select(t => t.Text));
            var normalized = raw.Normalize(NormalizationForm.FormKC);
            var left = ordered.Min(t => t.Box.X);
            var top = ordered.Min(t => t.Box.Y);
            var right = ordered.Max(t => t.Box.X + t.Box.Width);
            var bottom = ordered.Max(t => t.Box.Y + t.Box.Height);
            var numeric = Regex.IsMatch(normalized, @"\d{4}[/.-]\d|[0-9]{1,2}:\d{2}");
            if (_remaining <= 0 || bottom - top > 18 || normalized.Length < 3
                || !Regex.IsMatch(normalized, @"^[\x20-\x7E]+$")
                || !normalized.Any(char.IsLetterOrDigit)
                || (!numeric && line.All(t => t.Score >= .92)))
            {
                result.AddRange(ordered);
                continue;
            }
            ct.ThrowIfCancellationRequested();
            var recognizer = _recognizer.Value;
            if (recognizer is null) { ModelMissing = true; result.AddRange(ordered); continue; }
            _remaining--;
            LinesRead++;
            var horizontalPadding = numeric ? 4 : 2;
            var x = Math.Max(region.X, left - horizontalPadding);
            var y = Math.Max(region.Y, top - 2);
            var endX = Math.Min(Math.Min(original.Width, region.X + region.Width), right + horizontalPadding);
            var endY = Math.Min(Math.Min(original.Height, region.Y + region.Height), bottom + 2);
            if (endX <= x || endY <= y) { result.AddRange(ordered); continue; }
            using var crop = new Mat(original, new Rect(x, y, endX - x, endY - y));
            var candidates = new List<(string Text, float Score)>();
            for (var variant = 0; variant < 3; variant++)
            {
                ct.ThrowIfCancellationRequested();
                using var prepared = new Mat();
                if (variant < 2) crop.CopyTo(prepared);
                else
                {
                    using var gray = new Mat();
                    Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
                    if (Cv2.Mean(gray).Val0 < 128) Cv2.BitwiseNot(gray, gray);
                    Cv2.CvtColor(gray, prepared, ColorConversionCodes.GRAY2BGR);
                }
                using var scaled = new Mat();
                Cv2.Resize(prepared, scaled, default, 4, 4,
                    variant == 1 ? InterpolationFlags.Nearest : InterpolationFlags.Cubic);
                var read = recognizer.Run(scaled);
                var text = read.Text.Trim().Normalize(NormalizationForm.FormKC);
                if (!float.IsFinite(read.Score) || read.Score < .8 || text.Length == 0) continue;
                if (numeric && (!SameNumericShape(normalized, text) || OcrRegionText.ValidationWarning(text) is not null)) continue;
                if (normalized.Contains('(') && normalized.Contains(')') && (!text.Contains('(') || !text.Contains(')'))) continue;
                candidates.Add((text, read.Score));
            }
            var agreement = candidates.GroupBy(c => Key(c.Text)).OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Average(c => c.Score)).FirstOrDefault();
            if (agreement is null || agreement.Count() < 2)
            {
                result.AddRange(ordered);
                warning ??= "⚠ 小字复读结果不一致，请核对放大原图。";
                continue;
            }
            var best = agreement.OrderByDescending(c => c.Score).First();
            // Both readings may be plausible numbers. Never silently replace a valid value solely on model confidence.
            if (numeric && OcrRegionText.ValidationWarning(normalized) is null
                && Digits(normalized) != Digits(best.Text))
            {
                result.AddRange(ordered);
                warning ??= "⚠ 数字识别有分歧，请核对原图。";
                continue;
            }
            result.Add(new OcrText(best.Text, best.Score, new PixelBox(left, top, right - left, bottom - top)));
            if (numeric && Digits(normalized) != Digits(best.Text))
                warning ??= "⚠ 数字已重新识别，请结合初次结果与原图核对。";
        }
        return new RefinedReadings(result.OrderBy(t => t.Box.Y).ThenBy(t => t.Box.X).ToList(), warning);
    }

    private static string Key(string text) => Regex.Replace(text, @"\s+", "").ToUpperInvariant();
    private static string Digits(string text) => string.Concat(text.Where(char.IsDigit));
    private static bool SameNumericShape(string before, string after) =>
        Regex.IsMatch(before, @"\d{4}[/.-]\d")
            ? Regex.IsMatch(after, @"^\d{4}[/.-]\d{1,2}[/.-]\d{1,2}$")
            : Regex.IsMatch(after, @"\d{1,2}:\d{2}");

    private static PaddleOcrRecognizer? LoadRecognizer(string? modelDirectory)
    {
        var directory = modelDirectory ?? Path.Combine(AppContext.BaseDirectory, "ocr-models", "en-v5");
        try { return new PaddleOcrRecognizer(new VerifiedEnglishModel(directory), PaddleDevice.Mkldnn()); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            AppLog.For("OCR").LogWarning(ex, "本地英文小字增强模型缺失或校验失败，保留原始识别结果。");
            return null;
        }
    }

    public void Dispose() { if (_recognizer.IsValueCreated) _recognizer.Value?.Dispose(); }
}

/// <summary>Load validated PIR bytes from memory; explicitly enable PIR before entering the native predictor.</summary>
internal sealed class VerifiedEnglishModel : RecognizationModel
{
    private readonly byte[] _graph;
    private readonly byte[] _weights;
    private readonly RecognizationModel _labels;
    public VerifiedEnglishModel(string directory) : base(ModelVersion.V5)
    {
        _graph = Read(directory, "inference.json", "FD1B6EC722EA841A72D3BA43E527DF1D1066D5D7808E0503EE3EEC7265188753");
        _weights = Read(directory, "inference.pdiparams", "3EC8A97ED6CEFE8568D3E2EE90BB193299B566A7661AA4FD52D224B96B59F66B");
        _ = Read(directory, "inference.yml", "27E91D0582F40168AA218303C76E184BC78FA7A5D105AAD0CFBAD8458B441067");
        _labels = RecognizationModel.FromDirectoryV5(directory);
    }
    public override string GetLabelByIndex(int index) => _labels.GetLabelByIndex(index);
    public override PaddleConfig CreateConfig()
    {
        var config = PaddleConfig.FromMemoryModel(_graph, _weights);
        config.NewIREnabled = true;
        config.NewExecutorEnabled = true;
        return config;
    }
    private static byte[] Read(string directory, string file, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, file));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.Ordinal))
            throw new InvalidDataException($"OCR model checksum mismatch: {file}");
        return bytes;
    }
}

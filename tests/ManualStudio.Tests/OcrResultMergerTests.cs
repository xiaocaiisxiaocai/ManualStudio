using ManualStudio.Core.Content;
using ManualStudio.Ocr;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>Merging OCR results from several image variants: coordinate mapping, deduplication, best reading.</summary>
public sealed class OcrResultMergerTests
{
    private static OcrText Text(string text, int x, int y, double score = 0.9, int width = 100) =>
        new(text, score, new PixelBox(x, y, width, 20));

    [Fact]
    public void Upscaled_boxes_are_mapped_back_to_original_coordinates()
    {
        var merged = OcrResultMerger.Merge([new OcrDetection(Text("SSAA", 200, 40), 2.0)]);

        var only = Assert.Single(merged);
        Assert.Equal(100, only.Box.X);
        Assert.Equal(20, only.Box.Y);
        Assert.Equal(50, only.Box.Width);
    }

    [Fact]
    public void The_same_text_across_variants_is_merged_keeping_the_longest_reading()
    {
        var merged = OcrResultMerger.Merge(
        [
            new(Text("設備狀態", 40, 20, score: 0.92), 1.0),
            new(Text("設備狀", 80, 40, score: 0.97), 2.0),
        ]);

        var only = Assert.Single(merged);
        Assert.Equal("設備狀態", only.Text);
        Assert.Equal(0.92, only.Score, precision: 3);
        Assert.Equal(40, only.Box.X);
    }

    [Fact]
    public void Different_texts_on_the_same_row_are_all_kept()
    {
        var merged = OcrResultMerger.Merge(
        [
            new(Text("主畫面", 10, 0), 1.0),
            new(Text("警報", 400, 0), 1.0),
        ]);

        Assert.Equal(2, merged.Count);
        Assert.Equal("主畫面", merged[0].Text);
        Assert.Equal("警報", merged[1].Text);
    }

    [Fact]
    public void Empty_readings_are_dropped()
    {
        var merged = OcrResultMerger.Merge([new OcrDetection(Text("", 0, 0), 1.0)]);
        Assert.Empty(merged);
    }
}

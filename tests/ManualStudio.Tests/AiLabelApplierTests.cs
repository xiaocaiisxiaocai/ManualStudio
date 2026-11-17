using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>Model output may only fill gaps: AI text is marked pending without changing independent OCR review flags.</summary>
public sealed class AiLabelApplierTests
{
    private static ScreenElement Element(string label, string description = "", ElementKind kind = ElementKind.Button) =>
        new() { Label = label, Description = description, Kind = kind };

    [Fact]
    public void Empty_description_is_filled_with_a_pending_marker_without_an_ocr_review_flag()
    {
        var elements = new List<ScreenElement> { Element("JOG+") };
        var applied = AiLabelApplier.Apply(elements, [new LabelDraft("JOG+", ElementKind.Button, "使伺服前進")]);

        Assert.Equal(1, applied);
        Assert.Equal("使伺服前進【待確認】", elements[0].Description);
        Assert.False(elements[0].NeedsReview);
    }

    [Fact]
    public void Human_written_description_is_never_overwritten()
    {
        var elements = new List<ScreenElement> { Element("JOG+", "人工確認的說明") };
        var applied = AiLabelApplier.Apply(elements, [new LabelDraft("JOG+", ElementKind.Button, "模型草案")]);

        Assert.Equal(0, applied);
        Assert.Equal("人工確認的說明", elements[0].Description);
        Assert.False(elements[0].NeedsReview);
    }

    [Fact]
    public void Kind_is_filled_only_when_it_is_still_the_default()
    {
        var elements = new List<ScreenElement>
        {
            Element("指示燈", kind: ElementKind.Button),
            Element("按鈕", kind: ElementKind.Lamp),
        };
        var applied = AiLabelApplier.Apply(elements,
            [new LabelDraft("指示燈", ElementKind.Lamp, "電源指示"), new LabelDraft("按鈕", ElementKind.Button, "啟動")]);

        Assert.Equal(2, applied);
        Assert.Equal(ElementKind.Lamp, elements[0].Kind);
        // A non-default kind set by a person stays as it was.
        Assert.Equal(ElementKind.Lamp, elements[1].Kind);
    }

    [Fact]
    public void Labels_are_matched_after_normalization()
    {
        var elements = new List<ScreenElement> { Element("JOG＋") };
        var applied = AiLabelApplier.Apply(elements, [new LabelDraft("jog+", ElementKind.Button, "前進")]);

        Assert.Equal(1, applied);
        Assert.Equal("前進【待確認】", elements[0].Description);
    }

    [Fact]
    public void Unknown_labels_and_empty_drafts_change_nothing()
    {
        var elements = new List<ScreenElement> { Element("JOG+") };
        Assert.Equal(0, AiLabelApplier.Apply(elements, []));
        Assert.Equal(0, AiLabelApplier.Apply(elements, [new LabelDraft("其他", ElementKind.Button, "說明")]));
        Assert.Equal("", elements[0].Description);
        Assert.False(elements[0].NeedsReview);
    }
}

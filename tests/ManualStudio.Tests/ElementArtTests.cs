using ManualStudio.Core.Content;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>Illustration geometry must clamp to the picture and refuse nonsense instead of producing broken crops.</summary>
public sealed class ElementArtTests
{
    [Fact]
    public void Crop_expands_by_padding_and_stays_inside_the_image()
    {
        var area = ElementArt.CropArea(new PixelBox(20, 30, 40, 20), 200, 100, padding: 6);
        Assert.Equal(new PixelBox(14, 24, 52, 32), area);
    }

    [Fact]
    public void Crop_is_clamped_at_the_edges()
    {
        var area = ElementArt.CropArea(new PixelBox(0, 0, 30, 18), 100, 60, padding: 10);
        Assert.Equal(new PixelBox(0, 0, 40, 28), area);
    }

    [Fact]
    public void Box_outside_the_image_produces_no_illustration()
    {
        Assert.Null(ElementArt.CropArea(new PixelBox(120, 10, 30, 20), 100, 60));
        Assert.Null(ElementArt.CropArea(new PixelBox(-40, 10, 30, 20), 100, 60));
    }

    [Fact]
    public void Degenerate_boxes_produce_no_illustration()
    {
        Assert.Null(ElementArt.CropArea(new PixelBox(10, 10, 0, 20), 100, 60));
        Assert.Null(ElementArt.CropArea(new PixelBox(10, 10, 2, 2), 100, 60, padding: 0));
        Assert.Null(ElementArt.CropArea(new PixelBox(10, 10, 20, 20), 0, 0));
    }

    [Fact]
    public void Confidence_thresholds_match_the_requirement()
    {
        Assert.Equal(0.60, ElementArt.LowConfidence);
        Assert.Equal(0.85, ElementArt.WarnConfidence);
    }
}

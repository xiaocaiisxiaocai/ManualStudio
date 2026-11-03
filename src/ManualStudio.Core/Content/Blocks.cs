using System.Text.Json.Serialization;
using ManualStudio.Core.Model;

namespace ManualStudio.Core.Content;

/// <summary>
/// One unit of module content. Text fields may contain <c>{變數}</c> placeholders and <c>**bold**</c> spans.
/// Layout is never stored here: the Word template decides how each block type looks.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ParagraphBlock), "paragraph")]
[JsonDerivedType(typeof(SubheadingBlock), "subheading")]
[JsonDerivedType(typeof(ListBlock), "list")]
[JsonDerivedType(typeof(TableBlock), "table")]
[JsonDerivedType(typeof(ImageBlock), "image")]
[JsonDerivedType(typeof(NoticeBlock), "notice")]
[JsonDerivedType(typeof(ScreenBlock), "screen")]
public abstract class Block
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>When set, the block is left out for machines whose features do not satisfy it.</summary>
    public Condition? Condition { get; set; }

    /// <summary>Deep copy that keeps <see cref="Id"/>, so overrides can be compared with their base.</summary>
    public abstract Block Clone();

    /// <summary>Every user-visible string in the block.</summary>
    public abstract IEnumerable<string> Texts();

    /// <summary>Replaces every user-visible string in place, e.g. to substitute variables.</summary>
    public abstract void MapTexts(Func<string, string> map);

    protected T CopyBase<T>(T target) where T : Block
    {
        target.Id = Id;
        target.Condition = Condition?.Clone();
        return target;
    }
}

public sealed class ParagraphBlock : Block
{
    public string Text { get; set; } = "";

    public override Block Clone() => CopyBase(new ParagraphBlock { Text = Text });
    public override IEnumerable<string> Texts() => [Text];
    public override void MapTexts(Func<string, string> map) => Text = map(Text);
}

/// <summary>A bold run-in title inside a module, below the module heading level.</summary>
public sealed class SubheadingBlock : Block
{
    public string Text { get; set; } = "";

    public override Block Clone() => CopyBase(new SubheadingBlock { Text = Text });
    public override IEnumerable<string> Texts() => [Text];
    public override void MapTexts(Func<string, string> map) => Text = map(Text);
}

public sealed class ListBlock : Block
{
    public bool Ordered { get; set; }
    public List<string> Items { get; set; } = [];

    public override Block Clone() => CopyBase(new ListBlock { Ordered = Ordered, Items = [.. Items] });
    public override IEnumerable<string> Texts() => Items;

    public override void MapTexts(Func<string, string> map)
    {
        for (var i = 0; i < Items.Count; i++)
            Items[i] = map(Items[i]);
    }
}

public sealed class TableBlock : Block
{
    public List<string> Header { get; set; } = [];
    public List<List<string>> Rows { get; set; } = [];

    /// <summary>Optional relative column widths; missing entries share the remaining width.</summary>
    public List<int>? ColumnWeights { get; set; }

    [JsonIgnore]
    public int ColumnCount => Math.Max(Header.Count, Rows.Count == 0 ? 0 : Rows.Max(r => r.Count));

    public override Block Clone() => CopyBase(new TableBlock
    {
        Header = [.. Header],
        Rows = Rows.Select(r => new List<string>(r)).ToList(),
        ColumnWeights = ColumnWeights is null ? null : [.. ColumnWeights],
    });

    public override IEnumerable<string> Texts() => Header.Concat(Rows.SelectMany(r => r));

    public override void MapTexts(Func<string, string> map)
    {
        for (var i = 0; i < Header.Count; i++)
            Header[i] = map(Header[i]);
        foreach (var row in Rows)
            for (var i = 0; i < row.Count; i++)
                row[i] = map(row[i]);
    }
}

public sealed class ImageBlock : Block
{
    /// <summary>File name inside the asset store.</summary>
    public string Asset { get; set; } = "";
    public string? Caption { get; set; }

    /// <summary>Width as a percentage of the text column (1–100).</summary>
    public int WidthPercent { get; set; } = 100;

    public override Block Clone() => CopyBase(new ImageBlock { Asset = Asset, Caption = Caption, WidthPercent = WidthPercent });
    public override IEnumerable<string> Texts() => Caption is null ? [] : [Caption];
    public override void MapTexts(Func<string, string> map) => Caption = Caption is null ? null : map(Caption);
}

public sealed class NoticeBlock : Block
{
    public NoticeLevel Level { get; set; } = NoticeLevel.Caution;
    public string Text { get; set; } = "";

    public override Block Clone() => CopyBase(new NoticeBlock { Level = Level, Text = Text });
    public override IEnumerable<string> Texts() => [Text];
    public override void MapTexts(Func<string, string> map) => Text = map(Text);
}

/// <summary>An HMI screenshot plus the explanation of each element visible on it.</summary>
public sealed class ScreenBlock : Block
{
    public string? Asset { get; set; }
    public string? Caption { get; set; }
    public List<ScreenElement> Elements { get; set; } = [];

    /// <summary>Text found on the screenshot by the last OCR run; used to check that every label is explained.</summary>
    public List<OcrText>? OcrTexts { get; set; }

    public override Block Clone() => CopyBase(new ScreenBlock
    {
        Asset = Asset,
        Caption = Caption,
        Elements = Elements.Select(e => e.Clone()).ToList(),
        OcrTexts = OcrTexts?.ToList(),
    });

    public override IEnumerable<string> Texts() =>
        (Caption is null ? [] : new[] { Caption })
            .Concat(Elements.SelectMany(e => new[] { e.Group ?? "", e.Label, e.Description }).Where(t => t.Length > 0));

    public override void MapTexts(Func<string, string> map)
    {
        Caption = Caption is null ? null : map(Caption);
        foreach (var element in Elements)
        {
            element.Group = element.Group is null ? null : map(element.Group);
            element.Description = map(element.Description);
        }
    }
}

public sealed class ScreenElement
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Optional heading that groups consecutive elements, e.g. a servo axis on a manual screen.</summary>
    public string? Group { get; set; }

    /// <summary>Text exactly as shown on the HMI (Traditional Chinese screen).</summary>
    public string Label { get; set; } = "";

    /// <summary>Text as shown when the HMI is switched to English.</summary>
    public string? LabelEn { get; set; }

    /// <summary>Text as shown when the HMI is switched to Simplified Chinese.</summary>
    public string? LabelZhCn { get; set; }

    public ElementKind Kind { get; set; } = ElementKind.Button;
    public string Description { get; set; } = "";

    /// <summary>Where the label sits on the screenshot (image pixels); exported images get a numbered callout there.</summary>
    public PixelBox? Box { get; set; }

    /// <summary>
    /// OCR confidence for this element's label (0–1). Low values are kept so the element can be reviewed instead of being
    /// silently treated as verified text.
    /// </summary>
    public double? OcrScore { get; set; }

    /// <summary>True when the label was recognized with low confidence or its explanation came from a model draft.</summary>
    public bool NeedsReview { get; set; }

    /// <summary>Content-addressed crop of this element taken from the screenshot, when an illustration could be produced.</summary>
    public string? ImageAsset { get; set; }

    /// <summary>Set only on rendered copies for other languages: the label's translation, shown next to the screen text.</summary>
    [JsonIgnore]
    public string? TranslatedLabel { get; set; }

    public ScreenElement Clone() => new()
    {
        Id = Id,
        Group = Group,
        Label = Label,
        LabelEn = LabelEn,
        LabelZhCn = LabelZhCn,
        Kind = Kind,
        Description = Description,
        Box = Box,
        OcrScore = OcrScore,
        NeedsReview = NeedsReview,
        ImageAsset = ImageAsset,
    };
}

/// <summary>
/// Geometry for per-element illustration. Kept free of rendering dependencies so the boundary rules are unit-testable.
/// </summary>
public static class ElementArt
{
    /// <summary>Below this OCR score an element is not treated as verified.</summary>
    public const double LowConfidence = 0.60;

    /// <summary>Between <see cref="LowConfidence"/> and this the text is usable but flagged for a quick look.</summary>
    public const double WarnConfidence = 0.85;

    /// <summary>Margin added around a label box so the crop includes the button edge instead of clipping the glyphs.</summary>
    public const int DefaultPadding = 6;

    /// <summary>
    /// Expands the label box by the padding and clamps it to the image. Returns null when nothing sensible can be cropped
    /// (box outside the image, or smaller than a few pixels after clamping) instead of producing a broken illustration.
    /// </summary>
    public static PixelBox? CropArea(PixelBox box, int imageWidth, int imageHeight, int padding = DefaultPadding)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || box.Width <= 0 || box.Height <= 0) return null;
        if (box.X >= imageWidth || box.Y >= imageHeight || box.X + box.Width <= 0 || box.Y + box.Height <= 0) return null;
        var left = Math.Max(0, box.X - padding);
        var top = Math.Max(0, box.Y - padding);
        var right = Math.Min(imageWidth, box.X + box.Width + padding);
        var bottom = Math.Min(imageHeight, box.Y + box.Height + padding);
        var width = right - left;
        var height = bottom - top;
        return width < 8 || height < 8 ? null : new PixelBox(left, top, width, height);
    }
}

public readonly record struct PixelBox(int X, int Y, int Width, int Height)
{
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
}

/// <summary>One piece of text recognized on a screenshot.</summary>
public sealed record OcrText(string Text, double Score, PixelBox Box);

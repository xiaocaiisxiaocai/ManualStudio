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
    };
}

public readonly record struct PixelBox(int X, int Y, int Width, int Height)
{
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
}

/// <summary>One piece of text recognized on a screenshot.</summary>
public sealed record OcrText(string Text, double Score, PixelBox Box);

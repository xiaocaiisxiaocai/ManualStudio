using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using ManualStudio.Core.Content;

namespace ManualStudio.Desktop.Views;

/// <summary>
/// The marks of <see cref="ManualStudio.Core.Content.BlockMarkdown"/> as the text box shows them: <c>##</c>, <c>&gt;</c> and
/// <c>**</c> are hidden, <c>- </c> becomes a bullet. Their effect (bold, large headings, tinted notices) is drawn by
/// <see cref="MarkdownColorizer"/>, so employees see the result instead of the syntax.
/// </summary>
internal static class MarkdownMarks
{
    public enum Kind { Hide, Bullet }

    public readonly record struct Mark(int Start, int Length, Kind Kind);

    public static System.Text.RegularExpressions.Regex Notice() => MarkdownSyntax.Notice();
    public static System.Text.RegularExpressions.Regex Bold() => MarkdownSyntax.Bold();
    public static System.Text.RegularExpressions.Regex NoticeWord() => MarkdownSyntax.NoticeWord();

    /// <summary>Marks of one line, in document offsets, in order (excluding inline field tokens handled by <see cref="FieldPillGenerator"/>).</summary>
    public static IEnumerable<Mark> Of(string text, int lineOffset) =>
        MarkdownSyntax.OfLine(text, lineOffset)
            .Where(m => m.Kind != MarkdownSyntax.MarkKind.Field)
            .Select(m => new Mark(m.Start, m.Length, m.Kind == MarkdownSyntax.MarkKind.Bullet ? Kind.Bullet : Kind.Hide));
}

/// <summary>Replaces the marks with nothing (or a bullet) in the rendered line; the text itself is unchanged.</summary>
internal sealed class MarkdownMarkGenerator : VisualLineElementGenerator
{
    private IEnumerable<MarkdownMarks.Mark> MarksFrom(int startOffset)
    {
        var document = CurrentContext.Document;
        var last = CurrentContext.VisualLine.LastDocumentLine;
        for (var line = document.GetLineByOffset(startOffset); line is not null && line.LineNumber <= last.LineNumber; line = line.NextLine)
            foreach (var mark in MarkdownMarks.Of(document.GetText(line), line.Offset))
                if (mark.Start >= startOffset)
                    yield return mark;
    }

    public override int GetFirstInterestedOffset(int startOffset) =>
        MarksFrom(startOffset).Select(m => m.Start).DefaultIfEmpty(-1).First();

    public override VisualLineElement? ConstructElement(int offset)
    {
        var mark = MarksFrom(offset).FirstOrDefault(m => m.Start == offset);
        if (mark.Length == 0)
            return null;
        // The bullet is drawn as text of the line itself, so it does not change the line height.
        return mark.Kind == MarkdownMarks.Kind.Bullet
            ? new FormattedTextElement("•  ", mark.Length)
            : new InlineObjectElement(mark.Length, new Border { Width = 0, Height = 0 });
    }
}

/// <summary>
/// Renders <c>{變數}</c> tokens directly as atomic, clickable inline pills showing either the resolved value (blue) or
/// a pending fill prompt (amber). The underlying document keeps the exact <c>{變數}</c> token intact.
/// </summary>
internal sealed class FieldPillGenerator(
    Func<bool> isEnabled,
    Func<string, string?> resolveField,
    Action<string> onPillClicked,
    Func<double> fontSize) : VisualLineElementGenerator
{
    private static readonly IBrush FilledBackground = new ImmutableSolidColorBrush(Color.Parse("#EFF6FF"));
    private static readonly IBrush FilledBorder = new ImmutableSolidColorBrush(Color.Parse("#93C5FD"));
    private static readonly IBrush FilledForeground = new ImmutableSolidColorBrush(Color.Parse("#1E3A8A"));
    private static readonly IBrush MissingBackground = new ImmutableSolidColorBrush(Color.Parse("#FFEDD5"));
    private static readonly IBrush MissingBorder = new ImmutableSolidColorBrush(Color.Parse("#FB923C"));
    private static readonly IBrush MissingForeground = new ImmutableSolidColorBrush(Color.Parse("#9A3412"));
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private (int Offset, int Length, string Key, bool IsHeading, bool IsBold)? NextFieldFrom(int startOffset)
    {
        if (!isEnabled())
            return null;
        var document = CurrentContext.Document;
        var last = CurrentContext.VisualLine.LastDocumentLine;
        for (var line = document.GetLineByOffset(startOffset); line is not null && line.LineNumber <= last.LineNumber; line = line.NextLine)
        {
            var text = document.GetText(line);
            foreach (Match match in MarkdownSyntax.FieldToken().Matches(text))
            {
                var matchOffset = line.Offset + match.Index;
                if (matchOffset < startOffset)
                    continue;
                var isHeading = text.TrimStart().StartsWith('#');
                var isBold = MarkdownSyntax.Bold().Matches(text)
                    .Any(b => match.Index >= b.Index + 2 && match.Index + match.Length <= b.Index + b.Length - 2);
                return (matchOffset, match.Length, match.Groups[1].Value.Trim(), isHeading, isBold);
            }
        }
        return null;
    }

    public override int GetFirstInterestedOffset(int startOffset) =>
        NextFieldFrom(startOffset)?.Offset ?? -1;

    public override VisualLineElement? ConstructElement(int offset)
    {
        var field = NextFieldFrom(offset);
        if (field is null || field.Value.Offset != offset)
            return null;

        var key = field.Value.Key;
        var value = resolveField(key);
        var isFilled = !string.IsNullOrWhiteSpace(value);
        var pillFontSize = field.Value.IsHeading ? fontSize() + 3 : fontSize();
        var label = new TextBlock
        {
            Text = isFilled ? value : $"待填：{key}",
            Foreground = isFilled ? FilledForeground : MissingForeground,
            FontSize = pillFontSize,
            FontWeight = isFilled
                ? (field.Value.IsBold || field.Value.IsHeading ? FontWeight.Bold : FontWeight.Medium)
                : FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pill = new Border
        {
            Classes = { "field-pill", isFilled ? "field-pill-filled" : "field-pill-missing" },
            Tag = key,
            Background = isFilled ? FilledBackground : MissingBackground,
            BorderBrush = isFilled ? FilledBorder : MissingBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 0, 5, 1),
            Margin = new Thickness(1, 0, 1, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = HandCursor,
            Child = label,
        };
        ToolTip.SetTip(pill, isFilled
            ? $"自动引用「{key}」：点击修改对应资料，正文保留自动更新"
            : $"尚未填写「{key}」：点击立即补填对应资料");
        pill.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(pill).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                onPillClicked(key);
            }
        };
        return new InlineObjectElement(field.Value.Length, pill);
    }
}

/// <summary>Draws headings large and bold, bold spans bold, and notice lines on an amber tint.</summary>
internal sealed class MarkdownColorizer(Func<Typeface> bold, Func<double> fontSize) : DocumentColorizingTransformer
{
    private static readonly IBrush NoticeBackground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#FFF7E0"));
    private static readonly IBrush NoticeForeground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#92400E"));
    private static readonly IBrush MissingBackground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#FDBA74"));
    private static readonly IBrush MissingForeground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#7C2D12"));
    private static readonly IBrush PendingBackground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#FDE68A"));
    private static readonly IBrush PendingForeground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#78350F"));

    protected override void ColorizeLine(DocumentLine line)
    {
        var text = CurrentContext.Document.GetText(line);
        if (line.Length == 0)
            return;
        if (text.TrimStart().StartsWith('#'))
        {
            ChangeLinePart(line.Offset, line.EndOffset, element =>
            {
                element.TextRunProperties.SetTypeface(bold());
                element.TextRunProperties.SetFontRenderingEmSize(fontSize() + 4);
            });
        }
        else if (MarkdownMarks.Notice().Match(text) is { Success: true } notice)
        {
            ChangeLinePart(line.Offset, line.EndOffset, element =>
            {
                element.BackgroundBrush = NoticeBackground;
                element.TextRunProperties.SetForegroundBrush(NoticeForeground);
            });
            if (MarkdownMarks.NoticeWord().Match(text[notice.Length..]) is { Success: true } word)
                ChangeLinePart(line.Offset + notice.Length, line.Offset + notice.Length + word.Length,
                    element => element.TextRunProperties.SetTypeface(bold()));
        }
        foreach (Match match in MarkdownMarks.Bold().Matches(text))
            if (match.Length > 4)
                ChangeLinePart(line.Offset + match.Index + 2, line.Offset + match.Index + match.Length - 2,
                    element => element.TextRunProperties.SetTypeface(bold()));
        // Data to fill in on orange, text to check on yellow, as in the preview.
        foreach (Match match in ManualStudio.Core.Content.MarkdownSyntax.Placeholder().Matches(text))
        {
            var missing = match.Value.StartsWith("【待填", StringComparison.Ordinal);
            ChangeLinePart(line.Offset + match.Index, line.Offset + match.Index + match.Length, element =>
            {
                element.BackgroundBrush = missing ? MissingBackground : PendingBackground;
                element.TextRunProperties.SetForegroundBrush(missing ? MissingForeground : PendingForeground);
                element.TextRunProperties.SetTypeface(bold());
            });
        }
    }
}

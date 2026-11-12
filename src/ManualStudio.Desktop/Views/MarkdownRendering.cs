using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace ManualStudio.Desktop.Views;

/// <summary>
/// The marks of <see cref="ManualStudio.Core.Content.BlockMarkdown"/> as the text box shows them: <c>##</c>, <c>&gt;</c> and
/// <c>**</c> are hidden, <c>- </c> becomes a bullet. Their effect (bold, large headings, tinted notices) is drawn by
/// <see cref="MarkdownColorizer"/>, so employees see the result instead of the syntax.
/// </summary>
internal static partial class MarkdownMarks
{
    public enum Kind { Hide, Bullet }

    public readonly record struct Mark(int Start, int Length, Kind Kind);

    [GeneratedRegex(@"^\s*#{1,6}\s*")]
    public static partial Regex Heading();

    [GeneratedRegex(@"^\s*[-*•・]\s+")]
    public static partial Regex Bullet();

    [GeneratedRegex(@"^\s*>\s?")]
    public static partial Regex Notice();

    [GeneratedRegex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*")]
    public static partial Regex Bold();

    [GeneratedRegex(@"^(說明|说明|注意|警告|危險|危险)[：:]")]
    public static partial Regex NoticeWord();

    /// <summary>Marks of one line, in document offsets, in order.</summary>
    public static IEnumerable<Mark> Of(string text, int lineOffset)
    {
        var marks = new List<Mark>();
        if (Heading().Match(text) is { Success: true, Length: > 0 } heading && text.TrimStart().StartsWith('#'))
            marks.Add(new Mark(lineOffset, heading.Length, Kind.Hide));
        else if (Bullet().Match(text) is { Success: true } bullet)
            marks.Add(new Mark(lineOffset, bullet.Length, Kind.Bullet));
        else if (Notice().Match(text) is { Success: true } notice)
            marks.Add(new Mark(lineOffset, notice.Length, Kind.Hide));
        foreach (Match bold in Bold().Matches(text))
        {
            marks.Add(new Mark(lineOffset + bold.Index, 2, Kind.Hide));
            marks.Add(new Mark(lineOffset + bold.Index + bold.Length - 2, 2, Kind.Hide));
        }
        return marks.Where(m => m.Length > 0).OrderBy(m => m.Start);
    }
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

/// <summary>Draws headings large and bold, bold spans bold, and notice lines on an amber tint.</summary>
internal sealed class MarkdownColorizer(Func<Typeface> bold, Func<double> fontSize) : DocumentColorizingTransformer
{
    private static readonly IBrush NoticeBackground = new SolidColorBrush(Color.Parse("#FFF7E0"));
    private static readonly IBrush NoticeForeground = new SolidColorBrush(Color.Parse("#92400E"));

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
    }
}

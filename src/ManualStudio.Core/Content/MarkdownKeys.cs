using System.Text.RegularExpressions;

namespace ManualStudio.Core.Content;

/// <summary>
/// Where the marks of <see cref="BlockMarkdown"/> sit in a text. The text box hides them (<c>##</c>, <c>&gt;</c>, the
/// <c>**</c> around bold, the <c>- </c> of a list becomes a bullet), so keys must treat them as having no width.
/// </summary>
public static partial class MarkdownSyntax
{
    public enum MarkKind { LinePrefix, Bullet, BoldOpen, BoldClose, LineBreak, Field }

    public readonly record struct Mark(int Start, int Length, MarkKind Kind)
    {
        public int End => Start + Length;

        /// <summary>A mark at the start of a line: the caret always stays after it, so typing never breaks the line's role.</summary>
        public bool IsPrefix => Kind is MarkKind.LinePrefix or MarkKind.Bullet;
    }

    [GeneratedRegex(@"^\s*#{1,6}(?!#)\s*")]
    public static partial Regex Heading();

    [GeneratedRegex(@"^\s*[-*•・]\s+")]
    public static partial Regex Bullet();

    [GeneratedRegex(@"^\s*(\d+)(\.(?!\d)|[、)）])\s*")]
    public static partial Regex Numbered();

    [GeneratedRegex(@"^\s*>\s?")]
    public static partial Regex Notice();

    [GeneratedRegex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*")]
    public static partial Regex Bold();

    [GeneratedRegex(@"^(說明|说明|注意|警告|危險|危险)[：:]")]
    public static partial Regex NoticeWord();

    /// <summary>
    /// 【待填：名稱】 (data still to fill in) and 【待確認…】 (text to check): each works as one piece in the text box, coloured,
    /// removed whole by Backspace or Delete, and replaced by selecting it and typing.
    /// </summary>
    [GeneratedRegex(@"【待填：[^】\r\n]*】|【待確認[^】\r\n]*】")]
    public static partial Regex Placeholder();

    /// <summary>Automatic data field token (<c>{變數}</c>) rendered as one atomic clickable pill in the editor.</summary>
    [GeneratedRegex(@"\{(?=[ \t]*[^\s{}])([^{}\r\n]{1,40})\}")]
    public static partial Regex FieldToken();

    /// <summary>Marks of one line (without its line break), in document offsets, in order.</summary>
    public static IEnumerable<Mark> OfLine(string line, int lineOffset, bool includeFields = true)
    {
        var marks = new List<Mark>();
        if (Heading().Match(line) is { Success: true, Length: > 0 } heading && line.TrimStart().StartsWith('#'))
            marks.Add(new Mark(lineOffset, heading.Length, MarkKind.LinePrefix));
        else if (Bullet().Match(line) is { Success: true } bullet)
            marks.Add(new Mark(lineOffset, bullet.Length, MarkKind.Bullet));
        else if (Notice().Match(line) is { Success: true } notice)
            marks.Add(new Mark(lineOffset, notice.Length, MarkKind.LinePrefix));
        foreach (Match bold in Bold().Matches(line))
        {
            marks.Add(new Mark(lineOffset + bold.Index, 2, MarkKind.BoldOpen));
            marks.Add(new Mark(lineOffset + bold.Index + bold.Length - 2, 2, MarkKind.BoldClose));
        }
        if (includeFields)
        {
            foreach (Match field in FieldToken().Matches(line))
                marks.Add(new Mark(lineOffset + field.Index, field.Length, MarkKind.Field));
        }
        return marks.Where(m => m.Length > 0).OrderBy(m => m.Start);
    }

    /// <summary>Marks of a whole text. The <c>\r</c> of a Windows line break is listed too, so the caret never stops inside it.</summary>
    public static List<Mark> OfText(string text, bool includeFields = true)
    {
        var marks = new List<Mark>();
        var offset = 0;
        while (true)
        {
            var newline = text.IndexOf('\n', offset);
            var end = newline < 0 ? text.Length : newline;
            var lineEnd = end > offset && text[end - 1] == '\r' ? end - 1 : end;
            marks.AddRange(OfLine(text[offset..lineEnd], offset, includeFields));
            if (lineEnd < end)
                marks.Add(new Mark(lineEnd, 1, MarkKind.LineBreak));
            if (newline < 0)
                return marks;
            offset = newline + 1;
        }
    }
}

/// <summary>The result of a key: the new text and where the caret goes.</summary>
public readonly record struct MarkdownEdit(string Text, int Caret);

/// <summary>
/// What Enter, Backspace, Delete and the arrow keys do in the text box. They act on what the user sees: a hidden mark has
/// no width, so the keys step over it instead of stopping on it or leaving half of it behind. Each function returns null
/// when the ordinary behaviour of the editor is right.
/// </summary>
public static class MarkdownKeys
{
    /// <summary>
    /// Enter at the end of a list item or notice line continues it (<c>- </c>, the next number, <c>&gt; </c>); Enter on an
    /// item that is still empty ends the list instead.
    /// </summary>
    public static MarkdownEdit? Enter(string text, int caret, string newline = "\n")
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var lineStart = caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
        var next = text.IndexOf('\n', caret);
        var lineEnd = next < 0 ? text.Length : next;
        if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
            lineEnd--;
        caret = Math.Min(caret, lineEnd);
        var line = text[lineStart..lineEnd];

        string prefix;
        int prefixLength;
        if (MarkdownSyntax.Bullet().Match(line) is { Success: true } bullet)
            (prefix, prefixLength) = (bullet.Value, bullet.Length);
        else if (MarkdownSyntax.Numbered().Match(line) is { Success: true } numbered
                 && long.TryParse(numbered.Groups[1].Value, out var number) && number < int.MaxValue)
            (prefix, prefixLength) = ($"{number + 1}{numbered.Groups[2].Value} ", numbered.Length);
        else if (MarkdownSyntax.Notice().Match(line) is { Success: true } notice && !MarkdownSyntax.Heading().IsMatch(line))
            (prefix, prefixLength) = ("> ", notice.Length);
        else
            return null;

        if (caret - lineStart < prefixLength)
            return null;
        if (line[prefixLength..].Trim().Length == 0 && caret == lineEnd)
            return new MarkdownEdit(text.Remove(lineStart, lineEnd - lineStart), lineStart);
        return new MarkdownEdit(text.Insert(caret, newline + prefix), caret + newline.Length + prefix.Length);
    }

    /// <summary>
    /// Backspace at the start of a list item, notice or heading takes the mark away (the line becomes a paragraph). Next
    /// to a bold span it deletes the character you see, not half of a hidden <c>**</c>.
    /// </summary>
    public static MarkdownEdit? Backspace(string text, int caret, bool treatFieldsAsAtomic = true)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        if (caret == 0)
            return null;
        var marks = MarkdownSyntax.OfText(text, includeFields: treatFieldsAsAtomic);
        foreach (var mark in marks)
            if (mark.IsPrefix && mark.End == caret)
                return new MarkdownEdit(text.Remove(mark.Start, mark.Length), mark.Start);

        var position = caret;
        while (marks.FirstOrDefault(m => m.Kind is MarkdownSyntax.MarkKind.BoldOpen or MarkdownSyntax.MarkKind.BoldClose
                   && m.Start < position && position <= m.End) is { Length: > 0 } hidden)
            position = hidden.Start;
        // E.g. "- **a**" with caret before 'a' (offset 4): after stepping past opening '**', remove the line prefix cleanly.
        foreach (var mark in marks)
            if (mark.IsPrefix && mark.End == position)
                return new MarkdownEdit(text.Remove(mark.Start, mark.Length), mark.Start);
        if (position == 0)
            return new MarkdownEdit(text, 0);
        foreach (Match placeholder in MarkdownSyntax.Placeholder().Matches(text))
            if (placeholder.Index + placeholder.Length == position)
                return DropEmptyBold(text.Remove(placeholder.Index, placeholder.Length), placeholder.Index);
        if (treatFieldsAsAtomic)
        {
            foreach (var mark in marks)
                if (mark.Kind == MarkdownSyntax.MarkKind.Field && mark.End == position)
                    return DropEmptyBold(text.Remove(mark.Start, mark.Length), mark.Start);
        }
        var length = (text[position - 1] == '\n' && position >= 2 && text[position - 2] == '\r')
            || (position >= 2 && char.IsLowSurrogate(text[position - 1]) && char.IsHighSurrogate(text[position - 2]))
            ? 2 : 1;
        return DropEmptyBold(text.Remove(position - length, length), position - length);
    }

    /// <summary>Delete steps over a hidden mark ahead of the caret and removes the next visible character.</summary>
    public static MarkdownEdit? Delete(string text, int caret, bool treatFieldsAsAtomic = true)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var marks = MarkdownSyntax.OfText(text, includeFields: treatFieldsAsAtomic);
        var position = caret;
        while (marks.FirstOrDefault(m => m.Kind is MarkdownSyntax.MarkKind.BoldOpen or MarkdownSyntax.MarkKind.BoldClose
                   && m.Start <= position && position < m.End) is { Length: > 0 } hidden)
            position = hidden.End;
        if (position >= text.Length)
            return position == caret ? null : new MarkdownEdit(text, position);
        foreach (Match placeholder in MarkdownSyntax.Placeholder().Matches(text))
            if (placeholder.Index == position)
                return DropEmptyBold(text.Remove(placeholder.Index, placeholder.Length), position);
        if (treatFieldsAsAtomic)
        {
            foreach (var mark in marks)
                if (mark.Kind == MarkdownSyntax.MarkKind.Field && mark.Start == position)
                    return DropEmptyBold(text.Remove(mark.Start, mark.Length), position);
        }
        var length = (text[position] == '\r' && position + 1 < text.Length && text[position + 1] == '\n')
            || (position + 1 < text.Length && char.IsHighSurrogate(text[position]) && char.IsLowSurrogate(text[position + 1]))
            ? 2 : 1;
        return DropEmptyBold(text.Remove(position, length), position);
    }

    /// <summary>Removing the only character of a bold span leaves <c>****</c>; take it away too.</summary>
    private static MarkdownEdit DropEmptyBold(string text, int caret)
    {
        if (caret >= 2 && caret + 2 <= text.Length && text.AsSpan(caret - 2, 4).SequenceEqual("****"))
            return new MarkdownEdit(text.Remove(caret - 2, 4), caret - 2);
        return new MarkdownEdit(text, caret);
    }

    /// <summary>
    /// The caret after Left (-1) or Right (+1): one visible character, however many hidden marks lie between. Where several
    /// offsets look the same, the one after a line's mark is used (typing must not land before the <c>## </c>), otherwise
    /// the first, so typing after a bold word extends it.
    /// </summary>
    public static int Move(string text, int caret, int direction, bool treatFieldsAsAtomic = true)
    {
        var marks = MarkdownSyntax.OfText(text, includeFields: treatFieldsAsAtomic);
        var hidden = new bool[text.Length];
        var fieldInterior = new bool[text.Length + 1];
        var prefixEnds = new HashSet<int>();
        foreach (var mark in marks)
        {
            if (mark.IsPrefix)
                prefixEnds.Add(mark.End);
            if (mark.Kind == MarkdownSyntax.MarkKind.Field)
            {
                // A field pill counts as one visible atomic glyph: hide all chars except the closing brace, and never stop inside it.
                for (var i = mark.Start; i < mark.End - 1 && i < text.Length; i++)
                    hidden[i] = true;
                for (var i = mark.Start + 1; i < mark.End && i < fieldInterior.Length; i++)
                    fieldInterior[i] = true;
                continue;
            }
            for (var i = mark.Start; i < mark.End && i < text.Length; i++)
                hidden[i] = true;
        }
        // Treat the high surrogate of a UTF-16 pair as zero-width and skip mid-pair offsets so the caret never splits a pair.
        for (var i = 0; i + 1 < text.Length; i++)
            if (char.IsHighSurrogate(text[i]) && char.IsLowSurrogate(text[i + 1]))
                hidden[i] = true;

        var visibleAt = new int[text.Length + 1];
        for (var i = 0; i < text.Length; i++)
            visibleAt[i + 1] = visibleAt[i] + (hidden[i] ? 0 : 1);

        var clamped = Math.Clamp(caret, 0, text.Length);
        var target = visibleAt[clamped] + Math.Sign(direction);
        if (target < 0 || target > visibleAt[^1])
            return caret;

        var first = -1;
        var last = -1;
        var hasPrefixEnd = false;
        for (var offset = 0; offset <= text.Length; offset++)
        {
            if (visibleAt[offset] != target || fieldInterior[offset])
                continue;
            // Never land between '\r' and '\n' or inside a UTF-16 surrogate pair.
            if (offset > 0 && offset < text.Length
                && ((text[offset - 1] == '\r' && text[offset] == '\n')
                    || (char.IsHighSurrogate(text[offset - 1]) && char.IsLowSurrogate(text[offset]))))
                continue;
            if (first < 0) first = offset;
            last = offset;
            if (prefixEnds.Contains(offset))
                hasPrefixEnd = true;
        }
        return first < 0 ? caret : hasPrefixEnd ? last : first;
    }

    /// <summary>
    /// Moves a caret that landed inside a hidden mark (by selection, the mouse, Home, Shift+arrows) to its edge, in the
    /// direction it was going. A caret before a line's mark moves behind it.
    /// </summary>
    public static int Snap(string text, int previous, int current, bool treatFieldsAsAtomic = true)
    {
        var direction = Math.Abs(current - previous) == 1 ? Math.Sign(current - previous) : 0;
        var marks = MarkdownSyntax.OfText(text, includeFields: treatFieldsAsAtomic).Where(m => m.Kind != MarkdownSyntax.MarkKind.LineBreak).ToList();
        for (var pass = 0; pass <= marks.Count; pass++)
        {
            var moved = false;
            foreach (var mark in marks)
            {
                int target;
                if (mark.Kind == MarkdownSyntax.MarkKind.Field)
                {
                    target = mark.Start < current && current < mark.End
                        ? direction switch
                        {
                            > 0 => mark.End,
                            < 0 => mark.Start,
                            _ => current - mark.Start <= mark.End - current ? mark.Start : mark.End,
                        }
                        : current;
                }
                else
                {
                    target = direction switch
                    {
                        > 0 when mark.Start <= current && current < mark.End => mark.End,
                        < 0 when mark.Start < current && current <= mark.End => mark.Start,
                        0 when mark.IsPrefix && mark.Start <= current && current < mark.End => mark.End,
                        0 when mark.Start < current && current < mark.End => current - mark.Start <= mark.End - current ? mark.Start : mark.End,
                        _ => current,
                    };
                }
                if (target != current)
                {
                    current = target;
                    moved = true;
                }
            }
            if (!moved)
                break;
        }
        if (current > 0 && current < text.Length && char.IsHighSurrogate(text[current - 1]) && char.IsLowSurrogate(text[current]))
            current = direction < 0 ? current - 1 : current + 1;
        return current;
    }
}

namespace ManualStudio.Core.Text;

/// <summary>
/// Typing over a 【待填：名稱】 marker in an editor fills that data in. The editor shows a missing field as its marker;
/// when the saved text no longer has the marker, what was typed in its place is the field's value: the marker goes back
/// into the text (so the field stays a field, also in shared content) and the value is returned to be stored in the
/// machine's data, where every place that uses it picks it up. The typed text is found by comparing with the text as it
/// was shown: the common beginning and end are kept, the rest replaced the marker. A selection that also took in
/// neighbouring words still works when those words were typed again; otherwise the value cannot be told apart from the
/// surrounding text and the edit is refused with a hint.
/// </summary>
public static class MissingFieldEdit
{
    private const string Prefix = "【待填：";

    public sealed record Result(string Text, IReadOnlyDictionary<string, string> Filled);

    public static Result Apply(string shown, string edited)
    {
        var filled = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = edited;
        // Right to left, so the offsets of markers still to handle do not move.
        foreach (var (start, end, name) in Markers(shown).Reverse())
        {
            var marker = shown[start..end];
            if (text.Contains(marker, StringComparison.Ordinal))
                continue;
            var before = shown[..start];
            var after = shown[end..];
            if (Locate(before, after, text) is not var (from, to))
                throw new InvalidOperationException(
                    $"无法判断「{name}」填的是什么：请只选中橘色的【待填：{name}】换成数值，或在待检查里按「填写」。");
            var value = text[from..to].Trim();
            if (value.Length == 0)
                throw new InvalidOperationException($"「{name}」不能留空：要删除这项资料，请在机型资料中处理。");
            filled[name] = value;
            text = text[..from] + marker + text[to..];
        }
        return new Result(text, filled);
    }

    /// <summary>
    /// Where the typed value lies in the edited text: between the unchanged beginning and end of the shown text, or, when
    /// other words of the same text were edited too, between the few characters that stood right before and after the
    /// marker, if they occur exactly once.
    /// </summary>
    private static (int From, int To)? Locate(string before, string after, string text)
    {
        var prefix = CommonPrefix(before, text);
        var suffix = CommonSuffix(after, text[prefix..]);
        if (prefix == before.Length && suffix == after.Length)
            return (prefix, text.Length - suffix);
        for (var size = Math.Min(8, Math.Max(before.Length, after.Length)); size >= 2; size--)
        {
            var left = before.Length >= size ? before[^size..] : before;
            var right = after.Length >= size ? after[..size] : after;
            var from = left.Length == 0 ? 0 : Unique(text, left) is int l ? l + left.Length : -1;
            if (from < 0)
                continue;
            var to = right.Length == 0 ? text.Length : Unique(text[from..], right) is int r ? from + r : -1;
            if (to >= from)
                return (from, to);
        }
        return null;
    }

    private static int? Unique(string text, string part)
    {
        var first = text.IndexOf(part, StringComparison.Ordinal);
        return first >= 0 && text.IndexOf(part, first + 1, StringComparison.Ordinal) < 0 ? first : null;
    }

    /// <summary>The text as stored: every 【待填：名稱】 marker back to its <c>{名稱}</c> field.</summary>
    public static string ToFields(string text)
    {
        foreach (var (start, end, name) in Markers(text).Reverse())
            text = text[..start] + "{" + name + "}" + text[end..];
        return text;
    }

    private static IEnumerable<(int Start, int End, string Name)> Markers(string text)
    {
        var list = new List<(int, int, string)>();
        var at = 0;
        while ((at = text.IndexOf(Prefix, at, StringComparison.Ordinal)) >= 0)
        {
            var close = text.IndexOf('】', at + Prefix.Length);
            if (close < 0)
                break;
            list.Add((at, close + 1, text[(at + Prefix.Length)..close]));
            at = close + 1;
        }
        return list;
    }

    private static int CommonPrefix(string a, string b)
    {
        var length = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < length && a[i] == b[i])
            i++;
        return i;
    }

    private static int CommonSuffix(string a, string b)
    {
        var length = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < length && a[a.Length - 1 - i] == b[b.Length - 1 - i])
            i++;
        return i;
    }
}

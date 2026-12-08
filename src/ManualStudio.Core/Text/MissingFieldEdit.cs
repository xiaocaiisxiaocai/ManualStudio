using System.Text;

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
        var markers = Markers(shown).ToList();
        if (markers.Count == 0 || string.Equals(shown, edited, StringComparison.Ordinal))
            return new Result(edited, new Dictionary<string, string>(StringComparer.Ordinal));

        var filled = new Dictionary<string, string>(StringComparer.Ordinal);
        if (TryAlignSegments(shown, edited, markers, out var slots))
        {
            var builder = new StringBuilder(edited.Length + markers.Count * 8);
            var cursor = 0;
            for (var i = 0; i < markers.Count; i++)
            {
                var (start, end, name) = markers[i];
                var marker = shown[start..end];
                var (from, to) = slots[i];
                builder.Append(edited, cursor, from - cursor);
                var raw = edited[from..to];
                if (!string.Equals(raw, marker, StringComparison.Ordinal))
                {
                    var value = ValidateFilled(name, raw);
                    RecordFilled(filled, name, value);
                }
                builder.Append(marker);
                cursor = to;
            }
            builder.Append(edited, cursor, edited.Length - cursor);
            return new Result(builder.ToString(), filled);
        }

        var text = edited;
        var shownCounts = markers.GroupBy(m => shown[m.Start..m.End], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var editedCounts = Markers(edited).GroupBy(m => edited[m.Start..m.End], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        // Right to left, so the offsets of markers still to handle do not move.
        foreach (var (start, end, name) in markers.AsEnumerable().Reverse())
        {
            var marker = shown[start..end];
            if (editedCounts.GetValueOrDefault(marker) >= shownCounts[marker])
                continue;
            var before = shown[..start];
            var after = shown[end..];
            if (Locate(before, after, text) is not var (from, to))
                throw UnclearValue(name);
            var raw = text[from..to];
            if (string.Equals(raw, marker, StringComparison.Ordinal))
                continue;
            var value = ValidateFilled(name, raw);
            RecordFilled(filled, name, value);
            text = text[..from] + marker + text[to..];
            editedCounts[marker] = editedCounts.GetValueOrDefault(marker) + 1;
        }
        return new Result(text, filled);
    }

    private static bool TryAlignSegments(string shown, string edited,
        IReadOnlyList<(int Start, int End, string Name)> markers, out (int From, int To)[] slots)
    {
        slots = new (int From, int To)[markers.Count];
        var prefix = shown[..markers[0].Start];
        var suffix = shown[markers[^1].End..];
        if (!edited.StartsWith(prefix, StringComparison.Ordinal)
            || edited.Length - prefix.Length < suffix.Length
            || !edited.EndsWith(suffix, StringComparison.Ordinal))
            return false;

        var pos = prefix.Length;
        var endLimit = edited.Length - suffix.Length;
        for (var i = 0; i < markers.Count - 1; i++)
        {
            var literal = shown[markers[i].End..markers[i + 1].Start];
            if (literal.Length == 0)
                return false;
            var remaining = edited[pos..endLimit];
            var found = Unique(remaining, literal);
            if (found is null)
            {
                // When the same short separator (e.g. "、") appears between 3+ markers, check whether occurrences match literal count.
                var sameRemaining = 0;
                for (var j = i; j < markers.Count - 1; j++)
                    if (shown[markers[j].End..markers[j + 1].Start] == literal)
                        sameRemaining++;
                var first = remaining.IndexOf(literal, StringComparison.Ordinal);
                if (first < 0 || CountOccurrences(remaining, literal) != sameRemaining)
                    return false;
                found = first;
            }
            slots[i] = (pos, pos + found.Value);
            pos += found.Value + literal.Length;
        }
        slots[^1] = (pos, endLimit);
        return true;
    }

    private static int CountOccurrences(string text, string part)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(part, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += part.Length;
        }
        return count;
    }

    private static string ValidateFilled(string name, string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0)
            throw new InvalidOperationException($"「{name}」不能留空：要删除这项资料，请在机型资料中处理。");
        if (value.IndexOfAny(['\r', '\n']) >= 0 || value.Contains(Prefix, StringComparison.Ordinal))
            throw UnclearValue(name);
        return value;
    }

    private static void RecordFilled(Dictionary<string, string> filled, string name, string value)
    {
        if (filled.TryGetValue(name, out var existing) && !string.Equals(existing, value, StringComparison.Ordinal))
            throw new InvalidOperationException($"同一节中「{name}」填写了不同的值（「{existing}」与「{value}」），请统一后再保存。");
        filled[name] = value;
    }

    private static InvalidOperationException UnclearValue(string name) => new(
        $"无法判断「{name}」填的是什么：请只选中橘色的【待填：{name}】换成数值，或在待检查里按「填写」。");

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

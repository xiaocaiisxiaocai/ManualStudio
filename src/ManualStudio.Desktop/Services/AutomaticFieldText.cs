using System.Text;
using System.Text.RegularExpressions;
using ManualStudio.Core.Text;

namespace ManualStudio.Desktop.Services;

/// <summary>
/// Restores automatic fields after a person edits their resolved display text. Fields are protected by position: changing
/// or deleting a displayed value is rejected instead of baking one machine's value into shared content.
/// </summary>
public static partial class AutomaticFieldText
{
    private const int MaxTextLength = 32_768;
    private const int MaxFields = 128;
    private const int MaxOccurrencesPerField = 128;
    private const int MaxTransitions = 200_000;
    private const long MaxDistanceCells = 4_000_000;
    private const int Infinity = int.MaxValue / 4;

    [GeneratedRegex(@"\{(?=[ \t]*[^\s{}])([^{}\r\n]{1,40})\}")]
    private static partial Regex FieldRegex();

    public static string Restore(string sourceTemplate, string editedDisplay, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(sourceTemplate);
        ArgumentNullException.ThrowIfNull(editedDisplay);
        ArgumentNullException.ThrowIfNull(values);

        var matches = FieldRegex().Matches(sourceTemplate).Cast<Match>().ToList();
        if (matches.Count == 0)
            return editedDisplay;
        if (sourceTemplate.Length > MaxTextLength || editedDisplay.Length > MaxTextLength)
            throw Invalid("文字过长，无法可靠保护自动字段；请缩小本次编辑范围。");
        if (matches.Count > MaxFields)
            throw Invalid("自动字段过多，无法可靠映射；请拆分内容后再编辑。");

        var fields = new List<Field>(matches.Count);
        var literals = new List<string>(matches.Count + 1);
        var display = new StringBuilder(sourceTemplate.Length);
        var sourcePosition = 0;
        foreach (var match in matches)
        {
            var literal = sourceTemplate[sourcePosition..match.Index];
            literals.Add(literal);
            display.Append(literal);
            var key = match.Groups[1].Value.Trim();
            var shown = InlineText.Resolve(match.Value, name =>
                values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null);
            if (shown.Length == 0)
                throw Invalid($"自动填写项「{key}」尚无内容，请先在机型资料或公司资料中填写。");
            var start = display.Length;
            display.Append(shown);
            fields.Add(new Field(match.Value, key, shown, start, display.Length));
            sourcePosition = match.Index + match.Length;
        }
        literals.Add(sourceTemplate[sourcePosition..]);
        display.Append(literals[^1]);
        var originalDisplay = display.ToString();
        if (string.Equals(originalDisplay, editedDisplay, StringComparison.Ordinal))
            return sourceTemplate;

        var occurrences = fields.Select(field => FindOccurrences(editedDisplay, field)).ToList();
        var budget = new WorkBudget();
        var states = new List<AlignmentState[]>(fields.Count);
        var transitions = 0;

        var first = new AlignmentState[occurrences[0].Count];
        for (var i = 0; i < first.Length; i++)
        {
            var occurrence = occurrences[0][i];
            first[i] = new AlignmentState(Distance(literals[0], editedDisplay[..occurrence.Start], budget), 1, -1);
        }
        states.Add(first);

        for (var fieldIndex = 1; fieldIndex < fields.Count; fieldIndex++)
        {
            var current = new AlignmentState[occurrences[fieldIndex].Count];
            Array.Fill(current, AlignmentState.Unreachable);
            var previous = states[fieldIndex - 1];
            for (var currentIndex = 0; currentIndex < current.Length; currentIndex++)
            {
                var here = occurrences[fieldIndex][currentIndex];
                var bestCost = Infinity;
                var bestWays = 0;
                var bestPrevious = -1;
                for (var previousIndex = 0; previousIndex < previous.Length; previousIndex++)
                {
                    if (++transitions > MaxTransitions)
                        throw Invalid("自动字段位置过于重复，无法可靠判断；请减少重复值或缩小编辑范围。");
                    var before = occurrences[fieldIndex - 1][previousIndex];
                    if (previous[previousIndex].Cost >= Infinity || before.End > here.Start)
                        continue;
                    var literal = editedDisplay[before.End..here.Start];
                    var cost = previous[previousIndex].Cost + Distance(literals[fieldIndex], literal, budget);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestWays = previous[previousIndex].Ways;
                        bestPrevious = previousIndex;
                    }
                    else if (cost == bestCost)
                    {
                        bestWays = Math.Min(2, bestWays + previous[previousIndex].Ways);
                        bestPrevious = -1;
                    }
                }
                current[currentIndex] = new AlignmentState(bestCost, bestWays, bestPrevious);
            }
            states.Add(current);
        }

        var lastStates = states[^1];
        var finalCost = Infinity;
        var finalWays = 0;
        var finalIndex = -1;
        for (var i = 0; i < lastStates.Length; i++)
        {
            if (lastStates[i].Cost >= Infinity)
                continue;
            var occurrence = occurrences[^1][i];
            var cost = lastStates[i].Cost + Distance(literals[^1], editedDisplay[occurrence.End..], budget);
            if (cost < finalCost)
            {
                finalCost = cost;
                finalWays = lastStates[i].Ways;
                finalIndex = i;
            }
            else if (cost == finalCost)
            {
                finalWays = Math.Min(2, finalWays + lastStates[i].Ways);
                finalIndex = -1;
            }
        }
        if (finalIndex < 0 || finalWays != 1)
            throw Invalid("自动字段位置存在歧义，无法安全保存；请撤销本次编辑并分段修改普通文字。");

        var selected = new Occurrence[fields.Count];
        var selectedIndex = finalIndex;
        for (var fieldIndex = fields.Count - 1; fieldIndex >= 0; fieldIndex--)
        {
            selected[fieldIndex] = occurrences[fieldIndex][selectedIndex];
            selectedIndex = states[fieldIndex][selectedIndex].Previous;
        }

        var unsafeCost = MinimumUnsafeCost(originalDisplay, editedDisplay, fields);
        if (unsafeCost <= finalCost)
            throw Invalid("自动填写的内容被改动，请只修改周围说明；参数请到机型资料或公司资料中填写。");

        var restored = new StringBuilder(editedDisplay.Length + fields.Sum(field => field.Token.Length - field.Display.Length));
        var editedPosition = 0;
        for (var i = 0; i < fields.Count; i++)
        {
            restored.Append(editedDisplay, editedPosition, selected[i].Start - editedPosition);
            restored.Append(fields[i].Token);
            editedPosition = selected[i].End;
        }
        restored.Append(editedDisplay, editedPosition, editedDisplay.Length - editedPosition);
        return restored.ToString();
    }

    private static List<Occurrence> FindOccurrences(string edited, Field field)
    {
        var result = new List<Occurrence>();
        var position = 0;
        while (position <= edited.Length - field.Display.Length)
        {
            var found = edited.IndexOf(field.Display, position, StringComparison.Ordinal);
            if (found < 0)
                break;
            result.Add(new Occurrence(found, found + field.Display.Length));
            if (result.Count > MaxOccurrencesPerField)
                throw Invalid($"自动字段「{field.Key}」的显示值重复过多，无法可靠判断位置。");
            position = found + 1;
        }
        if (result.Count == 0)
            throw Invalid($"自动填写项「{field.Key}」被修改或删除，请到机型资料或公司资料中修改。");
        return result;
    }

    private static int Distance(string left, string right, WorkBudget budget)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
            return 0;
        var prefix = 0;
        while (prefix < left.Length && prefix < right.Length && left[prefix] == right[prefix])
            prefix++;
        var leftEnd = left.Length;
        var rightEnd = right.Length;
        while (leftEnd > prefix && rightEnd > prefix && left[leftEnd - 1] == right[rightEnd - 1])
        {
            leftEnd--;
            rightEnd--;
        }
        var leftLength = leftEnd - prefix;
        var rightLength = rightEnd - prefix;
        if (leftLength == 0 || rightLength == 0)
            return leftLength + rightLength;
        budget.Add((long)leftLength * rightLength);
        var previous = Enumerable.Range(0, rightLength + 1).ToArray();
        var current = new int[rightLength + 1];
        for (var i = 1; i <= leftLength; i++)
        {
            current[0] = i;
            for (var j = 1; j <= rightLength; j++)
            {
                var substitution = previous[j - 1] + (left[prefix + i - 1] == right[prefix + j - 1] ? 0 : 1);
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), substitution);
            }
            (previous, current) = (current, previous);
        }
        return previous[rightLength];
    }

    /// <summary>Minimum edit cost among interpretations that alter a protected field. Equal cost means ambiguity.</summary>
    private static int MinimumUnsafeCost(string original, string edited, IReadOnlyList<Field> fields)
    {
        var prefix = 0;
        while (prefix < original.Length && prefix < edited.Length && original[prefix] == edited[prefix])
            prefix++;
        var oldEnd = original.Length;
        var newEnd = edited.Length;
        while (oldEnd > prefix && newEnd > prefix && original[oldEnd - 1] == edited[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        foreach (var field in fields)
        {
            if (prefix > field.DisplayStart && prefix < field.DisplayEnd)
                prefix = field.DisplayStart;
            if (oldEnd > field.DisplayStart && oldEnd < field.DisplayEnd)
            {
                var extension = field.DisplayEnd - oldEnd;
                oldEnd = field.DisplayEnd;
                newEnd = Math.Min(edited.Length, newEnd + extension);
            }
        }
        var oldLength = oldEnd - prefix;
        var newLength = newEnd - prefix;
        if ((long)(oldLength + 1) * (newLength + 1) > MaxDistanceCells)
            throw Invalid("本次修改范围过大，无法证明自动字段未被改变；请分段修改普通文字。");

        var protectedCharacters = new bool[original.Length];
        var insideBoundary = new bool[original.Length + 1];
        foreach (var field in fields)
        {
            for (var i = field.DisplayStart; i < field.DisplayEnd; i++)
                protectedCharacters[i] = true;
            for (var i = field.DisplayStart + 1; i < field.DisplayEnd; i++)
                insideBoundary[i] = true;
        }

        var safePrevious = Enumerable.Repeat(Infinity, newLength + 1).ToArray();
        var unsafePrevious = Enumerable.Repeat(Infinity, newLength + 1).ToArray();
        safePrevious[0] = 0;
        for (var j = 1; j <= newLength; j++)
        {
            var boundary = prefix;
            if (insideBoundary[boundary])
                unsafePrevious[j] = Math.Min(unsafePrevious[j - 1], safePrevious[j - 1]) + 1;
            else
            {
                safePrevious[j] = safePrevious[j - 1] + 1;
                unsafePrevious[j] = unsafePrevious[j - 1] >= Infinity ? Infinity : unsafePrevious[j - 1] + 1;
            }
        }
        var safeCurrent = new int[newLength + 1];
        var unsafeCurrent = new int[newLength + 1];
        for (var i = 1; i <= oldLength; i++)
        {
            Array.Fill(safeCurrent, Infinity);
            Array.Fill(unsafeCurrent, Infinity);
            var originalIndex = prefix + i - 1;
            if (protectedCharacters[originalIndex])
                unsafeCurrent[0] = Math.Min(unsafePrevious[0], safePrevious[0]) + 1;
            else
            {
                safeCurrent[0] = safePrevious[0] + 1;
                unsafeCurrent[0] = unsafePrevious[0] >= Infinity ? Infinity : unsafePrevious[0] + 1;
            }
            for (var j = 1; j <= newLength; j++)
            {
                var same = original[originalIndex] == edited[prefix + j - 1];
                var protectedCharacter = protectedCharacters[originalIndex];
                var protectedInsertion = insideBoundary[prefix + i];

                if (!protectedCharacter || same)
                    safeCurrent[j] = Math.Min(safeCurrent[j], safePrevious[j - 1] + (same ? 0 : 1));
                if (!protectedCharacter)
                    safeCurrent[j] = Math.Min(safeCurrent[j], safePrevious[j] + 1);
                if (!protectedInsertion)
                    safeCurrent[j] = Math.Min(safeCurrent[j], safeCurrent[j - 1] + 1);

                unsafeCurrent[j] = Math.Min(unsafeCurrent[j], unsafePrevious[j - 1] + (same ? 0 : 1));
                unsafeCurrent[j] = Math.Min(unsafeCurrent[j], unsafePrevious[j] + 1);
                unsafeCurrent[j] = Math.Min(unsafeCurrent[j], unsafeCurrent[j - 1] + 1);
                if (protectedCharacter && !same)
                    unsafeCurrent[j] = Math.Min(unsafeCurrent[j], safePrevious[j - 1] + 1);
                if (protectedCharacter)
                    unsafeCurrent[j] = Math.Min(unsafeCurrent[j], safePrevious[j] + 1);
                if (protectedInsertion)
                    unsafeCurrent[j] = Math.Min(unsafeCurrent[j], safeCurrent[j - 1] + 1);
            }
            (safePrevious, safeCurrent) = (safeCurrent, safePrevious);
            (unsafePrevious, unsafeCurrent) = (unsafeCurrent, unsafePrevious);
        }
        return unsafePrevious[newLength];
    }

    private static InvalidOperationException Invalid(string message) => new(message);

    private sealed record Field(string Token, string Key, string Display, int DisplayStart, int DisplayEnd);
    private readonly record struct Occurrence(int Start, int End);
    private readonly record struct AlignmentState(int Cost, int Ways, int Previous)
    {
        public static readonly AlignmentState Unreachable = new(Infinity, 0, -1);
    }

    private sealed class WorkBudget
    {
        private long _cells;
        public void Add(long cells)
        {
            _cells += cells;
            if (_cells > MaxDistanceCells)
                throw Invalid("本次修改过于复杂，无法可靠保护自动字段；请分段修改普通文字。");
        }
    }
}

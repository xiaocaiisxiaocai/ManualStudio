namespace ManualStudio.Assembly;

public enum DiffKind
{
    Same,

    /// <summary>Only in the first text.</summary>
    Removed,

    /// <summary>Only in the second text.</summary>
    Added,
}

public sealed record DiffLine(DiffKind Kind, string Text);

/// <summary>Line-by-line comparison (longest common subsequence), e.g. a machine's version of a module against the library's.</summary>
public static class TextDiff
{
    public static IReadOnlyList<DiffLine> Lines(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        int n = before.Count, m = after.Count;
        var common = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                common[i, j] = before[i] == after[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);

        var result = new List<DiffLine>(n + m);
        int a = 0, b = 0;
        while (a < n && b < m)
        {
            if (before[a] == after[b])
            {
                result.Add(new DiffLine(DiffKind.Same, before[a]));
                a++;
                b++;
            }
            else if (common[a + 1, b] >= common[a, b + 1])
                result.Add(new DiffLine(DiffKind.Removed, before[a++]));
            else
                result.Add(new DiffLine(DiffKind.Added, after[b++]));
        }
        while (a < n)
            result.Add(new DiffLine(DiffKind.Removed, before[a++]));
        while (b < m)
            result.Add(new DiffLine(DiffKind.Added, after[b++]));
        return result;
    }

    /// <summary>A module's title and content as lines, for comparing versions.</summary>
    public static IReadOnlyList<string> ModuleLines(string title, IEnumerable<Core.Content.Block> blocks) =>
        [$"【標題】{title}", .. ManualText.Of(blocks).Split('\n')];
}

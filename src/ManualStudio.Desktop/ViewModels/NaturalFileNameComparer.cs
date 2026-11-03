namespace ManualStudio.Desktop.ViewModels;

/// <summary>
/// Orders file names the way people read them: "2" sorts before "10", letter case is ignored. Used so a batch upload
/// keeps the page order the operator sees in the file list rather than a raw ordinal order.
/// </summary>
internal sealed class NaturalFileNameComparer : IComparer<string?>
{
    public static readonly NaturalFileNameComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        var i = 0;
        var j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                var startX = i;
                var startY = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                var numberX = TrimZeros(x[startX..i]);
                var numberY = TrimZeros(y[startY..j]);
                if (numberX.Length != numberY.Length) return numberX.Length.CompareTo(numberY.Length);
                var numeric = string.CompareOrdinal(numberX, numberY);
                if (numeric != 0) return numeric;
                continue;
            }
            var letters = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
            if (letters != 0) return letters;
            i++;
            j++;
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }

    private static string TrimZeros(string digits)
    {
        var trimmed = digits.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }
}

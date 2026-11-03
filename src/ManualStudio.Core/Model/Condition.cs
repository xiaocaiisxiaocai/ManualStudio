using System.Text.Json.Serialization;

namespace ManualStudio.Core.Model;

/// <summary>
/// Feature condition on a module, template node or block, evaluated against <see cref="Machine.Features"/>.
/// Text form (used by the editor): bare or <c>+X</c> = required, <c>?X</c> = any-of, <c>-X</c> = excluded,
/// separated by spaces or commas, e.g. <c>Robot -讀碼</c>.
/// </summary>
public sealed class Condition
{
    public List<string> AllOf { get; set; } = [];
    public List<string> AnyOf { get; set; } = [];
    public List<string> NoneOf { get; set; } = [];

    [JsonIgnore]
    public bool IsEmpty => AllOf.Count == 0 && AnyOf.Count == 0 && NoneOf.Count == 0;

    public bool IsSatisfiedBy(IEnumerable<string> features)
    {
        var set = new HashSet<string>(features, StringComparer.OrdinalIgnoreCase);
        return AllOf.All(set.Contains)
            && (AnyOf.Count == 0 || AnyOf.Any(set.Contains))
            && !NoneOf.Any(set.Contains);
    }

    public Condition Clone() => new() { AllOf = [.. AllOf], AnyOf = [.. AnyOf], NoneOf = [.. NoneOf] };

    /// <summary>Parses the editor text form; returns null for blank input.</summary>
    public static Condition? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var condition = new Condition();
        var tokens = text.Split([' ', ',', '，', '、', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            var (list, name) = token[0] switch
            {
                '+' => (condition.AllOf, token[1..]),
                '?' => (condition.AnyOf, token[1..]),
                '-' => (condition.NoneOf, token[1..]),
                _ => (condition.AllOf, token),
            };
            if (name.Length > 0 && !list.Contains(name, StringComparer.OrdinalIgnoreCase))
                list.Add(name);
        }
        return condition.IsEmpty ? null : condition;
    }

    public override string ToString() =>
        string.Join(' ', AllOf.Concat(AnyOf.Select(x => "?" + x)).Concat(NoneOf.Select(x => "-" + x)));

    public static bool Allows(Condition? condition, IEnumerable<string> features) =>
        condition is null || condition.IsSatisfiedBy(features);
}

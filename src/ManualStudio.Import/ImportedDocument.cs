using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Import;

/// <summary>An old manual rebuilt as a section tree with structured blocks, ready to be mapped onto modules.</summary>
public sealed class ImportedDocument
{
    public string FileName { get; init; } = "";
    public List<ImportedSection> Sections { get; } = [];

    /// <summary>Picture bytes keyed by the placeholder asset names used in the blocks.</summary>
    public Dictionary<string, (byte[] Data, string Extension)> Images { get; } = [];

    /// <summary>Hard-coded values replaced by variables.</summary>
    public List<VariableReplacement> Replacements { get; } = [];

    /// <summary>Every distinct source-model reference and the variable assigned to it during reference import.</summary>
    public List<ImportedModelReference> Models { get; } = [];

    /// <summary>Import-time findings that require an explicit human decision before the imported content is trusted.</summary>
    public List<ImportFinding> Findings { get; } = [];

    /// <summary>Values found for each variable (e.g. 電源 → "3相 380V 50Hz"); multiple values require source-specific review.</summary>
    public Dictionary<string, List<string>> DetectedValues { get; } = [];

    public IEnumerable<ImportedSection> AllSections() => Sections.SelectMany(s => s.SelfAndDescendants());
}

public sealed class ImportedSection
{
    public int Level { get; set; }
    public string Title { get; set; } = "";

    /// <summary>Numbering as printed in the old manual, e.g. "3.1.4"; the new manual renumbers automatically.</summary>
    public string? OriginalNumber { get; set; }

    public List<Block> Blocks { get; } = [];
    public List<ImportedSection> Children { get; } = [];
    public ModuleType Type { get; set; } = ModuleType.Text;

    public bool HasContent => Blocks.Count > 0;

    public string PlainText => string.Join("\n", Blocks.SelectMany(b => b.Texts()));

    public IEnumerable<ImportedSection> SelfAndDescendants()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var section in child.SelfAndDescendants())
                yield return section;
    }
}

public sealed record VariableReplacement(string Section, string Original, string Variable);

public sealed record ImportedModelReference(string Original, string Variable);

public sealed record ImportFinding(string Code, string Section, string Message);

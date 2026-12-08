using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

/// <summary>A completeness or review issue found while rendering a manual.</summary>
public sealed record Issue(IssueSeverity Severity, string Code, string Message, int? NodeId = null, int? ModuleId = null)
{
    /// <summary>For <c>variable.missing</c>: the names of the data still to fill in, so the issue can offer to fill them.</summary>
    public IReadOnlyList<string> Missing { get; init; } = [];
}

public sealed class RenderOptions
{
    /// <summary>Company-level variables from settings.</summary>
    public IReadOnlyDictionary<string, string> GlobalVariables { get; init; } = new Dictionary<string, string>();

    public DateTime Date { get; init; } = DateTime.Today;

    /// <summary>When set, image blocks whose asset is missing are reported.</summary>
    public Func<string, bool>? AssetExists { get; init; }

}

/// <summary>A manual with numbering assigned, conditions applied and variables substituted. Input to exporters and previews.</summary>
public sealed class RenderedManual
{
    public string Language { get; init; } = ManualLanguages.Source;
    public string Title { get; init; } = "";
    public string ManualNo { get; init; } = "";
    public string Version { get; init; } = "";
    public string MachineCode { get; init; } = "";
    public string MachineName { get; init; } = "";
    public DateTime Date { get; init; }
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>();
    public List<RenderedSection> Sections { get; init; } = [];

    public IEnumerable<RenderedSection> AllSections() => Sections.SelectMany(s => s.SelfAndDescendants());
}

public sealed class RenderedSection
{
    public int NodeId { get; init; }

    /// <summary>"3.2" style number, or null for unnumbered sections.</summary>
    public string? Number { get; init; }

    /// <summary>1 for top-level sections.</summary>
    public int Level { get; init; }

    public string Title { get; init; } = "";
    public List<Block> Blocks { get; init; } = [];
    public List<RenderedSection> Children { get; init; } = [];
    public int? ModuleId { get; init; }
    public int? ModuleVersion { get; init; }
    public ModuleType? ModuleType { get; init; }
    public ModuleScope? ModuleScope { get; init; }
    public NodeMode? Mode { get; init; }

    /// <summary>
    /// A chapter's own text: the first section of a chapter whose title is empty or repeats the chapter title. It has no
    /// heading or number of its own, so the Word shows 「2 動作概述」 followed directly by its text.
    /// </summary>
    public bool IsLead { get; init; }

    /// <summary>Parent chapter title/heading for lead sections whose own Title may be blank.</summary>
    public string? ChapterTitle { get; init; }
    public string? ChapterHeading { get; init; }

    public string Heading => Number is null ? Title : $"{Number} {Title}";

    /// <summary>Human-readable title for issue messages, falling back to the chapter title for blank lead sections.</summary>
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? (ChapterTitle ?? "") : Title;

    /// <summary>Non-empty heading for AI review and issue attribution.</summary>
    public string EffectiveHeading => string.IsNullOrWhiteSpace(Heading) ? (ChapterHeading ?? DisplayTitle) : Heading;

    public IEnumerable<RenderedSection> SelfAndDescendants()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var section in child.SelfAndDescendants())
                yield return section;
    }
}

public sealed record RenderResult(RenderedManual Manual, IReadOnlyList<Issue> Issues)
{
    public bool HasErrors => Issues.Any(i => i.Severity == IssueSeverity.Error);
}

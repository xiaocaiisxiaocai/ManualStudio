using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ManualStudio.Assembly;
using ManualStudio.Core.Model;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>One row of the manual structure tree.</summary>
public sealed partial class NodeViewModel(ManualNode node, NodeViewModel? parent) : ViewModelBase
{
    public ManualNode Node { get; } = node;
    public NodeViewModel? Parent { get; } = parent;
    public ObservableCollection<NodeViewModel> Children { get; } = [];
    public bool IsChapter => Node.Kind == NodeKind.Chapter;

    [ObservableProperty]
    public partial string Number { get; set; } = "";

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    public partial string Badge { get; set; } = "";

    /// <summary>"⚠" when the render reported warnings or errors for this node.</summary>
    [ObservableProperty]
    public partial string Marker { get; set; } = "";

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsExcluded { get; set; }

    public IEnumerable<NodeViewModel> SelfAndDescendants()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var node in child.SelfAndDescendants())
                yield return node;
    }
}

public sealed class LibraryItemViewModel(Module module, string ownerLabel, string? displayTitle = null)
{
    public Module Module { get; } = module;
    public string Title => displayTitle ?? Module.Title;
    public string TypeLabel => Labels.Of(Module.Type);
    public string ScopeLabel => ownerLabel;
    public string Detail => $"{Module.Key} · v{Module.Version}";
}

public sealed class IssueViewModel(Issue issue)
{
    public Issue Issue { get; } = issue;
    public bool IsAi => Issue.Code.StartsWith("ai.", StringComparison.Ordinal);
    public string Severity => IsAi ? "AI " + Labels.Of(Issue.Severity) : Labels.Of(Issue.Severity);
    public string Message => Issue.Message;

    public string Color => IsAi ? "#7C3AED" : Issue.Severity switch
    {
        IssueSeverity.Error => "#B91C1C",
        IssueSeverity.Warning => "#B45309",
        _ => "#2563EB",
    };
}

/// <summary>Editor for a chapter node: only its title and whether it is numbered.</summary>
public sealed partial class ChapterEditorViewModel(ManualNode node, string? displayTitle = null) : ViewModelBase
{
    private readonly string _originalTitle = displayTitle ?? node.Title ?? "";
    public ManualNode Node { get; } = node;

    [ObservableProperty]
    public partial string Title { get; set; } = displayTitle ?? node.Title ?? "";

    [ObservableProperty]
    public partial bool Numbered { get; set; } = node.Numbered;

    public bool IsDirty => Title != _originalTitle || Numbered != Node.Numbered;

    /// <summary>
    /// A chapter has no body of its own: its text lives in the sections under it. This adds one and opens it for writing,
    /// so adjusting an empty chapter does not end at a title box.
    /// </summary>
    public CommunityToolkit.Mvvm.Input.IAsyncRelayCommand? AddSectionCommand { get; init; }
}

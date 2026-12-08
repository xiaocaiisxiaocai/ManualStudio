using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ManualStudio.Assembly;
using ManualStudio.Core.Model;
using ManualStudio.Import;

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

    /// <summary>Missing data and the manual number are filled in right from the list.</summary>
    public bool CanFill => Issue.Code == "manual.no-number" || Issue.Code == "variable.missing" && Issue.Missing.Count > 0;

    /// <summary>Supply, air pressure or model written differently in several places: unified from the list in one go.</summary>
    public VariableDetector.Kind? UnifyKind => Issue.Code != "content.conflict" ? null
        : Issue.Message.StartsWith("出现不同电压", StringComparison.Ordinal) ? VariableDetector.Kind.Power
        : Issue.Message.StartsWith("出现不同气压", StringComparison.Ordinal) ? VariableDetector.Kind.Air
        : Issue.Message.StartsWith("出现其他型号", StringComparison.Ordinal) ? VariableDetector.Kind.Model
        : null;

    public bool CanUnify => UnifyKind is not null;

    /// <summary>Buttons without a description: the AI drafts them for the whole manual.</summary>
    public bool CanDraft => Issue.Code == "screen.element-undescribed";

    /// <summary>The short tag shown in the 待检查 list.</summary>
    public string Tag => Issue.Code switch
    {
        "content.pending" or "screen.element-unreviewed" => "待确认",
        "content.conflict" or "ai.review" => IsAi ? "AI 意见" : "不一致",
        "variable.missing" or "asset.missing" or "screen.no-image" or "manual.no-number" => "缺资料",
        "screen.element-undescribed" => "缺说明",
        "module.empty" or "chapter.empty" => "无内容",
        "review.simplified" => "简体字",
        var code when code.StartsWith("review.ocr", StringComparison.Ordinal) => "新文字",
        var code when code.StartsWith("review.", StringComparison.Ordinal) => "校对",
        _ => Issue.Severity == IssueSeverity.Error ? "错误" : "提醒",
    };

    public string TagColor => Issue.Code switch
    {
        "content.pending" or "screen.element-unreviewed" => "#B45309",
        "content.conflict" or "ai.review" => "#B91C1C",
        _ => Issue.Severity == IssueSeverity.Error ? "#B91C1C" : "#2563EB",
    };

    public string TagBackground => Issue.Code switch
    {
        "content.pending" or "screen.element-unreviewed" => "#FEF3C7",
        "content.conflict" or "ai.review" => "#FEE2E2",
        _ => Issue.Severity == IssueSeverity.Error ? "#FEE2E2" : "#DBEAFE",
    };

    /// <summary>Where it is: the section heading when the issue belongs to one.</summary>
    public string Where { get; init; } = "";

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
    private string _originalTitle = displayTitle ?? node.Title ?? "";
    private bool _originalNumbered = node.Numbered;
    public ManualNode Node { get; } = node;

    [ObservableProperty]
    public partial string Title { get; set; } = displayTitle ?? node.Title ?? "";

    [ObservableProperty]
    public partial bool Numbered { get; set; } = node.Numbered;

    public bool IsDirty => Title != _originalTitle || Numbered != _originalNumbered;

    public void AcceptSaved()
    {
        _originalTitle = Title;
        _originalNumbered = Numbered;
    }

    /// <summary>
    /// A chapter has no body of its own: its text lives in the sections under it. This adds one and opens it for writing,
    /// so adjusting an empty chapter does not end at a title box.
    /// </summary>
    public CommunityToolkit.Mvvm.Input.IAsyncRelayCommand? AddSectionCommand { get; init; }
}

/// <summary>One step of the progress row: done steps are green with a check mark.</summary>
public sealed class StepViewModel(string text, bool done, bool showArrow = true)
{
    public string Text { get; } = (done ? "✓ " : "") + text;
    public bool Done { get; } = done;
    public bool ShowArrow { get; } = showArrow;
}

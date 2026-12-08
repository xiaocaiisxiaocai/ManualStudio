using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Assembly;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>A section remains in the document flow while its own controls are open.</summary>
public sealed partial class PreviewSectionViewModel(WorkbenchViewModel owner, RenderedSection section) : ViewModelBase
{
    public RenderedSection Section { get; } = section;
    /// <summary>A chapter's own text shows no heading of its own, exactly like the Word.</summary>
    public string Heading => Section.IsLead ? "" : Section.Heading;
    public double HeadingSize => Section.Level == 1 ? 22 : 17;
    public bool IsEmpty => Section.Blocks.Count == 0 && Section.Children.Count == 0;
    /// <summary>An empty chapter offers 写正文 in place of a dead 「暂无内容」.</summary>
    public bool IsEmptyChapter => IsEmpty && Section.ModuleId is null;
    public bool IsEmptySection => IsEmpty && Section.ModuleId is not null;
    /// <summary>Maintained in the module library; 调整 opens it there and every manual using it follows the change.</summary>
    public bool IsShared { get; init; }

    /// <summary>Every section with content of its own can be clicked and edited; an empty chapter offers 写正文 instead.</summary>
    public bool CanEdit => !IsEmptyChapter;
    [RelayCommand] private Task WriteAsync() => owner.AddSectionToChapterAsync(Section.NodeId);
    [ObservableProperty] public partial bool IsAdjusting { get; set; }
    [ObservableProperty] public partial ViewModelBase? Editor { get; set; }
    [RelayCommand] private Task AdjustAsync() => owner.BeginPreviewEditAsync(Section.NodeId);
    [RelayCommand] private Task SaveAsync() => owner.SaveEditorCommand.ExecuteAsync(null);
    [RelayCommand] private void Cancel() => owner.CancelPreviewEdit();
    [RelayCommand] private Task CancelWithConfirmAsync() => owner.CancelPreviewEditWithConfirmAsync();
    [RelayCommand] private Task ConvertToLocalAsync() => owner.ConvertInlineSectionToLocalAsync(Section.NodeId);

    /// <summary>What still needs a person in this section, shown under its heading (there is no separate issue list).</summary>
    public ObservableCollection<IssueViewModel> Problems { get; } = [];
    public bool HasProblems => Problems.Count > 0;
    internal void ProblemsChanged() => OnPropertyChanged(nameof(HasProblems));
}

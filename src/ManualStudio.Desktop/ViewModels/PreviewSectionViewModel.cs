using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Assembly;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>A section remains in the document flow while its own controls are open.</summary>
public sealed partial class PreviewSectionViewModel(WorkbenchViewModel owner, RenderedSection section) : ViewModelBase
{
    public RenderedSection Section { get; } = section;
    public double HeadingSize => Section.Level == 1 ? 22 : 17;
    public bool IsEmpty => Section.Blocks.Count == 0 && Section.Children.Count == 0;
    [ObservableProperty] public partial bool IsAdjusting { get; set; }
    [ObservableProperty] public partial ViewModelBase? Editor { get; set; }
    [RelayCommand] private Task AdjustAsync() => owner.BeginPreviewEditAsync(Section.NodeId);
    [RelayCommand] private Task SaveAsync() => owner.SaveEditorCommand.ExecuteAsync(null);
    [RelayCommand] private void Cancel() => owner.CancelPreviewEdit();
}

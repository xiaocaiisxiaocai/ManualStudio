using Avalonia.Controls;
using Avalonia.Interactivity;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class ReviewWorkspaceView : UserControl
{
    public ReviewWorkspaceView() => InitializeComponent();

    private async void OnAccept(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ReviewOperationDto operation } && DataContext is ReviewWorkspaceViewModel vm)
            await vm.AcceptCommand.ExecuteAsync(operation);
    }

    private async void OnAcceptEdited(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ReviewOperationDto operation } && DataContext is ReviewWorkspaceViewModel vm)
            await vm.AcceptEditedCommand.ExecuteAsync(operation);
    }

    private async void OnReject(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ReviewOperationDto operation } && DataContext is ReviewWorkspaceViewModel vm)
            await vm.RejectCommand.ExecuteAsync(operation);
    }

    private void OnOpenArtifact(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ReviewArtifactDto artifact } && DataContext is ReviewWorkspaceViewModel vm)
            vm.OpenArtifactCommand.Execute(artifact);
    }

    private async void OnSuggest(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ReviewOperationDto operation } && DataContext is ReviewWorkspaceViewModel vm)
            await vm.SuggestAnswersCommand.ExecuteAsync(operation);
    }

    private void OnStartRewrite(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ReviewOperationDto operation } && DataContext is ReviewWorkspaceViewModel vm)
            vm.StartRewriteCommand.Execute(operation);
    }
}

using Avalonia.Controls;
using Avalonia.Interactivity;
using ManualStudio.Core.Content;

namespace ManualStudio.Desktop.Views;

/// <summary>The text box for a run of text; the buttons apply <see cref="MarkdownEditing"/> to the current selection.</summary>
public partial class MarkdownTextBox : UserControl
{
    public MarkdownTextBox() => InitializeComponent();

    private void Apply(Func<string, int, int, MarkdownEditing.Result> edit)
    {
        var result = edit(Editor.Text ?? "", Editor.SelectionStart, Editor.SelectionEnd);
        Editor.Text = result.Text;
        Editor.SelectionStart = result.SelectionStart;
        Editor.SelectionEnd = result.SelectionEnd;
        Editor.Focus();
    }

    private void OnBold(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.Bold);
    private void OnHeading(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.Heading);
    private void OnList(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.List);
    private void OnNotice(object? sender, RoutedEventArgs e) => Apply((text, start, end) => MarkdownEditing.Notice(text, start, end));
}

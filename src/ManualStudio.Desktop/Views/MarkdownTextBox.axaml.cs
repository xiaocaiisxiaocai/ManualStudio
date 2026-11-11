using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ManualStudio.Core.Content;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

/// <summary>
/// The text box for a run of text. It shows the effect of the marks instead of the marks themselves
/// (<see cref="MarkdownMarkGenerator"/>, <see cref="MarkdownColorizer"/>); the buttons apply <see cref="MarkdownEditing"/>
/// to the selection. The text is kept in sync with <see cref="TextRunBlockViewModel.Markdown"/> both ways.
/// </summary>
public partial class MarkdownTextBox : UserControl
{
    private TextRunBlockViewModel? _model;
    private bool _syncing;

    public MarkdownTextBox()
    {
        InitializeComponent();
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.HighlightCurrentLine = false;
        var view = Editor.TextArea.TextView;
        view.ElementGenerators.Add(new MarkdownMarkGenerator());
        view.LineTransformers.Add(new MarkdownColorizer(
            () => new Typeface(Editor.FontFamily, FontStyle.Normal, FontWeight.Bold), () => Editor.FontSize));
        Editor.TextChanged += (_, _) =>
        {
            if (!_syncing && _model is not null && _model.Markdown != Editor.Text)
                _model.Markdown = Editor.Text;
        };
        DataContextChanged += (_, _) => Attach(DataContext as TextRunBlockViewModel);
    }

    private void Attach(TextRunBlockViewModel? model)
    {
        if (_model is not null)
            _model.PropertyChanged -= ModelChanged;
        _model = model;
        if (_model is null)
            return;
        _model.PropertyChanged += ModelChanged;
        ShowModelText();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TextRunBlockViewModel.Markdown))
            ShowModelText();
    }

    private void ShowModelText()
    {
        if (_model is null || Editor.Text == _model.Markdown)
            return;
        _syncing = true;
        try
        {
            Editor.Text = _model.Markdown;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void Apply(Func<string, int, int, MarkdownEditing.Result> edit)
    {
        var start = Editor.SelectionStart;
        var result = edit(Editor.Text, start, start + Editor.SelectionLength);
        // Replacing through the document keeps the change in the undo history.
        Editor.Document.Replace(0, Editor.Document.TextLength, result.Text);
        Editor.Select(result.SelectionStart, result.SelectionEnd - result.SelectionStart);
        Editor.TextArea.Focus();
    }

    private void OnBold(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.Bold);
    private void OnHeading(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.Heading);
    private void OnList(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.List);
    private void OnNotice(object? sender, RoutedEventArgs e) => Apply((text, start, end) => MarkdownEditing.Notice(text, start, end));
}

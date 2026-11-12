using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using ManualStudio.Core.Content;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

/// <summary>
/// The text box for a run of text. It shows the effect of the marks instead of the marks themselves
/// (<see cref="MarkdownMarkGenerator"/>, <see cref="MarkdownColorizer"/>). Formatting is offered where the user is:
/// a bar floating over the selection, the right-click menu and Ctrl+B, all applying <see cref="MarkdownEditing"/>.
/// The text is kept in sync with <see cref="TextRunBlockViewModel.Markdown"/> both ways.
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
        Editor.TextArea.SelectionChanged += (_, _) => UpdateFormatBar();
        Editor.TextArea.LostFocus += (_, _) => FormatBar.IsOpen = false;
        Editor.TextArea.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => Attach(DataContext as TextRunBlockViewModel);
        DetachedFromVisualTree += (_, _) => FormatBar.IsOpen = false;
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

    /// <summary>Shows the format bar just above the start of the selection, or hides it when nothing is selected.</summary>
    private void UpdateFormatBar()
    {
        if (Editor.SelectionLength == 0)
        {
            FormatBar.IsOpen = false;
            return;
        }
        var view = Editor.TextArea.TextView;
        view.EnsureVisualLines();
        var location = Editor.Document.GetLocation(Editor.SelectionStart);
        var top = view.GetVisualPosition(new TextViewPosition(location), VisualYPosition.LineTop) - view.ScrollOffset;
        FormatBar.PlacementTarget = view;
        FormatBar.PlacementRect = new Rect(Math.Max(0, top.X), Math.Max(0, top.Y), 1, 1);
        FormatBar.IsOpen = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.B && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            Apply(MarkdownEditing.Bold);
            e.Handled = true;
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
        UpdateFormatBar();
    }

    private void OnBold(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.Bold);
    private void OnHeading(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.Heading);
    private void OnList(object? sender, RoutedEventArgs e) => Apply(MarkdownEditing.List);
    private void OnNotice(object? sender, RoutedEventArgs e) => Apply((text, start, end) => MarkdownEditing.Notice(text, start, end));
    private void OnCut(object? sender, RoutedEventArgs e) => Editor.Cut();
    private void OnCopy(object? sender, RoutedEventArgs e) => Editor.Copy();
    private void OnPaste(object? sender, RoutedEventArgs e) => Editor.Paste();
}

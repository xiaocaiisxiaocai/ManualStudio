using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
    private bool _snapping;
    private int _lastCaret;

    public MarkdownTextBox()
    {
        InitializeComponent();
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.HighlightCurrentLine = false;
        var view = Editor.TextArea.TextView;
        view.ElementGenerators.Add(new MarkdownMarkGenerator());
        view.ElementGenerators.Add(new FieldPillGenerator(
            () => _model?.Owner.HasFieldDisplay == true,
            key => _model?.ResolveField(key),
            key => _ = FillFieldSafeAsync(key),
            () => Editor.FontSize));
        view.LineTransformers.Add(new MarkdownColorizer(
            () => new Typeface(Editor.FontFamily, FontStyle.Normal, FontWeight.Bold), () => Editor.FontSize));
        Editor.TextChanged += (_, _) =>
        {
            if (!_syncing && _model is not null && _model.Markdown != Editor.Text)
                _model.Markdown = Editor.Text;
        };
        Editor.TextArea.SelectionChanged += (_, _) => UpdateFormatBar();
        Editor.TextArea.Caret.PositionChanged += (_, _) => SnapCaret();
        Editor.TextArea.LostFocus += (_, _) => FormatBar.IsOpen = false;
        Editor.TextArea.TextView.ScrollOffsetChanged += (_, _) => FormatBar.IsOpen = false;
        Editor.TextArea.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => Attach(DataContext as TextRunBlockViewModel);
        DetachedFromVisualTree += (_, _) =>
        {
            FormatBar.IsOpen = false;
            Unsubscribe(_model);
        };
    }

    private bool _focusedOnce;

    /// <summary>Opening a section for editing puts the caret in its first text box, at the end, so typing can start at once.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // A box that was hidden (collapsed editor area) gets its size when it appears.
        if (!_focusedOnce && change.Property == BoundsProperty && change.GetOldValue<Rect>().Height == 0 && change.GetNewValue<Rect>().Height > 0)
            Dispatcher.UIThread.Post(FocusIfFirst, DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe(_model);
        if (!_focusedOnce)
            Dispatcher.UIThread.Post(FocusIfFirst, DispatcherPriority.Loaded);
    }

    private void FocusIfFirst()
    {
        if (_focusedOnce || !IsEffectivelyVisible || this.FindAncestorOfType<InlineSectionEditorView>() is not { } owner
            || owner.GetVisualDescendants().OfType<MarkdownTextBox>().FirstOrDefault() != this)
            return;
        _focusedOnce = true;
        Editor.TextArea.Focus();
        Editor.CaretOffset = Editor.Document.TextLength;
        _lastCaret = Editor.CaretOffset;
    }

    private bool HasFieldPills => _model?.Owner.HasFieldDisplay == true;

    /// <summary>A caret that lands inside a hidden mark (mouse, Home, selection) is moved to its edge.</summary>
    private void SnapCaret()
    {
        if (_snapping)
            return;
        var current = Editor.CaretOffset;
        if (Editor.SelectionLength == 0)
        {
            var snapped = MarkdownKeys.Snap(Editor.Text, _lastCaret, current, treatFieldsAsAtomic: HasFieldPills);
            if (snapped != current)
            {
                _snapping = true;
                try { Editor.CaretOffset = snapped; }
                finally { _snapping = false; }
            }
        }
        _lastCaret = Editor.CaretOffset;
    }

    private void Attach(TextRunBlockViewModel? model)
    {
        if (!ReferenceEquals(_model, model))
            _focusedOnce = false;
        Unsubscribe(_model);
        _model = model;
        if (_model is null)
            return;
        Subscribe(_model);
        ShowModelText();
        Editor.TextArea.TextView.Redraw();
    }

    private void Subscribe(TextRunBlockViewModel? model)
    {
        if (model is null) return;
        model.PropertyChanged -= ModelChanged;
        model.PropertyChanged += ModelChanged;
        model.Owner.FieldValuesChanged -= OnFieldValuesChanged;
        model.Owner.FieldValuesChanged += OnFieldValuesChanged;
    }

    private void Unsubscribe(TextRunBlockViewModel? model)
    {
        if (model is null) return;
        model.PropertyChanged -= ModelChanged;
        model.Owner.FieldValuesChanged -= OnFieldValuesChanged;
    }

    private void OnFieldValuesChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            Editor.TextArea.TextView.Redraw();
        else
            Dispatcher.UIThread.Post(() => Editor.TextArea.TextView.Redraw());
    }

    private async Task FillFieldSafeAsync(string key)
    {
        if (_model is null) return;
        try
        {
            await _model.FillFieldAsync(key);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
        }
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
        if (e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control)
        {
            Apply(MarkdownEditing.Bold);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None || Editor.SelectionLength != 0)
            return;
        var text = Editor.Text;
        var caret = Editor.CaretOffset;
        var atomicFields = HasFieldPills;
        switch (e.Key)
        {
            case Key.Enter:
                Handle(e, MarkdownKeys.Enter(text, caret, text.Contains("\r\n") ? "\r\n" : "\n"));
                break;
            case Key.Back:
                Handle(e, MarkdownKeys.Backspace(text, caret, treatFieldsAsAtomic: atomicFields));
                break;
            case Key.Delete:
                Handle(e, MarkdownKeys.Delete(text, caret, treatFieldsAsAtomic: atomicFields));
                break;
            case Key.Left or Key.Right:
                var moved = MarkdownKeys.Move(text, caret, e.Key == Key.Left ? -1 : 1, treatFieldsAsAtomic: atomicFields);
                if (moved != caret)
                {
                    Editor.CaretOffset = moved;
                    _lastCaret = moved;
                }
                e.Handled = true;
                break;
        }
    }

    private void Handle(KeyEventArgs e, MarkdownEdit? edit)
    {
        if (edit is null)
            return;
        Replace(edit.Value.Text, edit.Value.Caret);
        e.Handled = true;
    }

    /// <summary>Writes the new text into the document as one small change, so undo and the caret stay natural.</summary>
    private void Replace(string text, int caret)
    {
        var old = Editor.Text;
        var prefix = 0;
        while (prefix < old.Length && prefix < text.Length && old[prefix] == text[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < old.Length - prefix && suffix < text.Length - prefix
               && old[old.Length - 1 - suffix] == text[text.Length - 1 - suffix])
            suffix++;
        _snapping = true;
        try
        {
            Editor.Document.Replace(prefix, old.Length - prefix - suffix, text[prefix..(text.Length - suffix)]);
            Editor.CaretOffset = Math.Clamp(caret, 0, Editor.Document.TextLength);
        }
        finally
        {
            _snapping = false;
        }
        _lastCaret = Editor.CaretOffset;
    }

    private void Apply(Func<string, int, int, MarkdownEditing.Result> edit)
    {
        var start = Editor.SelectionStart;
        var result = edit(Editor.Text, start, start + Editor.SelectionLength);
        Replace(result.Text, result.SelectionEnd);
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

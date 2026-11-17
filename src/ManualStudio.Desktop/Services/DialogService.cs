using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Desktop.Views;

namespace ManualStudio.Desktop.Services;

public sealed record Choice(string Label, object Value)
{
    public override string ToString() => Label;
}

public sealed record FormResult(string Text, object? Choice);

/// <summary>What to do with AI-generated content.</summary>
public enum DraftDecision
{
    Replace,
    Append,
}

/// <summary>What a page should do with unsaved edits: save them, throw them away, or stay where it is.</summary>
public enum SaveDecision
{
    Save,
    Discard,
    Cancel,
}

public interface IDialogService
{
    Task<string?> PickImageAsync();
    Task<string?> PickWordTemplateAsync();

    /// <summary>Opens a single file of the given kind, e.g. ("Word 文件", ["*.doc", "*.docx"]).</summary>
    Task<string?> PickFileAsync(string title, string kind, IReadOnlyList<string> patterns);

    /// <summary>Opens several files of the given kind; empty when cancelled.</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string title, string kind, IReadOnlyList<string> patterns);

    Task<string?> SaveWordAsync(string suggestedName, string? startFolder);
    Task<string?> SaveFileAsync(string title, string suggestedName, string kind, string extension, string? startFolder);
    Task<string?> PickFolderAsync(string title, string? startFolder);
    Task<bool> ConfirmAsync(string title, string message, string okText = "确定");

    /// <summary>Asks what to do with unsaved edits: save, discard or cancel (stay on the current page/record).</summary>
    Task<SaveDecision> AskSaveAsync(string title, string message);

    Task ShowMessageAsync(string title, string message);

    /// <summary>Asks for a line of text and, when <paramref name="choices"/> is given, a selection.</summary>
    Task<FormResult?> AskAsync(string title, string? textLabel, string initialText = "", string? choiceLabel = null, IReadOnlyList<Choice>? choices = null);

    /// <summary>Asks for optional text: confirming empty input returns an empty string; cancelling returns null.</summary>
    Task<FormResult?> AskOptionalTextAsync(string title, string textLabel, string initialText = "") =>
        AskAsync(title, textLabel, initialText);

    /// <summary>Shows a long text for reading or editing; returns the edited text, or null when cancelled.</summary>
    Task<string?> EditTextAsync(string title, string? message, string text, bool readOnly = false);

    /// <summary>Shows a line comparison: removed lines in red, added lines in green.</summary>
    Task ShowDiffAsync(string title, string legend, IReadOnlyList<DiffLine> lines);

    /// <summary>Previews AI-generated blocks with their warnings; null means discard.</summary>
    Task<DraftDecision?> ReviewDraftAsync(string title, IReadOnlyList<Block> blocks, IReadOnlyList<string> warnings, bool canAppend);

    void OpenWithShell(string path);
}

/// <summary>Dialogs owned by the main window. Small forms are built in code to keep them uniform.</summary>
public sealed class DialogService(Window owner) : IDialogService
{
    private static readonly FilePickerFileType WordFiles = new("Word 文件") { Patterns = ["*.docx"] };

    public async Task<string?> PickImageAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择图片",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("图片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif"] }],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickWordTemplateAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 Word 模板",
            AllowMultiple = false,
            FileTypeFilter = [WordFiles],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickFileAsync(string title, string kind, IReadOnlyList<string> patterns)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(kind) { Patterns = [.. patterns] }],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(string title, string kind, IReadOnlyList<string> patterns)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(kind) { Patterns = [.. patterns] }],
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public async Task<string?> SaveWordAsync(string suggestedName, string? startFolder)
    {
        var options = new FilePickerSaveOptions
        {
            Title = "导出 Word",
            SuggestedFileName = suggestedName,
            DefaultExtension = "docx",
            FileTypeChoices = [WordFiles],
        };
        if (startFolder is not null)
            options.SuggestedStartLocation = await owner.StorageProvider.TryGetFolderFromPathAsync(startFolder);
        var file = await owner.StorageProvider.SaveFilePickerAsync(options);
        return file?.TryGetLocalPath();
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName, string kind, string extension, string? startFolder)
    {
        var options = new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [$"*.{extension}"] }],
        };
        if (startFolder is not null)
            options.SuggestedStartLocation = await owner.StorageProvider.TryGetFolderFromPathAsync(startFolder);
        var file = await owner.StorageProvider.SaveFilePickerAsync(options);
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string title, string? startFolder)
    {
        var options = new FolderPickerOpenOptions { Title = title, AllowMultiple = false };
        if (startFolder is not null)
            options.SuggestedStartLocation = await owner.StorageProvider.TryGetFolderFromPathAsync(startFolder);
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(options);
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<bool> ConfirmAsync(string title, string message, string okText = "确定") =>
        await ShowFormAsync(title, message, null, "", null, null, okText, showCancel: true) is not null;

    /// <summary>A three-button prompt. The default button saves; "取消" means the caller must abort its action.</summary>
    public async Task<SaveDecision> AskSaveAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = owner.FontFamily,
        };
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 });
        var result = SaveDecision.Cancel;
        Button Make(string text, SaveDecision decision, bool isDefault, bool isCancel)
        {
            var button = new Button { Content = text, MinWidth = 88, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.IsDefault = isDefault;
            button.IsCancel = isCancel;
            button.Click += (_, _) =>
            {
                result = decision;
                dialog.Close();
            };
            return button;
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Make("保存", SaveDecision.Save, isDefault: true, isCancel: false));
        buttons.Children.Add(Make("不保存", SaveDecision.Discard, isDefault: false, isCancel: false));
        buttons.Children.Add(Make("取消", SaveDecision.Cancel, isDefault: false, isCancel: true));
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Opened += (_, _) => buttons.Children[0].Focus();
        await dialog.ShowDialog(owner);
        return result;
    }

    public async Task ShowMessageAsync(string title, string message) =>
        await ShowFormAsync(title, message, null, "", null, null, "确定", showCancel: false);

    public Task<FormResult?> AskAsync(string title, string? textLabel, string initialText = "", string? choiceLabel = null, IReadOnlyList<Choice>? choices = null) =>
        ShowFormAsync(title, null, textLabel, initialText, choiceLabel, choices, "确定", showCancel: true);

    public Task<FormResult?> AskOptionalTextAsync(string title, string textLabel, string initialText = "") =>
        ShowFormAsync(title, null, textLabel, initialText, null, null, "确定", showCancel: true, allowEmptyText: true);

    public async Task<string?> EditTextAsync(string title, string? message, string text, bool readOnly = false)
    {
        var dialog = LargeWindow(title);
        var editor = new TextBox
        {
            Text = text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = readOnly,
            FontSize = 12,
        };
        string? result = null;
        var buttons = Buttons(dialog, readOnly ? [] : [("保存", () => result = editor.Text ?? "")], readOnly ? "关闭" : "取消");
        var layout = new DockPanel { Margin = new Thickness(16) };
        if (message is not null)
            AddTop(layout, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(editor);
        dialog.Content = layout;
        await dialog.ShowDialog(owner);
        return result;
    }

    public async Task<DraftDecision?> ReviewDraftAsync(string title, IReadOnlyList<Block> blocks, IReadOnlyList<string> warnings, bool canAppend)
    {
        var dialog = LargeWindow(title);
        DraftDecision? result = null;
        List<(string, Action)> actions = [("替换当前内容", () => result = DraftDecision.Replace)];
        if (canAppend)
            actions.Add(("追加到末尾", () => result = DraftDecision.Append));
        var buttons = Buttons(dialog, actions, "放弃");
        var layout = new DockPanel { Margin = new Thickness(16) };
        AddTop(layout, new TextBlock
        {
            Text = "AI 只依据机型资料和参考资料起草。请逐条核对，确认无误后删除【待確認】标记；含【待確認】的内容不能导出正式版。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        });
        foreach (var warning in warnings)
            AddTop(layout, new TextBlock { Text = "⚠ " + warning, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkOrange, Margin = new Thickness(0, 0, 0, 4) });
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(new Border
        {
            BorderBrush = Brushes.LightGray,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Child = new ScrollViewer { Content = new BlocksPreview { DataContext = blocks } },
        });
        dialog.Content = layout;
        await dialog.ShowDialog(owner);
        return result;
    }

    public async Task ShowDiffAsync(string title, string legend, IReadOnlyList<DiffLine> lines)
    {
        var dialog = LargeWindow(title);
        var removed = lines.Count(l => l.Kind == DiffKind.Removed);
        var added = lines.Count(l => l.Kind == DiffKind.Added);
        var list = new StackPanel();
        foreach (var line in lines)
        {
            var (prefix, background) = line.Kind switch
            {
                DiffKind.Removed => ("－ ", "#FDECEA"),
                DiffKind.Added => ("＋ ", "#E8F5E9"),
                _ => ("　 ", "Transparent"),
            };
            list.Children.Add(new SelectableTextBlock
            {
                Text = prefix + line.Text,
                TextWrapping = TextWrapping.Wrap,
                Background = Brush.Parse(background),
                Padding = new Thickness(4, 1),
                FontSize = 12,
                Foreground = line.Kind == DiffKind.Same ? Brushes.DimGray : Brushes.Black,
            });
        }
        var layout = new DockPanel { Margin = new Thickness(16) };
        AddTop(layout, new TextBlock
        {
            Text = removed + added == 0 ? "内容相同。" : $"{legend}　删除 {removed} 行，新增 {added} 行。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
        var buttons = Buttons(dialog, [], "关闭");
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(new Border
        {
            BorderBrush = Brushes.LightGray,
            BorderThickness = new Thickness(1),
            Child = new ScrollViewer { Content = list },
        });
        dialog.Content = layout;
        await dialog.ShowDialog(owner);
    }

    private Window LargeWindow(string title) => new()
    {
        Title = title,
        Width = 860,
        Height = 640,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false,
        FontFamily = owner.FontFamily,
    };

    private static void AddTop(DockPanel panel, Control control)
    {
        DockPanel.SetDock(control, Dock.Top);
        panel.Children.Add(control);
    }

    private static StackPanel Buttons(Window dialog, IReadOnlyList<(string Text, Action Run)> actions, string closeText)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var (text, run) in actions)
        {
            var button = new Button { Content = text, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Classes.Add("accent");
            button.Click += (_, _) =>
            {
                run();
                dialog.Close();
            };
            panel.Children.Add(button);
        }
        var close = new Button { Content = closeText, IsCancel = true, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        close.Click += (_, _) => dialog.Close();
        panel.Children.Add(close);
        return panel;
    }

    public void OpenWithShell(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private async Task<FormResult?> ShowFormAsync(string title, string? message, string? textLabel, string initialText,
        string? choiceLabel, IReadOnlyList<Choice>? choices, string okText, bool showCancel, bool allowEmptyText = false)
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        if (message is not null)
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 460 });

        ComboBox? combo = null;
        if (choices is { Count: > 0 })
        {
            panel.Children.Add(new TextBlock { Text = choiceLabel ?? "选择" });
            combo = new ComboBox { ItemsSource = choices, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            panel.Children.Add(combo);
        }

        TextBox? input = null;
        if (textLabel is not null)
        {
            panel.Children.Add(new TextBlock { Text = textLabel });
            input = new TextBox { Text = initialText };
            panel.Children.Add(input);
        }

        var dialog = new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = owner.FontFamily,
        };

        FormResult? result = null;
        var warning = new TextBlock
        {
            Text = "请先填写上面的内容。",
            Foreground = Brushes.DarkOrange,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        panel.Children.Add(warning);
        var ok = new Button { Content = okText, IsDefault = true, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) =>
        {
            if (!allowEmptyText && input is not null && string.IsNullOrWhiteSpace(input.Text))
            {
                // Never leave the user staring at a button that appears to do nothing.
                warning.IsVisible = true;
                input.Focus();
                return;
            }
            result = new FormResult(input?.Text?.Trim() ?? "", (combo?.SelectedItem as Choice)?.Value);
            dialog.Close();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(ok);
        if (showCancel)
        {
            var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            cancel.Click += (_, _) => dialog.Close();
            buttons.Children.Add(cancel);
        }
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Opened += (_, _) => (input as Control ?? ok).Focus();

        await dialog.ShowDialog(owner);
        return result;
    }
}

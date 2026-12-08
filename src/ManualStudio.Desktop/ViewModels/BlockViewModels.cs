using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Language;
using ManualStudio.Ocr;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Editable form of one <see cref="Block"/>. Any property change marks the owning editor dirty.</summary>
public abstract partial class BlockViewModel : ViewModelBase
{
    protected BlockViewModel(ModuleEditorViewModel owner, Block block)
    {
        Owner = owner;
        Id = block.Id;
        ConditionText = block.Condition?.ToString() ?? "";
    }

    public ModuleEditorViewModel Owner { get; }
    public Guid Id { get; }
    public abstract string Kind { get; }

    [ObservableProperty]
    public partial string ConditionText { get; set; }

    public Block ToBlock()
    {
        var block = Build();
        block.Id = Id;
        block.Condition = Condition.Parse(ConditionText);
        return block;
    }

    protected abstract Block Build();

    /// <summary>The blocks this editor stands for; a text run stands for several.</summary>
    public virtual IEnumerable<Block> ToBlocks() => [ToBlock()];

    /// <summary>Properties that only describe the editor's view state; changing them must not mark the module dirty.</summary>
    private static readonly HashSet<string> ViewOnlyProperties =
    [
        "Preview", "SelectedElement", "IsRecognizing", "OcrStatus", "HasCandidates", "Summary",
        "ImageWidth", "ImageHeight", "Located", "Callouts",
        "PendingDraftCount", "HasPendingDrafts", "NotElementCount", "HasNotElements",
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is null || !ViewOnlyProperties.Contains(e.PropertyName))
            Owner.MarkDirty();
        if (e.PropertyName == nameof(ConditionText))
            Owner.RefreshDisplayBlocks();
    }

    [RelayCommand]
    private void MoveUp() => Owner.Move(this, -1);

    [RelayCommand]
    private void MoveDown() => Owner.Move(this, 1);

    [RelayCommand]
    private void Remove() => Owner.Remove(this);

    public static BlockViewModel From(ModuleEditorViewModel owner, Block block) => block switch
    {
        ParagraphBlock b => new ParagraphBlockViewModel(owner, b),
        SubheadingBlock b => new SubheadingBlockViewModel(owner, b),
        ListBlock b => new ListBlockViewModel(owner, b),
        TableBlock b => new TableBlockViewModel(owner, b),
        ImageBlock b => new ImageBlockViewModel(owner, b),
        NoticeBlock b => new NoticeBlockViewModel(owner, b),
        ScreenBlock b => new ScreenBlockViewModel(owner, b),
        _ => throw new NotSupportedException(block.GetType().Name),
    };

    protected Bitmap? LoadBitmap(string? asset)
    {
        if (!Owner.Services.Assets.Exists(asset))
            return null;
        try
        {
            using var stream = File.OpenRead(Owner.Services.Assets.GetPath(asset!));
            return new Bitmap(stream);
        }
        catch (Exception ex)
        {
            UiLog.Failure(ex);
            return null;
        }
    }

    protected static void DisposeBitmapLater(Bitmap? bitmap)
    {
        if (bitmap is null) return;
        if (Avalonia.Application.Current is not null && Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            Avalonia.Threading.Dispatcher.UIThread.Post(bitmap.Dispose, Avalonia.Threading.DispatcherPriority.Background);
        else
            bitmap.Dispose();
    }
}

/// <summary>
/// Consecutive text blocks (paragraphs, subheadings, lists, notices) edited together as one text box in the small
/// Markdown of <see cref="BlockMarkdown"/>. Automatic <c>{field}</c> tokens stay verbatim in <see cref="Markdown"/>
/// and are rendered visually as clickable inline pills by <see cref="ManualStudio.Desktop.Views.MarkdownTextBox"/>.
/// </summary>
public sealed partial class TextRunBlockViewModel : BlockViewModel
{
    private readonly List<Block> _source;
    private readonly string _initial;

    public TextRunBlockViewModel(ModuleEditorViewModel owner, IReadOnlyList<Block> source, string? starter = null)
        : base(owner, new ParagraphBlock())
    {
        _source = source.Select(b => b.Clone()).ToList();
        _initial = BlockMarkdown.ToMarkdown(_source);
        Markdown = starter ?? _initial;
    }

    public override string Kind => "正文";

    [ObservableProperty]
    public partial string Markdown { get; set; }

    internal IReadOnlyList<Block> SourceBlocks => _source;
    internal bool IsUnchanged => Markdown == _initial;

    public string? ResolveField(string key) => Owner.ResolveFieldValue(key);
    public Task FillFieldAsync(string key) => Owner.FillFieldAsync(key);

    public override IEnumerable<Block> ToBlocks()
    {
        if (IsUnchanged)
            return _source.Select(b => b.Clone());
        return ParseBlocks(Markdown);
    }

    internal IEnumerable<Block> ParseBlocks(string markdown)
    {
        var parsed = BlockMarkdown.Parse(markdown);
        for (var i = 0; i < Math.Min(parsed.Count, _source.Count); i++)
            if (parsed[i].GetType() == _source[i].GetType())
                parsed[i].Id = _source[i].Id;
        return parsed;
    }

    protected override Block Build() => ToBlocks().FirstOrDefault() ?? new ParagraphBlock();
}

public sealed partial class ParagraphBlockViewModel(ModuleEditorViewModel owner, ParagraphBlock block) : BlockViewModel(owner, block)
{
    public override string Kind => "段落";

    [ObservableProperty]
    public partial string Text { get; set; } = block.Text;

    protected override Block Build() => new ParagraphBlock { Text = Text };
}

public sealed partial class SubheadingBlockViewModel(ModuleEditorViewModel owner, SubheadingBlock block) : BlockViewModel(owner, block)
{
    public override string Kind => "小标题";

    [ObservableProperty]
    public partial string Text { get; set; } = block.Text;

    protected override Block Build() => new SubheadingBlock { Text = Text };
}

public sealed partial class ListBlockViewModel(ModuleEditorViewModel owner, ListBlock block) : BlockViewModel(owner, block)
{
    public override string Kind => "列表";

    [ObservableProperty]
    public partial bool Ordered { get; set; } = block.Ordered;

    /// <summary>One item per line.</summary>
    [ObservableProperty]
    public partial string ItemsText { get; set; } = string.Join(Environment.NewLine, block.Items);

    protected override Block Build() => new ListBlock
    {
        Ordered = Ordered,
        Items = ItemsText.Split('\n').Select(l => l.TrimEnd('\r').Trim()).Where(l => l.Length > 0).ToList(),
    };
}

/// <summary>
/// Tables are edited as text: one row per line, cells separated by <c>|</c> or tabs (so rows pasted from Excel work),
/// and <c>↵</c> marks a line break inside a cell.
/// </summary>
public sealed partial class TableBlockViewModel : BlockViewModel
{
    private TableBlock? _cellContent;
    internal Action? FlushPendingViewEdits { get; set; }
    public const string CellBreak = "↵";

    public TableBlockViewModel(ModuleEditorViewModel owner, TableBlock block) : base(owner, block)
    {
        HeaderText = FormatRow(block.Header);
        RowsText = string.Join(Environment.NewLine, block.Rows.Select(FormatRow));
        WeightsText = block.ColumnWeights is null ? "" : string.Join(' ', block.ColumnWeights);
        _cellContent = new TableBlock
        {
            Header = [.. block.Header],
            Rows = block.Rows.Select(r => r.ToList()).ToList(),
        };
    }

    public override string Kind => "表格";

    [ObservableProperty]
    public partial string HeaderText { get; set; }

    [ObservableProperty]
    public partial string RowsText { get; set; }

    [ObservableProperty]
    public partial string WeightsText { get; set; }

    public string Summary => $"{(_cellContent?.Rows.Count ?? RowsText.Split('\n').Count(l => l.Trim().Length > 0))} 行";

    partial void OnRowsTextChanged(string value)
    {
        _cellContent = null;
        OnPropertyChanged(nameof(Summary));
    }
    partial void OnHeaderTextChanged(string value) => _cellContent = null;

    public void SetCells(IReadOnlyList<string> header, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var previousColumns = _cellContent?.Header.Count ?? 0;
        HeaderText = FormatRow(header);
        RowsText = string.Join(Environment.NewLine, rows.Select(FormatRow));
        _cellContent = new TableBlock { Header = header.ToList(), Rows = rows.Select(r => r.ToList()).ToList() };
        if (previousColumns != header.Count && !string.IsNullOrWhiteSpace(WeightsText))
            WeightsText = "";
        OnPropertyChanged(nameof(Summary));
        Owner.MarkDirty();
    }

    private static string FormatRow(IEnumerable<string> cells) =>
        string.Join(" | ", cells.Select(c => c.Replace("\r\n", "\n").Replace("\n", CellBreak)));

    private static List<string> ParseRow(string line)
    {
        var cells = line.Contains('\t') ? line.Split('\t') : line.Split('|');
        return cells.Select(c => c.Trim().Replace(CellBreak, "\n")).ToList();
    }

    protected override Block Build()
    {
        FlushPendingViewEdits?.Invoke();
        var weights = WeightsText.Split([' ', ',', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => int.TryParse(w, out var n) ? n : 0)
            .ToList();
        return new TableBlock
        {
            Header = _cellContent?.Header.ToList() ?? (HeaderText.Trim().Length == 0 ? [] : ParseRow(HeaderText)),
            Rows = _cellContent?.Rows.Select(r => r.ToList()).ToList()
                ?? RowsText.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).Select(ParseRow).ToList(),
            ColumnWeights = weights.Count > 0 ? weights : null,
        };
    }
}

public sealed partial class ImageBlockViewModel : BlockViewModel, IDisposable
{
    public ImageBlockViewModel(ModuleEditorViewModel owner, ImageBlock block) : base(owner, block)
    {
        Asset = block.Asset;
        Caption = block.Caption ?? "";
        WidthPercent = block.WidthPercent;
        Preview = LoadBitmap(Asset);
    }

    public override string Kind => "图片";

    [ObservableProperty]
    public partial string Asset { get; set; }

    [ObservableProperty]
    public partial string Caption { get; set; }

    [ObservableProperty]
    public partial int WidthPercent { get; set; }

    [ObservableProperty]
    public partial Bitmap? Preview { get; set; }

    partial void OnPreviewChanged(Bitmap? oldValue, Bitmap? newValue) => DisposeBitmapLater(oldValue);

    public void Dispose() => Preview = null;

    [RelayCommand]
    private async Task ChangeImage()
    {
        if (await Owner.Services.Dialogs.PickImageAsync() is not { } path)
            return;
        try
        {
            Asset = Owner.Services.Assets.Import(path);
            Preview = LoadBitmap(Asset);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            await Owner.Services.Dialogs.ShowMessageAsync("无法加载图片", ex.Message);
        }
    }

    protected override Block Build() => new ImageBlock
    {
        Asset = Asset,
        Caption = string.IsNullOrWhiteSpace(Caption) ? null : Caption,
        WidthPercent = Math.Clamp(WidthPercent, 10, 100),
    };
}

public sealed partial class NoticeBlockViewModel : BlockViewModel
{
    public NoticeBlockViewModel(ModuleEditorViewModel owner, NoticeBlock block) : base(owner, block)
    {
        Text = block.Text;
        Level = Labels.NoticeLevels.First(c => (NoticeLevel)c.Value == block.Level);
    }

    public override string Kind => "提示框";
    public IReadOnlyList<Choice> Levels => Labels.NoticeLevels;

    [ObservableProperty]
    public partial Choice Level { get; set; }

    [ObservableProperty]
    public partial string Text { get; set; }

    protected override Block Build() => new NoticeBlock { Level = (NoticeLevel)Level.Value, Text = Text };
}

/// <summary>A numbered marker drawn over the screenshot preview, at the element's recognized position.</summary>
public sealed record CalloutViewModel(int Number, double Left, double Top);

public sealed partial class OcrCandidateViewModel(OcrCandidate candidate) : ViewModelBase
{
    public OcrCandidate Candidate { get; } = candidate;

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = candidate.Recommended;

    [ObservableProperty]
    public partial string Label { get; set; } = candidate.Label;

    public string Description => Candidate.Suggestion?.Description ?? "（释义库与句式模板都没有，需要手写）";
    public string Source => Candidate.Ignored ? "忽略列表" : Candidate.Suggestion?.SourceText ?? "无";
}

public sealed partial class ScreenBlockViewModel : BlockViewModel, IDisposable
{
    private const double CalloutRadius = 11;
    private List<OcrText>? _ocrTexts;
    private CancellationTokenSource? _ocrCts;

    public ScreenBlockViewModel(ModuleEditorViewModel owner, ScreenBlock block) : base(owner, block)
    {
        Asset = block.Asset;
        Caption = block.Caption ?? "";
        _ocrTexts = block.OcrTexts?.ToList();
        Preview = LoadBitmap(Asset);
        foreach (var element in block.Elements)
            Elements.Add(new ScreenElementViewModel(this, element));
        Elements.CollectionChanged += (_, _) =>
        {
            Owner.MarkDirty();
            RefreshCallouts();
        };
        Candidates.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCandidates));
        RefreshCallouts();
    }

    public override string Kind => "画面";

    [ObservableProperty]
    public partial string? Asset { get; set; }

    [ObservableProperty]
    public partial string Caption { get; set; }

    [ObservableProperty]
    public partial Bitmap? Preview { get; set; }

    [ObservableProperty]
    public partial ScreenElementViewModel? SelectedElement { get; set; }

    [ObservableProperty]
    public partial bool IsRecognizing { get; set; }

    [ObservableProperty]
    public partial string OcrStatus { get; set; } = "";

    public ObservableCollection<ScreenElementViewModel> Elements { get; } = [];
    public ObservableCollection<CalloutViewModel> Callouts { get; } = [];
    public ObservableCollection<OcrCandidateViewModel> Candidates { get; } = [];
    public bool HasCandidates => Candidates.Count > 0;
    public double ImageWidth => Preview?.PixelSize.Width ?? 800;
    public double ImageHeight => Preview?.PixelSize.Height ?? 480;

    public string Summary =>
        $"{Elements.Count} 个元件，{Elements.Count(e => string.IsNullOrWhiteSpace(e.Description))} 个未写说明，{Elements.Count(e => e.Box is not null)} 个已在截图上定位";

    partial void OnPreviewChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        DisposeBitmapLater(oldValue);
        OnPropertyChanged(nameof(ImageWidth));
        OnPropertyChanged(nameof(ImageHeight));
    }

    public void Dispose()
    {
        _ocrCts?.Cancel();
        Preview = null;
    }

    [RelayCommand]
    private void CancelRecognize() => _ocrCts?.Cancel();

    internal void ElementChanged()
    {
        Owner.MarkDirty();
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(PendingDraftCount));
        OnPropertyChanged(nameof(HasPendingDrafts));
        OnPropertyChanged(nameof(NotElementCount));
        OnPropertyChanged(nameof(HasNotElements));
    }

    /// <summary>AI descriptions still marked 【待確認】.</summary>
    public int PendingDraftCount => Elements.Count(e => e.IsPendingDraft);

    public bool HasPendingDrafts => PendingDraftCount > 0;

    /// <summary>Rows the AI flagged as probably not a button.</summary>
    public int NotElementCount => Elements.Count(e => e.IsNotElement);

    public bool HasNotElements => NotElementCount > 0;

    internal void Remove(ScreenElementViewModel element)
    {
        if (SelectedElement == element)
            SelectedElement = null;
        Elements.Remove(element);
        ElementChanged();
    }

    /// <summary>The person has read every AI description on this screen.</summary>
    [RelayCommand]
    private void ConfirmAllDrafts()
    {
        foreach (var element in Elements.Where(e => e.IsPendingDraft).ToList())
            // This confirms the wording only. NeedsReview may also represent an OCR omission or uncertain label;
            // those rows require a separate, explicit check against the picture.
            element.Description = InlineText.RemovePendingMarkers(element.Description);
    }

    /// <summary>Deletes every row the AI flagged as probably not a button.</summary>
    [RelayCommand]
    private void RemoveNotElements()
    {
        foreach (var element in Elements.Where(e => e.IsNotElement).ToList())
            Remove(element);
    }

    internal void RefreshCallouts()
    {
        Callouts.Clear();
        for (var i = 0; i < Elements.Count; i++)
            if (Elements[i].Box is { } box)
                Callouts.Add(new CalloutViewModel(i + 1, Math.Max(0, box.X - CalloutRadius), Math.Max(0, box.Y - CalloutRadius)));
        OnPropertyChanged(nameof(Summary));
    }

    [RelayCommand]
    private async Task ChangeImage()
    {
        if (await Owner.Services.Dialogs.PickImageAsync() is not { } path)
            return;
        try
        {
            Asset = Owner.Services.Assets.Import(path);
            Preview = LoadBitmap(Asset);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            await Owner.Services.Dialogs.ShowMessageAsync("无法加载图片", ex.Message);
        }
    }

    partial void OnAssetChanged(string? oldValue, string? newValue)
    {
        // Positions, recognized text and candidates all belong to the old picture.
        _ocrTexts = null;
        foreach (var element in Elements)
        {
            element.Box = null;
            element.ImageAsset = null;
            element.NeedsReview = true;
        }
        Candidates.Clear();
        OcrStatus = "";
        RefreshCallouts();
    }

    /// <summary>Runs OCR on the screenshot: existing elements get their positions, new texts are offered as candidates.</summary>
    [RelayCommand]
    private async Task Recognize()
    {
        if (IsRecognizing)
            return;
        var services = Owner.Services;
        if (!services.Assets.Exists(Asset))
        {
            OcrStatus = "请先选择截图。";
            return;
        }
        using var cts = new CancellationTokenSource();
        _ocrCts = cts;
        IsRecognizing = true;
        OcrStatus = "识别中…（首次需加载模型，约 10–20 秒）";
        try
        {
            // OCR runs for many seconds; the element list can change meanwhile, so remember what it was.
            var before = Elements.Select(e => e.Id).ToList();
            var texts = await services.Ocr.RecognizeAsync(services.Assets.GetPath(Asset!), cts.Token);
            if (!before.SequenceEqual(Elements.Select(e => e.Id)))
            {
                OcrStatus = "识别期间元件有增删，本次结果已丢弃，请重新识别。";
                return;
            }
            _ocrTexts = texts.ToList();
            var current = Elements.Select(e => e.ToElement()).ToList();
            foreach (var element in current)
                element.Box = null;
            var result = ScreenOcrMerger.Merge(current, texts, services.Labels.Matcher(), Owner.Lineage, services.Settings.OcrIgnore());
            for (var i = 0; i < Elements.Count; i++)
                Elements[i].Box = result.Elements[i].Box;
            Candidates.Clear();
            foreach (var candidate in result.Candidates)
                Candidates.Add(new OcrCandidateViewModel(candidate));
            RefreshCallouts();
            ElementChanged();
            OcrStatus = $"识别到 {texts.Count} 处文字：{result.Located} 个元件已定位；{result.Candidates.Count(c => !c.Ignored)} 个新文字待确认（已勾选），{result.Candidates.Count(c => c.Ignored)} 个在忽略列表中。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            OcrStatus = "已取消识别。";
        }
        catch (Exception ex)
        {
            UiLog.Failure(ex);
            OcrStatus = "识别失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_ocrCts, cts)) _ocrCts = null;
            IsRecognizing = false;
        }
    }

    [RelayCommand]
    private void AddCandidates()
    {
        foreach (var candidate in Candidates.Where(c => c.IsSelected).ToList())
        {
            var element = ScreenOcrMerger.ToElement(candidate.Candidate);
            element.Label = candidate.Label.Trim();
            element.OcrScore = candidate.Candidate.Text.Score;
            element.NeedsReview = candidate.Candidate.Text.Score < ElementArt.WarnConfidence;
            Elements.Add(new ScreenElementViewModel(this, element));
            Candidates.Remove(candidate);
        }
        ElementChanged();
    }

    /// <summary>Selected texts go to the OCR ignore list so they are never offered again (logo, menu bar…).</summary>
    [RelayCommand]
    private void IgnoreCandidates()
    {
        var selected = Candidates.Where(c => c.IsSelected).ToList();
        var settings = Owner.Services.Settings;
        settings.SetOcrIgnore(settings.OcrIgnore().Concat(selected.Select(c => c.Label)));
        foreach (var candidate in selected)
            Candidates.Remove(candidate);
    }

    [RelayCommand]
    private void ClearCandidates() => Candidates.Clear();

    /// <summary>Fills empty descriptions from the label library and sentence templates.</summary>
    [RelayCommand]
    private void FillDescriptions()
    {
        var matcher = Owner.Services.Labels.Matcher();
        var filled = 0;
        foreach (var element in Elements.Where(e => string.IsNullOrWhiteSpace(e.Description) && e.Label.Trim().Length > 0))
        {
            if (matcher.Suggest(element.Label, element.Group, Owner.Lineage) is not { } suggestion)
                continue;
            element.Description = suggestion.Description;
            if ((ElementKind)element.Kind.Value == ElementKind.Button)
                element.Kind = Labels.ElementKinds.First(c => (ElementKind)c.Value == suggestion.Kind);
            if (string.IsNullOrWhiteSpace(element.LabelEn) && suggestion.LabelEn is { } english)
                element.LabelEn = english;
            filled++;
        }
        var missing = Elements.Count(e => string.IsNullOrWhiteSpace(e.Description));
        OcrStatus = $"已按释义库填写 {filled} 个说明" + (missing > 0 ? $"，还有 {missing} 个需要手写。" : "。");
    }

    /// <summary>
    /// Asks the model for descriptions of elements that the label library could not explain. Drafts carry 【待確認】,
    /// so they are reported before export and cannot be collected into the library until confirmed.
    /// </summary>
    [RelayCommand]
    private async Task DraftDescriptionsWithAi()
    {
        if (IsRecognizing)
            return;
        var services = Owner.Services;
        var missing = Elements.Count(e => string.IsNullOrWhiteSpace(e.Description) && e.Label.Trim().Length > 0);
        if (missing == 0)
        {
            OcrStatus = "所有元件都已有说明。";
            return;
        }
        using var cts = new CancellationTokenSource();
        _ocrCts = cts;
        IsRecognizing = true;
        OcrStatus = $"AI 正在为 {missing} 个元件起草说明…";
        try
        {
            var screen = (ScreenBlock)ToBlock();
            var title = Caption.Trim().Length > 0 ? Caption.Trim() : Owner.Title;
            var drafts = await services.Ai.DraftLabelsAsync(Owner.Lineage?.Machine.Id, title, screen, cts.Token);
            var filled = 0;
            foreach (var (matched, draft) in AiLabelApplier.Match(Elements.Select(element => element.ToElement()).ToList(), drafts))
            {
                if (string.IsNullOrWhiteSpace(draft.Description)
                    || Elements.FirstOrDefault(e => e.Id == matched.Id && string.IsNullOrWhiteSpace(e.Description)) is not { } element)
                    continue;
                var description = draft.Description.Trim();
                element.Description = InlineText.HasPendingMarker(description) ? description : description + InlineText.PendingMarker;
                // AI wording uses its marker. An independent OCR flag, if present, must survive AI confirmation.
                if (draft.Kind is { } kind && (ElementKind)element.Kind.Value == ElementKind.Button)
                    element.Kind = Labels.ElementKinds.First(c => (ElementKind)c.Value == kind);
                filled++;
            }
            OcrStatus = $"AI 起草了 {filled} 个说明（带【待確認】），请核对后删除标记；{missing - filled} 个未起草。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            OcrStatus = "已取消 AI 起草说明。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            OcrStatus = "AI 起草失败：" + AiErrors.Describe(ex);
        }
        finally
        {
            if (ReferenceEquals(_ocrCts, cts)) _ocrCts = null;
            IsRecognizing = false;
        }
    }

    /// <summary>Adds the selected element's explanation to the label library, checking for existing and similar entries first.</summary>
    [RelayCommand]
    private async Task CollectSelected()
    {
        if (SelectedElement is not { } element || element.Label.Trim().Length == 0 || element.Description.Trim().Length == 0)
        {
            OcrStatus = "请先在表格中选中一个写好说明的元件。";
            return;
        }
        if (InlineText.HasPendingMarker(element.Description))
        {
            OcrStatus = "说明中还有【待確認】，确认无误并删除标记后才能收录到释义库。";
            return;
        }
        var services = Owner.Services;
        var dialogs = services.Dialogs;
        var description = LabelMatcher.Generalize(element.Description.Trim(), element.Group);
        var lookup = services.Labels.Lookup(element.Label, Owner.Lineage);

        if (lookup.Exact is { } existing)
        {
            if (existing.Description == description)
            {
                OcrStatus = $"「{element.Label}」已在释义库中，说明相同。";
                return;
            }
            if (!await dialogs.ConfirmAsync("释义库已有此文字", $"「{existing.Label}」现有说明：\n{existing.Description}\n\n改为：\n{description}\n\n旧说明会保留在历史记录中。", "覆盖"))
                return;
            existing.Description = description;
            existing.Kind = (ElementKind)element.Kind.Value;
            services.Labels.Save(existing, services.Author);
            OcrStatus = $"已更新释义库「{existing.Label}」。";
            return;
        }

        if (lookup.Similar.Count > 0)
        {
            var choices = lookup.Similar.Take(3)
                .Select(s => new Choice($"作为「{s.Label}」的别名（沿用其说明）", s.Id))
                .Append(new Choice("仍然新增独立条目", 0))
                .ToList();
            if (await dialogs.AskAsync("发现相似条目", null, "", $"「{element.Label}」与释义库中的条目很像，可能是同一个按键：", choices) is not { } answer)
                return;
            if (answer.Choice is int id && id > 0)
            {
                services.Labels.AddAlias(id, element.Label, services.Author);
                OcrStatus = $"已把「{element.Label}」加为别名。";
                return;
            }
        }

        var scope = await AskScope();
        if (scope is null)
            return;
        services.Labels.Save(new LabelEntry
        {
            Label = element.Label.Trim(),
            LabelEn = string.IsNullOrWhiteSpace(element.LabelEn) ? null : element.LabelEn,
            Kind = (ElementKind)element.Kind.Value,
            Description = description,
            Scope = scope.Value,
            MachineId = scope == ModuleScope.Machine ? Owner.Lineage?.Machine.Id : null,
        }, services.Author);
        OcrStatus = $"已收录「{element.Label}」。";
    }

    /// <summary>Adds every explained element the library does not know yet; entries that exist or look similar are skipped.</summary>
    [RelayCommand]
    private async Task CollectAll()
    {
        var services = Owner.Services;
        var scope = await AskScope();
        if (scope is null)
            return;
        int added = 0, skipped = 0;
        var pending = Elements.Count(e => InlineText.HasPendingMarker(e.Description));
        var candidates = Elements
            .Where(e => e.Label.Trim().Length > 0 && e.Description.Trim().Length > 0 && !InlineText.HasPendingMarker(e.Description))
            .ToList();
        // One matcher for the whole screen instead of one full library/release load per element.
        var lookups = services.Labels.LookupMany(candidates.Select(e => e.Label.Trim()), Owner.Lineage);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in candidates)
        {
            var label = element.Label.Trim();
            if (!seen.Add(label))
            {
                skipped++;
                continue;
            }
            var lookup = lookups[label];
            if (lookup.Exact is not null || lookup.Similar.Count > 0)
            {
                skipped++;
                continue;
            }
            services.Labels.Save(new LabelEntry
            {
                Label = label,
                LabelEn = string.IsNullOrWhiteSpace(element.LabelEn) ? null : element.LabelEn,
                Kind = (ElementKind)element.Kind.Value,
                Description = LabelMatcher.Generalize(element.Description.Trim(), element.Group),
                Scope = scope.Value,
                MachineId = scope == ModuleScope.Machine ? Owner.Lineage?.Machine.Id : null,
            }, services.Author);
            added++;
        }
        OcrStatus = $"已收录 {added} 个新条目；{skipped} 个已存在或有相似条目，未收录（可逐个用「收录所选」处理）"
            + (pending > 0 ? $"；{pending} 个含【待確認】，确认后再收录。" : "。");
    }

    private async Task<ModuleScope?> AskScope()
    {
        List<Choice> choices = [new Choice("内建（全公司通用）", ModuleScope.Builtin)];
        if (Owner.Lineage is { } lineage)
            choices.Add(new Choice($"仅本机型（{lineage.Machine.Code}）", ModuleScope.Machine));
        var answer = await Owner.Services.Dialogs.AskAsync("收录到释义库", null, "", "适用范围", choices);
        return answer?.Choice as ModuleScope?;
    }

    [RelayCommand]
    private void AddElement()
    {
        var index = SelectedElement is null ? Elements.Count : Elements.IndexOf(SelectedElement) + 1;
        var element = new ScreenElementViewModel(this, new ScreenElement { Group = SelectedElement?.Group });
        Elements.Insert(index, element);
        SelectedElement = element;
        ElementChanged();
    }

    [RelayCommand]
    private void RemoveElement()
    {
        if (SelectedElement is null)
            return;
        var index = Elements.IndexOf(SelectedElement);
        Elements.Remove(SelectedElement);
        SelectedElement = Elements.Count == 0 ? null : Elements[Math.Min(index, Elements.Count - 1)];
        ElementChanged();
    }

    [RelayCommand]
    private void MoveElementUp() => MoveElement(-1);

    [RelayCommand]
    private void MoveElementDown() => MoveElement(1);

    private void MoveElement(int delta)
    {
        if (SelectedElement is not { } element)
            return;
        var index = Elements.IndexOf(element);
        var target = index + delta;
        if (target < 0 || target >= Elements.Count)
            return;
        Elements.Move(index, target);
        SelectedElement = element;
    }

    protected override Block Build() => new ScreenBlock
    {
        Asset = string.IsNullOrWhiteSpace(Asset) ? null : Asset,
        Caption = string.IsNullOrWhiteSpace(Caption) ? null : Caption,
        Elements = Elements.Select(e => e.ToElement()).ToList(),
        OcrTexts = _ocrTexts,
    };
}

public sealed partial class ScreenElementViewModel : ViewModelBase
{
    private readonly ScreenBlockViewModel _owner;
    private readonly Guid _id;

    public ScreenElementViewModel(ScreenBlockViewModel owner, ScreenElement element)
    {
        _owner = owner;
        // A new element has no id yet; give it one so elements can be identified while OCR runs.
        _id = element.Id == Guid.Empty ? Guid.NewGuid() : element.Id;
        Group = element.Group ?? "";
        Label = element.Label;
        LabelEn = element.LabelEn ?? "";
        LabelZhCn = element.LabelZhCn;
        Kind = Labels.ElementKinds.First(c => (ElementKind)c.Value == element.Kind);
        Description = element.Description;
        Box = element.Box;
        OcrScore = element.OcrScore;
        NeedsReview = element.NeedsReview;
        ImageAsset = element.ImageAsset;
    }

    /// <summary>OCR confidence carried through editing; null for elements typed by hand.</summary>
    public double? OcrScore { get; }

    /// <summary>Low-confidence OCR text or a model-written explanation; shown in the editor until a person confirms.</summary>
    [ObservableProperty]
    public partial bool NeedsReview { get; set; }

    partial void OnNeedsReviewChanged(bool value)
    {
        OnPropertyChanged(nameof(ReviewBadge));
        OnPropertyChanged(nameof(CanConfirm));
    }

    /// <summary>Cropped illustration taken from the screenshot when this element was imported.</summary>
    [ObservableProperty]
    public partial string? ImageAsset { get; set; }

    /// <summary>Short badge for the element grid: 待确认 for review items, otherwise the score when it is only fair.</summary>
    public string ReviewBadge
    {
        get
        {
            if (NeedsReview) return "待确认";
            if (OcrScore is { } score && score < ElementArt.WarnConfidence) return $"置信 {score:0.00}";
            return "";
        }
    }

    public IReadOnlyList<Choice> Kinds => Labels.ElementKinds;

    /// <summary>Stable id of the underlying element (used to detect edits while OCR runs).</summary>
    public Guid Id => _id;

    /// <summary>Position on the screenshot; set by OCR.</summary>
    [ObservableProperty]
    public partial PixelBox? Box { get; set; }

    public string Located => Box is null ? "" : "✓";

    partial void OnBoxChanged(PixelBox? value)
    {
        OnPropertyChanged(nameof(Located));
        _owner.RefreshCallouts();
    }

    [ObservableProperty]
    public partial string Group { get; set; }

    [ObservableProperty]
    public partial string Label { get; set; }

    [ObservableProperty]
    public partial string LabelEn { get; set; }

    /// <summary>Preserved even though the current Traditional Chinese editor does not expose this source label.</summary>
    public string? LabelZhCn { get; }

    [ObservableProperty]
    public partial Choice Kind { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    /// <summary>An AI description still waiting for a person (not one flagged as probably not a button).</summary>
    public bool IsPendingDraft => InlineText.HasPendingMarker(Description) && !IsNotElement;

    /// <summary>The AI thinks this row is a group frame, page title or OCR garble rather than a button.</summary>
    public bool IsNotElement => Description.StartsWith(InlineText.NotElementDraft, StringComparison.Ordinal);

    public bool CanConfirm => !IsNotElement && (IsPendingDraft || NeedsReview);

    partial void OnDescriptionChanged(string value)
    {
        OnPropertyChanged(nameof(IsPendingDraft));
        OnPropertyChanged(nameof(IsNotElement));
        OnPropertyChanged(nameof(CanConfirm));
    }

    /// <summary>The person has checked this row against the picture, including its label and explanation.</summary>
    [RelayCommand]
    private void Confirm()
    {
        if (IsNotElement) return;
        Description = InlineText.RemovePendingMarkers(Description);
        NeedsReview = false;
    }

    [RelayCommand]
    private void Remove() => _owner.Remove(this);

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        _owner.ElementChanged();
    }

    public ScreenElement ToElement() => new()
    {
        Id = _id,
        Group = string.IsNullOrWhiteSpace(Group) ? null : Group.Trim(),
        Label = Label.Trim(),
        LabelEn = string.IsNullOrWhiteSpace(LabelEn) ? null : LabelEn.Trim(),
        LabelZhCn = LabelZhCn,
        Kind = (ElementKind)Kind.Value,
        Description = Description.Trim(),
        Box = Box,
        OcrScore = OcrScore,
        NeedsReview = NeedsReview,
        ImageAsset = ImageAsset,
    };
}

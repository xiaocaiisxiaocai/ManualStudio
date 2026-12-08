using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Language;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Block-structured editor for one module's title, condition and content. Shared by the workbench and the library page.</summary>
public sealed partial class ModuleEditorViewModel : ViewModelBase, IDisposable
{
    private bool _loading = true;
    private readonly Dictionary<Guid, (Block Source, Block Display, string Snapshot)> _displaySources = [];
    private readonly string _sourceTitle;
    private readonly string _displayTitle;
    private readonly IReadOnlyDictionary<string, string>? _displayValues;
    private readonly Dictionary<string, string> _fieldValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pillFilled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _initialSharedFieldCounts = new(StringComparer.Ordinal);
    private readonly List<string> _initialSharedFieldOrder = [];
    private readonly bool _preserveAutomaticFields;
    private readonly bool _canEditManualFields;
    private readonly IReadOnlyList<string>? _displayFeatures;
    private CancellationTokenSource? _draftCts;

    public ModuleEditorViewModel(AppServices services, ModuleType type, string title, IEnumerable<Block> blocks, Condition? condition,
        string sourceInfo, MachineLineage? lineage = null, string? moduleKey = null,
        IReadOnlyDictionary<string, string>? displayValues = null, bool preserveAutomaticFields = false,
        IReadOnlyList<string>? displayFeatures = null, bool canEditManualFields = true)
    {
        Services = services;
        ModuleKey = moduleKey;
        Lineage = lineage;
        Type = type;
        _displayValues = displayValues;
        if (displayValues is not null)
        {
            foreach (var (key, value) in displayValues)
                if (!string.IsNullOrWhiteSpace(value))
                    _fieldValues[key] = value;
        }
        _preserveAutomaticFields = preserveAutomaticFields;
        _canEditManualFields = canEditManualFields;
        _displayFeatures = displayFeatures;
        _sourceTitle = title;
        _displayTitle = Show(title);
        Title = _displayTitle;
        ConditionText = condition?.ToString() ?? "";
        SourceInfo = sourceInfo;
        var initialBlocks = blocks.ToList();
        if (preserveAutomaticFields)
        {
            foreach (var block in initialBlocks)
                foreach (var text in block.Texts())
                    foreach (var key in InlineText.FindVariables(text))
                    {
                        if (!_initialSharedFieldCounts.ContainsKey(key))
                            _initialSharedFieldOrder.Add(key);
                        _initialSharedFieldCounts[key] = _initialSharedFieldCounts.GetValueOrDefault(key) + 1;
                    }
        }
        AddEditors(initialBlocks);
        _loading = false;
        Blocks.CollectionChanged += (_, _) => RefreshDisplayBlocks();
    }

    public AppServices Services { get; }

    /// <summary>True when field tokens (<c>{變數}</c>) should render visually as resolved or pending inline pills.</summary>
    public bool HasFieldDisplay => _displayValues is not null;

    /// <summary>Raised whenever a field pill value is updated in place so every text editor redraws immediately.</summary>
    public event Action? FieldValuesChanged;

    public string? ResolveFieldValue(string key) =>
        _fieldValues.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>Updates a field's display value and queues it for persistence on save without modifying shared text tokens.</summary>
    public void SetFieldValue(string key, string value)
    {
        var cleanKey = key.Trim();
        var cleanValue = value.Trim();
        if (cleanKey.Length == 0 || cleanValue.Length == 0)
            return;
        _fieldValues[cleanKey] = cleanValue;
        _pillFilled[cleanKey] = cleanValue;
        _filled[cleanKey] = cleanValue;
        MarkDirty();
        FieldValuesChanged?.Invoke();
    }

    /// <summary>Prompts the user to fill or edit a field pill's underlying company, manual, or machine variable.</summary>
    public async Task FillFieldAsync(string key)
    {
        var cleanKey = key.Trim();
        if (cleanKey.Length == 0 || Services?.Dialogs is null)
            return;
        if (cleanKey == VariableCatalog.Date)
        {
            await Services.Dialogs.ShowMessageAsync("自动日期", "「日期」由系统在预览与导出时自动填入当天日期，无需手动修改。");
            return;
        }
        var isManualField = cleanKey is VariableCatalog.ManualNo or VariableCatalog.ManualTitle or VariableCatalog.ManualVersion;
        if (isManualField && !_canEditManualFields)
        {
            await Services.Dialogs.ShowMessageAsync("本册信息", $"「{cleanKey}」属于具体手册的本册信息，请在制册工作台中修改。");
            return;
        }
        var owner = VariableCatalog.All.FirstOrDefault(definition => definition.Key == cleanKey)?.Source switch
        {
            VariableSource.Global => "公司资料",
            VariableSource.Builtin when isManualField => "本册信息",
            _ => Lineage is not null ? $"机型 {Lineage.Machine.Code} 的资料" : "机型资料",
        };
        var current = ResolveFieldValue(cleanKey) ?? "";
        var promptTitle = string.IsNullOrEmpty(current)
            ? $"填写「{cleanKey}」（存入{owner}）"
            : $"修改「{cleanKey}」（存入{owner}）";
        if (await Services.Dialogs.AskAsync(promptTitle, cleanKey, current) is not { Text: var entered })
            return;
        if (string.IsNullOrWhiteSpace(entered))
            return;
        SetFieldValue(cleanKey, entered);
    }

    private string Show(string text) => _displayValues is null
        ? text
        : InlineText.Resolve(text, ResolveFieldValue);

    /// <summary>
    /// Text blocks without a display condition are grouped into one text box per run keeping their raw <c>{變數}</c>
    /// tokens (rendered as inline pills on screen); tables, pictures, screens and conditional blocks keep their own editors.
    /// </summary>
    private void AddEditors(IEnumerable<Block> sources)
    {
        var run = new List<Block>();
        void FlushRun()
        {
            if (run.Count == 0) return;
            Blocks.Add(new TextRunBlockViewModel(this, run));
            run.Clear();
        }
        foreach (var block in sources)
        {
            if (BlockMarkdown.IsText(block) && block.Condition is null)
            {
                run.Add(block.Clone());
                continue;
            }
            FlushRun();
            var shown = block.Clone();
            shown.MapTexts(Show);
            var editor = BlockViewModel.From(this, shown);
            Blocks.Add(editor);
            if (_displayValues is not null)
            {
                var display = editor.ToBlock();
                _displaySources[editor.Id] = (block.Clone(), display, ManualJson.Serialize(display));
            }
        }
        FlushRun();
    }

    /// <summary>Replaces the whole content (after a conversion or an AI draft) with freshly grouped editors.</summary>
    private void ReplaceBlocks(IEnumerable<Block> blocks)
    {
        var list = blocks.ToList();
        DisposeBlocks();
        Blocks.Clear();
        _displaySources.Clear();
        AddEditors(list);
        MarkDirty();
    }

    private void DisposeBlocks()
    {
        foreach (var block in Blocks)
            if (block is IDisposable disposable)
                disposable.Dispose();
    }

    public void Dispose()
    {
        _draftCts?.Cancel();
        DisposeBlocks();
    }

    /// <summary>The machine being edited for, when known; label library lookups then prefer its own entries.</summary>
    public MachineLineage? Lineage { get; }

    public ModuleType Type { get; }

    /// <summary>The module's library key; safety.* sections are never drafted by AI.</summary>
    public string? ModuleKey { get; }

    public bool IsSafetyModule => AiService.IsSafetyModule(ModuleKey);
    public string TypeLabel => Labels.Of(Type);
    public string SourceInfo { get; }
    public ObservableCollection<BlockViewModel> Blocks { get; } = [];
    public IEnumerable<BlockViewModel> DisplayBlocks => Blocks.Where(block => (_displayFeatures ?? Lineage?.Features) is not { } features
        || Condition.Allows(Condition.Parse(block.ConditionText), features));
    internal void RefreshDisplayBlocks() => OnPropertyChanged(nameof(DisplayBlocks));

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string ConditionText { get; set; }

    [ObservableProperty]
    public partial bool IsDirty { get; set; }

    [ObservableProperty]
    public partial bool IsDrafting { get; set; }

    [ObservableProperty]
    public partial string AiStatus { get; set; } = "";

    /// <summary>AI drafting needs the machine's documents, so it is offered only when editing for a machine.</summary>
    public bool CanDraftWithAi => Lineage is not null && !IsSafetyModule && Type is ModuleType.Text or ModuleType.FaultTable;

    public string DraftHint => Type == ModuleType.FaultTable
        ? "依据本机型的 HMI 报警列表和 PLC 注释起草故障表（在「机型」页添加资料）"
        : "依据本机型的规格书、时序图和 PLC 注释起草本节，如动作说明（在「机型」页添加资料）";

    partial void OnTitleChanged(string value) => MarkDirty();
    partial void OnConditionTextChanged(string value) => MarkDirty();

    public void MarkDirty()
    {
        if (!_loading)
            IsDirty = true;
    }

    public string BuildTitle() => Title == _displayTitle ? _sourceTitle
        : MissingFieldEdit.ToFields(_preserveAutomaticFields && _displayValues is not null
            ? AutomaticFieldText.Restore(_sourceTitle, Title.Trim(), _displayValues)
            : Title.Trim());

    /// <summary>
    /// Returns automatic field keys whose occurrence count decreased compared with the loaded shared content.
    /// Deleting automatic field pills in shared text is allowed, but callers must confirm before persisting.
    /// </summary>
    public IReadOnlyList<string> RemovedSharedFields(IEnumerable<Block>? builtBlocks = null)
    {
        if (!_preserveAutomaticFields || _initialSharedFieldCounts.Count == 0)
            return [];
        var current = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var block in builtBlocks ?? BuildBlocks())
            foreach (var text in block.Texts())
                foreach (var key in InlineText.FindVariables(text))
                    current[key] = current.GetValueOrDefault(key) + 1;
        return _initialSharedFieldOrder
            .Where(key => current.GetValueOrDefault(key) < _initialSharedFieldCounts[key])
            .ToList();
    }

    /// <summary>
    /// Data typed over a 【待填：名稱】 marker during the last <see cref="BuildBlocks"/>: the caller stores it in the machine's
    /// data, and the text keeps the field (see <see cref="MissingFieldEdit"/>).
    /// </summary>
    public IReadOnlyDictionary<string, string> FilledValues => _filled;
    private readonly Dictionary<string, string> _filled = new(StringComparer.Ordinal);

    public List<Block> BuildBlocks()
    {
        _filled.Clear();
        foreach (var (key, value) in _pillFilled)
            _filled[key] = value;
        return Blocks.SelectMany(editor => editor is TextRunBlockViewModel run
            ? BuildTextRun(run)
            : editor.ToBlocks().Select(BuildBlock)).ToList();
    }

    /// <summary>
    /// Text runs already hold verbatim <c>{變數}</c> tokens rendered visually as inline pills, so rewording,
    /// formatting, reordering or duplicating fields is completely deterministic without reverse-engineering display text.
    /// </summary>
    private static IEnumerable<Block> BuildTextRun(TextRunBlockViewModel run)
    {
        if (run.IsUnchanged)
            return run.SourceBlocks.Select(block => block.Clone());
        // Any pasted 【待填：名稱】 marker is normalized back into its real {名稱} field token.
        var normalized = MissingFieldEdit.ToFields(run.Markdown);
        return run.ParseBlocks(normalized);
    }

    private Block BuildBlock(Block block)
    {
        if (!_displaySources.TryGetValue(block.Id, out var original))
        {
            // New text: a marker typed or pasted in stays a field, never literal 【待填】 text in the Word.
            block.MapTexts(MissingFieldEdit.ToFields);
            return block;
        }
        if (ManualJson.Serialize(block) == original.Snapshot) return original.Source.Clone();
        var shown = new List<string>();
        original.Display.Clone().MapTexts(text => { shown.Add(text); return text; });
        var count = 0;
        block.Clone().MapTexts(text => { count++; return text; });
        if (count == shown.Count)
        {
            var at = 0;
            block.MapTexts(text =>
            {
                var result = MissingFieldEdit.Apply(shown[at++], text);
                foreach (var (name, value) in result.Filled)
                    _filled[name] = value;
                return result.Text;
            });
        }
        return BuildChanged(block, original);
    }

    private Block BuildChanged(Block block, (Block Source, Block Display, string Snapshot) original)
    {
        if (_preserveAutomaticFields && _displayValues is not null)
        {
            var fields = new List<string>();
            original.Source.Clone().MapTexts(text => { fields.Add(text); return text; });
            if (!fields.Any(text => InlineText.FindVariables(text).Any())) return block;
            var editedFields = new List<string>();
            block.Clone().MapTexts(text => { editedFields.Add(text); return text; });
            if (fields.Count != editedFields.Count)
                throw new InvalidOperationException("此段包含自动填写的机型资料，请保留这些项目，只修改说明文字。");
            if (original.Source is TableBlock sourceTable && block is TableBlock editedTable
                && (sourceTable.Header.Count != editedTable.Header.Count || sourceTable.Rows.Count != editedTable.Rows.Count
                    || sourceTable.Rows.Where((row, index) => row.Count != editedTable.Rows[index].Count
                        || row.Count > 0 && !InlineText.FindVariables(row[0]).Any() && row[0] != editedTable.Rows[index][0]).Any()))
                throw new InvalidOperationException("此表包含自动填写的机型资料，请在机型资料中修改参数，保留表格项目顺序。");
            var index = 0;
            block.MapTexts(text => AutomaticFieldText.Restore(fields[index++], text, _displayValues));
            return block;
        }
        if (block is TableBlock edited && original.Source is TableBlock source && original.Display is TableBlock display)
            RestoreUnchangedCells(source, display, edited);
        // Data still missing stays a field, so filling it in later shows up here too.
        block.MapTexts(MissingFieldEdit.ToFields);
        return block;
    }

    private static void RestoreUnchangedCells(TableBlock source, TableBlock display, TableBlock edited)
    {
        for (var column = 0; column < Math.Min(edited.Header.Count, display.Header.Count); column++)
            if (column < source.Header.Count && edited.Header[column] == display.Header[column])
                edited.Header[column] = source.Header[column];
        // A unique, literal first-column label anchors a row even after rows are inserted or reordered.
        var anchors = display.Rows.Select((row, index) => (row, index))
            .Where(item => item.row.Count > 0 && item.index < source.Rows.Count && source.Rows[item.index].Count > 0
                && source.Rows[item.index][0] == item.row[0] && !InlineText.FindVariables(item.row[0]).Any())
            .GroupBy(item => item.row[0]).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().index);
        foreach (var row in edited.Rows)
        {
            if (row.Count == 0 || !anchors.TryGetValue(row[0], out var index)) continue;
            for (var column = 1; column < Math.Min(row.Count, display.Rows[index].Count); column++)
                if (column < source.Rows[index].Count && row[column] == display.Rows[index][column])
                    row[column] = source.Rows[index][column];
        }
    }

    public Condition? BuildCondition() => Condition.Parse(ConditionText);

    internal void Move(BlockViewModel block, int delta)
    {
        var index = Blocks.IndexOf(block);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Blocks.Count)
            return;
        Blocks.Move(index, target);
        MarkDirty();
    }

    internal void Remove(BlockViewModel block)
    {
        Blocks.Remove(block);
        if (block is IDisposable disposable)
            disposable.Dispose();
        MarkDirty();
    }

    private void Add(Block block)
    {
        Blocks.Add(BlockViewModel.From(this, block));
        MarkDirty();
    }

    /// <summary>
    /// Converts pasted Simplified Chinese to Taiwan Traditional. Screen labels and part lists stay as printed on the HMI
    /// or in the ERP.
    /// </summary>
    [RelayCommand]
    private void ConvertToTaiwan()
    {
        try
        {
            var converter = ChineseConverter.Shared;
            var blocks = BuildBlocks();
            if (Type != ModuleType.Bom)
                foreach (var block in blocks)
                    block.MapTexts(converter.ToTaiwan);
            Title = converter.ToTaiwan(Title);
            ReplaceBlocks(blocks);
            AiStatus = "";
        }
        catch (InvalidOperationException ex)
        {
            UiLog.Failure(ex);
            AiStatus = ex.Message;
        }
    }

    [RelayCommand]
    private void CancelDraft() => _draftCts?.Cancel();

    /// <summary>Asks the model for a draft of this section and lets the user replace or append after previewing it.</summary>
    [RelayCommand]
    private async Task DraftWithAi()
    {
        if (Lineage is null || IsDrafting)
            return;
        using var cts = new CancellationTokenSource();
        _draftCts = cts;
        IsDrafting = true;
        AiStatus = "AI 正在起草…（通常需要半分钟到两分钟）";
        try
        {
            var draft = await Services.Ai.DraftSectionAsync(Lineage.Machine.Id, Type, BuildBlocks(), cts.Token, moduleKey: ModuleKey);
            AiStatus = "";
            if (draft.Blocks.Count == 0)
            {
                await Services.Dialogs.ShowMessageAsync("AI 没有起草出内容", string.Join(Environment.NewLine, draft.Warnings.Prepend("请检查参考资料是否包含本节需要的信息。")));
                return;
            }
            var decision = await Services.Dialogs.ReviewDraftAsync($"AI 起草：{Title}", draft.Blocks, draft.Warnings, canAppend: Blocks.Count > 0);
            if (decision is null)
                return;
            ReplaceBlocks(decision == DraftDecision.Replace ? draft.Blocks : BuildBlocks().Concat(draft.Blocks));
            AiStatus = "已放入 AI 草稿（尚未保存）。请逐条核对，确认后删除【待確認】再保存。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            AiStatus = "已取消 AI 起草。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            AiStatus = "";
            await Services.Dialogs.ShowMessageAsync("AI 起草失败", AiErrors.Describe(ex));
        }
        finally
        {
            if (ReferenceEquals(_draftCts, cts)) _draftCts = null;
            IsDrafting = false;
        }
    }

    /// <summary>New text goes into the last text box when the section ends with one, otherwise into a new one.</summary>
    private void AddText(string starter)
    {
        if (Blocks.LastOrDefault() is TextRunBlockViewModel last)
            last.Markdown = last.Markdown.Trim().Length == 0 ? starter : last.Markdown.TrimEnd() + "\n\n" + starter;
        else
            Blocks.Add(new TextRunBlockViewModel(this, [], starter));
        MarkDirty();
    }

    [RelayCommand]
    private void AddParagraph() => AddText("");

    [RelayCommand]
    private void AddSubheading() => AddText("## ");

    [RelayCommand]
    private void AddList() => AddText("- ");

    [RelayCommand]
    private void AddTable() => Add(new TableBlock { Header = ["項目", "說明"] });

    [RelayCommand]
    private void AddNotice() => AddText($"> {BlockMarkdown.NoticeWord(NoticeLevel.Caution)}：");

    [RelayCommand]
    private async Task AddImage()
    {
        if (await Services.Dialogs.PickImageAsync() is not { } path)
            return;
        try
        {
            Add(new ImageBlock { Asset = Services.Assets.Import(path) });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            await Services.Dialogs.ShowMessageAsync("无法加载图片", ex.Message);
        }
    }

    [RelayCommand]
    private async Task AddScreen()
    {
        var path = await Services.Dialogs.PickImageAsync();
        try
        {
            Add(new ScreenBlock { Asset = path is null ? null : Services.Assets.Import(path) });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            await Services.Dialogs.ShowMessageAsync("无法加载图片", ex.Message);
        }
    }
}

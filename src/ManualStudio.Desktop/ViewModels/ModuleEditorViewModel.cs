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
public sealed partial class ModuleEditorViewModel : ViewModelBase
{
    private bool _loading = true;
    private readonly Dictionary<Guid, (Block Source, Block Display, string Snapshot)> _displaySources = [];
    private readonly string _sourceTitle;
    private readonly string _displayTitle;
    private readonly IReadOnlyDictionary<string, string>? _displayValues;
    private readonly bool _preserveAutomaticFields;
    private readonly IReadOnlyList<string>? _displayFeatures;

    public ModuleEditorViewModel(AppServices services, ModuleType type, string title, IEnumerable<Block> blocks, Condition? condition,
        string sourceInfo, MachineLineage? lineage = null, string? moduleKey = null,
        IReadOnlyDictionary<string, string>? displayValues = null, bool preserveAutomaticFields = false,
        IReadOnlyList<string>? displayFeatures = null)
    {
        Services = services;
        ModuleKey = moduleKey;
        Lineage = lineage;
        Type = type;
        _displayValues = displayValues;
        _preserveAutomaticFields = preserveAutomaticFields;
        _displayFeatures = displayFeatures;
        _sourceTitle = title;
        _displayTitle = Show(title);
        Title = _displayTitle;
        ConditionText = condition?.ToString() ?? "";
        SourceInfo = sourceInfo;
        AddEditors(blocks);
        _loading = false;
        Blocks.CollectionChanged += (_, _) => RefreshDisplayBlocks();
    }

    public AppServices Services { get; }

    private string Show(string text) => _displayValues is null ? text : InlineText.Resolve(text, key => _displayValues.GetValueOrDefault(key));

    /// <summary>
    /// Text blocks without a display condition are grouped into one text box per run; tables, pictures, screens and
    /// conditional blocks keep their own editors. Remembers what each block showed, so unchanged blocks keep their source.
    /// </summary>
    private void AddEditors(IEnumerable<Block> sources)
    {
        var run = new List<(Block Source, Block Shown)>();
        void FlushRun()
        {
            if (run.Count == 0) return;
            Blocks.Add(new TextRunBlockViewModel(this, run.Select(r => r.Shown).ToList()));
            if (_displayValues is not null)
                foreach (var (source, shown) in run)
                    _displaySources[shown.Id] = (source.Clone(), shown.Clone(), ManualJson.Serialize(shown));
            run.Clear();
        }
        foreach (var block in sources)
        {
            var shown = block.Clone();
            shown.MapTexts(Show);
            if (BlockMarkdown.IsText(block) && block.Condition is null)
            {
                run.Add((block, shown));
                continue;
            }
            FlushRun();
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
        Blocks.Clear();
        _displaySources.Clear();
        AddEditors(list);
        MarkDirty();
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
        : _preserveAutomaticFields && _displayValues is not null ? AutomaticFieldText.Restore(_sourceTitle, Title.Trim(), _displayValues) : Title.Trim();

    /// <summary>
    /// Data typed over a 【待填：名稱】 marker during the last <see cref="BuildBlocks"/>: the caller stores it in the machine's
    /// data, and the text keeps the field (see <see cref="MissingFieldEdit"/>).
    /// </summary>
    public IReadOnlyDictionary<string, string> FilledValues => _filled;
    private readonly Dictionary<string, string> _filled = new(StringComparer.Ordinal);

    public List<Block> BuildBlocks()
    {
        _filled.Clear();
        return Blocks.SelectMany(editor => editor is TextRunBlockViewModel run
                && _preserveAutomaticFields && _displayValues is not null
            ? BuildProtectedTextRun(run)
            : editor.ToBlocks().Select(BuildBlock)).ToList();
    }

    /// <summary>
    /// Formatting can split, join or change the type of a text block. Restore the fields in the whole text run before
    /// parsing its new shape; a new block id must never turn a shared field into this machine's displayed value.
    /// Conditional blocks are not part of a run and retain their existing, separate protection.
    /// </summary>
    private IEnumerable<Block> BuildProtectedTextRun(TextRunBlockViewModel run)
    {
        var sources = run.ShownBlocks.Select(block => _displaySources.TryGetValue(block.Id, out var original)
            ? original.Source.Clone() : block.Clone()).ToList();
        if (run.IsUnchanged)
            return sources;
        if (!sources.SelectMany(block => block.Texts()).Any(text => InlineText.FindVariables(text).Any()))
            return run.ToBlocks().Select(BuildBlock);

        var order = ProtectedTextOrder(sources, run.ShownBlocks, run.Markdown);
        var sourceText = BlockMarkdown.ToMarkdown(order.Select(index => sources[index]));
        var shownText = BlockMarkdown.ToMarkdown(order.Select(index => run.ShownBlocks[index]));
        var missing = MissingFieldEdit.Apply(shownText, run.Markdown);
        var restored = AutomaticFieldText.Restore(sourceText, missing.Text, _displayValues!);
        foreach (var (name, value) in missing.Filled)
            _filled[name] = value;
        return run.ParseBlocks(restored);
    }

    /// <summary>
    /// Whole passages may be moved, including two fields with the same display value. Only unique, unchanged text
    /// anchors establish their new order. Formatting and whitespace are ignored for anchoring, but the subsequent
    /// Restore still verifies the exact field values. An ambiguous move is refused rather than assigned by position.
    /// </summary>
    private IReadOnlyList<int> ProtectedTextOrder(IReadOnlyList<Block> sources, IReadOnlyList<Block> shown, string edited)
    {
        static string Plain(IEnumerable<string> texts) => new(InlineText.StripMarkup(string.Join("\n", texts))
            .Where(character => !char.IsWhiteSpace(character)).ToArray());
        var fields = sources.Select((block, index) => (Index: index,
                Keys: block.Texts().SelectMany(InlineText.FindVariables).Distinct().ToList()))
            .Where(item => item.Keys.Count > 0).ToList();
        var body = Plain(BlockMarkdown.Parse(edited).SelectMany(block => block.Texts()));
        var anchors = new List<(int Index, int Start, int End)>();
        foreach (var field in fields)
        {
            var text = Plain(shown[field.Index].Texts());
            var start = text.Length == 0 ? -1 : body.IndexOf(text, StringComparison.Ordinal);
            if (start >= 0 && body.IndexOf(text, start + 1, StringComparison.Ordinal) < 0)
                anchors.Add((field.Index, start, start + text.Length));
        }
        var ordered = anchors.OrderBy(anchor => anchor.Start).ToList();
        var allAnchored = anchors.Count == fields.Count
            && !ordered.Zip(ordered.Skip(1), (left, right) => left.End > right.Start).Any(overlaps => overlaps);
        if (allAnchored && !ordered.Select(anchor => anchor.Index).SequenceEqual(fields.Select(field => field.Index)))
            return ordered.Select(anchor => anchor.Index).ToList();

        // Different keys can display the same value. Without their full text anchors, ordering alone cannot distinguish
        // an ordinary rewrite from a move that would silently swap their identities.
        var ambiguousValues = fields.SelectMany(field => field.Keys).Distinct()
            .GroupBy(key => InlineText.Resolve("{" + key + "}", name => _displayValues!.GetValueOrDefault(name)), StringComparer.Ordinal)
            .Any(group => group.Count() > 1);
        if (!allAnchored && ambiguousValues && body != Plain(shown.SelectMany(block => block.Texts())))
            throw new InvalidOperationException("自动填写项的显示值相同，无法可靠判断修改后的来源；请保留含参数段落的文字，分别调整格式或普通说明。");
        return Enumerable.Range(0, sources.Count).ToList();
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
        var converter = ChineseConverter.Shared;
        var blocks = BuildBlocks();
        if (Type != ModuleType.Bom)
            foreach (var block in blocks)
                block.MapTexts(converter.ToTaiwan);
        Title = converter.ToTaiwan(Title);
        ReplaceBlocks(blocks);
    }

    /// <summary>Asks the model for a draft of this section and lets the user replace or append after previewing it.</summary>
    [RelayCommand]
    private async Task DraftWithAi()
    {
        if (Lineage is null)
            return;
        IsDrafting = true;
        AiStatus = "AI 正在起草…（通常需要半分钟到两分钟）";
        try
        {
            var draft = await Services.Ai.DraftSectionAsync(Lineage.Machine.Id, Type, BuildBlocks(), moduleKey: ModuleKey);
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
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            AiStatus = "";
            await Services.Dialogs.ShowMessageAsync("AI 起草失败", AiErrors.Describe(ex));
        }
        finally
        {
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
        if (await Services.Dialogs.PickImageAsync() is { } path)
            Add(new ImageBlock { Asset = Services.Assets.Import(path) });
    }

    [RelayCommand]
    private async Task AddScreen()
    {
        var path = await Services.Dialogs.PickImageAsync();
        Add(new ScreenBlock { Asset = path is null ? null : Services.Assets.Import(path) });
    }
}

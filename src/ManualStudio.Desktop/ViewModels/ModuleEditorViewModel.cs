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
        string Show(string text) => displayValues is null ? text : InlineText.Resolve(text, key => displayValues.GetValueOrDefault(key));
        _sourceTitle = title;
        _displayTitle = Show(title);
        Title = _displayTitle;
        ConditionText = condition?.ToString() ?? "";
        SourceInfo = sourceInfo;
        foreach (var block in blocks)
        {
            var shown = block.Clone();
            shown.MapTexts(Show);
            var editor = BlockViewModel.From(this, shown);
            Blocks.Add(editor);
            if (displayValues is not null)
            {
                var display = editor.ToBlock();
                _displaySources[editor.Id] = (block.Clone(), display, ManualJson.Serialize(display));
            }
        }
        _loading = false;
        Blocks.CollectionChanged += (_, _) => RefreshDisplayBlocks();
    }

    public AppServices Services { get; }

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

    public List<Block> BuildBlocks() => Blocks.Select(editor =>
    {
        var block = editor.ToBlock();
        if (!_displaySources.TryGetValue(editor.Id, out var original)) return block;
        if (ManualJson.Serialize(block) == original.Snapshot) return original.Source.Clone();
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
        return block;
    }).ToList();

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
    /// Converts pasted Simplified Chinese to Taiwan Traditional. Screen labels and part lists only get character conversion,
    /// because they must match what is printed on the HMI or in the ERP.
    /// </summary>
    [RelayCommand]
    private void ConvertToTaiwan()
    {
        var converter = ChineseConverter.Shared;
        var literal = Type == ModuleType.Bom;
        var blocks = BuildBlocks();
        foreach (var block in blocks)
        {
            block.MapTexts(text => literal ? converter.ToTraditional(text) : converter.ToTaiwan(text));
            if (block is ScreenBlock screen)
                foreach (var element in screen.Elements)
                    element.Label = converter.ToTraditional(element.Label);
        }
        Title = converter.ToTaiwan(Title);
        Blocks.Clear();
        foreach (var block in blocks)
            Blocks.Add(BlockViewModel.From(this, block));
        MarkDirty();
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
            if (decision == DraftDecision.Replace)
                Blocks.Clear();
            foreach (var block in draft.Blocks)
                Blocks.Add(BlockViewModel.From(this, block));
            MarkDirty();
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

    [RelayCommand]
    private void AddParagraph() => Add(new ParagraphBlock());

    [RelayCommand]
    private void AddSubheading() => Add(new SubheadingBlock());

    [RelayCommand]
    private void AddList() => Add(new ListBlock());

    [RelayCommand]
    private void AddTable() => Add(new TableBlock { Header = ["項目", "說明"] });

    [RelayCommand]
    private void AddNotice() => Add(new NoticeBlock());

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

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Language;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Block-structured editor for one module's title, condition and content. Shared by the workbench and the library page.</summary>
public sealed partial class ModuleEditorViewModel : ViewModelBase
{
    private bool _loading = true;

    public ModuleEditorViewModel(AppServices services, ModuleType type, string title, IEnumerable<Block> blocks, Condition? condition,
        string sourceInfo, MachineLineage? lineage = null, string? moduleKey = null)
    {
        Services = services;
        ModuleKey = moduleKey;
        Lineage = lineage;
        Type = type;
        Title = title;
        ConditionText = condition?.ToString() ?? "";
        SourceInfo = sourceInfo;
        foreach (var block in blocks)
            Blocks.Add(BlockViewModel.From(this, block));
        _loading = false;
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

    public List<Block> BuildBlocks() => Blocks.Select(b => b.ToBlock()).ToList();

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

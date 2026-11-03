using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Model;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Term base (术语库): fixed translations and explanations, Excel round trip, Google glossary sync.</summary>
public sealed partial class TermsViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    private Term? _term;
    private string _snapshot = "";
    private bool _suppressSelection;

    public ObservableCollection<Term> Terms { get; } = [];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial Term? SelectedTerm { get; set; }
    [ObservableProperty] public partial bool HasTerm { get; set; }
    [ObservableProperty] public partial string Source { get; set; } = "";
    [ObservableProperty] public partial string AliasesText { get; set; } = "";
    [ObservableProperty] public partial bool DoNotTranslate { get; set; }
    [ObservableProperty] public partial string English { get; set; } = "";
    [ObservableProperty] public partial string Thai { get; set; } = "";
    [ObservableProperty] public partial string Vietnamese { get; set; } = "";
    [ObservableProperty] public partial string DefinitionZh { get; set; } = "";
    [ObservableProperty] public partial string DefinitionEn { get; set; } = "";
    [ObservableProperty] public partial string DefinitionTh { get; set; } = "";
    [ObservableProperty] public partial string DefinitionVi { get; set; } = "";
    [ObservableProperty] public partial string Notes { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string Count { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }

    public void Activate()
    {
        Refresh(SelectedTerm?.Id);
        // Re-read the term every time the page is shown (an Excel import or pack import may have changed it).
        if (SelectedTerm is { } term)
            Edit(term);
        else if (!HasUnsavedChanges)
        {
            _term = null;
            HasTerm = false;
        }
    }

    partial void OnSearchChanged(string value) => Refresh(SelectedTerm?.Id);

    /// <summary>The editor's fields; comparing against the snapshot avoids a per-property dirty flag.</summary>
    private string Snapshot() => string.Join('\u0001', Source, AliasesText, DoNotTranslate, English, Thai, Vietnamese,
        DefinitionZh, DefinitionEn, DefinitionTh, DefinitionVi, Notes);

    public bool HasUnsavedChanges => _term is not null && Snapshot() != _snapshot;

    public async Task<bool> TrySavePendingAsync() => await SaveCoreAsync();

    /// <summary>Rebuilds the list without touching the editor, so typing in the search box never discards edits.</summary>
    private void Refresh(int? selectId)
    {
        Terms.Clear();
        foreach (var term in services.Terms.List(Search))
            Terms.Add(term);
        var all = services.Terms.List();
        var gaps = ManualLanguages.Targets.Select(l => (l, all.Count(t => t.In(l) is null))).Where(g => g.Item2 > 0).ToList();
        Count = $"{Terms.Count} 条" + (gaps.Count > 0 ? "（缺译名：" + string.Join("，", gaps.Select(g => $"{ManualLanguages.NameOf(g.l)} {g.Item2}")) + "）" : "");
        _suppressSelection = true;
        try
        {
            SelectedTerm = selectId is int id ? Terms.FirstOrDefault(t => t.Id == id) : null;
        }
        finally
        {
            _suppressSelection = false;
        }
        HasTerm = _term is not null;
    }

    partial void OnSelectedTermChanged(Term? value)
    {
        if (_suppressSelection || value is null)
            return;
        if (value.Id == _term?.Id && value.Id != 0)
            return; // the list was refreshed; the editor already shows this term
        if (!HasUnsavedChanges)
        {
            Edit(value);
            return;
        }
        _ = SwitchTermAsync(value);
    }

    /// <summary>Picking another term while this one has unsaved edits: 保存 / 不保存 / 取消.</summary>
    private async Task SwitchTermAsync(Term target)
    {
        var decision = await services.Dialogs.AskSaveAsync("未保存的修改",
            $"「{_term?.Source ?? "当前术语"}」有未保存的修改，切换到「{target.Source}」前要保存吗？");
        if (decision == SaveDecision.Cancel || (decision == SaveDecision.Save && !await SaveCoreAsync()))
        {
            RestoreSelection();
            return;
        }
        Edit(target);
    }

    private void RestoreSelection()
    {
        _suppressSelection = true;
        try
        {
            SelectedTerm = _term is null ? null : Terms.FirstOrDefault(t => t.Id == _term.Id);
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void Edit(Term term)
    {
        _term = term;
        Source = term.Source;
        AliasesText = string.Join("、", term.Aliases);
        DoNotTranslate = term.DoNotTranslate;
        English = term.Translations.GetValueOrDefault(ManualLanguages.English, "");
        Thai = term.Translations.GetValueOrDefault(ManualLanguages.Thai, "");
        Vietnamese = term.Translations.GetValueOrDefault(ManualLanguages.Vietnamese, "");
        DefinitionZh = term.Definitions.GetValueOrDefault(ManualLanguages.Source, "");
        DefinitionEn = term.Definitions.GetValueOrDefault(ManualLanguages.English, "");
        DefinitionTh = term.Definitions.GetValueOrDefault(ManualLanguages.Thai, "");
        DefinitionVi = term.Definitions.GetValueOrDefault(ManualLanguages.Vietnamese, "");
        Notes = term.Notes ?? "";
        HasTerm = true;
        _snapshot = Snapshot();
        Status = "";
    }

    [RelayCommand]
    private async Task New()
    {
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "新建术语前，要保存当前术语未保存的修改吗？"))
            return;
        SelectedTerm = null;
        Edit(new Term());
    }

    [RelayCommand]
    private async Task Save()
    {
        if (await SaveCoreAsync())
            Status = "已保存。术语改动需要「同步到 Google」后才会在机器翻译中生效。";
    }

    /// <summary>Writes the form; returns false when the term base refused the change.</summary>
    private async Task<bool> SaveCoreAsync()
    {
        if (_term is null)
            return false;
        try
        {
            var saved = services.Terms.Save(new Term
            {
                Id = _term.Id,
                Source = Source,
                Aliases = AliasesText.Split(['、', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                DoNotTranslate = DoNotTranslate,
                Translations = new() { [ManualLanguages.English] = English, [ManualLanguages.Thai] = Thai, [ManualLanguages.Vietnamese] = Vietnamese },
                Definitions = new()
                {
                    [ManualLanguages.Source] = DefinitionZh,
                    [ManualLanguages.English] = DefinitionEn,
                    [ManualLanguages.Thai] = DefinitionTh,
                    [ManualLanguages.Vietnamese] = DefinitionVi,
                },
                Notes = Notes,
            }, services.Author);
            Refresh(saved.Id);
            Edit(saved);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法保存", ex.Message);
            return false;
        }
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (_term is not { Id: > 0 } term)
            return;
        if (!await services.Dialogs.ConfirmAsync("删除术语", $"删除术语「{term.Source}」？", "删除"))
            return;
        services.Terms.Delete(term.Id);
        _term = null;
        HasTerm = false;
        Refresh(null);
    }

    [RelayCommand]
    private async Task ExportExcel()
    {
        if (await services.Dialogs.SaveFileAsync("导出术语表", "術語庫.xlsx", "Excel 文件", "xlsx", services.Paths.ExportsDir) is not { } path)
            return;
        services.Terms.ExportWorkbook(path);
        Status = $"已导出到 {path}。可交给译者补齐泰文、越南文后用「导入 Excel」导回。";
    }

    [RelayCommand]
    private async Task ImportExcel()
    {
        if (await services.Dialogs.PickFileAsync("导入术语表", "Excel 文件", ["*.xlsx"]) is not { } path)
            return;
        try
        {
            var (added, updated) = services.Terms.ImportWorkbook(path, services.Author);
            Refresh(SelectedTerm?.Id);
            Status = $"已导入：新增 {added} 条，更新 {updated} 条。";
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法导入", ex.Message);
        }
    }

    [RelayCommand]
    private async Task SyncGoogle()
    {
        if (services.Translation.GoogleOptions().Problem is { } problem)
        {
            await services.Dialogs.ShowMessageAsync("Google 翻译尚未设置", problem);
            return;
        }
        IsBusy = true;
        Status = "正在上传术语表并建立 Google 术语表（约 1–2 分钟）…";
        try
        {
            var entries = await services.Translation.SyncGlossaryAsync();
            Status = $"已同步到 Google：{entries} 条术语。之后的机器翻译会强制使用术语库的译名。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or Grpc.Core.RpcException or Google.GoogleApiException)
        {
            UiLog.Failure(ex);
            Status = "同步失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

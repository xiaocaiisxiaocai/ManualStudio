using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Data.Translation;
using ManualStudio.Desktop.Services;
using ManualStudio.Translation;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>One language's translation of one sentence, editable in place.</summary>
public sealed partial class TranslationCellViewModel : ViewModelBase
{
    private readonly string _source;
    private readonly IReadOnlyList<Term> _terms;
    private readonly TranslationSuggestion? _suggestion;
    private bool _loading = true;

    public TranslationCellViewModel(string language, string source, TranslationEntry? entry, IReadOnlyList<Term> terms,
        TranslationSuggestion? suggestion = null)
    {
        Language = language;
        _source = source;
        _terms = terms;
        _suggestion = suggestion;
        Text = entry?.Text ?? "";
        Reviewed = entry?.Status == TranslationStatus.Reviewed;
        Origin = entry?.Origin ?? "";
        _loading = false;
    }

    public string Language { get; }
    public string Origin { get; private set; }
    public bool IsDirty { get; private set; }

    [ObservableProperty]
    public partial string Text { get; set; }

    [ObservableProperty]
    public partial bool Reviewed { get; set; }

    /// <summary>Problem found by the AI translation check (kept until the next check; not saved).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAiNote))]
    public partial string AiNote { get; set; } = "";

    public bool HasAiNote => AiNote.Length > 0;

    public bool IsMissing => Text.Trim().Length == 0;

    /// <summary>A similar sentence's translation is offered while this one has none.</summary>
    public bool HasSuggestion => IsMissing && _suggestion is not null;

    public string SuggestionText => _suggestion is null ? ""
        : $"相似句（{_suggestion.Similarity:P0}{(_suggestion.Reviewed ? "，已审核" : "")}）：{_suggestion.Text}";

    public string SuggestionSource => _suggestion is null ? "" : "相似的原文：" + _suggestion.Source;

    /// <summary>Takes the similar sentence's translation as a draft to edit (it stays unreviewed).</summary>
    [RelayCommand]
    public void UseSuggestion()
    {
        if (HasSuggestion)
            Text = _suggestion!.Text;
    }

    public string Background => IsMissing ? "#FDECEA" : Reviewed ? "#E8F5E9" : "#FFF8E1";

    /// <summary>Terms whose fixed translation is not used, e.g. "⚠ 原點復歸 → homing".</summary>
    public string TermWarning => IsMissing ? "" : string.Join("；", TermTools.Mismatches(_source, Text, _terms, Language)
        .Select(t => $"⚠ {t.Source} → {t.In(Language)}"));

    partial void OnTextChanged(string value) => Changed();
    partial void OnReviewedChanged(bool value) => Changed();

    private void Changed()
    {
        if (_loading)
            return;
        IsDirty = true;
        OnPropertyChanged(nameof(Background));
        OnPropertyChanged(nameof(TermWarning));
        OnPropertyChanged(nameof(IsMissing));
        OnPropertyChanged(nameof(HasSuggestion));
    }

    public void MarkSaved()
    {
        IsDirty = false;
        Origin = "人工";
    }
}

public sealed class SegmentRowViewModel(SegmentRow row, IReadOnlyList<Term> terms)
{
    public string Source { get; } = row.Segment.Text;

    public string KindLabel { get; } = row.Segment.Kind switch
    {
        SegmentKind.Title => "标题",
        SegmentKind.ScreenLabel => "画面文字（译名）",
        SegmentKind.Variable => "变量值",
        _ => "正文",
    };

    public string Location { get; } = string.Join("／", row.Segment.Locations.Take(3)) + (row.Segment.Locations.Count > 3 ? "…" : "");
    public TranslationCellViewModel En { get; } = new(ManualLanguages.English, row.Segment.Text, row.Translations[ManualLanguages.English], terms,
        row.Suggestions.GetValueOrDefault(ManualLanguages.English));
    public TranslationCellViewModel Th { get; } = new(ManualLanguages.Thai, row.Segment.Text, row.Translations[ManualLanguages.Thai], terms,
        row.Suggestions.GetValueOrDefault(ManualLanguages.Thai));
    public TranslationCellViewModel Vi { get; } = new(ManualLanguages.Vietnamese, row.Segment.Text, row.Translations[ManualLanguages.Vietnamese], terms,
        row.Suggestions.GetValueOrDefault(ManualLanguages.Vietnamese));
    public IEnumerable<TranslationCellViewModel> Cells => [En, Th, Vi];
}

/// <summary>
/// Translation workbench for one manual: every sentence with its English, Thai and Vietnamese translation,
/// machine translation of what is missing, and Excel review round trips for native speakers.
/// </summary>
public sealed partial class TranslationViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    private const string ProxyHint =
        "\n请到「设置」页填写代理地址（如 http://127.0.0.1:7890）；留空则使用 Windows 系统代理。国内网络通常需要代理。";

    private List<SegmentRowViewModel> _all = [];
    private bool _suppressManualChange;
    private int? _loadedManualId;
    private int _switchVersion;
    private CancellationTokenSource? _cancel;

    public ObservableCollection<ManualSummary> Manuals { get; } = [];
    public ObservableCollection<SegmentRowViewModel> Rows { get; } = [];

    /// <summary>Whole-manual mode: one translation job, one synchronisation check, one confirmation.</summary>
    public ObservableCollection<string> WholeReport { get; } = [];

    /// <summary>Recent whole-manual translation jobs: one submit, one output, with the reasons a job was not delivered.</summary>
    public ObservableCollection<TranslationJobSummary> Jobs { get; } = [];
    public IReadOnlyList<Choice> Filters { get; } =
    [
        new("全部句子", "all"),
        new("有未翻译", "missing"),
        new("有未审核", "draft"),
        new("术语不一致", "terms"),
        new("AI 质疑", "ai"),
        new("有相似句可参考", "similar"),
    ];

    [ObservableProperty] public partial ManualSummary? SelectedManual { get; set; }
    [ObservableProperty] public partial Choice Filter { get; set; } = new("全部句子", "all");
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial string Summary { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool CanCancel { get; set; }

    /// <summary>逐句明细只在需要人工处理个别句子时展开；默认视图是整册作业。</summary>
    [ObservableProperty] public partial bool ShowSentenceDetails { get; set; }
    [ObservableProperty] public partial string WholeCheckSummary { get; set; } = "";
    [ObservableProperty] public partial bool CanConfirmWhole { get; set; }

    public void Activate()
    {
        var selected = _loadedManualId ?? SelectedManual?.Id;
        Manuals.Clear();
        foreach (var manual in services.Manuals.List())
            Manuals.Add(manual);
        Filter = Filters[0];
        _suppressManualChange = true;
        try
        {
            SelectedManual = Manuals.FirstOrDefault(m => m.Id == selected) ?? Manuals.FirstOrDefault();
        }
        finally
        {
            _suppressManualChange = false;
        }
        Reload();
        var route = services.Translation.Route() == TranslationRoute.EnglishPivot ? "先译英文，再由英文译泰文、越南文" : "中文直接译成各语言";
        Status = services.Translation.ProviderProblem() is { } problem
            ? $"Google 翻译尚未设置：{problem}（可在「设置」页填写；未设置时仍可手动翻译或用 Excel 审核表）"
            : $"翻译路线：{route}。";
    }

    partial void OnSelectedManualChanged(ManualSummary? value)
    {
        if (_suppressManualChange || value is null)
            return;
        if (HasUnsaved)
        {
            _ = SwitchManualAsync(value, ++_switchVersion);
            return;
        }
        _switchVersion++;
        Reload();
    }

    /// <summary>Switching manuals while cells have unsaved edits: 保存 / 不保存 / 取消.</summary>
    private async Task SwitchManualAsync(ManualSummary target, int version)
    {
        var previousId = _loadedManualId;
        var decision = await services.Dialogs.AskSaveAsync("未保存的修改",
            $"「{Manuals.FirstOrDefault(m => m.Id == previousId)?.Title ?? "当前手册"}」的译文有未保存的修改，切换到「{target.Title}」前要保存吗？");
        if (version != _switchVersion)
            return;
        if (decision == SaveDecision.Cancel || (decision == SaveDecision.Save && !SaveCore()))
        {
            RestoreManualSelection(previousId);
            return;
        }
        if (version != _switchVersion)
            return;
        Reload();
    }

    private void RestoreManualSelection(int? manualId)
    {
        _suppressManualChange = true;
        try
        {
            SelectedManual = Manuals.FirstOrDefault(m => m.Id == manualId);
        }
        finally
        {
            _suppressManualChange = false;
        }
    }

    /// <summary>True when saving accepted every dirty cell; false means the caller must not continue.</summary>
    private bool SaveCore()
    {
        try
        {
            Save();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "保存失败：" + ex.Message;
            return false;
        }
    }

    public bool HasUnsavedChanges => HasUnsaved;

    public async Task<bool> TrySavePendingAsync()
    {
        await Task.CompletedTask;
        return SaveCore();
    }
    partial void OnFilterChanged(Choice value) => ApplyFilter();
    partial void OnSearchChanged(string value) => ApplyFilter();

    private void Reload()
    {
        _all = [];
        _loadedManualId = SelectedManual?.Id;
        if (SelectedManual is not null && services.Manuals.Load(SelectedManual.Id) is { } manual)
        {
            var terms = services.Terms.List();
            _all = services.Translation.Segments(manual).Select(r => new SegmentRowViewModel(r, terms)).ToList();
        }
        // A new manual/state invalidates the previous check: never confirm a report that belongs to older bytes.
        WholeReport.Clear();
        WholeCheckSummary = "";
        CanConfirmWhole = false;
        ApplyFilter();
        UpdateSummary();
        _ = LoadJobsAsync();
    }

    private void ApplyFilter()
    {
        var term = Search.Trim();
        var filter = Filter?.Value as string ?? "all";
        Rows.Clear();
        foreach (var row in _all)
        {
            if (term.Length > 0 && !row.Source.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !row.Cells.Any(c => c.Text.Contains(term, StringComparison.OrdinalIgnoreCase)))
                continue;
            var keep = filter switch
            {
                "missing" => row.Cells.Any(c => c.IsMissing),
                "draft" => row.Cells.Any(c => !c.IsMissing && !c.Reviewed),
                "terms" => row.Cells.Any(c => c.TermWarning.Length > 0),
                "ai" => row.Cells.Any(c => c.HasAiNote),
                "similar" => row.Cells.Any(c => c.HasSuggestion),
                _ => true,
            };
            if (keep)
                Rows.Add(row);
        }
    }

    private void UpdateSummary()
    {
        if (_all.Count == 0)
        {
            Summary = "";
            return;
        }
        Summary = $"共 {_all.Count} 句　" + string.Join("　", ManualLanguages.Targets.Select(language =>
        {
            var cells = _all.SelectMany(r => r.Cells).Where(c => c.Language == language).ToList();
            return $"{ManualLanguages.NameOf(language)}：已审核 {cells.Count(c => c.Reviewed && !c.IsMissing)}，草稿 {cells.Count(c => !c.Reviewed && !c.IsMissing)}，未翻译 {cells.Count(c => c.IsMissing)}";
        }));
    }

    [RelayCommand]
    private void Save()
    {
        var saved = 0;
        foreach (var row in _all)
        {
            foreach (var cell in row.Cells.Where(c => c.IsDirty))
            {
                services.Translation.Save(row.Source, cell.Language, cell.Text,
                    cell.Reviewed ? TranslationStatus.Reviewed : TranslationStatus.Draft, "人工", services.Author);
                cell.MarkSaved();
                saved++;
            }
        }
        UpdateSummary();
        Status = saved == 0 ? "没有需要保存的修改。" : $"已保存 {saved} 处修改。";
    }

    private bool HasUnsaved => _all.Any(r => r.Cells.Any(c => c.IsDirty));

    /// <summary>Offers to save dirty cells; false means the user cancelled or saving failed.</summary>
    private async Task<bool> SaveFirstAsync()
    {
        if (!HasUnsaved)
            return true;
        return await services.Dialogs.AskSaveAsync("未保存的修改", "继续之前，要保存当前修改吗？") switch
        {
            SaveDecision.Save => SaveCore(),
            SaveDecision.Discard => true,
            _ => false,
        };
    }

    /// <summary>Whole-manual mode puts "all three languages" first, so one submit really covers the whole manual.</summary>
    private static IReadOnlyList<Choice> LanguageChoices(bool includeAll)
    {
        Choice[] all = includeAll ? [new Choice("全部三种语言", "all")] : [];
        return [.. all, .. ManualLanguages.Targets.Select(l => new Choice(ManualLanguages.NameOf(l), l))];
    }

    private static IReadOnlyList<string> Languages(object? choice) =>
        choice as string == "all" ? ManualLanguages.Targets : [(string)choice!];

    /// <summary>
    /// Whole-manual synchronisation check: one report for every segment in every language. Replaces opening the
    /// sentence grid and ticking hundreds of "已审核" boxes; only real problems (missing, terms, tokens) are listed.
    /// </summary>
    [RelayCommand]
    private void CheckWhole()
    {
        var cells = _all.SelectMany(row => row.Cells.Select(cell => new WholeTranslationCell(
            row.Source, cell.Language, cell.Text, cell.Reviewed, cell.TermWarning, cell.AiNote))).ToList();
        if (cells.Count == 0)
        {
            WholeCheckSummary = "当前手册没有可检查的句子。";
            CanConfirmWhole = false;
            return;
        }
        var report = WholeTranslationChecker.Check(cells, ManualLanguages.Targets);
        WholeReport.Clear();
        foreach (var line in report.Lines) WholeReport.Add(line);
        WholeCheckSummary = report.Headline;
        CanConfirmWhole = report.ReadyToConfirm;
        Status = report.ReadyToConfirm
            ? "整册同步检查通过；可点「整册确认」一次性标记全部译文为已审核。"
            : "整册同步检查发现阻断问题；按报告处理（整册翻译／术语／变量）后重新检查。";
    }

    /// <summary>
    /// One confirmation for the whole manual: after the synchronisation check passes, every segment of every target
    /// language is marked reviewed. This is the single human action that satisfies the formal release gate.
    /// </summary>
    [RelayCommand]
    private void ConfirmWhole()
    {
        if (!CanConfirmWhole)
        {
            Status = "请先运行「整册同步检查」并确认全部通过。";
            return;
        }
        if (HasUnsaved) Save();
        var sources = _all.Select(r => r.Source).Distinct(StringComparer.Ordinal).ToList();
        foreach (var language in ManualLanguages.Targets)
            services.Translation.SetStatus(sources, language, TranslationStatus.Reviewed, services.Author);
        Reload();
        Status = $"整册确认完成：{sources.Count} 句 × {ManualLanguages.Targets.Count} 种语言全部标为已审核；"
                 + "正式发布的译文门禁已满足。";
    }

    /// <summary>Marks every visible translation in one language as reviewed (advanced per-sentence mode).</summary>
    [RelayCommand]
    private async Task MarkReviewed()
    {
        if (await services.Dialogs.AskAsync("标为已审核", null, "", $"把当前列表中的 {Rows.Count} 句的哪种语言标为已审核？", LanguageChoices(false)) is not { } answer)
            return;
        var language = (string)answer.Choice!;
        foreach (var cell in Rows.SelectMany(r => r.Cells).Where(c => c.Language == language && !c.IsMissing))
            cell.Reviewed = true;
        Save();
    }

    /// <summary>
    /// Translates whole .docx files and writes a translated copy next to them: style, tables, pictures and headers stay,
    /// only the text is replaced. Independent of the manual open in the workbench, so it also handles Word files that
    /// did not come from this program.
    /// </summary>
    [RelayCommand]
    private async Task TranslateDocument()
    {
        if (IsBusy)
            return;
        if (services.Translation.ProviderProblem() is { } problem)
        {
            var hint = ProxyHint;
            await services.Dialogs.ShowMessageAsync("翻译引擎尚未就绪", problem + hint);
            return;
        }

        var files = await services.Dialogs.PickFilesAsync("整份 Word 翻译（保留格式）", "Word 文件", ["*.docx"]);
        if (files.Count == 0)
            return;

        var prompt = $"把选中的 {files.Count} 份 Word 整份翻译成哪种语言？\n"
            + "按段落替换文字：样式、表格、图片、页眉页脚都保留。"
            + "\n注意：网页通道无法套用术语表；每批最多 100 句并行发送，几百句的手册一般一两分钟。";
        if (await services.Dialogs.AskAsync("整份 Word 翻译", null, "", prompt, LanguageChoices(false)) is not { } answer)
            return;
        var language = (string)answer.Choice!;

        var folder = await services.Dialogs.PickFolderAsync("翻译结果放在哪个文件夹？",
            Path.GetDirectoryName(files[0]));
        if (folder is null)
            return;

        IsBusy = true;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        CanCancel = true;
        var done = new List<string>();
        try
        {
            var provider = services.Translation.CreateProvider();
            try
            {
                var translator = new WordTranslator(provider, services.Terms.List());
                foreach (var file in files)
                {
                    var name = Path.GetFileName(file);
                    var output = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(file)}.{language}.docx");
                    var progress = new Progress<TranslationProgress>(p =>
                        Status = $"{name}：正在翻译 {p.Done}/{p.Total} 句…");
                    Status = $"{name}：读取中…";
                    var result = await translator.TranslateAsync(file, language, output, progress, cancel.Token);
                    done.Add(Path.GetFileName(result.OutputPath));
                    var termNote = result.TermMismatches > 0 ? $"，术语不一致 {result.TermMismatches} 句" : "";
                    Status = $"{name}：完成，替换 {result.Paragraphs} 段（{result.Sentences} 句，"
                        + $"跳过 {result.Skipped} 段{termNote}）→ {Path.GetFileName(result.OutputPath)}";
                }
            }
            finally
            {
                (provider as IDisposable)?.Dispose();
            }

            Status = $"整份翻译完成：{done.Count} 份（{string.Join("、", done)}），已放在 {folder}。";
            services.Dialogs.OpenWithShell(folder);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Status = "整份翻译已停止（目标文件未改动，已完成的文件保留）。";
        }
        catch (OperationCanceledException ex)
        {
            UiLog.Failure(ex);
            Status = "整份翻译请求超时（目标文件未改动）。请检查代理是否可用。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or HttpRequestException or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException)
        {
            UiLog.Failure(ex);
            Status = "整份翻译失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_cancel, cancel))
            {
                _cancel = null;
                CanCancel = false;
                IsBusy = false;
            }
        }
    }

    /// <summary>Stops the running machine translation or whole-document translation.</summary>
    [RelayCommand]
    private void Cancel() => _cancel?.Cancel();

    [RelayCommand]
    private async Task MachineTranslate()
    {
        if (IsBusy)
            return;
        if (SelectedManual is null || services.Manuals.Load(SelectedManual.Id) is not { } manual)
            return;
        if (services.Translation.ProviderProblem() is { } problem)
        {
            var hint = ProxyHint;
            await services.Dialogs.ShowMessageAsync("免费网页通道尚未就绪", problem + hint);
            return;
        }
        if (!await SaveFirstAsync())
            return;
        var route = services.Translation.Route();
        // Counted per distinct source text, matching the job's own accounting: one sentence may appear in several chapters.
        var missing = ManualLanguages.Targets.ToDictionary(l => l, l => _all
            .Where(r => r.Cells.First(c => c.Language == l).IsMissing)
            .Select(r => r.Source)
            .Distinct(StringComparer.Ordinal)
            .Count());
        var prompt = $"只翻译还没有译文的句子（已有的草稿和已审核译文不会被覆盖）。未翻译：{string.Join("，", missing.Select(m => $"{ManualLanguages.NameOf(m.Key)} {m.Value} 句"))}。"
            + (route == TranslationRoute.EnglishPivot ? "\n路线：先译英文，泰文、越南文由英文译出。" : "\n路线：中文直接翻译。")
            + "\n引擎：免费网页通道（不需要密钥；无法套用术语表，术语一致性靠翻译后的术语检查）";
        if (await services.Dialogs.AskAsync("机器翻译（Google）", null, "", prompt, LanguageChoices(true)) is not { } answer)
            return;

        IsBusy = true;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        CanCancel = true;
        try
        {
            var progress = new Progress<TranslationProgress>(p => Status = $"正在翻译 {ManualLanguages.NameOf(p.Language)}：{p.Done}/{p.Total}");
            // One submit = one job = one output: completeness, placeholders and the safety report are checked together, and
            // a blocked job stores no deliverable at all.
            var job = await services.TranslationJobs.RunAsync(manual.Id, Languages(answer.Choice), Human(), progress, cancel.Token);
            Reload();
            if (!job.IsSuccess)
            {
                Status = "整份翻译未完成：" + (job.Message ?? "翻译服务不可用");
                return;
            }
            var result = job.Value!;
            var notes = result.Notes.Count > 0 ? " " + string.Join("；", result.Notes) : "";
            Status = result.Status switch
            {
                TranslationJobStatus.Completed =>
                    $"整份翻译完成（作业 {result.JobId.ToString("N")[..8]}）：{result.SegmentCount} 句，译文与占位符校验通过。" + notes,
                TranslationJobStatus.NeedsConfirmation =>
                    $"翻译完成，需人工确认后才能交付：{string.Join("；", result.Reasons)}" + notes,
                _ => $"翻译未完成，未产生交付文件：{string.Join("；", result.Reasons.Take(3))}" + notes,
            };
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Status = "已停止机器翻译（已完成的句子已保存，未生成交付文件）。";
            SafeReload();
        }
        catch (OperationCanceledException ex)
        {
            UiLog.Failure(ex);
            Status = "翻译请求超时（未生成交付文件）。请检查代理是否可用。";
            SafeReload();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            UiLog.Failure(ex);
            Status = "翻译失败：" + ex.Message;
            SafeReload();
        }
        finally
        {
            if (ReferenceEquals(_cancel, cancel))
            {
                _cancel = null;
                CanCancel = false;
                IsBusy = false;
            }
        }
    }

    /// <summary>A reload after an error must not turn the original failure into an unhandled one.</summary>
    private void SafeReload()
    {
        try
        {
            Reload();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
        }
    }

    private static ActorContext Human() => new(ActorKind.Human, Environment.UserName, Environment.UserName);

    /// <summary>Recent jobs of the opened manual; a slower reply for a previous manual never overwrites the current list.</summary>
    private async Task LoadJobsAsync()
    {
        if (SelectedManual is not { } manual)
        {
            Jobs.Clear();
            return;
        }
        var manualId = manual.Id;
        try
        {
            var jobs = await services.TranslationJobs.ListAsync(manualId);
            if (_loadedManualId != manualId)
                return;
            Jobs.Clear();
            foreach (var job in jobs)
                Jobs.Add(job);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
        }
    }

    /// <summary>
    /// Has the model compare translations in the current list with their source: omissions, mistranslations, wrong numbers,
    /// changed placeholders, unused terms. Findings are shown on the cells; nothing is changed.
    /// </summary>
    [RelayCommand]
    private async Task CheckWithAi()
    {
        if (IsBusy)
            return;
        if (services.Ai.Problem is { } problem)
        {
            await services.Dialogs.ShowMessageAsync("尚未设置大模型", problem + "请在「设置」页填写大模型接口。");
            return;
        }
        if (await services.Dialogs.AskAsync("AI 检查译文", null, "",
                $"检查当前列表（{Rows.Count} 句）中哪种语言的译文？建议先用「显示：有未审核」筛选出草稿。", LanguageChoices(false)) is not { } answer)
            return;
        var language = (string)answer.Choice!;
        var cells = Rows.Select(r => (Row: r, Cell: r.Cells.First(c => c.Language == language))).Where(x => !x.Cell.IsMissing).ToList();
        if (cells.Count == 0)
        {
            Status = "当前列表中没有这种语言的译文。";
            return;
        }
        IsBusy = true;
        Status = $"AI 正在检查 {cells.Count} 句{ManualLanguages.NameOf(language)}译文…";
        try
        {
            var findings = await services.Ai.CheckTranslationsAsync(language, cells.Select(x => (x.Row.Source, x.Cell.Text.Trim())).ToList());
            foreach (var (_, cell) in cells)
                cell.AiNote = "";
            foreach (var group in findings.GroupBy(f => f.Index))
                cells[group.Key].Cell.AiNote = string.Join("\n", group.Select(f => "AI：" + f.Problem + (f.Suggestion.Length > 0 ? $"　建议：{f.Suggestion}" : "")));
            var flagged = findings.Select(f => f.Index).Distinct().Count();
            Status = flagged == 0 ? "AI 检查完成，没有发现问题。" : $"AI 检查完成：{flagged} 句有疑问。选择「显示：AI 质疑」查看，修改后保存。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            Status = "AI 检查失败：" + AiErrors.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Fills every untranslated cell that has a similar sentence with that sentence's translation (unsaved, unreviewed).</summary>
    [RelayCommand]
    private void UseAllSuggestions()
    {
        var cells = _all.SelectMany(r => r.Cells).Where(c => c.HasSuggestion).ToList();
        foreach (var cell in cells)
            cell.UseSuggestion();
        Status = cells.Count == 0 ? "没有可参考的相似句。"
            : $"已为 {cells.Count} 处填入相似句的译文（尚未保存，标为未审核）。请按原文的差别修改后保存。";
    }

    [RelayCommand]
    private async Task ExportReview()
    {
        if (SelectedManual is null || services.Manuals.Load(SelectedManual.Id) is not { } manual)
            return;
        if (!await SaveFirstAsync())
            return;
        if (await services.Dialogs.AskAsync("导出审核表", null, "", "导出哪种语言给母语人员审核？", LanguageChoices(false)) is not { } answer)
            return;
        var language = (string)answer.Choice!;
        var name = $"{manual.Title.Replace("{", "").Replace("}", "")} 翻譯審核（{ManualLanguages.NameOf(language)}）.xlsx";
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        if (await services.Dialogs.SaveFileAsync("导出审核表", name, "Excel 文件", "xlsx", services.Paths.ExportsDir) is not { } path)
            return;
        var count = services.Translation.ExportReview(manual, language, path);
        Status = $"已导出 {count} 句到 {path}。审核人员修改「譯文」并把「狀態」改为「已審核」后，用「导入审核表」导回。";
    }

    [RelayCommand]
    private async Task ImportReview()
    {
        if (await services.Dialogs.PickFileAsync("导入审核表", "Excel 文件", ["*.xlsx"]) is not { } path)
            return;
        if (!await SaveFirstAsync())
            return;
        try
        {
            var result = services.Translation.ImportReview(path, services.Author);
            Reload();
            Status = $"已导入 {ManualLanguages.NameOf(result.Language)} 审核表：修改 {result.Updated} 句，标为已审核 {result.Reviewed} 句"
                + (result.Skipped > 0 ? $"，{result.Skipped} 句因原文被改动或译文为空而跳过。" : "。");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法导入", ex.Message);
        }
    }

    [RelayCommand]
    private async Task Refresh()
    {
        if (IsBusy)
            return;
        if (!await SaveFirstAsync())
            return;
        Reload();
    }
}

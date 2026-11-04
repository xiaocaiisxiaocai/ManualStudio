using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Publication;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Model;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>One input page: create a task, add sources, run the fixed workflow, then open the single review.</summary>
public sealed partial class AutomationTaskViewModel(AppServices services, MainViewModel main) : ViewModelBase, IActivatable
{
    private OutputRoot? _outputRoot;
    private WorkPackageSummary? _current;

    public ObservableCollection<WorkPackageSummary> Tasks { get; } = [];
    public ObservableCollection<Machine> Machines { get; } = [];
    public ObservableCollection<ManualTemplate> Templates { get; } = [];
    public ObservableCollection<SourceRevisionSummary> Sources { get; } = [];
    public ObservableCollection<string> StepLines { get; } = [];
    public ObservableCollection<string> IssueLines { get; } = [];
    public ObservableCollection<string> CoverageLines { get; } = [];
    public IReadOnlyList<SourceRole> SourceRoles { get; } = Enum.GetValues<SourceRole>();
    public IReadOnlyList<RoleOption> VoltageRoles { get; } =
    [
        new("主电源", nameof(SemanticRole.MainsSupply)),
        new("控制电源", nameof(SemanticRole.ControlSupply)),
        new("显示值", nameof(SemanticRole.DisplayValue)),
        new("其他", nameof(SemanticRole.Other)),
    ];

    [ObservableProperty] public partial WorkPackageSummary? SelectedTask { get; set; }
    [ObservableProperty] public partial Machine? SelectedMachine { get; set; }
    [ObservableProperty] public partial ManualTemplate? SelectedTemplate { get; set; }
    [ObservableProperty] public partial SourceRevisionSummary? SelectedSource { get; set; }
    [ObservableProperty] public partial SourceRole SelectedSourceRole { get; set; } = SourceRole.Spec;
    [ObservableProperty] public partial string Name { get; set; } = "新制册任务";
    [ObservableProperty] public partial string ManualNo { get; set; } = "";
    [ObservableProperty] public partial string SourcePath { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }

    // Target languages of the delivered manual; the source language (zh-TW) is always included.
    [ObservableProperty] public partial bool EnglishSelected { get; set; }
    [ObservableProperty] public partial bool ThaiSelected { get; set; }
    [ObservableProperty] public partial bool VietnameseSelected { get; set; }

    private List<string> SelectedLanguages()
    {
        var languages = new List<string> { ManualLanguages.Source };
        if (EnglishSelected) languages.Add(ManualLanguages.English);
        if (ThaiSelected) languages.Add(ManualLanguages.Thai);
        if (VietnameseSelected) languages.Add(ManualLanguages.Vietnamese);
        return languages;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextStepHint))]
    public partial string WaitingMessage { get; set; } = "";

    /// <summary>Inline conflict resolution: the person answers here, the run resumes — no page hopping, no dead end.</summary>
    [ObservableProperty] public partial string ConflictVoltageA { get; set; } = "";
    [ObservableProperty] public partial string ConflictVoltageB { get; set; } = "";
    [ObservableProperty] public partial RoleOption SelectedRoleA { get; set; }
    [ObservableProperty] public partial RoleOption SelectedRoleB { get; set; }

    public bool HasWaitingInput => WaitingMessage.Length > 0 && _current?.Status == WorkPackageStatus.WaitingForInput;
    public bool CanResolveConflict => HasWaitingInput
        && !string.IsNullOrWhiteSpace(ConflictVoltageA) && !string.IsNullOrWhiteSpace(ConflictVoltageB)
        && SelectedRoleA is not null && SelectedRoleB is not null;

    /// <summary>One-line guidance: what the person should do next for the current task state.</summary>
    public string NextStepHint => _current?.Status switch
    {
        WorkPackageStatus.Created => "第 1 步：添加本任务资料（规格书、报警列表等），然后开始 AI 生成。",
        WorkPackageStatus.Running => "正在自动生成，请稍候。",
        WorkPackageStatus.WaitingForInput => "需要在下方补充核实事实，补充后自动继续运行。",
        WorkPackageStatus.AwaitingReview => "草稿已就绪：可在下方一键打开审核包，处理待办后质检并发布。",
        WorkPackageStatus.Failed => "运行失败：查看阶段与问题列表，修正后可重新开始。",
        WorkPackageStatus.Completed => "手册已正式发布。",
        _ => "",
    };

    public void Activate()
    {
        var machineId = SelectedMachine?.Id;
        var templateId = SelectedTemplate?.Id;
        Machines.Clear();
        foreach (var machine in services.Machines.List()) Machines.Add(machine);
        Templates.Clear();
        foreach (var template in services.Manuals.Templates()) Templates.Add(template);
        // First visit restores the last used configuration; an explicit selection on this page wins over it.
        if (machineId is null && int.TryParse(services.Settings.Get("task.lastMachineId"), out var savedMachine))
            machineId = savedMachine;
        if (templateId is null && int.TryParse(services.Settings.Get("task.lastTemplateId"), out var savedTemplate))
            templateId = savedTemplate;
        SelectedMachine = Machines.FirstOrDefault(m => m.Id == machineId) ?? Machines.FirstOrDefault();
        SelectedTemplate = Templates.FirstOrDefault(t => t.Id == templateId) ?? Templates.FirstOrDefault();
        if (!EnglishSelected && !ThaiSelected && !VietnameseSelected
            && services.Settings.Get("task.lastTargets") is { Length: > 0 } savedTargets)
        {
            try
            {
                var targets = JsonSerializer.Deserialize<List<string>>(savedTargets) ?? [];
                EnglishSelected = targets.Contains(ManualLanguages.English);
                ThaiSelected = targets.Contains(ManualLanguages.Thai);
                VietnameseSelected = targets.Contains(ManualLanguages.Vietnamese);
            }
            catch (JsonException)
            {
                // Old or malformed setting: fall back to source-language-only tasks.
            }
        }
        _ = RefreshTasksAsync();
    }

    [RelayCommand]
    private async Task CreateTaskAsync()
    {
        if (SelectedMachine is null)
        {
            Status = "请选择目标机型。";
            return;
        }
        if (string.IsNullOrWhiteSpace(ManualNo))
        {
            Status = "请填写手册编号；正式审核文件必须绑定编号。";
            return;
        }
        IsBusy = true;
        try
        {
            _outputRoot = await services.AutomationTasks.EnsureOutputRootAsync("制册输出", Path.Combine(services.Paths.ExportsDir, "automation"));
            var spec = JsonSerializer.Serialize(new { title = Name.Trim(), manualNo = ManualNo.Trim() });
            var created = await services.AutomationTasks.CreateTaskAsync(new CreateTaskCommand(Name.Trim(), SelectedMachine.Id,
                spec, SelectedLanguages(), SelectedTemplate?.Id, _outputRoot.Id, "{}"), Human());
            if (!created.IsSuccess)
            {
                Status = created.Message ?? "创建任务失败。";
                return;
            }
            // Remember the configuration, so the next task of the same series starts from it instead of from zero.
            services.Settings.Set("task.lastMachineId", SelectedMachine.Id.ToString());
            services.Settings.Set("task.lastTemplateId", SelectedTemplate?.Id.ToString() ?? "");
            services.Settings.Set("task.lastTargets", JsonSerializer.Serialize(
                SelectedLanguages().Where(l => l != ManualLanguages.Source)));
            _current = created.Value!;
            Status = "任务已创建。请添加资料，然后开始生成草稿（已配置模型时会自动起草空章节，否则只做组装与解析）。";
            await RefreshTasksAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddSourceAsync()
    {
        if (_current is null)
        {
            Status = "请先创建或选择一个任务。";
            return;
        }
        if (!File.Exists(SourcePath))
        {
            Status = "资料文件不存在：" + SourcePath;
            return;
        }
        IsBusy = true;
        try
        {
            await using var stream = File.OpenRead(SourcePath);
            var stored = await services.Sources.StoreAsync(_current.Id, Path.GetFileName(SourcePath), SelectedSourceRole,
                MediaType(SourcePath), stream,
                SelectedSourceRole == SourceRole.ExplanationSource ? SourcePrivacyClass.Restricted : SourcePrivacyClass.Normal,
                "{}", Human());
            Status = stored.IsSuccess
                ? $"已添加来源「{Path.GetFileName(SourcePath)}」（{(stored.Status == CommandStatus.AlreadyApplied ? "已存在" : "新修订")}）。"
                : stored.Message ?? "添加来源失败。";
            await LoadCurrentAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (_current is null)
        {
            Status = "请先创建或选择一个任务。";
            return;
        }
        IsBusy = true;
        try
        {
            var status = await services.AutomationTasks.StatusAsync(_current.Id);
            if (!status.IsSuccess) { Status = status.Message ?? "读取任务失败。"; return; }
            _current = status.Value!.Summary;
            // Coverage precheck: collect every gap once instead of failing halfway through the run.
            var coverage = await services.AutomationTasks.CheckSourceCoverageAsync(_current.Id);
            CoverageLines.Clear();
            if (coverage.IsSuccess)
                foreach (var gap in coverage.Value!)
                    CoverageLines.Add(gap);
            var started = await services.AutomationTasks.StartFirstRunAsync(_current.Id, _current.RowVersion, Human());
            if (!started.IsSuccess) { Status = started.Message ?? "启动失败。"; return; }
            Status = "制册运行中：资料解析、组装、HMI、起草、翻译和自检会自动执行；未配置模型的能力会在步骤输出中标记为不可用。";
            await LoadCurrentAsync();
            var result = await services.Automation.RunAsync(_current.Id, Environment.UserName);
            Status = result.IsSuccess
                ? "整本草稿已准备完成，正在打开审核包。"
                : result.Message ?? "运行失败。";
            await LoadCurrentAsync();
            if (result.IsSuccess) await OpenReviewInternalAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Inline resolution of a WaitingForInput conflict: record the verified facts, then resume the run.</summary>
    [RelayCommand]
    private async Task ResolveConflictAsync()
    {
        if (_current is null || !CanResolveConflict) return;
        IsBusy = true;
        try
        {
            var facts = new List<VerifiedFactInput>
            {
                new("voltage", ConflictVoltageA.Trim(), null, SelectedRoleA!.Value),
                new("voltage", ConflictVoltageB.Trim(), null, SelectedRoleB!.Value),
            };
            var recorded = await services.AutomationTasks.AddVerifiedFactsAsync(_current.Id, facts, Human());
            if (!recorded.IsSuccess) { Status = recorded.Message ?? "记录核实事实失败。"; return; }
            Status = "核实事实已记录（含依据），正在继续运行。";
            await ResumeRunInternalAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Resume a paused/waiting task from the next generation without a rewrite request.</summary>
    [RelayCommand]
    private async Task ResumeRunAsync()
    {
        if (_current is null) { Status = "请先选择一个任务。"; return; }
        IsBusy = true;
        try
        {
            await ResumeRunInternalAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ResumeRunInternalAsync()
    {
        var resumed = await services.AutomationTasks.StartNextRunAsync(_current!.Id, "", Human());
        if (!resumed.IsSuccess) { Status = resumed.Message ?? "继续运行失败。"; return; }
        Status = "正在继续运行……";
        await LoadCurrentAsync();
        var result = await services.Automation.RunAsync(_current.Id, Environment.UserName);
        Status = result.IsSuccess
            ? "任务已继续并完成，正在打开审核包。"
            : result.Message ?? "继续运行失败。";
        await LoadCurrentAsync();
        if (result.IsSuccess) await OpenReviewInternalAsync();
    }

    [RelayCommand]
    private async Task PrepareReviewAsync()
    {
        if (_current is null)
        {
            Status = "请先选择一个任务。";
            return;
        }
        IsBusy = true;
        try
        {
            await OpenReviewInternalAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Prepares (or finds) the review package of the current draft head and switches to the review page.</summary>
    private async Task OpenReviewInternalAsync()
    {
        var latest = await services.DraftBuilds.LoadLatestAsync(_current!.Id);
        if (!latest.IsSuccess)
        {
            Status = latest.Message ?? "还没有草稿，请先运行生成。";
            return;
        }
        var draft = latest.Value!;
        var existing = await services.Review.FindForDraftAsync(draft.Id);
        if (existing.IsSuccess)
        {
            main.OpenReview(existing.Value!.Id);
            return;
        }
        _outputRoot ??= await services.AutomationTasks.EnsureOutputRootAsync("制册输出", Path.Combine(services.Paths.ExportsDir, "automation"));
        var prepared = await services.Review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(draft.Document.Languages, _outputRoot.Id, draft.Document.Version, OverwritePolicy.VersionedName));
        if (!prepared.IsSuccess)
        {
            Status = prepared.Message ?? "准备审核文件失败。";
            return;
        }
        Status = "审核文件已准备。";
        main.OpenReview(prepared.Value!.Id);
    }

    [RelayCommand]
    private async Task OpenTaskAsync(WorkPackageSummary? task)
    {
        _current = task ?? SelectedTask;
        if (_current is null) return;
        ManualNo = "";
        await LoadCurrentAsync();
    }

    private async Task LoadCurrentAsync()
    {
        if (_current is null) return;
        var status = await services.AutomationTasks.StatusAsync(_current.Id);
        if (!status.IsSuccess) { Status = status.Message ?? "读取任务失败。"; return; }
        _current = status.Value!.Summary;
        StepLines.Clear();
        foreach (var step in status.Value.Steps)
            StepLines.Add($"{step.StepKey} · {step.Status} · 第 {step.AttemptNo} 次 · {step.StartedAtUtc.ToLocalTime():HH:mm:ss}");
        IssueLines.Clear();
        foreach (var issue in status.Value.Issues.Take(50))
            IssueLines.Add($"[{issue.Severity}] {issue.Message}");
        Sources.Clear();
        foreach (var source in await services.AutomationTasks.ListSourcesAsync(_current.Id))
            Sources.Add(source);
        SelectedSource = Sources.FirstOrDefault(s => s.Role == SourceRole.ExplanationSource) ?? Sources.FirstOrDefault();

        // WaitingForInput gets an inline resolution form instead of a parked dead end.
        WaitingMessage = "";
        if (_current.Status == WorkPackageStatus.WaitingForInput)
        {
            var waiting = await services.AutomationTasks.GetWaitingInputAsync(_current.Id);
            WaitingMessage = waiting.IsSuccess ? waiting.Value! : waiting.Message ?? "任务在等待人工输入。";
            var match = Regex.Match(WaitingMessage, @"发现多个电压值（(.+?)）");
            if (match.Success)
            {
                var values = match.Groups[1].Value.Split('、',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                ConflictVoltageA = values.ElementAtOrDefault(0) ?? "";
                ConflictVoltageB = values.ElementAtOrDefault(1) ?? "";
            }
            SelectedRoleA ??= VoltageRoles[0];
            SelectedRoleB ??= VoltageRoles[1];
        }
        OnPropertyChanged(nameof(HasWaitingInput));
        OnPropertyChanged(nameof(NextStepHint));

        // Coverage precheck refreshes with the sources, so the gap list is always current.
        var coverage = await services.AutomationTasks.CheckSourceCoverageAsync(_current.Id);
        CoverageLines.Clear();
        if (coverage.IsSuccess)
            foreach (var gap in coverage.Value!)
                CoverageLines.Add(gap);
        await RefreshTasksAsync();
    }

    private async Task RefreshTasksAsync()
    {
        var selected = _current?.Id ?? SelectedTask?.Id;
        Tasks.Clear();
        foreach (var task in await services.AutomationTasks.ListAsync()) Tasks.Add(task);
        SelectedTask = Tasks.FirstOrDefault(t => t.Id == selected) ?? Tasks.FirstOrDefault();
        if (_current is not null && SelectedTask is { } updated && updated.Id == _current.Id) _current = updated;
    }

    private static ActorContext Human() => new(ActorKind.Human, Environment.UserName, Environment.UserName);

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".doc" => "application/msword",
        ".docx" or ".docm" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" or ".xlsm" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".csv" => "text/csv",
        _ => "text/plain",
    };
}

/// <summary>A human-readable label for one SemanticRole value in the conflict resolution form.</summary>
public sealed record RoleOption(string Label, string Value);

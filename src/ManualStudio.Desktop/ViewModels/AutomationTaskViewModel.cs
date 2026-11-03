using System.Collections.ObjectModel;
using System.Text.Json;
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
    public IReadOnlyList<SourceRole> SourceRoles { get; } = Enum.GetValues<SourceRole>();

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

    public void Activate()
    {
        var machineId = SelectedMachine?.Id;
        var templateId = SelectedTemplate?.Id;
        Machines.Clear();
        foreach (var machine in services.Machines.List()) Machines.Add(machine);
        SelectedMachine = Machines.FirstOrDefault(m => m.Id == machineId) ?? Machines.FirstOrDefault();
        Templates.Clear();
        foreach (var template in services.Manuals.Templates()) Templates.Add(template);
        SelectedTemplate = Templates.FirstOrDefault(t => t.Id == templateId) ?? Templates.FirstOrDefault();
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
                spec, ["zh-TW"], SelectedTemplate?.Id, _outputRoot.Id, "{}"), Human());
            if (!created.IsSuccess)
            {
                Status = created.Message ?? "创建任务失败。";
                return;
            }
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
            var started = await services.AutomationTasks.StartFirstRunAsync(_current.Id, _current.RowVersion, Human());
            if (!started.IsSuccess) { Status = started.Message ?? "启动失败。"; return; }
            Status = "制册运行中：资料解析、组装、HMI、起草、翻译和自检会自动执行；未配置模型的能力会在步骤输出中标记为不可用。";
            await LoadCurrentAsync();
            var result = await services.Automation.RunAsync(_current.Id, Environment.UserName);
            Status = result.IsSuccess
                ? "整本草稿已准备完成。请打开统一 Review。"
                : result.Message ?? "运行失败。";
            await LoadCurrentAsync();
        }
        finally
        {
            IsBusy = false;
        }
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
            var latest = await services.DraftBuilds.LoadLatestAsync(_current.Id);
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
        finally
        {
            IsBusy = false;
        }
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

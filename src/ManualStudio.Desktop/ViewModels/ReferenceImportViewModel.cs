using System.Collections.ObjectModel;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Import;

namespace ManualStudio.Desktop.ViewModels;

public sealed record ImportChoice(ImportAction Action, int? ModuleId);

public sealed partial class ModelMappingRowViewModel : ViewModelBase
{
    private readonly Action _changed;

    public ModelMappingRowViewModel(ImportedModelReference model, string replacement, string targetCode, Action changed)
    {
        _changed = changed;
        Original = model.Original;
        Variable = model.Variable;
        Replacement = replacement;
        Hint = $"例如 {targetCode}";
    }

    public string Original { get; }
    public string Variable { get; }
    public string VariableLabel => "{" + Variable + "}";
    public string Hint { get; }

    public string Validation
    {
        get
        {
            var replacement = Replacement.Trim();
            if (replacement.Length == 0)
                return "尚未填写；只有未导入或改用模块库的内容可以留空。";
            return IsValidTarget(replacement) ? "" : "请填写完整设备型号，不要换行。";
        }
    }

    public bool HasValidation => Validation.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Validation))]
    [NotifyPropertyChangedFor(nameof(HasValidation))]
    public partial string Replacement { get; set; }

    partial void OnReplacementChanged(string value) => _changed();

    public static bool IsValidTarget(string replacement) => replacement == "{型號}"
        || replacement.Length > 0 && !replacement.Any(char.IsControl) && !replacement.Contains('{') && !replacement.Contains('}');
}

/// <summary>One section of the old manual with the action chosen for it.</summary>
public sealed partial class ImportRowViewModel : ViewModelBase
{
    public ImportRowViewModel(ImportedSection section, int depth, IReadOnlyList<SectionMatch> candidates)
    {
        Section = section;
        Depth = depth;
        Title = $"{section.OriginalNumber} {section.Title}".Trim();
        var actions = candidates
            .Select(c => new Choice($"改用模块库「{c.Module.Title}」（相似 {c.Score:P0}）", new ImportChoice(ImportAction.UseLibrary, c.Module.Id)))
            .ToList();
        if (section.HasContent)
        {
            actions.Add(new Choice("导入为本机型模块", new ImportChoice(ImportAction.ImportAsMachine, null)));
            actions.Add(new Choice("收录为内建模块（全公司通用）", new ImportChoice(ImportAction.ImportAsBuiltin, null)));
        }
        actions.Add(new Choice(section.Children.Count > 0 && !section.HasContent ? "（章节，无自身内容）" : "忽略", new ImportChoice(ImportAction.Skip, null)));
        Actions = actions;

        var defaultAction = ReferenceMatcher.DefaultAction(section, candidates.FirstOrDefault());
        SelectedAction = actions.First(a => ((ImportChoice)a.Value).Action == defaultAction);
    }

    public ImportedSection Section { get; }
    public int Depth { get; }
    public IReadOnlyList<Choice> Actions { get; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    public double Indent => Depth * 16;
    public string TypeLabel => Section.Children.Count > 0 && !Section.HasContent ? "章节" : Labels.Of(Section.Type);

    public string Summary => Section.Blocks.Count == 0 ? "" : string.Join("、", Section.Blocks
        .GroupBy(b => b switch
        {
            ScreenBlock => "画面",
            TableBlock => "表格",
            ImageBlock => "图片",
            ListBlock => "列表",
            NoticeBlock => "提示框",
            _ => "段落",
        })
        .Select(g => $"{g.Key}×{g.Count()}"));

    [ObservableProperty]
    public partial Choice SelectedAction { get; set; }

    public ImportDecision ToDecision()
    {
        var choice = (ImportChoice)SelectedAction.Value;
        return new ImportDecision(Section, choice.Action, choice.ModuleId);
    }

    public void UpdateTitle(Func<string, string> map) => Title = $"{Section.OriginalNumber} {map(Section.Title)}".Trim();
}

/// <summary>
/// Reference import: read one old manual, decide per section whether to reuse a library module or import the old text,
/// then create a new manual for the target machine. Pictures are kept, Simplified text is converted, and hard-coded
/// model/voltage/pressure values become variables.
/// </summary>
public sealed partial class ReferenceImportViewModel(AppServices services, MainViewModel main) : ViewModelBase, IActivatable, IUnsavedWork
{
    /// <summary>
    /// The read preview and the per-section decisions live only on this page; generating the manual clears them. Leaving
    /// before that discards a long reading session, so the shell asks first.
    /// </summary>
    public bool HasUnsavedChanges => HasDocument;

    public bool CanSave => false;

    public Task<bool> TrySavePendingAsync() => Task.FromResult(false);

    /// <summary>The preview is dropped for real when the user leaves; nothing is written to the database before 生成手册.</summary>
    public void DiscardPending() => ResetReadResult();

    private sealed record ReadInputs(string FilePath, int MachineId, bool ConvertToTaiwan, bool DetectVariables);
    private sealed record ReadConfiguration(ReadInputs Inputs, string SourceHash);

    private ImportedDocument? _document;
    private ReadConfiguration? _readConfiguration;
    private bool _configurationStale;
    private PreviewImageScope? _previewImages;
    private Dictionary<string, string> _previewAssets = [];
    private CancellationTokenSource? _readCts;

    public ObservableCollection<Machine> Machines { get; } = [];
    public ObservableCollection<ImportRowViewModel> Rows { get; } = [];
    public ObservableCollection<string> Findings { get; } = [];
    public ObservableCollection<ModelMappingRowViewModel> ModelMappings { get; } = [];

    [ObservableProperty] public partial string FilePath { get; set; } = "";
    [ObservableProperty] public partial Machine? TargetMachine { get; set; }
    [ObservableProperty] public partial string ManualTitle { get; set; } = "";
    [ObservableProperty] public partial string ManualNo { get; set; } = "";
    [ObservableProperty] public partial bool ConvertToTaiwan { get; set; } = true;
    [ObservableProperty] public partial bool DetectVariables { get; set; } = true;
    [ObservableProperty] public partial bool FillVariables { get; set; } = true;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool HasDocument { get; set; }
    [ObservableProperty] public partial bool HasModelMappings { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "选择要参照的旧手册（.doc 或 .docx）和目标机型，然后点「读取」。";
    [ObservableProperty] public partial ImportRowViewModel? SelectedRow { get; set; }
    [ObservableProperty] public partial IReadOnlyList<Block>? PreviewBlocks { get; set; }

    public void Activate()
    {
        var selected = TargetMachine?.Id;
        Machines.Clear();
        foreach (var machine in services.Machines.List())
            Machines.Add(machine);
        TargetMachine = Machines.FirstOrDefault(m => m.Id == selected) ?? Machines.FirstOrDefault();
    }

    public bool CanCreate => HasDocument && !IsBusy && !_configurationStale && _readConfiguration?.Inputs == CurrentInputs();

    partial void OnFilePathChanged(string value) => ConfigurationChanged();
    partial void OnTargetMachineChanged(Machine? oldValue, Machine? newValue)
    {
        if (newValue is not null && (string.IsNullOrWhiteSpace(ManualTitle)
            || oldValue is not null && ManualTitle == ManualTitles.Default(oldValue)))
            ManualTitle = ManualTitles.Default(newValue);
        ConfigurationChanged();
    }
    partial void OnConvertToTaiwanChanged(bool value) => ConfigurationChanged();
    partial void OnDetectVariablesChanged(bool value) => ConfigurationChanged();
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanCreate));
    partial void OnHasDocumentChanged(bool value) => OnPropertyChanged(nameof(CanCreate));

    private ReadInputs? CurrentInputs() => TargetMachine is null
        ? null
        : new ReadInputs(FilePath, TargetMachine.Id, ConvertToTaiwan, DetectVariables);

    private void ConfigurationChanged()
    {
        if (HasDocument && _readConfiguration?.Inputs != CurrentInputs())
        {
            _configurationStale = true;
            Status = "文件、目标机型或读取选项已经改变，请重新读取后再生成手册。";
        }
        OnPropertyChanged(nameof(CanCreate));
    }

    partial void OnSelectedRowChanged(ImportRowViewModel? value) => RefreshPreview();

    private void RefreshMappedContent()
    {
        foreach (var row in Rows)
            row.UpdateTitle(MapForDisplay);
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        if (SelectedRow is not { } row)
        {
            PreviewBlocks = null;
            return;
        }
        EnsurePreviewImages();
        var blocks = row.Section.Blocks.Select(b => b.Clone()).ToList();
        foreach (var block in blocks)
        {
            if (row.Section.Type != ModuleType.Bom)
                block.MapTexts(MapForDisplay);
            ApplyPreviewAsset(block);
        }
        PreviewBlocks = blocks;
    }

    private void EnsurePreviewImages()
    {
        if (_previewImages is not null || _document is null)
            return;
        _previewImages = new PreviewImageScope();
        _previewAssets = _document.Images.ToDictionary(image => image.Key,
            image => _previewImages.Register(image.Value.Data), StringComparer.Ordinal);
    }

    private void ApplyPreviewAsset(Block block)
    {
        switch (block)
        {
            case ImageBlock image when _previewAssets.TryGetValue(image.Asset, out var preview):
                image.Asset = preview;
                break;
            case ScreenBlock screen when screen.Asset is not null && _previewAssets.TryGetValue(screen.Asset, out var preview):
                screen.Asset = preview;
                break;
        }
    }

    public void ReleasePreviewImages()
    {
        PreviewBlocks = null;
        _previewImages?.Dispose();
        _previewImages = null;
        _previewAssets = [];
    }

    public void RestorePreviewImages() => RefreshMappedContent();

    private string MapForDisplay(string text)
    {
        foreach (var mapping in ModelMappings)
        {
            var replacement = mapping.Replacement.Trim();
            var display = replacement.Length == 0
                ? $"【待映射原型号：{mapping.Original}】"
                : !ModelMappingRowViewModel.IsValidTarget(replacement) ? $"【无效型号映射：{mapping.Original}】"
                : replacement == "{型號}" ? TargetMachine?.Code ?? replacement : replacement;
            text = text.Replace(mapping.VariableLabel, display, StringComparison.Ordinal);
        }
        return text;
    }

    private void ResetReadResult()
    {
        ReleasePreviewImages();
        _document = null;
        _readConfiguration = null;
        _configurationStale = false;
        Rows.Clear();
        Findings.Clear();
        ModelMappings.Clear();
        HasDocument = false;
        HasModelMappings = false;
        SelectedRow = null;
        PreviewBlocks = null;
        OnPropertyChanged(nameof(CanCreate));
    }

    private static async Task<string> SourceHash(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    [RelayCommand]
    private async Task Browse()
    {
        if (await services.Dialogs.PickFileAsync("选择旧手册", "Word 文件", ["*.doc", "*.docx"]) is { } path)
            FilePath = path;
    }

    [RelayCommand]
    private void CancelRead() => _readCts?.Cancel();

    [RelayCommand]
    private async Task Read()
    {
        if (IsBusy)
            return;
        ResetReadResult();
        if (!File.Exists(FilePath) || TargetMachine is null)
        {
            Status = "请选择文件和目标机型。";
            return;
        }
        using var cts = new CancellationTokenSource();
        _readCts = cts;
        IsBusy = true;
        Status = "读取中…";
        try
        {
            var token = cts.Token;
            var inputs = CurrentInputs()!;
            var targetCode = TargetMachine.Code;
            var hashBefore = await SourceHash(inputs.FilePath);
            token.ThrowIfCancellationRequested();
            var options = new ImportOptions { ConvertToTaiwan = inputs.ConvertToTaiwan, DetectVariables = inputs.DetectVariables };
            var path = inputs.FilePath;
            var lineage = services.Machines.Lineage(inputs.MachineId);
            var (document, rows) = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var doc = services.Import.ReadDocument(path, options);
                token.ThrowIfCancellationRequested();
                try
                {
                    // 螢幕的切換: drop the navigation bar and per-button pictures, list 「按鈕：釋義」 from the label library instead.
                    NavigationStripConverter.ConvertAsync(doc, services.Ocr, services.Labels.Matcher(), services.Settings.OcrIgnore(), token)
                        .GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    UiLog.Failure(ex);
                }
                token.ThrowIfCancellationRequested();
                var matches = services.Import.MatchAll(doc, lineage);
                var list = new List<ImportRowViewModel>();
                void Walk(ImportedSection section, int depth)
                {
                    list.Add(new ImportRowViewModel(section, depth, matches.GetValueOrDefault(section, [])));
                    foreach (var child in section.Children)
                        Walk(child, depth + 1);
                }
                foreach (var section in doc.Sections)
                    Walk(section, 0);
                return (doc, list);
            }, token);

            token.ThrowIfCancellationRequested();
            var hashAfter = await SourceHash(path);
            if (inputs != CurrentInputs() || hashBefore != hashAfter)
            {
                Status = "读取期间源文件、目标机型或读取选项发生了变化，本次结果已丢弃；请重新读取。";
                return;
            }

            _document = document;
            _readConfiguration = new ReadConfiguration(inputs, hashAfter);
            _configurationStale = false;
            Rows.Clear();
            foreach (var row in rows)
                Rows.Add(row);
            Findings.Clear();
            foreach (var finding in document.Findings)
            {
                var section = finding.Section.Length > 0 ? finding.Section + "：" : "";
                var review = finding.Code.EndsWith(".multiple", StringComparison.Ordinal)
                    ? "检测到不同值，保留原文待核对。" : "";
                Findings.Add($"⚠ {section}{review}{finding.Message}");
            }
            ModelMappings.Clear();
            var singleModel = document.Models.Count == 1;
            foreach (var model in document.Models)
                ModelMappings.Add(new ModelMappingRowViewModel(model, singleModel ? targetCode : "", targetCode, RefreshMappedContent));
            HasModelMappings = ModelMappings.Count > 0;
            HasDocument = true;
            SelectedRow = Rows.FirstOrDefault(r => r.Section.HasContent);
            RefreshMappedContent();
            var reuse = rows.Count(r => r.ToDecision().Action == ImportAction.UseLibrary);
            var mapping = document.Models.Count switch
            {
                0 => "",
                1 => "已把唯一旧型号默认映射为目标机型变量，请核对。",
                _ => $"检测到 {document.Models.Count} 个旧型号，请逐项填写映射；不会自动合并。",
            };
            Status = $"读取到 {rows.Count} 个章节、{document.Images.Count} 张图片；{reuse} 节建议改用模块库中已有的内容。{mapping}逐行确认后点「生成手册」。";
            OnPropertyChanged(nameof(CanCreate));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ResetReadResult();
            Status = "已取消读取。";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            ResetReadResult();
            Status = "无法读取：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_readCts, cts)) _readCts = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task Create()
    {
        if (IsBusy)
            return;
        var document = _document;
        var targetMachine = TargetMachine;
        var readConfiguration = _readConfiguration;
        if (document is null || targetMachine is null || _configurationStale
            || readConfiguration is null || readConfiguration.Inputs != CurrentInputs())
        {
            Status = "文件、目标机型或读取选项已经改变，请重新读取后再生成手册。";
            return;
        }
        var decisions = Rows.Select(r => r.ToDecision()).ToList();
        var modelMappings = ModelMappings.ToDictionary(m => m.Original, m => m.Replacement.Trim(), StringComparer.OrdinalIgnoreCase);
        var manualTitle = ManualTitle.Trim();
        var manualNo = ManualNo.Trim();
        var fillVariables = FillVariables;
        var author = services.Author;
        using var cts = new CancellationTokenSource();
        _readCts = cts;
        IsBusy = true;
        try
        {
            var token = cts.Token;
            var currentHash = await SourceHash(readConfiguration.Inputs.FilePath, token);
            token.ThrowIfCancellationRequested();
            if (currentHash != readConfiguration.SourceHash || readConfiguration.Inputs != CurrentInputs())
            {
                _configurationStale = true;
                OnPropertyChanged(nameof(CanCreate));
                Status = "源文件内容已改变，请重新读取后再生成手册。";
                return;
            }
            var result = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return services.Import.CreateManual(document, targetMachine.Id, manualTitle, manualNo,
                    decisions, fillVariables, author, modelMappings);
            }, token);
            await services.Dialogs.ShowMessageAsync("参照导入完成", string.Join(Environment.NewLine, result.Notes)
                + Environment.NewLine + Environment.NewLine + "接下来在工作台中检查导入的内容与完整性检查结果。");
            ResetReadResult();
            main.OpenWorkbench(result.Manual.Id);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "已取消生成手册。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException or AggregateException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            UiLog.Failure(ex);
            var message = ex is AggregateException aggregate
                ? string.Join(Environment.NewLine, aggregate.Flatten().InnerExceptions.Select(e => e.Message).Distinct())
                : ex.Message;
            await services.Dialogs.ShowMessageAsync("无法生成手册", message);
        }
        finally
        {
            if (ReferenceEquals(_readCts, cts)) _readCts = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task Back()
    {
        if (IsBusy)
        {
            await services.Dialogs.ShowMessageAsync("操作尚未完成", "正在读取或生成手册，请等待完成或先取消后再返回。");
            return;
        }
        if (HasUnsavedChanges && !await PendingEdits.ResolveAsync(services.Dialogs, this, "离开参照导入前，要放弃当前读取结果吗？"))
            return;
        ResetReadResult();
        main.ShowManuals();
    }

    /// <summary>Applies one action to every row that offers it (e.g. import everything as machine modules).</summary>
    [RelayCommand]
    private void UseLibraryEverywhere()
    {
        foreach (var row in Rows)
            if (row.Actions.FirstOrDefault(a => ((ImportChoice)a.Value).Action == ImportAction.UseLibrary) is { } library)
                row.SelectedAction = library;
    }
}

using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Capture;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Import;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>One captured screen, the manual screen it is paired with and what differs.</summary>
public sealed partial class CaptureRowViewModel : ViewModelBase, IDisposable
{
    private readonly Func<CaptureRowViewModel, ExistingScreen?, ScreenComparison> _compare;
    private bool _loading = true;

    public CaptureRowViewModel(ScreenComparison comparison, IReadOnlyList<Choice> matches, Func<CaptureRowViewModel, ExistingScreen?, ScreenComparison> compare)
    {
        _compare = compare;
        Capture = comparison.Capture;
        Comparison = comparison;
        Title = Capture.Title;
        Matches = matches;
        Match = matches.FirstOrDefault(m => ReferenceEquals(m.Value, comparison.Existing)) ?? matches[0];
        using (var stream = new MemoryStream(Capture.Image))
            Thumbnail = Bitmap.DecodeToWidth(stream, 200);
        _loading = false;
    }

    public CapturedScreen Capture { get; }
    public Bitmap Thumbnail { get; }
    public Bitmap Image => _image ??= new Bitmap(new MemoryStream(Capture.Image));
    private Bitmap? _image;

    /// <summary>Thumbnails and full images hold unmanaged pixel buffers; a cleared or removed row must release them.</summary>
    public void Dispose()
    {
        Thumbnail.Dispose();
        _image?.Dispose();
        _image = null;
    }

    /// <summary>"（新画面）" followed by every screen of the manual.</summary>
    public IReadOnlyList<Choice> Matches { get; private set; }

    /// <summary>The module created for this capture, so applying again updates it instead of adding another.</summary>
    public ManualNode? CreatedNode { get; set; }

    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial Choice? Match { get; set; }
    [ObservableProperty] public partial bool Applied { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusColor), nameof(AddedText), nameof(MissingText), nameof(Size))]
    public partial ScreenComparison Comparison { get; set; }

    public ExistingScreen? Existing => Match?.Value as ExistingScreen;
    public string Size => $"{Capture.Width}×{Capture.Height}" + (Capture.Origin is { } origin ? $" · 来自「{origin}」" : "");

    /// <summary>
    /// OCR-quality hint before anything is written: low-score texts become 待确认 elements on apply, fair ones are only
    /// flagged in the editor. Shown on the capture row so the operator sees the cost before pressing 应用.
    /// </summary>
    public string ReviewBadge
    {
        get
        {
            var low = Capture.Texts.Count(text => text.Score < ElementArt.LowConfidence);
            var warn = Capture.Texts.Count(text => text.Score >= ElementArt.LowConfidence && text.Score < ElementArt.WarnConfidence);
            if (low == 0 && warn == 0) return "";
            var badge = low > 0 ? $"待确认 {low}" : "";
            if (warn > 0) badge += (badge.Length > 0 ? " · " : "") + $"低置信 {warn}";
            return badge;
        }
    }
    public string AddedText => Comparison.AddedTexts.Count == 0 ? "（无）" : string.Join("、", Comparison.AddedTexts);
    public string MissingText => Comparison.MissingLabels.Count == 0 ? "（无）" : string.Join("、", Comparison.MissingLabels);

    public string StatusText => Applied ? "已应用" : Comparison.Status switch
    {
        ScreenStatus.New => "新画面",
        ScreenStatus.Changed => $"有变化 +{Comparison.AddedTexts.Count} −{Comparison.MissingLabels.Count}",
        _ => "无变化",
    };

    public string StatusColor => Applied ? "#6B7280" : Comparison.Status switch
    {
        ScreenStatus.New => "#7C3AED",
        ScreenStatus.Changed => "#B45309",
        _ => "#15803D",
    };

    partial void OnTitleChanged(string value) => Capture.Title = value.Trim();
    partial void OnAppliedChanged(bool value) => OnPropertyChanged(nameof(StatusText));

    partial void OnMatchChanged(Choice? value)
    {
        if (!_loading)
            Comparison = _compare(this, value?.Value as ExistingScreen);
    }

    /// <summary>After the manual changed: new choice list, keeping the paired screen.</summary>
    public void Rebind(IReadOnlyList<Choice> matches, ExistingScreen? existing)
    {
        _loading = true;
        Matches = matches;
        OnPropertyChanged(nameof(Matches));
        Match = matches.FirstOrDefault(m => ReferenceEquals(m.Value, existing)) ?? matches[0];
        _loading = false;
        Comparison = _compare(this, existing);
    }
}

/// <summary>
/// HMI screens (M5): capture the GP-Pro EX simulator window by hand or by exploring its screen-change buttons, or import
/// the HMI's own screenshots; compare with the screens of a manual and update or add them; import multilingual text tables.
/// </summary>
public sealed partial class HmiCaptureViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    private Manual? _manual;
    private IReadOnlyList<ExistingScreen> _existing = [];
    private HmiCrawler? _crawler;
    private (nint Handle, string Area, ClickMode Mode)? _crawlerSource;
    private CancellationTokenSource? _cancel;
    private readonly string _work = Path.Combine(Path.GetTempPath(), "ManualStudio-capture");
    private string _settingsSnapshot = "";

    public ObservableCollection<ManualSummary> Manuals { get; } = [];
    public ObservableCollection<WindowInfo> Windows { get; } = [];
    public ObservableCollection<CaptureRowViewModel> Rows { get; } = [];
    public IReadOnlyList<Choice> ClickModes { get; } =
    [
        new("模拟鼠标点击（会移动鼠标）", ClickMode.Mouse),
        new("发送窗口消息（不动鼠标）", ClickMode.Message),
    ];

    [ObservableProperty] public partial ManualSummary? SelectedManual { get; set; }
    [ObservableProperty] public partial WindowInfo? SelectedWindow { get; set; }
    [ObservableProperty] public partial CaptureRowViewModel? SelectedRow { get; set; }
    [ObservableProperty] public partial string AreaText { get; set; } = "";
    [ObservableProperty] public partial Choice? SelectedClickMode { get; set; }
    [ObservableProperty] public partial string KeywordsText { get; set; } = "";
    [ObservableProperty] public partial string BlockedText { get; set; } = "";
    [ObservableProperty] public partial string DelayText { get; set; } = "";
    [ObservableProperty] public partial string MaxScreensText { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string NotCapturedText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool HasRows { get; set; }
    [ObservableProperty] public partial string TextTablePreview { get; set; } = "";
    [ObservableProperty] public partial bool HasTextTablePreview { get; set; }
    /// <summary>Optional AI pass while writing screens: fills empty explanations, never overwrites a person's text.</summary>
    [ObservableProperty] public partial bool ClassifyWithAi { get; set; }

    public void Activate()
    {
        var selected = SelectedManual?.Id;
        Manuals.Clear();
        foreach (var manual in services.Manuals.List())
            Manuals.Add(manual);
        SelectedManual = Manuals.FirstOrDefault(m => m.Id == selected) ?? Manuals.FirstOrDefault();

        var settings = services.Hmi.Settings();
        AreaText = settings.Area is { } area ? PixelBoxText.Format(area) : "";
        SelectedClickMode = ClickModes.First(c => (ClickMode)c.Value == settings.ClickMode);
        KeywordsText = string.Join("、", settings.Keywords);
        BlockedText = string.Join("、", settings.Blocked);
        DelayText = settings.DelayMilliseconds.ToString();
        MaxScreensText = settings.MaxScreens.ToString();
        _settingsSnapshot = SettingsSnapshot();
        if (OperatingSystem.IsWindows() && Windows.Count == 0)
            RefreshWindows();
    }

    private string SettingsSnapshot() => string.Join('\u0001', AreaText, SelectedClickMode?.Value,
        KeywordsText, BlockedText, DelayText, MaxScreensText);

    public bool HasUnsavedChanges => SettingsSnapshot() != _settingsSnapshot;

    public async Task<bool> TrySavePendingAsync()
    {
        try
        {
            ReadSettings();
            Status = "遍历设置已保存。";
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法保存遍历设置", ex.Message);
            return false;
        }
    }

    partial void OnSelectedManualChanged(ManualSummary? value)
    {
        _manual = value is null ? null : services.Manuals.Load(value.Id);
        Recompare(auto: true);
    }

    // ---------- sources ----------

    [RelayCommand]
    private void RefreshWindows()
    {
        var previous = SelectedWindow?.Handle;
        Windows.Clear();
        foreach (var window in WindowCapture.ListWindows())
            Windows.Add(window);
        SelectedWindow = Windows.FirstOrDefault(w => w.Handle == previous)
            ?? Windows.FirstOrDefault(w => w.Title.Contains("Simulat", StringComparison.OrdinalIgnoreCase) || w.Title.Contains("模拟") || w.Title.Contains("模擬"));
    }

    private CaptureSettings ReadSettings()
    {
        static List<string> Split(string text) =>
            text.Split(['、', ',', '，', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var area = PixelBoxText.Parse(AreaText);
        if (AreaText.Trim().Length > 0 && area is null)
            throw new InvalidOperationException("画面区域格式应为「X,Y,宽,高」，例如 8,32,800,480；留空表示整个窗口。");
        var settings = new CaptureSettings(area, SelectedClickMode?.Value as ClickMode? ?? ClickMode.Mouse, Split(KeywordsText), Split(BlockedText),
            int.TryParse(DelayText, out var delay) ? Math.Clamp(delay, 100, 10_000) : 1200,
            int.TryParse(MaxScreensText, out var max) ? Math.Clamp(max, 1, 200) : 40);
        services.Hmi.SaveSettings(settings);
        AreaText = settings.Area is { } savedArea ? PixelBoxText.Format(savedArea) : "";
        DelayText = settings.DelayMilliseconds.ToString();
        MaxScreensText = settings.MaxScreens.ToString();
        _settingsSnapshot = SettingsSnapshot();
        return settings;
    }

    /// <summary>One crawler per window and area, so screens captured earlier are recognized again.</summary>
    private HmiCrawler Crawler(CaptureSettings settings, bool needsWindow)
    {
        if (needsWindow && SelectedWindow is null)
            throw new InvalidOperationException("请先选择 GP-Pro EX 模拟器的窗口（点「刷新」重新列出窗口）。");
        var key = SelectedWindow is { } window ? (window.Handle, AreaText.Trim(), settings.ClickMode) : ((nint, string, ClickMode)?)null;
        if (_crawler is not null && (!needsWindow || Equals(_crawlerSource, key)))
            return _crawler;
        var source = SelectedWindow is { } w ? new WindowScreenSource(w.Handle, settings.Area, settings.ClickMode) : null;
        var crawler = new HmiCrawler(source, services.Ocr, _work);
        crawler.AddKnown(Rows.Select(r => r.Capture));
        _crawler = crawler;
        _crawlerSource = key;
        return crawler;
    }

    private async Task RunAsync(string busy, Func<CancellationToken, Task> action)
    {
        if (IsBusy)
            return;
        IsBusy = true;
        Status = busy;
        _cancel = new CancellationTokenSource();
        try
        {
            await action(_cancel.Token);
        }
        catch (OperationCanceledException)
        {
            Status = "已停止。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            Status = "";
            await services.Dialogs.ShowMessageAsync("操作失败", ex.Message);
        }
        finally
        {
            IsBusy = false;
            _cancel.Dispose();
            _cancel = null;
        }
    }

    [RelayCommand]
    private void Stop() => _cancel?.Cancel();

    /// <summary>Captures what the simulator shows now (the user pages through the screens by hand).</summary>
    [RelayCommand]
    private Task CaptureCurrent() => RunAsync("截取并识别中…（首次需加载 OCR 模型）", async token =>
    {
        var crawler = Crawler(ReadSettings(), needsWindow: true);
        var (screen, isNew) = await crawler.CaptureAsync(cancellationToken: token);
        if (isNew)
            AddRows([screen]);
        SelectedRow = Rows.FirstOrDefault(r => r.Capture == screen);
        Status = isNew ? $"已截取新画面（{screen.Width}×{screen.Height}），识别到 {screen.Texts.Count} 处文字。请在模拟器切换到下一个画面后再截取。"
            : $"这个画面已经截过：「{screen.Title}」。";
    });

    /// <summary>Explores the simulator by clicking its screen-change buttons.</summary>
    [RelayCommand]
    private async Task Crawl()
    {
        if (!await services.Dialogs.ConfirmAsync("自动遍历画面",
                "软件会反复截图、识别文字，并点击「画面切换」类按键（文字含「畫面／頁」或在释义库中类型为「画面切换」；「不点击」列表中的文字不会被点）。\n\n" +
                "注意：名称以「畫面／頁」结尾的按钮，即使文字含「啟動」「復歸」等字样，也会被当作画面切换点击；程序无法分辨模拟器与真实人机。\n\n" +
                "请只对 GP-Pro EX 模拟器使用，不要对连接着设备的人机使用。遍历期间请不要操作鼠标和键盘，可随时点「停止」。",
                "开始遍历"))
            return;
        await RunAsync("正在遍历画面…", async token =>
        {
            var settings = ReadSettings();
            var crawler = Crawler(settings, needsWindow: true);
            var before = crawler.Screens.Count;
            var progress = new Progress<CrawlProgress>(p => Status = $"已找到 {p.Screens} 个画面，点击 {p.Clicks} 次：{p.Message}");
            var options = new CrawlOptions
            {
                MaxScreens = before + settings.MaxScreens,
                SettleDelay = TimeSpan.FromMilliseconds(settings.DelayMilliseconds),
                IsNavigation = _manual is null ? NavigationRules.Create(settings.Keywords, settings.Blocked, _ => false) : services.Hmi.NavigationFilter(_manual, settings),
            };
            var result = await crawler.CrawlAsync(options, progress, token);
            AddRows(result.Screens.Where(s => Rows.All(r => r.Capture != s)).ToList());
            foreach (var row in Rows)
                row.Title = row.Capture.Title;
            Status = $"遍历完成：共 {result.Screens.Count} 个画面（新增 {result.Screens.Count - before} 个），点击 {result.Clicks} 次。"
                + string.Join("", result.Notes.Select(n => " " + n))
                + (result.Screens.Count - before == 0 ? " 没有找到可点击的画面切换按键时，请在设置中补充关键字，或手动切换画面后用「截取当前画面」。" : "");
        });
    }

    /// <summary>Screenshots saved by the HMI (USB/SD capture function) or by hand.</summary>
    [RelayCommand]
    private async Task ImportFolder()
    {
        if (await services.Dialogs.PickFolderAsync("选择截图所在的文件夹", null) is { } folder)
            await ImportFolderAsync(folder);
    }

    public Task ImportFolderAsync(string folder) => RunAsync("正在识别截图…", async token =>
    {
        var files = Directory.EnumerateFiles(folder)
            .Where(f => DocumentText.ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.CurrentCulture)
            .ToList();
        if (files.Count == 0)
            throw new InvalidOperationException("文件夹中没有 png / jpg / bmp 图片。");
        var crawler = Crawler(ReadSettings(), needsWindow: false);
        var added = new List<CapturedScreen>();
        var duplicates = 0;
        for (var i = 0; i < files.Count; i++)
        {
            Status = $"正在识别 {i + 1}/{files.Count}：{Path.GetFileName(files[i])}";
            var (screen, isNew) = await crawler.IdentifyAsync(await File.ReadAllBytesAsync(files[i], token), cancellationToken: token);
            if (!isNew)
            {
                duplicates++;
                continue;
            }
            screen.Title = Path.GetFileNameWithoutExtension(files[i]);
            screen.Origin = Path.GetFileName(files[i]);
            added.Add(screen);
        }
        AddRows(added);
        Status = $"已导入 {added.Count} 个画面" + (duplicates > 0 ? $"，{duplicates} 张与已有画面相同而跳过。" : "。");
    });

    /// <summary>
    /// One-shot batch upload: the acceptance entry for R1 while automatic capture stays deferred. Files are taken in
    /// natural name order, oversized/unsupported ones are skipped with a summary instead of failing the whole batch.
    /// </summary>
    [RelayCommand]
    private async Task ImportFiles()
    {
        var files = await services.Dialogs.PickFilesAsync("选择要导入的截图（可多选）", "截图图片",
            ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"]);
        if (files.Count > 0) await ImportFilesAsync(files);
    }

    private const int MaxBatchFiles = 300;
    private const long MaxFileBytes = 20L * 1024 * 1024;
    private const long MaxBatchBytes = 500L * 1024 * 1024;
    private static readonly string[] UploadExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    public Task ImportFilesAsync(IReadOnlyList<string> files) => RunAsync("正在识别截图…", async token =>
    {
        if (files.Count > MaxBatchFiles)
            throw new InvalidOperationException($"一次最多导入 {MaxBatchFiles} 张，本次选择了 {files.Count} 张。请分批导入。");
        var ordered = files.OrderBy(Path.GetFileName, NaturalFileNameComparer.Instance).ToList();
        var crawler = Crawler(ReadSettings(), needsWindow: false);
        var added = new List<CapturedScreen>();
        var unsupported = new List<string>();
        var tooLarge = new List<string>();
        var duplicates = 0;
        long totalBytes = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var path = ordered[i];
            var name = Path.GetFileName(path);
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (!UploadExtensions.Contains(extension))
            {
                unsupported.Add(name);
                continue;
            }
            var length = new FileInfo(path).Length;
            if (length > MaxFileBytes)
            {
                tooLarge.Add(name);
                continue;
            }
            totalBytes += length;
            if (totalBytes > MaxBatchBytes)
                throw new InvalidOperationException(
                    $"这批图片超过 {MaxBatchBytes / 1024 / 1024} MB 上限，已在第 {i + 1} 张（{name}）停止。请分批导入。");
            Status = $"正在识别 {i + 1}/{ordered.Count}：{name}";
            var (screen, isNew) = await crawler.IdentifyAsync(await File.ReadAllBytesAsync(path, token),
                cancellationToken: token);
            if (!isNew)
            {
                duplicates++;
                continue;
            }
            screen.Title = Path.GetFileNameWithoutExtension(name);
            screen.Origin = name;
            added.Add(screen);
        }
        AddRows(added);
        var parts = new List<string> { $"已导入 {added.Count} 个画面" };
        if (duplicates > 0) parts.Add($"{duplicates} 张与已有画面相同而跳过");
        if (tooLarge.Count > 0) parts.Add($"{tooLarge.Count} 张超过单张 {MaxFileBytes / 1024 / 1024} MB 而跳过");
        if (unsupported.Count > 0) parts.Add($"{unsupported.Count} 个文件不是支持的图片格式而跳过");
        Status = string.Join("，", parts) + "。";
    });

    [RelayCommand]
    private async Task ImportTextTable()
    {
        if (await services.Dialogs.PickFileAsync("导入人机多语言文字表", "文字表", ["*.csv", "*.txt", "*.xlsx"]) is not { } path)
            return;
        var outdated = _manual is null ? new List<string>() : OutdatedScreens();
        if (outdated.Count > 0 && !await services.Dialogs.ConfirmAsync("画面钉在旧版本",
                $"手册中有 {outdated.Count} 个画面钉在旧版本（模块库已有新版本）：{string.Join("、", outdated.Take(5))}{(outdated.Count > 5 ? "…" : "")}\n\n"
                + "给它们补充英文／简中会以旧版内容建立本机型副本，模块库的新内容将不会生效。建议先在工作台对这些画面点「更新到最新版」。\n\n仍要继续吗？",
                "继续"))
            return;
        await RunAsync("正在导入文字表…", token =>
        {
            TextTablePreview = "";
            HasTextTablePreview = false;
            var table = HmiTextTableReader.Read(path);
            TextTablePreview = Preview(table);
            HasTextTablePreview = true;
            var result = services.Hmi.ApplyTextTable(_manual, table, services.Author);
            Status = $"文字表共 {table.Texts.Count} 条（{Columns(table)}）：释义库补上英文 {result.Labels} 条；"
                + (_manual is null ? "" : $"手册画面补上英文 / 简中 {result.Elements} 个元件（{result.Modules} 个模块）；")
                + $"{result.Unused} 条没有对应的画面文字。已有的内容不会被覆盖。";
            Recompare(auto: false);
            return Task.CompletedTask;
        });
    }

    /// <summary>Screens whose node is pinned to an older library version: editing them copies the old content.</summary>
    private List<string> OutdatedScreens() =>
        _existing.Where(e => services.Manuals.LoadNodeContent(e.Node) is { IsOutdated: true }).Select(e => e.Title).ToList();

    private static string Columns(HmiTextTable table)
    {
        string Name(int? column) => column is int c ? $"第 {c + 1} 列" : "无";
        return $"繁中 {Name(table.ZhTwColumn)}，简中 {Name(table.ZhCnColumn)}，英文 {Name(table.EnColumn)}";
    }

    /// <summary>
    /// Shows how the reader mapped the columns and a few sample rows. Column detection is content-based, so a wrong
    /// guess is otherwise only visible much later in the imported manual.
    /// </summary>
    private static string Preview(HmiTextTable table)
    {
        string Name(int? column) => column is int c ? $"第 {c + 1} 列" : "无";
        var lines = new List<string>
        {
            $"识别到的语言列：繁中 {Name(table.ZhTwColumn)}，简中 {Name(table.ZhCnColumn)}，英文 {Name(table.EnColumn)}"
                + (table.HasHeader ? "（首行按表头处理）" : "（首行按数据行处理）"),
        };
        var samples = table.Texts.Take(3).ToList();
        if (samples.Count > 0)
        {
            lines.Add("前几行：");
            lines.AddRange(samples.Select(t => $"  {Shorten(t.ZhTw)} / {Shorten(t.ZhCn)} / {Shorten(t.En)}"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string Shorten(string? text) =>
        string.IsNullOrEmpty(text) ? "（空）" : text.Length <= 24 ? text : text[..24] + "…";

    [RelayCommand]
    private async Task Clear()
    {
        if (Rows.Count == 0)
        {
            Status = "当前没有可清空的截图。";
            return;
        }
        if (!await services.Dialogs.ConfirmAsync("清空截图",
                $"将移除当前列表中的 {Rows.Count} 张截图。没有应用到手册的截图会丢失；已应用到手册的内容不受影响。继续吗？", "清空"))
            return;
        foreach (var row in Rows)
            row.Dispose();
        Rows.Clear();
        _crawler = null;
        _crawlerSource = null;
        HasRows = false;
        SelectedRow = null;
        Recompare(auto: false);
        Status = "";
    }

    [RelayCommand]
    private void RemoveRow()
    {
        if (SelectedRow is not { } row)
            return;
        Rows.Remove(row);
        row.Dispose();
        _crawler = null;
        HasRows = Rows.Count > 0;
        Recompare(auto: false);
    }

    // ---------- comparison ----------

    private IReadOnlyList<Choice> MatchChoices() =>
        [new Choice("（新画面：加入手册）", null!), .. _existing.Select(e => new Choice(e.Title, e))];

    private ScreenComparison Compare(CaptureRowViewModel row, ExistingScreen? existing) =>
        existing is null ? new ScreenComparison(row.Capture, null, 0, [], []) : ScreenMatching.Diff(row.Capture, existing, services.Hmi.OcrIgnore());

    private void AddRows(IReadOnlyList<CapturedScreen> screens)
    {
        if (screens.Count == 0)
            return;
        var taken = Rows.Select(r => r.Existing).OfType<ExistingScreen>().ToHashSet();
        var free = _existing.Where(e => !taken.Contains(e)).ToList();
        var choices = MatchChoices();
        foreach (var comparison in ScreenMatching.Compare(screens, free, services.Hmi.OcrIgnore()))
            Rows.Add(new CaptureRowViewModel(comparison, choices, Compare));
        HasRows = true;
        SelectedRow ??= Rows.FirstOrDefault();
        UpdateNotCaptured();
    }

    /// <summary>Reloads the manual's screens; <paramref name="auto"/> pairs every capture again, otherwise pairings are kept.</summary>
    private void Recompare(bool auto)
    {
        _existing = _manual is null ? [] : services.Hmi.Screens(_manual);
        var choices = MatchChoices();
        if (auto)
        {
            var comparisons = ScreenMatching.Compare(Rows.Select(r => r.Capture).ToList(), _existing, services.Hmi.OcrIgnore());
            foreach (var (row, comparison) in Rows.Zip(comparisons))
                row.Rebind(choices, comparison.Existing);
        }
        else
        {
            foreach (var row in Rows)
            {
                var previous = row.Existing;
                var existing = row.CreatedNode is { } created ? _existing.FirstOrDefault(e => e.Node == created)
                    : previous is null ? null
                    : _existing.FirstOrDefault(e => e.Node == previous.Node && e.BlockId == previous.BlockId);
                row.Rebind(choices, existing);
            }
        }
        UpdateNotCaptured();
    }

    private void UpdateNotCaptured()
    {
        if (_manual is null || Rows.Count == 0)
        {
            NotCapturedText = "";
            return;
        }
        var missing = _existing.Where(e => Rows.All(r => r.Existing != e)).Select(e => e.Title).ToList();
        NotCapturedText = missing.Count == 0 ? "手册中的画面都已截到。" : $"手册中还没有截到的画面（{missing.Count}）：{string.Join("、", missing)}";
    }

    // ---------- applying ----------

    [RelayCommand]
    private Task ApplySelected() => SelectedRow is { } row ? Apply([row]) : Task.CompletedTask;

    [RelayCommand]
    private Task ApplyAll() => Apply(Rows.Where(r => !r.Applied && r.Comparison.Status != ScreenStatus.Unchanged).ToList());

    /// <summary>Changed screens get the new screenshot (elements located again); new screens become machine modules.</summary>
    private async Task Apply(IReadOnlyList<CaptureRowViewModel> rows)
    {
        if (_manual is null || rows.Count == 0)
            return;
        var created = rows.Count(r => r.Existing is null);
        var updated = rows.Count - created;
        var outdated = rows.Count(r => r.Existing is { } e && services.Manuals.LoadNodeContent(e.Node) is { IsOutdated: true });
        if (!await services.Dialogs.ConfirmAsync("应用到手册",
                $"更新 {updated} 个画面的截图（元件会在新截图上重新定位，说明保留），新增 {created} 个画面模块。\n内建或系列画面会先为本机型建立副本。"
                + (outdated > 0
                    ? $"\n\n注意：其中 {outdated} 个画面钉在旧版本（模块库已有新版本）。应用后会以旧版内容建立本机型副本；如需最新内容，请先在工作台「更新到最新版」。"
                    : ""), "应用"))
            return;
        await ApplyAsync(rows);
    }

    public Task ApplyAsync(IReadOnlyList<CaptureRowViewModel> rows) => RunAsync("正在写入手册…", async token =>
    {
        int located = 0, notFound = 0, newTexts = 0, created = 0, aiFilled = 0;
        foreach (var row in rows)
        {
            if (row.Existing is { } existing)
            {
                var result = services.Hmi.UpdateScreen(_manual!, existing, row.Capture, services.Author);
                located += result.Located;
                notFound += result.NotFound;
                newTexts += result.NewTexts;
            }
            else
            {
                var elements = services.Hmi.ProposeElements(_manual!.MachineId, row.Capture);
                if (ClassifyWithAi) aiFilled += await FillWithAiAsync(row, elements, token);
                row.CreatedNode = services.Hmi.CreateScreen(_manual!, row.Capture,
                    row.Title.Length > 0 ? row.Title : $"畫面 {row.Capture.Number}", services.Author, elements);
                created++;
            }
            row.Applied = true;
        }
        Recompare(auto: false);
        Status = $"已写入手册：更新 {rows.Count - created} 个画面（{located} 个元件已定位，{notFound} 个在新截图上找不到），新增 {created} 个画面。"
            + (newTexts > 0 || notFound > 0 ? $" 截图上有 {newTexts} 处新文字未说明——在工作台的检查结果中可以看到，打开画面编辑器处理。" : "");
        if (aiFilled > 0) Status += $" AI 补全 {aiFilled} 个元件的说明，已标记为待确认。";
    });

    /// <summary>
    /// Optional AI classification for one screen. Only empty fields are filled (see <see cref="AiLabelApplier"/>); a missing
    /// or failing model is reported and the import continues with rule-based labels instead of pretending AI ran.
    /// </summary>
    private async Task<int> FillWithAiAsync(CaptureRowViewModel row, List<ScreenElement> elements, CancellationToken token)
    {
        try
        {
            var drafts = await services.Ai.DraftLabelsAsync(null, row.Title,
                new ScreenBlock { Elements = elements }, token);
            return AiLabelApplier.Apply(elements, drafts);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            UiLog.Failure(ex);
            Status = "AI 分类不可用，已按规则导入：" + ex.Message;
            return 0;
        }
    }
}

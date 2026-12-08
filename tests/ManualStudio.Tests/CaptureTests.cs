using System.Text;
using ManualStudio.Capture;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using ManualStudio.Import;
using ManualStudio.Language;
using ManualStudio.Ocr;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace ManualStudio.Tests;

/// <summary>
/// A simulated HMI: each screen is drawn in its own color with a counter that changes on every capture, and clicking a button
/// box switches screens. The matching OCR engine reads the screen back from the background color.
/// </summary>
public sealed class FakeHmi : IScreenSource, IOcrEngine
{
    private static readonly SKColor[] Colors = [new(30, 60, 160), new(20, 140, 60), new(170, 90, 20), new(120, 20, 120), new(90, 90, 90)];
    private readonly Dictionary<int, List<(string Text, PixelBox Box, int? Target)>> _screens = [];
    private int _counter;

    public int Current { get; set; }
    public List<string> Clicked { get; } = [];

    public FakeHmi Screen(int number, params (string Text, int X, int Y, int? Target)[] texts)
    {
        _screens[number] = texts.Select(t => (t.Text, new PixelBox(t.X, t.Y, 80, 24), t.Target)).ToList();
        return this;
    }

    /// <summary>The same menu bar on every screen.</summary>
    public static (string, int, int, int?)[] Tabs =>
        [("自動畫面", 10, 10, 0), ("手動畫面", 110, 10, 1), ("參數畫面", 210, 10, 2), ("English", 310, 10, 4)];

    public static byte[] Draw(int screen, int counter, int width = 480, int height = 272)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(Colors[screen % Colors.Length]);
        // Screens differ in layout too, not only in color.
        using var paint = new SKPaint { Color = SKColors.White };
        canvas.DrawRect(40 + screen * 60, 80, 120, 100 + screen * 20, paint);
        // A value display that changes between captures of the same screen.
        canvas.DrawRect(width - 40, height - 20, 30, 12, new SKPaint { Color = new SKColor((byte)(counter * 37 % 255), 0, 0) });
        return Images.Encode(bitmap);
    }

    public Task<byte[]> CaptureAsync(CancellationToken cancellationToken = default) => Task.FromResult(Draw(Current, ++_counter));

    public Task ClickAsync(int x, int y, CancellationToken cancellationToken = default)
    {
        var hit = _screens[Current].FirstOrDefault(t => x >= t.Box.X && x < t.Box.X + t.Box.Width && y >= t.Box.Y && y < t.Box.Y + t.Box.Height);
        if (hit.Text is not null)
        {
            Clicked.Add(hit.Text);
            if (hit.Target is int target)
                Current = target;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OcrText>> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        using var bitmap = SKBitmap.Decode(imagePath);
        var screen = Array.IndexOf(Colors, bitmap.GetPixel(2, 2));
        IReadOnlyList<OcrText> texts = _screens[screen].Select(t => new OcrText(t.Text, 0.95, t.Box))
            .Append(new OcrText("123", 0.95, new PixelBox(400, 240, 30, 12)))
            .ToList();
        return Task.FromResult(texts);
    }
}

internal static class RealWindowTestEnvironment
{
    public static DirectoryInfo? FindProjectRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx")))
            root = root.Parent;
        return root;
    }

    public static string? FindManualStudioExe()
    {
        var root = FindProjectRoot();
        if (root is null) return null;
        var isRelease = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        var configs = isRelease ? new[] { "Release", "Debug" } : new[] { "Debug", "Release" };
        foreach (var config in configs)
        {
            var path = Path.Combine(root.FullName, "src", "ManualStudio.Desktop", "bin", config, "net10.0", "win-x64", "ManualStudio.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public static string? DiscoverySkipReason()
    {
        if (!OperatingSystem.IsWindows())
            return "仅在 Windows 上执行真实窗口截图、OCR 和消息点击。";
        if (!Environment.UserInteractive)
            return "当前测试进程没有交互式桌面，未执行真实窗口截图、OCR 和消息点击。";
        if (FindManualStudioExe() is null)
            return "尚未构建 ManualStudio.exe，未执行真实窗口截图、OCR 和消息点击。";
        try
        {
            return WindowCapture.ListWindows().Count == 0
                ? "当前交互式桌面没有可枚举窗口，未执行真实窗口截图、OCR 和消息点击。"
                : null;
        }
        catch (Exception ex)
        {
            return $"无法访问交互式桌面（{ex.GetType().Name}），未执行真实窗口截图、OCR 和消息点击。";
        }
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class OptionalWindowsDesktopTheoryAttribute : TheoryAttribute
{
    public OptionalWindowsDesktopTheoryAttribute() => Skip = RealWindowTestEnvironment.DiscoverySkipReason();
}

[Collection(nameof(GlobalLogCollection))] // Real OCR on a real window: times out when other OCR tests load the CPU.
public sealed class CaptureTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("ms-cap-").FullName;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public CaptureTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private static FakeHmi Hmi() => new FakeHmi()
        .Screen(0, [.. FakeHmi.Tabs, ("生產數量", 10, 100, null), ("啟動", 10, 200, 0)])
        .Screen(1, [.. FakeHmi.Tabs, ("JOG+", 10, 200, null), ("下一頁", 380, 230, 3)])
        .Screen(2, [.. FakeHmi.Tabs, ("參數設定", 10, 100, null)])
        .Screen(3, [.. FakeHmi.Tabs, ("上一頁", 380, 230, 1), ("橫移伺服", 10, 100, null)])
        .Screen(4, [("Auto", 10, 10, 0)]);

    private static Func<OcrText, bool> Navigation(params string[] library) =>
        NavigationRules.Create(NavigationRules.DefaultKeywords, NavigationRules.DefaultBlocked, library.Contains);

    [Fact]
    public void Signatures_ignore_changing_values_but_tell_screens_apart()
    {
        var a = ImageSignature.Of(FakeHmi.Draw(0, 1));
        Assert.True(a.DifferenceTo(ImageSignature.Of(FakeHmi.Draw(0, 2))) < 0.05);
        Assert.True(a.DifferenceTo(ImageSignature.Of(FakeHmi.Draw(1, 1))) > 0.5);
        Assert.Equal(1, a.DifferenceTo(ImageSignature.Of(FakeHmi.Draw(0, 1, 272, 480))));

        // Two manual screens of the sample HMI share their layout and differ only in labels.
        var assets = Path.Combine(AppContext.BaseDirectory, "seed", "assets");
        var manual4 = ImageSignature.Of(File.ReadAllBytes(Path.Combine(assets, "cszr103c-manual-4.jpg")));
        var manual6 = ImageSignature.Of(File.ReadAllBytes(Path.Combine(assets, "cszr103c-manual-6.jpg")));
        Assert.True(manual4.DifferenceTo(manual6) > 0.25, $"{manual4.DifferenceTo(manual6)}");
        Assert.Equal((480, 272), (a.Width, a.Height));
        Assert.Equal((100, 50), Images.SizeOf(Images.Crop(FakeHmi.Draw(0, 1), new PixelBox(10, 10, 100, 50))));
        Assert.Throws<InvalidOperationException>(() => Images.Crop(FakeHmi.Draw(0, 1), new PixelBox(600, 0, 10, 10)));
    }

    [Fact]
    public void Only_screen_change_buttons_are_clicked()
    {
        var navigation = Navigation("異常履歷");
        bool Clicks(string text) => navigation(new OcrText(text, 0.9, new PixelBox(0, 0, 50, 20)));

        Assert.True(Clicks("自動畫面"));
        Assert.True(Clicks("手動畫面二"));
        Assert.True(Clicks("下一頁"));
        Assert.True(Clicks("MENU"));
        Assert.True(Clicks("原點復歸畫面"));
        Assert.True(Clicks("異常履歷"));
        Assert.False(Clicks("English"));
        Assert.False(Clicks("啟動"));
        Assert.False(Clicks("原點復歸"));
        Assert.False(Clicks("ON"));
        Assert.False(Clicks("JOG+"));
        Assert.False(Clicks("123"));
    }

    [Fact]
    public async Task Crawler_finds_every_screen_by_clicking_navigation_only()
    {
        var hmi = Hmi();
        var progress = new List<CrawlProgress>();
        var crawler = new HmiCrawler(hmi, hmi, _work);

        var result = await crawler.CrawlAsync(new CrawlOptions { SettleDelay = TimeSpan.Zero, IsNavigation = Navigation() },
            new Progress<CrawlProgress>(progress.Add));

        // The start screen is named after the tab that leads back to it.
        Assert.Equal(["自動畫面", "手動畫面", "參數畫面", "下一頁"], result.Screens.Select(s => s.Title));
        Assert.DoesNotContain("English", hmi.Clicked);
        Assert.DoesNotContain("啟動", hmi.Clicked);
        Assert.Contains(result.Edges, e => e.Text == "上一頁" && e.From == 4 && e.To == 2);
        Assert.Empty(result.Notes);
        Assert.True(result.Clicks < 30, $"{result.Clicks} clicks");
        Assert.Empty(Directory.GetFiles(_work));

        // Capturing again recognizes the screen instead of adding it.
        hmi.Current = 2;
        var (again, isNew) = await crawler.CaptureAsync();
        Assert.False(isNew);
        Assert.Equal("參數畫面", again.Title);
    }

    [Fact]
    public async Task Crawler_stops_at_the_screen_limit()
    {
        var hmi = Hmi();
        var result = await new HmiCrawler(hmi, hmi, _work).CrawlAsync(new CrawlOptions { SettleDelay = TimeSpan.Zero, MaxScreens = 2, IsNavigation = Navigation() });
        Assert.Equal(2, result.Screens.Count);
        Assert.Contains(result.Notes, n => n.Contains("上限 2"));
    }

    [Fact]
    public async Task Crawler_never_exceeds_the_click_limit_while_replaying_a_path()
    {
        var hmi = new FakeHmi()
            .Screen(0, ("A畫面", 10, 10, 2), ("B畫面", 110, 10, 4))
            .Screen(2, ("D畫面", 10, 10, 3))
            .Screen(3, ("返回畫面", 10, 10, 0), ("待測畫面", 110, 10, 5))
            .Screen(4, ("回首頁畫面", 10, 10, 0))
            .Screen(5);

        var result = await new HmiCrawler(hmi, hmi, _work).CrawlAsync(new CrawlOptions
        {
            SettleDelay = TimeSpan.Zero,
            MaxClicks = 6,
            IsNavigation = Navigation(),
        });

        Assert.Equal(6, result.Clicks);
        Assert.Contains(result.Notes, n => n.Contains("点击次数上限 6"));
        Assert.DoesNotContain("待測畫面", hmi.Clicked);
    }

    /// <summary>
    /// Real capture, OCR and click on a real window: starts ManualStudio itself, finds the 「机型」 page button by OCR,
    /// clicks it once with posted messages (the mouse is not moved) and observes a stable machines editor by its controls.
    /// </summary>
    [OptionalWindowsDesktopTheory]
    [Trait("Category", "Slow")]
    [InlineData(ClickMode.Message)]
    public async Task A_real_window_is_captured_read_and_clicked(ClickMode mode)
    {
        Assert.True(OperatingSystem.IsWindows(), "测试发现后运行环境已不再是 Windows。");
        Assert.True(Environment.UserInteractive, "测试发现后已失去交互式桌面。");
        var exe = RealWindowTestEnvironment.FindManualStudioExe();
        Assert.True(exe is not null && File.Exists(exe), "测试发现后 ManualStudio.exe 已不存在。");
        Assert.NotEmpty(WindowCapture.ListWindows());
        Assert.Throws<InvalidOperationException>(() => WindowCapture.Capture(0));

        var data = Directory.CreateTempSubdirectory("ms-win-").FullName;
        var start = new System.Diagnostics.ProcessStartInfo(exe!) { UseShellExecute = false };
        start.Environment["MANUALSTUDIO_DATA"] = data;
        using var app = System.Diagnostics.Process.Start(start)!;
        WindowObservation? initial = null;
        WindowObservation? last = null;
        var observations = new List<string>();
        try
        {
            // Slow when the rest of the suite runs in parallel (OCR, headless UI): allow a minute and a half.
            WindowInfo? window = null;
            for (var i = 0; i < 180 && window is null && !app.HasExited; i++)
            {
                await Task.Delay(500);
                window = WindowCapture.ListWindows().FirstOrDefault(w => w.ProcessId == app.Id
                    && w.Title.StartsWith("ManualStudio", StringComparison.Ordinal) && w.ProcessName == "ManualStudio");
            }
            if (window is null)
            {
                var logs = Directory.Exists(Path.Combine(data, "logs")) ? Directory.GetFiles(Path.Combine(data, "logs"), "*.log") : [];
                var tail = logs.Length == 0 ? "（没有日志）" : string.Join(Environment.NewLine, File.ReadLines(logs[0]).TakeLast(20));
                Assert.Fail($"ManualStudio 没有出现窗口（已退出：{app.HasExited}）。日志：{Environment.NewLine}{tail}");
            }
            await Task.Delay(1500);

            using var ocr = new PaddleOcrEngine();
            var source = new WindowScreenSource(window.Handle, null, mode);
            initial = await ObserveWindowAsync(source, ocr, "initial");
            // The sidebar's 机型资料 opens the machine editor.
            var maintenance = initial.Texts
                .Where(t => TextMatching.Normalize(t.Text) is "机型资料" or "機型資料")
                .MinBy(t => t.Box.X);
            Assert.NotNull(maintenance);
            await source.ClickAsync(maintenance.Box.X + maintenance.Box.Width / 2, maintenance.Box.Y + maintenance.Box.Height / 2);

            var stableMatches = 0;
            for (var attempt = 1; attempt <= 8 && stableMatches < 2; attempt++)
            {
                await Task.Delay(600);
                last = await ObserveWindowAsync(source, ocr, $"machines-{attempt}");
                var isMachinesPage = IsMachinesPage(last.Texts, out var evidence);
                observations.Add($"第 {attempt} 次：{evidence}；OCR {last.Texts.Count} 项");
                stableMatches = isMachinesPage ? stableMatches + 1 : 0;
            }
            Assert.True(stableMatches >= 2,
                "点击一次「机型资料」后，未连续两次观察到稳定的机型编辑页。" + Environment.NewLine + string.Join(Environment.NewLine, observations));

            // The app writes its own log from the first moment.
            var logFile = Assert.Single(Directory.GetFiles(Path.Combine(data, "logs"), "manualstudio-*.log"));
            using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var log = new StreamReader(stream).ReadToEnd();
            Assert.Contains("===== 启动 ManualStudio", log);
            Assert.Contains("数据文件夹：" + data, log);
            Assert.Contains("载入内建数据", log);
        }
        catch
        {
            if (initial is not null || last is not null)
            {
                try
                {
                    var diagnostics = SaveWindowDiagnostics(initial, last, observations);
                    _output.WriteLine("真实窗口诊断已保存：{0}", diagnostics);
                }
                catch (Exception diagnosticsError)
                {
                    _output.WriteLine("保存真实窗口诊断失败：{0}", diagnosticsError);
                }
            }
            throw;
        }
        finally
        {
            if (!app.HasExited)
                app.Kill();
            await app.WaitForExitAsync();
            // The killed process may hold the database for a moment.
            for (var attempt = 0; attempt < 10 && Directory.Exists(data); attempt++)
            {
                try
                {
                    Directory.Delete(data, recursive: true);
                }
                catch (IOException)
                {
                    await Task.Delay(500);
                }
            }
        }
    }

    private sealed record WindowObservation(byte[] Image, IReadOnlyList<OcrText> Texts);

    private async Task<WindowObservation> ObserveWindowAsync(IScreenSource source, IOcrEngine ocr, string name)
    {
        var image = await source.CaptureAsync();
        var path = Path.Combine(_work, $"{name}-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(path, image);
        try
        {
            return new WindowObservation(image, await ocr.RecognizeAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static bool IsMachinesPage(IReadOnlyList<OcrText> texts, out string evidence)
    {
        var joined = string.Concat(ScreenText.ReadingOrder(texts).Select(t => TextMatching.Normalize(t.Text)));
        bool Has(params string[] alternatives) => alternatives.Any(value => joined.Contains(TextMatching.Normalize(value), StringComparison.Ordinal));
        var editorFields = new[]
        {
            Has("机型代码", "機型代碼"),
            Has("机型名称", "機型名稱"),
            Has("设备参数", "設備參數"),
            Has("适用功能", "適用功能"),
        };
        var sections = new[]
        {
            Has("新建机型", "新建機型"),
            Has("基于此机型新建", "基於此機型新建"),
            Has("机构清单", "機構清單"),
            Has("机型资料", "機型資料"),
        };
        var editorCount = editorFields.Count(hit => hit);
        var sectionCount = sections.Count(hit => hit);
        evidence = $"机型字段 {editorCount}/4，独特区块 {sectionCount}/4";
        return editorCount >= 3 && sectionCount >= 2;
    }

    private static string SaveWindowDiagnostics(WindowObservation? initial, WindowObservation? last, IReadOnlyList<string> observations)
    {
        var root = RealWindowTestEnvironment.FindProjectRoot()
            ?? throw new DirectoryNotFoundException("找不到 ManualStudio.slnx，无法保存测试诊断。");
        var directory = Path.Combine(root.FullName, "out", "test-results", "capture-real-window",
            $"{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        if (initial is not null)
            WriteObservation(directory, "initial", initial);
        if (last is not null)
            WriteObservation(directory, "last", last);
        File.WriteAllLines(Path.Combine(directory, "polling.txt"), observations, new System.Text.UTF8Encoding(false));
        return directory;
    }

    private static void WriteObservation(string directory, string name, WindowObservation observation)
    {
        File.WriteAllBytes(Path.Combine(directory, name + ".png"), observation.Image);
        var lines = ScreenText.ReadingOrder(observation.Texts).Select((text, index) =>
            $"{index + 1:D3}\t{text.Score:F4}\t{text.Box.X},{text.Box.Y},{text.Box.Width},{text.Box.Height}\t{text.Text.Replace("\r", "\\r").Replace("\n", "\\n")}");
        File.WriteAllLines(Path.Combine(directory, name + "-ocr.txt"), lines, new System.Text.UTF8Encoding(false));
    }

    private static CapturedScreen Capture(int number, string title, params string[] texts) => new()
    {
        Number = number,
        Image = FakeHmi.Draw(number, 0),
        Signature = ImageSignature.Of(FakeHmi.Draw(number, 0)),
        Texts = texts.Select((t, i) => new OcrText(t, 0.95, new PixelBox(10, 10 + i * 30, 80, 24))).Append(new OcrText("0.5 S", 0.9, new PixelBox(200, 10, 40, 20))).ToList(),
        Title = title,
    };

    private static ExistingScreen Existing(string title, params string[] labels) =>
        new(new ManualNode { Title = title }, Guid.NewGuid(), title,
            new ScreenBlock { Elements = labels.Select(l => new ScreenElement { Label = l }).ToList() });

    [Fact]
    public void Captures_are_paired_with_manual_screens_and_differences_listed()
    {
        var auto = Existing("自動畫面", "設備狀態", "總產量", "單位產量", "NG產量", "清除");
        var manual1 = Existing("手動畫面一", "JOG+", "JOG-", "橫移伺服", "原點");
        var manual2 = Existing("手動畫面二", "JOG+", "JOG-", "升降伺服", "原點");
        var alarms = Existing("異常履歷畫面", "異常履歷", "清除履歷");
        CapturedScreen[] captures =
        [
            Capture(1, "畫面 1", "設備狀態", "總產量", "單位產量", "NG產量", "清除", "SAA"),
            Capture(2, "下一頁", "JOG+", "JOG-", "升降伺服", "原點", "速度設定"),
            Capture(3, "手動畫面", "JOG+", "JOG-", "橫移伺服"),
            Capture(4, "溫度畫面", "加熱器", "溫度設定"),
        ];

        var result = ScreenMatching.Compare(captures, [auto, manual1, manual2, alarms], ["SAA"]);

        Assert.Equal([auto, manual2, manual1, null], result.Select(r => r.Existing));
        Assert.True(result[0].Status == ScreenStatus.Unchanged, string.Join("/", result[0].AddedTexts) + " | " + string.Join("/", result[0].MissingLabels));
        Assert.Equal(["速度設定"], result[1].AddedTexts);
        Assert.Equal(ScreenStatus.Changed, result[1].Status);
        Assert.Equal(["原點"], result[2].MissingLabels);
        Assert.Equal(ScreenStatus.New, result[3].Status);
        Assert.Equal([alarms], ScreenMatching.NotCaptured(result, [auto, manual1, manual2, alarms]));

        // Choosing another screen by hand recomputes the differences.
        var forced = ScreenMatching.Diff(captures[2], manual2, []);
        Assert.Equal(["橫移伺服"], forced.AddedTexts);
        Assert.Equal(["升降伺服", "原點"], forced.MissingLabels);
    }

    [Fact]
    public void Text_table_columns_are_recognized_by_content()
    {
        IReadOnlyList<string>[] rows =
        [
            ["Text ID", "English", "簡體中文", "ID2", "繁體中文"],
            ["1", "Auto", "自动画面", "X0", "自動畫面"],
            ["2", "Manual", "手动画面", "X1", "手動畫面"],
            ["3", "Reset counter", "产量清除", "M100", "產量清除"],
            ["4", "", "", "", ""],
            ["5", "JOG+", "JOG+", "Y0", "JOG+"],
        ];

        var table = HmiTextTableReader.FromRows(rows);

        Assert.True(table.HasHeader);
        Assert.Equal((4, 2, 1), (table.ZhTwColumn, table.ZhCnColumn, table.EnColumn));
        Assert.Equal(new HmiText("自動畫面", "自动画面", "Auto"), table.Texts[0]);
        Assert.Equal(3, table.Texts.Count);

        var simplifiedOnly = HmiTextTableReader.FromRows([["自动画面", "Auto"], ["手动画面", "Manual"]]);
        Assert.Equal(new HmiText("自動畫面", "自动画面", "Auto"), simplifiedOnly.Texts[0]);
        Assert.Throws<InvalidDataException>(() => HmiTextTableReader.FromRows([["Auto", "1"]]));
    }

    [Fact]
    public void Text_table_files_are_read_in_any_code_page()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Path.Combine(_work, "text.csv");
        File.WriteAllBytes(path, Encoding.GetEncoding("big5").GetBytes("編號,繁體,英文\r\n1,\"自動畫面\",Auto\r\n2,手動畫面,Manual\r\n"));
        var table = HmiTextTableReader.Read(path);
        Assert.Equal([new HmiText("自動畫面", null, "Auto"), new HmiText("手動畫面", null, "Manual")], table.Texts);
    }
}

public sealed class HmiServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-hmi-").FullName;
    private readonly ManualService _manuals;
    private readonly HmiService _hmi;
    private readonly LabelService _labels;
    private readonly AssetStore _assets;
    private readonly Manual _manual;

    public HmiServiceTests()
    {
        var paths = new AppPaths(_root);
        var factory = new DataContextFactory(paths);
        _assets = new AssetStore(paths);
        var settings = new SettingsService(factory);
        _manuals = new ManualService(factory, settings, _assets);
        _labels = new LabelService(factory);
        _hmi = new HmiService(factory, settings, _manuals, _labels, _assets);
        DataBootstrap.Initialize(paths, factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
        var machine = new MachineService(factory).List().Single();
        var built = _manuals.Create(machine.Id, _manuals.Templates().Single().Id, "{機型名稱} 操作說明書", "SAA-103C-OM-001");
        _manual = _manuals.Load(built.Manual.Id)!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private CapturedScreen Capture(string title, IEnumerable<string> texts)
    {
        var image = File.ReadAllBytes(_assets.GetPath("cszr103c-auto.jpg"));
        return new CapturedScreen
        {
            Number = 1,
            Image = image,
            Signature = ImageSignature.Of(image),
            Texts = texts.Select((t, i) => new OcrText(t, 0.95, new PixelBox(10 + i % 4 * 150, 60 + i / 4 * 30, 80, 24))).ToList(),
            Title = title,
        };
    }

    [Fact]
    public void Updating_a_screen_relocates_elements_and_reports_new_texts()
    {
        var screens = _hmi.Screens(_manual);
        Assert.True(screens.Count >= 10, $"{screens.Count} screens");
        var auto = screens.Single(s => s.Title == "自動畫面");
        var labels = auto.Block.Elements.Select(e => e.Label).ToList();
        var capture = Capture("自動畫面", labels.Skip(1).Append("溫度監控"));

        var comparison = Assert.Single(_hmi.Compare(_manual, [capture]));
        Assert.Same(auto.Node, comparison.Existing!.Node);
        Assert.Equal(ScreenStatus.Changed, comparison.Status);
        Assert.Equal(["溫度監控"], comparison.AddedTexts);
        Assert.Equal([labels[0]], comparison.MissingLabels);

        var result = _hmi.UpdateScreen(_manual, comparison.Existing, capture, "tester");

        Assert.Equal((labels.Count - 1, 1, 1), (result.Located, result.NotFound, result.NewTexts));
        var block = _manuals.LoadNodeContent(auto.Node)!.Blocks.OfType<ScreenBlock>().Single();
        Assert.NotEqual("cszr103c-auto.jpg", block.Asset);
        Assert.True(_assets.Exists(block.Asset));
        Assert.Null(block.Elements[0].Box);
        Assert.All(block.Elements.Skip(1), e => Assert.NotNull(e.Box));
        Assert.Equal(capture.Texts.Count, block.OcrTexts!.Count);
        var issues = _manuals.Render(_manual).Issues;
        Assert.Contains(issues, i => i.Code == "review.ocr-unexplained" && i.Message.Contains("溫度監控"));
        Assert.Contains(issues, i => i.Code == "review.ocr-missing" && i.Message.Contains(labels[0]));
    }

    [Fact]
    public void An_uploaded_screenshot_replaces_the_matching_screen_and_keeps_known_descriptions()
    {
        var screens = _hmi.Screens(_manual);
        var auto = screens.Single(s => s.Title == "自動畫面");
        var described = auto.Block.Elements.Where(e => e.Description.Length > 0).ToList();
        var gone = described[0];
        var kept = described.Skip(1).ToList();
        // A button another screen of the manual already explains, shown on a picture no manual screen matches.
        var ignore = new SettingsService(new DataContextFactory(new AppPaths(_root))).OcrIgnore();
        var borrowed = screens.Where(s => s != auto).SelectMany(s => s.Block.Elements)
            .First(e => e.Description.Length > 0 && !ScreenText.IsIgnored(e.Label, ignore)
                        && screens.SelectMany(s => s.Block.Elements).Where(o => o.Label == e.Label).All(o => o.Description == e.Description));
        var shown = auto.Block.Elements.Where(e => e != gone).Select(e => e.Label);
        var replacement = new ScreenUpload("自動畫面（新）", "new-auto.png", Capture("自動畫面", shown.Append("溫度監控")));
        var extra = new ScreenUpload("溫度畫面", "temperature.png", Capture("溫度畫面", [borrowed.Label, "溫度設定XYZ"]));
        // Same name, texts too different to match: the name alone pairs it (an old manual lists few buttons per screen).
        var renamed = screens.First(s => s != auto && s.Block.Elements.Count > 0);
        var sameTitle = new ScreenUpload(renamed.Title, "same-title.png", Capture("其他", ["全新按鈕甲", "全新按鈕乙"]));

        var result = _hmi.ReplaceScreens(_manual, [replacement, extra, sameTitle], "tester");

        Assert.Equal([auto.Node, renamed.Node], result.Replaced.Select(r => r.Node));
        var renamedElements = _manuals.LoadNodeContent(renamed.Node)!.Blocks.OfType<ScreenBlock>().Single().Elements;
        Assert.Equal(["全新按鈕甲", "全新按鈕乙"], renamedElements.Where(e => e.Box is not null).Select(e => e.Label));
        Assert.Equal(renamed.Block.Elements.Select(e => e.Label), renamedElements.Where(e => e.Box is null).Select(e => e.Label));
        Assert.All(renamedElements.Where(e => e.Box is null), e => Assert.True(e.NeedsReview));
        Assert.Equal(1 + renamed.Block.Elements.Count, result.RetainedElements);
        var content = _manuals.LoadNodeContent(auto.Node)!;
        Assert.Equal("自動畫面（新）", content.Title);
        var block = content.Blocks.OfType<ScreenBlock>().Single();
        Assert.Equal("new-auto.png", block.Asset);
        var retained = Assert.Single(block.Elements, e => e.Label == gone.Label);
        Assert.Equal(gone.Description, retained.Description);
        Assert.True(retained.NeedsReview);
        Assert.Null(retained.Box);
        Assert.All(kept, k => Assert.Equal(k.Description, block.Elements.Single(e => e.Label == k.Label).Description));
        Assert.Contains(block.Elements, e => e.Label == "溫度監控");
        Assert.All(block.Elements.Where(e => e.Label != gone.Label), e => Assert.NotNull(e.Box));

        var (upload, elements) = Assert.Single(result.Added);
        Assert.Same(extra, upload);
        Assert.Equal(borrowed.Description, elements.Single(e => e.Label == borrowed.Label).Description);
        Assert.Equal(screens.Count - 2, result.Unmatched.Count);
        var chapter = auto.Node.Parent!;
        Assert.Equal(result.Unmatched.Where(s => s.Node.Parent == chapter).Select(s => s.Node).Distinct(),
            result.Stale.Where(s => s.Node.Parent == chapter).Select(s => s.Node));
        Assert.DoesNotContain(result.Stale, s => s.Node == auto.Node || s.Node == renamed.Node);
    }

    [Theory]
    [InlineData(@"C:\hmi\03 手動畫面二.png", "手動畫面二")]
    [InlineData(@"C:\hmi\12-參數畫面.jpg", "參數畫面")]
    [InlineData(@"C:\hmi\自動畫面.png", "自動畫面")]
    [InlineData(@"C:\hmi\2024.png", "2024")]
    public void Uploaded_screen_titles_drop_the_ordering_number(string path, string title) =>
        Assert.Equal(title, ManualStudio.Desktop.ViewModels.WorkbenchViewModel.ScreenTitle(path));

    [Fact]
    public void New_screens_become_machine_modules_next_to_the_other_screens()
    {
        var parent = _hmi.Screens(_manual).GroupBy(s => s.Node.Parent).OrderByDescending(g => g.Count()).First().Key;
        var count = parent!.Children.Count;

        var node = _hmi.CreateScreen(_manual, Capture("溫度畫面", ["JOG+", "溫度設定", "SAA"]), " 溫度畫面 ", "tester");

        Assert.Same(parent, node.Parent);
        Assert.Equal(count + 1, parent.Children.Count);
        var content = _manuals.LoadNodeContent(node)!;
        Assert.Equal(("溫度畫面", ModuleType.Screen, ModuleScope.Machine), (content.Title, content.Module.Type, content.Module.Scope));
        var block = content.Blocks.OfType<ScreenBlock>().Single();
        Assert.Equal(["JOG+", "溫度設定"], block.Elements.Select(e => e.Label));
        Assert.NotEmpty(block.Elements[0].Description);
        Assert.True(_assets.Exists(block.Asset));
        Assert.Contains(_manuals.Load(_manual.Id)!.Nodes, n => n.ModuleId == content.Module.Id);
    }

    [Fact]
    public void Text_table_fills_only_empty_hmi_texts()
    {
        var auto = _hmi.Screens(_manual).Single(s => s.Title == "自動畫面");
        var labels = auto.Block.Elements.Select(e => e.Label).Distinct().Take(3).ToList();
        var jog = _labels.List().First(e => e.Label == "JOG+");
        var table = new HmiTextTable(
            [.. labels.Select(l => new HmiText(l, "简" + l, "EN " + l)), new HmiText("JOG+", null, "JOG FWD"), new HmiText("用不到", null, "Unused")],
            0, 1, 2, false);

        var result = _hmi.ApplyTextTable(_manual, table, "tester");

        // The same texts appear on several screens of the sample manual.
        Assert.True(result.Elements >= 3, $"{result.Elements} elements");
        Assert.True(result.Modules >= 1);
        Assert.Equal(1, result.Unused);
        var elements = _manuals.LoadNodeContent(auto.Node)!.Blocks.OfType<ScreenBlock>().Single().Elements;
        Assert.Equal(labels.Select(l => "EN " + l), elements.Take(3).Select(e => e.LabelEn));
        Assert.Equal(labels.Select(l => "简" + l), elements.Take(3).Select(e => e.LabelZhCn));
        Assert.Equal(jog.LabelEn ?? "JOG FWD", _labels.List().First(e => e.Label == "JOG+").LabelEn);

        // A second run changes nothing.
        Assert.Equal(0, _hmi.ApplyTextTable(_manual, table, "tester").Elements);
    }

    [Fact]
    public void Capture_settings_round_trip()
    {
        Assert.Equal(1200, _hmi.Settings().DelayMilliseconds);
        Assert.Null(_hmi.Settings().Area);
        _hmi.SaveSettings(_hmi.Settings() with { Area = new PixelBox(8, 30, 800, 480), ClickMode = ClickMode.Message, Keywords = ["畫面"], DelayMilliseconds = 500 });
        var settings = _hmi.Settings();
        Assert.Equal(new PixelBox(8, 30, 800, 480), settings.Area);
        Assert.Equal(ClickMode.Message, settings.ClickMode);
        Assert.Equal(["畫面"], settings.Keywords);
        Assert.Equal(500, settings.DelayMilliseconds);
        Assert.Equal(new PixelBox(1, 2, 3, 4), PixelBoxText.Parse("1, 2, 3×4"));
        Assert.Null(PixelBoxText.Parse("1,2,0,4"));
    }
}

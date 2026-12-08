using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Language;
using ManualStudio.Ocr;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Capture;

/// <summary>Where screenshots come from and where clicks go: the simulator window, or a fake HMI in tests.</summary>
public interface IScreenSource
{
    /// <summary>The HMI display as PNG.</summary>
    Task<byte[]> CaptureAsync(CancellationToken cancellationToken = default);

    /// <summary>Clicks at a pixel of the HMI display (same coordinates as the capture).</summary>
    Task ClickAsync(int x, int y, CancellationToken cancellationToken = default);
}

/// <summary>A window (or a region of it, when the simulator shows a frame or toolbar around the HMI display).</summary>
public sealed class WindowScreenSource(nint handle, PixelBox? area, ClickMode clickMode) : IScreenSource
{
    public Task<byte[]> CaptureAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var image = WindowCapture.Capture(handle);
        return area is { } box ? Images.Crop(image, box) : image;
    }, cancellationToken);

    public Task ClickAsync(int x, int y, CancellationToken cancellationToken = default) => Task.Run(() =>
        WindowCapture.Click(handle, x + (area?.X ?? 0), y + (area?.Y ?? 0), clickMode), cancellationToken);
}

/// <summary>One distinct HMI screen found while capturing.</summary>
public sealed class CapturedScreen
{
    public required int Number { get; init; }
    public required byte[] Image { get; init; }
    public required ImageSignature Signature { get; init; }
    public required IReadOnlyList<OcrText> Texts { get; init; }
    public string Title { get; set; } = "";

    /// <summary>Where the picture came from: a navigation text that was clicked, or a file name.</summary>
    public string? Origin { get; set; }

    public int Width => Signature.Width;
    public int Height => Signature.Height;
}

/// <summary>Clicking <see cref="Text"/> on screen <see cref="From"/> showed screen <see cref="To"/>.</summary>
public sealed record CrawlEdge(int From, string Text, PixelBox Box, int To);

public sealed record CrawlResult(IReadOnlyList<CapturedScreen> Screens, IReadOnlyList<CrawlEdge> Edges, int Clicks, IReadOnlyList<string> Notes);

public sealed record CrawlProgress(int Screens, int Clicks, string Message);

public sealed class CrawlOptions
{
    public int MaxScreens { get; init; } = 40;
    public int MaxClicks { get; init; } = 300;

    /// <summary>Time for the HMI to draw the next screen after a click.</summary>
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromMilliseconds(1200);

    /// <summary>Signature difference below which two captures are the same screen.</summary>
    public double SameScreen { get; init; } = 0.12;

    /// <summary>Which recognized texts are screen-change buttons and may be clicked.</summary>
    public Func<OcrText, bool> IsNavigation { get; init; } = _ => false;
}

/// <summary>
/// Captures HMI screens from a source. <see cref="CrawlAsync"/> explores the screens by clicking only navigation texts
/// found by OCR, like a person paging through the simulator: every click is recorded, so known screens can be reached
/// again to try their remaining buttons.
/// </summary>
/// <param name="source">Null when pictures come from files only (<see cref="IdentifyAsync"/>).</param>
public sealed class HmiCrawler(IScreenSource? source, IOcrEngine ocr, string workFolder)
{
    private static readonly ILogger Log = AppLog.For("Capture");
    private readonly List<CapturedScreen> _screens = [];

    private IScreenSource Source => source ?? throw new InvalidOperationException("没有选择要截取的窗口。");

    public IReadOnlyList<CapturedScreen> Screens => _screens;

    /// <summary>Starts from screens captured earlier, so they are recognized instead of added again.</summary>
    public void AddKnown(IEnumerable<CapturedScreen> screens) => _screens.AddRange(screens.Where(s => !_screens.Contains(s)));

    /// <summary>Captures what the HMI shows now; returns the known screen if it is one, otherwise a new one.</summary>
    public async Task<(CapturedScreen Screen, bool IsNew)> CaptureAsync(double sameScreen = 0.12, CancellationToken cancellationToken = default)
    {
        var image = await Source.CaptureAsync(cancellationToken);
        return await IdentifyAsync(image, sameScreen, cancellationToken);
    }

    /// <summary>Recognizes a picture as a known screen or adds it (with OCR) as a new one.</summary>
    public async Task<(CapturedScreen Screen, bool IsNew)> IdentifyAsync(byte[] image, double sameScreen = 0.12, CancellationToken cancellationToken = default)
    {
        var signature = ImageSignature.Of(image);
        var nearest = _screens.Count == 0 ? default
            : _screens.Select(s => (Screen: s, Difference: s.Signature.DifferenceTo(signature))).MinBy(x => x.Difference);
        if (nearest.Screen is not null && nearest.Difference <= sameScreen)
        {
            Log.LogInformation("截图 {Width}×{Height}：与「{Title}」差异 {Difference:F3} ≤ {Threshold}，是同一画面",
                signature.Width, signature.Height, nearest.Screen.Title, nearest.Difference, sameScreen);
            return (nearest.Screen, false);
        }

        var texts = await RecognizeAsync(image, cancellationToken);
        // Borderline pictures (a lamp or popup changed a larger area) with the same texts are still the same screen.
        if (nearest.Screen is not null && nearest.Difference <= sameScreen * 2.5)
        {
            var similarity = ScreenMatching.TextSimilarity(ScreenMatching.Labels(texts), ScreenMatching.Labels(nearest.Screen.Texts));
            if (similarity >= 0.9)
            {
                Log.LogInformation("截图：与「{Title}」差异 {Difference:F3}，但文字相同（{Similarity:F2}），是同一画面", nearest.Screen.Title, nearest.Difference, similarity);
                return (nearest.Screen, false);
            }
        }

        var screen = new CapturedScreen
        {
            Number = _screens.Count == 0 ? 1 : _screens.Max(s => s.Number) + 1,
            Image = image,
            Signature = signature,
            Texts = texts,
        };
        screen.Title = $"畫面 {screen.Number}";
        _screens.Add(screen);
        Log.LogInformation("新画面 {Number}：{Width}×{Height}，{Texts} 处文字，最接近的已知画面「{Nearest}」差异 {Difference:F3}",
            screen.Number, signature.Width, signature.Height, texts.Count, nearest.Screen?.Title ?? "（无）", nearest.Screen is null ? 1 : nearest.Difference);
        return (screen, true);
    }

    private async Task<IReadOnlyList<OcrText>> RecognizeAsync(byte[] image, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(workFolder);
        var path = Path.Combine(workFolder, $"{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(path, image, cancellationToken);
        try
        {
            return await ocr.RecognizeAsync(path, cancellationToken);
        }
        finally
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public async Task<CrawlResult> CrawlAsync(CrawlOptions options, IProgress<CrawlProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var edges = new List<CrawlEdge>();
        var unreliable = new HashSet<CrawlEdge>();
        var tried = new Dictionary<int, HashSet<string>>();
        var notes = new List<string>();
        var clicks = 0;

        Log.LogInformation("开始遍历：最多 {MaxScreens} 个画面、{MaxClicks} 次点击，每次等待 {Delay} ms，相同画面阈值 {Threshold}",
            options.MaxScreens, options.MaxClicks, (long)options.SettleDelay.TotalMilliseconds, options.SameScreen);
        var (current, _) = await CaptureAsync(options.SameScreen, cancellationToken);
        LogNavigation(current, options);
        progress?.Report(new CrawlProgress(_screens.Count, clicks, $"起始画面：{current.Title}"));

        IReadOnlyList<OcrText> Untried(CapturedScreen screen) =>
            Navigation(screen, options).Where(t => !tried.GetValueOrDefault(screen.Number, []).Contains(Key(t))).ToList();

        async Task<CapturedScreen> ClickAsync(string text, PixelBox box)
        {
            var from = current.Title;
            await Source.ClickAsync(box.X + box.Width / 2, box.Y + box.Height / 2, cancellationToken);
            clicks++;
            await Task.Delay(options.SettleDelay, cancellationToken);
            var (next, isNew) = await CaptureAsync(options.SameScreen, cancellationToken);
            Log.LogInformation("第 {Click} 次点击：在「{From}」点「{Text}」({X},{Y}) → {Result}「{To}」", clicks, from, text,
                box.X + box.Width / 2, box.Y + box.Height / 2, isNew ? "新画面" : "已知画面", next.Title);
            if (isNew)
            {
                next.Origin = text;
                LogNavigation(next, options);
            }
            progress?.Report(new CrawlProgress(_screens.Count, clicks, isNew ? $"新画面：{text}" : $"「{text}」→ {next.Title}"));
            return next;
        }

        while (clicks < options.MaxClicks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_screens.Count >= options.MaxScreens)
            {
                notes.Add($"已达到画面数上限 {options.MaxScreens}，停止遍历。");
                break;
            }

            if (Untried(current) is [var target, ..])
            {
                tried.TryAdd(current.Number, []);
                tried[current.Number].Add(Key(target));
                var next = await ClickAsync(target.Text, target.Box);
                edges.Add(new CrawlEdge(current.Number, target.Text.Trim(), target.Box, next.Number));
                current = next;
                continue;
            }

            // Go back to the nearest known screen that still has buttons to try.
            var path = ShortestPath(current.Number, edges.Except(unreliable).ToList(),
                number => _screens.FirstOrDefault(s => s.Number == number) is { } screen && Untried(screen).Count > 0);
            if (path is null)
                break;
            foreach (var edge in path)
            {
                if (clicks >= options.MaxClicks)
                    break;
                var arrived = await ClickAsync(edge.Text, edge.Box);
                if (arrived.Number != edge.To)
                {
                    Log.LogWarning("按记录点「{Text}」应到画面 {Expected}，实际到了「{Actual}」，以后不再走这条路线", edge.Text, edge.To, arrived.Title);
                    // The button does something else in this state (or the click missed): stop relying on it.
                    unreliable.Add(edge);
                    edges.Add(edge with { To = arrived.Number });
                    current = arrived;
                    break;
                }
                current = arrived;
            }
        }
        if (clicks >= options.MaxClicks)
            notes.Add($"已达到点击次数上限 {options.MaxClicks}，可能还有画面没有找到。");

        NameScreens(edges);
        Log.LogInformation("遍历结束：{Screens} 个画面（{Titles}），点击 {Clicks} 次。{Notes}", _screens.Count,
            string.Join("、", _screens.Select(s => s.Title)), clicks, string.Join(" ", notes));
        return new CrawlResult(_screens, edges, clicks, notes);
    }

    /// <summary>What the explorer may click on a screen, and what it saw but will not click: the first thing to check when screens are missed.</summary>
    private static void LogNavigation(CapturedScreen screen, CrawlOptions options)
    {
        var navigation = Navigation(screen, options).Select(t => t.Text.Trim()).ToList();
        var others = screen.Texts.Where(t => !options.IsNavigation(t) && !ScreenText.IsNoise(t)).Select(t => t.Text.Trim()).Distinct().Take(40).ToList();
        Log.LogInformation("画面「{Title}」可点击：{Navigation}；不点击：{Others}", screen.Title,
            navigation.Count == 0 ? "（无）" : string.Join("、", navigation), string.Join("、", others));
    }

    private static string Key(OcrText text) => $"{TextMatching.Normalize(text.Text)}@{text.Box.X / 20},{text.Box.Y / 20}";

    private static IEnumerable<OcrText> Navigation(CapturedScreen screen, CrawlOptions options)
    {
        var seen = new HashSet<string>();
        return ScreenText.ReadingOrder(screen.Texts.Where(options.IsNavigation)).Where(t => seen.Add(Key(t)));
    }

    /// <summary>Breadth-first search over recorded clicks to the nearest screen that satisfies <paramref name="goal"/>.</summary>
    private static List<CrawlEdge>? ShortestPath(int start, IReadOnlyList<CrawlEdge> edges, Func<int, bool> goal)
    {
        var previous = new Dictionary<int, CrawlEdge?> { [start] = null };
        var queue = new Queue<int>([start]);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node != start && goal(node))
            {
                var path = new List<CrawlEdge>();
                for (var edge = previous[node]; edge is not null; edge = previous[edge.From])
                    path.Insert(0, edge);
                return path;
            }
            foreach (var edge in edges.Where(e => e.From == node && e.To != node && !previous.ContainsKey(e.To)))
            {
                previous[edge.To] = edge;
                queue.Enqueue(edge.To);
            }
        }
        return null;
    }

    /// <summary>Names each screen after the button that most often leads to it (e.g. 手動畫面).</summary>
    private void NameScreens(IReadOnlyList<CrawlEdge> edges)
    {
        foreach (var screen in _screens.Where(s => s.Title == $"畫面 {s.Number}"))
        {
            var name = edges.Where(e => e.To == screen.Number && e.From != screen.Number)
                .GroupBy(e => e.Text)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault() ?? screen.Origin;
            if (!string.IsNullOrWhiteSpace(name))
                screen.Title = name;
        }
    }
}

/// <summary>Which texts may be clicked while exploring: screen-change buttons only, never machine operations.</summary>
public static class NavigationRules
{
    public static IReadOnlyList<string> DefaultKeywords { get; } =
        ["畫面", "画面", "頁", "页", "選單", "菜单", "目錄", "目录", "MENU", "PAGE", "SCREEN", "返回", "BACK", "NEXT", "PREV"];

    public static IReadOnlyList<string> DefaultBlocked { get; } =
        ["English", "中文", "繁體", "繁体", "簡體", "简体", "語言", "语言", "LANGUAGE", "啟動", "启动", "運轉", "运转", "停止", "START", "STOP",
         "RESET", "復歸", "复归", "清除", "歸零", "归零", "強制", "强制", "刪除", "删除", "ON", "OFF"];

    private static readonly string[] ScreenWords = ["畫面", "画面", "頁", "页"];
    // Destructive actions must never be clicked even if their caption ends with "畫面"/"頁" (e.g. "刪除頁面", "清除畫面").
    private static readonly string[] AlwaysBlockedWords = ["刪除", "删除", "清除", "強制", "强制", "歸零", "归零"];

    /// <param name="isLibraryNavigation">Whether the label library knows the text as a screen-change button.</param>
    public static Func<OcrText, bool> Create(IReadOnlyCollection<string> keywords, IReadOnlyCollection<string> blocked, Func<string, bool> isLibraryNavigation)
    {
        return text =>
        {
            if (ScreenText.IsNoise(text))
                return false;
            var value = text.Text.Trim();
            bool Has(string word) => value.Contains(word, StringComparison.OrdinalIgnoreCase);
            if (AlwaysBlockedWords.Any(Has))
                return false;
            var namesScreen = ScreenWords.Any(w => value.EndsWith(w, StringComparison.Ordinal)
                || value.Length > w.Length && value[..^1].EndsWith(w, StringComparison.Ordinal));
            if (!namesScreen && blocked.Any(b => b.Length <= 3 && b.All(char.IsAsciiLetter)
                    ? value.Equals(b, StringComparison.OrdinalIgnoreCase) || value.Split(' ', '-', '_').Any(p => p.Equals(b, StringComparison.OrdinalIgnoreCase))
                    : Has(b)))
                return false;
            return namesScreen || keywords.Any(Has) || isLibraryNavigation(value);
        };
    }
}

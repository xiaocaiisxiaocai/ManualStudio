using System.Globalization;
using ManualStudio.Assembly;
using ManualStudio.Capture;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Import;
using ManualStudio.Language;
using ManualStudio.Ocr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data.Services;

public static class HmiSettingKeys
{
    public const string Area = "hmi.area";
    public const string ClickMode = "hmi.clickMode";
    public const string Keywords = "hmi.keywords";
    public const string Blocked = "hmi.blocked";
    public const string Delay = "hmi.delay";
    public const string MaxScreens = "hmi.maxScreens";
}

/// <summary>How screens are captured from the simulator and which texts the explorer may click.</summary>
public sealed record CaptureSettings(
    PixelBox? Area,
    ClickMode ClickMode,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Blocked,
    int DelayMilliseconds,
    int MaxScreens);

public sealed record ScreenUpdateResult(int Located, int NotFound, int NewTexts);

public sealed record TextTableResult(int Labels, int Elements, int Modules, int Unused);

/// <summary>An HMI screenshot the user uploaded: its title (from the file name), the stored picture and what OCR read.</summary>
public sealed record ScreenUpload(string Title, string Asset, CapturedScreen Capture);

/// <summary>
/// What <see cref="HmiService.ReplaceScreens"/> did: manual screens replaced by an upload, uploads that are new screens
/// (with their proposed elements), manual screens no upload matched, and old buttons retained for review because OCR
/// could not locate them on the new picture.
/// </summary>
public sealed record ScreenUploadResult(
    IReadOnlyList<ExistingScreen> Replaced,
    IReadOnlyList<(ScreenUpload Upload, IReadOnlyList<ScreenElement> Elements)> Added,
    IReadOnlyList<ExistingScreen> Unmatched,
    int RetainedElements)
{
    /// <summary>
    /// What the user may want to remove after the upload: the unmatched screens and the plain-picture sections named like a
    /// screen (an old manual's screenshot without an element table is imported as a picture), in the chapters where
    /// screens were just replaced. Empty when nothing was replaced, so adding one screen never asks.
    /// </summary>
    public IReadOnlyList<(ManualNode Node, string Title)> Stale { get; init; } = [];
}

/// <summary>
/// HMI screens of a manual against screens captured from the simulator or the HMI's own screenshots: comparison,
/// replacing screenshots (elements are located again), new screen modules, and multilingual text tables.
/// </summary>
public sealed class HmiService(DataContextFactory factory, SettingsService settings, ManualService manuals, LabelService labels, AssetStore assets)
{
    private static readonly ILogger Log = AppLog.For("Capture");

    public CaptureSettings Settings() => new(
        PixelBoxText.Parse(settings.Get(HmiSettingKeys.Area)),
        settings.Get(HmiSettingKeys.ClickMode) == nameof(ClickMode.Message) ? ClickMode.Message : ClickMode.Mouse,
        List(HmiSettingKeys.Keywords) ?? NavigationRules.DefaultKeywords,
        List(HmiSettingKeys.Blocked) ?? NavigationRules.DefaultBlocked,
        int.TryParse(settings.Get(HmiSettingKeys.Delay), out var delay) && delay >= 100 ? delay : 1200,
        int.TryParse(settings.Get(HmiSettingKeys.MaxScreens), out var max) && max > 0 ? max : 40);

    public void SaveSettings(CaptureSettings value)
    {
        settings.Set(HmiSettingKeys.Area, value.Area is { } area ? PixelBoxText.Format(area) : null);
        settings.Set(HmiSettingKeys.ClickMode, value.ClickMode.ToString());
        settings.Set(HmiSettingKeys.Keywords, string.Join('\n', value.Keywords));
        settings.Set(HmiSettingKeys.Blocked, string.Join('\n', value.Blocked));
        settings.Set(HmiSettingKeys.Delay, value.DelayMilliseconds.ToString(CultureInfo.InvariantCulture));
        settings.Set(HmiSettingKeys.MaxScreens, value.MaxScreens.ToString(CultureInfo.InvariantCulture));
    }

    private IReadOnlyList<string>? List(string key) =>
        settings.Get(key) is { } text ? text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;

    /// <summary>The explorer's click filter: keywords, blocked words and label-library entries of kind 画面切换.</summary>
    public Func<OcrText, bool> NavigationFilter(Manual manual, CaptureSettings capture)
    {
        var matcher = labels.Matcher();
        var lineage = Lineage(manual.MachineId);
        return NavigationRules.Create(capture.Keywords, capture.Blocked,
            text => matcher.Suggest(text, null, lineage) is { Kind: ElementKind.Navigation, Source: LabelSource.Library or LabelSource.LibraryFuzzy });
    }

    public IReadOnlyCollection<string> OcrIgnore() => settings.OcrIgnore();

    /// <summary>Every screen block of the manual (a module with several screens yields one entry per screen).</summary>
    public IReadOnlyList<ExistingScreen> Screens(Manual manual)
    {
        var result = new List<ExistingScreen>();
        foreach (var node in ManualTree.Flatten(manual).Where(n => n.ModuleId is not null))
        {
            if (manuals.LoadNodeContent(node) is not { } content)
                continue;
            var screens = content.Blocks.OfType<ScreenBlock>().ToList();
            for (var i = 0; i < screens.Count; i++)
            {
                var title = screens.Count == 1 ? content.Title : $"{content.Title}（{screens[i].Caption ?? (i + 1).ToString(CultureInfo.InvariantCulture)}）";
                result.Add(new ExistingScreen(node, screens[i].Id, title, screens[i]));
            }
        }
        return result;
    }

    public IReadOnlyList<ScreenComparison> Compare(Manual manual, IReadOnlyList<CapturedScreen> captures) =>
        ScreenMatching.Compare(captures, Screens(manual), settings.OcrIgnore());

    /// <summary>
    /// Replaces a manual screen's screenshot with a capture. Elements keep their labels and descriptions and are located on the
    /// new picture; elements no longer shown lose their position, and new texts surface in the completeness check.
    /// Library screens get a machine copy, as with any edit from the workbench.
    /// </summary>
    public ScreenUpdateResult UpdateScreen(Manual manual, ExistingScreen screen, CapturedScreen capture, string? author)
    {
        var content = manuals.LoadNodeContent(screen.Node) ?? throw new InvalidOperationException("画面模块已被删除。");
        var blocks = content.Blocks;
        if (blocks.FirstOrDefault(b => b.Id == screen.BlockId) is not ScreenBlock block)
            throw new InvalidOperationException($"「{screen.Title}」的画面已被修改，请重新比对。");
        var elements = block.Elements.Select(e =>
        {
            var copy = e.Clone();
            copy.Box = null;
            copy.ImageAsset = null;
            return copy;
        }).ToList();
        var merge = ScreenOcrMerger.Merge(elements, capture.Texts, labels.Matcher(), Lineage(manual.MachineId), settings.OcrIgnore());
        block.Elements = merge.Elements.ToList();
        block.Asset = assets.ImportBytes(capture.Image, ".png");
        block.OcrTexts = capture.Texts.ToList();
        manuals.SaveNodeContent(manual, screen.Node, content.Title, blocks, content.Condition, author);
        var result = new ScreenUpdateResult(merge.Located, block.Elements.Count - merge.Located, merge.Candidates.Count(c => !c.Ignored));
        Log.LogInformation("更新画面「{Title}」：截图 {Asset}，{Located} 个元件已定位，{NotFound} 个找不到，{New} 处新文字", screen.Title, block.Asset,
            result.Located, result.NotFound, result.NewTexts);
        return result;
    }

    /// <summary>
    /// Uploaded screenshots against the manual's screens. An upload that matches a manual screen (similar texts, same
    /// title) replaces it, so a manual made from an old machine's manual does not keep the old screen next to the new
    /// one: a button that was already described keeps its description. OCR can miss a button that is still there, so
    /// unlocated old buttons are kept and flagged for a person to confirm or explicitly remove. Uploads without a match come back as new screens with proposed
    /// elements. A button left without a description takes the one the manual uses for that button on its other screens,
    /// when they all agree.
    /// </summary>
    public ScreenUploadResult ReplaceScreens(Manual manual, IReadOnlyList<ScreenUpload> uploads, string? author)
    {
        var existing = Screens(manual);
        var ignore = settings.OcrIgnore();
        var matcher = labels.Matcher();
        var lineage = Lineage(manual.MachineId);
        var known = AgreedDescriptions(existing);
        // The same title pairs first: a manual made from an old machine's manual often lists only a few buttons per
        // screen, too few for the text similarity to reach its threshold, while the screen names stay the same.
        var pairs = new Dictionary<CapturedScreen, ExistingScreen>();
        foreach (var upload in uploads)
        {
            var key = TextMatching.Normalize(upload.Title);
            var same = existing.Where(e => !pairs.ContainsValue(e) && TextMatching.Normalize(e.Title) == key).ToList();
            if (same.Count == 1)
                pairs[upload.Capture] = same[0];
        }
        var comparisons = ScreenMatching.Compare(uploads.Select(u => u.Capture).Where(c => !pairs.ContainsKey(c)).ToList(),
            existing.Where(e => !pairs.ContainsValue(e)).ToList(), ignore);
        foreach (var comparison in comparisons.Where(c => c.Existing is not null))
            pairs[comparison.Capture] = comparison.Existing!;

        List<ScreenElement> Elements(IReadOnlyList<ScreenElement> old, ScreenUpload upload, out int retained)
        {
            var merge = ScreenOcrMerger.Merge(old, upload.Capture.Texts, matcher, lineage, ignore);
            var unlocated = merge.Elements.Where(e => e.Box is null).ToList();
            retained = unlocated.Count;
            foreach (var element in unlocated)
                element.NeedsReview = true;
            var elements = merge.Elements
                .Concat(merge.Candidates.Where(c => !c.Ignored).Select(c =>
                {
                    var element = ScreenOcrMerger.ToElement(c);
                    element.OcrScore = c.Text.Score;
                    element.NeedsReview = c.Text.Score < ElementArt.WarnConfidence;
                    return element;
                }))
                .ToList();
            foreach (var element in elements.Where(e => string.IsNullOrWhiteSpace(e.Description)))
                if (known.TryGetValue(TextMatching.Normalize(element.Label), out var description))
                    element.Description = description;
            return InReadingOrder(elements);
        }

        var replaced = new List<ExistingScreen>();
        var added = new List<(ScreenUpload, IReadOnlyList<ScreenElement>)>();
        var retainedTotal = 0;
        foreach (var upload in uploads)
        {
            if (!pairs.TryGetValue(upload.Capture, out var screen))
            {
                added.Add((upload, Elements([], upload, out _)));
                continue;
            }
            var content = manuals.LoadNodeContent(screen.Node) ?? throw new InvalidOperationException("画面模块已被删除。");
            if (content.Blocks.FirstOrDefault(b => b.Id == screen.BlockId) is not ScreenBlock block)
                throw new InvalidOperationException($"「{screen.Title}」的画面已被修改，请重新上传。");
            var old = block.Elements.Select(e =>
            {
                var copy = e.Clone();
                copy.Box = null;
                copy.ImageAsset = null;
                return copy;
            }).ToList();
            // 「名稱：說明」 lines the old manual kept as plain text next to the picture count as the screen's old buttons.
            var textLines = TextLines(content.Blocks, block, old);
            old.AddRange(textLines.SelectMany(t => t.Elements));
            block.Elements = Elements(old, upload, out var retained);
            // Text that now lives in an element row is not kept twice.
            var kept = block.Elements.Select(e => e.Label).ToHashSet();
            foreach (var line in textLines)
                line.Remove(kept);
            block.Asset = upload.Asset;
            block.OcrTexts = upload.Capture.Texts.ToList();
            // The file name is the user's own name for the screen; a name without Chinese (IMG_0012) keeps the old title.
            var title = upload.Title.Any(TextMatching.IsCjk) ? upload.Title.Trim() : content.Title;
            if (block.Caption == content.Title)
                block.Caption = title;
            manuals.SaveNodeContent(manual, screen.Node, title, content.Blocks, content.Condition, author);
            replaced.Add(screen);
            retainedTotal += retained;
            Log.LogInformation("上传画面替换「{Old}」为「{Title}」：{Elements} 个元件，保留未定位的 {Retained} 个供人工核对", screen.Title, title,
                block.Elements.Count, retained);
        }
        var unmatched = existing.Where(e => !pairs.ContainsValue(e)).ToList();
        return new ScreenUploadResult(replaced, added, unmatched, retainedTotal) { Stale = Stale(replaced, unmatched) };
    }

    private List<(ManualNode Node, string Title)> Stale(IReadOnlyList<ExistingScreen> replaced, IReadOnlyList<ExistingScreen> unmatched)
    {
        var chapters = replaced.Select(s => s.Node.Parent).Where(p => p is not null).ToHashSet();
        var kept = replaced.Select(s => s.Node).ToHashSet();
        var stale = new List<(ManualNode, string)>();
        foreach (var node in chapters.SelectMany(c => c!.Children).Where(n => n.ModuleId is not null && !kept.Contains(n)))
        {
            if (unmatched.FirstOrDefault(s => s.Node == node) is { } screen)
                stale.Add((node, screen.Title));
            else if (manuals.LoadNodeContent(node) is { } content && content.Blocks.Any(b => b is ImageBlock)
                     && !content.Blocks.Any(b => b is ScreenBlock) && (content.Title.Contains("畫面") || content.Title.Contains("画面")))
                stale.Add((node, content.Title));
        }
        return stale;
    }

    /// <summary>Plain text of a screen module made only of 「名稱：說明」 lines, with how to take it out of the module.</summary>
    private sealed record TextLine(IReadOnlyList<ScreenElement> Elements, Action<HashSet<string>> Remove);

    private static List<TextLine> TextLines(List<Block> blocks, ScreenBlock screen, IReadOnlyList<ScreenElement> old)
    {
        var have = old.Select(e => TextMatching.Normalize(e.Label)).ToHashSet();
        var result = new List<TextLine>();

        IReadOnlyList<ScreenElement>? Parse(string text)
        {
            var lines = text.Split(['\n', '\r', '\v'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var elements = new List<ScreenElement>();
            var seen = new HashSet<string>(have);
            foreach (var line in lines)
            {
                if (StructureBuilder.ElementLineOf(line) is not { } pair || pair.Label.Length > 12 || !seen.Add(TextMatching.Normalize(pair.Label)))
                    return null;
                elements.Add(new ScreenElement { Label = pair.Label, Description = pair.Description, Kind = StructureBuilder.KindOf(pair.Description) });
            }
            if (elements.Count == 0)
                return null;
            have.UnionWith(seen);
            return elements;
        }

        // Descriptions moved into element rows leave the text, including unlocated buttons retained for review.
        string? Remaining(string text, IReadOnlyList<ScreenElement> elements, HashSet<string> kept)
        {
            var lines = text.Split(['\n', '\r', '\v'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var left = lines.Where(l => !kept.Contains(StructureBuilder.ElementLineOf(l)!.Value.Label)).ToList();
            return left.Count == 0 ? null : string.Join("\n", left);
        }

        foreach (var paragraph in blocks.OfType<ParagraphBlock>().ToList())
            if (Parse(paragraph.Text) is { } elements)
                result.Add(new TextLine(elements, kept =>
                {
                    if (Remaining(paragraph.Text, elements, kept) is { } left)
                        paragraph.Text = left;
                    else
                        blocks.Remove(paragraph);
                }));
        if (screen.Caption is { } caption && Parse(caption) is { } fromCaption)
            result.Add(new TextLine(fromCaption, kept => screen.Caption = Remaining(caption, fromCaption, kept)));
        return result;
    }

    /// <summary>Label → description, for labels every described element of the manual explains the same way.</summary>
    private static Dictionary<string, string> AgreedDescriptions(IReadOnlyList<ExistingScreen> screens) =>
        screens.SelectMany(s => s.Block.Elements)
            .Where(e => !string.IsNullOrWhiteSpace(e.Description) && !string.IsNullOrWhiteSpace(e.Label))
            .GroupBy(e => TextMatching.Normalize(e.Label))
            .Where(g => g.Select(e => e.Description.Trim()).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Description.Trim());

    /// <summary>Located elements follow the new picture; unlocated old elements follow in their previous order for review.</summary>
    private static List<ScreenElement> InReadingOrder(List<ScreenElement> elements)
    {
        var rows = new List<List<ScreenElement>>();
        foreach (var element in elements.Where(e => e.Box is not null).OrderBy(e => e.Box!.Value.CenterY))
        {
            var row = rows.LastOrDefault();
            var first = row?[0].Box!.Value;
            if (first is { } box && Math.Abs(box.CenterY - element.Box!.Value.CenterY) <= Math.Max(8, box.Height / 2))
                row!.Add(element);
            else
                rows.Add([element]);
        }
        return rows.SelectMany(r => r.OrderBy(e => e.Box!.Value.X))
            .Concat(elements.Where(e => e.Box is null)).ToList();
    }

    /// <summary>
    /// Recognized texts → elements, with what the manual needs next: the OCR score per element, a review flag for
    /// low-confidence labels (never silently treated as verified), and a cropped illustration per element. Crops are
    /// content-addressed, so re-importing the same screen adds no duplicate assets.
    /// </summary>
    public List<ScreenElement> ProposeElements(int machineId, CapturedScreen capture)
    {
        var merge = ScreenOcrMerger.Merge([], capture.Texts, labels.Matcher(), Lineage(machineId), settings.OcrIgnore());
        var accepted = merge.Candidates.Where(c => !c.Ignored).ToList();
        var elements = new List<ScreenElement>(accepted.Count);
        foreach (var candidate in accepted)
        {
            var element = ScreenOcrMerger.ToElement(candidate);
            element.OcrScore = candidate.Text.Score;
            element.NeedsReview = candidate.Text.Score < ElementArt.LowConfidence;
            element.ImageAsset = Illustrate(capture, element);
            elements.Add(element);
        }
        return elements;
    }

    /// <summary>
    /// Element crop for the manual. Low-confidence labels and boxes outside the picture get no illustration instead of a
    /// misleading image.
    /// </summary>
    private string? Illustrate(CapturedScreen capture, ScreenElement element)
    {
        if (element.NeedsReview || element.Box is not { } box) return null;
        if (ElementArt.CropArea(box, capture.Width, capture.Height) is not { } area) return null;
        try
        {
            return assets.ImportBytes(Images.Crop(capture.Image, area), ".png");
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            Log.LogWarning(ex, "元件插图生成失败：{Label}", element.Label);
            return null;
        }
    }

    /// <summary>
    /// Adds a captured screen as a new machine screen module, in the chapter that holds most of the manual's screens.
    /// Recognized texts become elements with descriptions from the label library.
    /// </summary>
    public ManualNode CreateScreen(Manual manual, CapturedScreen capture, string title, string? author,
        IReadOnlyList<ScreenElement>? elements = null)
    {
        var parent = Screens(manual).GroupBy(s => s.Node.Parent).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var block = new ScreenBlock
        {
            Asset = assets.ImportBytes(capture.Image, ".png"),
            Elements = elements is { Count: > 0 }
                ? elements.Select(e => e.Clone()).ToList()
                : ProposeElements(manual.MachineId, capture),
            OcrTexts = capture.Texts.ToList(),
        };
        // Create the module with its content at once, so the history does not start with an empty placeholder version.
        var node = manuals.AddNewModule(manual, parent, null, ModuleType.Screen, title.Trim(), author, [block]);
        Log.LogInformation("新增画面模块「{Title}」：{Elements} 个元件", title.Trim(), block.Elements.Count);
        return node;
    }

    /// <summary>
    /// Fills English and Simplified Chinese HMI texts from a text table: the label library's English texts and, when a manual is
    /// given, the elements of its screens. Only empty fields are filled; nothing typed by a person is overwritten.
    /// </summary>
    public TextTableResult ApplyTextTable(Manual? manual, HmiTextTable table, string? author)
    {
        var byText = new Dictionary<string, HmiText>();
        foreach (var text in table.Texts)
            byText.TryAdd(TextMatching.Normalize(text.ZhTw), text);
        var used = new HashSet<HmiText>();
        HmiText? Find(string label)
        {
            var text = byText.GetValueOrDefault(TextMatching.Normalize(label));
            if (text is not null)
                used.Add(text);
            return text;
        }

        var labelCount = 0;
        foreach (var entry in labels.List())
        {
            var text = new[] { entry.Label }.Concat(entry.Aliases).Select(Find).FirstOrDefault(t => t is not null);
            if (text?.En is not { } english || !string.IsNullOrWhiteSpace(entry.LabelEn))
                continue;
            entry.LabelEn = english;
            labels.Save(entry, author);
            labelCount++;
        }

        int elementCount = 0, moduleCount = 0;
        if (manual is not null)
        {
            foreach (var node in Screens(manual).Select(s => s.Node).Distinct().ToList())
            {
                var content = manuals.LoadNodeContent(node)!;
                var changed = false;
                foreach (var element in content.Blocks.OfType<ScreenBlock>().SelectMany(b => b.Elements))
                {
                    if (Find(element.Label) is not { } text)
                        continue;
                    var updated = false;
                    if (string.IsNullOrWhiteSpace(element.LabelEn) && text.En is { } english)
                    {
                        element.LabelEn = english;
                        updated = true;
                    }
                    if (string.IsNullOrWhiteSpace(element.LabelZhCn) && text.ZhCn is { } simplified && simplified != element.Label)
                    {
                        element.LabelZhCn = simplified;
                        updated = true;
                    }
                    if (updated)
                    {
                        elementCount++;
                        changed = true;
                    }
                }
                if (!changed)
                    continue;
                manuals.SaveNodeContent(manual, node, content.Title, content.Blocks, content.Condition, author);
                moduleCount++;
            }
        }
        Log.LogInformation("导入文字表：{Texts} 条（繁中列 {ZhTw}，简中列 {ZhCn}，英文列 {En}），释义库 {Labels} 条，元件 {Elements} 个，模块 {Modules} 个，未用 {Unused} 条",
            table.Texts.Count, table.ZhTwColumn, table.ZhCnColumn, table.EnColumn, labelCount, elementCount, moduleCount, table.Texts.Count - used.Count);
        return new TextTableResult(labelCount, elementCount, moduleCount, table.Texts.Count - used.Count);
    }

    /// <summary>One element waiting for a person: where it lives and why it was flagged.</summary>
    public sealed record ReviewQueueItem(string ModuleTitle, string Label, string Description, string Reason, double? Score);

    /// <summary>
    /// Screen elements flagged for review across every machine: the work queue behind the「待确认」page. Read-only on
    /// purpose — confirming a text is an edit, and edits belong to the editor where the screen is visible.
    /// </summary>
    public IReadOnlyList<ReviewQueueItem> ReviewQueue()
    {
        using var db = factory.Create();
        var items = new List<ReviewQueueItem>();
        foreach (var module in db.Modules.AsNoTracking()
                     .Where(m => m.Type == ModuleType.Screen)
                     .OrderBy(m => m.Title).ThenBy(m => m.Key))
        {
            foreach (var block in module.Blocks.OfType<ScreenBlock>())
            foreach (var element in block.Elements.Where(e => e.NeedsReview))
                items.Add(new ReviewQueueItem(module.Title, element.Label, element.Description,
                    element.OcrScore is { } score && score < ElementArt.LowConfidence ? "OCR 低置信" : "AI 草稿",
                    element.OcrScore));
        }
        return items;
    }

    private MachineLineage Lineage(int machineId)
    {
        using var db = factory.Create();
        return DataHelpers.LoadLineage(db, machineId);
    }
}

/// <summary>"x,y,width,height" text form of a screen area, as stored in settings.</summary>
public static class PixelBoxText
{
    public static string Format(PixelBox box) => $"{box.X},{box.Y},{box.Width},{box.Height}";

    public static PixelBox? Parse(string? text)
    {
        var parts = (text ?? "").Split([',', '，', ' ', '×', 'x'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 4 && parts.All(p => int.TryParse(p, out _))
            && int.Parse(parts[2], CultureInfo.InvariantCulture) > 0 && int.Parse(parts[3], CultureInfo.InvariantCulture) > 0
            ? new PixelBox(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture),
                int.Parse(parts[2], CultureInfo.InvariantCulture), int.Parse(parts[3], CultureInfo.InvariantCulture))
            : null;
    }
}

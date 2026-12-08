using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;

namespace ManualStudio.Assembly;

/// <summary>
/// Resolves a manual into its final reading form and collects completeness issues on the way:
/// missing modules, unfilled variables, 【待確認】 content, empty sections, outdated pinned references.
/// </summary>
public sealed class ManualRenderer(IModuleSource source)
{
    public RenderResult Render(Manual manual, MachineLineage lineage, RenderOptions? options = null)
    {
        options ??= new RenderOptions();
        var issues = new List<Issue>();
        var variables = BuildVariables(manual, lineage, options);
        var shown = variables;
        shown[VariableCatalog.ManualTitle] = InlineText.Resolve(shown[VariableCatalog.ManualTitle],
            key => key == VariableCatalog.ManualTitle ? null : shown.GetValueOrDefault(key));

        if (string.IsNullOrWhiteSpace(manual.ManualNo))
            issues.Add(new Issue(IssueSeverity.Warning, "manual.no-number", "手冊尚未填寫手冊編號。"));

        var context = new Context(lineage, shown, options, issues);
        var missingTitle = new List<string>();
        var title = InlineText.Resolve(manual.Title, Lookup(shown), missingTitle);
        CheckHeading(manual.Title, title, missingTitle, null, issues);
        var sections = RenderLevel(manual.Roots, null, 1, numbered: true, context);

        var rendered = new RenderedManual
        {
            Title = title,
            ManualNo = manual.ManualNo,
            Version = manual.Version,
            MachineCode = lineage.Machine.Code,
            MachineName = shown.GetValueOrDefault(VariableCatalog.MachineName, lineage.Machine.Name),
            Date = options.Date,
            Variables = shown,
            Sections = sections,
        };
        return new RenderResult(rendered, issues);
    }

    /// <summary>Builtin values first, then machine values (nearest machine wins), then company settings.</summary>
    public static Dictionary<string, string> BuildVariables(Manual manual, MachineLineage lineage, RenderOptions options)
    {
        var variables = new Dictionary<string, string>(options.GlobalVariables.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)));
        foreach (var (key, value) in lineage.MergedVariables())
            variables[key] = value;

        var machine = lineage.Machine;
        variables[VariableCatalog.Model] = machine.Code;
        variables[VariableCatalog.MachineName] = machine.Name;
        var series = lineage.Chain.Select(m => m.Series?.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        if (series is not null)
            variables[VariableCatalog.Series] = series;
        if (!string.IsNullOrWhiteSpace(manual.ManualNo))
            variables[VariableCatalog.ManualNo] = manual.ManualNo;
        variables[VariableCatalog.ManualVersion] = manual.Version;
        variables[VariableCatalog.ManualTitle] = manual.Title;
        variables[VariableCatalog.Date] = options.Date.ToString("yyyy-MM-dd");
        return variables;
    }

    private static Func<string, string?> Lookup(IReadOnlyDictionary<string, string> variables) =>
        key => variables.TryGetValue(key, out var value) ? value : null;

    private sealed record Context(
        MachineLineage Lineage,
        IReadOnlyDictionary<string, string> Variables,
        RenderOptions Options,
        List<Issue> Issues);

    private sealed record ModuleContent(Module Module, int Version, string Title, List<Block> Blocks, Condition? Condition);

    /// <summary>The first section of a chapter is the chapter's own text when it has no title of its own.</summary>
    internal static bool IsLeadTitle(string sectionTitle, string? chapterTitle) =>
        chapterTitle is not null
        && (string.IsNullOrWhiteSpace(sectionTitle) || sectionTitle.Trim() == chapterTitle.Trim());

    private List<RenderedSection> RenderLevel(IEnumerable<ManualNode> nodes, string? prefix, int level, bool numbered, Context context,
        string? chapterTitle = null, string? chapterHeading = null)
    {
        var sections = new List<RenderedSection>();
        var counter = 0;
        foreach (var node in nodes)
        {
            ModuleContent? content = null;
            if (node.Kind == NodeKind.Module)
            {
                content = LoadContent(node, context);
                if (content is null)
                    continue;
            }

            var resolvedTitle = content is null ? null : InlineText.Resolve(content.Title, Lookup(context.Variables));
            var isLead = content is not null && sections.Count == 0
                && (IsLeadTitle(content.Title, chapterTitle) || IsLeadTitle(resolvedTitle ?? "", chapterTitle));
            var isNumbered = numbered && node.Numbered && !isLead;
            string? number = null;
            if (isNumbered)
            {
                counter++;
                number = prefix is null ? counter.ToString() : $"{prefix}.{counter}";
            }

            var section = content is null
                ? RenderChapter(node, number, level, context)
                : RenderModule(node, content, number, level, context, isLead, chapterTitle, chapterHeading);
            section.Children.AddRange(RenderLevel(node.OrderedChildren, number, level + 1, isNumbered, context,
                node.Kind == NodeKind.Chapter ? section.Title : null,
                node.Kind == NodeKind.Chapter ? section.Heading : null));

            if (node.Kind == NodeKind.Chapter && section.Children.Count == 0 && section.Blocks.Count == 0)
                context.Issues.Add(new Issue(IssueSeverity.Info, "chapter.empty", $"章節「{section.Title}」沒有內容。", node.Id));

            sections.Add(section);
        }
        return sections;
    }

    private static RenderedSection RenderChapter(ManualNode node, string? number, int level, Context context)
    {
        var sourceTitle = node.Title ?? "";
        var missing = new List<string>();
        var title = InlineText.Resolve(sourceTitle, Lookup(context.Variables), missing);
        CheckHeading(sourceTitle, title, missing, node.Id, context.Issues);
        var section = new RenderedSection
        {
            NodeId = node.Id,
            Number = number,
            Level = level,
            Title = title,
        };
        return section;
    }

    private static void CheckHeading(string source, string shown, List<string> missing, int? nodeId, List<Issue> issues)
    {
        if (missing.Count > 0)
            issues.Add(new Issue(IssueSeverity.Warning, "variable.missing", $"標題「{shown}」尚未填寫資料：{string.Join("、", missing)}。", nodeId) { Missing = [.. missing] });
        if (InlineText.HasPendingMarker(source) || InlineText.HasPendingMarker(shown))
            issues.Add(new Issue(IssueSeverity.Warning, "content.pending", $"標題「{source}」含有【待確認】內容，正式發行前需要確認。", nodeId));
    }

    /// <summary>Loads the version the node shows; returns null when the node is missing or excluded by its condition.</summary>
    private ModuleContent? LoadContent(ManualNode node, Context context)
    {
        if (node.ModuleId is not int moduleId || source.GetModule(moduleId) is not { } module)
        {
            context.Issues.Add(new Issue(IssueSeverity.Error, "node.missing-module", "結構樹中有一個節點指向已不存在的模組。", node.Id, node.ModuleId));
            return null;
        }

        var content = new ModuleContent(module, module.Version, module.Title, module.Blocks, module.Condition);
        if (node.PinnedVersion is int pinned && pinned != module.Version)
        {
            if (source.GetRevision(module.Id, pinned) is { } revision)
                content = new ModuleContent(module, pinned, revision.Title, revision.Blocks, revision.Condition);
            else
                context.Issues.Add(new Issue(IssueSeverity.Warning, "module.revision-missing",
                    $"「{module.Title}」找不到鎖定的版本 v{pinned}，改用最新版本 v{module.Version}。", node.Id, module.Id));

            if (pinned < module.Version)
                context.Issues.Add(new Issue(IssueSeverity.Info, "module.update-available",
                    $"「{module.Title}」在模組庫中已更新到 v{module.Version}（本手冊使用 v{pinned}）。", node.Id, module.Id));
        }

        if (!Condition.Allows(content.Condition, context.Lineage.Features))
        {
            context.Issues.Add(new Issue(IssueSeverity.Info, "module.excluded",
                $"「{content.Title}」因條件（{content.Condition}）不符合本機型，未包含在手冊中。", node.Id, module.Id));
            return null;
        }
        return content;
    }

    private static RenderedSection RenderModule(ManualNode node, ModuleContent content, string? number, int level, Context context,
        bool isLead = false, string? chapterTitle = null, string? chapterHeading = null)
    {
        var lookup = Lookup(context.Variables);
        var missing = new List<string>();
        string Show(string text) => InlineText.Resolve(text, lookup, missing);

        var title = InlineText.Resolve(content.Title, lookup, missing);
        var isPartList = content.Module.Type == ModuleType.Bom;
        var blocks = new List<Block>();
        foreach (var sourceBlock in content.Blocks)
        {
            if (!Condition.Allows(sourceBlock.Condition, context.Lineage.Features))
                continue;
            var block = sourceBlock.Clone();
            if (isPartList && block is TableBlock table)
            {
                // Part numbers and descriptions stay as in the ERP; only placeholders in the column titles are filled.
                for (var i = 0; i < table.Header.Count; i++)
                    table.Header[i] = Show(table.Header[i]);
            }
            else
            {
                block.MapTexts(Show);
            }
            blocks.Add(block);
        }

        var displayTitle = string.IsNullOrWhiteSpace(title) ? (chapterTitle ?? "") : title;
        CheckBlocks(node, content, title, displayTitle, blocks, missing, context);

        return new RenderedSection
        {
            NodeId = node.Id,
            Number = number,
            Level = level,
            Title = title,
            Blocks = blocks,
            ModuleId = content.Module.Id,
            ModuleVersion = content.Version,
            ModuleType = content.Module.Type,
            ModuleScope = content.Module.Scope,
            Mode = node.Mode,
            IsLead = isLead,
            ChapterTitle = chapterTitle,
            ChapterHeading = chapterHeading,
        };
    }

    private static void CheckBlocks(ManualNode node, ModuleContent content, string ownTitle, string shownTitle, List<Block> blocks, List<string> missing, Context context)
    {
        void Add(IssueSeverity severity, string code, string message) =>
            context.Issues.Add(new Issue(severity, code, message, node.Id, content.Module.Id));

        var title = shownTitle;
        if (blocks.Count == 0)
            Add(IssueSeverity.Warning, "module.empty", $"「{title}」沒有任何內容。");
        if (missing.Count > 0)
            context.Issues.Add(new Issue(IssueSeverity.Warning, "variable.missing", $"「{title}」尚未填寫資料：{string.Join("、", missing)}。", node.Id, content.Module.Id) { Missing = [.. missing] });
        // Check the section's own title (not an inherited parent chapter title, which RenderChapter already checks).
        if (InlineText.HasPendingMarker(content.Title) || InlineText.HasPendingMarker(ownTitle)
            || blocks.SelectMany(b => b.Texts()).Any(InlineText.HasPendingMarker))
            Add(IssueSeverity.Warning, "content.pending", $"「{title}」含有【待確認】內容，正式發行前需要確認。");

        var screens = blocks.OfType<ScreenBlock>().ToList();
        if (screens.Any(s => string.IsNullOrWhiteSpace(s.Asset)))
            Add(IssueSeverity.Warning, "screen.no-image", $"「{title}」的畫面沒有截圖。");
        var undescribed = screens.SelectMany(s => s.Elements).Count(e => string.IsNullOrWhiteSpace(e.Description));
        if (undescribed > 0)
            Add(IssueSeverity.Warning, "screen.element-undescribed", $"「{title}」有 {undescribed} 個畫面元件沒有說明。");
        var unreviewed = screens.SelectMany(s => s.Elements).Where(element => element.NeedsReview).ToList();
        if (unreviewed.Count > 0)
            Add(IssueSeverity.Warning, "screen.element-unreviewed",
                $"「{title}」有 {unreviewed.Count} 個畫面元件尚未核對：{string.Join("、", unreviewed.Take(5).Select(element => element.Label))}。請對照截圖逐個核對或刪除不適用的元件。");

        if (context.Options.AssetExists is { } exists)
        {
            var assets = blocks.OfType<ImageBlock>().Select(b => b.Asset)
                .Concat(screens.Select(s => s.Asset ?? ""))
                .Concat(screens.SelectMany(s => s.Elements).Select(e => e.ImageAsset ?? ""))
                .Where(a => a.Length > 0);
            if (assets.Any(a => !exists(a)))
                Add(IssueSeverity.Warning, "asset.missing", $"「{title}」引用的圖片檔不存在。");
        }
    }
}

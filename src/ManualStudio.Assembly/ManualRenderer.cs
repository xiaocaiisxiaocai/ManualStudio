using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;

namespace ManualStudio.Assembly;

/// <summary>
/// Resolves a manual into its final reading form and collects completeness issues on the way:
/// missing modules, unfilled variables, 【待確認】 content, empty sections, outdated pinned references,
/// and, when rendering another language, untranslated or unreviewed text.
/// </summary>
public sealed class ManualRenderer(IModuleSource source)
{
    /// <summary>Variables holding codes, numbers or dates; never translated.</summary>
    private static readonly HashSet<string> LiteralVariables =
        [VariableCatalog.Model, VariableCatalog.ManualNo, VariableCatalog.ManualVersion, VariableCatalog.Date];

    public RenderResult Render(Manual manual, MachineLineage lineage, RenderOptions? options = null)
    {
        options ??= new RenderOptions();
        var issues = new List<Issue>();
        var variables = BuildVariables(manual, lineage, options);
        var translator = new Translator(options.Translations);
        var shown = TranslateVariables(variables, translator, issues);
        shown[VariableCatalog.ManualTitle] = InlineText.Resolve(shown[VariableCatalog.ManualTitle],
            key => key == VariableCatalog.ManualTitle ? null : shown.GetValueOrDefault(key));

        if (string.IsNullOrWhiteSpace(manual.ManualNo))
            issues.Add(new Issue(IssueSeverity.Warning, "manual.no-number", "手冊尚未填寫手冊編號。"));

        var context = new Context(lineage, shown, options, issues, translator);
        translator.Enter("手冊名稱", null);
        var missingTitle = new List<string>();
        var title = InlineText.Resolve(translator.Text(manual.Title, SegmentKind.Title), Lookup(shown), missingTitle);
        CheckHeading(manual.Title, title, missingTitle, null, issues);
        translator.Report(null, null, "手冊名稱", issues);
        var sections = RenderLevel(manual.Roots, null, 1, numbered: true, context);

        var rendered = new RenderedManual
        {
            Language = translator.Language,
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

    private static Dictionary<string, string> TranslateVariables(Dictionary<string, string> variables, Translator translator, List<Issue> issues)
    {
        if (!translator.Active)
            return variables;
        translator.Enter("機型與公司變數", null);
        var shown = new Dictionary<string, string>();
        var missing = new List<string>();
        foreach (var (key, value) in variables)
        {
            if (LiteralVariables.Contains(key))
            {
                shown[key] = value;
                continue;
            }
            var translated = translator.Find(value, SegmentKind.Variable);
            if (translated is null && InlineText.NeedsTranslation(value))
                missing.Add(key);
            shown[key] = translated ?? value;
        }
        translator.Report(null, null, "機型與公司變數", issues, reportMissing: false);
        if (missing.Count > 0)
            issues.Add(new Issue(IssueSeverity.Warning, "translation.variable",
                $"變數「{string.Join("」「", missing)}」的值尚未翻譯為 {ManualLanguages.NameOf(translator.Language)}。"));
        return shown;
    }

    private static Func<string, string?> Lookup(IReadOnlyDictionary<string, string> variables) =>
        key => variables.TryGetValue(key, out var value) ? value : null;

    /// <summary>Looks up translations and counts what is missing or unreviewed for the section being rendered.</summary>
    private sealed class Translator(ITranslationLookup? lookup)
    {
        public int Missing { get; private set; }
        public int Drafts { get; private set; }
        public int TermMismatches { get; private set; }
        public bool Active => lookup is not null;
        public string Language => lookup?.Language ?? ManualLanguages.Source;

        public void Reset() => (Missing, Drafts, TermMismatches) = (0, 0, 0);

        public void Enter(string location, int? nodeId) => (lookup as ITranslationContext)?.Enter(location, nodeId);

        public string Text(string sourceText, SegmentKind kind = SegmentKind.Text) => Find(sourceText, kind) ?? sourceText;

        public string? Find(string sourceText, SegmentKind kind)
        {
            if (lookup is null || !InlineText.NeedsTranslation(sourceText))
                return null;
            var hit = lookup.Find(sourceText, kind);
            if (hit is null)
            {
                Missing++;
                return null;
            }
            if (!hit.Reviewed)
                Drafts++;
            TermMismatches += hit.TermMismatches;
            return hit.Text;
        }

        public void Report(int? nodeId, int? moduleId, string title, List<Issue> issues, bool reportMissing = true)
        {
            if (!Active)
                return;
            var name = ManualLanguages.NameOf(Language);
            if (reportMissing && Missing > 0)
                issues.Add(new Issue(IssueSeverity.Warning, "translation.missing", $"「{title}」有 {Missing} 句尚未翻譯為 {name}。", nodeId, moduleId));
            if (TermMismatches > 0)
                issues.Add(new Issue(IssueSeverity.Warning, "translation.term", $"「{title}」有 {TermMismatches} 處譯文未使用術語庫的 {name} 譯名。", nodeId, moduleId));
            if (Drafts > 0)
                issues.Add(new Issue(IssueSeverity.Info, "translation.draft", $"「{title}」有 {Drafts} 句 {name} 譯文為機器翻譯草稿，尚未審核。", nodeId, moduleId));
            Reset();
        }
    }

    private sealed record Context(
        MachineLineage Lineage,
        IReadOnlyDictionary<string, string> Variables,
        RenderOptions Options,
        List<Issue> Issues,
        Translator Translator);

    private sealed record ModuleContent(Module Module, int Version, string Title, List<Block> Blocks, Condition? Condition);

    private List<RenderedSection> RenderLevel(IEnumerable<ManualNode> nodes, string? prefix, int level, bool numbered, Context context)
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

            var isNumbered = numbered && node.Numbered;
            string? number = null;
            if (isNumbered)
            {
                counter++;
                number = prefix is null ? counter.ToString() : $"{prefix}.{counter}";
            }

            var section = content is null
                ? RenderChapter(node, number, level, context)
                : RenderModule(node, content, number, level, context);
            section.Children.AddRange(RenderLevel(node.OrderedChildren, number, level + 1, isNumbered, context));

            if (node.Kind == NodeKind.Chapter && section.Children.Count == 0 && section.Blocks.Count == 0)
                context.Issues.Add(new Issue(IssueSeverity.Info, "chapter.empty", $"章節「{section.Title}」沒有內容。", node.Id));

            sections.Add(section);
        }
        return sections;
    }

    private static RenderedSection RenderChapter(ManualNode node, string? number, int level, Context context)
    {
        var translator = context.Translator;
        var sourceTitle = node.Title ?? "";
        translator.Enter(sourceTitle, node.Id);
        var missing = new List<string>();
        var title = InlineText.Resolve(translator.Text(sourceTitle, SegmentKind.Title), Lookup(context.Variables), missing);
        CheckHeading(sourceTitle, title, missing, node.Id, context.Issues);
        var section = new RenderedSection
        {
            NodeId = node.Id,
            Number = number,
            Level = level,
            Title = title,
        };
        translator.Report(node.Id, null, sourceTitle, context.Issues);
        return section;
    }

    private static void CheckHeading(string source, string shown, List<string> missing, int? nodeId, List<Issue> issues)
    {
        if (missing.Count > 0)
            issues.Add(new Issue(IssueSeverity.Warning, "variable.missing", $"標題「{shown}」尚未填寫資料：{string.Join("、", missing)}。", nodeId));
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

    private static RenderedSection RenderModule(ManualNode node, ModuleContent content, string? number, int level, Context context)
    {
        var translator = context.Translator;
        translator.Enter(content.Title, node.Id);
        var lookup = Lookup(context.Variables);
        var missing = new List<string>();
        string Show(string text) => InlineText.Resolve(translator.Text(text), lookup, missing);

        var title = InlineText.Resolve(translator.Text(content.Title, SegmentKind.Title), lookup, missing);
        var isPartList = content.Module.Type == ModuleType.Bom;
        var blocks = new List<Block>();
        foreach (var sourceBlock in content.Blocks)
        {
            if (!Condition.Allows(sourceBlock.Condition, context.Lineage.Features))
                continue;
            var block = sourceBlock.Clone();
            if (isPartList && block is TableBlock table)
            {
                // Part numbers and descriptions stay as in the ERP; only the column titles are translated.
                for (var i = 0; i < table.Header.Count; i++)
                    table.Header[i] = Show(table.Header[i]);
                table.Rows = table.Rows.Select(r => r.Select(c => InlineText.Resolve(c, lookup, missing)).ToList()).ToList();
            }
            else
            {
                block.MapTexts(Show);
            }
            if (block is ScreenBlock screen && translator.Active)
                foreach (var element in screen.Elements)
                    element.TranslatedLabel = translator.Find(element.Label, SegmentKind.ScreenLabel);
            blocks.Add(block);
        }

        CheckBlocks(node, content, title, blocks, missing, context);
        translator.Report(node.Id, content.Module.Id, content.Title, context.Issues);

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
        };
    }

    private static void CheckBlocks(ManualNode node, ModuleContent content, string shownTitle, List<Block> blocks, List<string> missing, Context context)
    {
        void Add(IssueSeverity severity, string code, string message) =>
            context.Issues.Add(new Issue(severity, code, message, node.Id, content.Module.Id));

        var title = shownTitle;
        if (blocks.Count == 0)
            Add(IssueSeverity.Warning, "module.empty", $"「{title}」沒有任何內容。");
        if (missing.Count > 0)
            Add(IssueSeverity.Warning, "variable.missing", $"「{title}」尚未填寫資料：{string.Join("、", missing)}。");
        if (InlineText.HasPendingMarker(content.Title) || InlineText.HasPendingMarker(shownTitle)
            || blocks.SelectMany(b => b.Texts()).Any(InlineText.HasPendingMarker))
            Add(IssueSeverity.Warning, "content.pending", $"「{title}」含有【待確認】內容，正式發行前需要確認。");

        var screens = blocks.OfType<ScreenBlock>().ToList();
        if (screens.Any(s => string.IsNullOrWhiteSpace(s.Asset)))
            Add(IssueSeverity.Warning, "screen.no-image", $"「{title}」的畫面沒有截圖。");
        var undescribed = screens.SelectMany(s => s.Elements).Count(e => string.IsNullOrWhiteSpace(e.Description));
        if (undescribed > 0)
            Add(IssueSeverity.Warning, "screen.element-undescribed", $"「{title}」有 {undescribed} 個畫面元件沒有說明。");

        if (context.Options.AssetExists is { } exists)
        {
            var assets = blocks.OfType<ImageBlock>().Select(b => b.Asset)
                .Concat(screens.Select(s => s.Asset ?? ""))
                .Where(a => a.Length > 0);
            if (assets.Any(a => !exists(a)))
                Add(IssueSeverity.Warning, "asset.missing", $"「{title}」引用的圖片檔不存在。");
        }
    }
}

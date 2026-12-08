using System.Text.RegularExpressions;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Capture;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Data.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data.Services;

/// <summary>What <see cref="AiService.DraftScreenDescriptionsAsync"/> did: screens asked, descriptions drafted, buttons still without one, shared screens skipped and screens whose request failed.</summary>
public sealed record ScreenDraftOutcome(int Screens, int Filled, int StillMissing, int SharedSkipped, IReadOnlyList<string> Failed);

public static class AiSettingKeys
{
    public const string Endpoint = "ai.endpoint";
    public const string ApiKey = "ai.key";
    public const string Model = "ai.model";
    public const string JsonMode = "ai.jsonMode";

    /// <summary>"false" turns off the AI transcripts in the log folder (on by default).</summary>
    public const string RecordTranscripts = "ai.recordTranscripts";
}

/// <summary>
/// AI drafting and checking through an OpenAI-compatible endpoint: settings, the machine's reference documents
/// (spec, timing chart, PLC comments, alarm list) and the <see cref="ManualAssistant"/> features. Nothing is saved
/// automatically; callers show the result for a person to accept.
/// </summary>
/// <param name="transcriptFolder">Where AI requests and replies are kept (see <see cref="RecordTranscripts"/>); null keeps none.</param>
public sealed partial class AiService(DataContextFactory factory, SettingsService settings, ManualService manuals,
    Func<AiOptions, IChatClient>? clientFactory = null, string? transcriptFolder = null)
{
    private static readonly ILogger Log = AppLog.For("AI");

    /// <summary>Whether every AI request and raw reply is saved in the log folder.</summary>
    public bool RecordTranscripts
    {
        get => settings.Get(AiSettingKeys.RecordTranscripts) != "false";
        set => settings.Set(AiSettingKeys.RecordTranscripts, value ? null : "false");
    }

    public AiOptions Options() => new()
    {
        Endpoint = settings.Get(AiSettingKeys.Endpoint) ?? "",
        ApiKey = settings.GetSecret(AiSettingKeys.ApiKey) ?? "",
        Model = settings.Get(AiSettingKeys.Model) ?? "",
        JsonMode = settings.Get(AiSettingKeys.JsonMode) != "false",
    };

    public void SaveOptions(AiOptions options)
    {
        settings.Set(AiSettingKeys.Endpoint, options.Endpoint.Trim());
        settings.SetSecret(AiSettingKeys.ApiKey, options.ApiKey.Trim());
        settings.Set(AiSettingKeys.Model, options.Model.Trim());
        settings.Set(AiSettingKeys.JsonMode, options.JsonMode ? null : "false");
    }

    /// <summary>Why AI features cannot run yet, or null when the endpoint is configured.</summary>
    public string? Problem => Options().Problem;

    /// <summary>Verifies JSON output and returns requested / response metadata model identifiers.</summary>
    public Task<AiConnectionTestResult> TestAsync(AiOptions options, CancellationToken cancellationToken = default) =>
        Assistant(options).PingAsync(cancellationToken);

    // ---------- reference documents ----------

    public IReadOnlyList<MachineDocument> Documents(int machineId)
    {
        using var db = factory.Create();
        return db.MachineDocuments.AsNoTracking().Where(d => d.MachineId == machineId).ToList()
            .OrderBy(d => d.Kind).ThenBy(d => d.Id).ToList();
    }

    public MachineDocument AddDocument(int machineId, string fileName, string text, DocumentKind? kind = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException($"「{fileName}」中没有读到文字。");
        using var db = factory.Create();
        var document = new MachineDocument
        {
            MachineId = machineId,
            FileName = fileName,
            Text = text.Trim(),
            Kind = kind ?? GuessKind(fileName, text),
        };
        db.MachineDocuments.Add(document);
        db.SaveChanges();
        AppLog.For("AI").LogInformation("机型 {MachineId} 新增参考资料「{File}」：{Kind}，{Characters} 字", machineId, fileName, document.Kind, document.Text.Length);
        return document;
    }

    public void SaveDocument(MachineDocument edited)
    {
        using var db = factory.Create();
        var document = db.MachineDocuments.Find(edited.Id) ?? throw new InvalidOperationException("资料已被删除。");
        document.Kind = edited.Kind;
        document.FileName = edited.FileName.Trim();
        document.Text = edited.Text.Trim();
        db.SaveChanges();
    }

    public void DeleteDocument(int documentId)
    {
        using var db = factory.Create();
        db.MachineDocuments.Where(d => d.Id == documentId).ExecuteDelete();
    }

    [GeneratedRegex(@"^\s*""?[XYMDLRBSTCW]\d+", RegexOptions.Multiline)]
    private static partial Regex PlcDevice();

    /// <summary>Safety sections (safety.*) are only ever changed by people; AI may review them but not write them.</summary>
    public static bool IsSafetyModule(string? moduleKey) => moduleKey?.StartsWith("safety.", StringComparison.Ordinal) == true;

    public static DocumentKind GuessKind(string fileName, string text)
    {
        var name = fileName.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(name.Contains);
        if (Has("報警", "报警", "警報", "警报", "alarm", "異常", "异常"))
            return DocumentKind.Alarms;
        if (Has("註解", "注释", "注解", "comment", "軟元件", "软元件", "device"))
            return DocumentKind.PlcComments;
        if (Has("部品", "parts", "地址", "位址", "address", "交叉", "cross", "元件"))
            return DocumentKind.HmiParts;
        if (Has("時序", "时序", "timing", "流程"))
            return DocumentKind.Timing;
        if (Has("規格", "规格", "spec"))
            return DocumentKind.Spec;
        var lines = text.Split('\n').Length;
        return lines >= 10 && PlcDevice().Matches(text).Count > lines / 2 ? DocumentKind.PlcComments : DocumentKind.Other;
    }

    // ---------- features ----------

    public MachineContext Context(int machineId)
    {
        using var db = factory.Create();
        var lineage = DataHelpers.LoadLineage(db, machineId);
        var machine = lineage.Machine;
        var variables = new Dictionary<string, string>(lineage.MergedVariables());
        if (machine.Series is { } series)
            variables["系列"] = series.Name;
        var mechanisms = lineage.Chain.Select(m => m.Mechanisms).FirstOrDefault(m => m.Count > 0) ?? [];
        if (lineage.Chain.Count < 2 || machine.Mechanisms.Count == 0)
            return new MachineContext(machine.Code, machine.Name, machine.Features, mechanisms, variables);

        // A derived machine with its own BOM: what changed against the machine it was copied from.
        var baseMechanisms = lineage.Chain.Skip(1).Select(m => m.Mechanisms).FirstOrDefault(m => m.Count > 0) ?? [];
        return new MachineContext(machine.Code, machine.Name, machine.Features, mechanisms, variables, lineage.Chain[1].Code,
            machine.Mechanisms.Except(baseMechanisms).ToList(), baseMechanisms.Except(machine.Mechanisms).ToList());
    }

    /// <summary>
    /// Drafts a section from the machine's documents: a fault table from the alarm list and PLC comments, any other
    /// section (動作說明…) from the spec, timing chart and PLC comments. The current content is passed for revision.
    /// </summary>
    public Task<DraftResult> DraftSectionAsync(int machineId, ModuleType type, IReadOnlyList<Block> current,
        CancellationToken cancellationToken = default, string? moduleKey = null,
        string? sectionTitle = null, string? instruction = null)
    {
        if (IsSafetyModule(moduleKey))
            throw new InvalidOperationException("安全章节不能由 AI 起草或改写。可以在工作台用「AI 校对」得到修改建议，由人工修改。");
        var faultTable = type == ModuleType.FaultTable;
        DocumentKind[] kinds = faultTable
            ? [DocumentKind.Alarms, DocumentKind.PlcComments]
            : [DocumentKind.Spec, DocumentKind.Timing, DocumentKind.PlcComments, DocumentKind.Other];
        var documents = Documents(machineId).Where(d => kinds.Contains(d.Kind))
            .Select(d => new SourceDocument(d.FileName, d.Kind.ToString(), d.Text)).ToList();
        if (documents.Count == 0)
            throw new InvalidOperationException(faultTable
                ? "本机型还没有 HMI 报警列表或 PLC 注释。请先在「机型」页添加参考资料，AI 只能依据资料起草。"
                : "本机型还没有技术规格书、时序图或 PLC 注释。请先在「机型」页添加参考资料，AI 只能依据资料起草。");

        var assistant = Assistant();
        var context = Context(machineId);
        if (faultTable)
        {
            var rows = current.OfType<TableBlock>().SelectMany(t => t.Rows).Select(r => (IReadOnlyList<string>)r).ToList();
            return assistant.DraftFaultTableAsync(context, documents, rows, cancellationToken);
        }
        return assistant.DraftMotionDescriptionAsync(context, documents, ManualText.Of(current), cancellationToken,
            sectionTitle, instruction);
    }

    /// <summary>Semantic review of the whole manual (zh-TW); findings are linked to their nodes when the title matches.</summary>
    public async Task<IReadOnlyList<AiFinding>> ReviewAsync(Manual manual, CancellationToken cancellationToken = default)
    {
        var assistant = Assistant();
        var rendered = manuals.Render(manual).Manual;
        var texts = ManualText.Sections(rendered).Select(s => new SectionText(s.Heading, s.Text)).ToList();
        var findings = await assistant.ReviewAsync(Context(manual.MachineId), texts, cancellationToken);
        var allSections = rendered.AllSections().ToList();
        var contentSections = allSections.Where(s => s.Blocks.Count > 0).ToList();
        return findings.Select(f => f with
        {
            // Prefer sections that hold actual blocks so lead sections (same EffectiveHeading as their parent chapter) bind to the module node.
            NodeId = contentSections.FirstOrDefault(s => s.Heading == f.Section || s.EffectiveHeading == f.Section)?.NodeId
                ?? allSections.FirstOrDefault(s => s.Heading == f.Section || s.EffectiveHeading == f.Section)?.NodeId
                ?? contentSections.FirstOrDefault(s => f.Section.Contains(s.DisplayTitle, StringComparison.Ordinal) && s.DisplayTitle.Length > 1)?.NodeId
                ?? allSections.FirstOrDefault(s => f.Section.Contains(s.DisplayTitle, StringComparison.Ordinal) && s.DisplayTitle.Length > 1)?.NodeId,
        }).ToList();
    }

    /// <summary>Assembly advice for a manual against the visible library and all of the machine's documents.</summary>
    public async Task<IReadOnlyList<AssemblySuggestion>> SuggestModulesAsync(Manual manual, CancellationToken cancellationToken = default)
    {
        var assistant = Assistant();
        List<ModuleSummary> library;
        using (var db = factory.Create())
        {
            var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
            var all = db.Modules.AsNoTracking().ToList();
            var used = manual.Nodes.Where(n => n.ModuleId is not null).Select(n => n.ModuleId!.Value).ToHashSet();
            var usedKeys = all.Where(m => used.Contains(m.Id)).Select(m => m.Key).ToHashSet();
            library = all.Where(m => ModuleResolver.IsVisible(m, lineage))
                .GroupBy(m => m.Key)
                .Select(g => g.OrderBy(m => ModuleResolver.Rank(m, lineage)).First())
                .OrderBy(m => m.Type).ThenBy(m => m.SortOrder)
                .Select(m => new ModuleSummary(m.Key, m.Title, m.Type.ToString(), m.Condition?.ToString(), usedKeys.Contains(m.Key)))
                .ToList();
        }
        var sections = manuals.Render(manual).Manual.AllSections().ToList();
        var contentSections = sections.Where(s => s.Blocks.Count > 0).ToList();
        var documents = Documents(manual.MachineId).Select(d => new SourceDocument(d.FileName, d.Kind.ToString(), d.Text)).ToList();
        var suggestions = await assistant.SuggestModulesAsync(Context(manual.MachineId), documents, library,
            sections.Select(s => s.EffectiveHeading).ToList(), cancellationToken);
        return suggestions.Select(s => s.Kind == SuggestionKind.Remove
            ? s with
            {
                NodeId = contentSections.FirstOrDefault(section => section.Heading == s.Title || section.EffectiveHeading == s.Title)?.NodeId
                    ?? sections.FirstOrDefault(section => section.Heading == s.Title || section.EffectiveHeading == s.Title)?.NodeId,
            }
            : s).ToList();
    }

    /// <summary>Library patrol over every label entry.</summary>
    public Task<IReadOnlyList<LabelAuditFinding>> AuditLabelsAsync(CancellationToken cancellationToken = default)
    {
        var assistant = Assistant();
        using var db = factory.Create();
        var labels = db.LabelEntries.AsNoTracking().OrderBy(e => e.Id).ToList()
            .Select(e => new LabelText(e.Id, e.Aliases.Count == 0 ? e.Label : $"{e.Label}（別名：{string.Join("、", e.Aliases)}）", e.Description))
            .ToList();
        return assistant.AuditLabelsAsync(labels, cancellationToken);
    }

    /// <summary>Drafts descriptions for the screen's elements that have none.</summary>
    public Task<IReadOnlyList<LabelDraft>> DraftLabelsAsync(int? machineId, string screenTitle, ScreenBlock screen,
        CancellationToken cancellationToken = default)
    {
        var assistant = Assistant();
        var elements = screen.Elements.Select(e => new ElementContext(e.Label, e.Group, e.Kind, e.Description, e.Id)).ToList();
        var labels = screen.Elements.Select(e => e.Label).ToHashSet();
        var others = (screen.OcrTexts ?? []).Select(t => t.Text).Where(t => !labels.Contains(t)).Distinct().ToList();
        if (machineId is not int id)
            return assistant.DraftLabelsAsync(null, screenTitle, elements, others, cancellationToken);
        // PLC comments and the HMI parts list tie a button to its device and what that device does.
        var documents = Documents(id).Where(d => d.Kind is DocumentKind.PlcComments or DocumentKind.HmiParts)
            .Select(d => new SourceDocument(d.FileName, d.Kind.ToString(), d.Text)).ToList();
        return assistant.DraftLabelsAsync(Context(id), screenTitle, elements, others, cancellationToken, documents);
    }

    /// <summary>
    /// Drafts a description for every button without one on the manual's own screens, a few screens at a time, and saves
    /// them. This is the one AI result written without a preview: every draft carries 【待確認】, so the manual cannot be
    /// released until a person has read and confirmed each one. Shared (library) screens are left alone, so a draft never
    /// reaches other manuals. A screen whose request fails is reported and skipped; the others are still saved.
    /// </summary>
    public async Task<ScreenDraftOutcome> DraftScreenDescriptionsAsync(Manual manual, IReadOnlyList<ExistingScreen> screens,
        string? author, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        Func<Task>? beforeApply = null)
    {
        if (Problem is { } problem)
            throw new InvalidOperationException(problem + "请在「设置」页填写大模型接口。");
        static bool Missing(ScreenElement e) => string.IsNullOrWhiteSpace(e.Description) && e.Label.Trim().Length > 0;
        var shared = manuals.SharedModuleIds(manual);
        var withMissing = screens.Where(s => s.Block.Elements.Any(Missing)).ToList();
        var todo = withMissing.Where(s => s.Node.ModuleId is int id && !shared.Contains(id)).ToList();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        using var gate = new SemaphoreSlim(3);
        var done = 0;
        var failed = new List<string>();
        var drafts = await Task.WhenAll(todo.Select(async screen =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var result = await DraftLabelsAsync(manual.MachineId, screen.Title, screen.Block, cancellationToken);
                progress?.Report($"AI 已起草 {Interlocked.Increment(ref done)}/{todo.Count} 张画面的说明…");
                return result;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log.LogWarning(ex, "画面「{Title}」AI 起草说明失败", screen.Title);
                lock (failed)
                    failed.Add($"{screen.Title}：{AiErrors.Describe(ex)}");
                return [];
            }
            finally
            {
                gate.Release();
            }
        }));

        // The user may have edited while requests were in flight. Persist those edits before loading the
        // current blocks: only gaps that still exist may receive a draft, and a failed save must abort application.
        cancellationToken.ThrowIfCancellationRequested();
        if (beforeApply is not null)
            await beforeApply();
        var filled = 0;
        foreach (var group in todo.Select((screen, i) => (screen, drafts: drafts[i])).GroupBy(x => x.screen.Node))
        {
            if (manuals.LoadNodeContent(group.Key) is not { } content)
                continue;
            var changed = false;
            foreach (var (screen, labelDrafts) in group)
            {
                if (content.Blocks.FirstOrDefault(b => b.Id == screen.BlockId) is not ScreenBlock block)
                    continue;
                var applied = AiLabelApplier.Apply(block.Elements, labelDrafts);
                filled += applied;
                changed |= applied > 0;
            }
            if (changed)
                manuals.SaveNodeContent(manual, group.Key, content.Title, content.Blocks, content.Condition, author);
        }
        var missing = withMissing.Sum(s => s.Block.Elements.Count(Missing));
        Log.LogInformation("AI 补齐画面说明：{Screens} 张画面，起草 {Filled} 个，仍缺 {Missing} 个，失败 {Failed} 张，跳过共用画面 {Shared} 张，{Ms} ms",
            todo.Count, filled, missing - filled, failed.Count, withMissing.Count - todo.Count, AppLog.Since(started));
        return new ScreenDraftOutcome(todo.Count, filled, missing - filled, withMissing.Count - todo.Count, failed);
    }

    private ManualAssistant Assistant(AiOptions? options = null)
    {
        options ??= Options();
        if (options.Problem is { } problem)
            throw new InvalidOperationException(problem + "请在「设置」页填写大模型接口。");
        var recorder = transcriptFolder is not null && RecordTranscripts ? new AiTranscriptRecorder(transcriptFolder) : null;
        return new ManualAssistant((clientFactory ?? AiClientFactory.Create)(options), options, recorder);
    }
}

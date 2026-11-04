using ManualStudio.Assembly;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Export;

namespace ManualStudio.Data.Publication;

internal sealed class DraftModuleStore : IModuleSource
{
    private readonly Dictionary<int, Module> _modules;
    public DraftModuleStore(IEnumerable<Module> modules) => _modules = modules.ToDictionary(m => m.Id);
    public Module? GetModule(int id) => _modules.GetValueOrDefault(id);
    public ModuleRevision? GetRevision(int moduleId, int version) => null;
    public IReadOnlyList<Module> FindByKey(string key) => _modules.Values.Where(m => m.Key == key).ToList();
    public IReadOnlyList<Module> FindByType(ModuleType type) => _modules.Values.Where(m => m.Type == type).ToList();
}

public sealed record DraftRender(Manual Manual, IReadOnlyList<(string Language, RenderedManual Rendered)> Documents,
    IReadOnlyList<Issue> Issues, IReadOnlyList<string> SegmentTexts);

/// <summary>Renders a draft without touching business rows. The rendered objects are also the snapshot payload.</summary>
public static class DraftRendering
{
    public static DraftRender Render(DraftDocument document, IReadOnlyList<string> languages,
        DataContextFactory factory, SettingsService settings, AssetStore assets)
    {
        var modules = new List<Module>();
        var manual = new Manual
        {
            MachineId = document.TargetMachineId,
            Title = document.Title,
            ManualNo = document.ManualNo,
            Version = document.Version,
            TemplateId = document.TemplateId,
        };
        var nextModuleId = 1;
        var nextNodeId = 1;
        var nodeKeys = new Dictionary<int, Guid>();
        ManualNode AddNode(DraftNodeDto draft, ManualNode? parent)
        {
            var node = new ManualNode
            {
                Id = nextNodeId++,
                ManualId = manual.Id,
                Parent = parent,
                ParentId = parent?.Id,
                Kind = draft.Kind,
                Title = draft.Title,
                Numbered = draft.Numbered,
                SortOrder = draft.SortOrder,
                Mode = NodeMode.Reference,
            };
            if (draft.Content is { } content)
            {
                var module = new Module
                {
                    Id = nextModuleId++, Key = content.Key, Title = content.Title, Type = content.Type,
                    Scope = ModuleScope.Machine, MachineId = document.TargetMachineId,
                    Blocks = content.Blocks.Select(b => b.Clone()).ToList(), Condition = content.Condition,
                };
                modules.Add(module);
                node.ModuleId = module.Id;
                node.Mode = NodeMode.Reference;
            }
            manual.Nodes.Add(node);
            nodeKeys[node.Id] = draft.NodeKey;
            foreach (var child in draft.Children.OrderBy(c => c.SortOrder))
            {
                var converted = AddNode(child, node);
                node.Children.Add(converted);
            }
            return node;
        }
        foreach (var root in document.Roots.OrderBy(r => r.SortOrder)) AddNode(root, null);

        using var db = factory.Create();
        var lineage = DataHelpers.LoadLineage(db, document.TargetMachineId);
        var rendered = new List<(string, RenderedManual)>();
        var issues = new List<Issue>();
        foreach (var language in languages)
        {
            var options = new RenderOptions
            {
                GlobalVariables = settings.GlobalVariables(),
                AssetExists = assets.Exists,
                Translations = language == ManualLanguages.Source ? null : TranslationService.CreateLookup(db, language),
            };
            var result = new ManualRenderer(new DraftModuleStore(modules)).Render(manual, lineage, options);
            rendered.Add((language, result.Manual));
            // Completeness issues seen while rendering (missing variables, pictures, translations, pending text) are part of
            // the release contract; dropping them here let an incomplete draft reach a formal Word. The temporary node id is
            // mapped back to the draft's node key so a review confirmation has one stable identity per issue.
            foreach (var issue in result.Issues)
            {
                var mapped = issue.NodeId is int nodeId && nodeKeys.TryGetValue(nodeId, out var nodeKey)
                    ? issue with { NodeKey = nodeKey }
                    : issue;
                if (!issues.Any(existing => existing.Code == mapped.Code && existing.Message == mapped.Message
                                            && existing.NodeKey == mapped.NodeKey))
                    issues.Add(mapped);
            }
        }
        var segments = ManualSegments.Collect(manual, lineage, new DraftModuleStore(modules),
                new RenderOptions { GlobalVariables = settings.GlobalVariables(), AssetExists = assets.Exists })
            .Select(segment => segment.Text)
            .ToList();
        return new DraftRender(manual, rendered, issues, segments);
    }

    public static string RendererIdentityHash() => CanonicalJson.Hash(new
    {
        renderer = "OpenXML SDK DocxExporter",
        version = typeof(DocxExporter).Assembly.GetName().Version?.ToString() ?? "unknown",
        environment = Environment.OSVersion.VersionString,
        fonts = "system-default",
    });
}

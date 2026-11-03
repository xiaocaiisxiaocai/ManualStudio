using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

/// <summary>A source text of a manual that needs translating, with where it is used.</summary>
public sealed record SourceSegment(string Text, SegmentKind Kind, IReadOnlyList<string> Locations, int? FirstNodeId);

/// <summary>
/// Lists every translatable text of a manual exactly as the renderer would look it up (pinned versions, conditions applied,
/// part-list rows excluded), so batch translation and the translation workbench cover precisely what gets exported.
/// </summary>
public static class ManualSegments
{
    public static IReadOnlyList<SourceSegment> Collect(Manual manual, MachineLineage lineage, IModuleSource source, RenderOptions options)
    {
        var recorder = new Recorder();
        new ManualRenderer(source).Render(manual, lineage, new RenderOptions
        {
            GlobalVariables = options.GlobalVariables,
            Date = options.Date,
            Translations = recorder,
        });
        return recorder.Segments();
    }

    private sealed class Recorder : ITranslationLookup, ITranslationContext
    {
        private readonly Dictionary<string, (SegmentKind Kind, List<string> Locations, int? Node)> _seen = new(StringComparer.Ordinal);
        private readonly List<string> _order = [];
        private string _location = "";
        private int? _node;

        public string Language => "collect";

        public void Enter(string location, int? nodeId) => (_location, _node) = (location, nodeId);

        public TranslationHit? Find(string text, SegmentKind kind)
        {
            if (!_seen.TryGetValue(text, out var entry))
            {
                entry = (kind, [], _node);
                _seen[text] = entry;
                _order.Add(text);
            }
            if (!entry.Locations.Contains(_location))
                entry.Locations.Add(_location);
            return null;
        }

        public IReadOnlyList<SourceSegment> Segments() =>
            _order.Select(t => new SourceSegment(t, _seen[t].Kind, _seen[t].Locations, _seen[t].Node)).ToList();
    }
}

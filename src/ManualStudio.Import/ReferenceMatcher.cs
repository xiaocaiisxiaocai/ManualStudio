using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Import;

public enum ImportAction
{
    /// <summary>Use an existing library module instead of the old text.</summary>
    UseLibrary,

    /// <summary>Import the old text as a module of the target machine.</summary>
    ImportAsMachine,

    /// <summary>Import the old text as a new builtin module, reusable by every machine.</summary>
    ImportAsBuiltin,

    Skip,
}

public sealed record SectionMatch(Module Module, double Score);

/// <summary>Compares imported sections with library modules to suggest reusing what already exists.</summary>
public static class ReferenceMatcher
{
    public const double SuggestThreshold = 0.55;

    public static IReadOnlyList<SectionMatch> Candidates(ImportedSection section, IReadOnlyList<Module> modules, int take = 5) =>
        modules
            .Where(m => Compatible(section.Type, m.Type))
            .Select(m => new SectionMatch(m, Score(section, m)))
            .Where(m => m.Score > 0.15)
            .OrderByDescending(m => m.Score)
            .Take(take)
            .ToList();

    public static ImportAction DefaultAction(ImportedSection section, SectionMatch? best) =>
        best is { Score: >= SuggestThreshold } ? ImportAction.UseLibrary
        : section.HasContent ? ImportAction.ImportAsMachine
        : ImportAction.Skip;

    private static bool Compatible(ModuleType section, ModuleType module) =>
        section == module
        || (section is ModuleType.Text or ModuleType.Image && module is ModuleType.Text or ModuleType.Image or ModuleType.Spec or ModuleType.SignalLight or ModuleType.Maintenance or ModuleType.VendorDoc)
        || (section is ModuleType.Maintenance && module is ModuleType.Text)
        || (section is ModuleType.FaultTable && module is ModuleType.SignalLight or ModuleType.Text);

    /// <summary>Title similarity plus content similarity; screens are compared by their element labels.</summary>
    public static double Score(ImportedSection section, Module module)
    {
        var title = TextMatching.BigramSimilarity(section.Title, module.Title);
        var sectionScreens = section.Blocks.OfType<ScreenBlock>().SelectMany(s => s.Elements).Select(e => TextMatching.Normalize(e.Label)).ToHashSet();
        var moduleScreens = module.Blocks.OfType<ScreenBlock>().SelectMany(s => s.Elements).Select(e => TextMatching.Normalize(e.Label)).ToHashSet();
        double content;
        if (sectionScreens.Count > 0 && moduleScreens.Count > 0)
            content = (double)sectionScreens.Intersect(moduleScreens).Count() / sectionScreens.Union(moduleScreens).Count();
        else
            content = TextMatching.BigramSimilarity(Truncate(section.PlainText), Truncate(string.Join("\n", module.Blocks.SelectMany(b => b.Texts()))));
        return section.HasContent ? 0.3 * title + 0.7 * content : title;
    }

    private static string Truncate(string text) => text.Length > 3000 ? text[..3000] : text;
}

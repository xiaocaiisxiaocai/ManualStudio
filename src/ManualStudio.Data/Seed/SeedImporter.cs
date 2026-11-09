using ManualStudio.Core.Content;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;

namespace ManualStudio.Data.Seed;

/// <summary>
/// Loads the builtin library shipped with the app (<c>data/seed</c>):
/// <c>library.json</c> (series, settings, machines, skeletons), <c>modules/*.json</c> and <c>assets/*</c>.
/// Machines, series and skeletons are referenced by code/name so the files stay readable.
/// </summary>
public sealed class SeedImporter(DataContextFactory factory, AssetStore assets)
{
    public sealed class SeedLibrary
    {
        public List<string> Series { get; set; } = [];
        public Dictionary<string, string> Settings { get; set; } = [];
        public List<SeedMachine> Machines { get; set; } = [];
        public List<SeedTemplate> Templates { get; set; } = [];
    }

    public sealed class SeedMachine
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Series { get; set; }
        public string? BaseMachine { get; set; }
        public Dictionary<string, string> Variables { get; set; } = [];
        public List<string> Features { get; set; } = [];
        public List<string> Mechanisms { get; set; } = [];
    }

    public sealed class SeedTemplate
    {
        public string Name { get; set; } = "";
        public string? Series { get; set; }
        public string? Description { get; set; }
        public List<TemplateNode> Nodes { get; set; } = [];
    }

    public sealed class SeedModule
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public ModuleType Type { get; set; }
        public ModuleScope Scope { get; set; }
        public string? Series { get; set; }
        public string? Machine { get; set; }
        public int SortOrder { get; set; }
        /// <summary>Optional explicit six-chapter classification. Null keeps legacy data unchanged; zero is explicit.</summary>
        public int? Chapter { get; set; }
        public Condition? Condition { get; set; }
        public string? Notes { get; set; }
        public List<Block> Blocks { get; set; } = [];
    }

    public sealed class SeedLabels
    {
        public List<string> OcrIgnore { get; set; } = [];
        public List<LabelEntry> Labels { get; set; } = [];
        public List<LabelPattern> Patterns { get; set; } = [];
    }

    /// <summary>
    /// Loads <c>labels.json</c> (label library, sentence templates, OCR ignore list). Runs separately from <see cref="Import"/>
    /// so databases created before the label library existed get it too.
    /// </summary>
    public void ImportLabels(string seedDirectory)
    {
        var path = Path.Combine(seedDirectory, "labels.json");
        if (!File.Exists(path))
            return;
        var seed = ManualJson.Deserialize<SeedLabels>(File.ReadAllText(path));
        using var db = factory.Create();
        foreach (var entry in seed.Labels)
        {
            entry.Id = 0;
            entry.UpdatedBy = "內建";
            db.LabelEntries.Add(entry);
        }
        foreach (var pattern in seed.Patterns)
        {
            pattern.Id = 0;
            db.LabelPatterns.Add(pattern);
        }
        if (seed.OcrIgnore.Count > 0 && db.Settings.Find(Services.SettingKeys.OcrIgnore) is null)
            db.Settings.Add(new AppSetting { Key = Services.SettingKeys.OcrIgnore, Value = string.Join('\n', seed.OcrIgnore) });
        db.SaveChanges();
    }

    /// <summary>Loads <c>terms.json</c> (the starting term base); runs whenever the term table is empty.</summary>
    public void ImportTerms(string seedDirectory)
    {
        var path = Path.Combine(seedDirectory, "terms.json");
        if (!File.Exists(path))
            return;
        using var db = factory.Create();
        foreach (var term in ManualJson.Deserialize<List<Term>>(File.ReadAllText(path)))
        {
            term.Id = 0;
            term.UpdatedBy = "內建";
            db.Terms.Add(term);
        }
        db.SaveChanges();
    }

    public static string? LocateSeedDirectory(string startDirectory)
    {
        foreach (var candidate in new[] { Path.Combine(startDirectory, "seed") }
            .Concat(Ancestors(startDirectory).Select(d => Path.Combine(d, "data", "seed"))))
        {
            if (File.Exists(Path.Combine(candidate, "library.json")))
                return candidate;
        }
        return null;
    }

    private static IEnumerable<string> Ancestors(string directory)
    {
        for (var dir = new DirectoryInfo(directory); dir is not null; dir = dir.Parent)
            yield return dir.FullName;
    }

    public void Import(string seedDirectory)
    {
        var library = ManualJson.Deserialize<SeedLibrary>(File.ReadAllText(Path.Combine(seedDirectory, "library.json")));
        var modules = Directory.Exists(Path.Combine(seedDirectory, "modules"))
            ? Directory.GetFiles(Path.Combine(seedDirectory, "modules"), "*.json")
                .Order(StringComparer.Ordinal)
                .SelectMany(f => ManualJson.Deserialize<List<SeedModule>>(File.ReadAllText(f)))
                .ToList()
            : [];

        var assetDir = Path.Combine(seedDirectory, "assets");
        if (Directory.Exists(assetDir))
            foreach (var file in Directory.GetFiles(assetDir))
                assets.ImportAs(file, Path.GetFileName(file));

        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();

        var series = library.Series.Select(name => new ProductSeries { Name = name }).ToList();
        db.Series.AddRange(series);
        foreach (var (key, value) in library.Settings)
            db.Settings.Add(new AppSetting { Key = key, Value = value });
        db.SaveChanges();
        int? SeriesId(string? name) => name is null ? null
            : series.FirstOrDefault(s => s.Name == name)?.Id ?? throw new InvalidDataException($"種子資料引用了不存在的系列「{name}」。");

        var machines = new Dictionary<string, Machine>();
        foreach (var seed in library.Machines)
        {
            var machine = new Machine
            {
                Code = seed.Code,
                Name = seed.Name,
                SeriesId = SeriesId(seed.Series),
                Variables = seed.Variables,
                Features = seed.Features,
                Mechanisms = seed.Mechanisms,
            };
            machines[seed.Code] = machine;
            db.Machines.Add(machine);
        }
        db.SaveChanges();
        foreach (var seed in library.Machines.Where(m => m.BaseMachine is not null))
            machines[seed.Code].BaseMachineId = machines.TryGetValue(seed.BaseMachine!, out var baseMachine) ? baseMachine.Id
                : throw new InvalidDataException($"種子資料中機型「{seed.Code}」引用了不存在的基礎機型「{seed.BaseMachine}」。");

        foreach (var seed in library.Templates)
            db.Templates.Add(new ManualTemplate { Name = seed.Name, SeriesId = SeriesId(seed.Series), Description = seed.Description, Nodes = seed.Nodes });
        db.SaveChanges();

        var store = new EfModuleStore(db);
        foreach (var seed in modules)
        {
            var module = store.Add(new Module
            {
                Key = seed.Key,
                Title = seed.Title,
                Type = seed.Type,
                Scope = seed.Scope,
                SeriesId = SeriesId(seed.Series),
                MachineId = seed.Machine is null ? null
                    : machines.TryGetValue(seed.Machine, out var owner) ? owner.Id
                    : throw new InvalidDataException($"種子模組「{seed.Key}」引用了不存在的機型「{seed.Machine}」。"),
                SortOrder = seed.SortOrder,
                Condition = seed.Condition,
                Notes = seed.Notes,
                Blocks = seed.Blocks,
            }, "內建", "內建種子");
            if (seed.Chapter is int chapter)
            {
                if (!Enum.IsDefined(typeof(ManualChapter), chapter))
                    throw new InvalidDataException($"種子模組「{seed.Key}」的章節分類 {chapter} 無效。");
                ManualChapterCatalogService.SetChapter(db, module.Id, (ManualChapter)chapter);
            }
        }
        db.SaveChanges();
        transaction.Commit();
    }
}

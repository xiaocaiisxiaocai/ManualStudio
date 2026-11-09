using System.IO.Compression;
using System.Text;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data.Seed;

/// <summary>Describes a library pack; written as <c>pack.json</c>.</summary>
public sealed record PackManifest(int Format, string AppVersion, DateTime CreatedAt, string? Author,
    int Modules, int Templates, int Labels, int Patterns, int Terms, int Assets);

/// <summary>What importing a pack does (or did) to one kind of content.</summary>
/// <param name="Conflicts">Items that were left as they are or imported under another name; see the report notes.</param>
public sealed record PackCategory(string Name, int Added, int Updated, int Unchanged, int Conflicts);

public sealed record PackReport(PackManifest Manifest, IReadOnlyList<PackCategory> Categories, IReadOnlyList<string> Notes)
{
    public int Changes => Categories.Sum(c => c.Added + c.Updated);
}

/// <summary>
/// Library packs: the shared library (builtin and series modules, skeletons, builtin screen-text descriptions, sentence
/// templates, OCR ignore list, terms and their pictures) as a .zip in the seed layout, to move it to another computer or
/// keep a copy. Machines, manuals and machine-specific content are not included.
/// Importing merges: changed module content gets a new version (the old one stays in the history), module metadata is updated,
/// descriptions keep their old wording in
/// their history, terms only get blanks filled (differing translations are reported), and a skeleton that differs from one
/// with the same name is imported under a new name.
/// </summary>
public sealed class LibraryPackService(DataContextFactory factory, AssetStore assets, string appVersion)
{
    public const int Format = 1;
    private const string ModulesEntry = "modules/library.json";
    private static readonly ILogger Log = AppLog.For("Library");

    public PackManifest Export(string zipPath, string? author)
    {
        using var db = factory.Create();
        var series = db.Series.AsNoTracking().ToList();
        var chapters = ManualChapterCatalogService.ResolveAll(db);
        string? SeriesName(int? id) => id is null ? null : series.FirstOrDefault(s => s.Id == id)?.Name;

        var modules = db.Modules.AsNoTracking().Where(m => m.Scope != ModuleScope.Machine).ToList()
            .OrderBy(m => m.Type).ThenBy(m => m.SortOrder).ThenBy(m => m.Key)
            .Select(m => new SeedImporter.SeedModule
            {
                Key = m.Key,
                Title = m.Title,
                Type = m.Type,
                Scope = m.Scope,
                Series = SeriesName(m.SeriesId),
                SortOrder = m.SortOrder,
                Chapter = (int)chapters.GetValueOrDefault(m.Id),
                Condition = m.Condition,
                Notes = m.Notes,
                Blocks = m.Blocks,
            }).ToList();
        var library = new SeedImporter.SeedLibrary
        {
            Series = series.Select(s => s.Name).ToList(),
            Templates = db.Templates.AsNoTracking().ToList().Select(t => new SeedImporter.SeedTemplate
            {
                Name = t.Name,
                Series = SeriesName(t.SeriesId),
                Description = t.Description,
                Nodes = t.Nodes,
            }).ToList(),
        };
        var labels = new SeedImporter.SeedLabels
        {
            OcrIgnore = (db.Settings.Find(Services.SettingKeys.OcrIgnore)?.Value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList(),
            Labels = db.LabelEntries.AsNoTracking().Where(e => e.Scope == ModuleScope.Builtin).OrderBy(e => e.Id).ToList()
                .Select(e => { e.Id = 0; e.History = []; return e; }).ToList(),
            Patterns = db.LabelPatterns.AsNoTracking().OrderBy(p => p.Priority).ToList().Select(p => { p.Id = 0; return p; }).ToList(),
        };
        var terms = db.Terms.AsNoTracking().OrderBy(t => t.Id).ToList().Select(t => { t.Id = 0; return t; }).ToList();
        var pictures = modules.SelectMany(m => m.Blocks).SelectMany(Pictures).Where(assets.Exists).Distinct().ToList();

        var manifest = new PackManifest(Format, appVersion, DateTime.Now, author, modules.Count, library.Templates.Count,
            labels.Labels.Count, labels.Patterns.Count, terms.Count, pictures.Count);
        var building = zipPath + ".building";
        if (File.Exists(building))
            File.Delete(building);
        try
        {
            using (var zip = ZipFile.Open(building, ZipArchiveMode.Create))
            {
                Write(zip, "pack.json", manifest);
                Write(zip, "library.json", library);
                Write(zip, ModulesEntry, modules);
                Write(zip, "labels.json", labels);
                Write(zip, "terms.json", terms);
                foreach (var picture in pictures)
                    zip.CreateEntryFromFile(assets.GetPath(picture), "assets/" + picture);
            }
            File.Move(building, zipPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(building))
                File.Delete(building);
        }
        Log.LogInformation("导出模块库包 {File}：模块 {Modules}，骨架 {Templates}，释义 {Labels}，句式 {Patterns}，术语 {Terms}，图片 {Assets}",
            Path.GetFileName(zipPath), manifest.Modules, manifest.Templates, manifest.Labels, manifest.Patterns, manifest.Terms, manifest.Assets);
        return manifest;
    }

    /// <summary>What <see cref="Import"/> would do, without changing anything.</summary>
    public PackReport Preview(string zipPath) => Merge(zipPath, apply: false, author: null);

    public PackReport Import(string zipPath, string? author)
    {
        var report = Merge(zipPath, apply: true, author);
        Log.LogInformation("导入模块库包 {File}：{Summary}", Path.GetFileName(zipPath),
            string.Join("；", report.Categories.Select(c => $"{c.Name} 新增 {c.Added} 更新 {c.Updated} 未变 {c.Unchanged} 冲突 {c.Conflicts}")));
        return report;
    }

    private PackReport Merge(string zipPath, bool apply, string? author)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        T? Read<T>(string name) where T : class =>
            zip.GetEntry(name) is { } entry ? ManualJson.Deserialize<T>(new StreamReader(entry.Open(), Encoding.UTF8).ReadToEnd()) : null;
        var manifest = Read<PackManifest>("pack.json") ?? throw new InvalidDataException("这不是 ManualStudio 模块库包（缺少 pack.json）。");
        if (manifest.Format > Format)
            throw new InvalidDataException($"这个模块库包由较新版本的 ManualStudio（{manifest.AppVersion}）导出，请先升级软件。");
        var library = Read<SeedImporter.SeedLibrary>("library.json") ?? new();
        var modules = Read<List<SeedImporter.SeedModule>>(ModulesEntry) ?? [];
        var labels = Read<SeedImporter.SeedLabels>("labels.json") ?? new();
        var terms = Read<List<Term>>("terms.json") ?? [];
        foreach (var term in terms)
        {
            term.Source = term.Source.Trim();
            term.Aliases = term.Aliases.Select(a => a.Trim()).Where(a => a.Length > 0 && a != term.Source)
                .Distinct(StringComparer.Ordinal).ToList();
        }
        var note = $"由模块库包导入（{manifest.CreatedAt:yyyy-MM-dd}，{manifest.Author ?? "未署名"}）";
        var notes = new List<string>();
        var pictureEntries = zip.Entries.Where(e => e.FullName.StartsWith("assets/", StringComparison.Ordinal) && e.Name.Length > 0).ToList();
        ValidatePack(manifest, library, modules, labels, terms, pictureEntries);
        var picturePlans = pictureEntries.Select(entry =>
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var data = memory.ToArray();
            var name = entry.Name;
            if (assets.Exists(name) && !assets.HasContent(name, data))
            {
                name = AssetStore.ContentName(data, Path.GetExtension(name));
                notes.Add($"图片「{entry.Name}」与本机同名图片内容不同，按内容另存为「{name}」，已有手册和历史版本不受影响。");
            }
            if (assets.Exists(name) && !assets.HasContent(name, data))
                throw new InvalidDataException($"图片「{entry.Name}」的内容哈希文件名与本机不同内容冲突，已拒绝导入。");
            return new PackAsset(entry.Name, name, data, !assets.Exists(name));
        }).ToList();
        var assetNames = picturePlans.ToDictionary(p => p.SourceName, p => p.TargetName, StringComparer.OrdinalIgnoreCase);
        RemapPictures(modules, assetNames);
        var newPictures = picturePlans.Count(p => p.IsNew);
        var createdAssets = new List<string>();

        try
        {
            if (apply)
            {
                foreach (var picture in picturePlans.Where(p => p.IsNew))
                {
                    var target = assets.GetPath(picture.TargetName);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (File.Exists(target))
                    {
                        if (!assets.HasContent(picture.TargetName, picture.Data))
                            throw new IOException($"写入图片时发现同名文件已被其他操作改动：{picture.TargetName}");
                        continue;
                    }
                    File.WriteAllBytes(target, picture.Data);
                    createdAssets.Add(target);
                }
            }

            using var db = factory.Create();
            using var transaction = apply ? db.Database.BeginTransaction() : null;

        // Series
        var series = db.Series.ToList();
        var newSeries = library.Series.Distinct().Where(n => series.All(s => s.Name != n)).ToList();
        if (apply && newSeries.Count > 0)
        {
            var added = newSeries.Select(n => new ProductSeries { Name = n }).ToList();
            db.Series.AddRange(added);
            db.SaveChanges();
            series.AddRange(added);
        }
        int? SeriesId(string? name) => name is null ? null : series.FirstOrDefault(s => s.Name == name)?.Id;
        var seriesCategory = new PackCategory("产品系列", newSeries.Count, 0, library.Series.Count - newSeries.Count, 0);

        // Modules: matched by key, scope and series; content changes get a new version and metadata changes are applied in place.
        int moduleAdded = 0, moduleUpdated = 0, moduleSame = 0;
        int chapterAdded = 0, chapterUpdated = 0, chapterSame = 0, chapterConflicts = 0;
        var store = new EfModuleStore(db);
        var existingModules = db.Modules.Where(m => m.Scope != ModuleScope.Machine).ToList();
        var effectiveChapters = ManualChapterCatalogService.ResolveAll(db).ToDictionary(pair => pair.Key, pair => pair.Value);
        var explicitChapters = ReadExplicitChapters(db);
        foreach (var seed in modules.Where(m => m.Scope != ModuleScope.Machine))
        {
            var seriesId = SeriesId(seed.Series);
            var existing = seed.Scope == ModuleScope.Series && seriesId is null ? null
                : existingModules.FirstOrDefault(m => m.Key == seed.Key && m.Scope == seed.Scope && m.SeriesId == seriesId);
            var isNew = existing is null;
            Module? target = existing;
            if (existing is null)
            {
                moduleAdded++;
                if (apply)
                    target = store.Add(new Module
                    {
                        Key = seed.Key,
                        Title = seed.Title,
                        Type = seed.Type,
                        Scope = seed.Scope,
                        SeriesId = seriesId,
                        SortOrder = seed.SortOrder,
                        Condition = seed.Condition,
                        Notes = seed.Notes,
                        Blocks = seed.Blocks,
                    }, author, note);
            }
            else if (ModuleKey(existing.Title, existing.Type, existing.SortOrder, existing.Notes, existing.Blocks, existing.Condition)
                     == ModuleKey(seed.Title, seed.Type, seed.SortOrder, seed.Notes, seed.Blocks, seed.Condition))
            {
                moduleSame++;
            }
            else
            {
                moduleUpdated++;
                if (apply)
                {
                    DataHelpers.ApplyContent(db, existing, seed.Title, seed.Blocks, seed.Condition, author, note);
                    existing.Type = seed.Type;
                    existing.SortOrder = seed.SortOrder;
                    existing.Notes = seed.Notes;
                    db.SaveChanges();
                }
            }

            if (seed.Chapter is not int chapterValue)
            {
                chapterSame++; // Legacy packs intentionally leave the target classification alone.
                continue;
            }
            var incomingChapter = (ManualChapter)chapterValue;
            if (isNew)
            {
                chapterAdded++;
                if (apply)
                {
                    ManualChapterCatalogService.SetChapter(db, target!.Id, incomingChapter);
                    explicitChapters[target.Id] = incomingChapter;
                    effectiveChapters[target.Id] = incomingChapter;
                }
                continue;
            }
            if (explicitChapters.TryGetValue(target!.Id, out var explicitChapter) && explicitChapter == incomingChapter)
            {
                chapterSame++;
                continue;
            }

            var beforeChapter = effectiveChapters.GetValueOrDefault(target.Id);
            try
            {
                ManualChapterCatalogService.SetChapter(db, target.Id, incomingChapter);
                chapterUpdated++;
                explicitChapters[target.Id] = incomingChapter;
                effectiveChapters[target.Id] = incomingChapter;
                notes.Add(beforeChapter == incomingChapter
                    ? $"模块「{target.Title}」{(apply ? "已" : "将")}明确记录为{ChapterLabel(incomingChapter)}。"
                    : $"模块「{target.Title}」归类{(apply ? "已" : "将")}由{ChapterLabel(beforeChapter)}改为{ChapterLabel(incomingChapter)}。");
            }
            catch (InvalidOperationException ex)
            {
                chapterConflicts++;
                notes.Add($"模块「{target.Title}」的包内归类{ChapterLabel(incomingChapter)}与本机绑定冲突，保留本机{ChapterLabel(beforeChapter)}。{ex.Message}");
            }
        }

        // Skeletons: one with the same name but other content is kept, and the pack's comes in under a new name.
        int templateAdded = 0, templateSame = 0, templateConflicts = 0;
        var templates = db.Templates.ToList();
        foreach (var seed in library.Templates)
        {
            var existing = templates.FirstOrDefault(t => t.Name == seed.Name);
            if (existing is not null && existing.SeriesId == SeriesId(seed.Series) && existing.Description == seed.Description
                && ManualJson.Serialize(existing.Nodes) == ManualJson.Serialize(seed.Nodes))
            {
                templateSame++;
                continue;
            }
            var name = seed.Name;
            if (existing is not null)
            {
                name = $"{seed.Name}（{manifest.CreatedAt:yyyy-MM-dd} 导入）";
                templateConflicts++;
                notes.Add($"骨架「{seed.Name}」与本机的不同，以「{name}」导入。");
                if (templates.Any(t => t.Name == name))
                    continue;
            }
            else
            {
                templateAdded++;
            }
            if (apply)
            {
                var template = new ManualTemplate { Name = name, SeriesId = SeriesId(seed.Series), Description = seed.Description, Nodes = seed.Nodes };
                db.Templates.Add(template);
                templates.Add(template);
            }
        }

        // Builtin screen-text descriptions: the pack's wording wins, the old one goes to the entry's history.
        int labelAdded = 0, labelUpdated = 0, labelSame = 0;
        var entries = db.LabelEntries.Where(e => e.Scope == ModuleScope.Builtin).ToList();
        foreach (var seed in labels.Labels)
        {
            var existing = entries.FirstOrDefault(e => e.Label == seed.Label);
            if (existing is null)
            {
                labelAdded++;
                if (apply)
                {
                    seed.Id = 0;
                    seed.Scope = ModuleScope.Builtin;
                    seed.MachineId = null;
                    seed.SeriesId = null;
                    seed.History = [];
                    seed.UpdatedAt = DateTime.Now;
                    seed.UpdatedBy = author;
                    db.LabelEntries.Add(seed);
                }
                continue;
            }
            var aliases = existing.Aliases.Union(seed.Aliases).Where(a => a != existing.Label).ToList();
            var english = string.IsNullOrWhiteSpace(existing.LabelEn) ? seed.LabelEn : existing.LabelEn;
            if (existing.Description == seed.Description && existing.Kind == seed.Kind && aliases.Count == existing.Aliases.Count && english == existing.LabelEn)
            {
                labelSame++;
                continue;
            }
            labelUpdated++;
            if (!apply)
                continue;
            if (existing.Description != seed.Description && existing.Description.Length > 0)
                existing.History = [.. existing.History, new LabelHistory(existing.UpdatedAt, existing.UpdatedBy, existing.Description)];
            existing.Description = seed.Description;
            existing.Kind = seed.Kind;
            existing.Aliases = aliases;
            existing.LabelEn = english;
            existing.UpdatedAt = DateTime.Now;
            existing.UpdatedBy = author;
        }

        // Sentence templates, matched by their regular expression.
        int patternAdded = 0, patternUpdated = 0, patternSame = 0;
        var patterns = db.LabelPatterns.ToList();
        foreach (var seed in labels.Patterns)
        {
            var existing = patterns.FirstOrDefault(p => p.Regex == seed.Regex);
            if (existing is null)
            {
                patternAdded++;
                if (apply)
                {
                    seed.Id = 0;
                    db.LabelPatterns.Add(seed);
                }
            }
            else if (existing.Template == seed.Template && existing.Kind == seed.Kind && existing.Priority == seed.Priority)
            {
                patternSame++;
            }
            else
            {
                patternUpdated++;
                if (apply)
                {
                    existing.Template = seed.Template;
                    existing.Kind = seed.Kind;
                    existing.Priority = seed.Priority;
                }
            }
        }

        // OCR ignore list: union.
        var ignoreSetting = db.Settings.Find(Services.SettingKeys.OcrIgnore);
        var ignore = (ignoreSetting?.Value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var newIgnore = labels.OcrIgnore.Where(i => !ignore.Contains(i)).Distinct().ToList();
        if (apply && newIgnore.Count > 0)
        {
            var value = string.Join('\n', ignore.Concat(newIgnore));
            if (ignoreSetting is null)
                db.Settings.Add(new AppSetting { Key = Services.SettingKeys.OcrIgnore, Value = value });
            else
                ignoreSetting.Value = value;
        }

        // Terms: blanks are filled; a translation that differs from ours is reported, never overwritten.
        int termAdded = 0, termUpdated = 0, termSame = 0, termConflicts = 0;
        var localTerms = db.Terms.ToList();
        foreach (var seed in terms)
        {
            var existing = localTerms.FirstOrDefault(t => t.Source == seed.Source);
            if (existing is null)
            {
                var formConflict = localTerms.SelectMany(t => t.SourceForms.Select(form => (Term: t, Form: form)))
                    .FirstOrDefault(x => seed.SourceForms.Contains(x.Form, StringComparer.Ordinal));
                if (formConflict.Term is not null)
                {
                    termConflicts++;
                    notes.Add($"术语或别名「{formConflict.Form}」已属于本机术语「{formConflict.Term.Source}」，未导入「{seed.Source}」。");
                    continue;
                }
                termAdded++;
                if (apply)
                {
                    seed.Id = 0;
                    seed.UpdatedAt = DateTime.Now;
                    seed.UpdatedBy = author;
                    db.Terms.Add(seed);
                }
                continue;
            }
            var filled = false;
            var conflict = false;
            var translations = new Dictionary<string, string>(existing.Translations);
            foreach (var (language, text) in seed.Translations.Where(t => !string.IsNullOrWhiteSpace(t.Value)))
            {
                if (!translations.TryGetValue(language, out var ours) || string.IsNullOrWhiteSpace(ours))
                {
                    translations[language] = text;
                    filled = true;
                }
                else if (ours != text)
                {
                    conflict = true;
                    notes.Add($"术语「{seed.Source}」的 {language} 译名不同：本机为「{ours}」，包中为「{text}」，保留本机的。");
                }
            }
            var definitions = new Dictionary<string, string>(existing.Definitions);
            foreach (var (language, text) in seed.Definitions.Where(t => !string.IsNullOrWhiteSpace(t.Value)))
            {
                if (!definitions.TryGetValue(language, out var ours) || string.IsNullOrWhiteSpace(ours))
                {
                    definitions[language] = text;
                    filled = true;
                }
            }
            var aliases = existing.Aliases.ToList();
            foreach (var alias in seed.Aliases.Select(a => a.Trim()).Where(a => a.Length > 0 && a != existing.Source).Distinct(StringComparer.Ordinal))
            {
                if (aliases.Contains(alias, StringComparer.Ordinal))
                    continue;
                var aliasOwner = localTerms.Where(t => !ReferenceEquals(t, existing))
                    .FirstOrDefault(t => t.SourceForms.Contains(alias, StringComparer.Ordinal));
                if (aliasOwner is not null)
                {
                    conflict = true;
                    notes.Add($"术语别名「{alias}」已属于本机术语「{aliasOwner.Source}」，未合并到「{existing.Source}」。");
                    continue;
                }
                aliases.Add(alias);
            }
            filled |= aliases.Count != existing.Aliases.Count;
            if (conflict)
                termConflicts++;
            if (filled)
                termUpdated++;
            else if (!conflict)
                termSame++;
            if (apply && filled)
            {
                existing.Translations = translations;
                existing.Definitions = definitions;
                existing.Aliases = aliases;
                existing.UpdatedAt = DateTime.Now;
                existing.UpdatedBy = author;
            }
        }

        if (apply)
        {
            db.SaveChanges();
            transaction!.Commit();
        }
            return new PackReport(manifest,
            [
                new PackCategory("模块", moduleAdded, moduleUpdated, moduleSame, 0),
                new PackCategory("模块归类", chapterAdded, chapterUpdated, chapterSame, chapterConflicts),
                new PackCategory("骨架", templateAdded, 0, templateSame, templateConflicts),
                new PackCategory("画面文字释义", labelAdded, labelUpdated, labelSame, 0),
                new PackCategory("句式模板", patternAdded, patternUpdated, patternSame, 0),
                new PackCategory("OCR 忽略文字", newIgnore.Count, 0, labels.OcrIgnore.Count - newIgnore.Count, 0),
                new PackCategory("术语", termAdded, termUpdated, termSame, termConflicts),
                seriesCategory,
                new PackCategory("图片", newPictures, 0, pictureEntries.Count - newPictures, 0),
            ], notes);
        }
        catch
        {
            foreach (var file in createdAssets)
                if (File.Exists(file))
                    File.Delete(file);
            throw;
        }
    }

    /// <summary>
    /// Content as it matters for comparison: block and element ids differ between databases and are ignored, and so are
    /// the machine-specific scribbles of a screen block — where OCR happened to find a text (its box and score) and the
    /// pixel positions of callouts. Those differ after any re-recognition or on another computer, and including them made
    /// every screen module look changed on every import.
    /// </summary>
    private static string ModuleKey(string title, ModuleType type, int sortOrder, string? notes, List<Block> blocks, Condition? condition)
    {
        var copies = blocks.Select(b => b.Clone()).ToList();
        foreach (var block in copies)
        {
            block.Id = Guid.Empty;
            if (block is ScreenBlock screen)
            {
                screen.OcrTexts = null;
                foreach (var element in screen.Elements)
                {
                    element.Id = Guid.Empty;
                    element.Box = null;
                }
            }
        }
        return $"{title}\n{type}\n{sortOrder}\n{notes}\n{ManualJson.Serialize(copies)}\n{ManualJson.Serialize(condition)}";
    }

    private static Dictionary<int, ManualChapter> ReadExplicitChapters(ManualStudioDbContext db) =>
        db.Settings.AsNoTracking()
            .Where(setting => setting.Key.StartsWith(ManualChapterCatalogService.SettingPrefix))
            .ToList()
            .ToDictionary(
                setting => int.Parse(setting.Key[ManualChapterCatalogService.SettingPrefix.Length..], System.Globalization.CultureInfo.InvariantCulture),
                setting => (ManualChapter)int.Parse(setting.Value, System.Globalization.CultureInfo.InvariantCulture));

    private static string ChapterLabel(ManualChapter chapter) =>
        chapter == ManualChapter.Unclassified ? "「未分类」" : $"「第 {(int)chapter} 章」";

    private static void RemapPictures(IEnumerable<SeedImporter.SeedModule> modules, IReadOnlyDictionary<string, string> names)
    {
        foreach (var block in modules.SelectMany(m => m.Blocks))
        {
            if (block is ImageBlock image && names.TryGetValue(image.Asset, out var imageName))
                image.Asset = imageName;
            else if (block is ScreenBlock { Asset: { } asset } screen && names.TryGetValue(asset, out var screenName))
                screen.Asset = screenName;
        }
    }

    private static void ValidatePack(PackManifest manifest, SeedImporter.SeedLibrary library,
        IReadOnlyList<SeedImporter.SeedModule> modules, SeedImporter.SeedLabels labels, IReadOnlyList<Term> terms,
        IReadOnlyList<ZipArchiveEntry> pictures)
    {
        if (manifest.Modules != modules.Count || manifest.Templates != library.Templates.Count
            || manifest.Labels != labels.Labels.Count || manifest.Patterns != labels.Patterns.Count
            || manifest.Terms != terms.Count || manifest.Assets != pictures.Count)
            throw new InvalidDataException("模块库包的清单数量与实际内容不一致，已拒绝导入。");
        if (modules.Any(m => m.Scope == ModuleScope.Machine))
            throw new InvalidDataException("模块库包不能包含机型专用模块。");
        if (modules.Any(m => m.Chapter is int chapter && !Enum.IsDefined(typeof(ManualChapter), chapter)))
            throw new InvalidDataException("模块库包含有无效的章节分类，已拒绝导入。");
        var knownSeries = library.Series.ToHashSet(StringComparer.Ordinal);
        if (modules.Any(m => m.Scope == ModuleScope.Series && (m.Series is null || !knownSeries.Contains(m.Series))))
            throw new InvalidDataException("模块库包有系列模块引用了清单中不存在的产品系列。");
        if (library.Templates.Any(t => t.Series is not null && !knownSeries.Contains(t.Series)))
            throw new InvalidDataException("模块库包有骨架引用了清单中不存在的产品系列。");
        if (modules.Any(m => string.IsNullOrWhiteSpace(m.Key) || string.IsNullOrWhiteSpace(m.Title))
            || library.Templates.Any(t => string.IsNullOrWhiteSpace(t.Name))
            || labels.Labels.Any(l => string.IsNullOrWhiteSpace(l.Label))
            || labels.Patterns.Any(p => string.IsNullOrWhiteSpace(p.Regex))
            || terms.Any(t => string.IsNullOrWhiteSpace(t.Source)))
            throw new InvalidDataException("模块库包有必填名称为空的内容，已拒绝导入。");
        EnsureUnique(library.Series, s => s, "产品系列");
        EnsureUnique(modules, m => $"{m.Scope}\n{m.Series}\n{m.Key}", "模块");
        EnsureUnique(library.Templates, t => t.Name, "骨架");
        EnsureUnique(labels.Labels, l => l.Label, "画面文字释义");
        EnsureUnique(labels.Patterns, p => p.Regex, "句式模板");
        EnsureUnique(terms, t => t.Source, "术语");
        var duplicateTermForm = terms.SelectMany(t => t.SourceForms.Distinct(StringComparer.Ordinal).Select(form => (t.Source, Form: form)))
            .GroupBy(x => x.Form, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Select(x => x.Source).Distinct(StringComparer.Ordinal).Count() > 1);
        if (duplicateTermForm is not null)
            throw new InvalidDataException($"模块库包内术语原文或别名「{duplicateTermForm.Key}」属于多个术语，已拒绝导入。");
        EnsureUnique(pictures, p => p.Name, "图片", StringComparer.OrdinalIgnoreCase);
        if (pictures.Any(p => p.FullName != "assets/" + p.Name || string.IsNullOrWhiteSpace(p.Name)))
            throw new InvalidDataException("模块库包的图片路径格式不正确。");
    }

    private static void EnsureUnique<T>(IEnumerable<T> values, Func<T, string> key, string category,
        StringComparer? comparer = null)
    {
        if (values.GroupBy(key, comparer ?? StringComparer.Ordinal).Any(g => g.Count() > 1))
            throw new InvalidDataException($"模块库包内有重复的{category}，已拒绝导入。");
    }

    private sealed record PackAsset(string SourceName, string TargetName, byte[] Data, bool IsNew);

    private static IEnumerable<string> Pictures(Block block) => block switch
    {
        ImageBlock image when image.Asset.Length > 0 => [image.Asset],
        ScreenBlock { Asset: { Length: > 0 } asset } => [asset],
        _ => [],
    };

    private static void Write<T>(ZipArchive zip, string name, T value)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(ManualJson.Serialize(value, indented: true));
    }
}

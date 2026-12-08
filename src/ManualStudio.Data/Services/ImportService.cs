using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Export;
using ManualStudio.Import.Word;
using ManualStudio.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data.Services;

/// <summary>What to do with one imported section; <see cref="ModuleId"/> is the library module for <see cref="ImportAction.UseLibrary"/>.</summary>
public sealed record ImportDecision(ImportedSection Section, ImportAction Action, int? ModuleId);

public sealed record ReferenceImportResult(Manual Manual, IReadOnlyList<string> Notes);

/// <summary>Reference import of one old manual (to imitate it) and BOM import from Excel.</summary>
public sealed class ImportService(DataContextFactory factory, AssetStore assets, LibraryService library)
{
    /// <summary>Reads a preview without writing business data or assets. Pictures stay in the returned document.</summary>
    public ImportedDocument ReadDocument(string path, ImportOptions? options = null)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var document = StructureBuilder.Build(WordDocumentReader.Read(path), Path.GetFileName(path), options);
        AppLog.For("Import").LogInformation("参照导入 {File}：{Sections} 节，{Images} 张图片，{Ms} ms", Path.GetFileName(path),
            document.AllSections().Count(), document.Images.Count, AppLog.Since(started));
        return document;
    }

    /// <summary>Library modules the target machine can use, scored against a section.</summary>
    public IReadOnlyList<SectionMatch> Candidates(ImportedSection section, MachineLineage lineage) =>
        ReferenceMatcher.Candidates(section, library.ListVisible(lineage));

    /// <summary>Loads visible library modules once and scores every imported section against them.</summary>
    public Dictionary<ImportedSection, IReadOnlyList<SectionMatch>> MatchAll(ImportedDocument document, MachineLineage lineage)
    {
        var visible = library.ListVisible(lineage);
        var result = new Dictionary<ImportedSection, IReadOnlyList<SectionMatch>>();
        foreach (var section in document.AllSections())
            result[section] = ReferenceMatcher.Candidates(section, visible);
        return result;
    }

    /// <summary>
    /// Builds a manual from the decisions: sections with sub-sections become chapters (their own text becomes a module
    /// inside the chapter), other sections become modules. Values detected once in the old manual fill empty machine variables.
    /// </summary>
    public ReferenceImportResult CreateManual(ImportedDocument document, int machineId, string title, string manualNo,
        IReadOnlyList<ImportDecision> decisions, bool fillVariables, string? author,
        IReadOnlyDictionary<string, string>? modelMappings = null)
    {
        var notes = new List<string>();
        var bySection = decisions.ToDictionary(d => d.Section);
        var usedModelTargets = new Dictionary<string, string>();

        string ResolveModels(string text)
        {
            foreach (var model in document.Models)
            {
                var token = "{" + model.Variable + "}";
                if (!text.Contains(token, StringComparison.Ordinal))
                    continue;
                var replacement = modelMappings is not null && modelMappings.TryGetValue(model.Original, out var mapped)
                    ? mapped?.Trim() ?? "" : document.Models.Count == 1 ? "{型號}" : "";
                if (string.IsNullOrWhiteSpace(replacement))
                    throw new InvalidOperationException($"請先指定舊型號「{model.Original}」要替換成哪個目標型號。多個設備不能自動合併為同一型號。");
                if (replacement.Any(char.IsControl)
                    || replacement != "{型號}" && (replacement.Contains('{') || replacement.Contains('}')))
                    throw new InvalidOperationException($"「{model.Original}」的替換值應為完整目標型號或 {{型號}}，不能包含其他變數或換行。");
                text = text.Replace(token, replacement, StringComparison.Ordinal);
                usedModelTargets[model.Original] = replacement;
            }
            return text;
        }

        // Resolve only content that will actually be used, before any database or asset write. Keep the preview immutable.
        var titles = new Dictionary<ImportedSection, string>();
        var contents = new Dictionary<ImportedSection, List<Block>>();
        foreach (var section in document.AllSections())
        {
            var importsContent = section.HasContent && bySection.TryGetValue(section, out var decision)
                && decision.Action is ImportAction.ImportAsMachine or ImportAction.ImportAsBuiltin;
            titles[section] = section.Children.Count > 0 || importsContent ? ResolveModels(section.Title) : section.Title;
            if (!importsContent)
                continue;
            var blocks = section.Blocks.Select(block => block.Clone()).ToList();
            foreach (var block in blocks)
            {
                if (section.Type != ModuleType.Bom || block is not TableBlock)
                    block.MapTexts(ResolveModels);
            }
            contents[section] = blocks;
        }

        var createdAssets = new List<string>();
        var savedAssets = new Dictionary<string, string>();
        string StorePicture(string source)
        {
            if (savedAssets.TryGetValue(source, out var alreadyStored))
                return alreadyStored;
            if (!document.Images.TryGetValue(source, out var picture))
                return source;
            AssetStore.ValidateBytes(picture.Extension, picture.Data);
            var normalizedData = ImageNormalizer.NormalizeForStorage(picture.Data, picture.Extension);
            var name = AssetStore.ContentName(normalizedData, picture.Extension);
            var path = assets.GetPath(name);
            if (File.Exists(path))
            {
                if (!assets.HasContent(name, normalizedData))
                    throw new InvalidDataException($"圖片「{source}」與現有資產內容不符，已停止匯入。");
                AssetStore.Touch(path);
            }
            else if (AssetStore.WriteAtomically(path, stream => stream.Write(normalizedData), overwrite: false))
            {
                createdAssets.Add(path);
            }
            else if (!assets.HasContent(name, normalizedData))
            {
                throw new InvalidDataException($"圖片「{source}」與現有資產內容不符，已停止匯入。");
            }
            else
            {
                AssetStore.Touch(path);
            }
            savedAssets[source] = name;
            return name;
        }

        try
        {
            using var db = factory.Create();
            using var transaction = db.Database.BeginTransaction();
            var store = new EfModuleStore(db);
            var manual = new Manual { MachineId = machineId, Title = title, ManualNo = manualNo };
            var imported = 0;

            Module? ModuleFor(ImportedSection section, string moduleTitle)
            {
                if (!bySection.TryGetValue(section, out var decision) || decision.Action == ImportAction.Skip || !section.HasContent && decision.Action != ImportAction.UseLibrary)
                    return null;
                if (decision.Action == ImportAction.UseLibrary)
                    return decision.ModuleId is int id ? store.GetModule(id) : null;

                imported++;
                var builtin = decision.Action == ImportAction.ImportAsBuiltin;
                var blocks = contents[section];
                foreach (var block in blocks)
                {
                    if (block is ImageBlock image)
                        image.Asset = StorePicture(image.Asset);
                    else if (block is ScreenBlock { Asset: { } asset } screen)
                        screen.Asset = StorePicture(asset);
                }
                return store.Add(new Module
                {
                    Key = $"{(builtin ? "imp" : $"m{machineId}.imp")}.{Guid.NewGuid():N}"[..(builtin ? 16 : 20)],
                    Title = moduleTitle,
                    Type = section.Type,
                    Scope = builtin ? ModuleScope.Builtin : ModuleScope.Machine,
                    MachineId = builtin ? null : machineId,
                    Blocks = blocks,
                    Notes = $"參照匯入自「{document.FileName}」{section.OriginalNumber} {section.Title}".Trim(),
                }, author, "參照匯入");
            }

            void Add(ImportedSection section, ManualNode? parent, bool numbered)
            {
                if (section.Children.Count == 0)
                {
                    if (ModuleFor(section, titles[section]) is { } module)
                        ManualTree.AddModule(manual, parent, module, numbered);
                    return;
                }
                var chapter = ManualTree.AddChapter(manual, parent, titles[section], numbered);
                if (ModuleFor(section, titles[section] + "概述") is { } intro)
                    ManualTree.AddModule(manual, chapter, intro);
                foreach (var child in section.Children)
                    Add(child, chapter, numbered);
            }

            foreach (var section in document.Sections)
                Add(section, null, numbered: !(section.Level == 1 && section.Title == "前言" && section.OriginalNumber is null));

            db.Manuals.Add(manual);
            db.SaveChanges();

            if (fillVariables)
            {
                var machine = db.Machines.Find(machineId)!;
                var variables = new Dictionary<string, string>(machine.Variables);
                foreach (var (key, values) in document.DetectedValues)
                {
                    if (values.Count > 1)
                        notes.Add($"舊手冊中「{key}」有多個不同的值：{string.Join("、", values)}。已保留各處原值並標為【待確認】，不會以機型變數覆蓋，請依規格或電氣圖逐處核對。");
                    else if (values.Count == 1 && (!variables.ContainsKey(key) || string.IsNullOrWhiteSpace(variables[key])))
                    {
                        variables[key] = values[0];
                        notes.Add($"已依舊手冊填入機型變數「{key}」= {values[0]}。");
                    }
                }
                machine.Variables = variables;
                db.SaveChanges();
            }
            var replaced = document.Replacements.Where(r => document.Models.All(model => model.Variable != r.Variable))
                .GroupBy(r => (r.Original, r.Variable)).ToList();
            if (replaced.Count > 0)
                notes.Insert(0, "解析為變數：" + string.Join("；", replaced.Select(g => $"「{g.Key.Original}」→ {{{g.Key.Variable}}}（{g.Count()} 處）")));
            if (usedModelTargets.Count > 0)
                notes.Insert(0, "型號對應：" + string.Join("；", usedModelTargets.Select(pair => $"「{pair.Key}」→ {pair.Value}")));
            notes.AddRange(document.Findings.Select(finding => finding.Message).Distinct());
            notes.Insert(0, $"已建立手冊，匯入 {imported} 個模組。");
            var result = new ReferenceImportResult(manual, notes);
            transaction.Commit();
            return result;
        }
        catch (Exception original)
        {
            var cleanupErrors = new List<Exception>();
            foreach (var path in createdAssets)
            {
                try { File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { cleanupErrors.Add(error); }
            }
            if (cleanupErrors.Count > 0)
                throw new AggregateException("匯入未完成，部分本次暫存圖片未能清理。", new[] { original }.Concat(cleanupErrors));
            throw;
        }
    }

    /// <summary>Writes a BOM table into the machine's module with the given key (new version when it already exists).</summary>
    public Module ImportBom(int machineId, BomTable table, string key, string title, string? author)
    {
        var block = new TableBlock
        {
            Header = [.. table.Header],
            Rows = table.Rows.Select(r => r.ToList()).ToList(),
            ColumnWeights = table.Header.Count switch
            {
                2 => [30, 70],
                3 => [28, 60, 12],
                _ => [26, 54, 10, 10],
            },
        };
        AppLog.For("Import").LogInformation("导入 BOM：工作表 {Sheet}，{Rows} 行，{Columns} 列 → {Key}", table.Sheet, table.Rows.Count, table.Header.Count, key);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var existing = db.Modules.FirstOrDefault(m => m.Key == key && m.Scope == ModuleScope.Machine && m.MachineId == machineId);
        if (existing is not null)
        {
            if (DataHelpers.ApplyContent(db, existing, existing.Title, [block], existing.Condition, author, $"由 Excel 匯入（{table.Sheet}，{table.Rows.Count} 列）"))
                ManualWriteGuard.InvalidateReferences(db, existing.Id);
            db.SaveChanges();
            transaction.Commit();
            return existing;
        }
        var sortOrder = db.Modules.Where(m => m.Type == ModuleType.Bom).Select(m => (int?)m.SortOrder).Max() ?? 600;
        var created = new EfModuleStore(db).Add(new Module
        {
            Key = key,
            Title = title,
            Type = ModuleType.Bom,
            Scope = ModuleScope.Machine,
            MachineId = machineId,
            SortOrder = sortOrder + 10,
            Blocks = [block],
        }, author, $"由 Excel 匯入（{table.Sheet}，{table.Rows.Count} 列）");
        transaction.Commit();
        return created;
    }

    /// <summary>BOM modules of the machine itself, for choosing which one an import replaces.</summary>
    public IReadOnlyList<Module> MachineBomModules(int machineId)
    {
        using var db = factory.Create();
        return db.Modules.AsNoTracking()
            .Where(m => m.Type == ModuleType.Bom && m.Scope == ModuleScope.Machine && m.MachineId == machineId)
            .OrderBy(m => m.SortOrder)
            .ToList();
    }
}

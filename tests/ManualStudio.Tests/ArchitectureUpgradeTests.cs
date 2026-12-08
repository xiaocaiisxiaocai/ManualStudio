using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class ArchitectureUpgradeTests
{
    private static (string Root, AppPaths Paths, DataContextFactory Factory) CreateTempDb(string prefix)
    {
        var root = Directory.CreateTempSubdirectory(prefix).FullName;
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        var factory = new DataContextFactory(paths);
        return (root, paths, factory);
    }

    private static byte[] FakePng(byte seed) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, seed, 1, 2, 3];

    private static void CleanupDir(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Ef_model_has_no_pending_model_changes()
    {
        var (root, _, factory) = CreateTempDb("arch-model-");
        try
        {
            using var db = factory.Create();
            Assert.False(db.Database.HasPendingModelChanges());
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void Sqlite_enforces_foreign_keys_busy_timeout_wal_and_indexes_after_bootstrap()
    {
        var (root, paths, factory) = CreateTempDb("arch-pragma-");
        try
        {
            DataBootstrap.Initialize(paths, factory, new AssetStore(paths), seedDirectory: null);
            using var db = factory.Create();
            db.Database.OpenConnection();
            var conn = db.Database.GetDbConnection();

            static object? Scalar(System.Data.Common.DbConnection c, string sql)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                return cmd.ExecuteScalar();
            }

            Assert.Equal(1L, Convert.ToInt64(Scalar(conn, "PRAGMA foreign_keys;")));
            Assert.Equal("wal", Convert.ToString(Scalar(conn, "PRAGMA journal_mode;"))?.ToLowerInvariant());
            Assert.Equal(5000L, Convert.ToInt64(Scalar(conn, "PRAGMA busy_timeout;")));

            var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index';";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    indexes.Add(reader.GetString(0));
            }

            Assert.Contains("IX_Modules_Scope_MachineId", indexes);
            Assert.Contains("IX_Modules_BaseModuleId", indexes);
            Assert.Contains("IX_ManualNodes_ManualId_ParentId_SortOrder", indexes);
            Assert.Contains("IX_Snapshots_ManualId_CreatedAt", indexes);
            Assert.Contains("IX_LabelEntries_Scope_MachineId", indexes);
            Assert.Contains("IX_Manuals_TemplateId", indexes);
            Assert.Contains("IX_Templates_SeriesId", indexes);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void Foreign_keys_enforce_restrict_cascade_and_set_null_and_machine_delete_cleans_self_refs()
    {
        var (root, paths, factory) = CreateTempDb("arch-fk-");
        try
        {
            DataBootstrap.Initialize(paths, factory, new AssetStore(paths), seedDirectory: null);

            var machines = new MachineService(factory);
            var library = new LibraryService(factory);
            var manuals = new ManualService(factory, new SettingsService(factory), new AssetStore(paths));
            var sixChapter = new SixChapterManualService(factory);

            var series = machines.AddSeries("S-FK");
            var machine = machines.Save(new Machine { Code = "FK-1", Name = "FK機台", SeriesId = series.Id });
            var baseMod = library.Create(new Module
            {
                Key = "fk.base",
                Title = "基底",
                Scope = ModuleScope.Machine,
                MachineId = machine.Id,
                SeriesId = series.Id,
                Blocks = [new ParagraphBlock { Text = "基底正文" }],
            }, "test");
            var derivedMod = library.Create(new Module
            {
                Key = "fk.derived",
                Title = "派生",
                Scope = ModuleScope.Machine,
                MachineId = machine.Id,
                BaseModuleId = baseMod.Id,
                Blocks = [new ParagraphBlock { Text = "派生正文" }],
            }, "test");

            using (var db = factory.Create())
            {
                db.LabelEntries.Add(new LabelEntry
                {
                    Label = "BTN-1",
                    Kind = ElementKind.Button,
                    Scope = ModuleScope.Machine,
                    MachineId = machine.Id,
                    SeriesId = series.Id,
                    Description = "啟動",
                });
                db.SaveChanges();
            }

            var manual = sixChapter.Create(machine.Id, "FK手冊", "FK-001").Manual;
            var reloaded = manuals.Load(manual.Id)!;
            manuals.AddLibraryModule(reloaded, reloaded.Roots.First(), 0, derivedMod.Id);

            // 1. RESTRICT: deleting a module referenced by ManualNode or BaseModuleId must fail at SQLite FK level.
            using (var db = factory.Create())
            {
                Assert.Throws<SqliteException>(() => db.Modules.Where(m => m.Id == derivedMod.Id).ExecuteDelete());
                Assert.Throws<SqliteException>(() => db.Modules.Where(m => m.Id == baseMod.Id).ExecuteDelete());
            }

            // 2. SET NULL: deleting ProductSeries nulls out SeriesId on Modules and LabelEntries without losing rows.
            using (var db = factory.Create())
            {
                db.Series.Where(s => s.Id == series.Id).ExecuteDelete();
                Assert.Null(db.Modules.AsNoTracking().Single(m => m.Id == baseMod.Id).SeriesId);
                Assert.Null(db.LabelEntries.AsNoTracking().Single(l => l.Label == "BTN-1").SeriesId);
            }

            // 3. MachineService.Delete succeeds even when the machine owns both a base module and a derived module,
            //    and machine deletion removes its machine-scoped label entries cleanly.
            manuals.Delete(manual.Id);
            Assert.Null(machines.Delete(machine.Id));
            using (var db = factory.Create())
            {
                Assert.Empty(db.Modules.AsNoTracking().Where(m => m.Id == baseMod.Id || m.Id == derivedMod.Id));
                Assert.Empty(db.LabelEntries.AsNoTracking().Where(l => l.Label == "BTN-1"));
            }
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void Legacy_database_with_dangling_foreign_keys_migrates_cleanly_to_latest_schema()
    {
        var (root, paths, factory) = CreateTempDb("arch-legacy-");
        try
        {
            // Step 1: Migrate only up to the previous migration (before AddForeignKeysAndIndexes).
            using (var db = factory.Create())
            {
                var migrator = db.Database.GetService<IMigrator>();
                migrator.Migrate("20261111072121_RemoveTermBase");
            }

            // Step 2: Inject legacy rows with dangling optional foreign keys (simulating pre-FK databases).
            using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA foreign_keys = OFF;
                    INSERT INTO Machines (Id, Code, Name, SeriesId, Features, Mechanisms, Variables, CreatedAt, UpdatedAt)
                    VALUES (10, 'LEG-1', '舊機台', 99999, '[]', '[]', '{}', '2025-01-01 00:00:00', '2025-01-01 00:00:00');
                    INSERT INTO Templates (Id, Name, SeriesId, Description, Nodes)
                    VALUES (20, '舊骨架', 99999, '', '[]');
                    INSERT INTO Manuals (Id, MachineId, TemplateId, Title, ManualNo, Version, CreatedAt, UpdatedAt)
                    VALUES (30, 10, 99999, '舊手冊', 'L-1', '1.0', '2025-01-01 00:00:00', '2025-01-01 00:00:00');
                    INSERT INTO Modules (Id, Key, Title, Type, Scope, SeriesId, MachineId, BaseModuleId, BaseVersion, Version, SortOrder, Blocks, UpdatedAt)
                    VALUES (40, 'legacy.mod', '舊模組', 'Text', 'Builtin', 99999, 99999, 99999, NULL, 1, 0, '[]', '2025-01-01 00:00:00');
                    INSERT INTO ManualNodes (Id, ManualId, ParentId, SortOrder, Kind, Title, ModuleId, Mode, Numbered)
                    VALUES (50, 30, 99999, 0, 'Module', '舊節點', 99999, 'Reference', 1);
                    INSERT INTO LabelEntries (Id, Label, Aliases, Kind, Description, Scope, SeriesId, MachineId, History, UpdatedAt)
                    VALUES (60, 'OLD-BTN', '[]', 'Button', '舊釋義', 'Builtin', 99999, 99999, '[]', '2025-01-01 00:00:00');
                    """;
                cmd.ExecuteNonQuery();
            }

            // Step 3: Run full migration + WAL configuration; dangling IDs must be sanitized to NULL with zero data loss.
            using (var db = factory.Create())
            {
                db.Database.Migrate();
                ManualStudioDbContext.ConfigureWal(db);

                Assert.Null(db.Machines.AsNoTracking().Single(m => m.Id == 10).SeriesId);
                Assert.Null(db.Templates.AsNoTracking().Single(t => t.Id == 20).SeriesId);
                Assert.Null(db.Manuals.AsNoTracking().Single(m => m.Id == 30).TemplateId);
                var mod = db.Modules.AsNoTracking().Single(m => m.Id == 40);
                Assert.Null(mod.SeriesId);
                Assert.Null(mod.MachineId);
                Assert.Null(mod.BaseModuleId);
                var node = db.ManualNodes.AsNoTracking().Single(n => n.Id == 50);
                Assert.Null(node.ParentId);
                Assert.Null(node.ModuleId);
                var label = db.LabelEntries.AsNoTracking().Single(l => l.Id == 60);
                Assert.Null(label.SeriesId);
                Assert.Null(label.MachineId);

                db.Database.OpenConnection();
                using var fkCheck = db.Database.GetDbConnection().CreateCommand();
                fkCheck.CommandText = "PRAGMA foreign_key_check;";
                using var reader = fkCheck.ExecuteReader();
                Assert.False(reader.Read(), "PRAGMA foreign_key_check should report zero violations after migration");
            }
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void Asset_gc_preserves_live_revision_snapshot_logo_and_recent_files_while_deleting_expired_orphans()
    {
        var (root, paths, factory) = CreateTempDb("arch-gc-");
        var calloutsDir = Path.Combine(root, "callouts-test");
        Directory.CreateDirectory(calloutsDir);
        try
        {
            var assets = new AssetStore(paths);
            DataBootstrap.Initialize(paths, factory, assets, seedDirectory: null);
            var settings = new SettingsService(factory);
            var library = new LibraryService(factory);
            var machines = new MachineService(factory);
            var manuals = new ManualService(factory, settings, assets);

            var liveImage = assets.ImportBytes(FakePng(1), ".png");
            var liveScreen = assets.ImportBytes(FakePng(2), ".png");
            var liveElementArt = assets.ImportBytes(FakePng(3), ".png");
            var revisionOnly = assets.ImportBytes(FakePng(4), ".png");
            var snapshotOnly = assets.ImportBytes(FakePng(5), ".png");
            var logoAsset = assets.ImportBytes(FakePng(6), ".png");
            var recentOrphan = assets.ImportBytes(FakePng(7), ".png");
            var expiredOrphan = assets.ImportBytes(FakePng(8), ".png");

            settings.Set(SettingKeys.CoverLogo, logoAsset);

            var machine = machines.Save(new Machine { Code = "GC-1", Name = "GC機台" });
            var mod = library.Create(new Module
            {
                Key = "gc.mod",
                Title = "GC模組",
                Scope = ModuleScope.Builtin,
                Blocks = [new ImageBlock { Asset = revisionOnly }],
            }, "test");
            // Update module so revisionOnly lives ONLY in ModuleRevisions v1.
            mod.Blocks =
            [
                new ImageBlock { Asset = liveImage },
                new ScreenBlock
                {
                    Asset = liveScreen,
                    Elements = [new ScreenElement { Label = "START", ImageAsset = liveElementArt }],
                },
            ];
            library.Save(mod, "test");

            var manual = new SixChapterManualService(factory).Create(machine.Id, "GC手冊", "GC-001").Manual;
            var rendered = new RenderedManual
            {
                Title = "GC手冊",
                ManualNo = "GC-001",
                Version = "1.0",
                MachineCode = "GC-1",
                MachineName = "GC機台",
                Sections =
                [
                    new RenderedSection
                    {
                        Title = "發行章",
                        Blocks = [new ImageBlock { Asset = snapshotOnly }],
                    },
                ],
            };
            manuals.CreateSnapshot(manual, rendered, "正式發行 v1.0");

            var now = DateTime.UtcNow;
            var oldTime = now.AddHours(-48);

            // Backdate ALL referenced files too so we prove reference checks protect them even when old.
            foreach (var name in new[] { liveImage, liveScreen, liveElementArt, revisionOnly, snapshotOnly, logoAsset, expiredOrphan })
            {
                var p = assets.GetPath(name);
                File.SetCreationTimeUtc(p, oldTime);
                File.SetLastWriteTimeUtc(p, oldTime);
            }

            // Create stale and fresh .asset-*.tmp files and callout cache files.
            var staleTmp = Path.Combine(paths.AssetsDir, ".asset-stale.tmp");
            var freshTmp = Path.Combine(paths.AssetsDir, ".asset-fresh.tmp");
            File.WriteAllBytes(staleTmp, [1, 2, 3]);
            File.WriteAllBytes(freshTmp, [1, 2, 3]);
            File.SetCreationTimeUtc(staleTmp, now.AddHours(-3));
            File.SetLastWriteTimeUtc(staleTmp, now.AddHours(-3));

            var staleCallout = Path.Combine(calloutsDir, "old.png");
            var freshCallout = Path.Combine(calloutsDir, "new.png");
            File.WriteAllBytes(staleCallout, [1, 2, 3]);
            File.WriteAllBytes(freshCallout, [1, 2, 3]);
            File.SetCreationTimeUtc(staleCallout, now.AddDays(-10));
            File.SetLastWriteTimeUtc(staleCallout, now.AddDays(-10));

            var gc = new AssetGarbageCollector(paths, factory);

            // Dry-run preview must report accurately without deleting anything.
            var preview = gc.Preview(AssetGarbageCollector.DefaultGracePeriod, now, calloutsDir);
            Assert.False(preview.AbortedOnError);
            Assert.Equal(8, preview.ScannedFiles);
            Assert.Equal(6, preview.ReferencedFiles);
            Assert.Equal(1, preview.DeletedFiles);
            Assert.Equal(1, preview.SkippedRecent);
            Assert.Equal(1, preview.CleanedTempFiles);
            Assert.Equal(1, preview.CleanedCalloutFiles);
            Assert.True(File.Exists(assets.GetPath(expiredOrphan)));
            Assert.True(File.Exists(staleTmp));
            Assert.True(File.Exists(staleCallout));

            // Actual collection deletes only expired unreferenced files and expired temp/callout files.
            var report = gc.Collect(AssetGarbageCollector.DefaultGracePeriod, now, calloutsDir);
            Assert.False(report.AbortedOnError);
            Assert.Equal(1, report.DeletedFiles);
            Assert.True(report.DeletedBytes > 0);
            Assert.Equal(1, report.SkippedRecent);
            Assert.Equal(1, report.CleanedTempFiles);
            Assert.Equal(1, report.CleanedCalloutFiles);

            Assert.False(File.Exists(assets.GetPath(expiredOrphan)));
            Assert.False(File.Exists(staleTmp));
            Assert.False(File.Exists(staleCallout));

            Assert.True(File.Exists(assets.GetPath(liveImage)));
            Assert.True(File.Exists(assets.GetPath(liveScreen)));
            Assert.True(File.Exists(assets.GetPath(liveElementArt)));
            Assert.True(File.Exists(assets.GetPath(revisionOnly)));
            Assert.True(File.Exists(assets.GetPath(snapshotOnly)));
            Assert.True(File.Exists(assets.GetPath(logoAsset)));
            Assert.True(File.Exists(assets.GetPath(recentOrphan)));
            Assert.True(File.Exists(freshTmp));
            Assert.True(File.Exists(freshCallout));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void Asset_gc_fails_closed_and_deletes_zero_files_when_snapshot_json_is_corrupt()
    {
        var (root, paths, factory) = CreateTempDb("arch-gc-failclosed-");
        try
        {
            var assets = new AssetStore(paths);
            DataBootstrap.Initialize(paths, factory, assets, seedDirectory: null);
            var machines = new MachineService(factory);
            var manuals = new ManualService(factory, new SettingsService(factory), assets);
            var machine = machines.Save(new Machine { Code = "FC-1", Name = "FC機台" });
            var manual = new SixChapterManualService(factory).Create(machine.Id, "FC手冊", "FC-001").Manual;

            var expiredOrphan = assets.ImportBytes(FakePng(11), ".png");
            var orphanPath = assets.GetPath(expiredOrphan);
            var oldTime = DateTime.UtcNow.AddDays(-5);
            File.SetCreationTimeUtc(orphanPath, oldTime);
            File.SetLastWriteTimeUtc(orphanPath, oldTime);

            // Corrupt a snapshot record directly in SQLite so reference scanning throws.
            using (var db = factory.Create())
            {
                db.Snapshots.Add(new ManualSnapshot
                {
                    ManualId = manual.Id,
                    Version = "1.0",
                    Content = "{corrupt-json",
                    Note = "corrupt",
                });
                db.SaveChanges();
            }

            var gc = new AssetGarbageCollector(paths, factory);
            var report = gc.Collect(TimeSpan.Zero, DateTime.UtcNow, calloutCacheDir: Path.Combine(root, "none"));

            Assert.True(report.AbortedOnError);
            Assert.Equal(0, report.DeletedFiles);
            Assert.True(File.Exists(orphanPath));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task Asset_gc_preview_protects_auto_backups_and_reused_assets_and_respects_manual_confirmation()
    {
        var (root, paths, factory) = CreateTempDb("arch-gc-manual-");
        try
        {
            var assets = new AssetStore(paths);
            DataBootstrap.Initialize(paths, factory, assets, seedDirectory: null);
            var settings = new SettingsService(factory);
            var backups = new BackupService(paths, factory, "1.1.0");
            var library = new LibraryService(factory);

            // 1. Asset referenced in a daily auto-backup must survive GC even after removed from live DB.
            var backedUpAsset = assets.ImportBytes(FakePng(12), ".png");
            var mod = library.Create(new Module
            {
                Key = "custom.gc.backup",
                Title = "備份保護測試",
                Blocks = [new ImageBlock { Asset = backedUpAsset }],
            }, "test");
            backups.AutoBackup(new DateTime(2026, 12, 7, 9, 0, 0));
            Assert.Null(library.Delete(mod.Id));
            var backedUpPath = assets.GetPath(backedUpAsset);
            var oldTime = DateTime.UtcNow.AddDays(-3);
            File.SetCreationTimeUtc(backedUpPath, oldTime);
            File.SetLastWriteTimeUtc(backedUpPath, oldTime);

            // 2. Expired unreferenced orphan is reported by Preview without deleting it.
            var orphan = assets.ImportBytes(FakePng(13), ".png");
            var orphanPath = assets.GetPath(orphan);
            File.SetCreationTimeUtc(orphanPath, oldTime);
            File.SetLastWriteTimeUtc(orphanPath, oldTime);

            // 3. Re-importing an expired identical asset touches its timestamp so 24h grace protects it.
            var reused = assets.ImportBytes(FakePng(14), ".png");
            var reusedPath = assets.GetPath(reused);
            File.SetCreationTimeUtc(reusedPath, oldTime);
            File.SetLastWriteTimeUtc(reusedPath, oldTime);
            var reusedAgain = assets.ImportBytes(FakePng(14), ".png");
            Assert.Equal(reused, reusedAgain);
            Assert.True(File.GetLastWriteTimeUtc(reusedPath) > DateTime.UtcNow.AddMinutes(-5));

            var gc = new AssetGarbageCollector(paths, factory);
            var preview = gc.Preview(TimeSpan.FromHours(24), DateTime.UtcNow, calloutCacheDir: Path.Combine(root, "none"));
            Assert.False(preview.AbortedOnError);
            Assert.Equal(1, preview.DeletedFiles);
            Assert.True(preview.SkippedRecent >= 1);
            Assert.True(File.Exists(orphanPath));
            Assert.True(File.Exists(backedUpPath));
            Assert.True(File.Exists(reusedPath));

            var collected = gc.Collect(TimeSpan.FromHours(24), DateTime.UtcNow, calloutCacheDir: Path.Combine(root, "none"));
            Assert.False(collected.AbortedOnError);
            Assert.Equal(1, collected.DeletedFiles);
            Assert.False(File.Exists(orphanPath));
            Assert.True(File.Exists(backedUpPath));
            Assert.True(File.Exists(reusedPath));
            Assert.True(collected.ReferencedFiles <= collected.ScannedFiles);
            await Task.CompletedTask;
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void Markdown_keys_move_snap_backspace_and_delete_treat_field_tokens_as_atomic_pills()
    {
        const string plain = "使用 {電源} 供電";
        // Right arrow hops across {電源} (3..7) in one keypress; Left arrow hops back in one keypress.
        Assert.Equal(3, MarkdownKeys.Move(plain, 2, +1));
        Assert.Equal(7, MarkdownKeys.Move(plain, 3, +1));
        Assert.Equal(8, MarkdownKeys.Move(plain, 7, +1));
        Assert.Equal(7, MarkdownKeys.Move(plain, 8, -1));
        Assert.Equal(3, MarkdownKeys.Move(plain, 7, -1));
        Assert.Equal(2, MarkdownKeys.Move(plain, 3, -1));

        // Adjacent pills hop cleanly between edges.
        const string adjacent = "{型號}{電源}";
        Assert.Equal(4, MarkdownKeys.Move(adjacent, 0, +1));
        Assert.Equal(8, MarkdownKeys.Move(adjacent, 4, +1));
        Assert.Equal(4, MarkdownKeys.Move(adjacent, 8, -1));
        Assert.Equal(0, MarkdownKeys.Move(adjacent, 4, -1));

        // Heading prefix + pill keeps caret after "## ".
        const string heading = "## {型號}";
        Assert.Equal(7, MarkdownKeys.Move(heading, 3, +1));
        Assert.Equal(3, MarkdownKeys.Move(heading, 7, -1));

        // Snap allows resting cleanly on pill edges, and ejects interior offsets to edges.
        Assert.Equal(3, MarkdownKeys.Snap(plain, 2, 3));
        Assert.Equal(7, MarkdownKeys.Snap(plain, 8, 7));
        Assert.Equal(7, MarkdownKeys.Snap(plain, 3, 4));
        Assert.Equal(3, MarkdownKeys.Snap(plain, 7, 6));

        // Backspace & Delete remove the entire {電源} pill atomically, including cleaning empty bold marks.
        var backPlain = MarkdownKeys.Backspace(plain, 7);
        Assert.NotNull(backPlain);
        Assert.Equal("使用  供電", backPlain.Value.Text);
        Assert.Equal(3, backPlain.Value.Caret);

        var delPlain = MarkdownKeys.Delete(plain, 3);
        Assert.NotNull(delPlain);
        Assert.Equal("使用  供電", delPlain.Value.Text);
        Assert.Equal(3, delPlain.Value.Caret);

        const string boldPill = "**{電源}**";
        var backBold = MarkdownKeys.Backspace(boldPill, boldPill.Length);
        Assert.NotNull(backBold);
        Assert.Equal("", backBold.Value.Text);
        Assert.Equal(0, backBold.Value.Caret);

        var delBold = MarkdownKeys.Delete(boldPill, 0);
        Assert.NotNull(delBold);
        Assert.Equal("", delBold.Value.Text);
        Assert.Equal(0, delBold.Value.Caret);
    }

    [Fact]
    public async Task MarkdownTextBox_renders_field_pills_and_filling_updates_pill_live_without_exposing_braces()
    {
        var root = Directory.CreateTempSubdirectory("arch-pills-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, root);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                using var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var window = new Window { Width = 800, Height = 500 };
                var dialogs = new AutoDialogs(new DialogService(window));
                services.Dialogs = dialogs;

                var values = new Dictionary<string, string>
                {
                    ["型號"] = "M-900",
                    ["電源"] = "380V",
                };
                var blocks = new List<Block>
                {
                    new SubheadingBlock { Text = "{型號} 操作" },
                    new ParagraphBlock { Text = "電源：**{電源}**，氣壓：{氣壓}" },
                };
                var editorVm = new ModuleEditorViewModel(services, ModuleType.Text, "標題", blocks, null, "",
                    lineage: services.Machines.Lineage(services.Machines.List().First().Id),
                    displayValues: values, preserveAutomaticFields: true);
                var run = Assert.IsType<TextRunBlockViewModel>(Assert.Single(editorVm.Blocks));

                var box = new MarkdownTextBox { DataContext = run };
                window.Content = box;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                box.Editor.TextArea.TextView.EnsureVisualLines();
                Dispatcher.UIThread.RunJobs();

                var pills = box.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Classes.Contains("field-pill"))
                    .ToDictionary(b => (string)b.Tag!, b => b);

                Assert.Equal(3, pills.Count);
                Assert.Contains("field-pill-filled", pills["型號"].Classes);
                Assert.Equal("M-900", Assert.IsType<TextBlock>(pills["型號"].Child).Text);

                Assert.Contains("field-pill-filled", pills["電源"].Classes);
                var powerText = Assert.IsType<TextBlock>(pills["電源"].Child);
                Assert.Equal("380V", powerText.Text);
                Assert.Equal(FontWeight.Bold, powerText.FontWeight);

                Assert.Contains("field-pill-missing", pills["氣壓"].Classes);
                Assert.Equal("待填：氣壓", Assert.IsType<TextBlock>(pills["氣壓"].Child).Text);

                // Filling the missing pill updates the visual pill live while keeping exact {氣壓} in the source text.
                dialogs.NextText = "0.6 MPa";
                await run.FillFieldAsync("氣壓");
                Dispatcher.UIThread.RunJobs();
                box.Editor.TextArea.TextView.EnsureVisualLines();
                Dispatcher.UIThread.RunJobs();

                var updatedAirPill = box.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Classes.Contains("field-pill") && Equals(b.Tag, "氣壓"));
                Assert.Contains("field-pill-filled", updatedAirPill.Classes);
                Assert.Equal("0.6 MPa", Assert.IsType<TextBlock>(updatedAirPill.Child).Text);
                Assert.Contains("{氣壓}", run.Markdown);

                var built = editorVm.BuildBlocks();
                Assert.Equal(["{型號} 操作", "電源：**{電源}**，氣壓：{氣壓}"], built.SelectMany(b => b.Texts()));
                Assert.Equal("0.6 MPa", editorVm.FilledValues["氣壓"]);

                // Verify SettingsViewModel manual asset cleanup prompts before deleting and respects cancel.
                var expired = services.Assets.ImportBytes(FakePng(13), ".png");
                var expiredPath = services.Assets.GetPath(expired);
                var oldUtc = DateTime.UtcNow.AddDays(-2);
                File.SetCreationTimeUtc(expiredPath, oldUtc);
                File.SetLastWriteTimeUtc(expiredPath, oldUtc);
                var settingsVm = new SettingsViewModel(services);
                settingsVm.Activate();
                dialogs.NextConfirm = false;
                await settingsVm.CleanupUnusedAssetsCommand.ExecuteAsync(null);
                Assert.True(File.Exists(expiredPath));
                Assert.Contains("已取消", settingsVm.BackupStatus);

                dialogs.NextConfirm = true;
                await settingsVm.CleanupUnusedAssetsCommand.ExecuteAsync(null);
                Assert.False(File.Exists(expiredPath));
                Assert.Contains("清理完成", settingsVm.BackupStatus);

                window.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            CleanupDir(root);
        }
    }
}

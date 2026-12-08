using Avalonia.Headless;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditFieldOwnershipTests
{
    [Theory]
    [InlineData("手冊編號", "CUSTOM-001")]
    [InlineData("公司電話", "02-12345678")]
    [InlineData("電源", "380V")]
    public async Task Inline_missing_fields_are_saved_to_their_owner_and_remain_live(string key, string value)
    {
        await WithServices(async services =>
        {
            var machine = services.Machines.List().First();
            machine.Variables.Remove(key);
            services.Machines.Save(machine);
            services.Settings.Set("var." + key, null);
            var manual = CreateManual(services, machine.Id, key);
            var main = new MainViewModel(services);
            main.OpenWorkbench(manual.Id);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var section = workbench.ManualPreview.Single();
            await section.AdjustCommand.ExecuteAsync(null);
            var editor = Assert.IsType<ModuleEditorViewModel>(section.Editor);
            var run = editor.Blocks.OfType<TextRunBlockViewModel>().Single();
            Assert.Equal($"資料：{{{key}}}。", run.Markdown);
            Assert.Null(run.ResolveField(key));
            ((AutoDialogs)services.Dialogs).NextText = value;
            await run.FillFieldAsync(key);
            Assert.Equal(value, run.ResolveField(key));
            await section.SaveCommand.ExecuteAsync(null);

            Assert.False(workbench.HasUnsavedChanges);
            var stored = services.Manuals.Load(manual.Id)!;
            var actual = services.Machines.Get(machine.Id)!.Variables;
            if (key == "手冊編號")
            {
                Assert.Equal(value, stored.ManualNo);
                Assert.Equal(value, workbench.ManualNo);
                Assert.DoesNotContain("手冊編號", actual.Keys);
                Assert.DoesNotContain(workbench.Issues, issue => issue.Issue.Code == "manual.no-number");
            }
            else if (key == "公司電話")
            {
                Assert.Equal(value, services.Settings.GlobalVariables()[key]);
                Assert.DoesNotContain(key, actual.Keys);
                services.Settings.Set("var." + key, "GLOBAL-UPDATED");
                Assert.Contains("GLOBAL-UPDATED", services.Manuals.Render(stored).Manual.AllSections().Single().Blocks.Single().Texts().Single());
            }
            else Assert.Equal(value, actual[key]);
            Assert.Contains("{" + key + "}", services.Manuals.LoadNodeContent(stored.Nodes.Single())!.Blocks.Single().Texts().Single());
        });
    }

    [Fact]
    public async Task Fill_issue_stores_company_data_once_instead_of_a_machine_override()
    {
        await WithServices(async services =>
        {
            var machine = services.Machines.List().First();
            services.Settings.Set("var.公司電話", null);
            var manual = CreateManual(services, machine.Id, "公司電話");
            var main = new MainViewModel(services);
            main.OpenWorkbench(manual.Id);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var issue = workbench.Issues.Single(item => item.Issue.Missing.Contains("公司電話"));
            ((AutoDialogs)services.Dialogs).NextText = "COMPANY-TEL";
            await workbench.FillIssueCommand.ExecuteAsync(issue);
            Assert.Equal("COMPANY-TEL", services.Settings.GlobalVariables()["公司電話"]);
            Assert.DoesNotContain("公司電話", services.Machines.Get(machine.Id)!.Variables.Keys);
            Assert.DoesNotContain(workbench.Issues, item => item.Issue.Missing.Contains("公司電話"));
        });
    }

    [Fact]
    public async Task Field_writes_are_atomic_and_do_not_change_the_manual_token_on_failure()
    {
        await WithServices(services =>
        {
            var machine = services.Machines.List().First();
            var manual = CreateManual(services, machine.Id, "手冊編號");
            var originalToken = manual.UpdatedAt;
            var factory = new DataContextFactory(services.Paths);
            // Known globals are routed to Settings even when no previous value exists.
            services.Settings.Set("var.公司郵箱", null);
            using (var db = factory.Create())
            {
                db.Database.ExecuteSqlRaw("CREATE TRIGGER audit_no_global BEFORE INSERT ON Settings WHEN NEW.Key='var.公司郵箱' BEGIN SELECT RAISE(ABORT,'field failure'); END;");
            }
            Assert.Throws<DbUpdateException>(() => services.Fields.Save(manual, new Dictionary<string, string>
            {
                ["手冊編號"] = "NOT-COMMITTED", ["公司郵箱"] = "test@example.invalid", ["audit-value"] = "NO",
            }));
            Assert.Equal("", manual.ManualNo);
            Assert.Equal(originalToken, manual.UpdatedAt);
            Assert.Equal("", services.Manuals.Load(manual.Id)!.ManualNo);
            Assert.DoesNotContain("audit-value", services.Machines.Get(machine.Id)!.Variables.Keys);
            return Task.CompletedTask;
        });
    }

    private static Manual CreateManual(AppServices services, int machineId, string key)
    {
        var manual = new Manual { MachineId = machineId, Title = "欄位測試", ManualNo = key == "手冊編號" ? "" : "N" };
        using (var db = new DataContextFactory(services.Paths).Create())
        {
            db.Manuals.Add(manual);
            db.SaveChanges();
        }
        services.Manuals.AddNewModule(manual, null, null, ModuleType.Text, "資料", "test",
            [new ParagraphBlock { Text = "資料：{" + key + "}。" }]);
        return manual;
    }

    private static async Task WithServices(Func<AppServices, Task> act)
    {
        var folder = Directory.CreateTempSubdirectory("audit-field-owner-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, folder);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                services.Dialogs = new AutoDialogs(null!);
                await act(services);
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }
}

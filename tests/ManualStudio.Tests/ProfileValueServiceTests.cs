using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Import;
using Microsoft.Data.Sqlite;
using Kind = ManualStudio.Import.VariableDetector.Kind;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class ProfileValueServiceTests
{
    [Fact]
    public void Unify_changes_every_chosen_spelling_everywhere_and_keeps_the_others()
    {
        var data = Directory.CreateTempSubdirectory("profile-values-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            var machine = services.Machines.List().First();
            var manual = services.SixChapterManuals.Create(machine.Id, "統一測試", "NO-1").Manual;

            var own = services.Library.Create(new Module
            {
                Key = $"m{machine.Id}.t.own", Title = "本冊規格", Type = ModuleType.Text, Scope = ModuleScope.Machine, MachineId = machine.Id,
                Blocks =
                [
                    new ParagraphBlock { Text = "本設備使用 220V 電源，控制電路 DC 24V。" },
                    new NoticeBlock { Text = "【待確認】整份參照手冊出現多個電源規格：「220V」、「3相 5線380V」。請核對。" },
                ],
            }, "測試");
            var shared = services.Library.Create(new Module
            {
                Key = "t.shared.power", Title = "共用規格", Type = ModuleType.Text, Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "危險：本設備使用 3相 5線380V 電源，氣壓 0.5MPa，參考 ABC-9000。" }],
            }, "測試");
            manual = services.Manuals.Load(manual.Id)!;
            ManualTree.AddModule(manual, null, own);
            ManualTree.AddModule(manual, null, shared);
            services.Manuals.SaveStructure(manual);
            manual = services.Manuals.Load(manual.Id)!;

            var values = services.Profile.Scan(manual, Kind.Power);
            Assert.Equal(2, values.Count);
            Assert.DoesNotContain(values, v => v.Text.Contains("24"));

            var all = values.Select(v => v.Key).ToHashSet();
            var result = services.Profile.Apply(manual, Kind.Power, all, "3相 5線380V", "測試");

            Assert.Equal(2, result.Replacements);
            Assert.Equal(1, result.Notices);
            Assert.Equal("3相 5線380V", services.Machines.Get(machine.Id)!.Variables["電源"]);
            var texts = services.Manuals.Render(services.Manuals.Load(manual.Id)!).Manual.AllSections()
                .SelectMany(s => s.Blocks).SelectMany(b => b.Texts()).ToList();
            Assert.DoesNotContain(texts, t => t.Contains("220V") || t.Contains("整份參照手冊"));
            Assert.Contains(texts, t => t.Contains("本設備使用 3相 5線380V 電源，控制電路 DC 24V"));
            // The shared module was changed in the library; the model reference is only listed, not touched.
            Assert.Contains("{電源}", services.Library.Get(shared.Id)!.Blocks.SelectMany(b => b.Texts()).First());
            Assert.Single(services.Profile.Scan(manual, Kind.Model));
            Assert.Equal(["0.5MPa"], services.Profile.Scan(manual, Kind.Air).Select(v => v.Text));

            // Nothing is left to unify; a second run finds no literal supply value.
            Assert.Empty(services.Profile.Scan(services.Manuals.Load(manual.Id)!, Kind.Power));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, previous);
            SqliteConnection.ClearAllPools();
            Directory.Delete(data, true);
        }
    }
}

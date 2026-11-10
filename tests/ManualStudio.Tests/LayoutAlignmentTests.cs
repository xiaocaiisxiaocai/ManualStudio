using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ManualStudio.Core.Content;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class LayoutAlignmentTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Daily_and_maintenance_pages_align_forms_and_keep_controls_inside_the_window()
    {
        var data = Directory.CreateTempSubdirectory("layout-alignment-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                Converters.Assets = services.Assets;
                var window = new MainWindow();
                services.Dialogs = new AutoDialogs(new DialogService(window));
                var machine = services.Machines.List().Single();
                var manual = services.SixChapterManuals.Create(machine.Id,
                    "TRAY式双工位收放板设备 CSZR-103C 操作说明书（用于检查长标题及控件对齐）", "ALIGN-001").Manual;
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                var output = Path.Combine(RepoRoot(), "out", "layout-alignment");
                Directory.CreateDirectory(output);
                var problems = new List<string>();

                foreach (var (width, height) in new[] { (1440, 900), (980, 620), (1920, 1080) })
                {
                    window.Width = width; window.Height = height;
                    main.PageIndex = 0;
                    await main.ReopenCurrentPageAsync();
                    Capture("manual-list");
                    main.OpenWorkbench(manual.Id);
                    Capture("workbench");
                    Assert.True(window.GetVisualDescendants().OfType<WorkbenchView>().Single().FindControl<Border>("DocumentPaper")!.Bounds.Width > (width - 188 - 224) * .85,
                        "Document preview should grow with the available work area.");
                    main.PageIndex = 1;
                    await Task.Yield();
                    foreach (var (index, name) in new[] { (0, "machines"), (1, "machine-defaults"), (2, "library"), (3, "labels"), (4, "settings"), (5, "ocr") })
                    {
                        if (index == 5) main.OpenOcrTool();
                        else main.Maintenance.SelectedIndex = index;
                        await Task.Yield();
                        Dispatcher.UIThread.RunJobs();
                        if (index == 3)
                        {
                            Capture("labels-empty");
                            main.Labels.SelectedEntry = main.Labels.Entries.First();
                        }
                        if (index == 4)
                        {
                            main.Settings.AiEndpoint = "https://ai.example.test/v1";
                            main.Settings.GoogleProxy = "http://127.0.0.1:7890";
                            main.Settings.Author = $"布局测试-{width}";
                            main.Settings.AiStatus = "连接成功，JSON 输出检查通过。请求模型：layout-test；接口返回标识：layout-test。";
                            main.Settings.GoogleStatus = "连接失败：用于检查较长状态信息能否换行，保留此测试文字以观察对齐效果。";
                            Dispatcher.UIThread.RunJobs();
                            var settingsView = window.GetVisualDescendants().OfType<SettingsView>().Single();
                            // Translation and AI are collapsed by default; open them so their fields are laid out and checked too.
                            settingsView.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AdvancedToggle")!.IsChecked = true;
                            Dispatcher.UIThread.RunJobs();
                            window.Width = width == 980 ? 1920 : 980;
                            Dispatcher.UIThread.RunJobs();
                            Assert.Equal("https://ai.example.test/v1", main.Settings.AiEndpoint);
                            Assert.Equal($"布局测试-{width}", main.Settings.Author);
                            Assert.True(main.Settings.HasUnsavedChanges);
                            var firstCard = settingsView.FindControl<Border>("BasicInfoCard")!;
                            var secondCard = settingsView.FindControl<Border>("CompanyInfoCard")!;
                            var firstPoint = firstCard.TranslatePoint(default, window)!.Value;
                            var secondPoint = secondCard.TranslatePoint(default, window)!.Value;
                            if (settingsView.Bounds.Width >= 1100) Assert.Equal(firstPoint.Y, secondPoint.Y);
                            else Assert.True(secondPoint.Y > firstPoint.Y);
                            window.Width = width;
                            Dispatcher.UIThread.RunJobs();
                        }
                        if (index == 5)
                        {
                            main.OcrAccuracy.Segments.Clear();
                            main.OcrAccuracy.Segments.Add(new OcrSegmentViewModel(1, new PixelBox(0, 0, 81, 38),
                                "自动画面\n较长的识别结果，用于检查图片与文字列的排列", .97, "", null, []));
                            main.OcrAccuracy.ExpectedText = "自动画面\n参数设置";
                            main.OcrAccuracy.ReportHeadline = "测试报告：字符准确率 97%";
                            main.OcrAccuracy.ReportLines.Clear();
                            for (var line = 0; line < 15; line++) main.OcrAccuracy.ReportLines.Add($"第 {line + 1} 行：检查较长的比对报告能否在右栏完整显示并滚动。");
                        }
                        Capture(name);
                        if (index == 2)
                        {
                            var advanced = window.GetVisualDescendants().OfType<Expander>().Single(expander => expander.Header as string == "适用范围");
                            advanced.IsExpanded = true;
                            Dispatcher.UIThread.RunJobs();
                            advanced.BringIntoView();
                            Capture("library-applicability");
                            advanced.IsExpanded = false;
                        }
                        if (index == 4)
                        {
                            var view = window.GetVisualDescendants().OfType<SettingsView>().Single();
                            var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First();
                            Dispatcher.UIThread.RunJobs();
                            scroll.Offset = new Vector(0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                            Capture("settings-bottom");
                        }
                    }
                    main.PageIndex = 0;
                    await Task.Yield();
                    main.Manuals.ReferenceImportCommand.Execute(null);
                    Capture("reference-import");

                    void Capture(string name)
                    {
                        Dispatcher.UIThread.RunJobs();
                        var page = window.GetVisualDescendants().OfType<UserControl>().First(control => ReferenceEquals(control.DataContext, main.CurrentPage));
                        foreach (var control in page.GetVisualDescendants().OfType<Control>().Where(control =>
                                     control.IsEffectivelyVisible && control.TemplatedParent is null && control.Bounds.Width > 1
                                     && control is Button or TextBox or ComboBox or CheckBox))
                        {
                            if (control.GetVisualAncestors().OfType<DataGrid>().Any()) continue;
                            var point = control.TranslatePoint(default, window);
                            if (point is null || point.Value.Y + control.Bounds.Height < 0 || point.Value.Y > height) continue;
                            if (point.Value.X < 187 || point.Value.X + control.Bounds.Width > width + 1)
                                problems.Add($"{name}-{width}: {control.GetType().Name} {control.Name} escapes horizontally ({point.Value.X:0.0}, {control.Bounds.Width:0.0}).");
                        }
                        foreach (var grid in page.GetVisualDescendants().OfType<Grid>())
                        foreach (var label in grid.Children.OfType<TextBlock>().Where(label => label.Classes.Contains("form-label")
                                     && label.IsEffectivelyVisible && label.VerticalAlignment == VerticalAlignment.Center))
                        {
                            var field = grid.Children.OfType<Control>().FirstOrDefault(control => Grid.GetRow(control) == Grid.GetRow(label)
                                && Grid.GetColumn(control) == Grid.GetColumn(label) + 1 && control.IsEffectivelyVisible);
                            if (field is null || label.Bounds.Height == 0 || field.Bounds.Height == 0) continue;
                            var a = label.TranslatePoint(new Point(0, label.Bounds.Height / 2), window);
                            var b = field.TranslatePoint(new Point(0, field.Bounds.Height / 2), window);
                            if (a is not null && b is not null && Math.Abs(a.Value.Y - b.Value.Y) > 2)
                                problems.Add($"{name}-{width}: label {label.Text} is {Math.Abs(a.Value.Y - b.Value.Y):0.0}px away from field centre.");
                        }
                        if (name == "reference-import")
                        {
                            var read = page.GetVisualDescendants().OfType<Button>().Single(button => button.Content as string == "读取");
                            var centre = read.TranslatePoint(new Point(0, read.Bounds.Height / 2), window)!.Value.Y;
                            foreach (var check in page.GetVisualDescendants().OfType<CheckBox>())
                                if (Math.Abs(check.TranslatePoint(new Point(0, check.Bounds.Height / 2), window)!.Value.Y - centre) > 2)
                                    problems.Add($"{name}-{width}: option {check.Content} is not vertically aligned with the read button.");
                        }
                        if (name == "settings")
                        {
                            var fields = page.GetVisualDescendants().OfType<TextBox>().ToList();
                            var proxy = fields.Single(field => field.Text == "http://127.0.0.1:7890");
                            var ai = fields.Single(field => field.Text == "https://ai.example.test/v1");
                            var company = fields.Single(field => field.DataContext is VariableRowViewModel row
                                && row.Key == "公司名稱" && field.Text == row.Value);
                            double FieldInset(Control field)
                            {
                                var card = field.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("panel"));
                                return field.TranslatePoint(default, card)!.Value.X;
                            }
                            var x = FieldInset(proxy);
                            if (Math.Abs(FieldInset(ai) - x) > 1 || Math.Abs(FieldInset(company) - x) > 1)
                                problems.Add($"{name}-{width}: company, translation and AI field columns are not aligned.");
                            if (Math.Abs(proxy.Bounds.Width - ai.Bounds.Width) > 1)
                                problems.Add($"{name}-{width}: translation and AI endpoint widths differ.");
                            var view = page.GetVisualDescendants().OfType<SettingsView>().Single();
                            Border Card(string title) => view.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title)
                                .GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("panel"));
                            var basic = Card("基本信息");
                            var companyCard = Card("公司资料");
                            var first = basic.TranslatePoint(default, window)!.Value;
                            var second = companyCard.TranslatePoint(default, window)!.Value;
                            if (view.Bounds.Width >= 1100 && (Math.Abs(first.Y - second.Y) > 1 || second.X <= first.X + 10))
                                problems.Add($"{name}-{width}: wide settings should arrange cards in two aligned columns.");
                            if (view.Bounds.Width < 1100 && (Math.Abs(first.X - second.X) > 1 || second.Y <= first.Y))
                                problems.Add($"{name}-{width}: narrow settings should stack cards vertically.");
                            var right = view.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains("panel"))
                                .Max(border => border.TranslatePoint(new Point(border.Bounds.Width, 0), window)!.Value.X);
                            if (view.TranslatePoint(new Point(view.Bounds.Width, 0), window)!.Value.X - right > 48)
                                problems.Add($"{name}-{width}: settings leave unused width instead of adapting.");
                        }
                        window.CaptureRenderedFrame()!.Save(Path.Combine(output, $"{name}-{width}.png"), new PngBitmapEncoderOptions());
                    }
                }
                File.WriteAllText(Path.Combine(output, "layout-problems.json"), JsonSerializer.Serialize(problems, new JsonSerializerOptions { WriteIndented = true }));
                window.Close();
                Assert.Empty(problems);
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(data, true);
        }
    }

    private static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "ManualStudio.slnx"))) folder = folder.Parent;
        return folder!.FullName;
    }
}

using ManualStudio.Capture;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

/// <summary>Uploading a new picture cannot use OCR omissions as permission to delete a person's explanations.</summary>
public sealed class AuditScreenReplacementTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-screen-retention-").FullName;
    private readonly ManualService _manuals;
    private readonly HmiService _hmi;
    private readonly AssetStore _assets;
    private readonly Manual _manual;
    private const string ScreenTitle = "手動畫面";

    public AuditScreenReplacementTests()
    {
        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        var factory = new DataContextFactory(paths);
        using (var db = factory.Create()) db.Database.Migrate();
        _assets = new AssetStore(paths);
        var settings = new SettingsService(factory);
        _manuals = new ManualService(factory, settings, _assets);
        _hmi = new HmiService(factory, settings, _manuals, new LabelService(factory), _assets);
        var machine = new MachineService(factory).Save(new Machine { Code = "AUD-100", Name = "測試機" });
        _manual = new Manual { MachineId = machine.Id, ManualNo = "AUD-001", Title = "測試手冊" };
        using var write = factory.Create();
        write.Manuals.Add(_manual);
        write.SaveChanges();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private ManualNode AddScreen(List<ScreenElement> elements, string? caption = null, params Block[] extra) =>
        _manuals.AddNewModule(_manual, null, null, ModuleType.Screen, ScreenTitle, "tester",
            [new ScreenBlock
            {
                Asset = _assets.ImportBytes(FakeHmi.Draw(0, 0), ".png"),
                Caption = caption,
                Elements = elements,
            }, .. extra]);

    private ScreenUpload Upload(params OcrText[] texts)
    {
        var image = FakeHmi.Draw(1, 0);
        return new ScreenUpload(ScreenTitle, _assets.ImportBytes(image, ".png"), new CapturedScreen
        {
            Number = 1, Title = ScreenTitle, Image = image, Signature = ImageSignature.Of(image), Texts = texts,
        });
    }

    private ScreenBlock Stored(ManualNode node) => _manuals.LoadNodeContent(node)!.Blocks.OfType<ScreenBlock>().Single();

    private static ScreenElement Button(string label, string description, string? group = null) =>
        new() { Label = label, Description = description, Group = group, Box = new PixelBox(10, 10, 80, 24) };

    [Fact]
    public void Empty_ocr_preserves_all_old_button_instances_and_explanations_for_review()
    {
        var horizontal = Button("JOG+", "使橫移伺服前進。", "橫移伺服");
        horizontal.ImageAsset = _assets.ImportBytes(FakeHmi.Draw(2, 0), ".png");
        var vertical = Button("JOG+", "使升降伺服上升。", "升降伺服");
        var node = AddScreen([horizontal, vertical]);
        var upload = Upload();

        var result = _hmi.ReplaceScreens(_manual, [upload], "tester");

        Assert.Equal(2, result.RetainedElements);
        var screen = Stored(node);
        Assert.Equal(upload.Asset, screen.Asset);
        Assert.Empty(screen.OcrTexts!);
        Assert.Equal(new[] { horizontal.Id, vertical.Id }, screen.Elements.Select(e => e.Id));
        Assert.Equal(new[] { horizontal.Description, vertical.Description }, screen.Elements.Select(e => e.Description));
        Assert.Equal(new[] { horizontal.Group, vertical.Group }, screen.Elements.Select(e => e.Group));
        Assert.All(screen.Elements, e => { Assert.Null(e.Box); Assert.True(e.NeedsReview); });
        Assert.All(screen.Elements, e => Assert.Null(e.ImageAsset));
        Assert.True(_assets.Exists(horizontal.ImageAsset)); // historical content must retain the old file
        Assert.False(horizontal.NeedsReview);
        Assert.False(vertical.NeedsReview);
    }

    [Fact]
    public void Partial_ocr_locates_found_buttons_and_keeps_missed_ones_in_their_previous_order()
    {
        var missedFirst = Button("左側原點", "左側人工說明。");
        var found = Button("右側原點", "右側人工說明。");
        var missedLast = Button("升降原點", "升降人工說明。");
        var node = AddScreen([missedFirst, found, missedLast]);
        var box = new PixelBox(100, 40, 80, 24);
        var upload = Upload(new OcrText(found.Label, .99, box),
            new OcrText("全新按鈕", .95, new PixelBox(100, 90, 80, 24)));

        var result = _hmi.ReplaceScreens(_manual, [upload], "tester");

        Assert.Equal(2, result.RetainedElements);
        var elements = Stored(node).Elements;
        Assert.Equal(new[] { found.Label, "全新按鈕", missedFirst.Label, missedLast.Label }, elements.Select(e => e.Label));
        Assert.Equal(found.Id, elements[0].Id);
        Assert.Equal(found.Description, elements[0].Description);
        Assert.Equal(box, elements[0].Box);
        Assert.False(elements[0].NeedsReview);
        Assert.Equal(new[] { missedFirst.Id, missedLast.Id }, elements.Skip(2).Select(e => e.Id));
        Assert.All(elements.Skip(2), e => { Assert.Null(e.Box); Assert.True(e.NeedsReview); });
    }

    [Fact]
    public void Omitted_paragraph_and_caption_explanations_survive_as_review_rows_without_duplicates()
    {
        var original = Button("已有按鈕", "已有人工說明。");
        var node = AddScreen([original], "標題按鈕：標題中的人工說明。",
            new ParagraphBlock { Text = "段落按鈕：段落中的人工說明。\n另一按鈕：另一段人工說明。" },
            new ParagraphBlock { Text = "操作前請核對設備狀態。" });

        var result = _hmi.ReplaceScreens(_manual, [Upload()], "tester");

        Assert.Equal(4, result.RetainedElements);
        var content = _manuals.LoadNodeContent(node)!;
        var screen = content.Blocks.OfType<ScreenBlock>().Single();
        Assert.Equal(new[] { "已有按鈕", "段落按鈕", "另一按鈕", "標題按鈕" }, screen.Elements.Select(e => e.Label));
        Assert.Equal(new[] { original.Description, "段落中的人工說明。", "另一段人工說明。", "標題中的人工說明。" },
            screen.Elements.Select(e => e.Description));
        Assert.All(screen.Elements, e => Assert.True(e.NeedsReview));
        Assert.Null(screen.Caption);
        Assert.Equal("操作前請核對設備狀態。", Assert.Single(content.Blocks.OfType<ParagraphBlock>()).Text);
        var ids = screen.Elements.Select(e => e.Id).ToArray();

        var repeated = _hmi.ReplaceScreens(_manual, [Upload()], "tester");

        Assert.Equal(4, repeated.RetainedElements);
        Assert.Equal(ids, Stored(node).Elements.Select(e => e.Id));
    }

    [Fact]
    public void An_explicitly_removed_button_is_not_restored_by_later_empty_ocr()
    {
        var remove = Button("不再使用", "經人工核對後移除。");
        var keep = Button("仍然使用", "必須保留的人工說明。");
        var node = AddScreen([remove, keep]);
        _hmi.ReplaceScreens(_manual, [Upload()], "tester");
        var edited = _manuals.LoadNodeContent(node)!;
        edited.Blocks.OfType<ScreenBlock>().Single().Elements.RemoveAll(e => e.Id == remove.Id);
        _manuals.SaveNodeContent(_manual, node, edited.Title, edited.Blocks, edited.Condition, "tester");

        var result = _hmi.ReplaceScreens(_manual, [Upload()], "tester");

        Assert.Equal(1, result.RetainedElements);
        var element = Assert.Single(Stored(node).Elements);
        Assert.Equal(keep.Id, element.Id);
        Assert.Equal(keep.Description, element.Description);
        Assert.True(element.NeedsReview);
    }
}

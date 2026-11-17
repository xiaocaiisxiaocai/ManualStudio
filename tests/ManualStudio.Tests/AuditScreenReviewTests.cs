using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditScreenReviewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-screen-review-").FullName;
    private readonly string? _previousRoot;
    private readonly AppServices _services;

    public AuditScreenReviewTests()
    {
        _previousRoot = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _root);
        _services = AppServices.Create(_ => new FakeChatClient("{}"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _previousRoot);
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private (ModuleEditorViewModel Owner, ScreenBlockViewModel Screen) Editor(ScreenBlock block)
    {
        var owner = new ModuleEditorViewModel(_services, ModuleType.Screen, "手動畫面", [block], null, "");
        return (owner, Assert.IsType<ScreenBlockViewModel>(Assert.Single(owner.Blocks)));
    }

    private static RenderResult Render(ScreenBlock block)
    {
        var store = new InMemoryModuleStore();
        var module = store.Add(new Module
        {
            Key = "hmi.audit", Title = "手動畫面", Type = ModuleType.Screen, Scope = ModuleScope.Builtin, Blocks = [block],
        });
        var manual = new Manual { Title = "測試手冊", ManualNo = "AUDIT-01" };
        ManualTree.AddModule(manual, null, module);
        return new ManualRenderer(store).Render(manual, TestData.Lineage(TestData.Machine(1, "M1")));
    }

    [Fact]
    public void A_review_flag_blocks_release_even_without_an_AI_marker_and_explicit_review_clears_it()
    {
        var (owner, screen) = Editor(new ScreenBlock
        {
            Asset = "screen.png",
            Elements = [new ScreenElement { Label = "原點", Description = "回到原點。", NeedsReview = true }],
        });
        var before = Render(Assert.IsType<ScreenBlock>(Assert.Single(owner.BuildBlocks())));
        var issue = Assert.Single(before.Issues, item => item.Code == "screen.element-unreviewed");
        Assert.True(ReleaseRules.Blocks(issue));
        Assert.False(ReleaseRules.NeedsConfirmation(issue));
        Assert.NotNull(issue.NodeId);
        Assert.Contains("原點", issue.Message);
        Assert.Equal("待确认", new IssueViewModel(issue).Tag);

        var element = Assert.Single(screen.Elements);
        Assert.True(element.CanConfirm);
        element.ConfirmCommand.Execute(null);

        Assert.False(element.NeedsReview);
        Assert.False(element.CanConfirm);
        Assert.DoesNotContain(Render(Assert.IsType<ScreenBlock>(Assert.Single(owner.BuildBlocks()))).Issues, ReleaseRules.Blocks);
    }

    [Fact]
    public void Bulk_AI_confirmation_does_not_confirm_OCR_rows_and_each_can_be_reviewed_or_removed()
    {
        var (owner, screen) = Editor(new ScreenBlock
        {
            Asset = "screen.png",
            Elements =
            [
                new ScreenElement { Label = "AI按鈕", Description = "作用。" + InlineText.PendingMarker, NeedsReview = false },
                new ScreenElement { Label = "低置信按鈕", Description = "作用。" + InlineText.PendingMarker,
                    NeedsReview = true, OcrScore = .5, Box = new PixelBox(1, 1, 20, 10) },
                new ScreenElement { Label = "漏識按鈕", Description = "原有人工作用。", NeedsReview = true, Box = null },
                new ScreenElement { Label = "標題", Description = InlineText.NotElementDraft + "可能是分組。", NeedsReview = true },
            ],
        });

        screen.ConfirmAllDraftsCommand.Execute(null);

        Assert.False(screen.HasPendingDrafts);
        Assert.True(screen.HasNotElements);
        Assert.False(screen.Elements[0].NeedsReview);
        Assert.False(screen.Elements[0].CanConfirm);
        Assert.DoesNotContain(Render(new ScreenBlock { Asset = "screen.png", Elements = [screen.Elements[0].ToElement()] }).Issues,
            ReleaseRules.Blocks);
        Assert.All(screen.Elements.Skip(1), element => Assert.True(element.NeedsReview));
        Assert.Contains(Render(Assert.IsType<ScreenBlock>(Assert.Single(owner.BuildBlocks()))).Issues,
            issue => issue.Code == "screen.element-unreviewed" && ReleaseRules.Blocks(issue));
        screen.Elements[1].ConfirmCommand.Execute(null);
        screen.Elements[2].RemoveCommand.Execute(null);
        var nonButton = screen.Elements.Last();
        Assert.False(nonButton.CanConfirm);
        nonButton.ConfirmCommand.Execute(null);
        Assert.True(nonButton.NeedsReview);
        Assert.True(nonButton.IsNotElement);
        screen.RemoveNotElementsCommand.Execute(null);

        Assert.Equal(2, screen.Elements.Count);
        Assert.All(screen.Elements, element => Assert.False(element.NeedsReview));
        Assert.DoesNotContain(Render(Assert.IsType<ScreenBlock>(Assert.Single(owner.BuildBlocks()))).Issues, ReleaseRules.Blocks);
    }

    [Fact]
    public void Replacing_a_screenshot_clears_old_crop_references_but_preserves_historical_asset_files()
    {
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aZ1kAAAAASUVORK5CYII=");
        var crop = _services.Assets.ImportBytes(bytes, ".png");
        var original = new ScreenBlock
        {
            Asset = "old-screen.png", OcrTexts = [new OcrText("原點", .99, new PixelBox(1, 1, 20, 10))],
            Elements = [new ScreenElement { Label = "原點", Description = "回到原點。", ImageAsset = crop,
                Box = new PixelBox(1, 1, 20, 10), LabelZhCn = "原点" }],
        };
        var (owner, screen) = Editor(original);

        screen.Asset = "new-screen.png";
        var saved = Assert.IsType<ScreenBlock>(Assert.Single(owner.BuildBlocks()));

        Assert.Equal("new-screen.png", saved.Asset);
        Assert.Null(saved.OcrTexts);
        var element = Assert.Single(saved.Elements);
        Assert.Null(element.Box);
        Assert.Null(element.ImageAsset);
        Assert.True(element.NeedsReview);
        Assert.Equal("原点", element.LabelZhCn);
        Assert.Equal(crop, original.Elements[0].ImageAsset);
        Assert.True(_services.Assets.Exists(crop));
        Assert.Equal(bytes, File.ReadAllBytes(_services.Assets.GetPath(crop)));
    }

    [Fact]
    public void Editing_a_description_preserves_the_hidden_simplified_label_and_other_element_metadata()
    {
        var element = new ScreenElement
        {
            Label = "原點", LabelZhCn = "原点", LabelEn = "Origin", Group = "升降", Description = "原說明。",
            Box = new PixelBox(2, 4, 30, 20), ImageAsset = "crop.png", OcrScore = .7, NeedsReview = true,
            Kind = ElementKind.Button,
        };
        var (owner, screen) = Editor(new ScreenBlock { Asset = "screen.png", Elements = [element] });

        screen.Elements[0].Description = "核對後的說明。";
        var saved = Assert.Single(Assert.IsType<ScreenBlock>(Assert.Single(owner.BuildBlocks())).Elements);

        Assert.Equal("核對後的說明。", saved.Description);
        Assert.Equal(element.Id, saved.Id);
        Assert.Equal(element.LabelZhCn, saved.LabelZhCn);
        Assert.Equal(element.LabelEn, saved.LabelEn);
        Assert.Equal(element.Group, saved.Group);
        Assert.Equal(element.Box, saved.Box);
        Assert.Equal(element.ImageAsset, saved.ImageAsset);
        Assert.Equal(element.OcrScore, saved.OcrScore);
        Assert.True(saved.NeedsReview);
    }
}

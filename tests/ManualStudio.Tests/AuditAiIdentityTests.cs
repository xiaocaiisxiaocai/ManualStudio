using System.Text.Json;
using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class AuditAiIdentityTests
{
    private static readonly AiOptions Options = new() { Endpoint = "https://example.invalid/v1", Model = "fake" };

    private static ScreenElement Element(string group, string label = "JOG+") => new() { Label = label, Group = group };
    private static ElementContext Context(ScreenElement element) =>
        new(element.Label, element.Group, element.Kind, element.Description, element.Id);

    private static string Reply(params (Guid Id, string Label, string Description)[] rows) => JsonSerializer.Serialize(new
    {
        labels = rows.Select(r => new { elementId = r.Id, label = r.Label, description = r.Description, kind = "Button" }),
    });

    [Fact]
    public async Task Reversed_same_name_drafts_keep_their_screen_element_ids_and_groups()
    {
        var horizontal = Element("橫移伺服");
        var vertical = Element("升降伺服");
        var client = new FakeChatClient(Reply((vertical.Id, "JOG+", "升降伺服上升。"), (horizontal.Id, "JOG+", "橫移伺服前進。")));

        var drafts = await new ManualAssistant(client, Options).DraftLabelsAsync(null, "手動畫面",
            [Context(horizontal), Context(vertical)], []);
        var applied = AiLabelApplier.Apply([horizontal, vertical], drafts);

        Assert.Equal(2, applied);
        Assert.Equal(new Guid?[] { vertical.Id, horizontal.Id }, drafts.Select(d => d.ElementId));
        Assert.Equal("橫移伺服前進。【待確認】", horizontal.Description);
        Assert.Equal("升降伺服上升。【待確認】", vertical.Description);
        Assert.Contains($"JOG+（橫移伺服） [elementId={horizontal.Id}]", client.Prompt());
        Assert.Contains($"JOG+（升降伺服） [elementId={vertical.Id}]", client.Prompt());
    }

    [Fact]
    public async Task Unknown_duplicate_and_mismatched_ids_are_rejected_without_label_fallback()
    {
        var duplicate = Element("甲", "按鈕甲");
        var mismatched = Element("乙", "按鈕乙");
        var accepted = Element("丙", "按鈕丙");
        var client = new FakeChatClient(Reply(
            (Guid.NewGuid(), duplicate.Label, "未知 id"),
            (duplicate.Id, duplicate.Label, "重複一"),
            (duplicate.Id, duplicate.Label, "重複二"),
            (mismatched.Id, duplicate.Label, "id 與標籤不符"),
            (accepted.Id, accepted.Label, "正確說明。")));

        var drafts = await new ManualAssistant(client, Options).DraftLabelsAsync(null, "畫面",
            [Context(duplicate), Context(mismatched), Context(accepted)], []);

        Assert.Equal(accepted.Id, Assert.Single(drafts).ElementId);
        Assert.Equal(1, AiLabelApplier.Apply([duplicate, mismatched, accepted], drafts));
        Assert.Empty(duplicate.Description);
        Assert.Empty(mismatched.Description);
        Assert.Equal("正確說明。【待確認】", accepted.Description);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(null)]
    public async Task Explicit_invalid_id_is_not_treated_as_a_legacy_label(string? id)
    {
        var element = Element("甲", "唯一按鈕");
        var client = new FakeChatClient(JsonSerializer.Serialize(new
        {
            labels = new[] { new { elementId = id, label = element.Label, description = "錯誤回覆。" } },
        }));

        var drafts = await new ManualAssistant(client, Options).DraftLabelsAsync(null, "畫面", [Context(element)], []);

        Assert.Empty(drafts);
    }

    [Fact]
    public async Task Legacy_labels_are_accepted_only_when_unique_across_the_whole_screen()
    {
        var first = Element("橫移伺服");
        first.Description = "人工已寫的說明。";
        var second = Element("升降伺服");
        var unique = Element("甲", "唯一按鈕");
        var client = new FakeChatClient("""{"labels":[{"label":"JOG+","description":"不能判定所屬機構。"},{"label":"唯一按鈕","description":"唯一說明。"}]}""");

        var drafts = await new ManualAssistant(client, Options).DraftLabelsAsync(null, "畫面",
            [Context(first), Context(second), Context(unique)], []);

        Assert.Equal(unique.Id, Assert.Single(drafts).ElementId);
        Assert.Equal(1, AiLabelApplier.Apply([first, second, unique], drafts));
        Assert.Equal("人工已寫的說明。", first.Description);
        Assert.Empty(second.Description);
        Assert.Equal("唯一說明。【待確認】", unique.Description);
    }

    [Fact]
    public async Task Mixed_id_and_legacy_replies_for_one_target_are_both_rejected()
    {
        var element = Element("甲", "唯一按鈕");
        var reply = $$"""{"labels":[{"elementId":"{{element.Id}}","label":"唯一按鈕","description":"第一句。"},{"label":"唯一按鈕","description":"第二句。"}]}""";

        var drafts = await new ManualAssistant(new FakeChatClient(reply), Options).DraftLabelsAsync(null, "畫面", [Context(element)], []);

        Assert.Empty(drafts);
    }

    [Fact]
    public void Application_rejects_duplicate_ids_and_deleted_instances_even_when_labels_still_match()
    {
        var first = Element("甲");
        var second = Element("乙");
        var deletedId = Guid.NewGuid();
        LabelDraft[] drafts =
        [
            new("JOG+", null, "重複一", first.Id),
            new("JOG+", null, "重複二", first.Id),
            new("JOG+", null, "已刪除實例", deletedId),
            new("JOG+", null, "沒有 id 也無法定位"),
        ];

        Assert.Empty(AiLabelApplier.Match([first, second], drafts));
        Assert.Equal(0, AiLabelApplier.Apply([first, second], drafts));
        Assert.Empty(first.Description);
        Assert.Empty(second.Description);
    }

    [Fact]
    public void Application_does_not_change_human_description_or_kind_while_waiting()
    {
        var element = Element("甲");
        element.Description = "等待期間寫入的人工說明。";

        var count = AiLabelApplier.Apply([element], [new LabelDraft(element.Label, ElementKind.Lamp, "模型草稿。", element.Id)]);

        Assert.Equal(0, count);
        Assert.Equal("等待期間寫入的人工說明。", element.Description);
        Assert.Equal(ElementKind.Button, element.Kind);
        Assert.False(element.NeedsReview);
    }

    [Fact]
    public void Application_rejects_a_renamed_instance_even_when_its_id_is_unchanged()
    {
        var element = Element("甲", "舊按鈕");
        var draft = new LabelDraft(element.Label, ElementKind.Button, "舊按鈕的草稿。", element.Id);
        element.Label = "新按鈕";

        Assert.Equal(0, AiLabelApplier.Apply([element], [draft]));
        Assert.Empty(element.Description);
    }

    [Fact]
    public void AI_pending_markers_do_not_replace_independent_ocr_review_state()
    {
        var aiOnly = Element("甲", "按鈕甲");
        var ocrPending = Element("乙", "按鈕乙");
        ocrPending.NeedsReview = true;

        Assert.Equal(2, AiLabelApplier.Apply([aiOnly, ocrPending],
            [new LabelDraft(aiOnly.Label, null, "甲說明。", aiOnly.Id),
             new LabelDraft(ocrPending.Label, null, "乙說明。【待確認】", ocrPending.Id)]));

        Assert.Equal("甲說明。【待確認】", aiOnly.Description);
        Assert.Equal("乙說明。【待確認】", ocrPending.Description);
        Assert.False(aiOnly.NeedsReview);
        Assert.True(ocrPending.NeedsReview);
        aiOnly.Description = InlineText.RemovePendingMarkers(aiOnly.Description);
        ocrPending.Description = InlineText.RemovePendingMarkers(ocrPending.Description);
        Assert.False(aiOnly.NeedsReview);
        Assert.True(ocrPending.NeedsReview);
        Assert.False(InlineText.HasPendingMarker(aiOnly.Description));
        Assert.False(InlineText.HasPendingMarker(ocrPending.Description));
    }

    [Fact]
    public async Task Batch_saves_reordered_same_name_instances_by_id_after_before_apply()
    {
        var root = Directory.CreateTempSubdirectory("audit-ai-identity-").FullName;
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureCreated();
            var factory = new DataContextFactory(paths);
            using (var db = factory.Create()) db.Database.Migrate();
            var settings = new SettingsService(factory);
            var assets = new AssetStore(paths);
            var manuals = new ManualService(factory, settings, assets);
            var machine = new MachineService(factory).Save(new Machine { Code = "AUD-100", Name = "測試機" });
            var manual = new Manual { MachineId = machine.Id, Title = "測試手冊", ManualNo = "AUD-1" };
            using (var db = factory.Create()) { db.Manuals.Add(manual); db.SaveChanges(); }
            var horizontal = Element("橫移伺服");
            var vertical = Element("升降伺服");
            var node = manuals.AddNewModule(manual, null, null, ModuleType.Screen, "畫面", "test",
                [new ScreenBlock { Elements = [horizontal, vertical] }]);
            var client = new FakeChatClient(Reply((vertical.Id, "JOG+", "升降說明。"), (horizontal.Id, "JOG+", "橫移說明。")));
            var ai = new AiService(factory, settings, manuals, _ => client);
            ai.SaveOptions(Options);
            var hmi = new HmiService(factory, settings, manuals, new LabelService(factory), assets);
            var savedBeforeApply = false;

            var result = await ai.DraftScreenDescriptionsAsync(manual, hmi.Screens(manual), "test", beforeApply: () =>
            {
                var current = manuals.LoadNodeContent(node)!;
                current.Blocks.OfType<ScreenBlock>().Single().Elements.Reverse();
                manuals.SaveNodeContent(manual, node, current.Title, current.Blocks, current.Condition, "test");
                savedBeforeApply = true;
                return Task.CompletedTask;
            });

            Assert.True(savedBeforeApply);
            Assert.Equal(2, result.Filled);
            var stored = manuals.LoadNodeContent(node)!.Blocks.OfType<ScreenBlock>().Single().Elements;
            Assert.Equal(new[] { vertical.Id, horizontal.Id }, stored.Select(e => e.Id));
            Assert.Equal("橫移說明。【待確認】", stored.Single(e => e.Id == horizontal.Id).Description);
            Assert.Equal("升降說明。【待確認】", stored.Single(e => e.Id == vertical.Id).Description);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}

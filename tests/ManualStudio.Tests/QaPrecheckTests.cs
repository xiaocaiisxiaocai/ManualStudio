using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Publication;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>The machine QA precheck: objective checks that run before the human reads a single page.</summary>
public sealed class QaPrecheckTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-qa-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Precheck_flags_unfilled_variables_and_confirms_chapter_coverage()
    {
        var path = Path.Combine(_root, "candidate.docx");
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(
                new Paragraph(new Run(new Text("操作"))),
                new Paragraph(new Run(new Text("壓力為 【待填：MACHINE_PRESSURE】 MPa。")))));
            main.Document.Save();
        }
        var draft = new DraftDocument(1, "标题", "编号", "1", null, ["zh-TW"],
            [new DraftNodeDto(Guid.NewGuid(), NodeKind.Chapter, "操作", true, 0, null, null, null, null,
                NodeMode.Reference,
                new DraftModuleContent("text.a", "操作", ModuleType.Text, [new ParagraphBlock { Text = "內容" }]), [])],
            new Dictionary<string, string>(), null, null, null, null);

        var items = QaPrecheck.Evaluate(path, draft);

        Assert.All(items, i => Assert.True(i.Passed || i.Name is "变量全部填充" or "无待确认标记",
            $"意外失败项：{i.Name} · {i.Detail}"));
        var variables = Assert.Single(items, i => i.Name == "变量全部填充");
        Assert.False(variables.Passed);
        Assert.Contains("MACHINE_PRESSURE", variables.Detail, StringComparison.Ordinal);
        Assert.Contains(items, i => i.Name == "章节标题齐全" && i.Passed);
        Assert.Contains(items, i => i.Name == "文件可解析" && i.Passed);
    }

    [Fact]
    public void A_damaged_file_fails_the_first_check_instead_of_throwing()
    {
        var path = Path.Combine(_root, "broken.docx");
        File.WriteAllText(path, "这不是一个 zip 文件");
        var items = QaPrecheck.Evaluate(path, null);
        var parse = Assert.Single(items);
        Assert.Equal("文件可解析", parse.Name);
        Assert.False(parse.Passed);
    }
}

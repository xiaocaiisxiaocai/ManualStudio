using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Core.Content;
using ManualStudio.Import;
using ManualStudio.Import.Word;

namespace ManualStudio.Data.Publication;

/// <summary>One automated check of a staged candidate DOCX; the human still attests, but only where the machine cannot.</summary>
public sealed record QaPrecheckItem(string Name, bool Passed, string Detail);

/// <summary>
/// Machine precheck for visual QA: parse the candidate Word, then verify the properties a computer can check objectively
/// (no unfilled variables, chapter coverage, image counts). The reviewer starts from this diff list instead of paging
/// through the document blind.
/// </summary>
public static class QaPrecheck
{
    public static IReadOnlyList<QaPrecheckItem> Evaluate(string docxPath, DraftDocument? draft)
    {
        IReadOnlyList<DocElement> elements;
        try
        {
            elements = WordDocumentReader.Read(docxPath);
        }
        catch (Exception ex)
        {
            return [new QaPrecheckItem("文件可解析", false, ex.Message)];
        }
        var items = new List<QaPrecheckItem>
        {
            new("文件可解析", true, $"{elements.Count} 个段落/表格/图片元素。"),
        };
        var text = string.Join("\n", elements.Select(ToText));

        var unfilled = UnfilledVariables(text);
        items.Add(new QaPrecheckItem("变量全部填充", unfilled.Count == 0,
            unfilled.Count == 0 ? "没有未填变量。" : $"发现 {unfilled.Count} 处未填变量：{string.Join("、", unfilled.Take(5))}。"));

        var pending = Count(text, "【待確認】") + Count(text, "【待确认】");
        items.Add(new QaPrecheckItem("无待确认标记", pending == 0,
            pending == 0 ? "没有【待確認】标记。" : $"发现 {pending} 处待确认标记；必须逐项确认后才能正式发布。"));

        if (draft is not null)
        {
            var titles = Flatten(draft.Roots).Select(n => n.Title).Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.Ordinal).ToList();
            var missing = titles.Where(t => !text.Contains(t, StringComparison.Ordinal)).ToList();
            items.Add(new QaPrecheckItem("章节标题齐全", missing.Count == 0,
                missing.Count == 0
                    ? $"全部 {titles.Count} 个章节标题都出现在文档中。"
                    : $"缺少 {missing.Count} 个：{string.Join("、", missing.Take(5))}"));

            var expectedImages = Flatten(draft.Roots).Sum(n => n.Content?.Blocks.OfType<ImageBlock>().Count() ?? 0);
            var documentImages = elements.OfType<DocImage>().Count();
            items.Add(new QaPrecheckItem("图片数量一致", documentImages >= expectedImages,
                $"草稿包含 {expectedImages} 张图片，文档包含 {documentImages} 张。"));
        }
        return items;
    }

    private static string ToText(DocElement element) => element switch
    {
        DocParagraph paragraph => paragraph.Text,
        DocTable table => string.Join("\n", table.Rows.SelectMany(row => row)),
        _ => "",
    };

    private static int Count(string text, string marker)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += marker.Length;
        }
        return count;
    }

    /// <summary>Extracts the variable names inside 【待填：…】 markers, so the reviewer sees what to fix.</summary>
    private static IReadOnlyList<string> UnfilledVariables(string text)
    {
        var names = new List<string>();
        var index = 0;
        while ((index = text.IndexOf("【待填：", index, StringComparison.Ordinal)) >= 0)
        {
            var end = text.IndexOf("】", index, StringComparison.Ordinal);
            if (end < 0) break;
            names.Add(text[(index + "【待填：".Length)..end]);
            index = end + 1;
        }
        return names;
    }

    private static IEnumerable<DraftNodeDto> Flatten(IReadOnlyList<DraftNodeDto> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Children)) yield return child;
        }
    }
}

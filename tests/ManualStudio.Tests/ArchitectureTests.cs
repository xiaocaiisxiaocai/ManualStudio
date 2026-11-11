using System.Xml.Linq;
using Xunit;

namespace ManualStudio.Tests;

public sealed class ArchitectureTests
{
    private static readonly string[] Projects =
    [
        "ManualStudio.Core", "ManualStudio.Assembly", "ManualStudio.Language", "ManualStudio.Review",
        "ManualStudio.AI", "ManualStudio.Import", "ManualStudio.Export",
        "ManualStudio.Ocr", "ManualStudio.Capture", "ManualStudio.Data", "ManualStudio.Desktop",
    ];

    [Fact]
    public void Removed_translation_and_automation_projects_stay_removed()
    {
        var root = TestRoot();
        foreach (var removed in new[] { "ManualStudio.Translation", "ManualStudio.Automation", "ManualStudio.Automation.Contracts" })
            Assert.False(Directory.Exists(Path.Combine(root, "src", removed)), $"{removed} 已移除，不应再加入。");
    }

    [Fact]
    public void Project_dependency_graph_has_no_cycles()
    {
        var graph = ProjectGraph();
        var visiting = new HashSet<string>();
        var done = new HashSet<string>();
        foreach (var project in graph.Keys)
            Visit(project);

        void Visit(string project)
        {
            if (done.Contains(project)) return;
            Assert.True(visiting.Add(project), $"检测到项目引用环：{string.Join(" → ", visiting)} → {project}");
            foreach (var dependency in graph.GetValueOrDefault(project, []))
                Visit(dependency);
            visiting.Remove(project);
            done.Add(project);
        }
    }

    [Fact]
    public void Layer_boundaries_are_enforced_by_project_references()
    {
        var graph = ProjectGraph();

        Assert.DoesNotContain("ManualStudio.Desktop", graph["ManualStudio.Data"]);

        Assert.Empty(graph["ManualStudio.Core"]);
        Assert.Equal(["ManualStudio.Core"], graph["ManualStudio.Assembly"]);
    }

    private static Dictionary<string, List<string>> ProjectGraph()
    {
        var root = TestRoot();
        var graph = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var name in Projects)
        {
            var path = Path.Combine(root, "src", name, name + ".csproj");
            if (!File.Exists(path)) path = Path.Combine(root, "tests", name, name + ".csproj");
            if (!File.Exists(path))
            {
                graph[name] = [];
                continue;
            }
            var references = XDocument.Load(path).Descendants("ProjectReference")
                .Select(e => (string?)e.Attribute("Include") ?? "")
                .Select(p => Path.GetFileNameWithoutExtension(p.Replace('\\', '/')))
                .ToList();
            graph[name] = references;
        }
        return graph;
    }

    internal static string TestRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ManualStudio.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到项目根目录。");
    }
}

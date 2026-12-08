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
        var domainEngines = new[]
        {
            "ManualStudio.Assembly", "ManualStudio.Language", "ManualStudio.Review",
            "ManualStudio.AI", "ManualStudio.Import", "ManualStudio.Export",
            "ManualStudio.Ocr", "ManualStudio.Capture",
        };

        // Every project on disk under src/ must be explicitly classified in Projects.
        var diskProjects = Directory.EnumerateFiles(Path.Combine(TestRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(Projects.OrderBy(name => name, StringComparer.Ordinal).ToArray(), diskProjects);
        Assert.Equal(Projects.Length, graph.Count);

        // Layer 0: Core has zero project dependencies.
        Assert.Empty(graph["ManualStudio.Core"]);

        // Layer 1: Domain engines never depend on Data or Desktop.
        foreach (var engine in domainEngines)
        {
            Assert.DoesNotContain("ManualStudio.Data", graph[engine]);
            Assert.DoesNotContain("ManualStudio.Desktop", graph[engine]);
        }

        // Specific engine boundaries.
        Assert.Subset(new HashSet<string>(["ManualStudio.Core"]), new HashSet<string>(graph["ManualStudio.Assembly"]));
        Assert.Subset(new HashSet<string>(["ManualStudio.Core"]), new HashSet<string>(graph["ManualStudio.Language"]));
        Assert.Subset(new HashSet<string>(["ManualStudio.Core", "ManualStudio.Assembly"]), new HashSet<string>(graph["ManualStudio.AI"]));
        Assert.Subset(new HashSet<string>(["ManualStudio.Core", "ManualStudio.Assembly"]), new HashSet<string>(graph["ManualStudio.Export"]));
        Assert.Subset(new HashSet<string>(["ManualStudio.Core", "ManualStudio.Language"]), new HashSet<string>(graph["ManualStudio.Ocr"]));
        Assert.Subset(new HashSet<string>(["ManualStudio.Core", "ManualStudio.Assembly", "ManualStudio.Language"]), new HashSet<string>(graph["ManualStudio.Review"]));
        Assert.Subset(new HashSet<string>(["ManualStudio.Core", "ManualStudio.Assembly", "ManualStudio.Language"]), new HashSet<string>(graph["ManualStudio.Import"]));
        Assert.Subset(new HashSet<string>(["ManualStudio.Core", "ManualStudio.Language", "ManualStudio.Ocr"]), new HashSet<string>(graph["ManualStudio.Capture"]));

        // Layer 2: Data never depends on Desktop.
        Assert.DoesNotContain("ManualStudio.Desktop", graph["ManualStudio.Data"]);

        // Layer 3: Desktop composes Data and Core.
        Assert.Contains("ManualStudio.Data", graph["ManualStudio.Desktop"]);
        Assert.Contains("ManualStudio.Core", graph["ManualStudio.Desktop"]);
    }

    private static Dictionary<string, List<string>> ProjectGraph()
    {
        var root = TestRoot();
        var graph = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var name in Projects)
        {
            var path = Path.Combine(root, "src", name, name + ".csproj");
            Assert.True(File.Exists(path), $"找不到项目文件：{path}");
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

using System.Xml.Linq;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Providers;
using Xunit;

namespace ManualStudio.Tests;

public sealed class ArchitectureTests
{
    private static readonly string[] Projects =
    [
        "ManualStudio.Core", "ManualStudio.Assembly", "ManualStudio.Language", "ManualStudio.Review",
        "ManualStudio.AI", "ManualStudio.Import", "ManualStudio.Export", "ManualStudio.Translation",
        "ManualStudio.Ocr", "ManualStudio.Capture", "ManualStudio.Data", "ManualStudio.Desktop",
        "ManualStudio.Automation.Contracts", "ManualStudio.Automation",
    ];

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

        Assert.All(graph["ManualStudio.Automation.Contracts"], d =>
            Assert.Contains(d, new[] { "ManualStudio.Core", "ManualStudio.Assembly", "ManualStudio.Language" }));
        Assert.DoesNotContain("ManualStudio.Data", graph["ManualStudio.Automation.Contracts"]);
        Assert.DoesNotContain("ManualStudio.Desktop", graph["ManualStudio.Automation.Contracts"]);
        Assert.DoesNotContain("ManualStudio.Automation", graph["ManualStudio.Automation.Contracts"]);

        Assert.DoesNotContain("ManualStudio.Data", graph["ManualStudio.Automation"]);
        Assert.DoesNotContain("ManualStudio.Desktop", graph["ManualStudio.Automation"]);

        Assert.Contains("ManualStudio.Automation.Contracts", graph["ManualStudio.Data"]);
        Assert.DoesNotContain("ManualStudio.Automation", graph["ManualStudio.Data"]);
        Assert.DoesNotContain("ManualStudio.Desktop", graph["ManualStudio.Data"]);

        Assert.Empty(graph["ManualStudio.Core"]);
        Assert.Equal(["ManualStudio.Core"], graph["ManualStudio.Assembly"]);
    }

    [Fact]
    public void Contracts_do_not_reference_ai_ui_or_persistence_packages()
    {
        var path = Path.Combine(TestRoot(), "src", "ManualStudio.Automation.Contracts", "ManualStudio.Automation.Contracts.csproj");
        var packages = XDocument.Load(path).Descendants("PackageReference").Select(e => (string?)e.Attribute("Include") ?? "").ToList();
        Assert.All(packages, p =>
        {
            Assert.DoesNotContain("Microsoft.Agents", p, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Microsoft.Extensions.AI", p, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("EntityFrameworkCore", p, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Avalonia", p, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("OpenAI", p, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Host_only_tools_are_never_read_or_draft_tools()
    {
        var registry = new RecordingRegistry();
        registry.Register(new ToolDescriptor("ReadEvidence", "1", ToolPermission.Read, "{}", "{}", TimeSpan.FromSeconds(5), true, 4096));
        registry.Register(new ToolDescriptor("StageProfileProposal", "1", ToolPermission.DraftWrite, "{}", "{}", TimeSpan.FromSeconds(5), true, 4096));
        Assert.DoesNotContain(registry.Tools, t => HostOnlyTools.IsHostOnly(t.Name));
        Assert.Equal(6, HostOnlyTools.Names.Count);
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

    private static string TestRoot() => AutomationContractTests.TestRoot();

    private sealed class RecordingRegistry : IToolRegistry
    {
        private readonly List<ToolDescriptor> _tools = [];
        public IReadOnlyList<ToolDescriptor> Tools => _tools;
        public void Register(ToolDescriptor descriptor) => _tools.Add(descriptor);
        public ToolDescriptor? Find(string name) => _tools.FirstOrDefault(t => t.Name == name);
    }
}

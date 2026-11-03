using ManualStudio.Core.Content;

namespace ManualStudio.Core.Model;

public class ProductSeries
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
}

/// <summary>
/// A machine model. Its profile (variables, features, mechanisms) drives which modules a manual contains
/// and fills <c>{變數}</c> placeholders. A machine derived from another inherits that machine's
/// machine-scope modules and unset variables.
/// </summary>
public class Machine
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int? SeriesId { get; set; }
    public ProductSeries? Series { get; set; }
    public int? BaseMachineId { get; set; }
    public Machine? BaseMachine { get; set; }
    public Dictionary<string, string> Variables { get; set; } = [];
    public List<string> Features { get; set; } = [];
    public List<string> Mechanisms { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>A reusable section of manual content. Every saved change bumps <see cref="Version"/>.</summary>
public class Module
{
    public int Id { get; set; }

    /// <summary>Stable identifier shared by a library module and its series/machine overrides, e.g. <c>safety.basic</c>.</summary>
    public string Key { get; set; } = "";

    public string Title { get; set; } = "";
    public ModuleType Type { get; set; }
    public ModuleScope Scope { get; set; }
    public int? SeriesId { get; set; }
    public int? MachineId { get; set; }

    /// <summary>For overrides: the library module and version this copy was made from.</summary>
    public int? BaseModuleId { get; set; }
    public int? BaseVersion { get; set; }

    public int Version { get; set; } = 1;
    public int SortOrder { get; set; }
    public List<Block> Blocks { get; set; } = [];
    public Condition? Condition { get; set; }
    public string? Notes { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public string? UpdatedBy { get; set; }

    public List<Block> CloneBlocks() => Blocks.Select(b => b.Clone()).ToList();
}

/// <summary>Immutable copy of a module at one version, used for pinned references and rollback.</summary>
public class ModuleRevision
{
    public int Id { get; set; }
    public int ModuleId { get; set; }
    public int Version { get; set; }
    public string Title { get; set; } = "";
    public List<Block> Blocks { get; set; } = [];
    public Condition? Condition { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string? Author { get; set; }
    public string? Note { get; set; }

    public static ModuleRevision Of(Module module, string? author, string? note) => new()
    {
        ModuleId = module.Id,
        Version = module.Version,
        Title = module.Title,
        Blocks = module.CloneBlocks(),
        Condition = module.Condition?.Clone(),
        Author = author,
        Note = note,
    };
}

/// <summary>A manual skeleton: ordered chapters with default modules and slots.</summary>
public class ManualTemplate
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? SeriesId { get; set; }
    public string? Description { get; set; }
    public List<TemplateNode> Nodes { get; set; } = [];
}

public class TemplateNode
{
    public NodeKind Kind { get; set; }

    /// <summary>Chapter title (chapters only).</summary>
    public string? Title { get; set; }

    public bool Numbered { get; set; } = true;

    /// <summary>Module key (module nodes only).</summary>
    public string? ModuleKey { get; set; }

    /// <summary>Module type collected by a slot (slots only).</summary>
    public ModuleType? SlotType { get; set; }

    public Condition? Condition { get; set; }
    public List<TemplateNode> Children { get; set; } = [];
}

public class Manual
{
    public int Id { get; set; }
    public int MachineId { get; set; }
    public Machine? Machine { get; set; }
    public string Title { get; set; } = "";
    public string ManualNo { get; set; } = "";
    public string Version { get; set; } = "1.0";
    public int? TemplateId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    /// <summary>Every node of the manual (flat). The tree is given by <see cref="ManualNode.Parent"/>.</summary>
    public List<ManualNode> Nodes { get; set; } = [];

    public IEnumerable<ManualNode> Roots => Nodes.Where(n => n.Parent is null).OrderBy(n => n.SortOrder);
}

public class ManualNode
{
    public int Id { get; set; }
    public int ManualId { get; set; }
    public int? ParentId { get; set; }
    public ManualNode? Parent { get; set; }
    public List<ManualNode> Children { get; set; } = [];
    public int SortOrder { get; set; }
    public NodeKind Kind { get; set; }

    /// <summary>Chapter title (chapters only; module nodes take the module title).</summary>
    public string? Title { get; set; }

    public bool Numbered { get; set; } = true;
    public int? ModuleId { get; set; }
    public NodeMode Mode { get; set; }

    /// <summary>Version shown for a reference; null follows the latest version.</summary>
    public int? PinnedVersion { get; set; }

    public IEnumerable<ManualNode> OrderedChildren => Children.OrderBy(c => c.SortOrder);
}

/// <summary>Frozen, fully resolved content of a manual at a formal export.</summary>
public class ManualSnapshot
{
    public int Id { get; set; }
    public int ManualId { get; set; }
    public string Version { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string Content { get; set; } = "";
    public string? Note { get; set; }
}

/// <summary>Application-wide key/value settings, including company-level variables.</summary>
public class AppSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

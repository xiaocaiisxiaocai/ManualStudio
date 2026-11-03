using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

public sealed record BuildResult(Manual Manual, IReadOnlyList<string> Warnings);

/// <summary>Creates a manual for a machine from a skeleton, resolving module keys and slots for that machine.</summary>
public static class ManualBuilder
{
    public static BuildResult Build(ManualTemplate template, MachineLineage lineage, IModuleSource source, string title, string manualNo)
    {
        var manual = new Manual
        {
            MachineId = lineage.Machine.Id,
            Title = title,
            ManualNo = manualNo,
            TemplateId = template.Id == 0 ? null : template.Id,
        };
        var warnings = new List<string>();
        var resolver = new ModuleResolver(source);
        var features = lineage.Features;
        var explicitKeys = ExplicitKeys(template.Nodes);

        void AddModule(Module module, ManualNode? parent, bool numbered)
        {
            if (Condition.Allows(module.Condition, features))
                ManualTree.AddModule(manual, parent, module, numbered);
        }

        void AddNodes(IEnumerable<TemplateNode> nodes, ManualNode? parent)
        {
            foreach (var node in nodes)
            {
                if (!Condition.Allows(node.Condition, features))
                    continue;

                switch (node.Kind)
                {
                    case NodeKind.Chapter:
                        var chapter = ManualTree.AddChapter(manual, parent, node.Title ?? "", node.Numbered);
                        AddNodes(node.Children, chapter);
                        break;

                    case NodeKind.Module when !string.IsNullOrWhiteSpace(node.ModuleKey):
                        if (resolver.ResolveKey(node.ModuleKey, lineage) is { } module)
                            AddModule(module, parent, node.Numbered);
                        else
                            warnings.Add($"骨架中的模組「{node.ModuleKey}」在模組庫中找不到，已略過。");
                        break;

                    case NodeKind.Slot when node.SlotType is { } type:
                        foreach (var slotModule in resolver.ResolveSlot(type, lineage, explicitKeys))
                            AddModule(slotModule, parent, node.Numbered);
                        break;
                }
            }
        }

        AddNodes(template.Nodes, null);
        return new BuildResult(manual, warnings);
    }

    /// <summary>Keys placed explicitly anywhere in the template; slots skip them so nothing appears twice.</summary>
    private static HashSet<string> ExplicitKeys(IEnumerable<TemplateNode> nodes)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        void Walk(IEnumerable<TemplateNode> list)
        {
            foreach (var node in list)
            {
                if (node.Kind == NodeKind.Module && !string.IsNullOrWhiteSpace(node.ModuleKey))
                    keys.Add(node.ModuleKey);
                Walk(node.Children);
            }
        }
        Walk(nodes);
        return keys;
    }
}

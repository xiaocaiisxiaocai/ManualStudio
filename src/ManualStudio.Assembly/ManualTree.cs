using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

/// <summary>Structural edits on a manual's node tree. Keeps <see cref="Manual.Nodes"/> and the parent/child links in sync.</summary>
public static class ManualTree
{
    /// <summary>Library modules are pinned so a library change never silently alters a manual; machine modules follow edits.</summary>
    public static int? DefaultPin(Module module) =>
        module.Scope == ModuleScope.Machine ? null : module.Version;

    public static IReadOnlyList<ManualNode> Siblings(Manual manual, ManualNode? parent) =>
        (parent is null ? manual.Roots : parent.OrderedChildren).ToList();

    public static ManualNode AddChapter(Manual manual, ManualNode? parent, string title, bool numbered = true, int? index = null) =>
        Insert(manual, parent, index, new ManualNode { Kind = NodeKind.Chapter, Title = title, Numbered = numbered });

    public static ManualNode AddModule(Manual manual, ManualNode? parent, Module module, bool numbered = true, int? index = null) =>
        Insert(manual, parent, index, new ManualNode
        {
            Kind = NodeKind.Module,
            ModuleId = module.Id,
            Mode = NodeMode.Reference,
            PinnedVersion = DefaultPin(module),
            Numbered = numbered,
        });

    public static ManualNode Insert(Manual manual, ManualNode? parent, int? index, ManualNode node)
    {
        if (parent is not null && parent.Kind != NodeKind.Chapter)
            throw new InvalidOperationException("Only chapters can contain other nodes.");

        var siblings = Siblings(manual, parent).ToList();
        var at = Math.Clamp(index ?? siblings.Count, 0, siblings.Count);
        siblings.Insert(at, node);

        node.Parent = parent;
        node.ParentId = parent?.Id;
        node.ManualId = manual.Id;
        parent?.Children.Add(node);
        manual.Nodes.Add(node);
        Renumber(siblings);
        return node;
    }

    /// <summary>Removes the node and all of its descendants.</summary>
    public static void Remove(Manual manual, ManualNode node)
    {
        foreach (var descendant in Descendants(node).ToList())
            manual.Nodes.Remove(descendant);
        manual.Nodes.Remove(node);
        node.Parent?.Children.Remove(node);
        Renumber(Siblings(manual, node.Parent));
        node.Parent = null;
    }

    public static void Move(Manual manual, ManualNode node, ManualNode? newParent, int index)
    {
        if (newParent is not null)
        {
            if (newParent == node || Descendants(node).Contains(newParent))
                throw new InvalidOperationException("A node cannot be moved into itself.");
            if (newParent.Kind != NodeKind.Chapter)
                throw new InvalidOperationException("Only chapters can contain other nodes.");
        }

        var oldParent = node.Parent;
        var oldSiblings = Siblings(manual, oldParent).ToList();
        var oldIndex = oldSiblings.IndexOf(node);
        oldSiblings.Remove(node);
        oldParent?.Children.Remove(node);
        Renumber(oldSiblings);

        // Moving later within the same parent: the removal shifted the target position left by one.
        if (oldParent == newParent && index > oldIndex)
            index--;

        // A root node stays in Manual.Nodes with a null parent, so exclude it explicitly.
        var newSiblings = Siblings(manual, newParent).Where(n => n != node).ToList();
        index = Math.Clamp(index, 0, newSiblings.Count);
        newSiblings.Insert(index, node);
        node.Parent = newParent;
        node.ParentId = newParent?.Id;
        newParent?.Children.Add(node);
        Renumber(newSiblings);
    }

    public static bool MoveUp(Manual manual, ManualNode node)
    {
        var siblings = Siblings(manual, node.Parent);
        var index = IndexOf(siblings, node);
        if (index <= 0)
            return false;
        Move(manual, node, node.Parent, index - 1);
        return true;
    }

    public static bool MoveDown(Manual manual, ManualNode node)
    {
        var siblings = Siblings(manual, node.Parent);
        var index = IndexOf(siblings, node);
        if (index < 0 || index >= siblings.Count - 1)
            return false;
        Move(manual, node, node.Parent, index + 2);
        return true;
    }

    /// <summary>Makes the node the last child of the chapter right above it.</summary>
    public static bool Indent(Manual manual, ManualNode node)
    {
        var siblings = Siblings(manual, node.Parent);
        var index = IndexOf(siblings, node);
        if (index <= 0 || siblings[index - 1].Kind != NodeKind.Chapter)
            return false;
        var target = siblings[index - 1];
        Move(manual, node, target, target.Children.Count);
        return true;
    }

    /// <summary>Moves the node out of its chapter, right after that chapter.</summary>
    public static bool Outdent(Manual manual, ManualNode node)
    {
        if (node.Parent is not { } parent)
            return false;
        var parentSiblings = Siblings(manual, parent.Parent);
        Move(manual, node, parent.Parent, IndexOf(parentSiblings, parent) + 1);
        return true;
    }

    public static IEnumerable<ManualNode> Descendants(ManualNode node)
    {
        foreach (var child in node.OrderedChildren)
        {
            yield return child;
            foreach (var grandchild in Descendants(child))
                yield return grandchild;
        }
    }

    /// <summary>All nodes in reading order.</summary>
    public static IEnumerable<ManualNode> Flatten(Manual manual)
    {
        foreach (var root in manual.Roots)
        {
            yield return root;
            foreach (var descendant in Descendants(root))
                yield return descendant;
        }
    }

    private static int IndexOf(IReadOnlyList<ManualNode> nodes, ManualNode node)
    {
        for (var i = 0; i < nodes.Count; i++)
            if (nodes[i] == node)
                return i;
        return -1;
    }

    private static void Renumber(IReadOnlyList<ManualNode> siblings)
    {
        for (var i = 0; i < siblings.Count; i++)
            siblings[i].SortOrder = i;
    }
}

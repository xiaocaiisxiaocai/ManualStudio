using ManualStudio.Core.Model;

namespace ManualStudio.Data.Services;

/// <summary>Restores identities and links changed by persistence, while retaining the edits present on entry.</summary>
internal sealed class ManualObjectState : IDisposable
{
    private readonly Manual _manual;
    private readonly List<ManualNode> _list;
    private readonly ManualNode[] _nodes;
    private readonly Action[] _restoreNodes;
    private readonly string _title;
    private readonly string _number;
    private readonly string _version;
    private readonly DateTime _updatedAt;
    private bool _completed;

    public ManualObjectState(Manual manual)
    {
        _manual = manual;
        _list = manual.Nodes;
        _nodes = manual.Nodes.ToArray();
        _title = manual.Title;
        _number = manual.ManualNo;
        _version = manual.Version;
        _updatedAt = manual.UpdatedAt;
        _restoreNodes = _nodes.Select(Capture).ToArray();
    }

    public void Complete() => _completed = true;

    public void Dispose()
    {
        if (_completed) return;
        _manual.Title = _title;
        _manual.ManualNo = _number;
        _manual.Version = _version;
        _manual.UpdatedAt = _updatedAt;
        _manual.Nodes = _list;
        _list.Clear();
        _list.AddRange(_nodes);
        foreach (var restore in _restoreNodes) restore();
    }

    private static Action Capture(ManualNode node)
    {
        var id = node.Id;
        var manualId = node.ManualId;
        var parentId = node.ParentId;
        var parent = node.Parent;
        var children = node.Children;
        var childItems = children.ToArray();
        var order = node.SortOrder;
        var kind = node.Kind;
        var title = node.Title;
        var numbered = node.Numbered;
        var moduleId = node.ModuleId;
        var mode = node.Mode;
        var pinned = node.PinnedVersion;
        return () =>
        {
            node.Id = id;
            node.ManualId = manualId;
            node.ParentId = parentId;
            node.Parent = parent;
            node.Children = children;
            children.Clear();
            children.AddRange(childItems);
            node.SortOrder = order;
            node.Kind = kind;
            node.Title = title;
            node.Numbered = numbered;
            node.ModuleId = moduleId;
            node.Mode = mode;
            node.PinnedVersion = pinned;
        };
    }
}

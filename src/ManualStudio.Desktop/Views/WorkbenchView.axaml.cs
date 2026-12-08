using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Threading;
using System.ComponentModel;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

/// <summary>Drag and drop: library modules onto the tree, and tree nodes within the tree.</summary>
public partial class WorkbenchView : UserControl
{
    private static readonly DataFormat<LibraryItemViewModel> ModuleFormat = DataFormat.CreateInProcessFormat<LibraryItemViewModel>("ManualStudio.Module");
    private static readonly DataFormat<NodeViewModel> NodeFormat = DataFormat.CreateInProcessFormat<NodeViewModel>("ManualStudio.Node");
    private const double DragThreshold = 6;

    private PointerPressedEventArgs? _pressed;
    private Point _pressedAt;
    private object? _dragItem;
    private WorkbenchViewModel? _subscribed;

    public WorkbenchView()
    {
        InitializeComponent();

        LibraryList.AddHandler(PointerPressedEvent, OnSourcePressed, RoutingStrategies.Tunnel);
        LibraryList.AddHandler(PointerMovedEvent, OnSourceMoved, RoutingStrategies.Tunnel);
        StructureTree.AddHandler(PointerPressedEvent, OnSourcePressed, RoutingStrategies.Tunnel);
        StructureTree.AddHandler(PointerMovedEvent, OnSourceMoved, RoutingStrategies.Tunnel);

        DocumentSections.AddHandler(PointerPressedEvent, OnSectionPressed, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);
        DragDrop.SetAllowDrop(StructureTree, true);
        StructureTree.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        StructureTree.AddHandler(DragDrop.DropEvent, OnDrop);
        DataContextChanged += (_, _) => SubscribeSelection();
        AttachedToVisualTree += (_, _) => SubscribeSelection();
        DetachedFromVisualTree += (_, _) =>
        {
            if (_subscribed is not null) _subscribed.PropertyChanged -= OnWorkbenchChanged;
            _subscribed = null;
        };
    }

    private void SubscribeSelection()
    {
        if (_subscribed is not null) _subscribed.PropertyChanged -= OnWorkbenchChanged;
        _subscribed = ViewModel;
        if (_subscribed is not null) _subscribed.PropertyChanged += OnWorkbenchChanged;
    }

    private void OnWorkbenchChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkbenchViewModel.PreviewSection)) return;
        var model = ViewModel;
        var id = model?.PreviewSection?.NodeId;
        if (id is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ViewModel != model || model?.PreviewSection?.NodeId != id) return;
            DocumentSections.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Tag is PreviewSectionViewModel item && item.Section.NodeId == id)?.BringIntoView();
        });
    }

    private WorkbenchViewModel? ViewModel => DataContext as WorkbenchViewModel;

    /// <summary>Clicking a section of the document edits it in place; the section left behind is saved by the view model.</summary>
    private void OnSectionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        // Clicks on buttons (写正文) and inside an open editor keep their own meaning.
        if (source.GetSelfAndVisualAncestors().Any(v => v is Button or TextBox or AvaloniaEdit.TextEditor or DataGrid))
            return;
        var section = source.GetSelfAndVisualAncestors().OfType<Border>()
            .Select(b => b.Tag).OfType<PreviewSectionViewModel>().FirstOrDefault();
        if (section is { IsAdjusting: false, CanEdit: true })
        {
            CommitActiveGrids();
            section.AdjustCommand.Execute(null);
        }
    }

    private void CommitActiveGrids()
    {
        foreach (var table in DocumentSections.GetVisualDescendants().OfType<TableCellEditorView>())
            table.CommitActiveEdit();
        foreach (var grid in DocumentSections.GetVisualDescendants().OfType<DataGrid>())
            grid.CommitEdit();
    }

    /// <summary>Esc abandons the open section's changes (asking first when unsaved edits exist).</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || ViewModel is not { } vm) return;
        if (vm.ManualPreview.FirstOrDefault(p => p.IsAdjusting) is { } open)
        {
            open.CancelWithConfirmCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSourcePressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source)
            return;
        // Do not start drags from text boxes or buttons inside items.
        if (source.GetSelfAndVisualAncestors().Any(v => v is TextBox or Button))
            return;
        _dragItem = DataContextOf<LibraryItemViewModel>(source) ?? (object?)DataContextOf<NodeViewModel>(source);
        if (_dragItem is null)
            return;
        _pressed = e;
        _pressedAt = e.GetPosition(this);
    }

    private async void OnSourceMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } pressed || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var delta = e.GetPosition(this) - _pressedAt;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
            return;

        _pressed = null;
        var transfer = new DataTransfer();
        var item = _dragItem switch
        {
            LibraryItemViewModel module => DataTransferItem.Create(ModuleFormat, module),
            NodeViewModel node => DataTransferItem.Create(NodeFormat, node),
            _ => null,
        };
        if (item is null)
            return;
        transfer.Add(item);
        await DragDrop.DoDragDropAsync(pressed, transfer, _dragItem is NodeViewModel ? DragDropEffects.Move : DragDropEffects.Copy);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(ModuleFormat))
            e.DragEffects = DragDropEffects.Copy;
        else if (e.DataTransfer.Contains(NodeFormat))
            e.DragEffects = DragDropEffects.Move;
        else
            e.DragEffects = DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;
        var (target, placement) = DropTarget(e);
        if (e.DataTransfer.TryGetValue(ModuleFormat) is { } module)
            await vm.DropModuleAsync(module.Module.Id, target, placement);
        else if (e.DataTransfer.TryGetValue(NodeFormat) is { } node && node != target)
            await vm.DropNodeAsync(node, target, placement);
    }

    /// <summary>Top third of a row inserts before it, bottom third after it, the middle of a chapter inserts into it.</summary>
    private static (NodeViewModel? Target, DropPlacement Placement) DropTarget(DragEventArgs e)
    {
        if (e.Source is not Visual source)
            return (null, DropPlacement.After);
        var row = source.GetSelfAndVisualAncestors().OfType<Grid>().FirstOrDefault(g => g.Classes.Contains("nodeRow"));
        if (row?.DataContext is not NodeViewModel target)
            return (null, DropPlacement.After);

        var y = e.GetPosition(row).Y;
        var height = Math.Max(row.Bounds.Height, 1);
        if (y < height / 3)
            return (target, DropPlacement.Before);
        if (y > height * 2 / 3 || !target.IsChapter)
            return (target, DropPlacement.After);
        return (target, DropPlacement.Inside);
    }

    private static T? DataContextOf<T>(Visual source) where T : class =>
        source.GetSelfAndVisualAncestors().OfType<Control>().Select(c => c.DataContext).OfType<T>().FirstOrDefault();
}

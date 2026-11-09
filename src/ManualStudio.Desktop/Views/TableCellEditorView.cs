using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using CommunityToolkit.Mvvm.ComponentModel;
using ManualStudio.Core.Content;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public sealed class TableCellEditorView : UserControl
{
    private readonly ObservableCollection<CellRow> _rows = [];
    private readonly List<CellValue> _headers = [];
    private readonly DataGrid _grid = new()
    {
        AutoGenerateColumns = false, CanUserSortColumns = false, CanUserReorderColumns = false,
        GridLinesVisibility = DataGridGridLinesVisibility.All, MaxHeight = 450, MinHeight = 90,
    };
    private TableBlockViewModel? _table;
    private bool _hadHeader;

    public TableCellEditorView()
    {
        var panel = new StackPanel { Spacing = 6 };
        var add = new Button { Content = "增加行" };
        var remove = new Button { Content = "删除所选行" };
        add.Click += (_, _) =>
        {
            if (_table is null) return;
            _rows.Add(NewRow(Enumerable.Repeat("", _grid.Columns.Count).ToList()));
            Commit();
        };
        remove.Click += (_, _) =>
        {
            if (_grid.SelectedItem is CellRow row) { _rows.Remove(row); Commit(); }
        };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        tools.Children.Add(add);
        tools.Children.Add(remove);
        panel.Children.Add(tools);
        panel.Children.Add(_grid);
        Content = panel;
        DataContextChanged += (_, _) => LoadTable();
    }

    private void LoadTable()
    {
        _table = null;
        _rows.Clear(); _headers.Clear(); _grid.Columns.Clear();
        if (DataContext is not TableBlockViewModel table) return;
        var content = (TableBlock)table.ToBlock();
        _hadHeader = content.Header.Count > 0;
        for (var i = 0; i < content.ColumnCount; i++)
        {
            var index = i;
            var header = new CellValue(i < content.Header.Count ? content.Header[i] : "");
            _headers.Add(header);
            var editor = new TextBox { MinWidth = 70, Padding = new Thickness(4, 2) };
            editor.Bind(TextBox.TextProperty, new Binding(nameof(CellValue.Text)) { Source = header, Mode = BindingMode.TwoWay });
            header.PropertyChanged += (_, _) => Commit();
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = editor, Binding = new Binding($"Cells[{index}].Text") { Mode = BindingMode.TwoWay },
                Width = new DataGridLength(content.ColumnWeights is { } weights && index < weights.Count
                    ? Math.Max(1, weights[index]) : 1, DataGridLengthUnitType.Star),
            });
        }
        foreach (var row in content.Rows) _rows.Add(NewRow(row));
        _grid.ItemsSource = _rows;
        _table = table;
    }

    private CellRow NewRow(IReadOnlyList<string> values)
    {
        var cells = Enumerable.Range(0, _grid.Columns.Count)
            .Select(i => new CellValue(i < values.Count ? values[i] : "")).ToList();
        foreach (var cell in cells) cell.PropertyChanged += (_, _) => Commit();
        return new CellRow(cells);
    }

    private void Commit()
    {
        var header = _hadHeader || _headers.Any(c => c.Text.Length > 0)
            ? _headers.Select(c => c.Text).ToList() : [];
        _table?.SetCells(header,
            _rows.Select(r => (IReadOnlyList<string>)r.Cells.Select(c => c.Text).ToList()).ToList());
    }

    public sealed record CellRow(IReadOnlyList<CellValue> Cells);
    public sealed class CellValue(string value) : ObservableObject
    {
        private string _text = value;
        public string Text { get => _text; set => SetProperty(ref _text, value); }
    }
}

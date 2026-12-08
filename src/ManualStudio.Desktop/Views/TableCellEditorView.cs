using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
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
    private bool _rebuilding;

    public TableCellEditorView()
    {
        var panel = new StackPanel { Spacing = 6 };
        var addRow = new Button { Content = "增加行", Classes = { "small" } };
        var removeRow = new Button { Content = "删除所选行", Classes = { "small" } };
        var addColumn = new Button { Content = "增加列", Classes = { "small" } };
        var removeColumn = new Button { Content = "删除末列", Classes = { "small" } };
        addRow.Click += (_, _) =>
        {
            if (_table is null) return;
            var columns = Math.Max(1, _headers.Count);
            if (_headers.Count == 0)
            {
                AddColumnCore("新列");
                return;
            }
            _rows.Add(NewRow(Enumerable.Repeat("", columns).ToList()));
            Commit();
        };
        removeRow.Click += (_, _) =>
        {
            if (_grid.SelectedItem is CellRow row) { _rows.Remove(row); Commit(); }
        };
        addColumn.Click += (_, _) => AddColumnCore($"第 {_headers.Count + 1} 列");
        removeColumn.Click += (_, _) => RemoveLastColumnCore();

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        tools.Children.Add(addRow);
        tools.Children.Add(removeRow);
        tools.Children.Add(addColumn);
        tools.Children.Add(removeColumn);
        panel.Children.Add(tools);
        panel.Children.Add(_grid);
        Content = panel;
        DataContextChanged += (_, _) => LoadTable();
    }

    public void CommitActiveEdit() => _grid.CommitEdit();

    private void AddColumnCore(string defaultHeader)
    {
        if (_table is null) return;
        var header = new CellValue(_hadHeader || _headers.Any(h => h.Text.Length > 0) ? defaultHeader : "");
        header.PropertyChanged += (_, _) => Commit();
        _headers.Add(header);
        for (var r = 0; r < _rows.Count; r++)
        {
            var cell = new CellValue("");
            cell.PropertyChanged += (_, _) => Commit();
            var updated = new List<CellValue>(_rows[r].Cells) { cell };
            _rows[r] = new CellRow(updated);
        }
        RebuildColumns(weights: null);
        Commit();
    }

    private void RemoveLastColumnCore()
    {
        if (_table is null || _headers.Count <= 1) return;
        _headers.RemoveAt(_headers.Count - 1);
        for (var r = 0; r < _rows.Count; r++)
        {
            var updated = _rows[r].Cells.Take(_headers.Count).ToList();
            _rows[r] = new CellRow(updated);
        }
        RebuildColumns(weights: null);
        Commit();
    }

    private void LoadTable()
    {
        _rebuilding = true;
        try
        {
            _table = null;
            _rows.Clear(); _headers.Clear(); _grid.Columns.Clear();
            if (DataContext is not TableBlockViewModel table) return;
            var content = (TableBlock)table.ToBlock();
            _hadHeader = content.Header.Count > 0;
            var columnCount = Math.Max(1, content.ColumnCount);
            for (var i = 0; i < columnCount; i++)
            {
                var header = new CellValue(i < content.Header.Count ? content.Header[i] : "");
                header.PropertyChanged += (_, _) => Commit();
                _headers.Add(header);
            }
            RebuildColumns(content.ColumnWeights);
            foreach (var row in content.Rows) _rows.Add(NewRow(row));
            _grid.ItemsSource = _rows;
            _table = table;
        }
        finally
        {
            _rebuilding = false;
        }
    }

    private void RebuildColumns(IReadOnlyList<int>? weights)
    {
        _grid.Columns.Clear();
        for (var i = 0; i < _headers.Count; i++)
        {
            var index = i;
            var header = _headers[i];
            var headerBox = new TextBox
            {
                MinWidth = 70,
                Padding = new Thickness(4, 2),
                PlaceholderText = $"第 {i + 1} 列",
            };
            headerBox.Bind(TextBox.TextProperty, new Binding(nameof(CellValue.Text))
            {
                Source = header,
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            });
            _grid.Columns.Add(new DataGridTemplateColumn
            {
                Header = headerBox,
                Width = new DataGridLength(weights is not null && index < weights.Count
                    ? Math.Max(1, weights[index]) : 1, DataGridLengthUnitType.Star),
                MinWidth = 80,
                CellTemplate = new FuncDataTemplate<CellRow>((row, _) =>
                {
                    var box = new TextBox
                    {
                        AcceptsReturn = true,
                        TextWrapping = TextWrapping.Wrap,
                        BorderThickness = new Thickness(0),
                        Background = Brushes.Transparent,
                        Padding = new Thickness(4, 3),
                        MinHeight = 28,
                    };
                    IDisposable? binding = null;
                    void Rebind(CellRow? currentRow)
                    {
                        binding?.Dispose();
                        binding = null;
                        if (currentRow is not null && index < currentRow.Cells.Count)
                        {
                            binding = box.Bind(TextBox.TextProperty, new Binding(nameof(CellValue.Text))
                            {
                                Source = currentRow.Cells[index],
                                Mode = BindingMode.TwoWay,
                                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                            });
                        }
                        else
                        {
                            box.Text = "";
                        }
                    }
                    // DataGrid recycles row containers while scrolling: rebind whenever DataContext switches to another row.
                    box.DataContextChanged += (_, _) => Rebind(box.DataContext as CellRow);
                    box.DetachedFromVisualTree += (_, _) => { binding?.Dispose(); binding = null; };
                    Rebind(row);
                    return box;
                }),
            });
        }
    }

    private CellRow NewRow(IReadOnlyList<string> values)
    {
        var cells = Enumerable.Range(0, _headers.Count)
            .Select(i => new CellValue(i < values.Count ? values[i] : "")).ToList();
        foreach (var cell in cells) cell.PropertyChanged += (_, _) => Commit();
        return new CellRow(cells);
    }

    private void Commit()
    {
        if (_rebuilding) return;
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

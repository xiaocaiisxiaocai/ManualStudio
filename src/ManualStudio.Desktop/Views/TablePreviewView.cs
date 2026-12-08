using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using ManualStudio.Core.Content;

namespace ManualStudio.Desktop.Views;

/// <summary>Read-only, dynamically-columned preview of a <see cref="TableBlock"/>.</summary>
public sealed class TablePreviewView : UserControl
{
    private readonly DataGrid _grid;
    private readonly TextBlock _status;

    public TablePreviewView()
    {
        _grid = new DataGrid
        {
            AutoGenerateColumns = false,
            CanUserSortColumns = false,
            CanUserReorderColumns = false,
            IsReadOnly = true,
            GridLinesVisibility = DataGridGridLinesVisibility.All,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            MaxHeight = 480,
            MinHeight = 42,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _status = new TextBlock
        {
            FontSize = 12,
            Foreground = Brushes.DimGray,
            Margin = new Thickness(2, 5, 0, 0),
        };
        Content = new StackPanel
        {
            Children = { _grid, _status },
        };
        DataContextChanged += (_, _) => Rebuild(DataContext as TableBlock);
    }

    private void Rebuild(TableBlock? table)
    {
        _grid.Columns.Clear();
        if (table is null)
        {
            _grid.ItemsSource = null;
            _grid.IsVisible = false;
            _status.Text = "";
            return;
        }

        var columnCount = table.ColumnCount;
        if (columnCount == 0)
        {
            _grid.ItemsSource = null;
            _grid.IsVisible = false;
            _status.Text = "空表格";
            return;
        }

        for (var index = 0; index < columnCount; index++)
        {
            var cellIndex = index;
            var weight = table.ColumnWeights is { Count: > 0 } weights && index < weights.Count && weights[index] > 0
                ? weights[index]
                : 1;
            _grid.Columns.Add(new DataGridTemplateColumn
            {
                Header = index < table.Header.Count && table.Header[index].Length > 0
                    ? table.Header[index]
                    : $"第 {index + 1} 列",
                Width = new DataGridLength(weight, DataGridLengthUnitType.Star),
                MinWidth = 72,
                CellTemplate = new FuncDataTemplate<TablePreviewRow>((row, _) =>
                {
                    var cell = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(6, 4),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    // DataGrid recycles cells during scrolling: refresh rendered inline markers whenever DataContext changes.
                    cell.DataContextChanged += (sender, _) =>
                    {
                        if (sender is TextBlock tb)
                            MarkedText.SetText(tb, (tb.DataContext as TablePreviewRow)?.Cell(cellIndex) ?? "");
                    };
                    MarkedText.SetText(cell, row?.Cell(cellIndex) ?? "");
                    return cell;
                }),
            });
        }

        _grid.ItemsSource = table.Rows.Select(row => new TablePreviewRow(row)).ToList();
        _grid.IsVisible = true;
        _status.Text = $"{table.Rows.Count} 行 × {columnCount} 列";
    }

    private sealed class TablePreviewRow(IReadOnlyList<string> cells)
    {
        public string Cell(int index) => index < cells.Count ? cells[index] : "";
    }
}

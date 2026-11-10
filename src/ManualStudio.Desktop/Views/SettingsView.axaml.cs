using Avalonia.Controls;

namespace ManualStudio.Desktop.Views;

public partial class SettingsView : UserControl
{
    private const double TwoColumnThreshold = 1100;
    private bool? _isTwoColumn;

    public SettingsView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        ArrangeCards(twoColumns: false);
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ArrangeCards(e.NewSize.Width >= TwoColumnThreshold);

    /// <summary>
    /// Wide windows show the cards two per row, narrow ones one per row. Only existing controls move, so typed input survives
    /// a resize. The everyday cards and the collapsed translation/AI section are arranged the same way.
    /// </summary>
    private void ArrangeCards(bool twoColumns)
    {
        if (_isTwoColumn == twoColumns)
            return;

        _isTwoColumn = twoColumns;
        Arrange(SettingsSections, [BasicInfoCard, CompanyInfoCard, BackupCard, DiagnosticsCard], twoColumns);
        Arrange(AdvancedSections, [GoogleCard, AiCard], twoColumns);
    }

    private static void Arrange(Grid grid, Control[] cards, bool twoColumns)
    {
        grid.ColumnDefinitions[1].Width = twoColumns ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        grid.ColumnSpacing = twoColumns ? 12 : 0;
        for (var index = 0; index < cards.Length; index++)
        {
            Grid.SetRow(cards[index], twoColumns ? index / 2 : index);
            Grid.SetColumn(cards[index], twoColumns ? index % 2 : 0);
        }

        grid.RowDefinitions.Clear();
        var rowCount = twoColumns ? (cards.Length + 1) / 2 : cards.Length;
        for (var row = 0; row < rowCount; row++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
    }
}

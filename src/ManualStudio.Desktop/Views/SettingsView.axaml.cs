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

    private void ArrangeCards(bool twoColumns)
    {
        if (_isTwoColumn == twoColumns)
            return;

        _isTwoColumn = twoColumns;
        SettingsSections.ColumnDefinitions[1].Width = twoColumns
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        SettingsSections.ColumnSpacing = twoColumns ? 12 : 0;

        Control[] cards =
        [
            BasicInfoCard,
            CompanyInfoCard,
            BackupCard,
            GoogleCard,
            AiCard,
            DiagnosticsCard,
        ];

        for (var index = 0; index < cards.Length; index++)
        {
            Grid.SetRow(cards[index], twoColumns ? index / 2 : index);
            Grid.SetColumn(cards[index], twoColumns ? index % 2 : 0);
        }

        SettingsSections.RowDefinitions.Clear();
        var rowCount = twoColumns ? 3 : 6;
        for (var row = 0; row < rowCount; row++)
            SettingsSections.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
    }
}

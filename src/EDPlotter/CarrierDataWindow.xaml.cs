using System.Windows;
using System.Windows.Input;

namespace EDPlotter;

public enum CarrierDataView
{
    Manifest,
    JumpLog,
    Facts
}

public partial class CarrierDataWindow : Window
{
    public CarrierDataWindow(
        CarrierDataView view,
        MainWindow owner,
        string carrierIdentity,
        string manifestSummary)
    {
        InitializeComponent();
        Owner = owner;
        DataContext = owner;
        RefreshContext(carrierIdentity, manifestSummary);

        switch (view)
        {
            case CarrierDataView.Manifest:
                Title = "EDPlotter - Cargo Manifest";
                DetailTitleText.Text = "CARGO MANIFEST";
                DetailSubtitleText.Text = "COMPLETE CARGO, SALES, AND PURCHASE ORDERS";
                ManifestPanel.Visibility = Visibility.Visible;
                break;
            case CarrierDataView.JumpLog:
                Title = "EDPlotter - Jump Log";
                DetailTitleText.Text = "JUMP LOG";
                DetailSubtitleText.Text = "COMPLETE REQUEST, DEPARTURE, AND ARRIVAL HISTORY";
                JumpLogPanel.Visibility = Visibility.Visible;
                break;
            case CarrierDataView.Facts:
                Title = "EDPlotter - Carrier Facts";
                DetailTitleText.Text = "CARRIER FACTS";
                DetailSubtitleText.Text = "COMPLETE JOURNAL TELEMETRY FOR THE SELECTED CARRIER";
                FactsPanel.Visibility = Visibility.Visible;
                break;
        }
    }

    public void RefreshContext(string carrierIdentity, string manifestSummary)
    {
        CarrierIdentityText.Text = carrierIdentity.ToUpperInvariant();
        ManifestSummaryText.Text = manifestSummary;
    }

    private void CopyCarrierJumpSystem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem { Tag: string field } ||
            JumpLogDataGrid.SelectedItem is not EDPlotter.Models.CarrierJumpRecord jump)
        {
            return;
        }

        var system = field == "FromSystem" ? jump.FromSystem : jump.DestinationSystem;
        if (!string.IsNullOrWhiteSpace(system))
        {
            System.Windows.Clipboard.SetText(system);
        }
    }

    private void JumpLogDataGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.DataGrid grid || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (System.Windows.Controls.ItemsControl.ContainerFromElement(grid, source) is System.Windows.Controls.DataGridRow row)
        {
            grid.SelectedItem = row.Item;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
}

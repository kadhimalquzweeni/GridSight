using System.Windows;

namespace GridSight.Desktop;

public partial class MainWindow
{
    private async void DatasetBrowserNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        AnalysisView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        TerminalView.Visibility = Visibility.Collapsed;
        PointCloudView.Visibility = Visibility.Collapsed;
        DatasetBrowserView.Visibility = Visibility.Visible;
        SetPageHeader("WORKSPACE / DATA", "Dataset browser", "Browse registered surveys, inspect spatial coverage, compare versions and submit analyses through the GridSight API.");
        await DatasetBrowserView.ActivateAsync();
    }
}

using System.Windows;

namespace GridSight.Desktop;

public partial class MainWindow
{
    private async void NetworkExplorerNavButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardView.Visibility=Visibility.Collapsed;
        MapView.Visibility=Visibility.Collapsed;
        AnalysisView.Visibility=Visibility.Collapsed;
        HistoryView.Visibility=Visibility.Collapsed;
        TerminalView.Visibility=Visibility.Collapsed;
        PointCloudView.Visibility=Visibility.Collapsed;
        DatasetBrowserView.Visibility=Visibility.Collapsed;
        NetworkExplorerView.Visibility=Visibility.Visible;
        SetPageHeader("WORKSPACE / ASSETS","Network asset management","Organise utility networks into routes, circuits, spans and support structures. Link registered surveys to the assets they document.");
        await NetworkExplorerView.ActivateAsync();
    }
}
using System.Windows;

namespace GridSight.Desktop;

public partial class MainWindow
{
    private void OpenNetworkMap(string path)
    {
        try
        {
            DashboardView.Visibility = Visibility.Collapsed;
            AnalysisView.Visibility = Visibility.Collapsed;
            HistoryView.Visibility = Visibility.Collapsed;
            TerminalView.Visibility = Visibility.Collapsed;
            PointCloudView.Visibility = Visibility.Collapsed;
            DatasetBrowserView.Visibility = Visibility.Collapsed;
            NetworkExplorerView.Visibility = Visibility.Collapsed;
            MapView.Visibility = Visibility.Visible;
            MapView.LoadNetworkMap(path);
            SetPageHeader("WORKSPACE / NETWORK GIS", "Network-wide GIS", "Explore registered utility network assets stored in PostgreSQL/PostGIS. Select mapped features to inspect their registered attributes.");
        }
        catch (Exception exception)
        {
            ShowError("Unable to load network map", exception);
        }
    }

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
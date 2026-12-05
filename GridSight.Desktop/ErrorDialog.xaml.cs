using System.Windows;

namespace GridSight.Desktop;

public partial class ErrorDialog : Window
{
    public ErrorDialog(string title, string message)
    {
        InitializeComponent();
        Title = title;
        DialogTitleText.Text = title;
        MessageText.Text = message;
    }

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(MessageText.Text);
            CopyStatusText.Text = "Message copied";
        }
        catch (Exception exception)
        {
            CopyStatusText.Text = $"Copy failed: {exception.Message}";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

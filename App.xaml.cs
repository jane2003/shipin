using System.Windows;

namespace CropResize;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        string? initialFile = e.Args.Length > 0 ? e.Args[0] : null;
        var mainWindow = new MainWindow(initialFile);
        mainWindow.Show();
    }
}

using System.Windows;

namespace Olive;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        window.Show();
        // Allows "Open with..."; with no argument the app starts on a new, unnamed file.
        if (e.Args.Length > 0) window.OpenFile(e.Args[0]);
    }
}

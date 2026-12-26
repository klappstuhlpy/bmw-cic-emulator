using System.Windows;

namespace Workbench;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e)
    {
        if (e.Args.Contains("--selftest")) { Shutdown(KeyMap.SelfTest() && Routes.SelfTest() && Usb.SelfTest() ? 0 : 1); return; }
        new MainWindow().Show();
    }
}

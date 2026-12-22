using System.Windows;

namespace Printly.Setup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--silent"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(SetupWindow.RunSilently(e.Args.Contains("--uninstall")));
            return;
        }
        new SetupWindow().Show();
    }
}

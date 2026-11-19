using System.Threading;
using System.Windows;
namespace Printly;
public partial class App : System.Windows.Application
{
    private Mutex? instance;
    private EventWaitHandle? reveal;
    private RegisteredWaitHandle? waiter;
    private EventWaitHandle? quit;
    private RegisteredWaitHandle? quitWaiter;
    protected override void OnStartup(StartupEventArgs e)
    {
        instance = new Mutex(true, @"Local\Printly.Desktop", out bool first);
        if (!first)
        {
            try { using var signal = EventWaitHandle.OpenExisting(e.Args.Contains("--quit") ? @"Local\Printly.Quit" : @"Local\Printly.Reveal"); signal.Set(); } catch { }
            Shutdown(); return;
        }
        if (e.Args.Contains("--quit")) { Shutdown(); return; }
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        reveal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Printly.Reveal");
        base.OnStartup(e);
        var window = new MainWindow(); MainWindow = window;
        waiter = ThreadPool.RegisterWaitForSingleObject(reveal, (_, _) => Dispatcher.BeginInvoke(window.Reveal), null, Timeout.Infinite, false);
        quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Printly.Quit");
        quitWaiter = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => Dispatcher.InvokeAsync(async () => await window.QuitAsync()), null, Timeout.Infinite, false);
        window.Show();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        quitWaiter?.Unregister(null); quit?.Dispose(); waiter?.Unregister(null); reveal?.Dispose();
        if (instance is not null) { try { instance.ReleaseMutex(); } catch (ApplicationException) { } instance.Dispose(); }
        base.OnExit(e);
    }
}

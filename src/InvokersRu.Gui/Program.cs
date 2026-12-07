using System;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace InvokersRu.Gui;

internal static class Program
{
    internal const string TrayArgument = "--tray";
    private const string SingleInstanceMutex = @"Local\InvokersRu.Gui.SingleInstance";
    private const string ShowWindowEvent = @"Local\InvokersRu.Gui.ShowWindow";

    [STAThread]
    private static void Main(string[] args)
    {
        // A second start (for example the Start-menu shortcut while the patcher waits in the tray)
        // only brings the running window forward; two patchers never check or write at the same time.
        using var single = new Mutex(true, SingleInstanceMutex, out bool firstInstance);
        if (!firstInstance)
        {
            try
            {
                using EventWaitHandle show = EventWaitHandle.OpenExisting(ShowWindowEvent);
                show.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // The other instance is still starting or already exiting; nothing to bring forward.
            }
            return;
        }

        using var running = new Mutex(false, PatcherUpdateProtocol.RunningMutex);
        using var showRequests = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEvent);
        ApplicationConfiguration.Initialize();
        bool startInTray = args.Any(argument => string.Equals(argument, TrayArgument, StringComparison.OrdinalIgnoreCase));
        var form = new MainForm(startInTray);
        RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(showRequests, (_, _) =>
        {
            try
            {
                if (form.IsHandleCreated && !form.IsDisposed) form.BeginInvoke(form.ShowFromTray);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                // The window is closing; there is nothing to bring forward.
            }
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        try
        {
            Application.Run(form);
        }
        finally
        {
            registration.Unregister(null);
        }
    }
}

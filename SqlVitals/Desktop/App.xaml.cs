using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace SqlVitals.Desktop;

public partial class App : System.Windows.Application
{
    // One SqlVitals per Windows session: a second copy would monitor the same servers again,
    // write the same history file and raise every notification twice. Easy to start by
    // accident once closing the window leaves SqlVitals running in the tray (#35).
    private const string InstanceMutexName = @"Local\SqlVitals.Desktop.SingleInstance";
    private const string ShowEventName     = @"Local\SqlVitals.Desktop.Show";

    // Held for the life of the process; Windows releases it when the process ends.
    [SuppressMessage("CodeQuality", "IDE0052", Justification = "Holding it is the point: it keeps the single-instance mutex alive")]
    private static System.Threading.Mutex? _instanceMutex;

    /// <summary>
    /// Set when SqlVitals is really quitting (Exit in the tray menu, Windows signing out or
    /// shutting down), so closing the window doesn't just hide it to the tray.
    /// </summary>
    public bool IsExiting { get; set; }

    /// <summary>Why Windows is ending the session, when it is: shutting down, or signing out (#170).</summary>
    public System.Windows.ReasonSessionEnding? SessionEndingReason { get; private set; }

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        // Created before the mutex, so a second copy that finds the mutex always finds this too.
        var showEvent = new System.Threading.EventWaitHandle(
            false, System.Threading.EventResetMode.AutoReset, ShowEventName);
        _instanceMutex = new System.Threading.Mutex(true, InstanceMutexName, out var isFirst);
        if (!isFirst)
        {
            // Let the running copy come to the front, then ask it to show its window.
            AllowSetForegroundWindow(AsfwAny);
            showEvent.Set();
            Shutdown();
            return;
        }

        var showListener = new System.Threading.Thread(() =>
        {
            while (showEvent.WaitOne())
                Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowFromTray());
        })
        { IsBackground = true, Name = "SqlVitals show listener" };
        showListener.Start();

        SessionEnding += (_, args) =>
        {
            IsExiting           = true;
            SessionEndingReason = args.ReasonSessionEnding;
        };

        // An empty grid's "Loading…" in the light theme App.xaml starts with (#117); a theme switch makes it again.
        Controls.LoadingPlaceholder.UseTheme(Resources);

        // The app's services (#182, #166), before anything asks; the main window is one of them,
        // which only the app refers to (#191).
        var services = Services.CompositionRoot.Start(s => s.AddSingleton<MainWindow>());

        Services.FileLog.DeleteExpiredFiles();

        // The cache (#257): expired results purged, or cache.db deleted when it is only kept while
        // SqlVitals is open and the last run didn't close cleanly. In the background, never failing the start.
        _cache = services.GetRequiredService<Services.CacheService>();
        _ = _cache.StartAsync();
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Failures off the UI thread never reach DispatcherUnhandledException.
        System.AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is System.Exception ex)
                Services.AppLog.Error("Unhandled exception on a background thread", ex);
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            Services.AppLog.Error("Unobserved task exception", args.Exception);

        // Entra MFA prompts through Windows' account broker, which needs a window to belong to.
        var mainWindow = services.GetRequiredService<MainWindow>();
        Services.EntraSignIn.MainWindow = new System.Windows.Interop.WindowInteropHelper(mainWindow).EnsureHandle();
        if (!Services.EntraSignIn.Install())
            Services.AppLog.Info("Entra MFA sign-in: SqlClient's provider isn't registered, so sign-in prompts may fail.");
        mainWindow.Show();
    }

    // Set once the app's services are built: a second copy that only hands over has none.
    private Services.CacheService? _cache;

    /// <summary>The last window closed: with Only while SqlVitals is open, the cache goes too (#257).</summary>
    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        try { _cache?.Close(); }
        catch (System.Exception ex) { Services.AppLog.Error("Cache: couldn't delete the cache on exit", ex); }
        base.OnExit(e);
    }

    private const int AsfwAny = -1;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);

    private void OnDispatcherUnhandledException(object sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        Services.AppLog.Error("Unhandled exception", e.Exception);
        Services.CompositionRoot.Get<Services.IDialogService>().Error(
            $"An unexpected error occurred:\n\n{Services.ConnectionSettingsService.RedactSecrets(e.Exception.Message)}",
            "SqlVitals");
        e.Handled = true;
    }
}

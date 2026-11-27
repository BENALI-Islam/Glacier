using Glacier.App.Services;
using Glacier.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;

namespace Glacier.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        // Diagnostic aid: GLACIER_TRACE_EXCEPTIONS=1 records every first-chance exception with its stack, flushed immediately.
        if (Environment.GetEnvironmentVariable("GLACIER_TRACE_EXCEPTIONS") == "1")
            AppDomain.CurrentDomain.FirstChanceException += (_, e) => WriteCrashReport("first-chance", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrashReport("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashReport("Task", e.Exception);
            e.SetObserved();
        };
    }

    // A crash must never vanish without a trace, and a faulty handler must not take the whole shell down.
    // The report is written synchronously (the buffered log would be lost when the process dies), then the
    // app keeps running and tells the user instead of closing their windows.
    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteCrashReport("UI", e.Exception);
        e.Handled = true;
        try { _window?.ReportUnexpectedError(e.Exception); } catch (Exception) { }
    }

    private void WriteCrashReport(string source, Exception? exception)
    {
        try
        {
            var directory = _crashDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glacier", "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "crash.log"),
                $"{DateTimeOffset.Now:O} [{source}] {exception}{Environment.NewLine}{Environment.NewLine}");
            _services?.GetService<ILogger<App>>()?.LogCritical(exception, "Unhandled {Source} exception", source);
        }
        catch (Exception) { /* nothing more can be done */ }
    }

    private static readonly string? _crashDirectory = ResolveCrashDirectory();

    private static string? ResolveCrashDirectory()
    {
        var arguments = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(arguments, "--data-dir");
        return index >= 0 && index + 1 < arguments.Length ? Path.Combine(Path.GetFullPath(arguments[index + 1]), "logs") : null;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // File sink creation and environment/directory access run on a worker.
        _services = await Task.Run(() => Bootstrap.CreateServices(Environment.GetCommandLineArgs()));
        var broker = _services.GetRequiredService<OpenRequestBroker>();
        var request = OpenRequestBroker.ParseCommandLine(Environment.GetCommandLineArgs());
        if (await broker.TryForwardAsync(request))
        {
            await _services.DisposeAsync();
            _services = null;
            Exit();
            return;
        }
        broker.Start();
        _window = _services.GetRequiredService<MainWindow>();
        _window.Closed += async (_, _) =>
        {
            await Task.Run(async () => await _services.DisposeAsync());
            _window = null;
        };
        _window.Activate();
        _services.GetRequiredService<ILogger<App>>().LogInformation("Glacier shell activated");
    }
}

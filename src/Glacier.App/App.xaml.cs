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
        UnhandledException += (_, e) =>
            _services?.GetService<ILogger<App>>()?.LogCritical(e.Exception, "Unhandled UI exception");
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

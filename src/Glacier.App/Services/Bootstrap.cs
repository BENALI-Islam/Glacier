using Glacier.App.ViewModels;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;
using Glacier.Core.Settings;
using Glacier.Indexing;
using Glacier.Ipc;
using Glacier.Registration;
using Glacier.Shell;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Glacier.App.Services;

internal static class FastIndexing
{
    public static volatile bool Enabled = true;
}

internal static class Bootstrap
{
    public static ServiceProvider CreateServices(string[] args)
    {
        var dataArg = Array.IndexOf(args, "--data-dir");
        var dataDirectory = dataArg >= 0 && dataArg + 1 < args.Length
            ? Path.GetFullPath(args[dataArg + 1])
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glacier");
        var logDirectory = Path.Combine(dataDirectory, "logs");
        Directory.CreateDirectory(logDirectory);
        var logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Async(sink => sink.File(Path.Combine(logDirectory, "glacier-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 5 * 1024 * 1024,
                rollOnFileSizeLimit: true, retainedFileCountLimit: 2),
                bufferSize: 1024, blockWhenFull: false)
            .CreateLogger();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddSerilog(logger, dispose: true));
        services.AddSingleton<ThemePreference>();
        services.AddSingleton<IFileSystemProvider, LocalFileSystemProvider>();
        services.AddSingleton<IDriveCatalog, LocalDriveCatalog>();
        services.AddSingleton<IFileLauncher, ShellFileLauncher>();
        services.AddSingleton<IFileOperations, LocalFileOperations>();
        services.AddSingleton<ISizeService, LocalSizeService>();
        // Isolate desktop QA from host drives. Normal launches discover every mounted drive.
        var storageArg = Array.IndexOf(args, "--storage-root");
        var storageRoot = storageArg >= 0 && storageArg + 1 < args.Length ? Path.GetFullPath(args[storageArg + 1]) : null;
        // Fast indexing: the first build of an NTFS drive is read from its file table by the packaged
        // Glacier.Config.exe, started with the normal Windows administrator prompt. The app stays unelevated.
        FastIndexing.Enabled = new JsonSettingsStore(dataDirectory).LoadAsync().GetAwaiter().GetResult().FastIndexing;
        var helper = Environment.GetEnvironmentVariable("GLACIER_MFT_HELPER") ?? Path.Combine(AppContext.BaseDirectory, "Glacier.Config.exe");
        var mft = storageRoot is null && !args.Contains("--no-elevation", StringComparer.OrdinalIgnoreCase)
            ? new Glacier.Indexing.Mft.ElevatedMftProvider(helper, Path.Combine(dataDirectory, "mft"), () => FastIndexing.Enabled) : null;
        services.AddSingleton<IStorageStatsService>(_ => new PersistentStorageIndex(Path.Combine(dataDirectory, "storage-index"),
            storageRoot is null ? null : () => [new StorageVolume("Test storage", storageRoot, "Fixture",
                StorageVolumeKind.Local, 1024L * 1024 * 1024, 512L * 1024 * 1024, [])],
            options: new StorageIndexOptions(MftProvider: mft)));
        // Search reads the same background index as Storage Stats (instant, in-memory); until a drive
        // has been indexed it falls back to a bounded live walk.
        services.AddSingleton<ISearchService>(provider =>
            provider.GetRequiredService<IStorageStatsService>() is PersistentStorageIndex index
                ? new IndexedSearchService(index, new LocalSearchService())
                : new LocalSearchService());
        services.AddSingleton<ITagService>(_ => FileTagService.Create(dataDirectory));
        services.AddSingleton<ISettingsStore>(_ => new JsonSettingsStore(dataDirectory));
        services.AddSingleton<IShellRegistration>(_ =>
        {
            var executableDirectory = AppContext.BaseDirectory;
            var launcher = Path.Combine(executableDirectory, "GlacierLauncher.exe");
            if (!File.Exists(launcher))
                launcher = Environment.ProcessPath ?? Path.Combine(executableDirectory, "Glacier.App.exe");
            return new ShellRegistrationManager(dataDirectory, launcher);
        });
        services.AddSingleton<OpenRequestBroker>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
    }
}

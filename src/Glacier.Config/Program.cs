using Glacier.Indexing.Mft;
using Glacier.Registration;

// Elevated mode used by the app for fast indexing: reads NTFS file tables, writes snapshot files.
if (MftHelper.IsRequested(args))
    return MftHelper.Run(args);

var dataDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "Glacier");
var launcher = Path.Combine(AppContext.BaseDirectory, "GlacierLauncher.exe");
var registration = new ShellRegistrationManager(dataDirectory, launcher);

try
{
    if (args.Contains("--enable-default", StringComparer.OrdinalIgnoreCase))
        await registration.EnableAsync();
    else if (args.Contains("--disable-default", StringComparer.OrdinalIgnoreCase))
        await registration.DisableAsync();
    else if (args.Contains("--repair-default", StringComparer.OrdinalIgnoreCase))
        await registration.EnableAsync();
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    try
    {
        Directory.CreateDirectory(Path.Combine(dataDirectory, "logs"));
        await File.AppendAllTextAsync(
            Path.Combine(dataDirectory, "logs", "registration-error.log"),
            $"{DateTimeOffset.Now:O} {ex}\n");
    }
    catch (Exception logException) when (logException is IOException or UnauthorizedAccessException)
    {
    }
    return 1;
}

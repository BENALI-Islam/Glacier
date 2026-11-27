namespace Glacier.App.Services;

// The per-user data folder (--data-dir overrides it for tests).
internal static class AppData
{
    public static string Directory { get; } = Resolve();

    private static string Resolve()
    {
        var arguments = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(arguments, "--data-dir");
        return index >= 0 && index + 1 < arguments.Length
            ? Path.GetFullPath(arguments[index + 1])
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glacier");
    }
}

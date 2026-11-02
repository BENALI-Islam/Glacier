using System.Diagnostics;
using System.Text.Json;
using Glacier.Ipc;

var arguments = Environment.GetCommandLineArgs();
var request = OpenRequestBroker.ParseCommandLine(arguments);
await using var broker = new OpenRequestBroker();
if (await broker.TryForwardAsync(request))
    return 0;

var executableDirectory = AppContext.BaseDirectory;
var appPath = Path.Combine(executableDirectory, "Glacier.App.exe");
var stateDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "Glacier");
var statePath = Path.Combine(stateDirectory, "launcher-state.json");

if (!File.Exists(appPath) || TooManyRecentFailures(statePath))
    return StartExplorer(request);

try
{
    var start = new ProcessStartInfo(appPath)
    {
        UseShellExecute = false,
        WorkingDirectory = executableDirectory
    };
    foreach (var argument in arguments.Skip(1))
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start);
    if (process is null)
        return StartExplorer(request);

    if (!process.WaitForExit(5000))
    {
        ClearOldFailures(statePath);
        return 0;
    }

    RecordFailure(statePath);
    return StartExplorer(request);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    RecordFailure(statePath);
    return StartExplorer(request);
}

static int StartExplorer(OpenRequest request)
{
    var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
    if (!string.IsNullOrWhiteSpace(request.SelectPath))
        start.ArgumentList.Add($"/select,{request.SelectPath}");
    else if (!string.IsNullOrWhiteSpace(request.Path) &&
             !request.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(request.Path);
    Process.Start(start);
    return 0;
}

static bool TooManyRecentFailures(string statePath)
{
    var state = LoadState(statePath);
    var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
    return state.Failures.Count(value => value >= cutoff) >= 3;
}

static void RecordFailure(string statePath)
{
    var state = LoadState(statePath);
    var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
    state.Failures = state.Failures.Where(value => value >= cutoff).Append(DateTimeOffset.UtcNow).ToList();
    SaveState(statePath, state);
}

static void ClearOldFailures(string statePath)
{
    var state = LoadState(statePath);
    var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
    state.Failures = state.Failures.Where(value => value >= cutoff).ToList();
    SaveState(statePath, state);
}

static LauncherState LoadState(string statePath)
{
    try
    {
        return File.Exists(statePath)
            ? JsonSerializer.Deserialize<LauncherState>(File.ReadAllText(statePath)) ?? new LauncherState()
            : new LauncherState();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
    {
        return new LauncherState();
    }
}

static void SaveState(string statePath, LauncherState state)
{
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllText(statePath, JsonSerializer.Serialize(state));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }
}

file sealed class LauncherState
{
    public List<DateTimeOffset> Failures { get; set; } = [];
}

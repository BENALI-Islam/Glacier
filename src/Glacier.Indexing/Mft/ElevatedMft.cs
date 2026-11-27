using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Core.Tests")]

namespace Glacier.Indexing.Mft;

// Supplies a file-table snapshot for a volume, or null when none can be had (the caller then scans folders).
public interface IMftSnapshotProvider
{
    Task<string?> GetSnapshotAsync(string root, CancellationToken ct);
}

// The elevated half: `Glacier.Config.exe --mft-dump C:\ D:\ --out-dir <dir> [--parent <pid>]`.
// Writes <letter>.gmf for every volume it could read and <letter>.err for the ones it could not.
public static class MftHelper
{
    public const string Switch = "--mft-dump";

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        var start = Array.FindIndex(args, argument => argument.Equals(Switch, StringComparison.OrdinalIgnoreCase));
        var roots = args.Skip(start + 1).TakeWhile(argument => !argument.StartsWith("--", StringComparison.Ordinal)).ToArray();
        var directory = ValueOf(args, "--out-dir");
        if (roots.Length == 0 || directory is null) return 2;
        Directory.CreateDirectory(directory);
        Process? parent = null;
        if (int.TryParse(ValueOf(args, "--parent"), out var parentId))
            try { parent = Process.GetProcessById(parentId); } catch (ArgumentException) { }
        var cancelMarker = Path.Combine(directory, "cancel");
        bool Cancelled() => File.Exists(cancelMarker) || (parent is not null && parent.HasExited);

        var failures = 0;
        foreach (var root in roots)
        {
            var letter = char.ToUpperInvariant(root[0]);
            try
            {
                NtfsVolume.Dump(root, Path.Combine(directory, letter + ".gmf"), CancellationToken.None, Cancelled);
            }
            catch (OperationCanceledException) { return 3; }
            catch (Exception ex)
            {
                failures++;
                try { File.WriteAllText(Path.Combine(directory, letter + ".err"), ex.ToString()); } catch (IOException) { }
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static string? ValueOf(string[] args, string name)
    {
        var index = Array.FindIndex(args, argument => argument.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}

// The app half. Starts the helper elevated through the normal Windows consent prompt (one prompt for
// every volume requested within a short window), then hands each snapshot over as soon as it exists.
// The app itself stays unelevated, so drag and drop, the single-instance pipe and UI automation keep working.
public sealed class ElevatedMftProvider(string helperPath, string workDirectory, Func<bool> enabled) : IMftSnapshotProvider
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<string?>> _waiting = new(StringComparer.OrdinalIgnoreCase);
    private bool _running, _declined;

    // The elevation step is invisible to the user, so every outcome is written to mft.log for diagnosis.
    private void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(workDirectory);
            File.AppendAllText(Path.Combine(workDirectory, "mft.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    public Task<string?> GetSnapshotAsync(string root, CancellationToken ct)
    {
        if (!enabled() || _declined || !OperatingSystem.IsWindows() || !File.Exists(helperPath) ||
            root.Length < 2 || root[1] != ':' || !char.IsLetter(root[0]))
            return Task.FromResult<string?>(null);
        TaskCompletionSource<string?> source;
        lock (_gate)
        {
            if (!_waiting.TryGetValue(root, out source!))
            {
                source = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting[root] = source;
            }
            if (!_running)
            {
                _running = true;
                _ = Task.Run(RunBatchAsync);
            }
        }
        return source.Task.WaitAsync(ct);
    }

    private async Task RunBatchAsync()
    {
        try
        {
            await Task.Delay(1500).ConfigureAwait(false); // let every drive register so one prompt covers them all
            Dictionary<string, TaskCompletionSource<string?>> batch;
            lock (_gate) { batch = new(_waiting, StringComparer.OrdinalIgnoreCase); _waiting.Clear(); }
            if (batch.Count > 0) await RunHelperAsync(batch).ConfigureAwait(false);
        }
        catch (Exception ex) { Log("helper batch failed: " + ex); /* callers fall back to scanning */ }
        finally
        {
            bool more;
            lock (_gate) { more = _waiting.Count > 0 && !_declined; _running = more; }
            if (more) _ = Task.Run(RunBatchAsync);
            else lock (_gate) foreach (var source in _waiting.Values) source.TrySetResult(null);
        }
    }

    private async Task RunHelperAsync(Dictionary<string, TaskCompletionSource<string?>> batch)
    {
        var directory = Path.Combine(workDirectory, "mft-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var start = new ProcessStartInfo(helperPath)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(helperPath)!
            };
            start.ArgumentList.Add(MftHelper.Switch);
            foreach (var root in batch.Keys) start.ArgumentList.Add(root);
            start.ArgumentList.Add("--out-dir");
            start.ArgumentList.Add(directory);
            start.ArgumentList.Add("--parent");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            Process? process;
            Log($"starting {helperPath} for {string.Join(", ", batch.Keys)}");
            try { process = Process.Start(start); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // the user declined the prompt
            {
                Log("administrator prompt declined; scanning folders instead");
                _declined = true;
                foreach (var source in batch.Values) source.TrySetResult(null);
                return;
            }
            if (process is null) { foreach (var source in batch.Values) source.TrySetResult(null); return; }
            using (process)
            {
                Log("helper started, waiting for snapshots");
                var pending = new HashSet<string>(batch.Keys, StringComparer.OrdinalIgnoreCase);
                while (pending.Count > 0)
                {
                    foreach (var root in pending.ToArray())
                    {
                        var file = Path.Combine(directory, char.ToUpperInvariant(root[0]) + ".gmf");
                        var failed = File.Exists(Path.ChangeExtension(file, ".err"));
                        if (File.Exists(file) || failed)
                        {
                            Log(failed ? $"helper could not read {root}: {File.ReadAllLines(Path.ChangeExtension(file, ".err")).FirstOrDefault()}" : $"snapshot ready for {root}");
                            batch[root].TrySetResult(failed ? null : file);
                            pending.Remove(root);
                        }
                    }
                    if (pending.Count == 0 || process.HasExited) break;
                    await Task.Delay(400).ConfigureAwait(false);
                }
                foreach (var root in pending)
                {
                    var file = Path.Combine(directory, char.ToUpperInvariant(root[0]) + ".gmf");
                    batch[root].TrySetResult(File.Exists(file) ? file : null);
                    if (!File.Exists(file)) Log($"helper exited without a snapshot for {root}");
                }
            }
        }
        finally
        {
            foreach (var source in batch.Values) source.TrySetResult(null);
            _ = Task.Run(async () =>
            {
                // Importing may still be reading a snapshot; remove the folder shortly after.
                await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
                try { Directory.Delete(directory, true); } catch (Exception) { }
            });
        }
    }
}

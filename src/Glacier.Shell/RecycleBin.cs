using System.Runtime.InteropServices;

namespace Glacier.Shell;

// Restores items that Glacier sent to the Recycle Bin, using the Windows shell's own "undelete".
// The shell namespace is COM and needs an STA thread, so the work runs on a dedicated one.
internal static class RecycleBin
{
    private const int RecycleBinFolder = 10; // ssfBITBUCKET

    public static Task RestoreAsync(IReadOnlyList<string> originalPaths, DateTime trashedAfterUtc)
    {
        var source = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try { Restore(originalPaths, trashedAfterUtc); source.SetResult(); }
            catch (Exception ex) { source.SetException(ex); }
        }) { IsBackground = true, Name = "Glacier recycle bin restore" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return source.Task;
    }

    private static void Restore(IReadOnlyList<string> originalPaths, DateTime trashedAfterUtc)
    {
        var type = Type.GetTypeFromProgID("Shell.Application") ?? throw new IOException("The Windows shell is not available.");
        dynamic shell = Activator.CreateInstance(type)!;
        var missing = new List<string>();
        try
        {
            dynamic bin = shell.NameSpace(RecycleBinFolder);
            var candidates = new List<(dynamic Item, string Original, DateTime Deleted)>();
            foreach (dynamic item in bin.Items())
            {
                string folder = bin.GetDetailsOf(item, 1) ?? string.Empty;   // "Original Location"
                string display = item.Name ?? string.Empty;
                DateTime deleted;
                try { deleted = Convert.ToDateTime(item.ExtendedProperty("System.Recycle.DateDeleted")).ToUniversalTime(); }
                catch (Exception ex) when (ex is COMException or InvalidCastException or FormatException) { deleted = DateTime.MinValue; }
                candidates.Add((item, Path.Combine(folder.Trim(), display), deleted));
            }

            foreach (var path in originalPaths)
            {
                var name = Path.GetFileName(path);
                var folder = Path.GetDirectoryName(path) ?? string.Empty;
                // The shell may hide file extensions in the bin's display names.
                var match = candidates
                    .Where(candidate => string.Equals(Path.GetDirectoryName(candidate.Original), folder, StringComparison.OrdinalIgnoreCase) &&
                                        (string.Equals(Path.GetFileName(candidate.Original), name, StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(Path.GetFileName(candidate.Original), Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase)))
                    .Where(candidate => candidate.Deleted >= trashedAfterUtc.AddSeconds(-5))
                    .OrderByDescending(candidate => candidate.Deleted)
                    .Select(candidate => ((dynamic Item, string, DateTime)?)candidate)
                    .FirstOrDefault();
                if (match is null) { missing.Add(path); continue; }
                match.Value.Item.InvokeVerb("undelete");
            }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
        if (missing.Count > 0)
            throw new IOException("Could not find in the Recycle Bin (it may have been emptied): " + string.Join(", ", missing.Select(Path.GetFileName)));
    }
}

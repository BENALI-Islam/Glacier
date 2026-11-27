namespace Glacier.Indexing;

// Guards the "remove from Storage Stats" action. A folder that is large is often large because it
// is important (Windows, Program Files, the user profile), so those and everything that contains
// them can never be offered for removal from this screen.
public static class StoragePathSafety
{
    private static readonly string[] ProtectedNames =
        ["$Recycle.Bin", "System Volume Information", "Recovery", "Boot", "$WinREAgent", "Config.Msi"];

    public static bool IsProtected(string path, out string reason)
    {
        reason = string.Empty;
        string full;
        try { full = Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = "The path is not valid.";
            return true;
        }

        if (Path.GetPathRoot(full) is { } root && Normalize(root).Equals(full, StringComparison.OrdinalIgnoreCase))
        {
            reason = "A whole drive cannot be removed from Storage Stats.";
            return true;
        }

        var windows = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (IsWithin(full, windows))
        {
            reason = "Windows system files are protected.";
            return true;
        }

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments
        })
        {
            var known = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(known)) continue;
            // The folder itself and anything that contains it, but not the user's own content inside it.
            if (IsWithin(Normalize(known), full))
            {
                reason = "This folder contains important system or profile folders. Open it and remove items inside instead.";
                return true;
            }
        }

        // The "Users" folder holding the profile is covered above (it contains the profile).
        foreach (var segment in full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            if (ProtectedNames.Contains(segment, StringComparer.OrdinalIgnoreCase))
            {
                reason = "This is a protected system folder.";
                return true;
            }
        return false;
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsWithin(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}

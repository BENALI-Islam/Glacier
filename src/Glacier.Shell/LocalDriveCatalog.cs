using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Shell;

public sealed class LocalDriveCatalog : IDriveCatalog
{
    public Task<IReadOnlyList<DriveLocation>> GetLocationsAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<DriveLocation>>(() =>
        {
            var locations = new List<DriveLocation>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!drive.IsReady) continue;
                    var root = drive.RootDirectory.FullName;
                    var name = root.TrimEnd(Path.DirectorySeparatorChar);
                    long? freeSpace = null;
                    // A drive can arrive or disappear between individual metadata
                    // reads. Its mounted root is still useful without a size/label.
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(drive.VolumeLabel))
                            name = $"{drive.VolumeLabel} ({name})";
                        freeSpace = drive.AvailableFreeSpace;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                    locations.Add(new DriveLocation(name, root, freeSpace));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
            return locations;
        }, ct);
}

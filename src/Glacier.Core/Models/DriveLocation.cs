namespace Glacier.Core.Models;

public sealed record DriveLocation(string Name, string RootPath, long? AvailableFreeSpace);

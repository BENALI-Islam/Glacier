namespace Glacier.Core.Settings;

public enum ThemeMode { System, Light, Dark }

public enum FileViewMode { Icons, List, Columns, Gallery, DiskMap }

public enum FileSortKey { Name, Modified, Size, Kind }

public sealed class GlacierSettings
{
    private double _surfaceOpacity = 1;
    public double SurfaceOpacity
    {
        get => _surfaceOpacity;
        set => _surfaceOpacity = double.IsFinite(value) ? Math.Clamp(value, 0.05, 1) : 1;
    }
    public bool EnableAnimations { get; set; } = true;
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public FileViewMode DefaultView { get; set; } = FileViewMode.List;
    public string? DefaultPath { get; set; }
    public bool OpenRequestsInNewTab { get; set; } = true;
    public bool IncludeHiddenItems { get; set; }
    public bool ShowPathBar { get; set; } = true;
    public bool ShowStatusBar { get; set; } = true;
    public bool UseSizeOnDisk { get; set; } = true;
    public int IconSize { get; set; } = 72;
    // Read NTFS file tables with administrator permission (asked once per drive build) for instant indexing.
    public bool FastIndexing { get; set; } = true;
    // Folders always list first; this orders the items inside each group.
    public FileSortKey SortKey { get; set; } = FileSortKey.Name;
    public bool SortDescending { get; set; }
}

/// <summary>Shared appearance preference, independent of any UI framework.</summary>
public sealed class ThemePreference
{
    public ThemeMode Mode { get; private set; } = ThemeMode.System;
    public event EventHandler<ThemeMode>? Changed;

    public void Set(ThemeMode mode)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (Mode == mode)
            return;
        Mode = mode;
        Changed?.Invoke(this, mode);
    }
}

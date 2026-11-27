using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.App.ViewModels;

public sealed record StorageCategoryViewModel(string RootPath, string Name, string SizeText,
    string PercentText, string Color, double Fraction);

public sealed record StorageFolderRow(StorageFolder? Folder, string Name, string SizeText,
    double Percent, string Detail)
{
    public bool CanOpen => Folder is not null;
    // Only real folders can be removed; summary rows ("Files in this folder", "N smaller folders") cannot.
    public bool CanRemove => Folder is not null;
    public string Glyph => CanOpen ? "\uE8B7" : "\uE8A5";
}

public sealed class StorageVolumeViewModel : ObservableObject, IDisposable
{
    private readonly IStorageStatsService _service;
    private StorageVolume _volume;
    private readonly Stack<StorageFolder> _parents = new();
    private CancellationTokenSource? _scanCts;
    private StorageFolder? _tree;
    private StorageFolder? _current;
    private string? _category;
    private bool _isExpanded, _isScanning;
    private string _detailSummary = string.Empty;
    private string _scanStatus = "Saved storage results";
    private int _folderRequest;
    private bool _paused;
    private long _lastFolderReload;

    public StorageVolumeViewModel(StorageVolume volume, IStorageStatsService service)
    {
        _volume = volume;
        _service = service;
        SetCategories(volume.Categories);
    }

    public string Name => _volume.Name;
    public string ScanStatus { get => _scanStatus; private set => SetProperty(ref _scanStatus, value); }
    public string RootPath => _volume.RootPath;
    public string FileSystem => _volume.FileSystem;
    public string KindText => _volume.Kind switch
    {
        StorageVolumeKind.Local => "Local disk",
        StorageVolumeKind.Removable => "Removable storage",
        StorageVolumeKind.Network => "Network storage",
        StorageVolumeKind.RamDisk => "RAM disk",
        _ => "Storage volume"
    };
    public string UsedText => $"{EntryViewModel.FormatSize(Used)} used of {EntryViewModel.FormatSize(_volume.TotalBytes)}";
    public string FreeText => $"{EntryViewModel.FormatSize(_volume.FreeBytes)} free";
    private long Used => Math.Max(0, _volume.TotalBytes - _volume.FreeBytes);
    public string UsedPercentText => $"{Used * 100d / Math.Max(1, _volume.TotalBytes):0.#}% used";
    public ObservableCollection<StorageCategoryViewModel> Categories { get; } = [];
    public ObservableCollection<StorageFolderRow> Folders { get; } = [];
    public bool IsExpanded
    {
        get => _isExpanded;
        private set { if (SetProperty(ref _isExpanded, value)) OnPropertyChanged(nameof(DetailsVisibility)); }
    }
    public string DetailsVisibility => IsExpanded ? "Visible" : "Collapsed";
    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!SetProperty(ref _isScanning, value)) return;
            OnPropertyChanged(nameof(CancelVisibility));
            OnPropertyChanged(nameof(CanRescan));
        }
    }
    public bool CanRescan => !IsScanning;
    public string RefreshLabel => _service is IStorageIndex ? (_paused ? "Resume" : "Check changes") : "Rescan";
    public string PauseLabel => _service is IStorageIndex ? "Pause indexing" : "Cancel scan";
    public string CancelVisibility => IsScanning ? "Visible" : "Collapsed";
    public bool CanGoUp => _service is IStorageIndex
        ? _current is not null && !Path.TrimEndingDirectorySeparator(_current.Path).Equals(Path.TrimEndingDirectorySeparator(RootPath), StringComparison.OrdinalIgnoreCase)
        : _parents.Count > 0;
    public string DetailPath => _current?.Path ?? RootPath;
    public string DetailHeading => _category is null ? "Folder sizes" : $"{_category} by folder";
    public string DetailSummary { get => _detailSummary; private set => SetProperty(ref _detailSummary, value); }

    public async Task ExpandAsync(string? category = null, bool refresh = false)
    {
        IsExpanded = true;
        _category = category == "Unclassified" ? null : category;
        OnPropertyChanged(nameof(DetailHeading));
        if (_service is IStorageIndex index)
        {
            if (refresh) index.Resume(RootPath);
            await LoadIndexedFolderAsync(RootPath);
            return;
        }
        if (!refresh && _tree is not null)
        {
            _parents.Clear();
            ShowFolder(_tree);
            return;
        }
        if (IsScanning) return;
        CancelScan();
        using var request = new CancellationTokenSource();
        _scanCts = request;
        IsScanning = true;
        _tree = _current = null;
        _parents.Clear();
        Folders.Clear();
        OnPropertyChanged(nameof(DetailPath));
        OnPropertyChanged(nameof(CanGoUp));
        DetailSummary = "Measuring folders… You can cancel or keep browsing.";
        try
        {
            var progress = new Progress<StorageScanProgress>(value =>
            {
                if (!ReferenceEquals(_scanCts, request)) return;
                DetailSummary = $"Scanning · {value.Files:N0} files · {EntryViewModel.FormatSize(value.Bytes)} found";
            });
            var tree = await _service.ScanFolderAsync(RootPath, progress, request.Token);
            if (!ReferenceEquals(_scanCts, request)) return;
            _tree = tree;
            var colors = _volume.Categories.ToDictionary(item => item.Name, item => item.Color);
            var categories = tree.Categories.Select(pair => new StorageCategory(pair.Key, pair.Value,
                colors.GetValueOrDefault(pair.Key, CategoryColor(pair.Key)))).ToList();
            if (Used > tree.Bytes)
                categories.Add(new StorageCategory("Unclassified", Used - tree.Bytes, "#5D72D9"));
            SetCategories(categories);
            ShowFolder(tree);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(_scanCts, request)) DetailSummary = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_scanCts, request))
            {
                _scanCts = null;
                IsScanning = false;
            }
        }
    }

    public void OpenFolder(StorageFolder folder)
    {
        if (_service is IStorageIndex) { _ = LoadIndexedFolderAsync(folder.Path); return; }
        if (_current is null || !_current.Children.Contains(folder)) return;
        _parents.Push(_current);
        ShowFolder(folder);
    }

    public void GoUp()
    {
        if (_service is IStorageIndex)
        {
            if (CanGoUp && Path.GetDirectoryName(DetailPath) is { } indexedParent) _ = LoadIndexedFolderAsync(indexedParent);
            return;
        }
        if (_parents.TryPop(out var parent)) ShowFolder(parent);
    }

    public void Collapse()
    {
        IsExpanded = false;
    }

    public void CancelScan()
    {
        if (_service is IStorageIndex index) { index.Pause(RootPath); return; }
        if (_scanCts is null) return;
        _scanCts.Cancel();
        _scanCts = null;
        IsScanning = false;
        DetailSummary = "Scan cancelled. Choose Rescan to measure folder sizes.";
    }

    private void ShowFolder(StorageFolder folder)
    {
        _current = folder;
        var total = BytesFor(folder.Categories);
        var rows = new List<StorageFolderRow>(folder.Children.Count + 2);
        foreach (var child in folder.Children.OrderByDescending(child => BytesFor(child.Categories)))
        {
            var bytes = BytesFor(child.Categories);
            if (_category is not null && bytes == 0) continue;
            var detail = Count(child.FileCount, "file") + (child.SkippedEntries > 0 ? " · partial" : string.Empty);
            rows.Add(new StorageFolderRow(child, child.Name,
                (child.SkippedEntries > 0 ? "≥ " : string.Empty) + EntryViewModel.FormatSize(bytes),
                bytes * 100d / Math.Max(1, total), detail));
        }
        // Huge folders list their largest children; the rest are summarised, not materialised.
        if (folder.OmittedChildren > 0 && _category is null)
            rows.Add(new StorageFolderRow(null, $"{folder.OmittedChildren:N0} smaller folders",
                EntryViewModel.FormatSize(folder.OmittedBytes), folder.OmittedBytes * 100d / Math.Max(1, total),
                "Not listed individually"));
        var direct = BytesFor(folder.DirectFileCategories);
        if (direct > 0)
            rows.Add(new StorageFolderRow(null, "Files in this folder", EntryViewModel.FormatSize(direct),
                direct * 100d / Math.Max(1, total), "Excludes subfolders"));
        SyncRows(rows);
        DetailSummary = $"{EntryViewModel.FormatSize(total)} logical file size · {Count(folder.FileCount, "file")}" +
            (folder.SkippedEntries > 0 ? $" · {folder.SkippedEntries:N0} inaccessible or linked entries skipped" : string.Empty) +
            (Folders.Count == 0 ? " · No matching files" : string.Empty);
        OnPropertyChanged(nameof(DetailPath));
        OnPropertyChanged(nameof(CanGoUp));
    }

    // Updates only the rows that changed. Clearing and refilling the list twice a second while a
    // drive is indexing froze the UI on large folders and reset the user's scroll position.
    private void SyncRows(List<StorageFolderRow> rows)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            if (index >= Folders.Count) Folders.Add(rows[index]);
            else if (!SameRow(Folders[index], rows[index])) Folders[index] = rows[index];
        }
        while (Folders.Count > rows.Count) Folders.RemoveAt(Folders.Count - 1);
    }

    private static bool SameRow(StorageFolderRow current, StorageFolderRow next) =>
        current.Folder?.Path == next.Folder?.Path && current.Name == next.Name &&
        current.SizeText == next.SizeText && current.Detail == next.Detail &&
        Math.Abs(current.Percent - next.Percent) < 0.05;

    // A tiny share is "<0.1%", never a misleading "0%".
    private static string Percent(double value) => value > 0 && value < 0.1 ? "<0.1%" : $"{value:0.#}%";

    private static string Count(long count, string noun) => $"{count:N0} {noun}{(count == 1 ? string.Empty : "s")}";

    private long BytesFor(IReadOnlyDictionary<string, long> categories) =>
        _category is null ? categories.Values.Sum() : categories.GetValueOrDefault(_category);

    private void SetCategories(IEnumerable<StorageCategory> categories)
    {
        var items = categories.Where(item => item.Bytes > 0).ToArray();
        // Logical file sizes may exceed allocated space (sparse/compressed/hard-linked files).
        var denominator = Math.Max(1, Math.Max(_volume.TotalBytes, items.Sum(item => item.Bytes) + _volume.FreeBytes));
        var rows = items.Select(item => new StorageCategoryViewModel(RootPath, item.Name, EntryViewModel.FormatSize(item.Bytes),
                Percent(item.Bytes * 100d / Math.Max(1, Used)), item.Color, item.Bytes / (double)denominator)).ToArray();
        if (Categories.SequenceEqual(rows)) return;
        // Updated in place. Clearing and refilling emptied the legend for a moment, which shrank the page and
        // made the scroll position jump to the top every time indexing refreshed the numbers.
        for (var index = 0; index < rows.Length; index++)
        {
            if (index >= Categories.Count) Categories.Add(rows[index]);
            else if (!Categories[index].Equals(rows[index])) Categories[index] = rows[index];
        }
        while (Categories.Count > rows.Length) Categories.RemoveAt(Categories.Count - 1);
    }

    private static string CategoryColor(string name) => name switch
    {
        "Images" => "#4AA7E8", "Video" => "#A26BE0", "Audio" => "#F29A38",
        "Documents" => "#49B36B", "Archives" => "#E15B64", _ => "#8B8E94"
    };

    public void UpdateVolume(StorageVolume volume)
    {
        _volume = volume;
        foreach (var property in new[] { nameof(Name), nameof(UsedText), nameof(FreeText), nameof(UsedPercentText) })
            OnPropertyChanged(property);
        if (_service is IStorageIndex || _tree is null) SetCategories(volume.Categories);
    }

    public async Task UpdateAsync(IndexedStorageVolume snapshot)
    {
        UpdateVolume(snapshot.Volume);
        IsScanning = snapshot.State is StorageIndexState.Scanning or StorageIndexState.Updating;
        _paused = snapshot.State == StorageIndexState.Paused;
        OnPropertyChanged(nameof(RefreshLabel));
        ScanStatus = snapshot.State is StorageIndexState.Scanning or StorageIndexState.Updating
            ? $"{snapshot.Status} · {snapshot.IndexedFiles:N0} files · {EntryViewModel.FormatSize(snapshot.IndexedBytes)}"
            : snapshot.Status;
        if (!IsExpanded) return;
        // While indexing, snapshots arrive about twice a second; refreshing the open folder at most
        // every two seconds keeps the UI thread free. The final "ready" snapshot always refreshes.
        var busy = snapshot.State is StorageIndexState.Scanning or StorageIndexState.Updating;
        var now = Environment.TickCount64;
        if (busy && now - _lastFolderReload < 2000) return;
        _lastFolderReload = now;
        await LoadIndexedFolderAsync(DetailPath);
    }

    private async Task LoadIndexedFolderAsync(string path)
    {
        if (_service is not IStorageIndex index) return;
        var request = ++_folderRequest;
        var folder = await index.GetFolderAsync(path) ?? await index.GetFolderAsync(RootPath);
        if (request != _folderRequest) return;
        if (folder is not null) ShowFolder(folder);
        else DetailSummary = "Indexing this folder in the background…";
    }

    public void Dispose()
    {
        _folderRequest++;
        // The shared index belongs to the app, never to a tab or card.
        if (_service is not IStorageIndex) CancelScan();
    }
}

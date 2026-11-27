using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;
using Glacier.Core.Settings;

namespace Glacier.App.ViewModels;

public sealed class EntryViewModel : ObservableObject
{
    private string _sizeText;

    public EntryViewModel(FsEntry entry)
    {
        Entry = entry;
        SizeBytes = entry.LogicalSize;
        FileIcon = FileIconPresentation.For(entry.Name);
        _sizeText = entry.LogicalSize is long size ? FormatSize(size) : "Calculating…";
    }

    public FsEntry Entry { get; }

    // The standard user folders carry a small emblem on their front, as in Finder.
    private static readonly Dictionary<string, string> KnownFolderGlyphs = BuildKnownFolderGlyphs();

    private static Dictionary<string, string> BuildKnownFolderGlyphs()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        void Add(string? path, string glyph)
        {
            if (!string.IsNullOrWhiteSpace(path)) map[Path.TrimEndingDirectorySeparator(path)] = glyph;
        }
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "");
        Add(string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, "Downloads"), "");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "");
        return map;
    }

    public string FolderGlyph => IsDirectory && KnownFolderGlyphs.TryGetValue(Path.TrimEndingDirectorySeparator(FullPath), out var glyph)
        ? glyph : string.Empty;

    // ----- thumbnails -----
    // Set once by the app. Photos, videos and PDFs show their real preview, like Finder; everything else
    // keeps the drawn document icon. Only items that are actually on screen are asked for a thumbnail
    // (the binding is evaluated when a container is realised), so large folders stay cheap.
    public static Func<string, long, Task<object?>>? ThumbnailLoader { get; set; }

    private static readonly HashSet<string> ThumbnailExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".ico",
        ".mp4", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".m4v", ".pdf"
    };

    private WeakReference<object>? _thumbnail;
    private bool _thumbnailRequested;

    public bool CanHaveThumbnail => !IsDirectory && ThumbnailExtensions.Contains(Path.GetExtension(Entry.Name));
    public bool HasThumbnail => _thumbnail is not null && _thumbnail.TryGetTarget(out _);
    public bool ShowsDocumentIcon => !IsDirectory && !HasThumbnail;
    // The visual tree of an icon never changes shape: the document layer is there for every file and the
    // thumbnail layer sits on top, fading in (opacity only) once its picture exists. Adding and removing
    // elements while the interface is being read or recycled is what used to take the app down.
    public bool IsDocument => !IsDirectory;
    // Shortcuts get the alias arrow Finder puts on aliases, drawn inside the page.
    public bool IsShortcut => !IsDirectory && Path.GetExtension(Entry.Name).ToLowerInvariant() is ".lnk" or ".url";
    private bool _isCut;
    // Items waiting to be moved (Cut) are drawn faded, as in Finder's drag/cut feedback.
    public bool IsCut
    {
        get => _isCut;
        set { if (SetProperty(ref _isCut, value)) OnPropertyChanged(nameof(ItemOpacity)); }
    }
    public double ItemOpacity => _isCut ? 0.45 : 1;

    public double ThumbnailOpacity => HasThumbnail ? 1 : 0;

    public object? Thumbnail
    {
        get
        {
            if (_thumbnail is not null && _thumbnail.TryGetTarget(out var image)) return image;
            RequestThumbnail();
            return null;
        }
    }

    private void RequestThumbnail()
    {
        if (_thumbnailRequested || !CanHaveThumbnail || ThumbnailLoader is not { } loader) return;
        _thumbnailRequested = true;
        _ = LoadThumbnailAsync(loader);
    }

    private async Task LoadThumbnailAsync(Func<string, long, Task<object?>> loader)
    {
        try
        {
            var image = await loader(FullPath, Entry.ModifiedAt?.UtcTicks ?? 0);
            if (image is null) return;
            _thumbnail = new WeakReference<object>(image);
            OnPropertyChanged(nameof(Thumbnail));
            OnPropertyChanged(nameof(HasThumbnail));
            OnPropertyChanged(nameof(ShowsDocumentIcon));
            OnPropertyChanged(nameof(ThumbnailOpacity));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or ArgumentException or NotSupportedException) { }
        finally { _thumbnailRequested = false; }
    }

    // Numeric size for sorting; folders fill it in once their size is known.
    public long? SizeBytes { get; set; }
    public string Name => Entry.Name;
    public string FullPath => Entry.Path.Value;
    public bool IsDirectory => Entry.IsDirectory;
    public string ModifiedText => Entry.ModifiedAt?.ToLocalTime().ToString("g") ?? "—";
    public string KindText => Entry.IsDirectory
        ? "Folder"
        : string.IsNullOrEmpty(Path.GetExtension(Entry.Name))
            ? "File"
            : $"{Path.GetExtension(Entry.Name).TrimStart('.').ToUpperInvariant()} file";
    public FileIconPresentation FileIcon { get; }
    public string IconGlyph => Entry.IsDirectory ? "\uE8B7" : FileIcon.Glyph;

    public string SizeText
    {
        get => _sizeText;
        set => SetProperty(ref _sizeText, value);
    }

    // Tags are shown as up to three overlapping coloured dots on the file icon (Finder style). The dots are fixed
    // elements bound to these colours (null = no dot), so the icon's visual tree never changes shape.
    private string?[] _tagColors = new string?[3];
    public string? TagColor1 => _tagColors[0];
    public string? TagColor2 => _tagColors[1];
    public string? TagColor3 => _tagColors[2];
    public bool HasTags => _tagColors[0] is not null;
    // The white ring behind each dot is its own element, filled only when a dot exists.
    public string? TagRing1 => _tagColors[0] is null ? null : "#FFFFFF";
    public string? TagRing2 => _tagColors[1] is null ? null : "#FFFFFF";
    public string? TagRing3 => _tagColors[2] is null ? null : "#FFFFFF";

    public void SetTags(IEnumerable<Tag> tags)
    {
        var colors = new string?[3];
        var index = 0;
        foreach (var color in tags.Select(tag => tag.Color).Distinct(StringComparer.OrdinalIgnoreCase).Take(3)) colors[index++] = color;
        _tagColors = colors;
        OnPropertyChanged(nameof(TagColor1));
        OnPropertyChanged(nameof(TagColor2));
        OnPropertyChanged(nameof(TagColor3));
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(TagRing1));
        OnPropertyChanged(nameof(TagRing2));
        OnPropertyChanged(nameof(TagRing3));
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }
}

public sealed record LocationViewModel(string Name, string Path, string Glyph, string? Detail = null);

public sealed class BrowserTabViewModel : ObservableObject
{
    private string _title;
    private string _path;

    public BrowserTabViewModel(string title, string path, bool isStorage = false)
    {
        _title = title;
        _path = path;
        IsStorage = isStorage;
    }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string Path
    {
        get => _path;
        set => SetProperty(ref _path, value);
    }

    public bool IsStorage { get; }
    internal Stack<string> Back { get; } = new();
    internal Stack<string> Forward { get; } = new();
}

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IFileSystemProvider _fileSystem;
    private readonly IFileLauncher _launcher;
    private readonly IFileOperations _operations;
    private readonly ISizeService _sizes;
    private readonly ISearchService _search;
    private readonly IStorageStatsService _storageStats;
    private readonly ITagService _tags;
    private readonly ISettingsStore _settingsStore;
    private readonly IDriveCatalog _driveCatalog;
    private readonly CancellationTokenSource _locationsCts = new();
    private int _refreshingLocations;
    private readonly SemaphoreSlim _sizeGate = new(2, 2);
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private CancellationTokenSource? _navigationCts;
    private IDisposable? _watchSubscription;
    private GlacierSettings _settings = new();
    private EntryViewModel[] _selection = [];
    private string _currentPath = string.Empty;
    private string _title = "Home";
    private string _statusText = "Ready";
    private string _availableSpaceText = string.Empty;
    private bool _isBusy;
    private bool _canGoBack;
    private bool _canGoForward;
    private FileViewMode _viewMode = FileViewMode.List;
    private string _storageSummary = "Storage overview";
    private BrowserTabViewModel? _currentTab;
    private BrowserTabViewModel? _lastBrowserTab;
    private Task? _storageLoad;
    private readonly SemaphoreSlim _storageUiGate = new(1, 1);
    private bool _disposed;
    private FileOperationViewModel? _currentOperation;
    private bool _isOperationPanelOpen;

    public MainWindowViewModel(
        ThemePreference theme,
        IFileSystemProvider fileSystem,
        IFileLauncher launcher,
        IFileOperations operations,
        ISizeService sizes,
        ISearchService search,
        IStorageStatsService storageStats,
        ITagService tags,
        ISettingsStore settingsStore,
        IDriveCatalog driveCatalog)
    {
        Theme = theme;
        _fileSystem = fileSystem;
        _launcher = launcher;
        _operations = operations;
        _sizes = sizes;
        _search = search;
        _storageStats = storageStats;
        if (storageStats is IStorageIndex index) index.Changed += OnStorageIndexChanged;
        _tags = tags;
        _settingsStore = settingsStore;
        _driveCatalog = driveCatalog;
    }

    public ThemePreference Theme { get; }
    public ObservableCollection<EntryViewModel> Entries { get; } = [];
    public ObservableCollection<LocationViewModel> Locations { get; } = [];
    public ObservableCollection<StorageVolumeViewModel> StorageVolumes { get; } = [];
    public ObservableCollection<BrowserTabViewModel> Tabs { get; } = [];
    public FileOperationViewModel? CurrentOperation
    {
        get => _currentOperation;
        private set => SetProperty(ref _currentOperation, value);
    }
    public bool IsOperationPanelOpen
    {
        get => _isOperationPanelOpen;
        set => SetProperty(ref _isOperationPanelOpen, value);
    }
    public bool IsOperationRunning => CurrentOperation?.IsRunning == true;
    public bool HasSelection => _selection.Length > 0;
    public bool HasSingleSelection => _selection.Length == 1;
    public bool CanOpenInNewTab => HasSingleSelection && _selection[0].IsDirectory;
    public bool CanEditSelection => HasSelection && CanTransferFiles && !IsOperationRunning;
    public bool CanRenameSelection => HasSingleSelection && CanTransferFiles && !IsOperationRunning;
    public bool CanEditFolder => CanTransferFiles && !IsOperationRunning;

    public string CurrentPath
    {
        get => _currentPath;
        private set { if (SetProperty(ref _currentPath, value)) NotifyFileCommandState(); }
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string AvailableSpaceText
    {
        get => _availableSpaceText;
        private set => SetProperty(ref _availableSpaceText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public bool CanGoBack
    {
        get => _canGoBack;
        private set => SetProperty(ref _canGoBack, value);
    }

    public bool CanGoForward
    {
        get => _canGoForward;
        private set => SetProperty(ref _canGoForward, value);
    }

    public FileViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (!SetProperty(ref _viewMode, value))
                return;
            if (value != FileViewMode.DiskMap)
            {
                _settings.DefaultView = value;
                _ = _settingsStore.SaveAsync(_settings);
            }
            ViewModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string StorageSummary
    {
        get => _storageSummary;
        private set => SetProperty(ref _storageSummary, value);
    }

    public BrowserTabViewModel? CurrentTab
    {
        get => _currentTab;
        private set { if (SetProperty(ref _currentTab, value)) NotifyFileCommandState(); }
    }

    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler? ViewModeChanged;
    public event EventHandler? AppearanceChanged;

    public async Task InitializeAsync(IReadOnlyList<string> args)
    {
        _ = RefreshLocationsAsync();
        _settings = await _settingsStore.LoadAsync();
        foreach (var property in new[] { nameof(SortKey), nameof(SortDescending), nameof(NameSortGlyph),
                     nameof(ModifiedSortGlyph), nameof(SizeSortGlyph), nameof(KindSortGlyph) })
            OnPropertyChanged(property);
        Theme.Set(_settings.Theme);
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
        ViewMode = _settings.DefaultView == FileViewMode.DiskMap
            ? FileViewMode.List
            : _settings.DefaultView;
        var initial = ResolveInitialPath(args) ??
            _settings.DefaultPath ??
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        CurrentTab = new BrowserTabViewModel(GetDisplayName(initial), initial);
        Tabs.Add(CurrentTab);
        if (_storageStats is IStorageIndex) _ = InitializeStorageAsync();
        await NavigateAsync(initial, addHistory: false);
        ViewModeChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task NavigateAsync(string path, bool addHistory = true)
    {
        string resolved;
        try { resolved = ResolvePath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            RaiseError(ex.Message);
            return;
        }
        if (File.Exists(resolved))
            resolved = Path.GetDirectoryName(resolved) ?? resolved;
        if (!Directory.Exists(resolved))
        {
            RaiseError($"The folder '{resolved}' is unavailable.");
            return;
        }

        EnsureBrowserTab();
        var tab = CurrentTab!;
        if (addHistory && tab.Path.Length > 0 &&
            !tab.Path.Equals(resolved, StringComparison.OrdinalIgnoreCase))
        {
            tab.Back.Push(tab.Path);
            tab.Forward.Clear();
        }
        tab.Path = resolved;
        tab.Title = GetDisplayName(resolved);
        UpdateNavigationState();
        await LoadFolderAsync(resolved);
    }

    private void EnsureBrowserTab()
    {
        if (CurrentTab?.IsStorage != false)
        {
            CurrentTab = _lastBrowserTab is not null && Tabs.Contains(_lastBrowserTab)
                ? _lastBrowserTab : Tabs.LastOrDefault(tab => !tab.IsStorage);
            if (CurrentTab is null)
            {
                CurrentTab = new BrowserTabViewModel("Home", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                Tabs.Add(CurrentTab);
            }
        }
        _lastBrowserTab = CurrentTab;
        if (ViewMode == FileViewMode.DiskMap)
            ViewMode = _settings.DefaultView == FileViewMode.DiskMap ? FileViewMode.List : _settings.DefaultView;
        UpdateNavigationState();
    }

    public async Task SetFileViewAsync(FileViewMode mode)
    {
        var wasStorage = CurrentTab?.IsStorage == true;
        EnsureBrowserTab();
        ViewMode = mode;
        if (wasStorage)
            await NavigateAsync(CurrentTab!.Path, addHistory: false);
    }

    public async Task NewTabAsync(string? path = null)
    {
        var target = path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tab = new BrowserTabViewModel(GetDisplayName(target), target);
        Tabs.Add(tab);
        CurrentTab = tab;
        await NavigateAsync(target, addHistory: false);
    }

    public Task HandleOpenRequestAsync(string path) =>
        _settings.OpenRequestsInNewTab ? NewTabAsync(path) : NavigateAsync(path);

    public async Task OpenStorageTabAsync()
    {
        BeginNavigation();
        IsBusy = false;
        if (CurrentTab?.IsStorage == false)
            _lastBrowserTab = CurrentTab;
        var tab = Tabs.FirstOrDefault(item => item.IsStorage);
        if (tab is null)
        {
            tab = new BrowserTabViewModel("Storage", string.Empty, isStorage: true);
            Tabs.Add(tab);
        }
        CurrentTab = tab;
        ViewMode = FileViewMode.DiskMap;
        UpdateNavigationState();
        await LoadStorageStatsAsync();
    }

    public async Task SelectTabAsync(BrowserTabViewModel tab)
    {
        if (ReferenceEquals(CurrentTab, tab))
            return;
        CurrentTab = tab;
        UpdateNavigationState();
        if (tab.IsStorage)
        {
            BeginNavigation();
            IsBusy = false;
            ViewMode = FileViewMode.DiskMap;
            await LoadStorageStatsAsync();
        }
        else
        {
            if (ViewMode == FileViewMode.DiskMap)
                ViewMode = _settings.DefaultView == FileViewMode.DiskMap ? FileViewMode.List : _settings.DefaultView;
            await NavigateAsync(tab.Path, addHistory: false);
        }
    }

    public async Task CloseTabAsync(BrowserTabViewModel tab)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
            return;
        Tabs.RemoveAt(index);
        if (Tabs.Count == 0)
        {
            await NewTabAsync();
            return;
        }
        if (ReferenceEquals(CurrentTab, tab))
            await SelectTabAsync(Tabs[Math.Min(index, Tabs.Count - 1)]);
    }

    public async Task GoBackAsync()
    {
        var tab = CurrentTab;
        if (tab is null || tab.IsStorage || tab.Back.Count == 0)
            return;
        var target = tab.Back.Peek();
        if (!Directory.Exists(target)) { RaiseError($"The folder '{target}' is unavailable."); return; }
        tab.Forward.Push(tab.Path);
        tab.Back.Pop();
        await NavigateAsync(target, addHistory: false);
    }

    public async Task GoForwardAsync()
    {
        var tab = CurrentTab;
        if (tab is null || tab.IsStorage || tab.Forward.Count == 0)
            return;
        var target = tab.Forward.Peek();
        if (!Directory.Exists(target)) { RaiseError($"The folder '{target}' is unavailable."); return; }
        tab.Back.Push(tab.Path);
        tab.Forward.Pop();
        await NavigateAsync(target, addHistory: false);
    }

    public Task GoUpAsync()
    {
        if (CurrentTab?.IsStorage != false || CurrentPath.Length == 0)
            return Task.CompletedTask;
        var parent = Directory.GetParent(CurrentPath);
        return parent is null ? Task.CompletedTask : NavigateAsync(parent.FullName);
    }

    public async Task OpenAsync(EntryViewModel? item)
    {
        if (item is null)
            return;
        if (item.IsDirectory)
        {
            await NavigateAsync(item.FullPath);
            return;
        }

        try
        {
            _launcher.Open(item.Entry.Path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            RaiseError(ex.Message);
        }
    }

    public async Task SearchAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            await RefreshAsync();
            return;
        }

        if (CurrentTab?.IsStorage == true)
            await NavigateAsync(_lastBrowserTab?.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false);
        var request = BeginNavigation();
        var token = request.Token;
        try
        {
            await foreach (var hit in _search.QueryAsync(
                               new SearchQuery(text.Trim(), CurrentPath.Length > 0 ? new FsPath(CurrentPath) : null, 250), token))
            {
                if (!IsCurrent(request)) return;
                Entries.Add(new EntryViewModel(hit.Entry));
            }
            if (IsCurrent(request))
                StatusText = $"{Entries.Count} search results";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (IsCurrent(request)) RaiseError(ex.Message);
        }
        finally { if (IsCurrent(request)) IsBusy = false; }
    }

    public async Task LoadStorageStatsAsync(bool refresh = false)
    {
        if (CurrentTab?.IsStorage == true) { Title = "Storage"; AvailableSpaceText = string.Empty; }
        if (_storageStats is IStorageIndex index)
        {
            await index.GetVolumesAsync(refresh);
            await UpdateIndexedStorageAsync();
            return;
        }
        if (_storageLoad is { IsCompleted: false }) { await _storageLoad; return; }
        if (!refresh && StorageVolumes.Count > 0) return;
        _storageLoad = LoadStorageCoreAsync(refresh);
        await _storageLoad;
    }

    private async Task LoadStorageCoreAsync(bool refresh)
    {
        try
        {
            var volumes = await _storageStats.GetVolumesAsync(refresh);
            if (_disposed) return;
            foreach (var volume in volumes)
            {
                var existing = StorageVolumes.FirstOrDefault(item => item.RootPath.Equals(volume.RootPath, StringComparison.OrdinalIgnoreCase));
                if (existing is null) StorageVolumes.Add(new StorageVolumeViewModel(volume, _storageStats));
                else existing.UpdateVolume(volume);
            }
            var total = volumes.Sum(volume => volume.TotalBytes);
            var free = volumes.Sum(volume => volume.FreeBytes);
            StorageSummary = $"{volumes.Count} mounted volumes · {EntryViewModel.FormatSize(total)} total · " +
                             $"{EntryViewModel.FormatSize(total - free)} used · {EntryViewModel.FormatSize(free)} free";
            if (CurrentTab?.IsStorage == true) StatusText = "Click a storage bar to explore folder sizes";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_disposed) RaiseError(ex.Message);
        }
    }

    private async Task InitializeStorageAsync()
    {
        try { await ((IStorageIndex)_storageStats).StartAsync(); await UpdateIndexedStorageAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { if (!_disposed) StorageSummary = "Storage index unavailable: " + ex.Message; }
    }

    private void OnStorageIndexChanged(object? sender, EventArgs args)
    {
        if (_disposed) return;
        if (_uiContext is not null) _uiContext.Post(async _ => await UpdateIndexedStorageAsync(), null);
        else _ = UpdateIndexedStorageAsync();
    }

    private async Task UpdateIndexedStorageAsync()
    {
        if (_storageStats is not IStorageIndex index || _disposed) return;
        await _storageUiGate.WaitAsync();
        try
        {
            if (_disposed) return;
            var snapshots = index.Volumes;
            foreach (var snapshot in snapshots)
            {
                var item = StorageVolumes.FirstOrDefault(item => item.RootPath.Equals(snapshot.Volume.RootPath, StringComparison.OrdinalIgnoreCase));
                if (item is null) { item = new StorageVolumeViewModel(snapshot.Volume, index); StorageVolumes.Add(item); }
                await item.UpdateAsync(snapshot);
            }
            var active = snapshots.Where(item => item.State != StorageIndexState.Unavailable).ToArray();
            var total = active.Sum(item => item.Volume.TotalBytes);
            var free = active.Sum(item => item.Volume.FreeBytes);
            var scanning = active.Count(item => item.State is StorageIndexState.Scanning or StorageIndexState.Updating);
            StorageSummary = $"{active.Length} mounted volumes · {EntryViewModel.FormatSize(total)} total · " +
                $"{EntryViewModel.FormatSize(total - free)} used · {EntryViewModel.FormatSize(free)} free" +
                (scanning > 0 ? $" · {scanning} updating in the background" : string.Empty);
        }
        finally { _storageUiGate.Release(); }
    }

    public Task RefreshAsync()
    {
        if (CurrentTab?.IsStorage == true)
            return LoadStorageStatsAsync(refresh: true);
        return CurrentPath.Length == 0
            ? Task.CompletedTask
            : LoadFolderAsync(CurrentPath);
    }

    public void SetSelection(IEnumerable<EntryViewModel> selection)
    {
        _selection = selection.ToArray();
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasSingleSelection));
        NotifyFileCommandState();
        StatusText = _selection.Length == 0
            ? $"{Entries.Count} item{(Entries.Count == 1 ? string.Empty : "s")}"
            : $"{_selection.Length} selected";
    }

    public IReadOnlyList<FsPath> SelectionPaths => _selection.Select(item => item.Entry.Path).ToArray();

    public bool CanTransferFiles => CurrentTab?.IsStorage != true && CurrentPath.Length > 0;

    public async Task<OpResult> TransferAsync(IReadOnlyList<FsPath> sources, string destination, bool move)
    {
        if (sources.Count == 0 || !CanTransferFiles || IsOperationRunning)
            return new OpResult(false, false, []);
        var captured = sources.ToArray();
        return await RunFileOperationAsync(move ? "Moving" : "Copying", captured.Length, destination,
            (progress, token) => move
                ? _operations.MoveAsync(captured, new FsPath(destination), ConflictPolicy.KeepBoth, progress, token)
                : _operations.CopyAsync(captured, new FsPath(destination), ConflictPolicy.KeepBoth, progress, token),
            captured.Select(path => path.Value).Append(destination));
    }

    public async Task TrashSelectionAsync()
    {
        if (_selection.Length == 0 || IsOperationRunning)
            return;
        var paths = SelectionPaths.ToArray();
        await RunFileOperationAsync("Moving to Trash", paths.Length, "Trash",
            (progress, token) => _operations.TrashAsync(paths, progress, token), paths.Select(path => path.Value));
    }

    // Removes a folder chosen in Storage Stats by sending it to the Recycle Bin. The index is told about
    // the folder and its parent so the totals update immediately.
    public async Task<OpResult> TrashStorageFolderAsync(string path)
    {
        if (IsOperationRunning)
            return new OpResult(false, false, ["Another file operation is already running."]);
        if (Glacier.Indexing.StoragePathSafety.IsProtected(path, out var reason))
        {
            RaiseNotice("This folder is protected", reason);
            return new OpResult(false, false, [reason]);
        }
        var target = new[] { new FsPath(path) };
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        return await RunFileOperationAsync("Moving to Trash", 1, "Trash",
            (progress, token) => _operations.TrashAsync(target, progress, token),
            parent is null ? [path] : [path, parent]);
    }

    public async Task RenameSelectedAsync(string name)
    {
        if (_selection.Length != 1 || IsOperationRunning)
            return;
        var oldPath = _selection[0].FullPath;
        var result = await _operations.RenameAsync(_selection[0].Entry.Path, name);
        NotifyStorageChanges([oldPath, Path.GetDirectoryName(oldPath)!]);
        await HandleOperationResultAsync(result);
    }

    public async Task NewFolderAsync()
    {
        if (!CanTransferFiles || IsOperationRunning) return;
        var parent = CurrentPath;
        var result = await _operations.NewFolderAsync(new FsPath(CurrentPath));
        NotifyStorageChanges([parent]);
        await HandleOperationResultAsync(result);
    }

    public async Task UndoAsync()
    {
        if (IsOperationRunning) return;
        await RunFileOperationAsync("Undoing", 1, "Last file operation", async (_, token) =>
        {
            await _operations.UndoLastAsync(token);
            return new OpResult(true, false, []);
        }, [CurrentPath]);
    }

    public Task DuplicateSelectionAsync() => TransferAsync(SelectionPaths, CurrentPath, move: false);
    public void CancelFileOperation() => CurrentOperation?.Cancel();

    private async Task<OpResult> RunFileOperationAsync(string verb, int count, string destination,
        Func<IProgress<OpProgress>, CancellationToken, Task<OpResult>> execute, IEnumerable<string> affectedPaths)
    {
        var affected = affectedPaths.ToArray();
        CurrentOperation?.Dispose();
        var operation = new FileOperationViewModel(verb, count, destination);
        CurrentOperation = operation;
        IsOperationPanelOpen = true;
        OnPropertyChanged(nameof(IsOperationRunning));
        NotifyFileCommandState();
        OpResult result;
        var progress = new CoalescingOperationProgress(operation.Report);
        try { result = await execute(progress, operation.Token); }
        catch (OperationCanceledException) { result = new OpResult(false, true, []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { result = new OpResult(false, false, [ex.Message]); }
        finally { NotifyStorageChanges(affected); }
        if (progress.Latest is { } latest) operation.Report(latest);
        operation.Finish(result);
        OnPropertyChanged(nameof(IsOperationRunning));
        NotifyFileCommandState();
        await HandleOperationResultAsync(result);
        if (result.Succeeded && !result.Cancelled) _ = HideWhenIdleAsync(operation);
        return result;
    }

    // A finished, error-free operation tidies itself away so the panel never lingers over the file list.
    // Failures and cancellations stay until dismissed so their details can be read.
    private async Task HideWhenIdleAsync(FileOperationViewModel operation)
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (!_disposed && ReferenceEquals(CurrentOperation, operation) && !IsOperationRunning) IsOperationPanelOpen = false;
    }

    private void NotifyStorageChanges(IEnumerable<string> paths)
    {
        if (_storageStats is IStorageIndex index)
            index.NotifyChanges(paths.Select(path => new FsChange(FsChangeKind.Changed, new FsPath(path))));
    }

    private void NotifyFileCommandState()
    {
        foreach (var property in new[] { nameof(CanTransferFiles), nameof(CanEditSelection), nameof(CanRenameSelection), nameof(CanEditFolder), nameof(CanOpenInNewTab) })
            OnPropertyChanged(property);
    }

    public async Task SetTagAsync(Tag? tag)
    {
        if (_selection.Length == 0)
            return;
        foreach (var item in _selection)
        {
            var tags = tag is null ? Array.Empty<Tag>() : [tag];
            await _tags.SetTagsAsync(item.Entry.Path, tags);
            item.SetTags(tag is null ? [] : [tag]);
        }
    }

    public async Task FilterByTagAsync(string tagName)
    {
        EnsureBrowserTab();
        var path = CurrentTab!.Path;
        if (string.IsNullOrEmpty(path)) return;
        var request = BeginNavigation();
        var token = request.Token;
        CurrentPath = path;
        Title = $"{tagName} — {GetDisplayName(path)}";
        try
        {
            // Enumerate the folder afresh: switching tags must not filter an already filtered list.
            await foreach (var entry in _fileSystem.EnumerateAsync(new FsPath(path),
                               new EnumerateOptions(_settings.IncludeHiddenItems), token))
            {
                var tags = await _tags.GetTagsAsync(entry.Path);
                if (!IsCurrent(request)) return;
                if (tags.Any(tag => tag.Name.Equals(tagName, StringComparison.OrdinalIgnoreCase)))
                {
                    var tagged = new EntryViewModel(entry);
                    tagged.SetTags(tags);
                    Entries.Add(tagged);
                }
            }
            if (IsCurrent(request)) StatusText = $"{Entries.Count} {tagName.ToLowerInvariant()} tagged items in this folder";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (IsCurrent(request)) RaiseError(ex.Message);
        }
        finally { if (IsCurrent(request)) IsBusy = false; }
    }

    public async Task<string> GetInfoTextAsync()
    {
        if (_selection.Length != 1)
            return "Select one item to view its information.";
        var item = _selection[0];
        var size = await _sizes.GetSizeAsync(item.Entry.Path, CurrentSizeMode());
        var tags = await _tags.GetTagsAsync(item.Entry.Path);
        return $"{item.Name}\n\nKind: {item.KindText}\nLocation: {Path.GetDirectoryName(item.FullPath)}" +
               $"\nSize: {EntryViewModel.FormatSize(size.Bytes)}\nFiles: {size.FileCount:N0}" +
               $"\nFolders: {size.DirectoryCount:N0}\nModified: {item.ModifiedText}" +
               $"\nTags: {(tags.Count == 0 ? "None" : string.Join(", ", tags.Select(tag => tag.Name)))}";
    }

    public EntryViewModel? FirstSelected => _selection.FirstOrDefault();

    public GlacierSettings GetSettingsSnapshot() => new()
    {
        Theme = _settings.Theme,
        DefaultView = _settings.DefaultView,
        DefaultPath = _settings.DefaultPath,
        OpenRequestsInNewTab = _settings.OpenRequestsInNewTab,
        IncludeHiddenItems = _settings.IncludeHiddenItems,
        ShowPathBar = _settings.ShowPathBar,
        ShowStatusBar = _settings.ShowStatusBar,
        UseSizeOnDisk = _settings.UseSizeOnDisk,
        IconSize = _settings.IconSize,
        SurfaceOpacity = _settings.SurfaceOpacity,
        EnableAnimations = _settings.EnableAnimations,
        FastIndexing = _settings.FastIndexing,
        SortKey = _settings.SortKey,
        SortDescending = _settings.SortDescending
    };

    public async Task SaveSettingsAsync(GlacierSettings settings)
    {
        _settings = settings;
        Theme.Set(settings.Theme);
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
        if (CurrentTab?.IsStorage != true && settings.DefaultView != FileViewMode.DiskMap)
            ViewMode = settings.DefaultView;
        await _settingsStore.SaveAsync(settings);
        await RefreshAsync();
    }

    public async Task SaveAppearanceAsync(double opacity, bool animations)
    {
        _settings.SurfaceOpacity = opacity;
        _settings.EnableAnimations = animations;
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
        await _settingsStore.SaveAsync(_settings);
    }

    [RelayCommand]
    private void SetTheme(ThemeMode mode)
    {
        Theme.Set(mode);
        _settings.Theme = mode;
        _ = _settingsStore.SaveAsync(_settings);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _locationsCts.Cancel();
        _locationsCts.Dispose();
        if (_storageStats is IStorageIndex index) index.Changed -= OnStorageIndexChanged;
        CurrentOperation?.Dispose();
        CancelNavigation();
        _watchSubscription?.Dispose();
        foreach (var volume in StorageVolumes) volume.Dispose();
    }

    // ----- sorting -----

    public FileSortKey SortKey => _settings.SortKey;
    public bool SortDescending => _settings.SortDescending;
    public string NameSortGlyph => SortGlyph(FileSortKey.Name);
    public string ModifiedSortGlyph => SortGlyph(FileSortKey.Modified);
    public string SizeSortGlyph => SortGlyph(FileSortKey.Size);
    public string KindSortGlyph => SortGlyph(FileSortKey.Kind);

    private string SortGlyph(FileSortKey key) =>
        _settings.SortKey != key ? string.Empty : _settings.SortDescending ? "" : "";

    // Choosing the active column again flips its direction, like Finder and Explorer headers.
    public async Task SetSortAsync(FileSortKey key, bool? descending = null)
    {
        _settings.SortDescending = descending ?? (_settings.SortKey == key && !_settings.SortDescending);
        _settings.SortKey = key;
        foreach (var property in new[] { nameof(SortKey), nameof(SortDescending), nameof(NameSortGlyph),
                     nameof(ModifiedSortGlyph), nameof(SizeSortGlyph), nameof(KindSortGlyph) })
            OnPropertyChanged(property);
        ApplySort();
        try { await _settingsStore.SaveAsync(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private HashSet<string> _cutPaths = new(StringComparer.OrdinalIgnoreCase);

    public void SetCutPaths(IEnumerable<string>? paths)
    {
        _cutPaths = new HashSet<string>(paths ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Entries) entry.IsCut = _cutPaths.Contains(entry.Entry.Path.Value);
    }

    private int EntryComparer(EntryViewModel a, EntryViewModel b)
    {
        // By date, newest-first must really be newest-first: folders and files are interleaved (a fresh download
        // lands at the top). Other sorts keep folders grouped first, like Finder.
        if (_settings.SortKey != FileSortKey.Modified && a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
        var result = _settings.SortKey switch
        {
            FileSortKey.Modified => Nullable.Compare(a.Entry.ModifiedAt, b.Entry.ModifiedAt),
            FileSortKey.Size => Nullable.Compare(a.SizeBytes, b.SizeBytes),
            FileSortKey.Kind => string.Compare(a.KindText, b.KindText, StringComparison.CurrentCultureIgnoreCase),
            _ => NaturalCompare(a.Name, b.Name)
        };
        if (result != 0) return _settings.SortDescending ? -result : result;
        return NaturalCompare(a.Name, b.Name);
    }

    // "file2" before "file10": the same natural ordering Explorer uses.
    private static int NaturalCompare(string a, string b) => StrCmpLogicalW(a, b);

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string left, string right);

    private bool _resortScheduled;

    private void ApplySort()
    {
        if (Entries.Count < 2) return;
        var sorted = Entries.ToList();
        sorted.Sort(EntryComparer);
        var changed = false;
        for (var index = 0; index < sorted.Count; index++)
            if (!ReferenceEquals(Entries[index], sorted[index])) { changed = true; break; }
        if (!changed) return;
        for (var target = 0; target < sorted.Count; target++)
        {
            if (ReferenceEquals(Entries[target], sorted[target])) continue;
            Entries.Move(Entries.IndexOf(sorted[target]), target);
        }
    }

    // Folder sizes arrive one by one; re-sorting after each would make rows jump, so batch them.
    private void ScheduleResortBySize()
    {
        if (_settings.SortKey != FileSortKey.Size || _resortScheduled) return;
        _resortScheduled = true;
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            _uiContext?.Post(_ => { _resortScheduled = false; if (!_disposed) ApplySort(); }, null);
            if (_uiContext is null) _resortScheduled = false;
        });
    }

    private async Task LoadFolderAsync(string path)
    {
        var request = BeginNavigation();
        var token = request.Token;
        CurrentPath = path;
        Title = GetDisplayName(path);
        try
        {
            var loaded = new List<EntryViewModel>();
            await foreach (var entry in _fileSystem.EnumerateAsync(
                               new FsPath(path), new EnumerateOptions(_settings.IncludeHiddenItems), token))
            {
                if (!IsCurrent(request)) return;
                loaded.Add(new EntryViewModel(entry));
            }
            if (!IsCurrent(request)) return;
            loaded.Sort(EntryComparer);
            foreach (var item in loaded)
            {
                item.IsCut = _cutPaths.Contains(item.Entry.Path.Value); Entries.Add(item);
                _ = LoadMetadataAsync(item, token);
            }
            _watchSubscription = _fileSystem.Watch(new FsPath(path))
                .Subscribe(new ChangeObserver(() => PostRefresh(path, request)));
            StatusText = $"{Entries.Count} item{(Entries.Count == 1 ? string.Empty : "s")}";
            UpdateDriveSpace(path);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (IsCurrent(request)) RaiseError(ex.Message);
        }
        finally { if (IsCurrent(request)) IsBusy = false; }
    }

    private CancellationTokenSource BeginNavigation()
    {
        CancelNavigation();
        _watchSubscription?.Dispose();
        _watchSubscription = null;
        var request = _navigationCts = new CancellationTokenSource();
        IsBusy = true;
        _selection = [];
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasSingleSelection));
        NotifyFileCommandState();
        Entries.Clear();
        return request;
    }

    private bool IsCurrent(CancellationTokenSource request) => ReferenceEquals(_navigationCts, request);

    private async Task LoadMetadataAsync(EntryViewModel item, CancellationToken ct)
    {
        try
        {
            var tagsTask = _tags.GetTagsAsync(item.Entry.Path);
            if (item.IsDirectory && _storageStats is IStorageIndex known && known.TryGetFolderSize(item.FullPath, out var indexed))
            {
                // The background index already knows this folder's size: no disk walk at all.
                item.SizeBytes = indexed.Bytes;
                item.SizeText = (indexed.State == SizeState.Partial ? "~" : string.Empty) + EntryViewModel.FormatSize(indexed.Bytes);
                ScheduleResortBySize();
            }
            else if (item.IsDirectory)
            {
                await _sizeGate.WaitAsync(ct);
                try
                {
                    var size = await _sizes.GetSizeAsync(item.Entry.Path, CurrentSizeMode(), ct);
                    ct.ThrowIfCancellationRequested();
                    if (size.State != SizeState.Unavailable) item.SizeBytes = size.Bytes;
                    ScheduleResortBySize();
                    item.SizeText = size.State == SizeState.Unavailable
                        ? "—"
                        : (size.State == SizeState.Partial ? "~" : string.Empty) +
                          EntryViewModel.FormatSize(size.Bytes);
                }
                finally
                {
                    _sizeGate.Release();
                }
            }

            var tags = await tagsTask;
            ct.ThrowIfCancellationRequested();
            item.SetTags(tags);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            item.SizeText = "Unavailable";
        }
    }

    // Being refused by Windows (protected item, file in use) is not a malfunction. It is reported as a calm
    // notice; anything else stays an error.
    private static bool IsPermissionNotice(string message) =>
        message.Contains(Glacier.Shell.LocalFileOperations.ProtectedMarker, StringComparison.OrdinalIgnoreCase) ||
        message.Contains(Glacier.Shell.LocalFileOperations.InUseMarker, StringComparison.OrdinalIgnoreCase);

    private async Task HandleOperationResultAsync(OpResult result)
    {
        if (result.Errors.Count > 0)
        {
            var message = string.Join(Environment.NewLine, result.Errors);
            if (result.Errors.All(IsPermissionNotice)) RaiseNotice("Windows won\u2019t allow that", message);
            else RaiseError(message);
        }
        if (!result.Cancelled)
            await RefreshAsync();
    }

    private IProgress<OpProgress> Progress() => new Progress<OpProgress>(value =>
    {
        StatusText = value.Current is null
            ? $"{value.Completed} of {value.Total} complete"
            : $"{value.Completed + 1} of {value.Total}: {Path.GetFileName(value.Current.Value)}";
    });

    public async Task RefreshLocationsAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _refreshingLocations, 1) != 0) return;
        try
        {
            var snapshot = await _driveCatalog.GetLocationsAsync(_locationsCts.Token);
            if (_disposed) return;
            static int DriveOrder(string path) => Path.GetPathRoot(path)?.ToUpperInvariant() switch
            {
                "C:\\" => 0,
                "D:\\" => 1,
                _ => 2
            };
            var locations = snapshot
                .GroupBy(drive => Path.TrimEndingDirectorySeparator(drive.RootPath), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(drive => DriveOrder(drive.RootPath))
                .ThenBy(drive => drive.RootPath, StringComparer.OrdinalIgnoreCase)
                .Select(drive => new LocationViewModel(drive.Name, drive.RootPath, "\uE7F1",
                    drive.AvailableFreeSpace is long free ? $"{EntryViewModel.FormatSize(free)} free" : "Mounted drive"))
                .ToArray();
            // Reconcile rows in place so discovery never clears browsing state,
            // selected files, or the stable identity of unchanged drive entries.
            for (var index = 0; index < locations.Length; index++)
            {
                var location = locations[index];
                var existing = Locations.ToList().FindIndex(item =>
                    string.Equals(Path.TrimEndingDirectorySeparator(item.Path),
                        Path.TrimEndingDirectorySeparator(location.Path), StringComparison.OrdinalIgnoreCase));
                if (existing < 0) Locations.Insert(index, location);
                else
                {
                    if (existing != index) Locations.Move(existing, index);
                    if (Locations[index] != location) Locations[index] = location;
                }
            }
            while (Locations.Count > locations.Length) Locations.RemoveAt(Locations.Count - 1);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Keep the previous snapshot on a temporary enumeration failure.
        }
        finally
        {
            Volatile.Write(ref _refreshingLocations, 0);
        }
    }

    private void UpdateDriveSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (root is null)
            {
                AvailableSpaceText = string.Empty;
                return;
            }
            var drive = new DriveInfo(root);
            AvailableSpaceText = drive.IsReady
                ? $"{EntryViewModel.FormatSize(drive.AvailableFreeSpace)} available"
                : string.Empty;
        }
        catch (IOException)
        {
            AvailableSpaceText = string.Empty;
        }
    }

    private void PostRefresh(string watchedPath, CancellationTokenSource request)
    {
        _uiContext?.Post(async _ =>
        {
            await Task.Delay(180);
            if (IsCurrent(request) && CurrentTab?.IsStorage == false &&
                CurrentPath.Equals(watchedPath, StringComparison.OrdinalIgnoreCase) && !IsBusy)
                await RefreshAsync();
        }, null);
    }

    private void UpdateNavigationState()
    {
        CanGoBack = CurrentTab?.IsStorage == false && CurrentTab.Back.Count > 0;
        CanGoForward = CurrentTab?.IsStorage == false && CurrentTab.Forward.Count > 0;
    }

    private void CancelNavigation()
    {
        _navigationCts?.Cancel();
        _navigationCts?.Dispose();
        _navigationCts = null;
    }

    private SizeMode CurrentSizeMode() => _settings.UseSizeOnDisk ? SizeMode.OnDisk : SizeMode.Logical;

    private static string ResolvePath(string path)
    {
        if (path.Equals("shell:ThisPCFolder", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("shell:::", StringComparison.OrdinalIgnoreCase))
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim('"')));
    }

    private static string? ResolveInitialPath(IReadOnlyList<string> args)
    {
        for (var index = 1; index < args.Count; index++)
        {
            var argument = args[index];
            if (argument.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) || argument.Equals("--storage-root", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }
            if ((argument.Equals("/select,", StringComparison.OrdinalIgnoreCase) ||
                 argument.Equals("/select", StringComparison.OrdinalIgnoreCase)) &&
                index + 1 < args.Count)
            {
                return Path.GetDirectoryName(args[++index].Trim('"'));
            }
            if (!argument.StartsWith("--", StringComparison.Ordinal))
                return argument.Trim('"');
        }
        return null;
    }

    private static string GetDisplayName(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private void RaiseError(string message) => ErrorOccurred?.Invoke(this, message);

    // A heads-up that is not a failure (title, message); shown with a neutral, non-red treatment.
    public event EventHandler<(string Title, string Message)>? NoticeOccurred;
    private void RaiseNotice(string title, string message) => NoticeOccurred?.Invoke(this, (title, message));

    private sealed class ChangeObserver(Action changed) : IObserver<FsChange>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) => changed();
        public void OnNext(FsChange value) => changed();
    }
}

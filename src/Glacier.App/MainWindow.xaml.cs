using Glacier.App.ViewModels;
using Glacier.App.Services;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Numerics;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;
using Glacier.Core.Settings;
using Glacier.Ipc;
using Glacier.Shell;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Automation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace Glacier.App;

public sealed partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly ILogger<MainWindow> _logger;
    private readonly OpenRequestBroker _broker;
    private readonly IShellRegistration _registration;
    private bool _transferInProgress;
    private DataPackageView? _dragPackage;
    private Task<IReadOnlyList<FsPath>>? _dragPaths;
    private readonly AdjustableGlassBackdrop? _glassBackdrop;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private readonly Microsoft.UI.System.ThemeSettings _accessibility;
    private bool _openingItem;
    private bool _animations = true;
    private double _surfaceOpacity = 1;
    private readonly DispatcherQueueTimer _driveRefreshTimer;
    private bool _windowClosed;

    public MainWindow(
        MainWindowViewModel viewModel,
        ILogger<MainWindow> logger,
        OpenRequestBroker broker,
        IShellRegistration registration)
    {
        _viewModel = viewModel;
        _logger = logger;
        _broker = broker;
        _registration = registration;
        InitializeComponent();
        // Off by default: with thumbnails on, reading the UI through accessibility tooling intermittently fail-fasts
        // WinUI (E_UNEXPECTED). Set GLACIER_ENABLE_THUMBNAILS=1 to try them; see docs/status.md.
        if (Environment.GetEnvironmentVariable("GLACIER_ENABLE_THUMBNAILS") == "1")
        {
            _thumbnails = new Services.ThumbnailService();
            EntryViewModel.ThumbnailLoader ??= _thumbnails.LoadAsync;
        }
        _accessibility = Microsoft.UI.System.ThemeSettings.CreateForWindowId(AppWindow.Id);
        foreach (var list in new ListViewBase[] { FileListView, IconGridView, ColumnListView, GalleryListView })
        {
            list.CanDragItems = false; // Each item template owns the drag package.
            list.AllowDrop = true;
            list.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            list.IsSwipeEnabled = false;
            list.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler(OnFileDoubleTapped), true);
            list.DragOver += OnFileDragOver;
            list.Drop += OnFileDrop;
        }
        Root.DataContext = _viewModel;
        InitializePresentation();
        _driveRefreshTimer = DispatcherQueue.CreateTimer();
        _driveRefreshTimer.Interval = TimeSpan.FromSeconds(3);
        _driveRefreshTimer.IsRepeating = true;
        _driveRefreshTimer.Tick += OnDriveRefreshTick;
        Root.Loaded += OnRootLoaded;
        _viewModel.Theme.Changed += OnThemeChanged;
        _viewModel.ErrorOccurred += OnErrorOccurred;
        _viewModel.NoticeOccurred += (_, notice) => DispatcherQueue.TryEnqueue(() =>
            ShowFeedback(InfoBarSeverity.Warning, notice.Title, notice.Message));
        _viewModel.ViewModeChanged += OnViewModeChanged;
        _viewModel.AppearanceChanged += OnAppearanceChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        var refreshIndex = ActionsFlyout.Items.ToList().FindIndex(item => item is MenuFlyoutItem entry && AutomationProperties.GetAutomationId(entry) == "ActionRefresh");
        AddSortMenu(ActionsFlyout.Items, refreshIndex < 0 ? ActionsFlyout.Items.Count : refreshIndex);
        AddSortMenu(ViewMenuBarItem.Items, 4);
        ViewMenuBarItem.Items.Insert(4, new MenuFlyoutSeparator());
        _broker.RequestReceived += OnOpenRequestReceived;

        if (DesktopAcrylicController.IsSupported())
            SystemBackdrop = _glassBackdrop = new AdjustableGlassBackdrop();
        else if (MicaController.IsSupported())
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleDragRegion);
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            AppWindow.TitleBar.ButtonBackgroundColor = Color.FromArgb(0, 0, 0, 0);
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Color.FromArgb(0, 0, 0, 0);
        }
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.SetBorderAndTitleBar(true, false);

        Root.ActualThemeChanged += OnActualThemeChanged;
        Root.SizeChanged += OnWindowSizeChanged;
        _accessibility.Changed += OnHighContrastChanged;
        Closed += OnClosed;
        // Window and taskbar icon (the exe carries the same icon for shortcuts and Explorer).
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Glacier.ico")); }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not set the window icon"); }
        UpdateCaptionColors();
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnRootLoaded;
        var scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        AppWindow.Resize(new SizeInt32(
            (int)Math.Round(1100 * scale),
            (int)Math.Round(720 * scale)));
        await _viewModel.InitializeAsync(Environment.GetCommandLineArgs());
        if (!_windowClosed) _driveRefreshTimer.Start();
        ApplyViewMode();
        // Visual QA aid: GLACIER_DEMO_NOTICE=warning|error|info shows a sample banner that stays until closed.
        if (Environment.GetEnvironmentVariable("GLACIER_DEMO_NOTICE") is { Length: > 0 } demo)
        {
            ShowFeedback(demo == "error" ? InfoBarSeverity.Error : demo == "info" ? InfoBarSeverity.Informational : InfoBarSeverity.Warning,
                demo == "error" ? "Couldn’t complete that action" : "Windows won’t allow that",
                demo == "error" ? "The folder ‘D:/Missing’ is unavailable."
                    : "“notes.txt” is protected by Windows or needs administrator permission, so it can’t be moved to the Trash.");
            _feedbackTimer?.Stop();
        }
    }

    private async void OnDriveRefreshTick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            await _viewModel.RefreshLocationsAsync();
            if (!_windowClosed) UpdateSidebarSelection();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refresh mounted drives");
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _windowClosed = true;
        _driveRefreshTimer.Stop();
        _driveRefreshTimer.Tick -= OnDriveRefreshTick;
        _viewModel.Theme.Changed -= OnThemeChanged;
        _viewModel.ErrorOccurred -= OnErrorOccurred;
        _viewModel.ViewModeChanged -= OnViewModeChanged;
        _viewModel.AppearanceChanged -= OnAppearanceChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _broker.RequestReceived -= OnOpenRequestReceived;
        Root.ActualThemeChanged -= OnActualThemeChanged;
        Root.SizeChanged -= OnWindowSizeChanged;
        _accessibility.Changed -= OnHighContrastChanged;
        _viewModel.Entries.CollectionChanged -= OnEntriesChanged;
        _viewModel.Dispose();
    }

    private Task OnOpenRequestReceived(OpenRequest request)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var target = request.SelectPath is null
                    ? request.Path
                    : Path.GetDirectoryName(request.SelectPath);
                if (!string.IsNullOrWhiteSpace(target))
                    await _viewModel.HandleOpenRequestAsync(target);
                BrowserTabs.SelectedItem = _viewModel.CurrentTab;
                ApplyViewMode();
                Activate();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        return completion.Task;
    }

    private void OnThemeClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } &&
            Enum.TryParse<ThemeMode>(tag, out var mode))
            _viewModel.SetThemeCommand.Execute(mode);
    }

    private async void OnBackClicked(object sender, RoutedEventArgs e) => await _viewModel.GoBackAsync();
    private async void OnForwardClicked(object sender, RoutedEventArgs e) => await _viewModel.GoForwardAsync();
    private async void OnUpClicked(object sender, RoutedEventArgs e) => await _viewModel.GoUpAsync();
    private async void OnRefreshClicked(object sender, RoutedEventArgs e) => await _viewModel.RefreshAsync();

    private async void OnAddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        await _viewModel.NavigateAsync(AddressBox.Text);
        Root.Focus(FocusState.Programmatic);
    }

    private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        _searchTimer?.Stop();
        _lastSearched = SearchBox.Text.Trim();
        await _viewModel.SearchAsync(SearchBox.Text);
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchTimer;
    private string _lastSearched = string.Empty;

    // Results follow the typing (Everything-style). A short pause starts the search, a new keystroke
    // cancels the pending one, and content: searches wait longer because they read files.
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer ??= DispatcherQueue.CreateTimer();
        _searchTimer.Stop();
        _searchTimer.IsRepeating = false;
        _searchTimer.Interval = TimeSpan.FromMilliseconds(
            SearchBox.Text.TrimStart().StartsWith("content:", StringComparison.OrdinalIgnoreCase) ? 700 : 200);
        _searchTimer.Tick -= OnSearchTimerTick;
        _searchTimer.Tick += OnSearchTimerTick;
        _searchTimer.Start();
    }

    private async void OnSearchTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        var text = SearchBox.Text.Trim();
        if (text == _lastSearched) return;
        // "content:" alone, or with a single character, would read every file for nothing.
        if (text.StartsWith("content:", StringComparison.OrdinalIgnoreCase) && text.Length < "content:".Length + 2) return;
        _lastSearched = text;
        await _viewModel.SearchAsync(text);
    }

    private async void OnKnownFolderClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name })
            return;
        await _viewModel.NavigateAsync(KnownFolderPath(name));
        CloseCompactSidebar();
    }

    private static string KnownFolderPath(string name)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return name switch
        {
            "Home" => profile,
            "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "Documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Downloads" => Path.Combine(profile, "Downloads"),
            "Pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            _ => profile
        };
    }

    private async void OnLocationItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LocationViewModel location)
            await _viewModel.NavigateAsync(location.Path);
        CloseCompactSidebar();
    }

    private async void OnAddTabButtonClick(TabView sender, object args)
    {
        await _viewModel.NewTabAsync();
        BrowserTabs.SelectedItem = _viewModel.CurrentTab;
        ApplyViewMode();
    }

    private async void OnTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Item is BrowserTabViewModel tab)
            await _viewModel.CloseTabAsync(tab);
        BrowserTabs.SelectedItem = _viewModel.CurrentTab;
        ApplyViewMode();
    }

    private async void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BrowserTabs.SelectedItem is BrowserTabViewModel tab)
        {
            await _viewModel.SelectTabAsync(tab);
            ApplyViewMode();
        }
    }

    private void OnFileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListViewBase list && ReferenceEquals(list, GetActiveFileList()))
        {
            _viewModel.SetSelection(list.SelectedItems.OfType<EntryViewModel>());
            AnimateFileSelection(list, e);
            UpdateGalleryPreview();
        }
    }

    private ListViewBase? GetActiveFileList() => _viewModel.ViewMode switch
    {
        FileViewMode.List => FileListView,
        FileViewMode.Icons => IconGridView,
        FileViewMode.Columns => ColumnListView,
        FileViewMode.Gallery => GalleryListView,
        _ => null
    };

    private async void OnFileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_openingItem || !ReferenceEquals(sender, GetActiveFileList())) return;
        var item = FindDataContext<EntryViewModel>(e.OriginalSource as DependencyObject);
        if (item is null) return;
        e.Handled = true;
        _openingItem = true;
        try { await _viewModel.OpenAsync(item); }
        finally { _openingItem = false; }
    }

    private async void OnOpenClicked(object sender, RoutedEventArgs e) =>
        await _viewModel.OpenAsync(_viewModel.FirstSelected);

    private async void OnIconViewClicked(object sender, RoutedEventArgs e) => await _viewModel.SetFileViewAsync(FileViewMode.Icons);

    private async void OnListViewClicked(object sender, RoutedEventArgs e) => await _viewModel.SetFileViewAsync(FileViewMode.List);

    private async void OnColumnViewClicked(object sender, RoutedEventArgs e) => await _viewModel.SetFileViewAsync(FileViewMode.Columns);

    private async void OnGalleryViewClicked(object sender, RoutedEventArgs e) => await _viewModel.SetFileViewAsync(FileViewMode.Gallery);

    private void OnViewModeChanged(object? sender, EventArgs e)
    {
        ApplyViewMode();
        AnimateView();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.CurrentTab) &&
            !ReferenceEquals(BrowserTabs.SelectedItem, _viewModel.CurrentTab))
            BrowserTabs.SelectedItem = _viewModel.CurrentTab;
        if (e.PropertyName is nameof(MainWindowViewModel.SortKey) or nameof(MainWindowViewModel.SortDescending))
            UpdateSortMenus();
        if (e.PropertyName is nameof(MainWindowViewModel.CurrentPath) or nameof(MainWindowViewModel.CurrentTab))
        {
            UpdateSidebarSelection();
            ClearFeedback();
            _thumbnails?.FolderChanged();
        }
        UpdatePresentationState();
    }

    private static T? FindDataContext<T>(DependencyObject? element) where T : class
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is FrameworkElement { DataContext: T data }) return data;
        return null;
    }

    private void ApplyViewMode()
    {
        ListViewHost.Visibility = _viewModel.ViewMode == FileViewMode.List ? Visibility.Visible : Visibility.Collapsed;
        IconGridView.Visibility = _viewModel.ViewMode == FileViewMode.Icons ? Visibility.Visible : Visibility.Collapsed;
        ColumnViewHost.Visibility = _viewModel.ViewMode == FileViewMode.Columns ? Visibility.Visible : Visibility.Collapsed;
        GalleryViewHost.Visibility = _viewModel.ViewMode == FileViewMode.Gallery ? Visibility.Visible : Visibility.Collapsed;
        StorageStatsHost.Visibility = _viewModel.ViewMode == FileViewMode.DiskMap ? Visibility.Visible : Visibility.Collapsed;
        _viewModel.SetSelection(GetActiveFileList()?.SelectedItems.OfType<EntryViewModel>() ?? []);
        UpdatePresentationState();
    }

    private async void OnStorageClicked(object sender, RoutedEventArgs e)
    {
        var loading = _viewModel.OpenStorageTabAsync();
        BrowserTabs.SelectedItem = _viewModel.CurrentTab;
        ApplyViewMode();
        CloseCompactSidebar();
        await loading;
    }

    private async void OnStorageRefreshClicked(object sender, RoutedEventArgs e) =>
        await _viewModel.LoadStorageStatsAsync(refresh: true);

    private void OnStorageBarLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Grid { DataContext: StorageVolumeViewModel volume } bar) return;
        OnStorageBarUnloaded(sender, e);
        NotifyCollectionChangedEventHandler handler = (_, _) => RenderStorageBar(bar, volume);
        bar.Tag = handler;
        volume.Categories.CollectionChanged += handler;
        RenderStorageBar(bar, volume);
    }

    private void OnStorageBarUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Grid { DataContext: StorageVolumeViewModel volume, Tag: NotifyCollectionChangedEventHandler handler } bar)
        {
            volume.Categories.CollectionChanged -= handler;
            bar.Tag = null;
        }
    }

    private void RenderStorageBar(Grid bar, StorageVolumeViewModel volume)
    {
        bar.Children.Clear();
        bar.ColumnDefinitions.Clear();
        foreach (var category in volume.Categories)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(category.Fraction, GridUnitType.Star) });
            var button = new Button
            {
                Tag = category, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(ParseColor(category.Color))
            };
            AutomationProperties.SetName(button, $"{category.Name}: {category.SizeText}. Explore folders");
            ToolTipService.SetToolTip(button, $"{category.Name} · {category.SizeText} — click to explore");
            button.Click += OnStorageCategoryClicked;
            Grid.SetColumn(button, bar.ColumnDefinitions.Count - 1);
            bar.Children.Add(button);
        }
        bar.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(Math.Max(0.00001, 1 - volume.Categories.Sum(item => item.Fraction)), GridUnitType.Star)
        });
        var freeButton = new Button
        {
            Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch
        };
        AutomationProperties.SetName(freeButton, $"{volume.FreeText}. Explore folder sizes");
        ToolTipService.SetToolTip(freeButton, volume.FreeText);
        freeButton.Click += OnStorageExploreClicked;
        Grid.SetColumn(freeButton, bar.ColumnDefinitions.Count - 1);
        bar.Children.Add(freeButton);
    }

    private static Color ParseColor(string hex) => Color.FromArgb(255,
        Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));

    private async void OnStorageCategoryClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var category = element.Tag as StorageCategoryViewModel ?? element.DataContext as StorageCategoryViewModel;
        var volume = _viewModel.StorageVolumes.FirstOrDefault(item => item.RootPath == category?.RootPath);
        if (volume is not null) await volume.ExpandAsync(category!.Name);
    }

    private async void OnStorageExploreClicked(object sender, RoutedEventArgs e)
    {
        if (FindDataContext<StorageVolumeViewModel>(sender as DependencyObject) is { } volume)
            await volume.ExpandAsync();
    }

    private async void OnStorageRescanClicked(object sender, RoutedEventArgs e)
    {
        if (FindDataContext<StorageVolumeViewModel>(sender as DependencyObject) is { } volume)
            await volume.ExpandAsync(refresh: true);
    }

    private void OnStorageFolderClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is StorageFolderRow { Folder: not null } row)
            FindDataContext<StorageVolumeViewModel>(sender as DependencyObject)?.OpenFolder(row.Folder);
    }

    private async void OnStorageRemoveClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not StorageFolderRow { Folder: { } folder } || _dialogOpen) return;
        if (Glacier.Indexing.StoragePathSafety.IsProtected(folder.Path, out var reason))
        {
            ShowFeedback(InfoBarSeverity.Warning, "This folder is protected", reason);
            return;
        }
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(DialogText($"Move \"{folder.Name}\" to the Recycle Bin?"));
        panel.Children.Add(DialogText(folder.Path, "MetadataTextStyle"));
        panel.Children.Add(DialogText($"{EntryViewModel.FormatSize(folder.Bytes)} · {folder.FileCount:N0} files. " +
            "You can restore it from the Recycle Bin. If it is larger than the Recycle Bin's size limit, " +
            "Windows may delete it permanently instead.", "MetadataTextStyle"));
        var dialog = CreateDialog("Remove folder", panel, "Move to Recycle Bin", "StorageRemoveDialog");
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        await _viewModel.TrashStorageFolderAsync(folder.Path);
    }

    private void OnStorageUpClicked(object sender, RoutedEventArgs e) =>
        FindDataContext<StorageVolumeViewModel>(sender as DependencyObject)?.GoUp();
    private void OnStorageCollapseClicked(object sender, RoutedEventArgs e) =>
        FindDataContext<StorageVolumeViewModel>(sender as DependencyObject)?.Collapse();
    private void OnStorageCancelClicked(object sender, RoutedEventArgs e) =>
        FindDataContext<StorageVolumeViewModel>(sender as DependencyObject)?.CancelScan();
    private async void OnStorageOpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (FindDataContext<StorageVolumeViewModel>(sender as DependencyObject) is { } volume)
            await _viewModel.NavigateAsync(volume.DetailPath);
    }

    private async void OnNewFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CanTransferFiles) await _viewModel.NewFolderAsync();
    }
    private async void OnCopyClicked(object sender, RoutedEventArgs e) => await CopySelectionAsync(move: false);
    private async void OnCutClicked(object sender, RoutedEventArgs e) => await CopySelectionAsync(move: true);
    private async void OnPasteClicked(object sender, RoutedEventArgs e) => await PasteAsync();
    private async void OnTrashClicked(object sender, RoutedEventArgs e) => await _viewModel.TrashSelectionAsync();
    private async void OnUndoClicked(object sender, RoutedEventArgs e) => await _viewModel.UndoAsync();

    private async Task CopySelectionAsync(bool move)
    {
        var paths = _viewModel.SelectionPaths;
        if (paths.Count == 0 || !_viewModel.CanTransferFiles)
            return;
        try
        {
            var package = new DataPackage
            {
                RequestedOperation = move ? DataPackageOperation.Move : DataPackageOperation.Copy
            };
            await WindowsFileTransfer.SetItemsAsync(package, paths);
            Clipboard.SetContent(package);
            _viewModel.SetCutPaths(move ? paths.Select(item => item.Value) : null);
            try
            {
                Clipboard.Flush();
            }
            catch (Exception ex)
            {
                // The data is already available. Another application can take
                // ownership before Flush persists it; that does not undo Copy.
                _logger.LogDebug(ex, "Could not persist clipboard data after setting it");
            }
        }
        catch (Exception ex)
        {
            OnErrorOccurred(this, $"Could not copy the selection to the clipboard: {ex.Message}");
        }
    }

    private async Task PasteAsync(bool forceMove = false)
    {
        if (_transferInProgress || !_viewModel.CanTransferFiles)
            return;
        var destination = _viewModel.CurrentPath;
        _transferInProgress = true;
        try
        {
            var package = Clipboard.GetContent();
            var paths = await WindowsFileTransfer.ReadPathsAsync(package);
            if (paths.Count == 0)
                return;
            var move = forceMove || package.RequestedOperation == DataPackageOperation.Move;
            var result = await _viewModel.TransferAsync(paths, destination, move);
            if (move && result.Succeeded) _viewModel.SetCutPaths(null);
            ReportTransferCompleted(package, result.Succeeded
                ? move ? DataPackageOperation.Move : DataPackageOperation.Copy
                : DataPackageOperation.None);
        }
        catch (Exception ex)
        {
            OnErrorOccurred(this, $"Could not paste the files: {ex.Message}");
        }
        finally
        {
            _transferInProgress = false;
        }
    }

    // The lists drag their own items (CanDragItems). Making the item content itself draggable made a press on
    // the icon start drag detection and swallow the click, so tiles in Icons and Gallery could not be selected.
    private void OnFileDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (e.Items.OfType<EntryViewModel>().FirstOrDefault() is not { } item)
        {
            e.Cancel = true;
            return;
        }
        var paths = _viewModel.SelectionPaths;
        if (!paths.Contains(item.Entry.Path))
            paths = [item.Entry.Path];
        _logger.LogInformation("Preparing file drag with {Count} items", paths.Count);
        if (paths.Count == 0 || _transferInProgress || !_viewModel.CanTransferFiles)
        {
            e.Cancel = true;
            return;
        }
        e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        WindowsFileTransfer.SetDeferredItems(e.Data, paths,
            ex => OnErrorOccurred(this, $"Could not drag the files: {ex.Message}"));
    }

    private async void OnFileDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs e)
    {
        _dragPackage = null;
        _dragPaths = null;
        if (e.DropResult == DataPackageOperation.Move)
            await _viewModel.RefreshAsync();
    }

    private Task<IReadOnlyList<FsPath>> GetDragPathsAsync(DataPackageView package)
    {
        if (!ReferenceEquals(_dragPackage, package))
        {
            _logger.LogDebug("Reading incoming file drag data");
            _dragPackage = package;
            _dragPaths = WindowsFileTransfer.ReadPathsAsync(package);
        }
        return _dragPaths!;
    }

    private string GetDropDestination(DragEventArgs e)
    {
        // Hit testing also works when WinUI reports the list itself as OriginalSource.
        var hit = VisualTreeHelper.FindElementsInHostCoordinates(e.GetPosition(Root), Root)
            .OfType<FrameworkElement>()
            .Select(element => element.DataContext)
            .OfType<EntryViewModel>()
            .FirstOrDefault();
        return hit?.IsDirectory == true ? hit.FullPath : _viewModel.CurrentPath;
    }

    private async void OnFileDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        if (_transferInProgress || !_viewModel.CanTransferFiles ||
            !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        var destination = GetDropDestination(e);
        var deferral = e.GetDeferral();
        try
        {
            var paths = await GetDragPathsAsync(e.DataView);
            e.AcceptedOperation = WindowsFileTransfer.ChooseDropOperation(
                e.AllowedOperations, e.Modifiers, paths, new FsPath(destination));
            e.DragUIOverride.Caption = $"{(e.AcceptedOperation == DataPackageOperation.Move ? "Move" : "Copy")} to {Path.GetFileName(destination)}";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Drag data is unavailable");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnFileDrop(object sender, DragEventArgs e)
    {
        _logger.LogInformation("File drop received");
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        if (_transferInProgress || !_viewModel.CanTransferFiles)
            return;
        var destination = GetDropDestination(e);
        var deferral = e.GetDeferral();
        _transferInProgress = true;
        try
        {
            var paths = await GetDragPathsAsync(e.DataView);
            var operation = WindowsFileTransfer.ChooseDropOperation(
                e.AllowedOperations, e.Modifiers, paths, new FsPath(destination));
            if (operation == DataPackageOperation.None)
                return;
            var result = await _viewModel.TransferAsync(paths, destination, operation == DataPackageOperation.Move);
            e.AcceptedOperation = result.Succeeded ? operation : DataPackageOperation.None;
        }
        catch (Exception ex)
        {
            OnErrorOccurred(this, $"Could not drop the files: {ex.Message}");
        }
        finally
        {
            _dragPackage = null;
            _dragPaths = null;
            _transferInProgress = false;
            deferral.Complete();
        }
    }

    private void ReportTransferCompleted(DataPackageView package, DataPackageOperation operation)
    {
        try
        {
            package.ReportOperationCompleted(operation);
        }
        catch (Exception ex)
        {
            // The producing application may have closed or replaced its clipboard data.
            _logger.LogDebug(ex, "Could not notify the clipboard source about the transfer");
        }
    }

    private async void OnTagClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string value })
            return;
        var parts = value.Split('|', 2);
        if (parts.Length == 2)
            await _viewModel.SetTagAsync(new Tag(parts[0], parts[1]));
    }

    private async void OnClearTagsClicked(object sender, RoutedEventArgs e) =>
        await _viewModel.SetTagAsync(null);

    private async void OnSidebarTagClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
            await _viewModel.FilterByTagAsync(tag);
    }

    private void OnShareClicked(object sender, RoutedEventArgs e)
    {
        var path = _viewModel.FirstSelected?.FullPath ?? _viewModel.CurrentPath;
        if (string.IsNullOrWhiteSpace(path))
            return;
        var package = new DataPackage();
        package.SetText(path);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    // A focused list consumes Space for its own selection before the window-level handler sees it, so
    // Quick Look is claimed on the way down (Finder behaviour: Space previews the selected item).
    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Space || e.Handled || _dialogOpen || IsKeyDown(VirtualKey.Control) ||
            IsKeyDown(VirtualKey.Shift) || IsKeyDown(VirtualKey.Menu) || !_viewModel.HasSingleSelection)
            return;
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is ContentDialog or TextBox or PasswordBox or RichEditBox or ComboBox or ToggleSwitch or Slider or MenuFlyoutPresenter)
                return;
        e.Handled = true;
        OnQuickLookClicked(sender, e);
    }

    private async void OnSortHeaderClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<FileSortKey>(tag, out var key))
            await _viewModel.SetSortAsync(key);
    }

    private Services.ThumbnailService? _thumbnails;
    private readonly List<RadioMenuFlyoutItem> _sortKeyItems = [];
    private readonly List<RadioMenuFlyoutItem> _sortOrderItems = [];

    // One Sort by submenu, built once and offered from both the Actions button and the View menu.
    private void AddSortMenu(IList<MenuFlyoutItemBase> items, int index)
    {
        var sub = new MenuFlyoutSubItem { Text = "Sort by" };
        AutomationProperties.SetAutomationId(sub, "SortMenu");
        var group = _sortKeyItems.Count / 4;
        foreach (var (key, text) in new[] { (FileSortKey.Name, "Name"), (FileSortKey.Modified, "Date modified"),
                     (FileSortKey.Size, "Size"), (FileSortKey.Kind, "Kind") })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "SortKey" + group, Tag = key };
            AutomationProperties.SetAutomationId(item, "SortBy" + key);
            item.Click += async (_, _) => await _viewModel.SetSortAsync(key, _viewModel.SortDescending);
            _sortKeyItems.Add(item);
            sub.Items.Add(item);
        }
        sub.Items.Add(new MenuFlyoutSeparator());
        foreach (var (descending, text) in new[] { (false, "Ascending"), (true, "Descending") })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "SortOrder" + group, Tag = descending };
            AutomationProperties.SetAutomationId(item, "Sort" + text);
            item.Click += async (_, _) => await _viewModel.SetSortAsync(_viewModel.SortKey, descending);
            _sortOrderItems.Add(item);
            sub.Items.Add(item);
        }
        items.Insert(Math.Min(index, items.Count), sub);
        UpdateSortMenus();
    }

    private void UpdateSortMenus()
    {
        foreach (var item in _sortKeyItems) item.IsChecked = (FileSortKey)item.Tag == _viewModel.SortKey;
        foreach (var item in _sortOrderItems) item.IsChecked = (bool)item.Tag == _viewModel.SortDescending;
    }

    private async void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled)
            return;
        var globalNavigationShortcut = IsKeyDown(VirtualKey.Control) && e.Key is VirtualKey.T or VirtualKey.W or VirtualKey.L;
        for (var element = e.OriginalSource as DependencyObject; element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is ContentDialog || (!globalNavigationShortcut && element is TextBox or PasswordBox or RichEditBox))
                return;
        }
        if (e.Key == VirtualKey.Escape && _compactLayout && _sidebarOpen)
        {
            CloseCompactSidebar();
            SidebarToggleButton.Focus(FocusState.Keyboard);
            e.Handled = true;
            return;
        }
        var control = IsKeyDown(VirtualKey.Control);
        var shift = IsKeyDown(VirtualKey.Shift);
        if (IsKeyDown(VirtualKey.Menu))
        {
            if (e.Key == VirtualKey.Left) { await _viewModel.GoBackAsync(); e.Handled = true; return; }
            if (e.Key == VirtualKey.Right) { await _viewModel.GoForwardAsync(); e.Handled = true; return; }
            if (e.Key == VirtualKey.Up) { await _viewModel.GoUpAsync(); e.Handled = true; return; }
        }
        if (control)
        {
            switch (e.Key)
            {
                case VirtualKey.C:
                    await CopySelectionAsync(false);
                    e.Handled = true;
                    return;
                case VirtualKey.X:
                    await CopySelectionAsync(true);
                    e.Handled = true;
                    return;
                case VirtualKey.V:
                    await PasteAsync(forceMove: shift);
                    e.Handled = true;
                    return;
                case VirtualKey.Z:
                    await _viewModel.UndoAsync();
                    e.Handled = true;
                    return;
                case VirtualKey.I:
                    OnGetInfoClicked(sender, e);
                    e.Handled = true;
                    return;
                case VirtualKey.L:
                    AddressBox.Focus(FocusState.Programmatic);
                    AddressBox.SelectAll();
                    e.Handled = true;
                    return;
                case VirtualKey.F:
                    if (!_viewModel.CanTransferFiles) await _viewModel.SetFileViewAsync(FileViewMode.List);
                    SearchBox.Focus(FocusState.Programmatic);
                    e.Handled = true;
                    return;
                case VirtualKey.A:
                    OnSelectAllClicked(sender, e);
                    e.Handled = true;
                    return;
                case VirtualKey.D:
                    await _viewModel.DuplicateSelectionAsync();
                    e.Handled = true;
                    return;
                case VirtualKey.T:
                    await _viewModel.NewTabAsync(_viewModel.CurrentPath);
                    e.Handled = true;
                    return;
                case VirtualKey.W:
                    if (_viewModel.CurrentTab is { } closingTab) await _viewModel.CloseTabAsync(closingTab);
                    e.Handled = true;
                    return;
                case VirtualKey.Number1:
                    await _viewModel.SetFileViewAsync(FileViewMode.Icons);
                    e.Handled = true;
                    return;
                case VirtualKey.Number2:
                    await _viewModel.SetFileViewAsync(FileViewMode.List);
                    e.Handled = true;
                    return;
                case VirtualKey.Number3:
                    await _viewModel.SetFileViewAsync(FileViewMode.Columns);
                    e.Handled = true;
                    return;
                case VirtualKey.Number4:
                    await _viewModel.SetFileViewAsync(FileViewMode.Gallery);
                    e.Handled = true;
                    return;
                case VirtualKey.N when shift:
                    if (_viewModel.CanTransferFiles) await _viewModel.NewFolderAsync();
                    e.Handled = true;
                    return;
            }
        }

        switch (e.Key)
        {
            case VirtualKey.Enter:
                await _viewModel.OpenAsync(_viewModel.FirstSelected);
                e.Handled = true;
                break;
            case VirtualKey.Space:
                OnQuickLookClicked(sender, e);
                e.Handled = true;
                break;
            case VirtualKey.Delete:
                await _viewModel.TrashSelectionAsync();
                e.Handled = true;
                break;
            case VirtualKey.F2:
                OnRenameClicked(sender, e);
                e.Handled = true;
                break;
            case VirtualKey.F5:
                await _viewModel.RefreshAsync();
                e.Handled = true;
                break;
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();

    private void OnMinimizeClicked(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Minimize();
    }

    private void OnMaximizeClicked(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            return;
        if (presenter.State == OverlappedPresenterState.Maximized)
            presenter.Restore();
        else
            presenter.Maximize();
    }

    private void OnThemeChanged(object? sender, ThemeMode mode)
    {
        Root.RequestedTheme = mode switch
        {
            ThemeMode.Light => ElementTheme.Light,
            ThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        AppearanceStatus.Text = $"Appearance: {mode}";
        _logger.LogInformation("Appearance changed to {Theme}", mode);
        UpdateCaptionColors();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        // Wait until inherited theme resources have propagated to all descendants.
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateCaptionColors();
            ApplySurfaceAppearance(_surfaceOpacity);
            UpdateSidebarSelection();
        });
    }

    private void OnAppearanceChanged(object? sender, EventArgs e)
    {
        var settings = _viewModel.GetSettingsSnapshot();
        _animations = settings.EnableAnimations;
        ApplySurfaceAppearance(settings.SurfaceOpacity);
    }

    private void OnHighContrastChanged(Microsoft.UI.System.ThemeSettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() => ApplySurfaceAppearance(_surfaceOpacity));

    private void UpdateSidebarSelection()
    {
        var storage = _viewModel.CurrentTab?.IsStorage == true;
        LocationsList.SelectedItem = storage ? null : _viewModel.Locations.FirstOrDefault(location =>
            string.Equals(Path.TrimEndingDirectorySeparator(location.Path),
                Path.TrimEndingDirectorySeparator(_viewModel.CurrentPath), StringComparison.OrdinalIgnoreCase));
        var selected = new SolidColorBrush(_accessibility.HighContrast
            ? _uiSettings.UIElementColor(Windows.UI.ViewManagement.UIElementType.Highlight)
            : Root.ActualTheme == ElementTheme.Dark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(190, 255, 255, 255));
        foreach (var button in Descendants<Button>(SidebarScroller))
        {
            var active = ReferenceEquals(button, StorageSidebarButton) ? storage :
                !storage && button.Tag is string tag && tag is "Home" or "Desktop" or "Documents" or "Downloads" or "Pictures" &&
                string.Equals(Path.TrimEndingDirectorySeparator(KnownFolderPath(tag)),
                    Path.TrimEndingDirectorySeparator(_viewModel.CurrentPath), StringComparison.OrdinalIgnoreCase);
            button.Background = active ? selected : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private void UpdateCaptionColors()
    {
        AppWindow.TitleBar.ButtonForegroundColor = Root.ActualTheme == ElementTheme.Dark
            ? Color.FromArgb(255, 245, 245, 245)
            : Color.FromArgb(255, 32, 32, 32);
    }

    private static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}

using System.Collections.Specialized;
using System.ComponentModel;
using System.Numerics;
using Glacier.App.ViewModels;
using Glacier.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace Glacier.App;

public sealed partial class MainWindow
{
    private bool _compactLayout;
    private bool _sidebarOpen = true;
    private bool _presentationReady;
    private ButtonBase? _pressedControl;
    private string? _breadcrumbPath;
    private bool _breadcrumbStorage;

    private void InitializePresentation()
    {
        _presentationReady = true;
        InitializeFileSelection();
        _viewModel.Entries.CollectionChanged += OnEntriesChanged;
        foreach (var list in new ListViewBase[] { FileListView, IconGridView, ColumnListView, GalleryListView })
        {
            list.SelectionMode = ListViewSelectionMode.Extended;
            list.ContextFlyout = FileContextMenu();
            list.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler(OnFileRightTapped), true);
        }
        ContentSurface.ContextFlyout = FileContextMenu();
        EmptyState.RightTapped += (_, _) => ActiveFileList.SelectedItems.Clear();
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnControlPressed), true);
        Root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnControlReleased), true);
        Root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnControlReleased), true);
    }

    private MenuFlyout FileContextMenu()
    {
        var menu = new MenuFlyout();
        var states = new List<(MenuFlyoutItem Item, Func<bool> Enabled)>();
        void Add(string name, RoutedEventHandler action, Func<bool>? enabled = null, string shortcut = "")
        {
            var item = new MenuFlyoutItem { Text = name, KeyboardAcceleratorTextOverride = shortcut };
            item.Click += action;
            menu.Items.Add(item);
            states.Add((item, enabled ?? (() => true)));
        }
        Add("New folder", OnNewFolderClicked, () => _viewModel.CanEditFolder, "Ctrl+Shift+N");
        Add("New tab", OnNewTabClicked, shortcut: "Ctrl+T");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Open", OnOpenClicked, () => _viewModel.HasSelection, "Enter");
        Add("Open in new tab", OnOpenInNewTabClicked, () => _viewModel.CanOpenInNewTab);
        Add("Quick Look", OnQuickLookClicked, () => _viewModel.HasSelection, "Space");
        Add("Get Info", OnGetInfoClicked, () => _viewModel.HasSingleSelection, "Ctrl+I");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Copy", OnCopyClicked, () => _viewModel.HasSelection, "Ctrl+C");
        Add("Cut", OnCutClicked, () => _viewModel.HasSelection, "Ctrl+X");
        Add("Paste", OnPasteClicked, () => _viewModel.CanEditFolder, "Ctrl+V");
        Add("Move items here", OnMoveItemsHereClicked, () => _viewModel.CanEditFolder, "Ctrl+Shift+V");
        Add("Duplicate", OnDuplicateClicked, () => _viewModel.CanEditSelection, "Ctrl+D");
        Add("Move to…", OnMoveToClicked, () => _viewModel.CanEditSelection);
        Add("Copy to…", OnCopyToClicked, () => _viewModel.CanEditSelection);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Rename", OnRenameClicked, () => _viewModel.CanRenameSelection, "F2");
        Add("Move to Trash", OnTrashClicked, () => _viewModel.CanEditSelection, "Delete");
        Add("Select all", OnSelectAllClicked, () => _viewModel.CanTransferFiles, "Ctrl+A");
        menu.Opening += (_, _) => { foreach (var state in states) state.Item.IsEnabled = state.Enabled(); };
        return menu;
    }

    private void OnFileRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var item = FindDataContext<EntryViewModel>(e.OriginalSource as DependencyObject);
        if (item is not null && sender is ListViewBase list && !list.SelectedItems.Contains(item))
            list.SelectedItem = item;
        else if (item is null && sender is ListViewBase background) background.SelectedItems.Clear();
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdatePresentationState();

    private void UpdatePresentationState()
    {
        if (!_presentationReady) return;
        var storage = _viewModel.ViewMode == FileViewMode.DiskMap;
        BrowserHeader.Visibility = Visibility.Visible;
        LoadingState.Visibility = _viewModel.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = !_viewModel.IsBusy && !storage && _viewModel.Entries.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        var searching = _viewModel.StatusText.Contains("search result", StringComparison.OrdinalIgnoreCase);
        EmptyStateTitle.Text = searching ? "No matching files" : "This folder is empty";
        EmptyStateDescription.Text = searching
            ? "Try a different name, or clear your search to see this folder's contents."
            : "Files and folders you add here will appear in this view.";
        ClearSearchButton.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        UpButton.IsEnabled = _viewModel.CanTransferFiles;
        NewFolderButton.IsEnabled = _viewModel.CanEditFolder;
        var count = _viewModel.Entries.Count;
        ToolbarSummary.Text = storage ? "Storage Stats" : $"{count:N0} {(count == 1 ? "item" : "items")}";
        IconSizeSlider.Visibility = _viewModel.ViewMode == FileViewMode.Icons ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreviewEmptyStates();
        UpdateBreadcrumbs();
        foreach (var (button, mode) in new[]
        {
            (ViewIconsButton, FileViewMode.Icons), (ViewListButton, FileViewMode.List),
            (ViewColumnsButton, FileViewMode.Columns), (ViewGalleryButton, FileViewMode.Gallery)
        })
        {
            button.Style = (Style)Application.Current.Resources[mode == _viewModel.ViewMode ? "SelectedIconButtonStyle" : "IconButtonStyle"];
            AutomationProperties.SetHelpText(button, mode == _viewModel.ViewMode ? "Current view" : "Switch view");
        }
    }

    private async void OnAddressGoClicked(object sender, RoutedEventArgs e) => await _viewModel.NavigateAsync(AddressBox.Text);
    private void OnFocusAddressClicked(object sender, RoutedEventArgs e)
    {
        AddressBox.Focus(FocusState.Keyboard);
        AddressBox.SelectAll();
    }

    private void OnIconSizeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_presentationReady) return;
        ((IconPresentationState)Root.Resources["IconSizing"]).SetSize(e.NewValue);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_viewModel.FirstSelected is { } item)
                IconGridView.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
        });
    }

    private void OnBreadcrumbsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // A long Windows path should reveal the current folder and its nearest
        // ancestors in compact windows. Earlier ancestors remain scrollable.
        DispatcherQueue.TryEnqueue(() => PathScroller.ChangeView(PathScroller.ScrollableWidth, null, null, true));
    }

    private void UpdateBreadcrumbs()
    {
        var storage = _viewModel.ViewMode == FileViewMode.DiskMap;
        var path = _viewModel.CurrentPath;
        if (_breadcrumbPath == path && _breadcrumbStorage == storage) return;
        _breadcrumbPath = path;
        _breadcrumbStorage = storage;
        Breadcrumbs.Children.Clear();
        if (storage || string.IsNullOrWhiteSpace(path))
        {
            Breadcrumbs.Children.Add(new TextBlock
            {
                Text = storage ? "Storage" : "Glacier",
                Style = (Style)Application.Current.Resources["MetadataTextStyle"],
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return;
        void Add(string label, string destination)
        {
            if (Breadcrumbs.Children.Count > 0)
                Breadcrumbs.Children.Add(new FontIcon
                {
                    Glyph = "\uE76C", FontFamily = (FontFamily)Application.Current.Resources["SystemIconFont"],
                    FontSize = 8, Margin = new Thickness(2, 0, 2, 0),
                    Foreground = (Brush)LocationTitleButton.Foreground,
                    VerticalAlignment = VerticalAlignment.Center
                });
            var button = new Button
            {
                Content = label, Tag = destination, MaxWidth = 160,
                Style = (Style)Application.Current.Resources["BreadcrumbButtonStyle"]
            };
            AutomationProperties.SetName(button, $"Open {destination}");
            ToolTipService.SetToolTip(button, destination);
            button.Click += async (_, _) => await _viewModel.NavigateAsync(destination);
            Breadcrumbs.Children.Add(button);
        }
        Add(root.TrimEnd(Path.DirectorySeparatorChar), root);
        var current = root;
        foreach (var part in path[root.Length..].Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            Add(part, current);
        }
    }
    private async void OnSearchSubmitClicked(object sender, RoutedEventArgs e)
    {
        _searchTimer?.Stop();
        _lastSearched = SearchBox.Text.Trim();
        await _viewModel.SearchAsync(SearchBox.Text);
    }
    private async void OnClearSearchClicked(object sender, RoutedEventArgs e)
    {
        _searchTimer?.Stop();
        _lastSearched = string.Empty;
        SearchBox.Text = string.Empty;
        await _viewModel.SearchAsync(string.Empty);
    }

    private void OnSidebarToggleClicked(object sender, RoutedEventArgs e)
    {
        _sidebarOpen = !_sidebarOpen;
        ApplyResponsiveLayout(Root.ActualWidth);
        if (_sidebarOpen && _animations && _uiSettings.AnimationsEnabled)
            AnimateEntrance(SidebarScroller, horizontal: true);
        AutomationProperties.SetHelpText(SidebarToggleButton, _sidebarOpen ? "Navigation expanded" : "Navigation collapsed");
    }

    private void OnSidebarDismissClicked(object sender, RoutedEventArgs e) => CloseCompactSidebar();
    private void CloseCompactSidebar()
    {
        if (!_compactLayout) return;
        _sidebarOpen = false;
        ApplyResponsiveLayout(Root.ActualWidth);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e) => ApplyResponsiveLayout(e.NewSize.Width);

    private void ApplyResponsiveLayout(double width)
    {
        if (!_presentationReady || width <= 0) return;
        var compact = width < 900;
        if (_compactLayout != compact)
        {
            _compactLayout = compact;
            _sidebarOpen = !compact;
        }
        var sidebarWidth = width >= 1400 ? 228 : 220;
        var captionWidth = compact ? width : _sidebarOpen ? sidebarWidth : 176;
        var toolbarWidth = width - (compact ? 0 : captionWidth) - 40;
        var splitTools = toolbarWidth < 900;
        SidebarColumn.Width = new GridLength(!compact && _sidebarOpen ? sidebarWidth : 0);
        CaptionRow.Height = new GridLength(compact ? 44 : 64);
        // The File/Edit/View/Go bar duplicates the toolbar's Actions menu; on a phone-width window the
        // 32 px are better spent on files.
        MenuRow.Height = new GridLength(compact ? 0 : 32);
        ExplorerMenu.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactToolbarRow.Height = new GridLength(compact ? 108 : splitTools ? 50 : 0);
        CaptionHost.Width = compact ? double.NaN : captionWidth;
        CaptionHost.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        Grid.SetColumn(ToolbarSurface, 0);
        Grid.SetColumnSpan(ToolbarSurface, 2);
        Grid.SetRow(ToolbarSurface, compact ? 1 : 0);
        Grid.SetRowSpan(ToolbarSurface, compact ? 1 : 2);
        ToolbarSurface.Margin = compact ? new Thickness(12, 0, 12, 8) : new Thickness(captionWidth + 8, 8, 12, 8);
        ToolbarToolsRow.Height = new GridLength(splitTools ? 44 : 0);
        Grid.SetRow(BrowserTools, splitTools ? 1 : 0);
        Grid.SetColumn(BrowserTools, splitTools ? 0 : 3);
        Grid.SetColumnSpan(BrowserTools, splitTools ? 4 : 1);
        BrowserTools.Width = splitTools ? double.NaN : 350;
        SearchArea.Width = double.NaN;
        Grid.SetColumn(SearchArea, 1);
        Grid.SetColumn(ViewButtonsSurface, 0);
        CopyPathButton.Visibility = TagsMenu.Visibility = toolbarWidth < 500 ? Visibility.Collapsed : Visibility.Visible;
        SidebarDismiss.Visibility = compact && _sidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        SidebarSurface.Visibility = SidebarScroller.Visibility = _sidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(SidebarSurface, compact ? 2 : 1);
        Grid.SetColumnSpan(SidebarScroller, compact ? 2 : 1);
        Grid.SetRow(SidebarSurface, compact ? 1 : 0);
        Grid.SetRowSpan(SidebarSurface, compact ? 4 : 5);
        SidebarSurface.Width = compact ? Math.Min(280, width - 40) : double.NaN;
        SidebarScroller.Width = compact ? Math.Min(256, width - 64) : double.NaN;
        SidebarSurface.HorizontalAlignment = SidebarScroller.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        SidebarSurface.Margin = compact ? new Thickness(10, 0, 0, 10) : new Thickness(10, 8, 0, 10);
        SidebarSurface.CornerRadius = new CornerRadius(20);
        const int margin = 12;
        ContentSurface.Margin = new Thickness(margin, 0, margin, 0);
        PathSurface.Margin = new Thickness(margin, 0, margin, 10);
        var contentWidth = width - SidebarColumn.Width.Value - margin * 2;
        QuickFileTools.Visibility = toolbarWidth >= 1120 ? Visibility.Visible : Visibility.Collapsed;
        FileOperationPanel.MaxWidth = Math.Max(0, contentWidth - 48);
        FileOperationPanel.MaxHeight = Math.Max(120, Root.ActualHeight - (compact ? 154 : 116));
        var contentInset = contentWidth < 620 ? 16 : 24;
        BrowserHeader.Padding = new Thickness(14, 4, 14, 4);
        StoragePage.Padding = new Thickness(contentInset, 20, contentInset, 24);
        var narrowTools = width < 620;
        ViewButtonsHost.HorizontalAlignment = HorizontalAlignment.Left;
        var stackedInspector = width < 700;
        GalleryPreviewIcon.Width = narrowTools ? 72 : 104;
        GalleryPreviewIcon.Height = narrowTools ? 64 : 96;
        ColumnViewHost.RowDefinitions[1].Height = new GridLength(stackedInspector ? 190 : 0);
        Grid.SetRow(ColumnInspector, stackedInspector ? 1 : 0);
        Grid.SetColumn(ColumnInspector, stackedInspector ? 0 : 1);
        Grid.SetColumnSpan(ColumnInspector, stackedInspector ? 2 : 1);
        Grid.SetColumnSpan(ColumnListView, stackedInspector ? 2 : 1);
        ColumnInspector.Padding = new Thickness(stackedInspector ? 16 : 24);
        ColumnPreviewContent.Spacing = stackedInspector ? 8 : 12;
        ColumnPreviewDetails.ColumnDefinitions[0].Width = new GridLength(stackedInspector ? 72 : 0);
        ColumnPreviewDetails.RowSpacing = stackedInspector ? 0 : 12;
        ColumnPreviewIcon.Width = stackedInspector ? 60 : 88;
        ColumnPreviewIcon.Height = stackedInspector ? 56 : 80;
        Grid.SetColumnSpan(ColumnPreviewIcon, stackedInspector ? 1 : 2);
        Grid.SetRow(ColumnPreviewMetadata, stackedInspector ? 0 : 1);
        Grid.SetColumn(ColumnPreviewMetadata, stackedInspector ? 1 : 0);
        Grid.SetColumnSpan(ColumnPreviewMetadata, stackedInspector ? 1 : 2);
        ColumnPreviewMetadata.Spacing = stackedInspector ? 4 : 6;
        ColumnPreviewName.FontSize = stackedInspector ? 14 : 18;
        ColumnPreviewName.MaxLines = stackedInspector ? 2 : 3;
        ColumnQuickLookButton.MinHeight = stackedInspector ? 30 : 36;
        ColumnQuickLookButton.Padding = new Thickness(14, stackedInspector ? 4 : 7, 14, stackedInspector ? 4 : 7);
        AvailableSpaceLabel.Visibility = width < 620 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnFileRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid || grid.ColumnDefinitions.Count != 5) return;
        grid.ColumnSpacing = e.NewSize.Width < 500 ? 8 : 12;
        grid.ColumnDefinitions[3].Width = new GridLength(e.NewSize.Width < 500 ? 72 : 88);
        grid.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        var modified = e.NewSize.Width >= 650;
        var kind = e.NewSize.Width >= 850;
        grid.ColumnDefinitions[2].Width = new GridLength(modified ? 152 : 0);
        grid.ColumnDefinitions[4].Width = new GridLength(kind ? 112 : 0);
        foreach (var child in grid.Children.OfType<FrameworkElement>())
        {
            if (Grid.GetColumn(child) == 2) child.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
            if (Grid.GetColumn(child) == 4) child.Visibility = kind ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnStorageCardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Border { Child: StackPanel stack } card) return;
        card.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        var narrow = e.NewSize.Width < 520;
        card.Padding = new Thickness(narrow ? 16 : 20);
        // Stack the card's identity/capacity and detail actions before they collide.
        foreach (var grid in stack.Children.OfType<Grid>().Where(grid => grid.ColumnDefinitions.Count == 2))
        {
            if (grid.Children.Count != 2 || grid.Children[1] is not StackPanel) continue;
            if (grid.RowDefinitions.Count == 0)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            if (grid.Children[1] is FrameworkElement summary)
            {
                Grid.SetRow(summary, narrow ? 1 : 0);
                Grid.SetColumn(summary, narrow ? 0 : 1);
                Grid.SetColumnSpan((FrameworkElement)grid.Children[0], narrow ? 2 : 1);
                Grid.SetColumnSpan(summary, narrow ? 2 : 1);
                summary.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                summary.Margin = new Thickness(narrow ? 48 : 0, narrow ? 8 : 0, 0, 0);
                foreach (var label in Descendants<TextBlock>(summary))
                    label.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            }
        }
    }

    private void OnStorageLegendLoaded(object sender, RoutedEventArgs e) => ArrangeStorageLegend((ItemsControl)sender);
    private void OnStorageLegendSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeStorageLegend((ItemsControl)sender);

    private static void ArrangeStorageLegend(ItemsControl legend)
    {
        if (legend.ActualWidth <= 0) return;
        // Size cells from the available card width so the legend fills each row
        // and remains inside the card when the window is narrow.
        foreach (var panel in Descendants<ItemsWrapGrid>(legend))
        {
            var columns = Math.Clamp((int)(legend.ActualWidth / 250), 1, 3);
            panel.Width = legend.ActualWidth;
            panel.MaximumRowsOrColumns = columns;
            panel.ItemWidth = Math.Floor(legend.ActualWidth / columns);
        }
    }

    private void OnStorageDetailHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid) return;
        var compact = e.NewSize.Width < 440;
        if (grid.RowDefinitions.Count == 0)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        grid.RowSpacing = compact ? 10 : 0;
        var heading = grid.Children.OfType<TextBlock>().First();
        Grid.SetColumn(heading, compact || grid.Children[0] is TextBlock ? 0 : 1);
        Grid.SetColumnSpan(heading, compact ? 3 : 1);
        foreach (var action in grid.Children.OfType<Button>()) Grid.SetRow(action, compact ? 1 : 0);
    }

    private void ApplySurfaceAppearance(double opacity)
    {
        _surfaceOpacity = opacity;
        if (!_presentationReady) return;
        var amount = _accessibility.HighContrast || !_uiSettings.AdvancedEffectsEnabled || _glassBackdrop is null ? 1 : opacity;
        _glassBackdrop?.Update(amount, Root.ActualTheme == ElementTheme.Dark);
        // Fade only dedicated chrome backgrounds; all brushes stay live ThemeResources.
        // Looking up a ThemeDictionary by key bypasses WinUI's element theme scope.
        WindowSurface.Opacity = SidebarSurface.Opacity = ToolbarGlass.Opacity = 0.22 + 0.78 * amount;
        UpdatePresentationState();
    }

    private void UpdatePreviewEmptyStates()
    {
        var columnSelected = ColumnListView.SelectedItem is EntryViewModel;
        ColumnEmptyState.Visibility = columnSelected ? Visibility.Collapsed : Visibility.Visible;
        ColumnPreviewDetails.Visibility = ColumnQuickLookButton.Visibility = columnSelected ? Visibility.Visible : Visibility.Collapsed;
        var gallerySelected = GalleryListView.SelectedItem is EntryViewModel;
        GalleryEmptyIcon.Visibility = gallerySelected ? Visibility.Collapsed : Visibility.Visible;
        GalleryPreviewIcon.Visibility = GalleryQuickLookButton.Visibility = gallerySelected ? Visibility.Visible : Visibility.Collapsed;
        if (!gallerySelected) GalleryHint.Text = "Select a file to preview";
    }

    private void UpdateGalleryPreview()
    {
        UpdatePreviewEmptyStates();
        var item = GalleryListView.SelectedItem as EntryViewModel;
        GalleryPreviewImage.Source = null;
        var image = item?.IsDirectory == false && Path.GetExtension(item.FullPath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp";
        if (image)
        {
            var bitmap = new BitmapImage(new Uri(item!.FullPath)) { DecodePixelWidth = 1200 };
            bitmap.ImageFailed += (_, _) =>
            {
                GalleryPreviewImage.Visibility = Visibility.Collapsed;
                GalleryPlaceholder.Visibility = Visibility.Visible;
                GalleryHint.Text = "Preview unavailable. Use Open to view this file.";
            };
            GalleryPreviewImage.Source = bitmap;
        }
        GalleryPreviewImage.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        GalleryPlaceholder.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        GalleryHint.Text = item is null ? "Select a file to preview" : $"{item.KindText} · {item.SizeText}";
    }

    private void AnimateView()
    {
        if (!_animations || !_uiSettings.AnimationsEnabled) return;
        // Tab/view changes retain spatial position; a short cross-fade preserves continuity.
        var visual = ElementCompositionPreview.GetElementVisual(ContentSurface);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0.85f);
        fade.InsertKeyFrame(1, 1);
        fade.Duration = TimeSpan.FromMilliseconds(200);
        visual.StartAnimation("Opacity", fade);
    }

    private void AnimateEntrance(FrameworkElement element, bool horizontal = false)
    {
        if (!_animations || !_uiSettings.AnimationsEnabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.Properties.InsertVector3("Translation", horizontal ? new Vector3(-12, 0, 0) : new Vector3(0, 8, 0));
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = Vector3.Zero;
        spring.DampingRatio = 1;
        spring.Period = TimeSpan.FromMilliseconds(250);
        visual.StartAnimation("Translation", spring);
    }

    private static void BringDetailsIntoView(FrameworkElement panel)
    {
        if (panel.ActualHeight <= 0) return;
        panel.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = true, VerticalAlignmentRatio = 0,
            TargetRect = new Windows.Foundation.Rect(0, 0, Math.Max(1, panel.ActualWidth), Math.Min(560, panel.ActualHeight))
        });
    }

    private void OnDetailPanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: StorageVolumeViewModel volume } panel) return;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == nameof(StorageVolumeViewModel.IsExpanded) && volume.IsExpanded)
                DispatcherQueue.TryEnqueue(() =>
                {
                    AnimateEntrance(panel);
                    // On narrow windows the details open below the visible area. Bring them into view now and
                    // once more after the folder rows have been laid out (they arrive a moment later).
                    BringDetailsIntoView(panel);
                    var settle = DispatcherQueue.CreateTimer();
                    settle.Interval = TimeSpan.FromMilliseconds(450);
                    settle.IsRepeating = false;
                    settle.Tick += (timer, _) => { timer.Stop(); BringDetailsIntoView(panel); };
                    settle.Start();
                });
        };
        volume.PropertyChanged += handler;
        RoutedEventHandler? unloaded = null;
        unloaded = (_, _) => { volume.PropertyChanged -= handler; panel.Unloaded -= unloaded; };
        panel.Unloaded += unloaded;
    }

    private void OnControlPressed(object sender, PointerRoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase button)
            {
                _pressedControl = button;
                AnimateControl(button, true);
                break;
            }
    }

    private void OnControlReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedControl is not null) AnimateControl(_pressedControl, false);
        _pressedControl = null;
    }

    private void AnimateControl(ButtonBase button, bool pressed)
    {
        if (!_animations || !_uiSettings.AnimationsEnabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(button);
        visual.CenterPoint = new Vector3((float)button.ActualWidth / 2, (float)button.ActualHeight / 2, 0);
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = new Vector3(pressed ? 0.97f : 1);
        spring.DampingRatio = 1;
        spring.Period = TimeSpan.FromMilliseconds(180);
        visual.StartAnimation("Scale", spring);
    }
}

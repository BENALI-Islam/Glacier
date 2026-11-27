using Glacier.Core.Models;
using Glacier.Core.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Glacier.App;

public sealed partial class MainWindow
{
    private bool _dialogOpen;

    private static Border SettingsGroup(params FrameworkElement[] rows)
    {
        var panel = new StackPanel { Spacing = 0 };
        foreach (var row in rows) panel.Children.Add(row);
        return new Border
        {
            Style = (Style)Application.Current.Resources["SettingsGroupStyle"],
            Padding = new Thickness(14, 4, 14, 4), Child = panel
        };
    }

    private static Grid SettingsRow(string title, FrameworkElement control, string? detail = null)
    {
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(DialogText(title));
        if (detail is not null) labels.Children.Add(DialogText(detail, "MetadataTextStyle"));
        var row = new Grid { Padding = new Thickness(0, 12, 0, 12), ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        row.Children.Add(labels);
        row.Children.Add(control);
        AutomationProperties.SetName(control, title);
        return row;
    }

    private static ToggleSwitch SettingsSwitch(bool value) => new()
    {
        IsOn = value, OnContent = string.Empty, OffContent = string.Empty,
        MinWidth = 44, Width = 44, Padding = new Thickness(0)
    };

    private static TextBlock DialogText(string text, string style = "BodyTextStyle") => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources[style],
        TextWrapping = TextWrapping.Wrap
    };

    private async void OnRenameClicked(object sender, RoutedEventArgs e)
    {
        var selected = _viewModel.FirstSelected;
        if (selected is null || _dialogOpen) return;
        var input = new TextBox
        {
            Header = "Name", Text = selected.Name,
            SelectionStart = 0,
            SelectionLength = selected.IsDirectory ? selected.Name.Length : Path.GetFileNameWithoutExtension(selected.Name).Length
        };
        AutomationProperties.SetAutomationId(input, "RenameInput");
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(DialogText("Choose a new name for this item.", "MetadataTextStyle"));
        panel.Children.Add(input);
        var dialog = CreateDialog("Rename", panel, "Rename", "RenameDialog");
        dialog.Opened += (_, _) => input.Focus(FocusState.Programmatic);
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
            await _viewModel.RenameSelectedAsync(input.Text);
    }

    private async void OnGetInfoClicked(object sender, RoutedEventArgs e)
    {
        if (_dialogOpen) return;
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(new ProgressRing { IsActive = true, Width = 28, Height = 28 });
        panel.Children.Add(DialogText("Reading item information…", "MetadataTextStyle"));
        var dialog = CreateDialog("Get Info", panel, id: "GetInfoDialog");
        var information = PopulateInfoAsync(panel);
        await ShowDialogAsync(dialog);
        await information;
    }

    private async Task PopulateInfoAsync(StackPanel panel)
    {
        try
        {
            var info = await _viewModel.GetInfoTextAsync();
            panel.Children.Clear();
            foreach (var line in info.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = line.IndexOf(": ", StringComparison.Ordinal);
                if (separator < 0)
                {
                    panel.Children.Add(DialogText(line, "SectionTitleTextStyle"));
                    continue;
                }
                var row = new StackPanel { Spacing = 4 };
                row.Children.Add(DialogText(line[..separator], "MetadataTextStyle"));
                var value = DialogText(line[(separator + 2)..]);
                value.IsTextSelectionEnabled = true;
                row.Children.Add(value);
                panel.Children.Add(row);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            panel.Children.Clear();
            panel.Children.Add(DialogText(ex.Message));
        }
    }

    private async void OnSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (_dialogOpen) return;
        var settings = _viewModel.GetSettingsSnapshot();
        var theme = new ComboBox
        {
            ItemsSource = new[] { "System", "Light", "Dark" }, SelectedItem = settings.Theme.ToString(),
            MinWidth = 108, MinHeight = 30, FontSize = 12
        };
        var defaultPath = new TextBox
        {
            Header = "Default folder",
            Text = settings.DefaultPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        var hidden = SettingsSwitch(settings.IncludeHiddenItems);
        var sizeOnDisk = SettingsSwitch(settings.UseSizeOnDisk);
        var openTabs = SettingsSwitch(settings.OpenRequestsInNewTab);
        var fastIndexing = SettingsSwitch(settings.FastIndexing);
        var registrationStatus = _registration.GetStatus();
        var defaultManager = SettingsSwitch(registrationStatus is RegistrationStatus.Enabled or RegistrationStatus.Partial);
        var panel = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                DialogText("General", "LabelTextStyle"),
                SettingsGroup(SettingsRow("Appearance", theme)), defaultPath,
                DialogText("Browsing", "LabelTextStyle"),
                SettingsGroup(SettingsRow("Show hidden and system items", hidden),
                    SettingsRow("Use size on disk", sizeOnDisk),
                    SettingsRow("Open folder requests in tabs", openTabs)),
                DialogText("Search and storage", "LabelTextStyle"),
                SettingsGroup(SettingsRow("Fast indexing of all drives", fastIndexing,
                    "Reads the NTFS file table directly. Windows asks for administrator permission when a drive is first indexed; Glacier itself keeps running without it.")),
                DialogText("Windows integration", "LabelTextStyle"),
                SettingsGroup(SettingsRow("Default file manager", defaultManager, $"Current status: {registrationStatus}"))
            }
        };
        var dialog = CreateDialog("Glacier Settings", panel, "Save", "SettingsDialog");
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        settings.Theme = Enum.TryParse<ThemeMode>(theme.SelectedItem?.ToString(), out var selectedTheme) ? selectedTheme : ThemeMode.System;
        settings.DefaultPath = defaultPath.Text;
        settings.IncludeHiddenItems = hidden.IsOn;
        settings.UseSizeOnDisk = sizeOnDisk.IsOn;
        settings.OpenRequestsInNewTab = openTabs.IsOn;
        settings.FastIndexing = fastIndexing.IsOn;
        Services.FastIndexing.Enabled = fastIndexing.IsOn;
        await _viewModel.SaveSettingsAsync(settings);
        try
        {
            if (defaultManager.IsOn) await _registration.EnableAsync();
            else if (registrationStatus != RegistrationStatus.Disabled) await _registration.DisableAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { OnErrorOccurred(this, ex.Message); }
    }

    private async void OnQuickLookClicked(object sender, RoutedEventArgs e)
    {
        var item = _viewModel.FirstSelected;
        if (item is null || _dialogOpen) return;
        FrameworkElement content;
        var extension = Path.GetExtension(item.FullPath).ToLowerInvariant();
        if (!item.IsDirectory && extension is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp")
        {
            var preview = new Image { Stretch = Stretch.Uniform, MaxHeight = 460 };
            var fallback = DialogText("Preview unavailable. Open this file in its default app.");
            fallback.Visibility = Visibility.Collapsed;
            preview.ImageFailed += (_, _) => { preview.Visibility = Visibility.Collapsed; fallback.Visibility = Visibility.Visible; };
            preview.Source = new BitmapImage(new Uri(item.FullPath)) { DecodePixelWidth = 1600 };
            content = new Grid { Children = { preview, fallback } };
        }
        else if (!item.IsDirectory && extension is ".txt" or ".md" or ".json" or ".xml" or ".cs" or ".js" or ".ts" or ".css" or ".html" or ".log")
        {
            string text;
            try
            {
                using var reader = new StreamReader(item.FullPath);
                var buffer = new char[120_000];
                var count = await reader.ReadBlockAsync(buffer);
                text = new string(buffer, 0, count);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { text = ex.Message; }
            content = new TextBlock
            {
                Text = text, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"), FontSize = 12, MinHeight = 180
            };
            AutomationProperties.SetName(content, "File preview");
        }
        else
        {
            var path = DialogText(item.FullPath);
            path.IsTextSelectionEnabled = true;
            content = new StackPanel
            {
                Spacing = 20,
                Children =
                {
                    new FontIcon { Glyph = item.IconGlyph, Style = (Style)Application.Current.Resources["PreviewIconStyle"] },
                    DialogText(item.IsDirectory ? "Folder" : "No preview for this file type", "SectionTitleTextStyle"), path
                }
            };
        }
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(DialogText($"{item.KindText} · {item.SizeText}", "MetadataTextStyle"));
        panel.Children.Add(content);
        var dialog = CreateDialog(item.Name, panel, item.IsDirectory ? null : "Open", "QuickLookDialog", 760);
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) await _viewModel.OpenAsync(item);
    }

    private ContentDialog CreateDialog(string title, FrameworkElement content, string? primaryText = null, string id = "AppDialog", double preferredWidth = 480)
    {
        var scroll = new ScrollViewer
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 4, 2)
        };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            Title = DialogText(title, "SectionTitleTextStyle"), Content = scroll,
            PrimaryButtonText = primaryText ?? string.Empty, CloseButtonText = primaryText is null ? "Close" : "Cancel",
            DefaultButton = primaryText is null ? ContentDialogButton.Close : ContentDialogButton.Primary
        };
        AutomationProperties.SetAutomationId(dialog, id);
        AutomationProperties.SetName(dialog, title);
        void Resize()
        {
            scroll.Width = Math.Max(180, Math.Min(preferredWidth, Root.ActualWidth - 88));
            scroll.MaxHeight = Math.Max(100, Root.ActualHeight - 220);
            dialog.Resources["ContentDialogMinWidth"] = Math.Min(320d, Root.ActualWidth - 32);
            dialog.Resources["ContentDialogMaxWidth"] = preferredWidth + 48;
        }
        SizeChangedEventHandler resized = (_, _) => Resize();
        dialog.Opened += (_, _) => { Resize(); Root.SizeChanged += resized; };
        dialog.Closed += (_, _) => Root.SizeChanged -= resized;
        Resize();
        return dialog;
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen) return ContentDialogResult.None;
        _dialogOpen = true;
        try { return await dialog.ShowAsync(); }
        finally { _dialogOpen = false; }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _feedbackTimer;
    private long _feedbackShownAt;

    // Messages are transient: errors stay for 8 s, information for 3 s, and navigating clears them.
    // A banner that never leaves the screen reads as a stuck app.
    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        InlineFeedback.Severity = severity;
        InlineFeedback.Title = title;
        InlineFeedback.Message = message;
        AutomationProperties.SetLiveSetting(InlineFeedback, severity == InfoBarSeverity.Error
            ? Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive
            : Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        InlineFeedback.IsOpen = true;
        _feedbackShownAt = Environment.TickCount64;
        _feedbackTimer ??= DispatcherQueue.CreateTimer();
        _feedbackTimer.Stop();
        _feedbackTimer.Interval = TimeSpan.FromSeconds(severity == InfoBarSeverity.Error ? 8 : 3);
        _feedbackTimer.IsRepeating = false;
        _feedbackTimer.Tick -= OnFeedbackTimerTick;
        _feedbackTimer.Tick += OnFeedbackTimerTick;
        _feedbackTimer.Start();
    }

    private void OnFeedbackTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        InlineFeedback.IsOpen = false;
    }

    private void ClearFeedback()
    {
        // The navigation that failed may itself report a path change; keep its message readable first.
        if (Environment.TickCount64 - _feedbackShownAt < 1500) return;
        _feedbackTimer?.Stop();
        if (InlineFeedback.IsOpen) InlineFeedback.IsOpen = false;
    }

    // Called by the application's crash handler: the shell keeps running and says what happened.
    internal void ReportUnexpectedError(Exception exception) => DispatcherQueue.TryEnqueue(() =>
        ShowFeedback(InfoBarSeverity.Error, "Something went wrong",
            "Glacier recovered from an unexpected error. Details were saved to the crash log. " + exception.Message));

    private void OnErrorOccurred(object? sender, string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _logger.LogWarning("Operation failed: {Message}", message);
            ShowFeedback(InfoBarSeverity.Error, "Couldn't complete that action", message);
        });
    }

    private async void OnAppearanceClicked(object sender, RoutedEventArgs e)
    {
        if (_dialogOpen) return;
        var settings = _viewModel.GetSettingsSnapshot();
        var opacity = new Slider
        {
            Header = "Glass opacity", Minimum = 5, Maximum = 100, StepFrequency = 1,
            Value = settings.SurfaceOpacity * 100, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(opacity, "SurfaceOpacitySlider");
        AutomationProperties.SetName(opacity, "Surface opacity percent");
        var valueText = DialogText($"{opacity.Value:0}%", "LabelTextStyle");
        opacity.ValueChanged += (_, args) => { valueText.Text = $"{args.NewValue:0}%"; ApplySurfaceAppearance(args.NewValue / 100); };
        var motion = new ToggleSwitch { Header = "Animate view changes", IsOn = settings.EnableAnimations };
        var reset = new Button { Content = "Restore original opacity" };
        reset.Click += (_, _) => opacity.Value = 100;
        var panel = new StackPanel
        {
            Spacing = 20,
            Children =
            {
                DialogText("Tune the glass in the sidebar and toolbar. Files and previews keep a solid, readable background."),
                opacity, valueText, DialogText("5% nearly clear · 100% original tint", "MetadataTextStyle"),
                motion, reset,
                DialogText("Glacier follows Windows settings for reduced motion, transparency and high contrast.", "MetadataTextStyle")
            }
        };
        var dialog = CreateDialog("Appearance", panel, "Save", "AppearanceDialog");
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
            await _viewModel.SaveAppearanceAsync(opacity.Value / 100, motion.IsOn);
        else ApplySurfaceAppearance(settings.SurfaceOpacity);
    }
}

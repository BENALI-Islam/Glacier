using Glacier.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Glacier.App;

public sealed partial class MainWindow
{
    private ListViewBase ActiveFileList => _viewModel.ViewMode switch
    {
        FileViewMode.Icons => IconGridView,
        FileViewMode.Columns => ColumnListView,
        FileViewMode.Gallery => GalleryListView,
        _ => FileListView
    };

    private async void OnNewTabClicked(object sender, RoutedEventArgs e) =>
        await _viewModel.NewTabAsync(string.IsNullOrEmpty(_viewModel.CurrentPath) ? null : _viewModel.CurrentPath);

    private async void OnOpenInNewTabClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.FirstSelected is { IsDirectory: true } folder) await _viewModel.NewTabAsync(folder.FullPath);
    }

    private async void OnCloseCurrentTabClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentTab is { } tab) await _viewModel.CloseTabAsync(tab);
    }

    private void OnSelectAllClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CanTransferFiles) ActiveFileList.SelectAll();
    }

    private async void OnDuplicateClicked(object sender, RoutedEventArgs e) => await _viewModel.DuplicateSelectionAsync();
    private async void OnMoveToClicked(object sender, RoutedEventArgs e) => await ChooseTransferDestinationAsync(move: true);
    private async void OnCopyToClicked(object sender, RoutedEventArgs e) => await ChooseTransferDestinationAsync(move: false);
    private async void OnMoveItemsHereClicked(object sender, RoutedEventArgs e) => await PasteAsync(forceMove: true);

    private async Task ChooseTransferDestinationAsync(bool move)
    {
        if (!_viewModel.CanEditSelection) return;
        var paths = _viewModel.SelectionPaths.ToArray();
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) await _viewModel.TransferAsync(paths, folder.Path, move);
    }

    private void OnFileOperationsClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentOperation is not null) _viewModel.IsOperationPanelOpen = true;
        else
        {
            InlineFeedback.Title = "File operations";
            InlineFeedback.Message = "No file operations in progress.";
            InlineFeedback.Severity = InfoBarSeverity.Informational;
            InlineFeedback.IsOpen = true;
        }
    }

    private void OnHideFileOperationsClicked(object sender, RoutedEventArgs e) => _viewModel.IsOperationPanelOpen = false;
    private void OnCancelFileOperationClicked(object sender, RoutedEventArgs e) => _viewModel.CancelFileOperation();
}

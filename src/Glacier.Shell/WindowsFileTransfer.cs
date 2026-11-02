using Glacier.Core.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using StorageFolder = Windows.Storage.StorageFolder;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace Glacier.Shell;

/// <summary>Windows storage-item packages shared by the clipboard and drag/drop.</summary>
public static class WindowsFileTransfer
{
    public static async Task SetItemsAsync(DataPackage package, IEnumerable<FsPath> paths)
        => package.SetStorageItems(await GetItemsAsync(paths), readOnly: false);

    public static void SetDeferredItems(DataPackage package, IReadOnlyList<FsPath> paths, Action<Exception> onError)
    {
        package.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                request.SetData(await GetItemsAsync(paths));
            }
            catch (Exception ex)
            {
                onError(ex);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private static async Task<IReadOnlyList<IStorageItem>> GetItemsAsync(IEnumerable<FsPath> paths)
    {
        var items = new List<IStorageItem>();
        foreach (var path in paths.Distinct())
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Value));
            var parent = Path.GetDirectoryName(fullPath);
            if (parent is null)
                items.Add(await StorageFolder.GetFolderFromPathAsync(fullPath));
            else
            {
                var folder = await StorageFolder.GetFolderFromPathAsync(parent);
                items.Add(await folder.GetItemAsync(Path.GetFileName(fullPath)));
            }
        }
        return items.AsReadOnly();
    }

    public static async Task<IReadOnlyList<FsPath>> ReadPathsAsync(DataPackageView package)
    {
        if (!package.Contains(StandardDataFormats.StorageItems))
            return [];
        var items = await package.GetStorageItemsAsync();
        if (items.Any(item => string.IsNullOrWhiteSpace(item.Path)))
            throw new IOException("This transfer contains a virtual item. Save it to a folder first.");
        return items.Select(item => new FsPath(item.Path)).Distinct().ToArray();
    }

    public static DataPackageOperation ChooseDropOperation(
        DataPackageOperation allowed,
        DragDropModifiers modifiers,
        IReadOnlyList<FsPath> sources,
        FsPath destination)
    {
        if (sources.Count == 0)
            return DataPackageOperation.None;
        var explicitCopy = (modifiers & (DragDropModifiers.Control | DragDropModifiers.Alt)) != 0;
        var explicitMove = (modifiers & DragDropModifiers.Shift) != 0;
        var sameVolume = sources.All(source => string.Equals(
            Path.GetPathRoot(source.Value), Path.GetPathRoot(destination.Value), StringComparison.OrdinalIgnoreCase));
        var preferred = explicitCopy ? DataPackageOperation.Copy
            : explicitMove || sameVolume ? DataPackageOperation.Move : DataPackageOperation.Copy;
        if ((allowed & preferred) != 0)
            return preferred;
        if (explicitCopy || explicitMove)
            return DataPackageOperation.None;
        return (allowed & DataPackageOperation.Copy) != 0 ? DataPackageOperation.Copy
            : (allowed & DataPackageOperation.Move) != 0 ? DataPackageOperation.Move : DataPackageOperation.None;
    }
}

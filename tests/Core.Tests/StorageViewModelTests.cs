using System.Collections.Specialized;
using Glacier.App.ViewModels;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Core.Tests;

public sealed class StorageViewModelTests
{
    private sealed class NoStorage : IStorageStatsService
    {
        public Task<IReadOnlyList<StorageVolume>> GetVolumesAsync(bool refresh = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StorageVolume>>([]);

        public Task<StorageFolder> ScanFolderAsync(string path, IProgress<StorageScanProgress>? progress = null,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static StorageVolume Volume(long images, long video) => new("Data", @"D:\", "NTFS", StorageVolumeKind.Local,
        1_000_000, 400_000,
        [new StorageCategory("Images", images, "#4AA7E8"), new StorageCategory("Video", video, "#A26BE0"),
            new StorageCategory("Unclassified", 100_000, "#5D72D9")]);

    [Fact]
    public void RefreshingTheNumbersUpdatesTheLegendInPlaceNeverEmptyingIt()
    {
        var model = new StorageVolumeViewModel(Volume(10_000, 20_000), new NoStorage());
        var actions = new List<NotifyCollectionChangedAction>();
        var smallest = int.MaxValue;
        model.Categories.CollectionChanged += (_, args) =>
        {
            actions.Add(args.Action);
            smallest = Math.Min(smallest, model.Categories.Count);
        };

        // Indexing refreshes the totals again and again; each refresh used to clear and refill the legend,
        // collapsing the page and sending the scroll position back to the top.
        for (var step = 1; step <= 20; step++) model.UpdateVolume(Volume(10_000 + step * 1_000, 20_000 + step * 2_000));

        Assert.NotEmpty(actions);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Remove, actions);
        Assert.Equal(3, smallest); // the list never shrank, so the page never collapsed
        Assert.Equal("Images", model.Categories[0].Name);
    }

    [Fact]
    public void ACategoryThatDisappearsIsRemovedWithoutRebuildingTheRest()
    {
        var model = new StorageVolumeViewModel(Volume(10_000, 20_000), new NoStorage());
        var removed = 0;
        model.Categories.CollectionChanged += (_, args) => { if (args.Action == NotifyCollectionChangedAction.Remove) removed++; };
        model.UpdateVolume(new StorageVolume("Data", @"D:\", "NTFS", StorageVolumeKind.Local, 1_000_000, 400_000,
            [new StorageCategory("Images", 10_000, "#4AA7E8")]));
        Assert.Single(model.Categories, item => item.Name == "Images");
        Assert.True(removed >= 1);
    }
}

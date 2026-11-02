using System.ComponentModel;

namespace Glacier.App;

// Shared only by presentation templates. Resizing artwork does not change the
// file collection, selection, navigation, or persisted application settings.
public sealed class IconPresentationState : INotifyPropertyChanged
{
    private double _size = 112;
    public double TileWidth => _size + 16;
    public double TileHeight => ArtworkHeight + 92;
    public double CellWidth => TileWidth + 8;
    public double CellHeight => TileHeight + 8;
    public double ArtworkWidth => _size * 0.72;
    public double ArtworkHeight => _size * 0.66;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetSize(double size)
    {
        size = Math.Clamp(size, 80, 144);
        if (Math.Abs(_size - size) < 0.01) return;
        _size = size;
        foreach (var name in new[] { nameof(TileWidth), nameof(TileHeight), nameof(CellWidth), nameof(CellHeight), nameof(ArtworkWidth), nameof(ArtworkHeight) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

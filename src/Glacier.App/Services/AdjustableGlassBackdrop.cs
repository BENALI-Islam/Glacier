using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Glacier.App.Services;

// The XAML backdrop lifecycle supplies activation, accessibility, and power fallback behavior.
internal sealed class AdjustableGlassBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;
    private double _opacity = 1;
    private bool _dark;

    public void Update(double opacity, bool dark)
    {
        _opacity = opacity;
        _dark = dark;
        Apply();
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        _controller = new DesktopAcrylicController();
        _controller.AddSystemBackdropTarget(target);
        _controller.SetSystemBackdropConfiguration(GetDefaultSystemBackdropConfiguration(target, xamlRoot));
        Apply();
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        _controller?.Dispose();
        _controller = null;
        base.OnTargetDisconnected(target);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        // The configuration registered on connection is updated by XAML. The
        // notification can arrive with a target that is no longer registered,
        // so neither query it again nor call the inherited implementation.
        Apply();
    }

    private void Apply()
    {
        if (_controller is null) return;
        _controller.TintColor = _dark ? Color.FromArgb(255, 33, 32, 34) : Color.FromArgb(255, 245, 243, 240);
        _controller.FallbackColor = _dark ? Color.FromArgb(255, 33, 32, 34) : Color.FromArgb(255, 245, 243, 240);
        _controller.TintOpacity = (float)(0.02 + 0.48 * _opacity);
        _controller.LuminosityOpacity = (float)(0.02 + 0.78 * _opacity);
    }
}

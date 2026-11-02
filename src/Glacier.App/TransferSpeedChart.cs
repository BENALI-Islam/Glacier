using System.ComponentModel;
using Glacier.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Glacier.App;

public sealed class TransferSpeedChart : Grid
{
    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(nameof(LineBrush),
        typeof(Brush), typeof(TransferSpeedChart), new PropertyMetadata(null, OnBrushChanged));
    public Brush? LineBrush { get => (Brush?)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }
    private readonly Canvas _canvas = new();
    private readonly Polygon _area = new() { Opacity = 0.14 };
    private readonly Polyline _curve = new() { StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
    private readonly Line[] _guides = [new(), new(), new()];
    private readonly DispatcherQueueTimer _timer;
    private FileOperationViewModel? _model;

    public TransferSpeedChart()
    {
        IsHitTestVisible = false;
        Children.Add(_canvas);
        foreach (var guide in _guides) { guide.Opacity = 0.12; guide.StrokeThickness = 1; _canvas.Children.Add(guide); }
        _canvas.Children.Add(_area);
        _canvas.Children.Add(_curve);
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += (_, _) => _model?.TickSpeed();
        DataContextChanged += (_, _) => Attach();
        Loaded += (_, _) => { Attach(); _timer.Start(); };
        Unloaded += (_, _) => { _timer.Stop(); Detach(); };
        SizeChanged += (_, _) => Draw();
    }

    private static void OnBrushChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var chart = (TransferSpeedChart)sender;
        chart._curve.Stroke = chart._area.Fill = chart.LineBrush;
        foreach (var guide in chart._guides) guide.Stroke = chart.LineBrush;
    }

    private void Attach()
    {
        Detach();
        _model = DataContext as FileOperationViewModel;
        if (_model is not null) _model.PropertyChanged += OnProgressChanged;
        Draw();
    }

    private void Detach()
    {
        if (_model is not null) _model.PropertyChanged -= OnProgressChanged;
        _model = null;
    }

    private void OnProgressChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(FileOperationViewModel.SpeedSamples)) Draw();
    }

    private void Draw()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        _canvas.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        for (var index = 0; index < _guides.Length; index++)
        {
            var guide = _guides[index];
            guide.X1 = 0; guide.X2 = width;
            guide.Y1 = guide.Y2 = 2 + index * (height - 4) / 2;
        }
        var points = new PointCollection();
        var samples = _model?.SpeedSamples;
        if (samples is { Count: > 0 })
        {
            var end = samples[^1].Seconds;
            var start = Math.Max(0, end - 60);
            var duration = Math.Max(0.001, Math.Min(60, end));
            var maximum = Math.Max(1, samples.Max(sample => sample.BytesPerSecond));
            if (samples.Count == 1) points.Add(new Point(0, height - 2));
            foreach (var sample in samples)
                points.Add(new Point(Math.Clamp((sample.Seconds - start) / duration, 0, 1) * width,
                    height - 2 - Math.Clamp(sample.BytesPerSecond / maximum, 0, 1) * (height - 4)));
        }
        _curve.Points = points;
        var area = new PointCollection();
        if (points.Count > 0)
        {
            area.Add(new Point(points[0].X, height));
            foreach (var point in points) area.Add(point);
            area.Add(new Point(points[^1].X, height));
        }
        _area.Points = area;
    }
}

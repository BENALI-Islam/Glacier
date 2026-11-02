using System.Numerics;
using Glacier.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Glacier.App;

public sealed partial class MainWindow
{
    private ListViewBase? _marqueeList;
    private Point _marqueeOrigin;
    private HashSet<object> _marqueeInitial = [];
    private uint _marqueePointer;

    private void InitializeFileSelection()
    {
        IconGridView.ContainerContentChanging += (_, args) =>
        {
            var visual = ElementCompositionPreview.GetElementVisual(args.ItemContainer);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            args.ItemContainer.Style = (Style)Application.Current.Resources[
                !args.InRecycleQueue && IconGridView.SelectedItems.Contains(args.Item) ? "SelectedIconItemStyle" : "IconItemStyle"];
        };
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSelectionPressed), true);
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnSelectionMoved), true);
        Root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnSelectionReleased), true);
        Root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnSelectionReleased), true);
        Root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnSelectionReleased), true);
    }

    private void OnSelectionPressed(object sender, PointerRoutedEventArgs e)
    {
        if (GetActiveFileList() is not { SelectionMode: ListViewSelectionMode.Extended } list ||
            !e.GetCurrentPoint(list).Properties.IsLeftButtonPressed ||
            FindDataContext<EntryViewModel>(e.OriginalSource as DependencyObject) is not null ||
            FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) is not null) return;
        var local = e.GetCurrentPoint(list).Position;
        if (local.X < 0 || local.Y < 0 || local.X > list.ActualWidth || local.Y > list.ActualHeight) return;
        _marqueeList = list;
        _marqueePointer = e.Pointer.PointerId;
        _marqueeOrigin = e.GetCurrentPoint(SelectionOverlay).Position;
        _marqueeInitial = IsKeyDown(VirtualKey.Control) ? list.SelectedItems.ToHashSet() : [];
        if (!IsKeyDown(VirtualKey.Control)) list.SelectedItems.Clear();
        if (!list.CapturePointer(e.Pointer)) { _marqueeList = null; return; }
        list.Focus(FocusState.Pointer);
        e.Handled = true;
    }

    private void OnSelectionMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_marqueeList is not { } list || e.Pointer.PointerId != _marqueePointer) return;
        var position = e.GetCurrentPoint(SelectionOverlay).Position;
        var bounds = list.TransformToVisual(SelectionOverlay).TransformBounds(new Rect(0, 0, list.ActualWidth, list.ActualHeight));
        position.X = Math.Clamp(position.X, bounds.Left, bounds.Right);
        position.Y = Math.Clamp(position.Y, bounds.Top, bounds.Bottom);
        var rectangle = new Rect(Math.Min(position.X, _marqueeOrigin.X), Math.Min(position.Y, _marqueeOrigin.Y),
            Math.Abs(position.X - _marqueeOrigin.X), Math.Abs(position.Y - _marqueeOrigin.Y));
        if (rectangle.Width < 3 && rectangle.Height < 3) return;
        Canvas.SetLeft(SelectionMarquee, rectangle.X);
        Canvas.SetTop(SelectionMarquee, rectangle.Y);
        SelectionMarquee.Width = rectangle.Width;
        SelectionMarquee.Height = rectangle.Height;
        SelectionMarquee.Visibility = Visibility.Visible;
        // Only realized containers participate; native scrolling and virtualization stay intact.
        foreach (var container in Descendants<SelectorItem>(list))
        {
            var item = list.ItemFromContainer(container);
            if (item is not EntryViewModel) continue;
            var itemBounds = container.TransformToVisual(SelectionOverlay)
                .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            var intersects = rectangle.Left < itemBounds.Right && rectangle.Right > itemBounds.Left &&
                rectangle.Top < itemBounds.Bottom && rectangle.Bottom > itemBounds.Top;
            var selected = intersects || _marqueeInitial.Contains(item);
            if (selected && !list.SelectedItems.Contains(item)) list.SelectedItems.Add(item);
            else if (!selected && list.SelectedItems.Contains(item)) list.SelectedItems.Remove(item);
        }
        e.Handled = true;
    }

    private void OnSelectionReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_marqueeList is not { } list || e.Pointer.PointerId != _marqueePointer) return;
        _marqueeList = null;
        SelectionMarquee.Visibility = Visibility.Collapsed;
        _marqueeInitial.Clear();
        list.ReleasePointerCapture(e.Pointer);
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        for (; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
            if (element is T result) return result;
        return null;
    }

    private void AnimateFileSelection(ListViewBase list, SelectionChangedEventArgs args)
    {
        foreach (var item in args.AddedItems.Cast<object>().Concat(args.RemovedItems.Cast<object>()))
        {
            if (list.ContainerFromItem(item) is not FrameworkElement container) continue;
            var selected = list.SelectedItems.Contains(item);
            if (ReferenceEquals(list, IconGridView) && container is GridViewItem card)
                card.Style = (Style)Application.Current.Resources[selected ? "SelectedIconItemStyle" : "IconItemStyle"];
            if (!_animations || !_uiSettings.AnimationsEnabled) continue;
            var visual = ElementCompositionPreview.GetElementVisual(container);
            visual.CenterPoint = new Vector3((float)container.ActualWidth / 2, (float)container.ActualHeight / 2, 0);
            var scale = visual.Compositor.CreateSpringVector3Animation();
            scale.FinalValue = new Vector3(selected && ReferenceEquals(list, IconGridView) ? 1.025f : 1);
            scale.DampingRatio = 0.88f;
            scale.Period = TimeSpan.FromMilliseconds(220);
            visual.StartAnimation("Scale", scale);
        }
    }
}

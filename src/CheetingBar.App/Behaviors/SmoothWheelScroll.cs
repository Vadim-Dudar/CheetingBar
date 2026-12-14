using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CheetingBar.App.Behaviors;

/// <summary>
/// Normalizes mouse-wheel scroll speed on WPF ScrollViewers to a comfortable, predictable
/// pixel step per standard 120-delta notch, preventing hyper-fast jumps in compact popups
/// (such as the OpenRouter model catalog ComboBox) and settings/prep windows.
/// Preserves inner scrolling for nested scrollable controls (e.g. multiline TextBoxes).
/// </summary>
public static class SmoothWheelScroll
{
    public static readonly DependencyProperty StepPixelsProperty =
        DependencyProperty.RegisterAttached(
            "StepPixels",
            typeof(double),
            typeof(SmoothWheelScroll),
            new PropertyMetadata(0.0, OnStepPixelsChanged));

    public static double GetStepPixels(DependencyObject obj) => (double)obj.GetValue(StepPixelsProperty);

    public static void SetStepPixels(DependencyObject obj, double value) => obj.SetValue(StepPixelsProperty, value);

    private static void OnStepPixelsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer scrollViewer)
        {
            return;
        }

        scrollViewer.PreviewMouseWheel -= OnPreviewMouseWheel;
        if (e.NewValue is double step && step > 0)
        {
            scrollViewer.PreviewMouseWheel += OnPreviewMouseWheel;
        }
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer || e.Delta == 0 || scrollViewer.ScrollableHeight <= 0)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && HasScrollableInnerAncestor(source, scrollViewer, e.Delta))
        {
            return;
        }

        double stepPixels = GetStepPixels(scrollViewer);
        if (stepPixels <= 0)
        {
            return;
        }

        double deltaPixels = -(e.Delta / 120.0) * stepPixels;
        double target = Math.Clamp(scrollViewer.VerticalOffset + deltaPixels, 0.0, scrollViewer.ScrollableHeight);
        scrollViewer.ScrollToVerticalOffset(target);
        e.Handled = true;
    }

    private static bool HasScrollableInnerAncestor(DependencyObject source, ScrollViewer outer, int wheelDelta)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, outer))
        {
            if (current is ScrollViewer inner && inner.ScrollableHeight > 0.5)
            {
                bool scrollingDown = wheelDelta < 0;
                if (scrollingDown && inner.VerticalOffset < inner.ScrollableHeight - 0.5)
                {
                    return true;
                }

                if (!scrollingDown && inner.VerticalOffset > 0.5)
                {
                    return true;
                }
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }
}

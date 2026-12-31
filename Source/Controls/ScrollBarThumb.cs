using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CDir.Controls;

public sealed class ScrollBarThumb : Thumb
{
    static ScrollBarThumb()
    {
        EventManager.RegisterClassHandler(typeof(ScrollBarThumb), DragDeltaEvent,
            new DragDeltaEventHandler(OnDragDelta));
    }

    private static void OnDragDelta(object Sender, DragDeltaEventArgs E)
    {
        var Thumb = (ScrollBarThumb)Sender;
        if (E.HorizontalChange == 0 || VisualTreeHelper.GetParent(Thumb) is not Track { Orientation: Orientation.Vertical })
            return;

        // Keep WPF's native drag and scrolling commands, but prevent its
        // perpendicular-distance check from resetting a vertical drag.
        E.Handled = true;
        Thumb.RaiseEvent(new DragDeltaEventArgs(0, E.VerticalChange) { RoutedEvent = DragDeltaEvent });
    }
}

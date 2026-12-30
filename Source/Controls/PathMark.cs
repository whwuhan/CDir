using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CDir.Services;

namespace CDir.Controls;

public sealed class PathMark : FrameworkElement
{
    public static readonly DependencyProperty PathProperty = DependencyProperty.Register(nameof(Path), typeof(string),
        typeof(PathMark), new FrameworkPropertyMetadata(null, (D, _) => ((PathMark)D).PathChanged()));
    public string? Path { get => (string?)GetValue(PathProperty); set => SetValue(PathProperty, value); }

    public static readonly DependencyProperty IncludeAncestorsProperty = DependencyProperty.Register(nameof(IncludeAncestors),
        typeof(bool), typeof(PathMark), new FrameworkPropertyMetadata(false, (D, _) => ((PathMark)D).PathChanged()));
    public bool IncludeAncestors { get => (bool)GetValue(IncludeAncestorsProperty); set => SetValue(IncludeAncestorsProperty, value); }

    public static readonly DependencyProperty SidebarViewportProperty = DependencyProperty.RegisterAttached(
        "SidebarViewport", typeof(ScrollViewer), typeof(PathMark),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits,
            (Element, _) => { if (Element is PathMark Mark) Mark.UpdateViewportTracking(); }));

    public static ScrollViewer? GetSidebarViewport(DependencyObject Element) =>
        (ScrollViewer?)Element.GetValue(SidebarViewportProperty);
    public static void SetSidebarViewport(DependencyObject Element, ScrollViewer? Value) =>
        Element.SetValue(SidebarViewportProperty, Value);

    static PathMark() => HorizontalAlignmentProperty.OverrideMetadata(typeof(PathMark),
        new FrameworkPropertyMetadata(HorizontalAlignment.Left));

    public PathMark()
    {
        Width = 12;
        Height = 12;

        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        Loaded += (_, _) => { PathMarks.Changed += Refresh; Refresh(); };
        Unloaded += (_, _) =>
        {
            PathMarks.Changed -= Refresh;
            StopViewportTracking();
        };
    }

    private int Revision;
    internal int MarkColor { get; private set; } = -1;

    private void PathChanged()
    {
        MarkColor = -1;
        UpdateViewportTracking();
        InvalidateVisual();
        Refresh();
    }

    private async void Refresh()
    {
        var Version = ++Revision;
        if (!IsLoaded || Path is not { Length: > 0 } Name) return;
        var Inherit = IncludeAncestors;
        var Result = PathMarks.IsLoadedAndEmpty ? -1 : await Task.Run(() => PathMarks.Get(Name, Inherit));
        if (Version != Revision || !IsLoaded) return;
        if (MarkColor == Result) return;
        MarkColor = Result;
        UpdateViewportTracking();
        InvalidateVisual();
    }

    private TranslateTransform? ViewportOffset;

    private void UpdateViewportTracking()
    {
        if (!IsLoaded || MarkColor < 0 || GetSidebarViewport(this) is null)
        {
            StopViewportTracking();
            return;
        }
        if (ViewportOffset is null)
        {
            ViewportOffset = new TranslateTransform();
            RenderTransform = ViewportOffset;
            LayoutUpdated += AlignToViewport;
        }
        AlignToViewport(this, EventArgs.Empty);
    }

    private void StopViewportTracking()
    {
        if (ViewportOffset is null) return;
        LayoutUpdated -= AlignToViewport;
        ViewportOffset = null;
        ClearValue(RenderTransformProperty);
    }

    private void AlignToViewport(object? Sender, EventArgs Args)
    {
        if (ViewportOffset is not { } Offset || VisualTreeHelper.GetParent(this) is not Canvas Row
            || GetSidebarViewport(this) is not { } Scroll
            || Scroll.Template?.FindName("PART_ScrollContentPresenter", Scroll) is not ScrollContentPresenter { ActualWidth: > 0 } Viewport
            || PresentationSource.FromVisual(Row) is not { } Source
            || !ReferenceEquals(Source, PresentationSource.FromVisual(Viewport))) return;

        // The tree can be wider than its scroll viewport. Move the dot in
        // render coordinates so the folder row keeps its original layout.
        var RowRight = Row.ActualWidth - Canvas.GetRight(this);
        var VisibleRight = Viewport.TranslatePoint(new Point(Viewport.ActualWidth, 0), Row).X;
        var X = VisibleRight - 2 - RowRight;
        if (Math.Abs(Offset.X - X) > .1) Offset.X = X;
    }

    protected override void OnRender(DrawingContext Context)
    {
        if (MarkColor >= 0)
        {
            const double Radius = 4.5;
            Context.DrawEllipse(PathMarks.Palette[MarkColor], null,
                new Point(HorizontalAlignment == HorizontalAlignment.Center ? RenderSize.Width / 2 : 4.5, RenderSize.Height / 2), Radius, Radius);
        }
    }
}

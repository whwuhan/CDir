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

    private const double DotRadius = 4.5;

    static PathMark() => HorizontalAlignmentProperty.OverrideMetadata(typeof(PathMark),
        new FrameworkPropertyMetadata(HorizontalAlignment.Left));

    public PathMark()
    {
        Width = 12;
        Height = 12;

        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            PathMarks.Changed += Refresh;
            UpdateViewportTracking();
            Refresh();
        };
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
        if (MarkColor >= 0)
        {
            MarkColor = -1;
            UpdateViewportTracking();
            InvalidateVisual();
        }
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

        // Pin the mark to the visible edge of the category when its contents are wider.
        var RowRight = Row.ActualWidth - Canvas.GetRight(this);
        var VisibleRight = Viewport.TranslatePoint(new Point(Viewport.ActualWidth, 0), Row).X;
        var SidebarHost = VisualTreeHelper.GetParent(Scroll);
        for (Visual? Parent = Row; Parent is not null && !ReferenceEquals(Parent, Viewport) && !ReferenceEquals(Parent, SidebarHost);
            Parent = VisualTreeHelper.GetParent(Parent) as Visual)
        {
            if (Parent is ScrollContentPresenter { ActualWidth: > 0 } Inner)
                VisibleRight = Math.Min(VisibleRight, Inner.TranslatePoint(new Point(Inner.ActualWidth, 0), Row).X);
            if (VisualTreeHelper.GetClip(Parent) is { Bounds.IsEmpty: false } Clip)
                VisibleRight = Math.Min(VisibleRight, Parent.TransformToVisual(Row).TransformBounds(Clip.Bounds).Right);
        }
        var X = VisibleRight - 2 - RowRight;
        if (Math.Abs(Offset.X - X) > .1) Offset.X = X;
    }

    protected override void OnRender(DrawingContext Context)
    {
        if (MarkColor >= 0)
        {
            Context.DrawEllipse(PathMarks.Palette[MarkColor], null,
                new Point(HorizontalAlignment == HorizontalAlignment.Center ? RenderSize.Width / 2 : DotRadius, RenderSize.Height / 2), DotRadius, DotRadius);
        }
    }
}

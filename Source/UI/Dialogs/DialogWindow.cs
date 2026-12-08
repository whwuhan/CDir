using System.Windows;
using System.Windows.Input;

namespace CDir.UI.Dialogs;

internal abstract class DialogWindow : Window
{
    private double AppliedUiZoom = 1;
    private (double MinWidth, double MinHeight, double MaxWidth, double MaxHeight)? OriginalUiBounds;
    private double UiBaseWidth;
    private double UiBaseHeight;
    private double LastZoomedWidth;
    private double LastZoomedHeight;

    protected DialogWindow()
    {
        this.SetResourceReference(FontWeightProperty, "UIFontWeight");
        this.SetResourceReference(BackgroundProperty, "SurfaceMiddle");
        this.Closed += (_, _) =>
        {
            if (this.Owner is CDir.UI.MainWindow Owner)
                Owner.Dispatcher.BeginInvoke(() => Owner.ActiveTab?.FocusMainFilePanel());
        };
    }

    protected override void OnSourceInitialized(EventArgs E)
    {
        if (MainWindow.GetUiZoomOwner(this) is { } Main) this.ApplyUiZoom(Main);
        base.OnSourceInitialized(E);
        WindowAppearance.UseSquareCorners(this);
    }

    internal void ApplyUiZoom(MainWindow Main)
    {
        if (this.Content is not FrameworkElement Root) return;
        Root.LayoutTransform = Main.UiZoomTransform;
        var Scale = Main.UiZoomTransform.ScaleX;
        if (Scale == this.AppliedUiZoom) return;
        if (this.OriginalUiBounds is null || !this.Width.Equals(this.LastZoomedWidth))
            this.UiBaseWidth = this.Width / this.AppliedUiZoom;
        if (this.OriginalUiBounds is null || !this.Height.Equals(this.LastZoomedHeight))
            this.UiBaseHeight = this.Height / this.AppliedUiZoom;
        var Bounds = this.OriginalUiBounds ??= (this.MinWidth, this.MinHeight, this.MaxWidth, this.MaxHeight);
        var WorkArea = SystemParameters.WorkArea;
        this.MaxWidth = Scale == 1 ? Bounds.MaxWidth : Math.Min(Bounds.MaxWidth * Scale, WorkArea.Width);
        this.MaxHeight = Scale == 1 ? Bounds.MaxHeight : Math.Min(Bounds.MaxHeight * Scale, WorkArea.Height);
        this.MinWidth = Math.Min(Bounds.MinWidth * Scale, this.MaxWidth);
        this.MinHeight = Math.Min(Bounds.MinHeight * Scale, this.MaxHeight);
        if (double.IsFinite(this.UiBaseWidth)) this.Width = Math.Clamp(this.UiBaseWidth * Scale, this.MinWidth, this.MaxWidth);
        if (double.IsFinite(this.UiBaseHeight)) this.Height = Math.Clamp(this.UiBaseHeight * Scale, this.MinHeight, this.MaxHeight);
        this.LastZoomedWidth = this.Width;
        this.LastZoomedHeight = this.Height;
        this.AppliedUiZoom = Scale;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs E)
    {
        if (MainWindow.GetUiZoomOwner(this) is { } Main && Main.HandleUiZoomKey(E.Key, E.KeyboardDevice.Modifiers, this))
        {
            E.Handled = true;
            return;
        }
        if (E.Key == Key.Escape)
        {
            E.Handled = true;
            this.Close();
            return;
        }
        base.OnPreviewKeyDown(E);
    }

}

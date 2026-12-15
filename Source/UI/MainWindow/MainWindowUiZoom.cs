using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using CDir.Localization;
using CDir.UI.Dialogs;

namespace CDir.UI;

public partial class MainWindow
{
    private const int DefaultUiZoom = 100;
    private const int UiZoomStep = 10;
    private const double SmallZoomRatio = .9;
    private DispatcherTimer? UiZoomFeedbackTimer;

    internal Border? UiZoomFeedback { get; private set; }
    internal Popup? UiZoomDialogPopup { get; private set; }
    internal double UiZoomPercent { get; private set; } = DefaultUiZoom;
    internal ScaleTransform UiZoomTransform { get; } = new();

    private void InitializeUiZoom(double Percent)
    {
        this.WindowContent.LayoutTransform = this.UiZoomTransform;
        this.TitleBar.SizeChanged += (_, _) => this.UpdateZoomedCaptionHeight();
        this.SetUiZoom(Percent);
    }

    private void SetUiZoom(double Percent)
    {
        var Scale = Percent / 100.0;
        if (Scale <= 0 || !double.IsFinite(Scale) || !double.IsFinite(1 / Scale) || this.UiZoomPercent == Percent) return;
        this.UiZoomPercent = Percent;
        this.UiZoomTransform.ScaleX = Scale;
        this.UiZoomTransform.ScaleY = Scale;
        this.UpdateZoomedCaptionHeight();
        foreach (var Dialog in Application.Current.Windows.OfType<DialogWindow>())
            if (GetUiZoomOwner(Dialog) == this) Dialog.ApplyUiZoom(this);
    }

    private void UpdateZoomedCaptionHeight()
    {
        if (this.TitleBar.ActualHeight > 0 && WindowChrome.GetWindowChrome(this) is { } Chrome)
            Chrome.CaptionHeight = this.TitleBar.ActualHeight * this.UiZoomTransform.ScaleY;
    }

    internal bool HandleUiZoomKey(Key Key, ModifierKeys Modifiers, Window? FeedbackOwner = null)
    {
        if (Modifiers != ModifierKeys.Control
            && (Modifiers != (ModifierKeys.Control | ModifierKeys.Shift) || Key is not (Key.OemPlus or Key.Add))) return false;
        var Current = this.UiZoomPercent;
        // Below the last positive ten-point step, continue with relative steps.
        var Zoom = Key switch
        {
            Key.D0 or Key.NumPad0 => DefaultUiZoom,
            Key.OemPlus or Key.Add => Current < UiZoomStep ? Math.Min(UiZoomStep, Current / SmallZoomRatio) : Current + UiZoomStep,
            Key.OemMinus or Key.Subtract => Current > UiZoomStep ? Current - UiZoomStep : Current * SmallZoomRatio,
            _ => 0
        };
        if (Zoom == 0) return false;
        this.SetUiZoom(Zoom);
        this.ShowUiZoomFeedback(FeedbackOwner ?? this);
        return true;
    }

    private void ShowUiZoomFeedback(Window Owner)
    {
        var Culture = LanguageService.Culture;
        var Text = this.UiZoomPercent.ToString(this.UiZoomPercent < .01 ? "G3" : "0.##", Culture)
            + Culture.NumberFormat.PercentSymbol;
        if (ReferenceEquals(Owner, this))
        {
            this.HideUiZoomDialogFeedback();
            // Keep the feedback in the unscaled host layout so it follows the
            // client area even while the window is maximizing or restoring.
            if (this.UiZoomFeedback is null)
            {
                this.UiZoomFeedback = this.CreateUiZoomFeedback();
                this.WindowSurface.Children.Add(this.UiZoomFeedback);
            }
            ((TextBlock)this.UiZoomFeedback.Child).Text = Text;
            this.UiZoomFeedback.Visibility = Visibility.Visible;
        }
        else
        {
            if (this.UiZoomFeedback is { } Feedback) Feedback.Visibility = Visibility.Collapsed;
            var Popup = this.UiZoomDialogPopup ??= new Popup
            {
                AllowsTransparency = true, StaysOpen = true, Focusable = false, IsHitTestVisible = false,
                Placement = PlacementMode.Center, Child = this.CreateUiZoomFeedback()
            };
            ((TextBlock)((Border)Popup.Child).Child).Text = Text;
            Popup.PlacementTarget = Owner;
            Popup.IsOpen = true;
        }
        if (this.UiZoomFeedbackTimer is null)
        {
            this.UiZoomFeedbackTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
            this.UiZoomFeedbackTimer.Tick += (_, _) => this.HideUiZoomFeedback();
        }
        this.UiZoomFeedbackTimer.Stop();
        this.UiZoomFeedbackTimer.Start();
    }

    private Border CreateUiZoomFeedback()
    {
        var Text = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetLiveSetting(Text, AutomationLiveSetting.Polite);
        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)this.FindResource("SurfaceInner"), BorderBrush = (Brush)this.FindResource("Line"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 8, 14, 8),
            IsHitTestVisible = false, Child = Text
        };
    }

    private void HideUiZoomFeedback()
    {
        this.UiZoomFeedbackTimer?.Stop();
        if (this.UiZoomFeedback is { } Feedback) Feedback.Visibility = Visibility.Collapsed;
        this.HideUiZoomDialogFeedback();
    }

    private void HideUiZoomDialogFeedback()
    {
        if (this.UiZoomDialogPopup is not { IsOpen: true } Popup) return;
        Popup.IsOpen = false;
        Popup.PlacementTarget = null;
    }

    internal static MainWindow? GetUiZoomOwner(DependencyObject? Element)
    {
        if (Element is null) return null;
        for (var Owner = Element as Window ?? Window.GetWindow(Element); Owner is not null; Owner = Owner.Owner)
            if (Owner is MainWindow Main) return Main;
        return null;
    }

    private static void ApplyPopupZoom(FrameworkElement Popup, UIElement? Target)
    {
        Popup.LayoutTransform = GetUiZoomOwner(Target)?.UiZoomTransform ?? Transform.Identity;
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CDir.Localization;
using CDir.Services;

namespace CDir.UI.Dialogs;

internal sealed class PairedIntegrationConfirmDialog : DialogWindow
{
    internal Button ConfirmButton { get; }
    internal Button CancelButton { get; }

    internal PairedIntegrationConfirmDialog(Window Owner, IReadOnlyList<PairedFileIntegration.Transfer> Files)
    {
        this.Owner = Owner;
        this.Title = LanguageService.Text("PairConfirmTitle");
        this.Width = 900;
        this.MinWidth = 440;
        this.MinHeight = 190;
        this.MaxWidth = SystemParameters.WorkArea.Width;
        this.MaxHeight = SystemParameters.WorkArea.Height;
        this.SizeToContent = SizeToContent.Height;
        this.ResizeMode = ResizeMode.CanResize;
        this.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.ShowInTaskbar = false;
        this.ShowActivated = !AppMain.SmokeTest;
        this.SetResourceReference(FontSizeProperty, "UIFontPreferences");
        var Layout = new Grid { Margin = new Thickness(20) };
        Layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Layout.RowDefinitions.Add(new RowDefinition());
        Layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Layout.Children.Add(new TextBlock { Text = LanguageService.Text("PairConfirmDetail"), TextWrapping = TextWrapping.Wrap });
        var Paths = new DataGrid
        {
            ItemsSource = Files, AutoGenerateColumns = false, IsReadOnly = true,
            HeadersVisibility = DataGridHeadersVisibility.Column, CanUserAddRows = false,
            CanUserReorderColumns = false, CanUserSortColumns = false, CanUserResizeRows = false, CanUserResizeColumns = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Min(260, SystemParameters.WorkArea.Height / 3), Margin = new Thickness(0, 10, 0, 10)
        };
        Paths.SetResourceReference(DataGrid.BackgroundProperty, "SurfaceInner");
        Paths.SetResourceReference(DataGrid.BorderBrushProperty, "Line");
        Paths.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Line");
        Paths.SetResourceReference(DataGrid.VerticalGridLinesBrushProperty, "Line");
        Paths.Columns.Add(new PathColumn("PairSourcePath", nameof(PairedFileIntegration.Transfer.Source)));
        var ArrowStyle = new Style(typeof(TextBlock));
        ArrowStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
        ArrowStyle.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        Paths.Columns.Add(new DataGridTextColumn
        {
            Binding = new Binding { Source = "=>" }, Width = 40, ElementStyle = ArrowStyle
        });
        Paths.Columns.Add(new PathColumn("PairDestinationPath", nameof(PairedFileIntegration.Transfer.Target)));
        Grid.SetRow(Paths, 1);
        Layout.Children.Add(Paths);
        this.ConfirmButton = new Button { Content = LanguageService.Text("PairIntegrate"), Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
        this.CancelButton = new Button { Content = LanguageService.Text("PairCancel"), IsDefault = true, IsCancel = true, Padding = new Thickness(10, 5, 10, 5) };
        this.ConfirmButton.Click += (_, _) => this.DialogResult = true;
        this.CancelButton.Click += (_, _) => this.DialogResult = false;
        var Buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Buttons.Children.Add(this.ConfirmButton);
        Buttons.Children.Add(this.CancelButton);
        Grid.SetRow(Buttons, 2);
        Layout.Children.Add(Buttons);
        this.Content = Layout;
        this.ContentRendered += (_, _) =>
        {
            if (this.SizeToContent == SizeToContent.Height)
            {
                this.Height = this.ActualHeight;
                this.SizeToContent = SizeToContent.Manual;
            }
            Paths.ClearValue(MaxHeightProperty);
        };
    }

    private sealed class PathColumn : DataGridTextColumn
    {
        internal PathColumn(string HeaderKey, string PropertyName)
        {
            this.Header = LanguageService.Text(HeaderKey);
            this.Binding = new Binding(PropertyName);
            this.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
            var PathStyle = new Style(typeof(TextBlock));
            PathStyle.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(8, 4, 8, 4)));
            PathStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
            this.ElementStyle = PathStyle;
        }

        protected override FrameworkElement GenerateElement(DataGridCell Cell, object Item) => new PathScrollViewer
        {
            Content = base.GenerateElement(Cell, Item), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, PanningMode = PanningMode.HorizontalOnly
        };
    }

    private sealed class PathScrollViewer : ScrollViewer
    {
        // Let the table scroll vertically when the pointer is over a path.
        protected override void OnMouseWheel(MouseWheelEventArgs E) { }
    }
}

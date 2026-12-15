using System.Windows;
using System.Windows.Controls;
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
        this.Width = 560;
        this.MaxWidth = SystemParameters.WorkArea.Width;
        this.SizeToContent = SizeToContent.Height;
        this.ResizeMode = ResizeMode.NoResize;
        this.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.ShowInTaskbar = false;
        this.ShowActivated = !AppMain.SmokeTest;
        this.SetResourceReference(FontSizeProperty, "UIFontPreferences");
        var Layout = new StackPanel { Margin = new Thickness(20) };
        Layout.Children.Add(new TextBlock { Text = LanguageService.Text("PairConfirmDetail"), TextWrapping = TextWrapping.Wrap });
        Layout.Children.Add(new TextBox
        {
            Text = string.Join(Environment.NewLine + Environment.NewLine,
                Files.Select(File => File.Source + Environment.NewLine + "↓" + Environment.NewLine + File.Target)),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Min(260, SystemParameters.WorkArea.Height / 3), Margin = new Thickness(0, 10, 0, 10)
        });
        this.ConfirmButton = new Button { Content = LanguageService.Text("PairIntegrate"), Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
        this.CancelButton = new Button { Content = LanguageService.Text("PairCancel"), IsDefault = true, IsCancel = true, Padding = new Thickness(10, 5, 10, 5) };
        this.ConfirmButton.Click += (_, _) => this.DialogResult = true;
        this.CancelButton.Click += (_, _) => this.DialogResult = false;
        var Buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Buttons.Children.Add(this.ConfirmButton);
        Buttons.Children.Add(this.CancelButton);
        Layout.Children.Add(Buttons);
        this.Content = Layout;
    }
}

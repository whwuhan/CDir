using System.Windows;
using System.Windows.Controls;
using CDir.Localization;
using CDir.Services;

namespace CDir.UI.Dialogs;

internal sealed class PairedFileConflictDialog : DialogWindow
{
    internal Button ForceButton { get; }
    internal Button CancelButton { get; }

    internal PairedFileConflictDialog(Window Owner, IReadOnlyList<PairedFileIntegration.Transfer> Conflicts, bool CanForce)
    {
        this.Owner = Owner;
        this.ShowActivated = !AppMain.SmokeTest;
        this.ShowInTaskbar = false;
        this.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.ResizeMode = ResizeMode.NoResize;
        this.SizeToContent = SizeToContent.Height;
        this.Width = 560;
        this.MaxWidth = SystemParameters.WorkArea.Width;
        this.MaxHeight = SystemParameters.WorkArea.Height;
        this.Title = LanguageService.Text("PairConflictTitle");
        this.SetResourceReference(FontSizeProperty, "UIFontPreferences");
        var Panel = new StackPanel { Margin = new Thickness(20) };
        Panel.Children.Add(new TextBlock
        {
            Text = LanguageService.Text(CanForce ? "PairConflictDetail" : "PairConflictNotice"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        Panel.Children.Add(new TextBox
        {
            Text = string.Join(Environment.NewLine + Environment.NewLine,
                Conflicts.Select(File => File.Source + Environment.NewLine + "↓" + Environment.NewLine + File.Target)),
            TextWrapping = TextWrapping.Wrap, IsReadOnly = true, MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        var Actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        this.ForceButton = new Button
        {
            Content = LanguageService.Text("PairForce"), Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0),
            Visibility = CanForce ? Visibility.Visible : Visibility.Collapsed
        };
        this.ForceButton.Click += (_, _) => { if (CanForce) this.DialogResult = true; };
        this.CancelButton = new Button
        {
            Content = LanguageService.Text("PairCancel"), Padding = new Thickness(12, 5, 12, 5), IsCancel = true, IsDefault = true
        };
        this.CancelButton.Click += (_, _) => this.DialogResult = false;
        Actions.Children.Add(this.ForceButton);
        Actions.Children.Add(this.CancelButton);
        Panel.Children.Add(Actions);
        this.Content = new ScrollViewer { Content = Panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}

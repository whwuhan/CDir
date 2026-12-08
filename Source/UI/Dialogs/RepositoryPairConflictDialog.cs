using System.Windows;
using System.Windows.Controls;
using CDir.Localization;
using CDir.Models;

namespace CDir.UI.Dialogs;

internal sealed class RepositoryPairConflictDialog : DialogWindow
{
    internal Button CloseButton { get; }

    internal RepositoryPairConflictDialog(Window Owner, IReadOnlyList<RepositoryPair> Conflicts)
    {
        this.Owner = Owner;
        this.Title = LanguageService.Text("RepositoryPairsCategory");
        this.Width = 510;
        this.MaxWidth = SystemParameters.WorkArea.Width;
        this.ResizeMode = ResizeMode.NoResize;
        this.SizeToContent = SizeToContent.Height;
        this.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.ShowActivated = !AppMain.SmokeTest;
        this.ShowInTaskbar = false;
        this.SetResourceReference(FontSizeProperty, "UIFontPreferences");
        var Layout = new StackPanel { Margin = new Thickness(20) };
        Layout.Children.Add(new TextBlock { Text = LanguageService.Text("PairDuplicate"), TextWrapping = TextWrapping.Wrap });
        Layout.Children.Add(new TextBox
        {
            Text = string.Join(Environment.NewLine + Environment.NewLine,
                Conflicts.Select(Pair => Pair.First + Environment.NewLine + "↔ " + Pair.Second)),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Min(220, SystemParameters.WorkArea.Height / 3), Margin = new Thickness(0, 10, 0, 10)
        });
        this.CloseButton = new Button
        {
            Content = LanguageService.Text("Close"), IsDefault = true, IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 80, Padding = new Thickness(10, 5, 10, 5)
        };
        this.CloseButton.Click += (_, _) => this.DialogResult = false;
        Layout.Children.Add(this.CloseButton);
        this.Content = Layout;
    }
}

using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CDir.Localization;
using CDir.Models;
using CDir.UI.Dialogs;
using Microsoft.Win32;

namespace CDir.UI;

internal sealed partial class PreferencesWindow
{
    internal ListBoxItem RepositoryPairsCategory { get; } = new() { Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 4, 0, 0) };
    internal ListBox RepositoryPairList { get; } = new() { MinHeight = 83, MaxHeight = 210 };
    internal TextBox FirstPairFolder { get; } = new();
    internal TextBox SecondPairFolder { get; } = new();
    internal Button SaveRepositoryPair { get; } = new();
    internal Button NewRepositoryPair { get; } = new();
    internal Button RemoveRepositoryPair { get; } = new();
    private readonly TextBlock RepositoryPairMessage = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private List<RepositoryPair> ConfiguredPairs = [];

    private FrameworkElement BuildRepositoryPairs(IReadOnlyList<RepositoryPair> Pairs, Func<IReadOnlyList<RepositoryPair>, bool> Save)
    {
        this.RepositoryPairsCategory.SetResourceReference(ContentControl.ContentProperty, "TextRepositoryPairsCategory");
        this.RepositoryPairList.SetResourceReference(AutomationProperties.NameProperty, "TextRepositoryPairsCategory");
        ScrollViewer.SetHorizontalScrollBarVisibility(this.RepositoryPairList, ScrollBarVisibility.Auto);
        var Panel = new StackPanel();
        var Hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        Hint.SetResourceReference(TextBlock.TextProperty, "TextPairSettingsHint");
        Panel.Children.Add(Hint);
        Panel.Children.Add(this.RepositoryPairList);
        Panel.Children.Add(FolderField("PairFirstFolder", this.FirstPairFolder));
        Panel.Children.Add(FolderField("PairSecondFolder", this.SecondPairFolder));
        var Actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (Button, Key) in new[] { (this.SaveRepositoryPair, "PairSave"), (this.NewRepositoryPair, "PairNew"), (this.RemoveRepositoryPair, "PairRemove") })
        {
            Button.SetResourceReference(ContentControl.ContentProperty, "Text" + Key);
            Button.Margin = new Thickness(0, 0, 8, 0);
            Button.Padding = new Thickness(9, 4, 9, 4);
            Actions.Children.Add(Button);
        }
        Panel.Children.Add(Actions);
        Panel.Children.Add(this.RepositoryPairMessage);
        this.RepositoryPairList.SelectionChanged += (_, _) => this.ShowSelectedPair();
        this.NewRepositoryPair.Click += (_, _) =>
        {
            this.RepositoryPairList.SelectedIndex = -1;
            this.ShowSelectedPair();
            this.FirstPairFolder.Focus();
        };
        this.RemoveRepositoryPair.Click += (_, _) =>
        {
            var Index = this.RepositoryPairList.SelectedIndex;
            if (Index < 0) return;
            var Remaining = this.ConfiguredPairs.ToList();
            Remaining.RemoveAt(Index);
            if (Save(Remaining)) this.SetRepositoryPairs(Remaining);
            else this.RepositoryPairMessage.Text = LanguageService.Text("SettingsSaveError");
        };
        this.SaveRepositoryPair.Click += (_, _) =>
        {
            var Index = this.RepositoryPairList.SelectedIndex;
            RepositoryPair Pair;
            try { Pair = new(RepositoryPair.NormalizeFolder(this.FirstPairFolder.Text.Trim()), RepositoryPair.NormalizeFolder(this.SecondPairFolder.Text.Trim())); }
            catch (Exception Error) when (Error is ArgumentException or IOException or NotSupportedException)
            {
                this.RepositoryPairMessage.Text = LanguageService.Text("PairInvalidFolders");
                return;
            }
            if (!Pair.IsSeparate || !Directory.Exists(Pair.First) || !Directory.Exists(Pair.Second)
                || AppMain.SmokeTest && (!AppMain.IsInsideSmokeScope(Pair.First) || !AppMain.IsInsideSmokeScope(Pair.Second)))
            {
                this.RepositoryPairMessage.Text = LanguageService.Text("PairInvalidFolders");
                return;
            }
            var Conflicts = this.ConfiguredPairs.Where((_, Position) => Position != Index)
                .Where(Other => Same(Pair.First, Other.First) || Same(Pair.First, Other.Second)
                    || Same(Pair.Second, Other.First) || Same(Pair.Second, Other.Second)).ToArray();
            if (Conflicts.Length > 0)
            {
                new RepositoryPairConflictDialog(this, Conflicts).ShowDialog();
                return;
            }
            var Updated = this.ConfiguredPairs.ToList();
            if (Index < 0) { Index = Updated.Count; Updated.Add(Pair); }
            else Updated[Index] = Pair;
            if (Save(Updated)) this.SetRepositoryPairs(Updated, Index);
            else this.RepositoryPairMessage.Text = LanguageService.Text("SettingsSaveError");
        };
        this.SetRepositoryPairs(Pairs);
        return Panel;
    }

    private StackPanel FolderField(string Key, TextBox Editor)
    {
        var Panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var Title = new Label { Target = Editor, Padding = new Thickness(0, 0, 0, 4) };
        Title.SetResourceReference(ContentControl.ContentProperty, "Text" + Key);
        Panel.Children.Add(Title);
        var Row = new DockPanel();
        var Browse = new Button { Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(9, 4, 9, 4) };
        Browse.SetResourceReference(ContentControl.ContentProperty, "TextPairBrowse");
        Browse.Click += (_, _) =>
        {
            var Picker = new OpenFolderDialog { Title = LanguageService.Text(Key) };
            if (Directory.Exists(Editor.Text)) Picker.InitialDirectory = Editor.Text;
            if (Picker.ShowDialog(this) == true) Editor.Text = Picker.FolderName;
        };
        DockPanel.SetDock(Browse, Dock.Right);
        Row.Children.Add(Browse);
        Row.Children.Add(Editor);
        Panel.Children.Add(Row);
        return Panel;
    }

    private static bool Same(string Left, string Right) => string.Equals(Left, Right, StringComparison.OrdinalIgnoreCase);

    private void SetRepositoryPairs(IReadOnlyList<RepositoryPair> Pairs, int Selected = -1)
    {
        this.ConfiguredPairs = Pairs.ToList();
        this.RepositoryPairList.ItemsSource = this.ConfiguredPairs.Select(Pair => Pair.First + "  ↔  " + Pair.Second).ToArray();
        this.RepositoryPairList.SelectedIndex = Selected;
        this.ShowSelectedPair();
    }

    private void ShowSelectedPair()
    {
        var Index = this.RepositoryPairList.SelectedIndex;
        this.FirstPairFolder.Text = Index >= 0 ? this.ConfiguredPairs[Index].First : "";
        this.SecondPairFolder.Text = Index >= 0 ? this.ConfiguredPairs[Index].Second : "";
        this.RemoveRepositoryPair.IsEnabled = Index >= 0;
        this.RepositoryPairMessage.Text = "";
    }
}

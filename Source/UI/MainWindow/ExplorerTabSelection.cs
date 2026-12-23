using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private CDir.Models.FileEntry? FileSelectionAnchor;

    private void RestoreFileSelection(IEnumerable<string> Paths, bool Reveal)
    {
        var Requested = Paths as IReadOnlyList<string> ?? Paths.ToArray();
        var Visible = this.FileGrid.Items;
        if (!this.Searching && Visible.Count > 1 && Requested.Count >= Visible.Count)
        {
            var RequestedPaths = Requested.Select(Path.TrimEndingDirectorySeparator).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Visible.Cast<FileEntry>().All(Entry => RequestedPaths.Contains(Path.TrimEndingDirectorySeparator(Entry.FullPath))))
            {
                // A saved Ctrl+A can contain thousands of paths. Let WPF select
                // the complete view in one transaction and reveal at most one row.
                this.SelectPath(Requested[0], Append: true, Reveal: false);
                this.FileGrid.SelectAll();
                if (Reveal) this.SelectPath(Requested[^1], Append: true);
                return;
            }
        }
        foreach (var ItemPath in Requested) this.SelectPath(ItemPath, Append: true, Reveal: Reveal);
    }

    private void SelectFileByClick(CDir.Models.FileEntry Entry, ModifierKeys Modifiers)
    {
        var Items = this.FileGrid.Items.Cast<CDir.Models.FileEntry>().ToList();
        var Index = Items.IndexOf(Entry);
        if (Index < 0) return;
        var Control = Modifiers.HasFlag(ModifierKeys.Control);
        if (Modifiers.HasFlag(ModifierKeys.Shift))
        {
            var Anchor = Items.IndexOf(this.FileSelectionAnchor ?? this.FileGrid.SelectedItem as CDir.Models.FileEntry ?? Entry);
            if (Anchor < 0) Anchor = Index;
            if (!Control) this.FileGrid.SelectedItems.Clear();
            for (var I = Math.Min(Anchor, Index); I <= Math.Max(Anchor, Index); I++)
                if (!this.FileGrid.SelectedItems.Contains(Items[I])) this.FileGrid.SelectedItems.Add(Items[I]);
            this.FileSelectionAnchor = Items[Anchor];
        }
        else
        {
            if (Control && this.FileGrid.SelectedItems.Contains(Entry)) this.FileGrid.SelectedItems.Remove(Entry);
            else
            {
                if (!Control) this.FileGrid.SelectedItems.Clear();
                if (!this.FileGrid.SelectedItems.Contains(Entry)) this.FileGrid.SelectedItems.Add(Entry);
            }
            this.FileSelectionAnchor = Entry;
        }
        this.FileGrid.CurrentItem = Entry;
    }

    private void ClearFileSelection()
    {
        this.EndMarqueeSelection();
        this.MainPanelDragCandidate = null;
        this.MainPanelDeferredSelection = null;
        this.FileSelectionAnchor = null;
        this.PendingSearchSelection.Clear();
        this.FileGrid.SelectedItems.Clear();
    }

    private void ClearSelectionOnBlankMouseDown(MouseButtonEventArgs E)
    {
        if (E.Handled || E.ChangedButton != MouseButton.Left || this.FileGrid.SelectedItems.Count == 0) return;
        // Let the grid snapshot the selection before a blank press clears it, so Esc can restore it.
        if (this.CanStartMarqueeSelection(E.OriginalSource as DependencyObject, E.GetPosition(this.ActiveFileControl), Keyboard.Modifiers, E.ClickCount)) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0
            && this.IsFileInput(E.OriginalSource as DependencyObject)) return;
        for (var Source = E.OriginalSource as DependencyObject; Source is not null;)
        {
            // Preserve selection while operating on items, editing fields, scrolling,
            // resizing panels, or using actions that consume the current selection.
            if (Source is ButtonBase or TextBoxBase or PasswordBox or ComboBox or MenuItem
                or DataGridRow or DataGridColumnHeader or TreeViewItem or ListBoxItem or ScrollBar or Thumb
                || ReferenceEquals(Source, this.AddressBar) || ReferenceEquals(Source, this.SearchContainer)
                || ReferenceEquals(Source, this.TerminalPanel)) return;
            Source = Source is FrameworkContentElement Content ? Content.Parent : VisualTreeHelper.GetParent(Source);
        }
        this.ClearFileSelection();
    }
}

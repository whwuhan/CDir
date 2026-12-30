using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CDir.UI;

public partial class WorkspacePaneView : UserControl
{
    public ObservableCollection<MainWindow.TabHeader> VisibleHeaders { get; } = [];
    public ObservableCollection<MainWindow.TabHeader> PinnedHeaders { get; } = [];
    public static readonly DependencyProperty IsActivePaneProperty =
        DependencyProperty.Register(nameof(IsActivePane), typeof(bool), typeof(WorkspacePaneView));
    public bool IsActivePane
    {
        get => (bool)this.GetValue(IsActivePaneProperty);
        internal set => this.SetValue(IsActivePaneProperty, value);
    }
    internal MainWindow Host = null!;
    internal ExplorerTab? Selected;
    internal ExplorerTab? Presented;
    internal bool? ShowSidebar;

    public WorkspacePaneView() => InitializeComponent();

    internal void MountTab(ExplorerTab Page)
    {
        if (this.Host.ShareSidebarVisibilityInPane)
        {
            this.ShowSidebar ??= Page.SidebarShown;
            Page.SetSidebarVisibility(this.ShowSidebar.Value);
        }
        this.TabPages.Children.Add(Page);
    }

    private void TabBarPreviewMouseDown(object Sender, MouseButtonEventArgs E)
    { this.Host.ActivatePane(this); this.Host.TabBarPreviewMouseDown(Sender, E); }
    private void NewTabClick(object Sender, RoutedEventArgs E)
    { this.Host.ActivatePane(this); this.Host.AddTab(); }
    private void TabRowDragOver(object Sender, DragEventArgs E)
    { this.Host.ActivatePane(this); this.Host.TabRowDragOver(Sender, E); }
    private void TabRowDrop(object Sender, DragEventArgs E)
    { this.Host.ActivatePane(this); this.Host.TabRowDrop(Sender, E); }
    private void TabRowDragLeave(object Sender, DragEventArgs E) => this.Host.TabRowDragLeave(Sender, E);
}

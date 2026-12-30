using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Localization;
using CDir.UI.Dialogs;
using CDir.Services;

namespace CDir.UI;

public partial class MainWindow : Window
{
    static MainWindow()
    {
        EventManager.RegisterClassHandler(typeof(ContextMenu), Keyboard.PreviewKeyDownEvent,
            new KeyEventHandler((Sender, E) =>
            {
                if (Sender is not ContextMenu { PlacementTarget: { } Target } Menu) return;
                var TargetWindow = Window.GetWindow(Target);
                var Owner = GetUiZoomOwner(TargetWindow);
                if (Owner is null) return;
                if (Owner.HandleUiZoomKey(E.Key, E.KeyboardDevice.Modifiers, TargetWindow))
                {
                    E.Handled = true;
                    return;
                }
                if (TargetWindow is not MainWindow) return;
                if (E.Key == Key.A && E.KeyboardDevice.Modifiers == ModifierKeys.Control)
                {
                    Menu.IsOpen = false;
                    E.Handled = true;
                    Owner.Dispatcher.BeginInvoke(() => Owner.ActiveTab?.SelectAllVisibleFiles());
                    return;
                }
                if (E.Key != Key.Escape) return;
                Menu.IsOpen = false;
                E.Handled = true;
                Owner.Dispatcher.BeginInvoke(() => Owner.ActiveTab?.FocusMainFilePanel());
            }), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((Sender, _) => ApplyPopupZoom((ContextMenu)Sender, ((ContextMenu)Sender).PlacementTarget)));
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.ToolTip), System.Windows.Controls.ToolTip.OpenedEvent,
            new RoutedEventHandler((Sender, _) =>
            {
                var Tip = (System.Windows.Controls.ToolTip)Sender;
                ApplyPopupZoom(Tip, Tip.PlacementTarget);
            }));
    }
    // Header items must be data objects so the ItemsControl never reparents the workspace controls.
    public sealed record TabHeader(ExplorerTab Page)
    {
        public bool IsDropPreview => false;
    }

    public ObservableCollection<ExplorerTab> Tabs { get; } = [];
    public ObservableCollection<TabHeader> Headers { get; } = [];
    private bool SeparatePinnedTabs;
    private bool ClosingTabBatch;
    internal ExplorerTab? ActiveTab { get; private set; }
    internal TrayIconService? TrayIcon { get; private set; }
    private bool ExitRequested;
    private WindowState StateBeforeTray;
    private WindowWorkArea? WorkAreaBounds;
    private readonly Dictionary<string, (long Started, Func<string, DriveUsage?> Reader, Task<DriveUsage?> Read)> DriveUsageReads = new(StringComparer.OrdinalIgnoreCase);

    internal Task<DriveUsage?> ReadDriveUsageAsync(string Root, Func<string, DriveUsage?> Reader, bool Force)
    {
        if (this.DriveUsageReads.TryGetValue(Root, out var Previous) && Previous.Reader == Reader
            && (!Previous.Read.IsCompleted || !Force && Environment.TickCount64 - Previous.Started < 30000)) return Previous.Read;
        var Read = Task.Run(() => Reader(Root));
        this.DriveUsageReads[Root] = (Environment.TickCount64, Reader, Read);
        return Read;
    }

    public MainWindow() : this(null, RestoreWorkspace: true) { }

    internal MainWindow(string? LayoutSettingsFile, bool RestoreWorkspace = false, CDir.Models.WorkspaceState? InitialWorkspace = null,
        MainWindow? DragSource = null, bool IncomingTab = false)
    {
        this.TrackInstances = LayoutSettingsFile is null && !AppMain.SmokeTest && AppMain.ScreenshotPath is null;
        this.TabWindowDragActive = DragSource is not null;
        // A dragged window only needs its chrome. Its page already exists in the
        // source window, and workspace I/O can wait until the drop is settled.
        var Workspace = DragSource is null ? this.InitializeWorkspace(LayoutSettingsFile, RestoreWorkspace, InitialWorkspace) : null;
        var InitialState = Workspace?.Tabs[Math.Clamp(Workspace.ActiveTab, 0, Workspace.Tabs.Count - 1)];
        var Initial = DragSource is null ? new ExplorerTab(this, LayoutSettingsFile,
            RunStartupChecks: LayoutSettingsFile is null, InitialWorkspace: InitialState) : null;
        if (InitialState is not null && Initial is not null)
        {
            this.RestoreLegacyFolderGrouping(InitialState);
            foreach (var Tab in Workspace!.Tabs)
                this.RestoreLegacyFolderGrouping(Tab);
            Initial.SetTabAlias(InitialState.Alias ?? "");
            Initial.SetTabPinned(InitialState.IsPinned);
        }
        InitializeComponent();
        this.InitializeUiZoom(DragSource?.UiZoomPercent ?? Workspace?.UiZoomPercent ?? DefaultUiZoom);
        this.SetActivePane(this.CreatePane());
        this.LayoutRoot = new PaneNode { Pane = this.ActivePane };
        this.WorkspaceSurface.Children.Add(this.ActivePane);
        this.InitializePaneDropRouting();
        var Version = typeof(MainWindow).Assembly.GetName().Version!;
        this.TitleVersion.Text = $"v{Version.Major}.{Version.Minor}.{Version.Build}";
        MinWidth = Math.Min(MinWidth, SystemParameters.WorkArea.Width);
        MinHeight = Math.Min(MinHeight, SystemParameters.WorkArea.Height);
        var Settings = (Initial ?? DragSource!.ActiveTab!).PageSettings;
        this.ShareSidebarVisibilityInPane = DragSource?.ShareSidebarVisibilityInPane ?? Settings.ShareSidebarVisibilityInPane;
        var SavedWidth = DragSource?.Width ?? Workspace?.Width ?? Settings.Width;
        var SavedHeight = DragSource?.Height ?? Workspace?.Height ?? Settings.Height;
        this.Width = Math.Clamp(double.IsFinite(SavedWidth) ? SavedWidth : 1280, MinWidth, SystemParameters.WorkArea.Width);
        this.Height = Math.Clamp(double.IsFinite(SavedHeight) ? SavedHeight : 820, MinHeight, SystemParameters.WorkArea.Height);
        if (Workspace is not null && double.IsFinite(Workspace.Left) && double.IsFinite(Workspace.Top))
        {
            this.WindowStartupLocation = WindowStartupLocation.Manual;
            this.Left = Math.Clamp(Workspace.Left, SystemParameters.VirtualScreenLeft - this.Width + 64,
                SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 64);
            this.Top = Math.Clamp(Workspace.Top, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 32);
        }
        if (DragSource is null && (Workspace?.Maximized ?? Settings.Maximized)) WindowState = WindowState.Maximized;
        this.LastWorkspaceMaximized = this.WindowState == WindowState.Maximized;
        StateChanged += (_, _) =>
        {
            if (this.WindowState != WindowState.Minimized) this.LastWorkspaceMaximized = this.WindowState == WindowState.Maximized;
            this.UpdateCaption();
        };
        // DWM attributes belong to the HWND, not its activation state. Reapplying
        // them synchronously on unlock waits for the recovering compositor.
        Activated += (_, _) =>
        {
            this.LastActivatedUtc = DateTimeOffset.UtcNow;
            if (this.TrackInstances && !this.TabWindowDragActive) Task.Run(PathMarks.Reload);
        };
        Deactivated += (_, _) => { this.ActiveTab?.DismissSearchTips(); this.ActiveTab?.DismissFileDragFeedback(); };
        this.SeparatePinnedTabs = Settings.SeparatePinnedTabs;
        if (Initial is not null)
        {
            this.AttachTab(Initial);
            Initial.RefreshShellResources();
        }
        this.UpdateCaption();
        if (this.WorkspacePath is not null) Loaded += async (_, _) =>
        {
            this.WorkspaceRestored = this.RestoreWorkspaceAsync(Workspace, IncomingTab);
            try { await this.WorkspaceRestored; }
            catch (Exception Error) when (Error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
            { this.ActiveTab?.ShowRecoveryError(); }
        };
        SourceInitialized += (_, _) =>
        {
            if (System.Windows.PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource Source)
            {
                Source.AddHook(this.BrowserAppCommand);
                if (this.TrackInstances) Source.AddHook(this.NativeTabPreviewMessage);
            }
            this.WorkAreaBounds = new WindowWorkArea(this);
            WindowAppearance.UseNeutralShadowFrame(this);
            if (!this.TabWindowDragActive) this.EnsureTrayIcon();
        };
        Closed += (_, _) =>
        {
            this.RememberPairedIntegration(null);
            this.HidePairedFolderHighlight();
            this.HideUiZoomFeedback();
            // Closing already saved the live controls. RestoreBounds is empty
            // after WmDestroy for maximized/minimized windows and cannot be serialized.
            this.WorkspaceClosed = true;
            this.WorkspaceTimer?.Stop();
            if (!this.SessionIsEnding) this.SessionStore?.Discard();
            this.TrayIcon?.Dispose();
            this.WorkAreaBounds?.Dispose();
            foreach (var Page in this.Tabs) Page.DisposePage();
            if (this.TrackInstances && !this.SessionIsEnding && !this.TabWindowDragActive && UserWindows().FirstOrDefault() is { } Remaining)
                this.Dispatcher.BeginInvoke(() => Remaining.PersistWorkspaceNow(), System.Windows.Threading.DispatcherPriority.Background);
        };
    }

    private void UpdateCaption()
    {
        this.MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        // WindowWorkArea already fits the native window to the monitor's work area.
        // A Window border here exposes the template's dark frame when maximized.
        BorderThickness = new Thickness(0);
        this.WindowFrame.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
    }

    private void AttachTab(ExplorerTab Page, bool Activate = true, int? InsertAt = null, WorkspacePaneView? Destination = null, bool UpdateHeaders = true, TabHeader? Header = null)
    {
        // Keep the previous frame visible while the new workspace loads and lays out.
        Page.Opacity = 0;
        Page.IsHitTestVisible = false;
        if (Page.HasDeferredWorkspace) Page.Visibility = Visibility.Collapsed;
        var Index = InsertAt ?? this.Tabs.Count;
        this.Tabs.Insert(Index, Page);
        Page.PropertyChanged += this.TabPropertyChanged;
        (Destination ?? this.ActivePane).MountTab(Page);
        this.Headers.Insert(Index, Header ?? new TabHeader(Page));
        if (UpdateHeaders) this.RefreshTabHeaders();
        if (Activate) this.SelectTab(Page);
    }

    private void TabPropertyChanged(object? Sender, PropertyChangedEventArgs E)
    {
        if (E.PropertyName == nameof(ExplorerTab.IsTabSelected) || Sender is ExplorerTab { HasDeferredWorkspace: true })
            this.QueueWorkspaceSave();
        else this.PersistWorkspaceNow();
    }

    internal ExplorerTab AddTab(string? InitialPath = null)
    {
        var Page = new ExplorerTab(this, InitialPath: InitialPath ?? this.ActiveTab?.TabPath,
            InitialSettings: this.ActiveTab?.ClonePageSettings(), InitialRoots: this.ActiveTab?.CloneRootNodes());
        this.AttachTab(Page);
        return Page;
    }

    internal void SelectTab(ExplorerTab Page)
    {
        if (!this.Tabs.Contains(Page) || ReferenceEquals(Page, this.PendingNativeTab)) return;
        this.NoteTabPreloadActivity();
        this.ActiveTab?.DismissSearchTips();
        this.ActivatePane(this.PaneFor(Page));
        this.ActiveTab = Page;
        this.PreferencesMenuItem.InputGestureText = Page.PreferencesGesture;
        this.ActivePane.Selected = Page;
        foreach (var Tab in this.PaneTabs(this.ActivePane)) Tab.SetTabSelected(ReferenceEquals(Tab, Page));
        // A new window/pane has no previous content to retain. Its address bar,
        // menus and navigation must accept input while the first read is pending.
        if (Page.CanPresentTabContent || this.PresentedTab is null) this.PresentTab(Page);
        else
        {
            Page.Visibility = Visibility.Visible;
            if (this.PresentedTab is { } Previous) Previous.IsHitTestVisible = false;
            Page.StartDeferredWorkspaceLoad();
        }
        if (!this.TabWindowDragActive)
        {
            this.QueueSelectedTabReveal();
            Page.RestoreTabFocus();
        }
        this.QueueWorkspaceSave();
    }

    private bool SelectedTabRevealQueued;

    private void QueueSelectedTabReveal()
    {
        if (!this.IsLoaded || this.SelectedTabRevealQueued) return;
        this.SelectedTabRevealQueued = true;
        this.Dispatcher.BeginInvoke(() =>
        {
            this.SelectedTabRevealQueued = false;
            if (this.WorkspaceClosed || this.TabWindowDragActive || this.ActiveTab is not { } Page) return;
            var Pinned = this.SeparatePinnedTabs && Page.IsTabPinned;
            var HeaderControl = Pinned ? this.PinnedTabHeaders : this.TabHeaders;
            if (this.Headers.FirstOrDefault(Header => ReferenceEquals(Header.Page, Page)) is { } Header)
                (HeaderControl.ItemContainerGenerator.ContainerFromItem(Header) as FrameworkElement)?.BringIntoView();
            if (!Pinned && ReferenceEquals(Page, this.PaneTabs(this.ActivePane).LastOrDefault()))
                this.NewTabButton.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    internal void TabReady(ExplorerTab Page)
    {
        if (!this.Tabs.Contains(Page) || Page.HasDeferredWorkspace && !Page.CanPresentTabContent
            || ReferenceEquals(Page, this.PendingNativeTab)) return;
        if (ReferenceEquals(this.PaneFor(Page).Selected, Page)) this.PresentTab(Page);
        else if (!Page.HasDeferredWorkspace) Page.Visibility = Visibility.Collapsed;
    }

    private void PresentTab(ExplorerTab Page)
    {
        var Pane = this.PaneFor(Page);
        Page.SetTabSelected(true);
        Page.Visibility = Visibility.Visible;
        var Interactive = !Page.HasDeferredWorkspace || Page.CanPresentTabContent;
        Page.Opacity = Interactive || this.TabWindowDragActive ? 1 : 0;
        Page.IsHitTestVisible = Interactive;
        foreach (var Other in this.PaneTabs(Pane).Where(Other => !ReferenceEquals(Other, Page) && !ReferenceEquals(Other, this.PendingNativeTab)))
        {
            // A tab already restoring still needs layout to apply its saved scroll offsets.
            if (Other.IsDeferredWorkspaceUnopened || Other.IsInitialContentReady && !Other.HasDeferredWorkspace)
                Other.Visibility = Visibility.Collapsed;
            Other.Opacity = 0;
            Other.IsHitTestVisible = false;
        }
        Pane.Presented = Page;
        Page.StartDeferredWorkspaceLoad();
    }

    internal bool CloseTab(ExplorerTab Page)
    {
        if (!this.Tabs.Contains(Page)) return false;
        // A running copy or delete continues after its tab closes; only closing the
        // window (including through its final tab) waits for it.
        if (this.Tabs.Count == 1 && Page.IsOperationBusy) { Page.ShowBusyCloseNotice(); return false; }
        // The final tab follows the same saved close behavior as the caption button.
        if (this.Tabs.Count == 1) { this.Close(); return true; }
        this.RemoveTab(Page, Dispose: true);
        return true;
    }

    private void RemoveTab(ExplorerTab Page, bool Dispose, bool KeepEmptyPane = false)
    {
        var Pane = this.PaneFor(Page);
        var LocalTabs = this.PaneTabs(Pane);
        var Index = Array.IndexOf(LocalTabs, Page);
        var WasSelected = ReferenceEquals(Pane.Selected, Page);
        var WasActive = ReferenceEquals(Page, this.ActiveTab);
        if (Dispose) Page.DisposePage();
        Page.PropertyChanged -= this.TabPropertyChanged;
        Pane.TabPages.Children.Remove(Page);
        this.Tabs.Remove(Page);
        this.Headers.Remove(this.Headers.Single(Header => ReferenceEquals(Header.Page, Page)));
        var WasPresented = ReferenceEquals(Page, Pane.Presented);
        if (WasPresented) Pane.Presented = null;
        if (WasSelected)
        {
            var Remaining = this.PaneTabs(Pane);
            Pane.Selected = Remaining.Length == 0 ? null : Remaining[Math.Min(Index, Remaining.Length - 1)];
        }
        if ((WasSelected || WasPresented) && Pane.Selected is { } Next) this.PresentTab(Next);
        if (!KeepEmptyPane && this.PaneTabs(Pane).Length == 0) this.RemoveEmptyPane(Pane);
        if (WasActive)
        {
            this.ActiveTab = this.ActivePane.Selected;
            if (!this.ClosingTabBatch && this.ActiveTab is { } Active) this.SelectTab(Active);
        }
        if (!this.ClosingTabBatch) this.RefreshTabHeaders();
        this.PersistWorkspaceNow();
    }

    internal async Task SynchronizePreferencesAsync(ExplorerTab Source)
    {
        this.SharedUIPreferences = Source.CaptureSharedUIPreferences();
        foreach (var Page in this.Tabs.ToArray())
            if (!ReferenceEquals(Page, Source)) await Page.ApplySharedPreferencesAsync(Source.PageSettings);
    }

    private CDir.Models.AppSettings? SharedUIPreferences;

    internal void ApplyCurrentUIPreferences(ExplorerTab Page)
    {
        if (this.SharedUIPreferences is { } Shared) Page.ApplySharedUIPreferences(Shared);
    }

    internal void SynchronizeUIPreferences(ExplorerTab Source)
    {
        this.SharedUIPreferences = Source.CaptureSharedUIPreferences();
        foreach (var Page in this.Tabs.ToArray())
            if (!ReferenceEquals(Page, Source)) Page.ApplySharedUIPreferences(this.SharedUIPreferences);
        this.UpdatePinnedTabLayout(Source.PageSettings.SeparatePinnedTabs);
        this.PersistWorkspaceNow();
    }

    internal static void SynchronizeSidebarCategories(ExplorerTab Source)
    {
        if (Application.Current is null) return;
        foreach (var Window in Application.Current.Windows.OfType<MainWindow>().ToArray())
            foreach (var Page in Window.Tabs.ToArray())
            {
                if (ReferenceEquals(Page, Source)
                    || !string.Equals(Page.SidebarSettingsScope, Source.SidebarSettingsScope, StringComparison.OrdinalIgnoreCase)) continue;
                var (Categories, Order) = Source.CaptureSidebarCategories();
                Page.ApplySidebarCategories(Categories, Order);
            }
    }

    private void NewTabClick(object Sender, RoutedEventArgs E) => this.AddTab();

    internal void TabBarPreviewMouseDown(object Sender, MouseButtonEventArgs E)
    {
        if (E.ChangedButton != MouseButton.Left || E.ClickCount != 2) return;
        TabHeader? Header = null;
        for (var Element = E.OriginalSource as DependencyObject; Element is not null && !ReferenceEquals(Element, this.TabBar);
            Element = Element is Visual ? VisualTreeHelper.GetParent(Element) : LogicalTreeHelper.GetParent(Element))
        {
            // The dedicated buttons and overflow scrollbar keep their own gestures.
            if (Element is ScrollBar || Element is Button Button && (ReferenceEquals(Button, this.NewTabButton) || Button.Name is "CloseTabButton" or "PinTabButton")) return;
            if (Element is FrameworkElement { DataContext: TabHeader Item }) Header = Item;
        }
        E.Handled = true;
        if (Header is not null) this.CloseTab(Header.Page);
        else this.AddTab();
    }

    private void RenameTabClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        if (Sender is not FrameworkElement { DataContext: TabHeader Header } || !this.Tabs.Contains(Header.Page)) return;
        var Dialog = new NameDialog(this, LanguageService.Text("RenameTab"), Header.Page.TabTitle,
            HintKey: "TabAliasHint", AllowEmpty: true) { ShowActivated = !AppMain.SmokeTest };
        if (Dialog.ShowDialog() == true) Header.Page.SetTabAlias(Dialog.EnteredName);
    }

    private ExplorerTab[] TabsForCloseCommand(ExplorerTab Anchor, string Command)
    {
        var Pages = this.PaneTabs(this.PaneFor(Anchor));
        var Index = Array.IndexOf(Pages, Anchor);
        if (Index < 0) return [];
        return Command switch
        {
            "CloseRightTabs" => Pages[(Index + 1)..],
            "CloseLeftTabs" => Pages[..Index],
            "CloseOtherTabs" => Pages.Where(Page => !ReferenceEquals(Page, Anchor) && !Page.IsTabPinned).ToArray(),
            "CloseTab" => [Anchor],
            _ => []
        };
    }

    private void TabContextMenuOpened(object Sender, RoutedEventArgs E)
    {
        if (Sender is not ContextMenu { DataContext: TabHeader Header } Menu) return;
        Header.Page.AddMarkRow(Menu, Header.Page.TabPath);
        Menu.SetResourceReference(Control.FontSizeProperty, "UIFontMenus");
        foreach (var Item in Menu.Items.OfType<MenuItem>())
        {
            if (Item.Tag is not string Command) continue;
            Item.SetResourceReference(Control.FontSizeProperty, "UIFontMenus");
            Item.Header = LanguageService.Text(Command);
            Item.IsEnabled = Command == "RenameTab" ? this.Tabs.Contains(Header.Page)
                : this.TabsForCloseCommand(Header.Page, Command).Length > 0;
        }
    }

    private void CloseTabsMenuClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        if (Sender is not MenuItem { DataContext: TabHeader Header, Tag: string Command }) return;
        var Targets = this.TabsForCloseCommand(Header.Page, Command);
        if (Targets.Length == 0) return;
        if (Command == "CloseTab") { this.CloseTab(Header.Page); return; }
        var SelectAnchor = this.ActiveTab is null || Targets.Contains(this.ActiveTab);
        // Close the complete set before rebuilding headers, revealing a survivor,
        // or serializing it. Per-tab saves otherwise repeatedly scan all remaining trees.
        this.ClosingTabBatch = true;
        try
        {
            foreach (var Page in Targets) this.CloseTab(Page);
            this.RefreshTabHeaders();
            if (SelectAnchor) this.SelectTab(Header.Page);
        }
        finally
        {
            this.ClosingTabBatch = false;
            this.PersistWorkspaceNow();
        }
    }
    private void SelectTabClick(object Sender, RoutedEventArgs E)
    {
        if (Sender is FrameworkElement { DataContext: TabHeader Header }) this.SelectTab(Header.Page);
    }
    private void CloseTabClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        if (Sender is FrameworkElement { DataContext: TabHeader Header }) this.CloseTab(Header.Page);
    }

    private async void WindowPreviewKeyDown(object Sender, KeyEventArgs E)
    {
        if (this.ActiveTab is null) return;
        var Key = E.Key == System.Windows.Input.Key.System ? E.SystemKey : E.Key;
        if (Key == System.Windows.Input.Key.Escape && (this.ActiveTabDrag is not null || this.TabWindowDragActive)) return;
        if (Key is Key.D0 or Key.NumPad0 && E.KeyboardDevice.Modifiers == ModifierKeys.Control
            && this.ActiveTab.TryResetTerminalFont(E.OriginalSource as DependencyObject))
        {
            E.Handled = true;
            return;
        }
        if (this.HandleUiZoomKey(Key, E.KeyboardDevice.Modifiers)) { E.Handled = true; return; }
        if (Key == System.Windows.Input.Key.Escape && E.KeyboardDevice.Modifiers == ModifierKeys.None)
        {
            // Holding Escape must not hide the window after dismissing an editor or menu.
            if (E.IsRepeat) { E.Handled = true; return; }
            if (this.FileMenu.IsOpen || this.HelpMenu.IsOpen)
            {
                this.FileMenu.IsOpen = false;
                this.HelpMenu.IsOpen = false;
                this.ActiveTab.FocusMainFilePanel();
                E.Handled = true;
                return;
            }
        }
        if (this.ActiveTab.HandleInlineRenameKey(E)) return;
        if (Key == System.Windows.Input.Key.A && E.KeyboardDevice.Modifiers == ModifierKeys.Control)
        {
            E.Handled = true;
            this.FileMenu.IsOpen = false;
            this.HelpMenu.IsOpen = false;
            this.ActiveTab.SelectAllVisibleFiles();
            return;
        }
        if (Key is System.Windows.Input.Key.BrowserBack or System.Windows.Input.Key.BrowserForward)
        {
            E.Handled = true;
            await this.ActiveTab.NavigateBrowseHistoryAsync(Key == System.Windows.Input.Key.BrowserForward);
            return;
        }
        if (!this.ActiveTab.TryGetTabCommand(Key, E.KeyboardDevice.Modifiers, out var Command))
        {
            this.ActiveTab.WindowPreviewKeyDown(Sender, E);
            return;
        }
        E.Handled = true;
        await this.ExecuteTabCommandAsync(Command);
    }

    protected override void OnKeyDown(KeyEventArgs E)
    {
        base.OnKeyDown(E);
        // Give focused controls a chance to cancel their own interaction first.
        if (E.Handled || E.Key != Key.Escape || E.KeyboardDevice.Modifiers != ModifierKeys.None || !this.IsVisible) return;
        E.Handled = true;
        if (!E.IsRepeat) this.HideToTray();
    }

    internal Task ExecuteTabCommandAsync(string Command)
    {
        if (Command == "NewTab") this.AddTab();
        else if (Command == "CloseTab" && this.ActiveTab is { } Page) this.CloseTab(Page);
        else if (Command == "ToggleTabPin" && this.ActiveTab is { } PinnedPage) this.SetTabPinned(PinnedPage, !PinnedPage.IsTabPinned);
        else if (this.ActiveTab is not null && this.Tabs.Count > 1)
        {
            var Delta = Command == "PreviousTab" ? -1 : 1;
            this.SelectTab(this.PaneTabs(this.ActivePane)[(Array.IndexOf(this.PaneTabs(this.ActivePane), this.ActiveTab) + Delta + this.PaneTabs(this.ActivePane).Length) % this.PaneTabs(this.ActivePane).Length]);
        }
        return Task.CompletedTask;
    }

    private void WindowPreviewMouseWheel(object Sender, MouseWheelEventArgs E)
    {
        if (!E.Handled && this.ActiveTab is { } Page
            && Page.TerminalThemeMouseWheel(E.Delta, Keyboard.Modifiers, Page.IsMouseOverTerminal)) E.Handled = true;
    }

    private async void WindowInputPreviewMouseDown(object Sender, MouseButtonEventArgs E)
    {
        this.ActiveTab?.InlineRenamePreviewMouseDown(E);
        if (E.OriginalSource is DependencyObject Origin && this.PaneFromSource(Origin) is { } InputPane) this.ActivatePane(InputPane);
        if (E.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            E.Handled = true;
            if (this.ActiveTab is { } Tab) await Tab.NavigateBrowseHistoryAsync(E.ChangedButton == MouseButton.XButton2);
            return;
        }
        this.ActiveTab?.AddressEditPreviewMouseDown(E);
        // Tab-strip gestures must preserve the workspace selection when leaving a tab.
        if (E.OriginalSource is Visual Source && (ReferenceEquals(Source, this.TabBar) || Source.IsDescendantOf(this.TabBar))) return;
        this.ActiveTab?.HandleWindowMouseDown(Sender, E);
    }
    internal IntPtr BrowserAppCommand(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam, ref bool Handled)
    {
        if (!AppMain.SmokeTest && UserEnvironmentService.IsEnvironmentChange(Message, LParam))
        {
            UserEnvironmentService.Apply();
            return IntPtr.Zero;
        }
        if (Message == 0x020E) // WM_MOUSEHWHEEL is not exposed as a WPF wheel event.
        {
            var Position = new Point((short)(LParam.ToInt64() & 0xffff), (short)((LParam.ToInt64() >> 16) & 0xffff));
            var Delta = (short)((WParam.ToInt64() >> 16) & 0xffff);
            Handled = ScrollInteraction.HandleHorizontalWheel(this.InputHitTest(this.PointFromScreen(Position)) as DependencyObject, Delta);
            return IntPtr.Zero;
        }
        this.ActiveTab?.AddressWindowMouseMessage(Window, Message, WParam, LParam, ref Handled);
        // Consume both halves of the native gesture so DefWindowProc cannot
        // turn its release into a second browser command after navigation.
        if (Message is 0x020B or 0x020C or 0x020D or 0x00AB or 0x00AC or 0x00AD)
        {
            var Button = (WParam.ToInt64() >> 16) & 0xffff;
            if (Button is not (1 or 2)) return IntPtr.Zero;
            Handled = true;
            if (Message is 0x020B or 0x020D or 0x00AB or 0x00AD)
                if (this.ActiveTab is { } Page) _ = Page.NavigateBrowseHistoryAsync(Button == 2);
            return (IntPtr)1;
        }
        if (Message != 0x319) return IntPtr.Zero; // WM_APPCOMMAND from mouse or keyboard drivers.
        var Command = (LParam.ToInt64() >> 16) & 0xfff;
        if (Command is not (1 or 2)) return IntPtr.Zero;
        Handled = true;
        if (this.ActiveTab is { } Tab) _ = Tab.NavigateBrowseHistoryAsync(Command == 2);
        return (IntPtr)1;
    }
    private void FileMenuClick(object Sender, RoutedEventArgs E)
    {
        this.PreferencesMenuItem.InputGestureText = this.ActiveTab?.PreferencesGesture ?? "";
        this.FileMenu.PlacementTarget = this.FileMenuButton;
        this.FileMenu.IsOpen = true;
        E.Handled = true;
    }
    private void PreferencesClick(object Sender, RoutedEventArgs E) => this.ActiveTab?.PreferencesClick(Sender, E);
    private void HelpMenuClick(object Sender, RoutedEventArgs E)
    {
        this.HelpMenu.PlacementTarget = this.HelpMenuButton;
        this.HelpMenu.IsOpen = true;
        E.Handled = true;
    }
    private void AboutClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        this.ShowAbout();
    }
    private void ShowAbout()
    {
        this.FileMenu.IsOpen = false;
        this.HelpMenu.IsOpen = false;
        if (this.TrayIcon is { } Tray) Tray.Menu.IsOpen = false;
        if (!this.IsVisible || this.WindowState == WindowState.Minimized) this.RestoreFromTray();
        new AboutWindow(this).ShowDialog();
    }
    private async void UndoClick(object Sender, RoutedEventArgs E) { this.FileMenu.IsOpen = false; if (this.ActiveTab is { } Tab) await Tab.HandleHistoryCommandAsync(false); }
    private async void RedoClick(object Sender, RoutedEventArgs E) { this.FileMenu.IsOpen = false; if (this.ActiveTab is { } Tab) await Tab.HandleHistoryCommandAsync(true); }
    private void ExitClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        this.FileMenu.IsOpen = false;
        this.RequestExit();
    }
    private void MinimizeClick(object Sender, RoutedEventArgs E) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object Sender, RoutedEventArgs E) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object Sender, RoutedEventArgs E) => this.Close();
    internal void RequestExit()
    {
        this.ExitRequested = true;
        try { this.Close(); }
        finally { this.ExitRequested = false; }
    }

    internal void RestoreFromTray()
    {
        var RestoreState = this.IsVisible ? this.WindowState : this.StateBeforeTray;
        if (RestoreState == WindowState.Minimized) RestoreState = WindowState.Normal;
        // WPF cannot show an inactive hidden window while its state is Maximized.
        if (!this.ShowActivated && this.WindowState == WindowState.Maximized) this.WindowState = WindowState.Normal;
        this.Show();
        this.WindowState = RestoreState;
        if (this.TrayIcon is { } Tray) Tray.Menu.IsOpen = false;
        if (!AppMain.SmokeTest) this.Activate();
    }

    private bool EnsureTrayIcon()
    {
        try
        {
            this.TrayIcon ??= new TrayIconService(this, this.RestoreFromTray, this.RequestExit);
            if (this.TrayIcon.Show()) return true;
        }
        catch (Win32Exception) { }
        this.ActiveTab?.ShowTrayUnavailableNotice();
        return false;
    }

    private void HideToTray()
    {
        if (!this.EnsureTrayIcon()) return;
        this.ActiveTab?.PersistPageSettings();
        this.StateBeforeTray = this.WindowState;
        this.Hide();
    }

    // Operations from closed tabs still run on background threads that end with
    // the process, so the last window waits for every operation in the process.
    internal bool OperationsBlockExit => this.Tabs.Any(Page => Page.IsOperationBusy)
        || ExplorerTab.RunningOperationCount > 0
            && Application.Current?.Windows.OfType<MainWindow>().All(Window => ReferenceEquals(Window, this) || !Window.IsVisible) != false;

    private void WindowClosing(object? Sender, CancelEventArgs E)
    {
        if (this.SessionIsEnding || this.Tabs.Count == 0) return;
        if (this.TabWindowDragActive) { E.Cancel = true; return; }
        if (!this.ExitRequested && this.ActiveTab?.PageSettings.ExitOnClose != true)
        {
            E.Cancel = true;
            this.HideToTray();
            return;
        }
        if (this.OperationsBlockExit)
        {
            E.Cancel = true;
            var Busy = this.Tabs.FirstOrDefault(Page => Page.IsOperationBusy);
            if (Busy is not null) this.SelectTab(Busy);
            (Busy ?? this.ActiveTab)?.ShowBusyCloseNotice();
            return;
        }
        if (this.CheckExitPeers() || !this.ChooseExitPersistence()) { E.Cancel = true; return; }
        this.ActiveTab?.PersistPageSettings();
        this.PersistWorkspaceNow();
    }
}

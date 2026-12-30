using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunPaneSmokeChecksAsync(List<string> Passed)
    {
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Pane check failed: " + Name);
            Passed.Add(Name);
        }
        var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Panes")).FullName;
        var SettingsFile = Path.Combine(Root, "Settings.json");
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new AppSettings { LastPath = Root, ExitOnClose = true }));
        MainWindow? Probe = null;
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Probe!.UpdateLayout();
        }
        async Task Open(WorkspaceState? Initial = null)
        {
            Probe = new MainWindow(SettingsFile, RestoreWorkspace: true, InitialWorkspace: Initial)
            { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
            Probe.Show(); await Probe.WorkspaceRestored;
            await Probe.ActiveTab!.WaitUntilReadyAsync(); await Settle();
        }
        async Task<ExplorerTab> Add(string Alias)
        {
            var Page = Probe!.AddTab(); await Page.WaitUntilReadyAsync(); Page.SetTabAlias(Alias); await Settle(); return Page;
        }
        DataObject Begin(ExplorerTab Page)
        {
            var Payload = new MainWindow.TabDragPayload(Probe!, Page);
            Probe!.ActiveTabDrag = Payload;
            var Data = new DataObject(); Data.SetData(MainWindow.TabDragFormat, Payload); return Data;
        }
        Point At(WorkspacePaneView Pane, MainWindow.PaneDock Dock)
        {
            var Body = Pane.Selected!.SplitDropBounds(Pane);
            return Dock switch
            {
                MainWindow.PaneDock.Left => new(Body.Left + 4, Body.Top + Body.Height / 2),
                MainWindow.PaneDock.Right => new(Body.Right - 4, Body.Top + Body.Height / 2),
                MainWindow.PaneDock.Top => new(Body.Left + Body.Width / 2, Body.Top + 4),
                _ => new(Body.Left + Body.Width / 2, Body.Bottom - 4)
            };
        }
        void Capture(string Name)
        {
            if (AppMain.ScreenshotPath is not { } Output) return;
            Probe!.UpdateLayout();
            var Image = new RenderTargetBitmap((int)Probe.ActualWidth, (int)Probe.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            Image.Render(Probe);
            var Encoder = new PngBitmapEncoder(); Encoder.Frames.Add(BitmapFrame.Create(Image));
            using var Stream = File.Create(Path.Combine(Path.GetDirectoryName(Output)!, Name + ".png")); Encoder.Save(Stream);
        }
        async Task CheckLiveResize(WorkspacePaneView Pane, MainWindow.PaneDock Dock)
        {
            var Surface = (Grid)Pane.Parent;
            var Splitter = Surface.Children.OfType<GridSplitter>().Single();
            var Horizontal = Splitter.ResizeDirection == GridResizeDirection.Columns;
            var FirstPane = (WorkspacePaneView)Surface.Children[0];
            var SecondPane = (WorkspacePaneView)Surface.Children[2];
            double First() => Horizontal ? FirstPane.ActualWidth : FirstPane.ActualHeight;
            double Second() => Horizontal ? SecondPane.ActualWidth : SecondPane.ActualHeight;
            void Start() => Splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            void Delta(double Amount) => Splitter.RaiseEvent(new DragDeltaEventArgs(Horizontal ? Amount : 0, Horizontal ? 0 : Amount)
                { RoutedEvent = Thumb.DragDeltaEvent });
            void Finish(bool Cancel) => Splitter.RaiseEvent(new DragCompletedEventArgs(0, 0, Cancel) { RoutedEvent = Thumb.DragCompletedEvent });
            var BeforeFirst = First(); var BeforeSecond = Second();
            Start(); Delta(24); await Settle();
            Check(Math.Abs(First() - BeforeFirst - 24) < 1 && Math.Abs(Second() - BeforeSecond + 24) < 1,
                Dock + " divider resizes both full workspaces before the drag completes");
            Delta(16); await Settle();
            Check(Math.Abs(First() - BeforeFirst - 40) < 1 && Math.Abs(Second() - BeforeSecond + 40) < 1
                && FirstPane.Selected!.ContentPanels.IsVisible && SecondPane.Selected!.ContentPanels.IsVisible,
                Dock + " divider renders successive live content sizes throughout the drag");
            Capture("PaneResize" + Dock + "Live");
            Finish(false); await Settle();
            var Saved = JsonSerializer.Deserialize<WorkspaceState>(File.ReadAllText(SettingsFile + ".workspace.json"))!;
            Check(Math.Abs(Saved.Layout!.Ratio - First() / (First() + Second())) < .001,
                Dock + " divider saves its live ratio when released");
            var Committed = First();
            Start(); Delta(-20); await Settle();
            Splitter.RaiseEvent(new System.Windows.Input.KeyEventArgs(this.UnmodifiedSmokeKeyboard, PresentationSource.FromVisual(Splitter), Environment.TickCount, System.Windows.Input.Key.Escape)
                { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
            Finish(true); await Settle();
            Check(Math.Abs(First() - Committed) < 1 && Math.Abs(Second() - BeforeSecond + 40) < 1,
                Dock + " cancelling a live resize restores the previously committed sizes");
            Start(); Delta(-40); await Settle(); Finish(false); await Settle();
            Check(Math.Abs(First() - BeforeFirst) < 1 && Math.Abs(Second() - BeforeSecond) < 1,
                Dock + " divider can immediately resize back after a cancelled drag");
        }
        try
        {
            await Open();
            var A = Probe!.ActiveTab!; A.SetTabAlias("Workspace");
            Check(Probe.Panes.Count == 1 && InstanceWorkspaceService.Peers().Length == 0 && !InstanceWorkspaceService.IsUserInstance(Environment.ProcessId),
                "Pane checks own their settings and never register or discover user instances");
            var Single = Begin(A); var Original = Probe.ActivePane;
            Check(!Probe.CompleteSplitDrop(Single, Original, At(Original, MainWindow.PaneDock.Left)) && Probe.Panes.Count == 1,
                "The only tab cannot split its own pane into an empty workspace");
            Probe.ActiveTabDrag = null;
            var TabPoint = Original.NormalTabRow.TranslatePoint(new Point(35, 8), Probe);
            var Strip = Probe.IncomingTabTargetAt(TabPoint);
            var RowSize = Original.NormalTabRow.RenderSize;
            var PreviewHeader = (FrameworkElement)Original.TabHeaders.ItemContainerGenerator.ContainerFromIndex(0);
            var HeaderSurface = (FrameworkElement)VisualTreeHelper.GetChild(PreviewHeader, 0);
            var HeaderLeft = PreviewHeader.TranslatePoint(new Point(), Original.NormalTabRow).X;
            var IncomingHeader = new DetachedTabWindow.PreviewHeader("Incoming Project Documentation", A.TabPath, false);
            Probe.ShowIncomingTabFeedback(Strip, Pinned: false, IncomingHeader);
            Probe.UpdateLayout();
            var Preview = Original.NormalTabDropMarker;
            var TabSurface = FindVisualChild<Border>(Preview)!;
            await Settle();
            await this.WaitForShellIconIdleAsync();
            var PreviewGrid = (Grid)TabSurface.Child;
            var PreviewButtons = PreviewGrid.Children.OfType<Button>().ToArray();
            Check(!PreviewGrid.Children.OfType<Border>().Any(),
                "The tab preview has no added drag outline");
            Check(Strip is { Dock: null } && Preview.IsVisible && !Original.SplitPreview.IsVisible
                && !Preview.IsHitTestVisible
                && PreviewButtons.Select(Button => Button.Name).SequenceEqual(new[] { "TabTitleButton", "PinTabButton", "CloseTabButton" })
                && FindVisualChild<TextBlock>(PreviewButtons[0])?.Text == IncomingHeader.TabTitle
                && FindVisualChild<CDir.Controls.ShellIcon>(PreviewButtons[0])?.Source is not null,
                "An incoming tab previews the actual title, pin and close buttons");
            var PreviewSize = TabSurface.RenderSize;
            Check(Original.NormalTabRow.RenderSize == RowSize && PreviewHeader.TranslatePoint(new Point(), Original.NormalTabRow).X == HeaderLeft
                && HeaderSurface.TranslatePoint(new Point(), Original.NormalTabRow).X >= Canvas.GetLeft(Preview) + Preview.ActualWidth,
                "The tab drop preview makes a gap without moving the destination slot geometry");
            // Reconcile the placement once after the first template and folder
            // icon have completed layout, then repeat it without a layout change.
            Probe.ShowIncomingTabFeedback(Strip, Pinned: false, IncomingHeader);
            Probe.UpdateLayout();
            var HeaderShift = HeaderSurface.RenderTransform;
            Probe.ShowIncomingTabFeedback(Strip, Pinned: false, IncomingHeader);
            Check(ReferenceEquals(HeaderSurface.RenderTransform, HeaderShift),
                "Repeated feedback in the same slot reuses the current header layout");
            Capture("IncomingTabSlot");
            var ForeignTicket = new DataObject();
            ForeignTicket.SetData(TabExchange.Format, new MemoryStream(Guid.NewGuid().ToByteArray()), false);
            var Leave = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                binder: null, args: [ForeignTicket, DragDropKeyStates.None, DragDropEffects.Move, Probe, TabPoint], culture: null)!;
            Leave.RoutedEvent = DragDrop.PreviewDragLeaveEvent;
            Probe.RaiseEvent(Leave);
            Check(!Original.NormalTabDropMarker.IsVisible && HeaderSurface.RenderTransform.Value.IsIdentity,
                "Cancelling an incoming drag clears its highlight and restores the header positions");
            var PreviewedTabState = A.CaptureWorkspaceTab();
            PreviewedTabState.Alias = IncomingHeader.TabTitle;
            var PreparedDrop = await Probe.ImportNativeTabAsync(Strip!, PreviewedTabState);
            Check(PreparedDrop is not null && Probe.ActiveTab == A
                && Original.VisibleHeaders.All(Item => Item.Page.TabAlias != IncomingHeader.TabTitle),
                "The prepared receiver leaves its original selection and strip visible until the transfer commits");
            PreparedDrop!(true);
            await Settle();
            var Inserted = Probe.ActiveTab!;
            var InsertedHeader = Probe.Headers.Single(Header => ReferenceEquals(Header.Page, Inserted));
            var InsertedContainer = (FrameworkElement)Original.TabHeaders.ItemContainerGenerator.ContainerFromItem(InsertedHeader);
            var InsertedSurface = (FrameworkElement)VisualTreeHelper.GetChild(InsertedContainer, 0);
            Check(Inserted.TabTitle == IncomingHeader.TabTitle && InsertedSurface.RenderSize == PreviewSize,
                "The dropped tab has the exact header dimensions shown by the preview");
            Probe.CloseTab(Inserted);
            await Settle();
            var CanceledDrop = await Probe.ImportNativeTabAsync(Strip!, PreviewedTabState);
            Check(CanceledDrop is not null, "A receiver can prepare the same insertion slot again");
            CanceledDrop!(false);
            await Settle();
            Check(Probe.Tabs.All(Page => Page.TabAlias != IncomingHeader.TabTitle)
                && Original.VisibleHeaders.All(Item => Item.Page.TabAlias != IncomingHeader.TabTitle),
                "A disconnected source never leaves a visible duplicate in the receiver");
            var BodyCenter = A.SplitDropBounds(Original);
            var CenterPoint = Original.TranslatePoint(new Point(BodyCenter.Left + BodyCenter.Width / 2,
                BodyCenter.Top + BodyCenter.Height / 2), Probe);
            Check(Probe.IncomingTabTargetAt(CenterPoint) is null,
                "An incoming tab cannot merge or split when dropped in the middle of the pane");
            Check(!Probe.ShowNativeIncomingTabFeedback(CenterPoint, Pinned: false)
                && !Original.SplitPreview.IsVisible && !Original.NormalTabDropMarker.IsVisible,
                "A non-docking point keeps the moving window visible without showing a drop indicator");
            Check(!Probe.ShowNativeIncomingTabFeedback(new Point(-5, -5), Pinned: false),
                "Moving outside the receiving window restores the dragged window");
            foreach (var Dock in Enum.GetValues<MainWindow.PaneDock>())
            {
                var Edge = Original.TranslatePoint(At(Original, Dock), Probe);
                var Incoming = Probe.IncomingTabTargetAt(Edge);
                Probe.ShowIncomingTabFeedback(Incoming, Pinned: false);
                Check(Incoming?.Dock == Dock && Original.SplitPreview.IsVisible && !Original.NormalTabDropMarker.IsVisible,
                    "An incoming tab previews the " + Dock + " split instead of a tab insertion marker");
            }
            Probe.ShowIncomingTabFeedback(null, Pinned: false);
            Check(!Original.SplitPreview.IsVisible && !Original.NormalTabDropMarker.IsVisible,
                "Leaving the destination removes all incoming drop highlights");
            var Remote = A.CaptureWorkspaceTab();
            Remote.Alias = "Incoming";
            var RightEdge = Original.TranslatePoint(At(Original, MainWindow.PaneDock.Right), Probe);
            Check(await Probe.ImportTabAsync(Remote, Probe.IncomingTabTargetAt(RightEdge))
                && Probe.Panes.Count == 2 && Probe.ActiveTab!.TabAlias == "Incoming" && Original.Selected == A,
                "A received tab splits a pane even when the destination has only one tab");
            Probe.CloseTab(Probe.ActiveTab!);
            await Settle();
            foreach (var Dock in Enum.GetValues<MainWindow.PaneDock>())
            {
                var B = await Add("Split " + Dock); var Pane = Probe.ActivePane;
                var Data = Begin(B); var Position = At(Pane, Dock);
                var Path = B.TabPath; var History = B.History.ToArray();
                Check(Probe.UpdateSplitFeedback(Data, Pane, Position) == DragDropEffects.Move && Pane.SplitPreview.IsVisible
                    && !Pane.SplitPreview.IsHitTestVisible && Probe.Panes.Count == 1,
                    Dock + " previews before changing the layout");
                Pane.UpdateLayout();
                Check(Probe.SplitDockAt(Pane, Position) == Dock, Dock + " uses the body edge as its snap target");
                Capture("PanePreview" + Dock);
                if (Dock == MainWindow.PaneDock.Right)
                {
                    var Body = Pane.Selected!.SplitDropBounds(Pane);
                    foreach (var Inset in new[] { 0d, .25, 1, 4, 12, 24 })
                    foreach (var Height in new[] { .05, .5, .95 })
                        Check(Probe.UpdateSplitFeedback(Data, Pane, new Point(Pane.ActualWidth - Inset, Body.Top + Body.Height * Height)) == DragDropEffects.Move
                            && Pane.SplitPreview.HorizontalAlignment == HorizontalAlignment.Right,
                            $"Right-edge snap stays available across gutter inset {Inset} and body height {Height}");
                    var WindowPoint = new Point(Probe.ActualWidth - .25, Pane.TranslatePoint(new Point(0, Body.Top + Body.Height / 2), Probe).Y);
                    DragEventArgs Route(RoutedEvent Event)
                    {
                        var Input = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                            binder: null, args: [Data, DragDropKeyStates.None, DragDropEffects.Move, Probe, WindowPoint], culture: null)!;
                        Input.RoutedEvent = Event; Probe.RaiseEvent(Input); return Input;
                    }
                    var Enter = Route(DragDrop.PreviewDragEnterEvent); var Over = Route(DragDrop.PreviewDragOverEvent);
                    Check(Enter.Handled && Over.Handled && Enter.Effects == DragDropEffects.Move && Over.Effects == DragDropEffects.Move && Pane.SplitPreview.IsVisible,
                        "The outermost window border routes a tab drag to the right pane snap preview");
                    var Drop = Route(DragDrop.PreviewDropEvent);
                    Check(Drop.Handled && Drop.Effects == DragDropEffects.Move && Probe.Panes.Count == 2,
                        "Dropping on the outermost right window border completes the split");
                }
                else Check(Probe.CompleteSplitDrop(Data, Pane, Position), Dock + " drop creates a pane");
                Probe.ActiveTabDrag = null; await Settle();
                var New = Probe.ActivePane;
                var Origin = New.TranslatePoint(new Point(), Pane);
                Check(Probe.Panes.Count == 2 && A.IsVisible && B.IsVisible && A.IsHitTestVisible && B.IsHitTestVisible
                    && A.IsTabSelected && B.IsTabSelected && B.TabPath == Path && B.History.SequenceEqual(History),
                    Dock + " keeps both full workspaces live and preserves the moved tab state");
                Check(Dock switch
                {
                    MainWindow.PaneDock.Left => Origin.X < 0 && Math.Abs(New.ActualWidth - Pane.ActualWidth) < 2,
                    MainWindow.PaneDock.Right => Origin.X > 0 && Math.Abs(New.ActualWidth - Pane.ActualWidth) < 2,
                    MainWindow.PaneDock.Top => Origin.Y < 0 && Math.Abs(New.ActualHeight - Pane.ActualHeight) < 2,
                    _ => Origin.Y > 0 && Math.Abs(New.ActualHeight - Pane.ActualHeight) < 2
                }, Dock + " creates the previewed equal halves");
                foreach (var Workspace in Probe.Panes)
                {
                    var Page = Workspace.Selected!;
                    Check(Workspace.TabHeaders.IsVisible && Page.AddressBar.IsVisible && Page.SearchBox.IsVisible
                        && Page.SidebarPanel.IsVisible && Page.MainPanelContent.IsVisible && Page.StatusBarPanel.IsVisible,
                        Dock + " includes independent tabs, address, search, tree, file panel and status");
                }
                Capture("Pane" + Dock);
                await CheckLiveResize(Pane, Dock);
                if (Dock == MainWindow.PaneDock.Right)
                {
                    var PreviousState = Probe.WindowState;
                    var PreviousWidth = Probe.Width;
                    Probe.WindowState = WindowState.Normal; Probe.Width = Probe.MinWidth;
                    await Settle();
                    Check(Probe.Panes.All(Workspace => Workspace.Selected!.AddressBar.ActualWidth >= 80
                        && Workspace.Selected!.SearchBox.ActualWidth > 80 && Workspace.Selected!.MainPanelContent.ActualWidth >= 120),
                        "Side-by-side panes retain usable address, search and file content at the minimum window width");
                    var Small = Probe.ActivePane; var SmallData = Begin(B);
                    Check(Probe.UpdateSplitFeedback(SmallData, Small, At(Small, MainWindow.PaneDock.Right)) == DragDropEffects.None,
                        "A pane too narrow for two complete workspaces rejects another horizontal split");
                    Probe.ActiveTabDrag = null; Probe.Width = PreviousWidth; Probe.WindowState = PreviousState; await Settle();
                }
                Check(Probe.CloseTab(B), "Closing the last tab in the " + Dock + " pane succeeds");
                await Settle();
                Check(Probe.Panes.Count == 1 && A.IsVisible && ReferenceEquals(Probe.ActiveTab, A), "Closing " + Dock + " collapses the empty branch");
            }
            var C = await Add("Projects");
            var D = await Add("Reference");
            var Target = Probe.ActivePane;
            var Drag = Begin(C);
            var Center = C.SplitDropBounds(Target);
            Check(Probe.UpdateSplitFeedback(Drag, Target, new Point(Center.Left + Center.Width / 2, Center.Top + Center.Height / 2)) == DragDropEffects.None
                && Target.SplitPreview.Visibility == Visibility.Collapsed,
                "Dropping in the center leaves the workspace unsplit");
            Check(Probe.UpdateSplitFeedback(new DataObject(DataFormats.FileDrop, new[] { Root }), Target, At(Target, MainWindow.PaneDock.Right)) == DragDropEffects.None,
                "Filesystem drops cannot trigger tab splitting");
            var Forged = new DataObject(); Forged.SetData(MainWindow.TabDragFormat, new MainWindow.TabDragPayload(Probe, C));
            Check(!Probe.CompleteSplitDrop(Forged, Target, At(Target, MainWindow.PaneDock.Right)), "A forged tab drag cannot split the layout");
            Probe.ActiveTabDrag = null;
            Check(!Probe.CompleteSplitDrop(Drag, Target, At(Target, MainWindow.PaneDock.Right)), "A cancelled drag token cannot split the layout");
            Probe.SelectTab(C); Probe.UpdateLayout();
            var Header = (FrameworkElement)Probe.TabHeaders.ItemContainerGenerator.ContainerFromItem(Probe.Headers.Single(Item => Item.Page == C));
            var SplitScreen = Target.PointToScreen(At(Target, MainWindow.PaneDock.Right));
            var SplitPointer = new System.Drawing.Point((int)SplitScreen.X, (int)SplitScreen.Y);
            var Samples = 0;
            Probe.ReadTabDragInputForTests = () =>
            {
                if (++Samples == 1) return new(SplitPointer, true);
                Check(Target.SplitPreview.IsVisible, "The actual header drag session supports snap preview");
                return new(SplitPointer, true, Canceled: true);
            };
            Check(Probe.PrepareTabDrag(Header, 1, new Point()) && Probe.TryStartTabDrag(new Point(40, 40), true),
                "The header starts a pointer drag toward the pane edge");
            await WaitForTabPointerDragAsync(Probe);
            Check(Probe.ActiveTabDrag is null && Target.SplitPreview.Visibility == Visibility.Collapsed && Probe.Panes.Count == 1,
                "Cancelling the header drag clears the preview without changing tabs");
            Probe.ReadTabDragInputForTests = null;
            Drag = Begin(C);
            Check(Probe.CompleteSplitDrop(Drag, Target, At(Target, MainWindow.PaneDock.Right)), "A right pane can be created for nesting");
            Probe.ActiveTabDrag = null; await Settle();
            var Right = Probe.ActivePane;
            Probe.SelectTab(A);
            var Left = Probe.ActivePane;
            Drag = Begin(D);
            Check(Probe.CompleteSplitDrop(Drag, Left, At(Left, MainWindow.PaneDock.Bottom)), "An existing pane can split vertically inside a horizontal layout");
            Probe.ActiveTabDrag = null; await Settle();
            Check(Probe.Panes.Count == 3 && Probe.Panes.All(Pane => Pane.Selected!.IsVisible), "A nested layout presents three independently selected tabs");
            Brush? TabColor(WorkspacePaneView Pane)
            {
                var Header = Probe.Headers.Single(Item => Item.Page == Pane.Selected);
                var Container = (FrameworkElement)Pane.TabHeaders.ItemContainerGenerator.ContainerFromItem(Header);
                return FindVisualChild<Button>(Container)?.Background;
            }
            var FocusFill = (Brush)Probe.FindResource("SurfaceSelected");
            Check(Probe.Panes.Count(Pane => Equals(TabColor(Pane), FocusFill)) == 1
                && Equals(TabColor(Probe.ActivePane), FocusFill), "Only the active pane fills the selected tab's title with the focus color");
            var Outer = (Grid)((Grid)Left.Parent).Parent;
            Check(Outer.ColumnDefinitions[0].MinWidth >= 440 && ((Grid)Left.Parent).RowDefinitions[0].MinHeight >= 180,
                "Nested branches reserve the minimum size of their complete child workspaces");
            A.SearchBox.Text = "Alpha"; C.SearchBox.Text = "Beta";
            Check(A.SearchBox.Text == "Alpha" && C.SearchBox.Text == "Beta" && D.SearchBox.Text == "", "Search fields are independent across panes");
            A.SearchBox.Text = ""; C.SearchBox.Text = "";
            // Route input to the other visible pane without moving the desktop pointer.
            A.AddressBar.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent });
            Check(ReferenceEquals(Probe.ActiveTab, A), "Pointer input in a visible pane selects its command target");
            Check(Equals(TabColor(Left), FocusFill) && !Equals(TabColor(Right), FocusFill)
                && Probe.Panes.Count(Pane => Equals(TabColor(Pane), FocusFill)) == 1,
                "Focusing another pane moves the tab title highlight with it");
            await Probe.ExecuteTabCommandAsync("NewTab"); var Extra = Probe.ActiveTab!;
            await Extra.WaitUntilReadyAsync(); await Settle();
            Check(ReferenceEquals(Extra.Parent, A.Parent) && Right.Selected == C, "New-tab shortcuts affect the active pane only");
            Extra.SidebarToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            Check(!Extra.SidebarPanel.IsVisible && C.SidebarPanel.IsVisible && D.SidebarPanel.IsVisible,
                "Hiding the directory tree affects only the pane containing the clicked toggle");
            await Probe.ExecuteTabCommandAsync("PreviousTab");
            Check(ReferenceEquals(Probe.ActiveTab, A), "Tab cycling stays inside the active pane");
            await Settle();
            Check(!A.SidebarPanel.IsVisible && A.SidebarColumn.ActualWidth == 0,
                "Switching to an existing tab retains the pane's hidden tree");
            var NewHidden = await Add("New while hidden");
            Check(!NewHidden.SidebarPanel.IsVisible && C.SidebarPanel.IsVisible,
                "A new tab takes its pane's hidden tree state");
            Probe.CloseTab(NewHidden);
            Probe.SelectTab(A);
            Extra.SetTabAlias("Left alternate");
            Probe.SelectTab(C);
            foreach (var Page in Probe.Tabs) Page.Settings.SeparatePinnedTabs = true;
            Probe.SetTabPinned(C, true); Probe.UpdatePinnedTabLayout(true);
            await Settle();
            Check(Right.PinnedHeaders.Single().Page == C && Left.PinnedHeaders.Count == 0, "Pinned rows belong to their own pane");
            var Branch = (Grid)Left.Parent;
            Branch.RowDefinitions[0].Height = new GridLength(2, GridUnitType.Star);
            Branch.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
            await Settle();
            var State = Probe.CaptureWorkspace()!;
            Check(State.Layout?.Split == "Horizontal" && State.Layout.First?.Split == "Vertical" && Math.Abs(State.Layout.First.Ratio - 2d / 3) < .001,
                "Workspace capture includes nested orientation and splitter proportions");
            Check(Probe.PersistWorkspaceNow(), "Split layouts are persisted in the owned workspace");
            Capture("PaneNested");
            Probe.RequestExit(); Probe = null;
            await Open();
            A = Probe!.Tabs.Single(Page => Page.TabAlias == "Workspace");
            C = Probe.Tabs.Single(Page => Page.TabAlias == "Projects");
            D = Probe.Tabs.Single(Page => Page.TabAlias == "Reference");
            Check(Probe.Panes.Count == 3 && Probe.Panes.All(Pane => Pane.Selected!.IsVisible) && Probe.ActiveTab == C && C.IsTabPinned
                && Probe.CaptureWorkspace()!.Layout!.First!.Ratio == State.Layout!.First!.Ratio,
                $"Reopening restores panes, ratios, per-pane selection, pin state and the active pane (panes={Probe.Panes.Count}, visible={string.Join(',', Probe.Panes.Select(Pane => Pane.Selected!.IsVisible))}, active={Probe.ActiveTab?.TabAlias}, pinned={C.IsTabPinned}, ratio={Probe.CaptureWorkspace()!.Layout!.First!.Ratio:R}, expected={State.Layout!.First!.Ratio:R})");
            Extra = Probe.Tabs.Single(Page => Page.TabAlias == "Left alternate");
            Check(!A.SidebarPanel.IsVisible && C.SidebarPanel.IsVisible
                && Probe.CaptureWorkspace()!.Layout!.First!.First!.ShowSidebar == false,
                "Workspace recovery keeps each pane's tree visibility");
            Probe.SelectTab(Extra);
            await Extra.WaitUntilReadyAsync(); await Settle();
            Check(!Extra.SidebarPanel.IsVisible && C.SidebarPanel.IsVisible,
                "A deferred tab uses its restored pane's hidden tree state");
            Probe.CloseTab(Extra);
            Probe.SelectTab(C);
            await Settle();
            Capture("PaneRestored");
            var Source = Probe.ActivePane;
            var OriginalPaneOrder = Probe.Panes.ToArray();
            var OriginalTabOrder = Probe.Tabs.ToArray();
            var Nested = (Grid)A.Parent;
            var Placement = DetachedTabWindow.ReadBounds(new System.Windows.Interop.WindowInteropHelper(Probe).Handle)!.Value;
            var Move = new MainWindow.TabWindowMove(C);
            var Detached = Move.Detach(Placement, DeferPage: true);
            try
            {
                Check(Probe.Panes.Count == 2 && !Probe.Panes.Contains(Source) && C.Parent is null && Detached.IsVisible,
                    "Tearing out the last tab collapses its split before mounting the page in the dragged window");
            }
            finally { Move.Finish(Commit: false); }
            Check(Probe.Panes.SequenceEqual(OriginalPaneOrder) && Probe.Tabs.SequenceEqual(OriginalTabOrder)
                && Probe.ActivePane == Source && Source.Selected == C && C.IsTabPinned && !Detached.IsVisible
                && ReferenceEquals(A.Parent, Nested) && Probe.CaptureWorkspace()!.Layout!.First!.Ratio == State.Layout!.First!.Ratio,
                "Cancelling the tear-out restores the pane tree, splitter ratio, active tab and pin state");
            await Settle();
            Probe.SelectTab(A); Target = Probe.ActivePane;
            Drag = Begin(C);
            Check(Probe.CompleteTabDrop(Drag, false, new Point(Target.NormalTabRow.ActualWidth - 4, 8)), "A tab can move onto another pane's tab strip");
            Probe.ActiveTabDrag = null; await Settle();
            Check(Probe.Panes.Count == 2 && ReferenceEquals(C.Parent, A.Parent) && !C.IsTabPinned && !Probe.Panes.Contains(Source),
                "Moving the last tab to another strip merges its empty pane and updates the pin state");
            Check(!C.SidebarPanel.IsVisible && D.SidebarPanel.IsVisible, "A moved tab adopts its destination pane's tree visibility");
            Probe.SelectTab(D); D.OperationBusy = true;
            Check(Probe.CloseTab(D) && Probe.Panes.Count == 1, "Closing the last nested tab, even during a file operation, restores a single full workspace");
            D.OperationBusy = false;
            await Settle();
            // Leave a clean two-pane example as the release preview.
            Probe.SelectTab(C); Drag = Begin(C); Target = Probe.ActivePane;
            Check(Probe.CompleteSplitDrop(Drag, Target, At(Target, MainWindow.PaneDock.Right)), "The final preview uses the tested two-pane release");
            Probe.ActiveTabDrag = null; await Settle();
            C.SidebarToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            Check(C.SidebarPanel.IsVisible && !A.SidebarPanel.IsVisible, "Showing the tree in the right pane leaves the left pane hidden");
            Capture("PaneReleasePreview");
            var Invalid = Probe.CaptureWorkspace()!;
            Invalid.Layout!.First!.Tabs.Add(Invalid.Layout.Second!.Tabs[0]);
            Probe.RequestExit(); Probe = null;
            await Open(Invalid);
            Check(Probe!.Panes.Count == 1 && Probe.Tabs.Count == 2 && Probe.Tabs.All(Page => ReferenceEquals(Page.Parent, Probe.TabPages)),
                "An invalid or duplicated pane layout safely falls back to the complete flat tab list");
            var LegacyLeft = State.Layout!.First!.First!;
            LegacyLeft.ShowSidebar = null;
            foreach (var Index in LegacyLeft.Tabs) State.Tabs[Index].Settings.ShowSidebar = Index != LegacyLeft.ActiveTab;
            Probe.RequestExit(); Probe = null;
            await Open(State);
            Extra = Probe!.Tabs.Single(Page => Page.TabAlias == "Left alternate");
            Probe.SelectTab(Extra);
            await Extra.WaitUntilReadyAsync(); await Settle();
            Check(!Extra.SidebarPanel.IsVisible, "Older workspaces initialize the pane from its selected tab's saved tree visibility");
            A = Probe.Tabs.Single(Page => Page.TabAlias == "Workspace");
            C = Probe.Tabs.Single(Page => Page.TabAlias == "Projects");
            Extra.ChangeSidebarVisibilitySharing(false);
            Extra.SidebarToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            Check(Extra.SidebarPanel.IsVisible && !A.SidebarShown && C.SidebarPanel.IsVisible,
                "Turning sharing off allows tabs in one pane to keep different tree visibility");
            Probe.SelectTab(A);
            await Settle();
            Check(!A.SidebarPanel.IsVisible && Extra.SidebarShown && Probe.PersistWorkspaceNow(),
                "Switching tabs in per-tab mode restores that tab's own tree visibility");
            Probe.RequestExit(); Probe = null;
            await Open();
            A = Probe!.Tabs.Single(Page => Page.TabAlias == "Workspace");
            C = Probe.Tabs.Single(Page => Page.TabAlias == "Projects");
            Extra = Probe.Tabs.Single(Page => Page.TabAlias == "Left alternate");
            Probe.SelectTab(Extra);
            await Extra.WaitUntilReadyAsync(); await Settle();
            Check(!Probe.ShareSidebarVisibilityInPane && !A.SidebarShown && Extra.SidebarPanel.IsVisible,
                "Reopening preserves independent tab visibility while sharing is off");
            Probe.SelectTab(C);
            C.SidebarToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Probe.SelectTab(Extra);
            Extra.ChangeSidebarVisibilitySharing(true);
            await Settle();
            Check(A.SidebarShown && Extra.SidebarPanel.IsVisible && !C.SidebarPanel.IsVisible,
                "Reenabling sharing adopts the selected tab's tree visibility independently in each pane");
        }
        finally { if (Probe is not null) { Probe.ActiveTabDrag = null; foreach (var Page in Probe.Tabs) Page.OperationBusy = false; Probe.RequestExit(); } }
    }
}

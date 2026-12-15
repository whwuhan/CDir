using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Localization;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunTabContextMenuSmokeChecksAsync(List<string> Passed)
    {
        var InitialLanguage = LanguageService.CurrentLanguage;
        var InitialFonts = new Dictionary<string, double>(this.Settings.FontSizes!);
        var SettingsFile = Path.Combine(AppMain.SmokeRoot!, "TabMenus-" + Guid.NewGuid().ToString("N") + ".json");
        MainWindow? Probe = null;
        ContextMenu? OpenedMenu = null;
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Tab context menu check failed: " + Name);
            Passed.Add(Name);
        }
        async Task<ContextMenu> Open(ExplorerTab Page)
        {
            if (OpenedMenu is not null) OpenedMenu.IsOpen = false;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Probe!.UpdateLayout();
            var Header = Probe.Headers.Single(Header => ReferenceEquals(Header.Page, Page));
            var HeaderItems = Probe.PinnedHeaders.Contains(Header) ? Probe.PinnedTabHeaders : Probe.TabHeaders;
            var Presenter = (ContentPresenter)HeaderItems.ItemContainerGenerator.ContainerFromItem(Header);
            var Surface = FindVisualChild<Border>(Presenter)!;
            var Menu = Surface.ContextMenu;
            Menu.StaysOpen = true;
            Menu.PlacementTarget = Surface;
            Menu.Placement = PlacementMode.Bottom;
            Menu.IsOpen = true;
            OpenedMenu = Menu;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Menu.UpdateLayout();
            Check(Menu.IsVisible, "The tab context menu opens for the right-clicked tab");
            return Menu;
        }
        static MenuItem Command(ContextMenu Menu, string Key) => Menu.Items.OfType<MenuItem>().Single(Item => Item.Tag?.ToString() == Key);
        async Task Invoke(ExplorerTab Page, string Key)
        {
            var Menu = await Open(Page);
            var Item = Command(Menu, Key);
            Check(Item.IsEnabled, "Tab menu command is available: " + Key);
            Menu.IsOpen = false;
            Item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        }
        async Task<ExplorerTab> Add()
        {
            var Page = Probe!.AddTab();
            await Page.WaitUntilReadyAsync();
            return Page;
        }
        PathMark HeaderMark(ExplorerTab Page)
        {
            Probe!.UpdateLayout();
            var Header = Probe.Headers.Single(Header => ReferenceEquals(Header.Page, Page));
            var Items = Probe.PinnedHeaders.Contains(Header) ? Probe.PinnedTabHeaders : Probe.TabHeaders;
            return FindVisualChild<PathMark>((ContentPresenter)Items.ItemContainerGenerator.ContainerFromItem(Header))!;
        }
        async Task WaitForMark(ExplorerTab Page, int Color, string Message)
        {
            var Deadline = Environment.TickCount64 + 5000;
            while (HeaderMark(Page).MarkColor != Color && Environment.TickCount64 < Deadline) await Task.Delay(15);
            Check(HeaderMark(Page).MarkColor == Color, Message);
        }
        void CheckCompact(ContextMenu Menu, double FontSize)
        {
            var Items = Menu.Items.OfType<MenuItem>().Where(Item => Item.Tag is string).ToArray();
            var Width = Items.Max(Item => new FormattedText(Item.Header.ToString()!, LanguageService.Culture, Item.FlowDirection,
                new Typeface(Item.FontFamily, Item.FontStyle, Item.FontWeight, Item.FontStretch), Item.FontSize,
                Item.Foreground, VisualTreeHelper.GetDpi(Item).PixelsPerDip).WidthIncludingTrailingWhitespace);
            Check(Items.All(Item => Item.FontSize == FontSize && Item.ActualHeight <= FontSize * 1.4 + 8)
                && Menu.ActualWidth <= Math.Max(140, Width) + 25,
                "Compact tab menu preserves the configured font and removes excess row padding and icon gutters: " + FontSize);
            Check(Menu.Items.OfType<Separator>().All(Separator => Separator.Margin.Left == 2 && Separator.Margin.Right == 2
                && Separator.ActualWidth >= Items.Max(Item => Item.ActualWidth) - 5),
                "Tab menu separators keep their full compact width at menu font size " + FontSize);
        }
        try
        {
            Check(this.SaveSettings(SettingsFile), "Tab-menu probe uses its own saved settings file");
            Probe = new MainWindow(SettingsFile) { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
            Probe.Show();
            var A = Probe.ActiveTab!;
            await A.WaitUntilReadyAsync();
            var B = await Add();
            var C = await Add();
            var D = await Add();
            var E = await Add();
            var MarkMenu = await Open(C);
            var Colors = (UniformGrid)((MenuItem)MarkMenu.Items[0]).Header;
            Check(Colors.Children.Count == 7 && Colors.ActualHeight <= 24, "The tab menu has one compact color row");
            ((Button)Colors.Children[2]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Services.PathMarks.Get(C.TabPath) == 2 && AppMain.IsInsideSmokeScope(Services.PathMarks.FileName)
                && File.Exists(Services.PathMarks.FileName), "Tab marks persist inside the owned test directory");
            MarkMenu = await Open(C);
            ((Button)((UniformGrid)((MenuItem)MarkMenu.Items[0]).Header).Children[2]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Services.PathMarks.Get(C.TabPath) == -1, "Choosing the active tab color clears the mark");
            var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Tab mark " + Guid.NewGuid().ToString("N"))).FullName;
            var Parent = Directory.CreateDirectory(Path.Combine(Root, "Parent")).FullName;
            var Child = Directory.CreateDirectory(Path.Combine(Parent, "Intermediate", "Child")).FullName;
            var Sibling = Directory.CreateDirectory(Parent + " Other").FullName;
            try
            {
                await A.NavigateAsync(Child, SyncNavigationTree: false);
                await C.NavigateAsync(Sibling, SyncNavigationTree: false);
                PathMarks.Toggle([Root], 1);
                PathMarks.Toggle([Parent], 4);
                await WaitForMark(A, 4, "An inactive tab shows its nearest marked ancestor across an unmarked intermediate folder");
                await WaitForMark(C, 1, "A similarly named sibling only inherits from its actual ancestor");
                Check(PathMarks.Get(Child) == -1, "The inherited tab color does not write a direct mark to the child");
                Probe.SetTabPinned(A, true);
                PathMarks.Toggle([Child], 6);
                await WaitForMark(A, 6, "A pinned tab displays its direct mark ahead of inherited colors");
                PathMarks.Toggle([Child], 6);
                await WaitForMark(A, 4, "Clearing the tab's direct mark restores its nearest ancestor's color");
                PathMarks.Toggle([Parent], 4);
                await WaitForMark(A, 1, "Clearing the nearest ancestor falls back to the next marked ancestor");
                PathMarks.Toggle([Root], 1);
                await WaitForMark(A, -1, "Clearing the last ancestor removes the inherited tab color");
                PathMarks.Toggle([Parent], 4);
                await WaitForMark(A, 4, "Adding an ancestor mark updates the open tab");
                await A.NavigateAsync(Sibling, SyncNavigationTree: false);
                await WaitForMark(A, -1, "Navigating outside a marked subtree clears the inherited color");
            }
            finally
            {
                Probe.SetTabPinned(A, false);
                foreach (var Path in new[] { Child, Parent, Root })
                    if (PathMarks.Get(Path) is var Color && Color >= 0) PathMarks.Toggle([Path], Color);
            }
            foreach (var Language in LanguageService.SupportedLanguages)
            {
                E.ChangeLanguage(Language.Code, Persist: false);
                var Menu = await Open(C);
                Check(Menu.Items.Cast<object>().Skip(1).Select(Item => Item is MenuItem Action ? Action.Tag?.ToString() : "Separator")
                    .SequenceEqual(new[] { "RenameTab", "Separator", "CloseRightTabs", "CloseLeftTabs", "CloseOtherTabs", "Separator", "CloseTab" })
                    && Menu.Items.OfType<MenuItem>().Skip(1).All(Item => Item.Header?.ToString() == LanguageService.Text((string)Item.Tag)),
                    Language.Code + " displays Rename, separator, Close Right, Close Left, Close Others, separator and Close in order: "
                    + string.Join(" | ", Menu.Items.OfType<MenuItem>().Select(Item => Item.Tag + "=" + Item.Header)));
                CheckCompact(Menu, InitialFonts["Menus"]);
                if (Language.Code == "en-US" && AppMain.ScreenshotPath is { } Preview)
                {
                    var Bitmap = new RenderTargetBitmap((int)Math.Ceiling(Menu.ActualWidth), (int)Math.Ceiling(Menu.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    Bitmap.Render(Menu);
                    var Encoder = new PngBitmapEncoder();
                    Encoder.Frames.Add(BitmapFrame.Create(Bitmap));
                    using var Stream = File.Create(Path.Combine(Path.GetDirectoryName(Preview)!, "TabContextMenu.png"));
                    Encoder.Save(Stream);
                }
                Menu.IsOpen = false;
            }
            E.ChangeLanguage(InitialLanguage, Persist: false);
            Check(E.ChangeUIFontSize("Menus", 20), "The tab menu retains the normal menu font setting");
            CheckCompact(await Open(C), 20);
            OpenedMenu!.IsOpen = false;
            E.ChangeUIFontSize("Menus", InitialFonts["Menus"]);
            await Invoke(C, "CloseRightTabs");
            Check(Probe.Tabs.SequenceEqual(new[] { A, B, C }) && ReferenceEquals(Probe.ActiveTab, C)
                && D.WindowClosed && E.WindowClosed && !D.RefreshTimer.IsEnabled && !E.DriveUsageTimer.IsEnabled,
                "Close Right uses the clicked tab as anchor, closes every right neighbor and releases their resources");
            var FirstMenu = await Open(A);
            Check(!Command(FirstMenu, "CloseLeftTabs").IsEnabled && Command(FirstMenu, "CloseRightTabs").IsEnabled,
                "The first tab disables Close Left while keeping Close Right available");
            var LastMenu = await Open(C);
            Check(!Command(LastMenu, "CloseRightTabs").IsEnabled && Command(LastMenu, "CloseLeftTabs").IsEnabled,
                "The last tab disables Close Right while keeping Close Left available");
            await Invoke(C, "CloseLeftTabs");
            Check(Probe.Tabs.Count == 1 && ReferenceEquals(Probe.ActiveTab, C) && A.WindowClosed && B.WindowClosed,
                "Close Left removes every left neighbor and preserves the clicked tab");
            var SingleMenu = await Open(C);
            Check(new[] { "CloseRightTabs", "CloseLeftTabs", "CloseOtherTabs" }.All(Key => !Command(SingleMenu, Key).IsEnabled)
                && Command(SingleMenu, "CloseTab").IsEnabled,
                "A lone tab disables empty bulk operations and keeps Close Tab available");
            SingleMenu.IsOpen = false;
            var Middle = await Add();
            var Right = await Add();
            Right.OperationBusy = true;
            await Invoke(C, "CloseRightTabs");
            Check(Probe.Tabs.SequenceEqual(new[] { C }) && Middle.WindowClosed && Right.WindowClosed,
                "Bulk close also closes tabs whose file operations keep running");
            Right.OperationBusy = false;
            Middle = await Add();
            Right = await Add();
            Probe.SelectTab(C);
            await Invoke(Middle, "CloseOtherTabs");
            Check(Probe.Tabs.Count == 1 && ReferenceEquals(Probe.ActiveTab, Middle) && C.WindowClosed && Right.WindowClosed,
                "Close Others preserves only the clicked tab, including when that tab was inactive");
            var Pinned = await Add();
            Probe.SetTabPinned(Pinned, true);
            Pinned.OperationBusy = true;
            var Unpinned = await Add();
            await Invoke(Middle, "CloseOtherTabs");
            Check(Probe.Tabs.SequenceEqual(new[] { Pinned, Middle }) && Unpinned.WindowClosed && !Pinned.WindowClosed
                && ReferenceEquals(Probe.ActiveTab, Middle),
                "Close Others preserves pinned tabs, ignores their busy state and closes only other unpinned tabs");
            var NoOthers = await Open(Middle);
            Check(!Command(NoOthers, "CloseOtherTabs").IsEnabled, "Close Others is disabled when every other tab is pinned");
            NoOthers.IsOpen = false;
            var ExtraUnpinned = await Add();
            await Invoke(Pinned, "CloseOtherTabs");
            Check(Probe.Tabs.Count == 1 && ReferenceEquals(Probe.ActiveTab, Pinned) && Middle.WindowClosed && ExtraUnpinned.WindowClosed,
                "Close Others on a pinned anchor closes all unpinned tabs and preserves that anchor");
            Pinned.OperationBusy = false;
            Probe.SetTabPinned(Pinned, false);
            Middle = Pinned;
            var Survivor = await Add();
            await Invoke(Middle, "CloseTab");
            Check(Probe.Tabs.Count == 1 && Middle.WindowClosed && ReferenceEquals(Probe.ActiveTab, Survivor),
                "Close Tab closes the clicked inactive tab without disturbing the active survivor");
            var Current = await Add();
            await Invoke(Current, "CloseTab");
            Check(Current.WindowClosed && ReferenceEquals(Probe.ActiveTab, Survivor),
                "Close Tab selects the surviving neighbor when the clicked tab was active");
            Survivor.ChangeExitOnClose(false);
            await Invoke(Survivor, "CloseTab");
            Check(!Survivor.WindowClosed && !Probe.IsVisible && Probe.TrayIcon?.IsVisible == true
                && Probe.Tabs.Count == 1 && ReferenceEquals(Probe.ActiveTab, Survivor)
                && this.HostWindow.IsVisible && !this.WindowClosed,
                "Closing the final tab from its menu hides to the tray and preserves the tab without affecting another window");
        }
        finally
        {
            if (OpenedMenu is not null) OpenedMenu.IsOpen = false;
            if (Probe is not null)
            {
                foreach (var Page in Probe.Tabs) Page.OperationBusy = false;
                Probe.RequestExit();
            }
            this.Settings.FontSizes = InitialFonts;
            this.ApplyUIFonts();
            this.ChangeLanguage(InitialLanguage, Persist: false);
            File.Delete(SettingsFile);
        }
    }
}

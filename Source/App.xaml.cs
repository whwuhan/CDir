using CDir.UI;
using CDir.Services;
using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CDir.Localization;

namespace CDir;

public partial class AppMain : Application
{
    internal static CDir.Models.WorkspaceState? StartupWorkspace { get; private set; }
    public static string? StartupPath { get; private set; }
    public static string? ScreenshotPath { get; private set; }
    public static bool SmokeTest { get; private set; }
    public static string SmokeGroup { get; private set; } = "navigation";
    public static string? SmokeRoot { get; private set; }

    internal static readonly SvnRecursiveQueries SharedSvnQueries = new();

    private InstanceWorkspaceService? InstanceService;
    private WorkspaceRecoveryMonitor? WorkspaceRecovery;
    private System.Windows.Threading.DispatcherTimer? RecoveryTimer;

    protected override void OnExit(ExitEventArgs E)
    {
        this.RecoveryTimer?.Stop();
        this.WorkspaceRecovery?.Dispose();
        this.InstanceService?.Dispose();
        SharedSvnQueries.Stop();
        base.OnExit(E);
    }

    protected override async void OnStartup(StartupEventArgs E)
    {
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), "CDirRecovery.exe", StringComparison.OrdinalIgnoreCase)
            && E.Args.FirstOrDefault() != WorkspaceRecoveryMonitor.WatchArgument)
        {
            Shutdown(2);
            return;
        }
        if (E.Args.FirstOrDefault() is WorkspaceRecoveryMonitor.WatchArgument or WorkspaceRecoveryMonitor.TestParentArgument)
        {
            try
            {
                if (E.Args is [WorkspaceRecoveryMonitor.WatchArgument, var Name, var Parent, var Started, var TestRoot]
                    && int.TryParse(Parent, out var ParentId) && long.TryParse(Started, out var StartedTicks))
                {
                    var Root = TestRoot.Length == 0
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDir")
                        : VerifyRecoveryTestRoot(TestRoot);
                    await WorkspaceRecoveryMonitor.WatchAsync(Name, ParentId, StartedTicks, Path.Combine(Root, "Settings.json.workspace.json"));
                }
                else if (E.Args is [WorkspaceRecoveryMonitor.TestParentArgument, var Root, var Ready, var ExitMode])
                    await WorkspaceRecoveryMonitor.RunTestParentAsync(VerifyRecoveryTestRoot(Root), Ready, ExitMode == "normal");
                else throw new ArgumentException("Invalid workspace recovery arguments.");
                Shutdown(0);
            }
            catch (Exception Error) when (Error is ArgumentException or IOException or UnauthorizedAccessException
                or InvalidOperationException or TimeoutException or OperationCanceledException)
            {
                Console.Error.WriteLine(Error.Message);
                Shutdown(1);
            }
            return;
        }
        TabExchange.Receipt? Incoming = null;
        try
        {
            // Apply test-only scheduling before constructing controls or starting background workers.
            if (E.Args.Contains("--smoke-test", StringComparer.Ordinal))
            {
                if (Environment.GetEnvironmentVariable("CDIR_QUIET_RUNNER") != "1")
                    throw new InvalidOperationException("Run UI checks through Source/Scripts/Test.ps1 -UIGroup navigation.");
                EnterSmokeBackgroundMode();
            }
            else if (!E.Args.Contains("--take-tab", StringComparer.Ordinal)) UserEnvironmentService.Apply();
            TaskbarService.InitializeIdentity();
            base.OnStartup(E);
            var GroupSpecified = false;
            int? CloneFrom = null;
            Guid? Ticket = null;
            for (var I = 0; I < E.Args.Length; I++)
            {
                if (E.Args[I] == "--screenshot" && I + 1 < E.Args.Length) ScreenshotPath = System.IO.Path.GetFullPath(E.Args[++I]);
                else if (E.Args[I] == "--take-tab" && I + 1 < E.Args.Length) Ticket = Guid.ParseExact(E.Args[++I], "N");
                else if (E.Args[I] == "--clone-from" && I + 1 < E.Args.Length) CloneFrom = int.Parse(E.Args[++I]);
                else if (E.Args[I] == "--smoke-test") SmokeTest = true;
                else if (E.Args[I] == "--smoke-group")
                {
                    if (++I >= E.Args.Length) throw new ArgumentException("--smoke-group requires a group name");
                    SmokeGroup = E.Args[I];
                    GroupSpecified = true;
                }
                else if (!E.Args[I].StartsWith("--")) StartupPath = E.Args[I];
            }
            if (GroupSpecified && !SmokeTest) throw new ArgumentException("--smoke-group requires --smoke-test");
            if (SmokeGroup is not ("transfer" or "selection" or "lifecycle" or "tabs" or "panes" or "navigation" or "sidebar" or "address" or "operations" or "columns" or "view-zoom" or "grouping" or "fonts" or "search" or "language" or "shortcuts" or "shell-icons" or "version-control" or "terminal" or "all"))
                throw new ArgumentException("Unknown smoke group: " + SmokeGroup);
            if (!SmokeTest && ScreenshotPath is null && Ticket.HasValue)
            {
                var Receiving = TabExchange.ReceiveAsync(Ticket.Value);
                UserEnvironmentService.Apply();
                Incoming = await Receiving;
                StartupWorkspace = Incoming.State;
                StartupPath = null;
            }
            else if (!SmokeTest && Ticket.HasValue) UserEnvironmentService.Apply();
            if (!SmokeTest && ScreenshotPath is null && StartupPath is null && !Ticket.HasValue)
            {
                var Peers = await Task.Run(InstanceWorkspaceService.Peers);
                StartupWorkspace = await InstanceWorkspaceService.ReadStartupWorkspaceAsync(Peers, CloneFrom);
            }
            if (SmokeTest)
            {
                RecordSmokeProgress("Preparing owned test scope");
                PrepareSmokeScope();
                if (Ticket.HasValue && int.TryParse(Environment.GetEnvironmentVariable("CDIR_TAB_TEST_PARENT"), out var Parent))
                {
                    using var Receipt = await TabExchange.ReceiveAsync(Ticket.Value, Parent);
                    var Saved = Receipt.State.Tabs.Single();
                    // Restore the received view against the child's own fixture.
                    if (Saved.Settings.LastPath is { } SentPath && StartupPath is { } Fixture
                        && Saved.Settings.FolderGroupings is { } Groupings && Groupings.Remove(SentPath, out var Grouping))
                        Groupings[Fixture] = Grouping;
                    Saved.Settings.LastPath = StartupPath;
                    var Window = new MainWindow(Path.Combine(SmokeRoot!, "TabTransferSettings.json"),
                        RestoreWorkspace: true, InitialWorkspace: Receipt.State, IncomingTab: true)
                        { ShowActivated = false, ShowInTaskbar = false };
                    this.MainWindow = Window;
                    Window.Show();
                    await Window.WorkspaceRestored;
                    var Current = Window.ActiveTab!.CaptureWorkspaceTab();
                    if (!Window.RestoredIncomingTab || Current.Alias != "A" || Current.IsPinned != Saved.IsPinned
                        || Current.Sort != Saved.Sort || Current.Descending != Saved.Descending || Current.Group != Saved.Group
                        || Current.GroupDescending != Saved.GroupDescending || Current.Search != Saved.Search
                        || Current.Settings.FileView != Saved.Settings.FileView
                        || !Current.ColumnWidths.TryGetValue(nameof(Models.FileEntry.Name), out var Width)
                        || Math.Abs(Width - Saved.ColumnWidths[nameof(Models.FileEntry.Name)]) > 1)
                        throw new InvalidDataException($"The child window did not restore the received tab view "
                            + $"(restored={Window.RestoredIncomingTab}, alias={Current.Alias}, sort={Current.Sort}/{Saved.Sort}, "
                            + $"group={Current.Group}/{Saved.Group}, filter={Current.Search}/{Saved.Search}, "
                            + $"view={Current.Settings.FileView}/{Saved.Settings.FileView}, name width={Current.ColumnWidths.GetValueOrDefault(nameof(Models.FileEntry.Name))}).");
                    await Receipt.ConfirmAsync();
                    Shutdown(0);
                    return;
                }
                Exit += (_, _) => StartupService.CleanupSmokeRegistration();
            }
        }
        catch (Exception Error) when (Error is ArgumentException or FormatException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine("Cannot start UI checks: " + Error.Message);
            Shutdown(2);
            return;
        }
        DispatcherUnhandledException += (_, Args) =>
        {
            if (SmokeTest)
            {
                if (ScreenshotPath is not null) System.IO.File.WriteAllText(ScreenshotPath + ".error.txt", Args.Exception.ToString());
                else Console.Error.WriteLine(Args.Exception);
                Shutdown(1);
            }
            else
            {
                if (ScreenshotPath is null) CDir.UI.MainWindow.UserWindows().FirstOrDefault()?.PersistInterruptedWorkspace();
                MessageBox.Show(Args.Exception.Message, LanguageService.Text("AppErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Args.Handled = true;
        };
        if (!SmokeTest && ScreenshotPath is null)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, Args) =>
            {
                if (!Args.IsTerminating || this.Dispatcher.HasShutdownStarted) return;
                try
                {
                    this.Dispatcher.Invoke(() => { CDir.UI.MainWindow.UserWindows().FirstOrDefault()?.PersistInterruptedWorkspace(); },
                        System.Windows.Threading.DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(1));
                }
                catch (Exception Error) when (Error is TimeoutException or OperationCanceledException or InvalidOperationException) { }
            };
        }
        RecordSmokeProgress("Constructing main window");
        SessionEnding += (_, _) =>
        {
            var Primary = CDir.UI.MainWindow.UserWindows().FirstOrDefault();
            foreach (var Window in this.Windows.OfType<MainWindow>().ToArray())
                Window.PersistSessionEndingWorkspace(Capture: ReferenceEquals(Primary, Window));
        };
        WindowAppearance.Initialize();
        ScrollInteraction.Initialize();
        if (!SmokeTest && ScreenshotPath is null && StartupWorkspace is null)
        {
            try
            {
                var Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                StartupService.ApplyDefaultForNewProfile(Path.Combine(Local, "CDir", "Settings.json"),
                    Path.Combine(Local, "DocReader", "Settings.json"), Path.Combine(Local, "ClearPath", "Settings.json"));
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Trace.TraceWarning("Could not apply the default sign-in preference: {0}", Error.Message);
            }
        }
        var InitialWindow = new MainWindow(null, RestoreWorkspace: true, IncomingTab: Incoming is not null);
        this.MainWindow = InitialWindow;
        if (SmokeTest)
        {
            this.MainWindow.ShowActivated = false;
            this.MainWindow.ShowInTaskbar = false;
        }
        RecordSmokeProgress("Showing main window");
        if (Incoming is not null) ConfirmTab(InitialWindow, Incoming);
        if (!SmokeTest && ScreenshotPath is null)
        {
            this.InstanceService = new InstanceWorkspaceService(
                () => this.Dispatcher.InvokeAsync(() => CDir.UI.MainWindow.CaptureUserWindows(PeerRequest: true)).Task,
                (Handle, X, Y, State) => this.Dispatcher.InvokeAsync(() => CDir.UI.MainWindow.ReceiveNativeTabAsync(Handle, X, Y, State)).Task.Unwrap());
            this.InstanceService.Start(RegisterUserInstance: true);
            this.WorkspaceRecovery = WorkspaceRecoveryMonitor.Start();
            if (this.WorkspaceRecovery is { } Monitor)
            {
                this.RecoveryTimer = new(System.Windows.Threading.DispatcherPriority.ApplicationIdle, this.Dispatcher)
                    { Interval = TimeSpan.FromSeconds(5) };
                this.RecoveryTimer.Tick += (_, _) =>
                {
                    if (System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Released
                        && CDir.UI.MainWindow.CaptureUserWindows() is { } State) Monitor.Offer(State);
                };
                this.RecoveryTimer.Start();
            }
        }
        InitialWindow.Show();
        foreach (var Saved in InitialWindow.RestoredOtherWindows)
            new MainWindow(null, RestoreWorkspace: true, InitialWorkspace: Saved) { ShowActivated = false }.Show();
    }

    private static string VerifyRecoveryTestRoot(string Root)
    {
        var FullPath = Path.GetFullPath(Root);
        var Scope = Environment.GetEnvironmentVariable("CDIR_WORKSPACE_RECOVERY_TEST_SCOPE");
        if (string.IsNullOrEmpty(Scope)) throw new InvalidOperationException("The recovery test scope was not inherited.");
        var Owned = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Scope));
        var Owner = Path.GetFileName(Owned);
        if (Environment.GetEnvironmentVariable("CDIR_QUIET_RUNNER") != "1" || !Owner.StartsWith("CDirSmoke", StringComparison.Ordinal)
            || !Guid.TryParseExact(Owner[9..], "N", out _)
            || !FullPath.StartsWith(Owned + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || File.ReadAllText(Path.Combine(Owned, ".CDirSmokeOwner")) != Owner[9..])
            throw new InvalidOperationException("Workspace recovery checks require an owned test directory.");
        SmokeTest = true;
        SmokeRoot = Owned;
        DurableJsonStore.CheckTestPath(FullPath);
        return FullPath;
    }

    private static async void ConfirmTab(MainWindow Window, TabExchange.Receipt Receipt)
    {
        using (Receipt)
        try
        {
            await WaitForTabWindowFrameAsync(Window);
            await Window.WorkspaceRestored;
            await Window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            if (Window.RestoredIncomingTab && Window.ActiveTab is { } Page && Window.Tabs.Contains(Page) &&
                string.Equals(Page.TabPath, Receipt.State.Tabs[0].Settings.LastPath, StringComparison.OrdinalIgnoreCase))
                await Receipt.ConfirmAsync();
            else Window.DiscardIncomingTab();
        }
        catch (Exception Error)
        {
            Trace.TraceWarning("Could not finish receiving the tab: {0}", Error.Message);
            Window.DiscardIncomingTab();
        }
    }

    internal static async Task WaitForTabWindowFrameAsync(MainWindow Window)
    {
        var FirstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Rendered(object? Sender, EventArgs Args) => FirstFrame.TrySetResult();
        void Closed(object? Sender, EventArgs Args) => FirstFrame.TrySetCanceled();
        Window.ContentRendered += Rendered;
        Window.Closed += Closed;
        try { await FirstFrame.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally
        {
            Window.ContentRendered -= Rendered;
            Window.Closed -= Closed;
        }
    }

    internal static void RecordSmokeProgress(string Stage)
    {
        if (!SmokeTest || ScreenshotPath is null) return;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ScreenshotPath)!);
        File.AppendAllText(ScreenshotPath + ".progress.log", $"{DateTime.UtcNow:O} {Stage}{Environment.NewLine}");
    }

    private static void EnterSmokeBackgroundMode()
    {
        // Keep current-desktop software captures working when its session disconnects.
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);
        // QuietRunner already enforces very-low I/O and idle CPU priority. Entering
        // PROCESS_MODE_BACKGROUND_BEGIN again aggressively trims WPF's working set.
        using var Process = System.Diagnostics.Process.GetCurrentProcess();
        Process.PriorityClass = ProcessPriorityClass.Idle;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
    }

    private static void PrepareSmokeScope()
    {
        if (StartupPath is not null)
            throw new ArgumentException("UI checks create their own test folders; do not pass a browsing path. Use Source/Scripts/Test.ps1.");
        var Id = Guid.NewGuid().ToString("N");
        SmokeRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CDirSmoke" + Id));
        Directory.CreateDirectory(SmokeRoot);
        File.WriteAllText(System.IO.Path.Combine(SmokeRoot, ".CDirSmokeOwner"), Id);
        Environment.SetEnvironmentVariable("TEMP", SmokeRoot);
        Environment.SetEnvironmentVariable("TMP", SmokeRoot);
        StartupPath = Directory.CreateDirectory(System.IO.Path.Combine(SmokeRoot, "Initial")).FullName;
        Directory.CreateDirectory(System.IO.Path.Combine(StartupPath, "child"));
        File.WriteAllText(System.IO.Path.Combine(StartupPath, "Example.txt"), "Owned navigation fixture");
    }

    internal static bool IsInsideSmokeScope(string Path)
    {
        if (SmokeRoot is null) return false;
        var FullPath = System.IO.Path.GetFullPath(Path);
        return string.Equals(System.IO.Path.TrimEndingDirectorySeparator(FullPath), SmokeRoot, StringComparison.OrdinalIgnoreCase)
            || FullPath.StartsWith(SmokeRoot.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

}

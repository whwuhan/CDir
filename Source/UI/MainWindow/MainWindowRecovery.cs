using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class MainWindow
{
    private string? WorkspacePath;
    private SessionWorkspaceStore? SessionStore;
    private bool SessionIsEnding;
    private readonly bool TrackInstances;
    internal bool TabWindowDragActive { get; private set; }
    internal WorkspaceState[] RestoredOtherWindows { get; private set; } = [];
    private DateTimeOffset LastActivatedUtc = DateTimeOffset.UtcNow;
    internal bool MultiInstanceDetected;
    private bool? SaveOnExit;
    private bool CheckingExitPeers;
    internal Func<MessageBoxResult>? ConfirmWorkspaceSave;
    private readonly Dictionary<string, string?> SharedStateBaselines = new(StringComparer.OrdinalIgnoreCase);
    private string? SharedSettingsPath;
    internal int WorkspaceWriteCount { get; private set; }
    internal int WorkspaceCaptureCount { get; private set; }

    internal static MainWindow[] UserWindows() => Application.Current.Windows.OfType<MainWindow>()
        .Where(Window => Window.TrackInstances && !Window.WorkspaceClosed && !(Window.TabWindowDragActive && Window.Tabs.Count == 0))
        .OrderByDescending(Window => Window.LastActivatedUtc).ToArray();

    internal static WorkspaceState? CaptureUserWindows(bool PeerRequest = false)
    {
        var Windows = UserWindows();
        if (PeerRequest) foreach (var Window in Windows) Window.MultiInstanceDetected = true;
        return CaptureWindowGroup(Windows);
    }

    internal static WorkspaceState? CaptureWindowGroup(IEnumerable<MainWindow> Windows)
    {
        var States = Windows.Select(Window => Window.CaptureWorkspace()).ToArray();
        if (States.Length == 0 || States.Any(State => State is null)) return null;
        var Primary = States[0]!;
        if (States.Length > 1) Primary.OtherWindows = States.Skip(1).Select(State => State!).ToList();
        return Primary;
    }

    private WorkspaceState? CapturePersistentWorkspace() => this.TrackInstances ? CaptureUserWindows() : this.CaptureWorkspace();

    private void StartDetachedWindowPersistence()
    {
        this.MultiInstanceDetected = UserWindows().Any(Window => Window.MultiInstanceDetected);
        this.InitializeWorkspace(null, Restore: true, InitialWorkspace: null, LiveTab: true);
        this.EnsureTrayIcon();
        this.StartWorkspaceTimer();
    }

    private static string NormalizeSharedState(string Json, bool Workspace)
    {
        object Value;
        if (Workspace)
        {
            var State = JsonSerializer.Deserialize<WorkspaceState>(Json) ?? throw new JsonException();
            State.LastActivatedUtc = default;
            foreach (var Window in State.OtherWindows ?? []) Window.LastActivatedUtc = default;
            Value = State;
        }
        else Value = JsonSerializer.Deserialize<AppSettings>(Json) ?? throw new JsonException();
        using var Document = JsonDocument.Parse(JsonSerializer.Serialize(Value));
        using var Stream = new MemoryStream();
        using (var Writer = new Utf8JsonWriter(Stream)) Write(Document.RootElement, Writer);
        return System.Text.Encoding.UTF8.GetString(Stream.ToArray());

        static void Write(JsonElement Element, Utf8JsonWriter Writer)
        {
            if (Element.ValueKind == JsonValueKind.Object)
            {
                Writer.WriteStartObject();
                foreach (var Property in Element.EnumerateObject().OrderBy(Property => Property.Name, StringComparer.Ordinal))
                { Writer.WritePropertyName(Property.Name); Write(Property.Value, Writer); }
                Writer.WriteEndObject();
            }
            else if (Element.ValueKind == JsonValueKind.Array)
            {
                Writer.WriteStartArray();
                foreach (var Item in Element.EnumerateArray()) Write(Item, Writer);
                Writer.WriteEndArray();
            }
            else Element.WriteTo(Writer);
        }
    }

    private static string? ReadSharedStateSnapshot(string Path)
    {
        try { return DurableJsonStore.ReadText(Path); }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException) { return null; }
    }

    private string? NormalizeSharedStateSnapshot(string Path, string? Snapshot)
    {
        if (Snapshot is null) return null;
        try { return NormalizeSharedState(Snapshot, Workspace: string.Equals(Path, this.WorkspacePath, StringComparison.OrdinalIgnoreCase)); }
        catch (JsonException) { return null; }
    }

    internal void RecordSharedWrite(string Path, string Json)
    {
        var Windows = this.TrackInstances ? UserWindows() : [this];
        foreach (var Window in Windows)
            if (Window.SharedStateBaselines.ContainsKey(Path)) Window.SharedStateBaselines[Path] = Json;
    }

    private bool HasSharedStateConflict()
    {
        var Pending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (this.SharedSettingsPath is { } SettingsPath && this.ActiveTab is { } Tab)
            Pending[SettingsPath] = NormalizeSharedState(JsonSerializer.Serialize(Tab.CaptureSaveSettings()), Workspace: false);
        if (this.WorkspacePath is { } Path && this.CapturePersistentWorkspace() is { } State)
            Pending[Path] = NormalizeSharedState(JsonSerializer.Serialize(State), Workspace: true);
        return Pending.Any(Item => this.SharedStateBaselines.TryGetValue(Item.Key, out var Baseline)
            && this.NormalizeSharedStateSnapshot(Item.Key, ReadSharedStateSnapshot(Item.Key)) is { } Disk
            && Disk != Item.Value && Disk != this.NormalizeSharedStateSnapshot(Item.Key, Baseline));
    }

    private int PeerProbeActive;
    private long LastPeerProbeAt;

    private void QueuePeerCheck()
    {
        if (!this.TrackInstances || this.MultiInstanceDetected || this.SaveOnExit is not null || this.WorkspaceClosed) return;
        var Now = Environment.TickCount64;
        if (Now - this.LastPeerProbeAt < 3000 || Interlocked.Exchange(ref this.PeerProbeActive, 1) != 0) return;
        this.LastPeerProbeAt = Now;
        _ = Task.Run(() =>
        {
            try { if (InstanceWorkspaceService.Peers().Length > 0) this.MultiInstanceDetected = true; }
            finally { Interlocked.Exchange(ref this.PeerProbeActive, 0); }
        });
    }

    internal bool CanPersistSharedState
    {
        get
        {
            if (this.TabWindowDragActive) return false;
            if (this.SaveOnExit is { } Save) return Save;
            if (this.TrackInstances && !this.MultiInstanceDetected && InstanceWorkspaceService.Peers().Length > 0)
                this.MultiInstanceDetected = true;
            return !this.MultiInstanceDetected;
        }
    }

    private bool CanPersistSharedStateFromTimer()
    {
        if (this.SaveOnExit is { } Save) return Save;
        this.QueuePeerCheck();
        return !this.MultiInstanceDetected;
    }

    private Rect LastFinitePersistenceBounds = Rect.Empty;
    internal bool PersistenceMaximized => this.WindowState == WindowState.Maximized
        || this.WindowState == WindowState.Minimized && this.LastWorkspaceMaximized;

    internal Rect CapturePersistenceBounds()
    {
        var Bounds = this.WindowState == WindowState.Normal ? new Rect(this.Left, this.Top, this.Width, this.Height) : this.RestoreBounds;
        if (!Bounds.IsEmpty && double.IsFinite(Bounds.Left) && double.IsFinite(Bounds.Top)
            && double.IsFinite(Bounds.Width) && double.IsFinite(Bounds.Height) && Bounds.Width > 0 && Bounds.Height > 0)
            this.LastFinitePersistenceBounds = Bounds;
        if (!this.LastFinitePersistenceBounds.IsEmpty) return this.LastFinitePersistenceBounds;
        // Unshown/tearing-down WPF windows may have NaN coordinates or no restore
        // rectangle. Keep persisted geometry finite even before the first capture.
        static double Dimension(double Requested, double Actual, double Default) => double.IsFinite(Requested) && Requested > 0 ? Requested
            : double.IsFinite(Actual) && Actual > 0 ? Actual : Default;
        return new Rect(double.IsFinite(this.Left) ? this.Left : 0, double.IsFinite(this.Top) ? this.Top : 0,
            Dimension(this.Width, this.ActualWidth, DefaultSettings.Current.Width),
            Dimension(this.Height, this.ActualHeight, DefaultSettings.Current.Height));
    }

    internal WorkspaceState? CaptureWorkspace()
    {
        if (this.TabWindowDragActive || this.PendingNativeTab is not null || this.ClosingTabBatch || this.RestoringWorkspace || this.WorkspaceClosed || this.Tabs.Count == 0 || this.Tabs.Any(Tab => !Tab.CanCaptureWorkspaceTab)
            || this.Panes.Any(Pane => Pane.Selected is null || !ReferenceEquals(Pane.Selected.Parent, Pane.TabPages))) return null;
        this.WorkspaceCaptureCount++;
        var Bounds = this.CapturePersistenceBounds();
        return new WorkspaceState
        {
            LastActivatedUtc = this.LastActivatedUtc,
            Left = Bounds.Left, Top = Bounds.Top, Width = Bounds.Width, Height = Bounds.Height,
            Maximized = this.PersistenceMaximized,
            UiZoomPercent = this.UiZoomPercent,
            ActiveTab = Math.Max(0, this.Tabs.IndexOf(this.ActiveTab!)), Tabs = this.Tabs.Select(Tab => Tab.CaptureWorkspaceTab()).ToList(),
            Layout = this.CapturePane(this.LayoutRoot)
        };
    }

    private bool ChooseExitPersistence(bool LiveConflict = false)
    {
        if (this.SaveOnExit is not null) return true;
        if (!LiveConflict && this.CanPersistSharedState) return true;
        if (!LiveConflict && !this.HasSharedStateConflict()) { this.SaveOnExit = true; return true; }
        var Choice = this.ConfirmWorkspaceSave?.Invoke() ?? MessageBox.Show(this,
            CDir.Localization.LanguageService.Text(LiveConflict ? "MultiInstanceLiveSaveQuestion" : "MultiInstanceSaveQuestion"),
            CDir.Localization.LanguageService.Text("SaveWorkspaceTitle"),
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
        if (Choice == MessageBoxResult.Cancel) return false;
        this.SaveOnExit = Choice == MessageBoxResult.Yes;
        return true;
    }

    private bool CheckExitPeers()
    {
        if (this.CheckingExitPeers) return true;
        if (!this.TrackInstances || this.SaveOnExit is not null) return false;
        var Peers = InstanceWorkspaceService.Peers();
        if (Peers.Length == 0) return false;
        _ = this.ConfirmExitWithPeersAsync(Peers);
        return true;
    }

    internal async Task ConfirmExitWithPeersAsync(int[] Peers, Func<int, Task<WorkspaceState?>>? ReadPeer = null)
    {
        this.CheckingExitPeers = true;
        this.MultiInstanceDetected = true;
        try
        {
            // Closing must return before a confirmed exit can call Close again.
            await Dispatcher.Yield(DispatcherPriority.Background);
            ReadPeer ??= InstanceWorkspaceService.ReadAsync;
            var Live = await Task.WhenAll(Peers.Select(ReadPeer));
            if (this.WorkspaceClosed || this.SessionIsEnding || this.TabWindowDragActive || this.OperationsBlockExit) return;
            var Current = this.CapturePersistentWorkspace();
            var LiveConflict = Current is not null && Live.Any(Peer => Peer is { Version: 1, Tabs.Count: > 0 }
                && !SameLiveWorkspaceLayout(Current, Peer));
            if (!this.ChooseExitPersistence(LiveConflict)) return;
        }
        finally { this.CheckingExitPeers = false; }
        this.RequestExit();
    }

    internal static bool SameLiveWorkspaceLayout(WorkspaceState Left, WorkspaceState Right)
    {
        static string Layout(WorkspaceState State) => JsonSerializer.Serialize(new
        {
            State.Width, State.Height, State.Maximized, State.UiZoomPercent,
            State.Layout,
            Tabs = State.Tabs.Select(Tab => new
            {
                Tab.Alias, Tab.IsPinned, Tab.Group, Tab.GroupDescending, Tab.Sort, Tab.Descending,
                Tab.TerminalVisible, Tab.TerminalHeight,
                Columns = Tab.ColumnWidths.OrderBy(Column => Column.Key, StringComparer.Ordinal),
                Settings = NormalizeSharedState(JsonSerializer.Serialize(Tab.Settings), Workspace: false)
            }),
            OtherWindows = State.OtherWindows?.Select(Layout).ToArray() ?? []
        });
        return Layout(Left) == Layout(Right);
    }
    private bool RestoringWorkspace;
    private bool WorkspaceClosed;
    private bool LastWorkspaceMaximized;
    private string? LastWorkspaceHash;
    private DispatcherTimer? WorkspaceTimer;
    internal Task WorkspaceRestored { get; private set; } = Task.CompletedTask;
    internal bool RestoredIncomingTab { get; private set; }
    // Keep directory/tree restoration bounded while still allowing input and
    // painting to proceed between the construction of individual workspaces.
    internal readonly SemaphoreSlim InitialPageReadGate = new(3);
    private readonly Dictionary<bool, Dictionary<string, Task<IReadOnlyList<DirectoryEntry>>>> StartupTreeReads = [];

    internal async Task<IReadOnlyList<DirectoryEntry>> ReadStartupTreeChildrenAsync(string Path, bool ShowHidden,
        Func<IReadOnlyList<DirectoryEntry>> Read)
    {
        if (!this.RestoringWorkspace) return await Task.Run(Read);
        if (!this.StartupTreeReads.TryGetValue(ShowHidden, out var Reads))
            this.StartupTreeReads.Add(ShowHidden, Reads = new(StringComparer.OrdinalIgnoreCase));
        if (Reads.TryGetValue(Path, out var Pending)) return await Pending;
        var Worker = Task.Run(Read);
        Reads.Add(Path, Worker);
        try { return await Worker; }
        finally { Reads.Remove(Path); }
    }

    private WorkspaceState? InitializeWorkspace(string? SettingsFile, bool Restore, WorkspaceState? InitialWorkspace, bool LiveTab = false)
    {
        this.SharedSettingsPath = SettingsFile ?? (AppMain.SmokeTest ? null
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDir", "Settings.json"));
        if (this.SharedSettingsPath is { } SettingsPath) this.SharedStateBaselines[SettingsPath] = ReadSharedStateSnapshot(SettingsPath);
        if (!Restore || AppMain.SmokeTest && SettingsFile is null) return null;
        this.WorkspacePath = (SettingsFile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDir", "Settings.json")) + ".workspace.json";
        this.SessionStore = new SessionWorkspaceStore(this.WorkspacePath);
        // Keep the opening snapshots for exit conflict checks. Canonicalize only when comparing.
        this.SharedStateBaselines[this.WorkspacePath] = ReadSharedStateSnapshot(this.WorkspacePath);
        if (LiveTab) return null;
        this.RestoringWorkspace = true;
        if (!AppMain.SmokeTest && AppMain.StartupPath is not null) return null;
        var Saved = InitialWorkspace ?? (SettingsFile is null ? AppMain.StartupWorkspace : null)
            ?? this.SessionStore.ReadLatest() ?? DurableJsonStore.Read<WorkspaceState>(this.WorkspacePath);
        static bool Valid(WorkspaceState? State) => State is { Version: 1, Tabs.Count: > 0 }
            && State.Tabs.All(Tab => Tab is not null && Tab.Settings is not null);
        if (!Valid(Saved)) return null;
        if (this.TrackInstances && InitialWorkspace is null && Saved!.OtherWindows is { } Others)
            this.RestoredOtherWindows = Others.Where(Valid).ToArray();
        return Saved;
    }

    private async Task RestoreWorkspaceAsync(WorkspaceState? Saved, bool IncomingTab)
    {
        try
        {
            if (Saved is not null)
            {
                var ActiveIndex = Math.Clamp(Saved.ActiveTab, 0, Saved.Tabs.Count - 1);
                var Initial = this.ActiveTab!;
                var StateGate = new SemaphoreSlim(3);
                async Task RestoreState(ExplorerTab Page, WorkspaceTabState State)
                {
                    await StateGate.WaitAsync();
                    try
                    {
                        if (this.WorkspaceClosed) return;
                        var Restored = await Page.RestoreWorkspaceTabAsync(State, PreserveColumnWidths: IncomingTab);
                        if (IncomingTab) this.RestoredIncomingTab = Restored;
                    }
                    finally { StateGate.Release(); }
                }
                var Pending = new List<Task> { RestoreState(Initial, Saved.Tabs[ActiveIndex]) };
                await Initial.WaitUntilReadyAsync();
                if (this.WorkspaceClosed) return;
                var Roots = Initial.CloneRootEntries();
                var Indices = new Dictionary<ExplorerTab, int> { [Initial] = ActiveIndex };
                var Created = new Dictionary<int, ExplorerTab> { [ActiveIndex] = Initial };
                var Visible = new List<int>();
                var Owners = new Dictionary<int, int>();
                var CanPreparePanes = Saved.Layout?.Split is not null && ValidPaneLayout(Saved.Layout, Saved.Tabs.Count);
                var PanesPrepared = false;
                void VisibleTabs(WorkspacePaneState? Node)
                {
                    if (Node is null) return;
                    if (Node.Split is null)
                    {
                        if (Node.ActiveTab >= 0 && Node.ActiveTab < Saved.Tabs.Count) Visible.Add(Node.ActiveTab);
                        if (CanPreparePanes) foreach (var Index in Node.Tabs) Owners[Index] = Node.ActiveTab;
                        return;
                    }
                    VisibleTabs(Node.First); VisibleTabs(Node.Second);
                }
                if (CanPreparePanes) VisibleTabs(Saved.Layout);
                WorkspacePaneState ReadyLayout(WorkspacePaneState Node)
                {
                    if (Node.Split is null) return new WorkspacePaneState
                    {
                        Tabs = Node.Tabs.Where(Created.ContainsKey).Select(Index => this.Tabs.IndexOf(Created[Index])).ToList(),
                        ActiveTab = this.Tabs.IndexOf(Created[Node.ActiveTab]),
                        ShowSidebar = Node.ShowSidebar
                    };
                    return new WorkspacePaneState { Split = Node.Split, Ratio = Node.Ratio,
                        First = ReadyLayout(Node.First!), Second = ReadyLayout(Node.Second!) };
                }
                var Order = Visible.Concat(Enumerable.Range(0, Saved.Tabs.Count)).Distinct().Where(Index => Index != ActiveIndex);
                foreach (var Index in Order)
                {
                    // A constructor touches WPF controls. Yield before the next
                    // one instead of monopolizing the UI thread for a whole session.
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                    if (this.WorkspaceClosed) return;
                    var State = Saved.Tabs[Index];
                    var Deferred = !Visible.Contains(Index);
                    var Page = new ExplorerTab(this,
                        InitialRoots: Deferred ? null : Roots.Select(Root => Root.CloneRootEntry()).ToArray(), RefreshInheritedRoots: false,
                        InitialWorkspace: State, DeferWorkspace: Deferred);
                    this.ApplyCurrentUIPreferences(Page);
                    Page.SetTabAlias(State.Alias ?? ""); Page.SetTabPinned(State.IsPinned);
                    var Slot = this.Tabs.Count(Tab => Indices.TryGetValue(Tab, out var Position) && Position < Index);
                    Indices[Page] = Index;
                    Created[Index] = Page;
                    var Owner = PanesPrepared ? Created[Owners[Index]] : null;
                    var Destination = Owner is not null && this.Tabs.Contains(Owner) ? this.PaneFor(Owner) : null;
                    this.AttachTab(Page, Activate: false, InsertAt: Slot, Destination: Destination, UpdateHeaders: !Deferred);
                    if (!Deferred) Pending.Add(RestoreState(Page, State));
                    if (CanPreparePanes && !PanesPrepared && Visible.All(Created.ContainsKey))
                    {
                        // Build the saved pane layout using its selected tabs first.
                        // Remaining tab headers can be inserted into their own panes
                        // without dismantling and reparenting the finished layout.
                        PanesPrepared = this.RestorePanes(ReadyLayout(Saved.Layout!));
                        if (PanesPrepared)
                        {
                            this.SelectTab(Initial);
                            // Let selected panes finish their first layout and
                            // paint before allocating the inactive tab controls.
                            await Task.WhenAll(Visible.Distinct().Select(VisibleIndex => Created[VisibleIndex].WaitUntilReadyAsync()));
                            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                        }
                    }
                }
                if (this.WorkspaceClosed) return;
                // Pane topology and selected tabs can be shown before all of the
                // independent directory reads have completed.
                if (!PanesPrepared)
                {
                    this.RestorePanes(Saved.Layout);
                    this.RefreshTabHeaders();
                    this.SelectTab(Initial);
                }
                else this.RefreshTabHeaders();
                await Task.WhenAll(Pending);
                if (this.WorkspaceClosed) return;
                this.ActiveTab!.ActivateRecoveredPreferences();
            }
            else if (this.ActiveTab is { } Initial) await Initial.WaitUntilReadyAsync();
        }
        finally
        {
            // A durable save can wait on disk. Give the restored layout and input a turn first.
            if (!this.WorkspaceClosed) await Dispatcher.Yield(DispatcherPriority.Background);
            this.RestoringWorkspace = false;
            this.StartWorkspaceTimer();
            this.PersistWorkspaceNow();
            this.StartIdleTabPreloading();
        }
    }

    private void StartWorkspaceTimer()
    {
        if (this.WorkspacePath is null || this.WorkspaceClosed || this.WorkspaceTimer is not null) return;
        this.WorkspaceTimer = new DispatcherTimer(DispatcherPriority.Background, this.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        this.WorkspaceTimer.Tick += (_, _) => this.PersistWorkspaceNow(FromTimer: true);
        this.WorkspaceTimer.Start();
    }

    private bool WorkspaceSaveQueued;

    internal void QueueWorkspaceSave()
    {
        if (this.WorkspaceSaveQueued || this.WorkspacePath is null || this.RestoringWorkspace
            || this.TabWindowDragActive || this.WorkspaceClosed) return;
        this.WorkspaceSaveQueued = true;
        this.Dispatcher.BeginInvoke(() =>
        {
            this.WorkspaceSaveQueued = false;
            this.PersistWorkspaceNow();
        }, DispatcherPriority.ApplicationIdle);
    }

    internal bool PersistWorkspaceNow(bool FromTimer = false)
    {
        if (this.TabWindowDragActive || this.PendingNativeTab is not null || this.SessionIsEnding || this.ClosingTabBatch || this.WorkspacePath is null || this.RestoringWorkspace || this.WorkspaceClosed
            || this.Tabs.Count == 0 || this.Tabs.Any(Tab => !Tab.CanCaptureWorkspaceTab)) return false;
        if (FromTimer && this.TrackInstances && !ReferenceEquals(UserWindows().FirstOrDefault(), this)) return false;
        try
        {
            var CanPersist = FromTimer ? this.CanPersistSharedStateFromTimer() : this.CanPersistSharedState;
            if (!CanPersist)
            {
                if (this.SaveOnExit is null && this.CapturePersistentWorkspace() is { } PrivateState) this.SessionStore?.Save(PrivateState);
                return false;
            }
            var State = this.CapturePersistentWorkspace();
            if (State is null) return false;
            var Json = JsonSerializer.Serialize(State);
            var Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Json)));
            if (Hash != this.LastWorkspaceHash || this.SaveOnExit == true && this.NormalizeSharedStateSnapshot(this.WorkspacePath, ReadSharedStateSnapshot(this.WorkspacePath)) != NormalizeSharedState(Json, Workspace: true))
            {
                DurableJsonStore.Write(this.WorkspacePath, Json);
                this.WorkspaceWriteCount++;
                this.LastWorkspaceHash = Hash;
                this.RecordSharedWrite(this.WorkspacePath, Json);
            }
            return true;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException) { return false; }
    }

    internal bool PersistSessionEndingWorkspace()
    {
        if (this.TabWindowDragActive) return false;
        // Do not enter tray, busy-operation or conflict UI during Windows shutdown.
        this.SessionIsEnding = true;
        this.SaveOnExit = false;
        this.WorkspaceTimer?.Stop();
        try { return this.CapturePersistentWorkspace() is { } State && this.SessionStore?.Save(State) == true; }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException) { return false; }
    }
}

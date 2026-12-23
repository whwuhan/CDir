using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using CDir.Services;

namespace CDir.UI;

internal readonly record struct TabWindowBounds(int X, int Y, int Width, int Height)
{
    public bool Contains(System.Drawing.Point Point) =>
        Point.X >= this.X && Point.X < this.X + this.Width && Point.Y >= this.Y && Point.Y < this.Y + this.Height;
}

internal static class DetachedTabWindow
{
    internal readonly record struct Drop(IntPtr Window, int Process, int X, int Y);
    internal sealed record PreviewHeader(string TabTitle, string TabPath, bool IsTabPinned, bool IsTabSelected = true)
    {
        internal static PreviewHeader FromTab(ExplorerTab Page) => new(Page.TabTitle, Page.TabPath, Page.IsTabPinned, Page.IsTabSelected);
    }
    internal sealed record PreviewTransfer(Guid Ticket, PreviewHeader Header);
    private const int CopyDataMessage = 0x004A;
    private const int PreviewCopyDataKind = 0x43445448;
    private const int PreviewCopyDataLimit = 256 * 1024;
    private const int Escape = 0x1B, RightButton = 0x02, MiddleButton = 0x04;
    private const int MouseMove = 0x0200, LeftUp = 0x0202, RightDown = 0x0204, MiddleDown = 0x0207, CaptureChanged = 0x0215;
    private const int NcLeftUp = 0x00A2, NcRightDown = 0x00A4, NcMiddleDown = 0x00A7;
    private const int CancelMode = 0x001F, SystemCommand = 0x0112, EnterMoveLoop = 0x0231, Moving = 0x0216;
    private const int MoveWithMouse = 0xF010 | 0x0002; // SC_MOVE | HTCAPTION
    private delegate bool VisitWindow(IntPtr Handle, IntPtr Data);
    private delegate IntPtr MoveInputHook(int Code, IntPtr WParam, IntPtr LParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr Handle, IntPtr After, int X, int Y, int Width, int Height, uint Flags);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr Handle, out RECT Bounds);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr Handle);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr Handle);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(VisitWindow Visit, IntPtr Data);
    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr Handle, int Index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string Name);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr Handle, uint Message, IntPtr WParam, IntPtr LParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr Handle, uint Message, IntPtr WParam, IntPtr LParam);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int Kind, MoveInputHook Callback, IntPtr Module, uint Thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr Hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr Hook, int Code, IntPtr WParam, IntPtr LParam);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr Handle, uint Attribute, out int Value, uint Size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr Handle, uint Attribute, in int Value, uint Size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetFrameBounds(IntPtr Handle, uint Attribute, out RECT Bounds, uint Size);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out System.Drawing.Point Point);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr Handle, ref System.Drawing.Point Point);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int Key);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr Handle);
    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendPreviewData(IntPtr Handle, uint Message, IntPtr Source, in COPYDATASTRUCT CopyData,
        uint Flags, uint Timeout, out IntPtr Result);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(System.Drawing.Point Point);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr Handle, uint Flags);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr Handle, out int ProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr Kind; public int Length; public IntPtr Data; }

    internal static TabWindowBounds AtPointer(Point Pointer, Point TabGrab, double ChromeHeight, Size WindowSize, DpiScale Dpi)
    {
        // MainWindow has a one-DIP frame and the tab bar has two DIPs of top padding.
        var GrabX = (int)Math.Round((1 + TabGrab.X) * Dpi.DpiScaleX);
        var GrabY = (int)Math.Round((3 + ChromeHeight + TabGrab.Y) * Dpi.DpiScaleY);
        return new((int)Pointer.X - GrabX, (int)Pointer.Y - GrabY,
            (int)Math.Ceiling(WindowSize.Width * Dpi.DpiScaleX), (int)Math.Ceiling(WindowSize.Height * Dpi.DpiScaleY));
    }

    internal static TabWindowBounds? ReadBounds(IntPtr Handle) =>
        GetWindowRect(Handle, out var R) ? new(R.Left, R.Top, R.Right - R.Left, R.Bottom - R.Top) : null;

    internal static void ApplyBounds(IntPtr Handle, TabWindowBounds Bounds) =>
        SetWindowPos(Handle, IntPtr.Zero, Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height, 0x0004 | 0x0010); // No Z-order change or activation.

    internal static void MoveTo(IntPtr Handle, int X, int Y) =>
        SetWindowPos(Handle, IntPtr.Zero, X, Y, 0, 0, 0x0001 | 0x0004 | 0x0010); // No size, Z-order or activation change.

    internal static void RaiseWithoutActivation(IntPtr Handle) =>
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);

    internal static void SetShowTransitions(IntPtr Handle, bool Enabled)
    {
        var Disabled = Enabled ? 0 : 1;
        DwmSetWindowAttribute(Handle, 3, in Disabled, sizeof(int)); // DWMWA_TRANSITIONS_FORCEDISABLED
    }

    internal static Drop? FindDrop(System.Drawing.Point Point, IntPtr ExcludedWindow = default)
    {
        var Hit = GetAncestor(WindowFromPoint(Point), 2); // GA_ROOT
        if (ExcludedWindow != IntPtr.Zero && (Hit == IntPtr.Zero || IsExcluded(Hit, ExcludedWindow)))
        {
            Hit = IntPtr.Zero;
            // Search in stacking order, skipping the moving window. A window
            // above another CDir window can still occlude its tab strip.
            EnumWindows((Handle, _) =>
            {
                if (IsExcluded(Handle, ExcludedWindow) || !IsWindowVisible(Handle) || ReadBounds(Handle)?.Contains(Point) != true) return true;
                const int TransparentLayered = 0x00080020;
                if ((GetWindowLongW(Handle, -20) & TransparentLayered) == TransparentLayered) return true;
                if (DwmGetWindowAttribute(Handle, 14, out var Cloaked, sizeof(int)) == 0 && Cloaked != 0) return true;
                if (DwmGetFrameBounds(Handle, 9, out var Frame, 4 * sizeof(int)) == 0
                    && (Point.X < Frame.Left || Point.X >= Frame.Right || Point.Y < Frame.Top || Point.Y >= Frame.Bottom))
                    return true;
                Hit = Handle;
                return false;
            }, IntPtr.Zero);
        }
        if (Hit == IntPtr.Zero || !IsWindowEnabled(Hit)) return null;
        GetWindowThreadProcessId(Hit, out var Process);
        return new(Hit, Process, Point.X, Point.Y);
    }

    private static bool IsExcluded(IntPtr Handle, IntPtr ExcludedWindow) =>
        Handle == ExcludedWindow || GetAncestor(Handle, 3) == ExcludedWindow; // GA_ROOTOWNER

    private static readonly uint PreviewOrdinary = RegisterWindowMessage("CDir.DetachedTab.Preview");
    private static readonly uint PreviewPinned = RegisterWindowMessage("CDir.DetachedTab.PreviewPinned");
    private static readonly uint PreviewClear = RegisterWindowMessage("CDir.DetachedTab.PreviewClear");
    private static readonly uint PreviewResult = RegisterWindowMessage("CDir.DetachedTab.PreviewResult");
    private static readonly uint PreviewHeaderReady = RegisterWindowMessage("CDir.DetachedTab.PreviewHeaderReady");
    private static int NextPreviewDelivery;

    internal static bool IsTabWindow(Drop Target) => Target.Process > 0
        && (Target.Process == Environment.ProcessId || InstanceWorkspaceService.IsUserInstance(Target.Process));

    private static bool IsPreviewPeer(IntPtr Window)
    {
        GetWindowThreadProcessId(Window, out var Id);
        if (Id == Environment.ProcessId) return true;
        if (Id <= 0 || AppMain.SmokeTest || !InstanceWorkspaceService.IsUserInstance(Id)) return false;
        try
        {
            using var Peer = Process.GetProcessById(Id);
            return string.Equals(Peer.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception Error) when (Error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    // Keep the title and path out of the OLE payload. Send them once on entry,
    // directly to a verified CDir window; position feedback stays asynchronous.
    internal static void SendPreviewHeader(IntPtr Source, IntPtr Target, PreviewTransfer Preview)
    {
        if (!IsPreviewPeer(Target)) return;
        var Bytes = JsonSerializer.SerializeToUtf8Bytes(Preview);
        if (Bytes.Length > PreviewCopyDataLimit) return;
        var Buffer = GCHandle.Alloc(Bytes, GCHandleType.Pinned);
        try
        {
            var Data = new COPYDATASTRUCT { Kind = (IntPtr)PreviewCopyDataKind, Length = Bytes.Length, Data = Buffer.AddrOfPinnedObject() };
            SendPreviewData(Target, CopyDataMessage, Source, in Data, 0x0001 | 0x0002, 50, out _); // SMTO_BLOCK | SMTO_ABORTIFHUNG
        }
        finally { Buffer.Free(); }
    }

    internal static PreviewTransfer? ReadPreviewHeader(int Message, IntPtr Source, IntPtr Payload)
    {
        if (Message != CopyDataMessage || Payload == IntPtr.Zero) return null;
        var Data = Marshal.PtrToStructure<COPYDATASTRUCT>(Payload);
        if (Data.Kind != (IntPtr)PreviewCopyDataKind || Data.Length is <= 0 or > PreviewCopyDataLimit
            || Data.Data == IntPtr.Zero || !IsPreviewPeer(Source)) return null;
        var Bytes = new byte[Data.Length];
        Marshal.Copy(Data.Data, Bytes, 0, Bytes.Length);
        try
        {
            var Preview = JsonSerializer.Deserialize<PreviewTransfer>(Bytes);
            return Preview?.Header is { TabTitle: not null, TabPath: not null } ? Preview : null;
        }
        catch (JsonException) { return null; }
    }

    internal static bool ReadPreviewMessage(int Message, IntPtr Coordinates, IntPtr Source, out Point? Screen, out bool Pinned)
    {
        Screen = null;
        Pinned = Message == PreviewPinned;
        if (Message == PreviewClear) return true;
        if (Message != PreviewOrdinary && !Pinned) return false;
        GetWindowThreadProcessId(Source, out var Process);
        if (!IsLeftButtonDown || Process <= 0 || !InstanceWorkspaceService.IsUserInstance(Process)) return false;
        var Packed = Coordinates.ToInt64();
        Screen = new Point(unchecked((int)Packed), (int)(Packed >> 32));
        return true;
    }

    internal static void ReplyToPreview(IntPtr Source, IntPtr Target, bool Accepted) =>
        PostMessage(Source, PreviewResult, Accepted ? new IntPtr(1) : IntPtr.Zero, Target);

    // Keep the moving HWND available while DWM removes its surface and shadow
    // from the desktop so the target's preview is unobstructed.
    internal sealed class MoveWindowVisibility(HwndSource Source) : IDisposable
    {
        private bool Hidden;

        internal void SetHidden(bool Hide)
        {
            if (Hide == this.Hidden || Source.IsDisposed) return;
            var Cloak = Hide ? 1 : 0;
            if (DwmSetWindowAttribute(Source.Handle, 13, in Cloak, sizeof(int)) >= 0) // DWMWA_CLOAK
                this.Hidden = Hide;
        }

        public void Dispose() => this.SetHidden(false);
    }

    internal readonly record struct MoveInput(System.Drawing.Point? Position, bool ButtonDown, bool Canceled = false);

    internal static async Task<T> WithPointerCaptureAsync<T>(Window Window, IntPtr Handle,
        Func<Func<MoveInput>, Func<Task>, Task<T>> Track)
    {
        var Canceled = false;
        var Released = false;
        DispatcherOperation? MotionWake = null;
        System.Drawing.Point? ReleasePosition = null;
        var Source = HwndSource.FromHwnd(Handle);
        using var InputAvailable = new SemaphoreSlim(0, 1);
        void Wake()
        {
            if (InputAvailable.CurrentCount == 0) InputAvailable.Release();
        }
        IntPtr OnPointerMessage(IntPtr WindowHandle, int Message, IntPtr WParam, IntPtr LParam, ref bool Handled)
        {
            if (Message == LeftUp && !Released)
            {
                var Packed = LParam.ToInt64();
                var Point = new System.Drawing.Point(unchecked((short)Packed), unchecked((short)(Packed >> 16)));
                ReleasePosition = ClientToScreen(WindowHandle, ref Point) ? Point : ReadCursor();
                Released = true;
            }
            if (Message is RightDown or MiddleDown && !Released) Canceled = true;
            if (Message == MouseMove)
            {
                // Coalesce queued mouse messages and sample the latest position, including the last move in a burst.
                MotionWake ??= Window.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
                {
                    MotionWake = null;
                    Wake();
                }));
            }
            else if (Message is LeftUp or RightDown or MiddleDown or CaptureChanged) Wake();
            return IntPtr.Zero;
        }
        void CancelOnEscape(object Sender, KeyEventArgs E)
        {
            if (E.Key != Key.Escape || Released) return;
            Canceled = true;
            E.Handled = true;
            Wake();
        }
        Source?.AddHook(OnPointerMessage);
        var EscapeHandler = new KeyEventHandler(CancelOnEscape);
        Window.AddHandler(Keyboard.PreviewKeyDownEvent, EscapeHandler, handledEventsToo: true);
        try
        {
            if (IsLeftButtonDown && GetAsyncKeyState(Escape) >= 0)
                SetCapture(Handle);
            // Sample on mouse input, with a fallback for transient capture loss and stationary edge scrolling.
            return await Track(() => Released ? new MoveInput(ReleasePosition, false, Canceled)
                : new MoveInput(ReadCursor(), IsLeftButtonDown, Canceled || IsPointerMoveCanceled),
                () => InputAvailable.WaitAsync(16));
        }
        finally
        {
            MotionWake?.Abort();
            if (Source is { IsDisposed: false }) Source.RemoveHook(OnPointerMessage);
            if (GetCapture() == Handle) ReleaseCapture();
            Window.RemoveHandler(Keyboard.PreviewKeyDownEvent, EscapeHandler);
        }
    }

    private static System.Drawing.Point? ReadCursor() => GetCursorPos(out var Cursor) ? Cursor : null;

    private static bool IsPointerMoveCanceled =>
        GetAsyncKeyState(Escape) < 0 || GetAsyncKeyState(RightButton) < 0 || GetAsyncKeyState(MiddleButton) < 0;

    internal sealed class NativeMoveSession : IDisposable
    {
        private readonly HwndSource Source;
        private readonly MoveWindowVisibility Visibility;
        private readonly IntPtr Handle;
        private readonly PreviewTransfer Transfer;
        private readonly Func<System.Drawing.Point, Drop?> FindTarget;
        private readonly DispatcherTimer PreviewTimer;
        private readonly System.Drawing.Point GrabOffset;
        private System.Drawing.Point LastPosition;
        private System.Drawing.Point? LastPreviewPosition;
        private bool Released;
        private bool Canceled;
        private IntPtr PreviewWindow;
        private int PendingDelivery;
        private bool InSystemMove;
        private bool EnteredSystemMove;
        private Func<Drop, bool>? CanHandOff;
        private Drop? Handoff;
        internal Drop? PreviewHit { get; private set; }

        internal NativeMoveSession(HwndSource Source, MoveWindowVisibility Visibility, PreviewHeader Header, System.Drawing.Point Start,
            Func<System.Drawing.Point, Drop?> FindTarget)
        {
            this.Source = Source;
            this.Visibility = Visibility;
            this.Handle = Source.Handle;
            this.Transfer = new(Guid.Empty, Header);
            this.LastPosition = Start;
            if (ReadBounds(this.Handle) is { } Bounds) this.GrabOffset = new(Start.X - Bounds.X, Start.Y - Bounds.Y);
            this.FindTarget = FindTarget;
            this.PreviewTimer = new DispatcherTimer(DispatcherPriority.Input, Source.Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(16) };
            this.PreviewTimer.Tick += this.UpdateQueuedPreview;
            Source.AddHook(this.ReadMoveMessage);
        }

        internal bool Update(MoveInput Input)
        {
            if (this.Canceled || this.Released) return false;
            if (Input.Canceled)
            {
                this.Cancel();
                return false;
            }
            if (Input.Position is { } Point && Point != this.LastPosition)
            {
                this.LastPosition = Point;
                MoveTo(this.Handle, Point.X - this.GrabOffset.X, Point.Y - this.GrabOffset.Y);
            }
            if (Input.ButtonDown)
            {
                this.QueuePreview();
                return true;
            }
            this.Release(Input.Position);
            return false;
        }

        // The same system command used by caption dragging lets Windows move the HWND.
        // Watch the current GUI thread because the modal loop can consume release and Escape.
        internal Drop? RunSystemMove(IntPtr CaptureOwner, Func<Drop, bool> CanHandOff)
        {
            MoveInputHook Mouse = (Code, Message, Data) =>
            {
                if (Code == 0)
                {
                    if (Message.ToInt32() is LeftUp or NcLeftUp)
                        this.Release(Marshal.PtrToStructure<System.Drawing.Point>(Data)); // MOUSEHOOKSTRUCT.pt
                    else if (Message.ToInt32() is RightDown or MiddleDown or NcRightDown or NcMiddleDown)
                    {
                        this.Cancel();
                        PostMessage(this.Handle, CancelMode, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                return CallNextHookEx(IntPtr.Zero, Code, Message, Data);
            };
            MoveInputHook Keyboard = (Code, Key, Flags) =>
            {
                if (Code == 0 && Key.ToInt32() == Escape && (Flags.ToInt64() & 0x80000000L) == 0) this.Cancel();
                return CallNextHookEx(IntPtr.Zero, Code, Key, Flags);
            };
            var Thread = GetCurrentThreadId();
            var MouseHook = SetWindowsHookEx(7, Mouse, IntPtr.Zero, Thread); // WH_MOUSE
            var KeyboardHook = SetWindowsHookEx(2, Keyboard, IntPtr.Zero, Thread); // WH_KEYBOARD
            try
            {
                if (MouseHook == IntPtr.Zero || KeyboardHook == IntPtr.Zero) return null;
                if (GetCapture() == CaptureOwner) ReleaseCapture();
                if (!this.Update(new(ReadCursor(), IsLeftButtonDown, IsPointerMoveCanceled))) return null;
                this.InSystemMove = true;
                this.CanHandOff = CanHandOff;
                var Position = this.LastPosition;
                var Packed = (ushort)Position.X | ((int)(ushort)Position.Y << 16);
                if (IsPointerMoveCanceled) this.Cancel();
                else if (IsLeftButtonDown) SendMessage(this.Handle, SystemCommand, new IntPtr(MoveWithMouse), new IntPtr(Packed));
                if (!IsLeftButtonDown && !this.Released && !this.Canceled)
                {
                    if (this.EnteredSystemMove && this.Handoff is null) this.Release(ReadCursor());
                    else this.Update(new(ReadCursor(), false));
                }
                return !this.Released && !this.Canceled ? this.Handoff : null;
            }
            finally
            {
                this.InSystemMove = false;
                this.CanHandOff = null;
                if (MouseHook != IntPtr.Zero) UnhookWindowsHookEx(MouseHook);
                if (KeyboardHook != IntPtr.Zero) UnhookWindowsHookEx(KeyboardHook);
                GC.KeepAlive(Mouse);
                GC.KeepAlive(Keyboard);
                if (!this.Released && !this.Canceled && IsLeftButtonDown && GetCapture() == IntPtr.Zero
                    && HwndSource.FromHwnd(CaptureOwner) is { IsDisposed: false }) SetCapture(CaptureOwner);
            }
        }

        internal bool IsFinished => this.Released || this.Canceled;

        internal void ResumePointerMove()
        {
            this.Handoff = null;
            if (ReadCursor() is { } Point)
            {
                this.LastPosition = Point;
                MoveTo(this.Handle, Point.X - this.GrabOffset.X, Point.Y - this.GrabOffset.Y);
            }
            this.QueuePreview();
        }

        private void QueuePreview()
        {
            // Keep only the latest pointer per frame for target hit testing.
            if (this.LastPreviewPosition != this.LastPosition && !this.PreviewTimer.IsEnabled) this.PreviewTimer.Start();
        }

        private void Release(System.Drawing.Point? Point)
        {
            if (this.IsFinished) return;
            this.LastPosition = Point ?? this.LastPosition;
            this.Released = true;
            this.PreviewTimer.Stop();
        }

        private void Cancel()
        {
            if (this.IsFinished) return;
            this.Canceled = true;
            this.PreviewTimer.Stop();
            this.Visibility.SetHidden(true);
        }

        internal Drop? GetDrop()
        {
            if (this.Source.IsDisposed || this.Canceled) return null;
            if (!this.Released) return null;
            var Point = this.LastPosition;
            return this.FindTarget(Point) ?? new Drop(IntPtr.Zero, 0, Point.X, Point.Y);
        }

        private IntPtr ReadMoveMessage(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam, ref bool Handled)
        {
            if (Message == PreviewResult)
            {
                if (!this.Released && !this.Canceled && LParam != IntPtr.Zero && LParam == this.PreviewWindow)
                    this.Visibility.SetHidden(WParam != IntPtr.Zero);
                Handled = true;
            }
            else if (Message == PreviewHeaderReady)
            {
                if (!this.Released && !this.Canceled && this.PendingDelivery != 0 && WParam == new IntPtr(this.PendingDelivery))
                {
                    this.PendingDelivery = 0;
                    this.PostPreview();
                }
                Handled = true;
            }
            else if (this.InSystemMove && !this.IsFinished)
            {
                if (Message is EnterMoveLoop or Moving)
                {
                    this.EnteredSystemMove = true;
                    if (ReadCursor() is { } Point)
                    {
                        this.LastPosition = Point;
                        this.QueuePreview();
                        if (Message == Moving && LParam != IntPtr.Zero)
                        {
                            // Windows applies this rectangle. Keep the tab's grip even if the pointer advanced during handoff.
                            var Bounds = Marshal.PtrToStructure<RECT>(LParam);
                            var X = Point.X - this.GrabOffset.X;
                            var Y = Point.Y - this.GrabOffset.Y;
                            Bounds.Right += X - Bounds.Left;
                            Bounds.Bottom += Y - Bounds.Top;
                            Bounds.Left = X;
                            Bounds.Top = Y;
                            Marshal.StructureToPtr(Bounds, LParam, false);
                            Handled = true;
                            return new IntPtr(1);
                        }
                    }
                }
                else if (Message == CancelMode && this.Handoff is null) this.Cancel();
            }
            return IntPtr.Zero;
        }

        private void UpdateQueuedPreview(object? Sender, EventArgs E)
        {
            this.PreviewTimer.Stop();
            var Point = this.LastPosition;
            if (this.Released || this.Canceled || this.LastPreviewPosition == Point) return;
            this.LastPreviewPosition = Point;
            var Hit = this.FindTarget(Point);
            var Target = Hit is { } Peer && IsTabWindow(Peer) ? Peer.Window : IntPtr.Zero;
            this.PreviewHit = Target != IntPtr.Zero ? Hit : null;
            if (this.InSystemMove && this.Handoff is null && IsLeftButtonDown
                && this.PreviewHit is { } Destination && this.CanHandOff?.Invoke(Destination) == true)
            {
                this.Handoff = Destination;
                if (PostMessage(this.Handle, CancelMode, IntPtr.Zero, IntPtr.Zero)) return;
                this.Handoff = null;
            }
            if (this.PreviewWindow != Target)
            {
                this.ClearPreview();
                this.Visibility.SetHidden(false);
                this.PreviewWindow = Target;
                if (Target != IntPtr.Zero && Hit is { } Receiver)
                {
                    if (Receiver.Process == Environment.ProcessId) SendPreviewHeader(this.Handle, Target, this.Transfer);
                    else
                    {
                        var Delivery = this.PendingDelivery = Interlocked.Increment(ref NextPreviewDelivery);
                        _ = Task.Run(() =>
                        {
                            SendPreviewHeader(this.Handle, Target, this.Transfer);
                            PostMessage(this.Handle, PreviewHeaderReady, new IntPtr(Delivery), IntPtr.Zero);
                        });
                    }
                }
            }
            this.PostPreview();
        }

        private void PostPreview()
        {
            if (this.PreviewWindow == IntPtr.Zero || this.PendingDelivery != 0) return;
            var Point = this.LastPosition;
            var Packed = unchecked((long)(uint)Point.X | (long)Point.Y << 32);
            PostMessage(this.PreviewWindow, this.Transfer.Header.IsTabPinned ? PreviewPinned : PreviewOrdinary, new IntPtr(Packed), this.Handle);
        }

        private void ClearPreview()
        {
            if (this.PreviewWindow != IntPtr.Zero) PostMessage(this.PreviewWindow, PreviewClear, IntPtr.Zero, this.Handle);
            this.PreviewWindow = IntPtr.Zero;
            this.PendingDelivery = 0;
        }

        public void Dispose()
        {
            this.PreviewTimer.Stop();
            this.PreviewTimer.Tick -= this.UpdateQueuedPreview;
            this.ClearPreview();
            if (!this.Source.IsDisposed) this.Source.RemoveHook(this.ReadMoveMessage);
        }
    }

    internal static bool IsLeftButtonDown => GetAsyncKeyState(1) < 0;
}

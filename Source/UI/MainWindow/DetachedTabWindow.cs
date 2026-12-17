using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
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
    private delegate IntPtr MessageFilter(int Code, IntPtr WParam, IntPtr LParam);
    private delegate bool VisitWindow(IntPtr Handle, IntPtr Data);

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
    [DllImport("user32.dll")]
    private static extern int SetWindowLongW(IntPtr Handle, int Index, int Value);
    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr Handle, uint ColorKey, byte Alpha, uint Flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string Name);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr Handle, uint Message, IntPtr WParam, IntPtr LParam);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr Handle, uint Attribute, out int Value, uint Size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetFrameBounds(IntPtr Handle, uint Attribute, out RECT Bounds, uint Size);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out System.Drawing.Point Point);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int Key);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr Handle, uint Message, IntPtr WParam, IntPtr LParam);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int Type, MessageFilter Filter, IntPtr Module, uint Thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr Hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr Hook, int Code, IntPtr WParam, IntPtr LParam);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(System.Drawing.Point Point);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr Handle, uint Flags);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr Handle, out int ProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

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

    internal static Drop? FindDrop(System.Drawing.Point Point, IntPtr ExcludedWindow = default)
    {
        var Hit = GetAncestor(WindowFromPoint(Point), 2); // GA_ROOT
        if (ExcludedWindow != IntPtr.Zero && IsExcluded(Hit, ExcludedWindow))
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

    internal static Drop? FindDropAtCursor(IntPtr ExcludedWindow) =>
        GetCursorPos(out var Point) ? ResolveDrop(Point, ExcludedWindow) : null;

    private static Drop ResolveDrop(System.Drawing.Point Point, IntPtr ExcludedWindow) =>
        FindDrop(Point, ExcludedWindow) ?? new(IntPtr.Zero, 0, Point.X, Point.Y);

    internal static bool MoveWasCanceled(bool EscapePressed, bool ReleaseSeen, bool ButtonDown) =>
        EscapePressed || !ReleaseSeen && ButtonDown;

    private static readonly uint PreviewOrdinary = RegisterWindowMessage("CDir.DetachedTab.Preview");
    private static readonly uint PreviewPinned = RegisterWindowMessage("CDir.DetachedTab.PreviewPinned");
    private static readonly uint PreviewClear = RegisterWindowMessage("CDir.DetachedTab.PreviewClear");

    internal static bool IsTabWindow(Drop Target) => Target.Process > 0
        && (Target.Process == Environment.ProcessId || InstanceWorkspaceService.IsUserInstance(Target.Process));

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

    internal static Drop? RunNativeMove(MainWindow Window, bool Pinned)
    {
        var Handle = new WindowInteropHelper(Window).Handle;
        const int LeftButton = 1, Escape = 27;
        if (GetAsyncKeyState(Escape) < 0) return null;
        System.Drawing.Point? ReleasePoint = null;
        if (GetAsyncKeyState(LeftButton) < 0)
        {
            var Canceled = false;
            var PreviewWindow = IntPtr.Zero;
            const int ExtendedStyle = -20, Layered = 0x80000;
            var Style = GetWindowLongW(Handle, ExtendedStyle);
            var Faded = false;
            void Preview(System.Drawing.Point? Point)
            {
                var Target = Point is { } Cursor && FindDrop(Cursor, Handle) is { } Hit && IsTabWindow(Hit) ? Hit.Window : IntPtr.Zero;
                if (PreviewWindow != Target && PreviewWindow != IntPtr.Zero)
                    PostMessage(PreviewWindow, PreviewClear, IntPtr.Zero, Handle);
                PreviewWindow = Target;
                if ((Style & Layered) == 0 && Faded != (Target != IntPtr.Zero))
                {
                    Faded = Target != IntPtr.Zero;
                    SetWindowLongW(Handle, ExtendedStyle, Faded ? Style | Layered : Style);
                    if (Faded) SetLayeredWindowAttributes(Handle, 0, 125, 2); // LWA_ALPHA
                }
                if (Point is not { } At || Target == IntPtr.Zero) return;
                var Packed = unchecked((long)(uint)At.X | (long)At.Y << 32);
                PostMessage(Target, Pinned ? PreviewPinned : PreviewOrdinary, new IntPtr(Packed), Handle);
            }
            // These hooks observe the native move loop on this UI thread.
            MessageFilter MouseFilter = (Code, WParam, LParam) =>
            {
                if (Code == 0 && WParam.ToInt32() is 0x0200 or 0x00A0 or 0x0202 or 0x00A2)
                {
                    var Point = new System.Drawing.Point(Marshal.ReadInt32(LParam), Marshal.ReadInt32(LParam, sizeof(int))); // MOUSEHOOKSTRUCT.pt
                    if (WParam.ToInt32() is 0x0202 or 0x00A2) ReleasePoint = Point;
                    else Preview(Point);
                }
                return CallNextHookEx(IntPtr.Zero, Code, WParam, LParam);
            };
            MessageFilter KeyFilter = (Code, WParam, LParam) =>
            {
                if (Code == 0 && WParam == (IntPtr)Escape) Canceled = true;
                return CallNextHookEx(IntPtr.Zero, Code, WParam, LParam);
            };
            var Thread = GetCurrentThreadId();
            var MouseHook = SetWindowsHookEx(7, MouseFilter, IntPtr.Zero, Thread); // WH_MOUSE
            if (MouseHook == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            var KeyHook = SetWindowsHookEx(2, KeyFilter, IntPtr.Zero, Thread); // WH_KEYBOARD
            try
            {
                if (KeyHook == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
                Window.Activate();
                if (GetAsyncKeyState(Escape) < 0) return null;
                if (GetAsyncKeyState(LeftButton) < 0 && GetCursorPos(out var Cursor))
                {
                    Preview(Cursor);
                    var Position = (Cursor.X & 0xffff) | (Cursor.Y << 16);
                    SendMessage(Handle, 0x0112, (IntPtr)0xF012, (IntPtr)Position); // WM_SYSCOMMAND / SC_MOVE + mouse
                    if (MoveWasCanceled(Canceled || GetAsyncKeyState(Escape) < 0, ReleasePoint.HasValue, IsLeftButtonDown))
                        return null;
                }
            }
            finally
            {
                Preview(null);
                if (KeyHook != IntPtr.Zero) UnhookWindowsHookEx(KeyHook);
                UnhookWindowsHookEx(MouseHook);
                GC.KeepAlive(MouseFilter);
                GC.KeepAlive(KeyFilter);
            }
        }
        return ReleasePoint is { } Point ? ResolveDrop(Point, Handle) : FindDropAtCursor(Handle);
    }

    internal static bool IsLeftButtonDown => GetAsyncKeyState(1) < 0;
}

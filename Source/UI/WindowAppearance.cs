using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace CDir.UI;

internal static class WindowAppearance
{
    private const int WindowCornerPreference = 33;
    private const int DoNotRound = 1;
    private const int CbtCreateWindow = 3;
    private const int CbtDestroyWindow = 4;
    private static readonly Dictionary<IntPtr, DispatcherOperation> PendingDialogCorners = new();
    private static IntPtr DialogHook;
    private static HookProc? DialogHookCallback;
    internal static int ShadowFrameApplicationCount { get; private set; }
    internal static int CornerApplicationCount { get; private set; }

    internal static void Initialize()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        // Managed windows apply appearance during source initialization. Native
        // message boxes do not have that event, so schedule their style on creation.
        DialogHookCallback = OnDialogWindow;
        DialogHook = SetWindowsHookEx(5, DialogHookCallback, IntPtr.Zero, GetCurrentThreadId()); // WH_CBT
        Application.Current.Exit += (_, _) =>
        {
            if (DialogHook != IntPtr.Zero) UnhookWindowsHookEx(DialogHook);
            DialogHook = IntPtr.Zero;
            DialogHookCallback = null;
        };
    }

    private static IntPtr OnDialogWindow(int Code, IntPtr Window, IntPtr Data)
    {
        if (Code == CbtCreateWindow)
        {
            var ClassName = new StringBuilder(32);
            if (GetClassName(Window, ClassName, ClassName.Capacity) != 0 && ClassName.ToString() == "#32770")
            {
                PendingDialogCorners[Window] = Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    PendingDialogCorners.Remove(Window);
                    UseSquareCorners(Window);
                }, DispatcherPriority.Background);
            }
        }
        else if (Code == CbtDestroyWindow && PendingDialogCorners.Remove(Window, out var Pending))
            Pending.Abort();
        return CallNextHookEx(DialogHook, Code, Window, Data);
    }

    internal static void UseSquareCorners(Window Window) => UseSquareCorners(new WindowInteropHelper(Window).Handle);

    internal static int UseNeutralShadowFrame(Window Window)
    {
        var Handle = new WindowInteropHelper(Window).Handle;
        if (Handle == IntPtr.Zero) return -1;
        ShadowFrameApplicationCount++;
        // A nonzero WindowChrome glass frame preserves the compositor's native
        // shadow. Keep native edge coloring neutral in both activation states.
        var Rendering = 2; // DWMNCRP_ENABLED
        var Result = DwmSetWindowAttribute(Handle, 2, ref Rendering, sizeof(int));
        if (Result != 0) return Result;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var Border = 0x00C2C2C2;
            return DwmSetWindowAttribute(Handle, 34, ref Border, sizeof(int));
        }
        return Result;
    }

    private static void UseSquareCorners(IntPtr Window)
    {
        if (Window == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        CornerApplicationCount++;
        var Preference = DoNotRound;
        _ = DwmSetWindowAttribute(Window, WindowCornerPreference, ref Preference, sizeof(int));
    }

    private delegate IntPtr HookProc(int Code, IntPtr Window, IntPtr Data);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr Window, int Attribute, ref int Value, int Size);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int Id, HookProc Callback, IntPtr Module, uint Thread);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr Hook, int Code, IntPtr Window, IntPtr Data);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr Window, StringBuilder Buffer, int Capacity);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr Hook);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}

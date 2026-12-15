using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;

namespace CDir.Services;

internal sealed partial class ShellContextMenu
{
    private uint MarkCommand;
    private int MarkCell, SelectedMark;
    private NativeRect MarkBounds;
    private HwndSource? MarkLayer;
    private bool MarkLayerVisible;
    internal int MarkDraws { get; private set; }
    internal bool NativeMarkRow
    {
        get
        {
            var Info = new MenuItemInfo { Size = (uint)Marshal.SizeOf<MenuItemInfo>(), Mask = 0x100 };
            return GetMenuItemInfo(MenuHandle, 0, true, ref Info) && (Info.Type & 0x100) == 0;
        }
    }

    private void RefreshMarkBounds(IntPtr Popup)
    {
        if (MarkLayer is null || MarkLayerVisible) return;
        var Origin = new ScreenPoint();
        if (GetMenuItemRect(IntPtr.Zero, MenuHandle, 0, out var Screen) && Screen.Bottom > Screen.Top)
        {
            Screen.Left += (Screen.Right - Screen.Left - MarkCell * PathMarks.Palette.Length) / 2;
            MarkBounds = Screen;
        }
        else if (Popup != IntPtr.Zero && MarkBounds.Bottom == 0 && GetClientRect(Popup, out var Client)
            && ClientToScreen(Popup, ref Origin))
        {
            MarkBounds.Left = Origin.X + (Client.Right - MarkCell * PathMarks.Palette.Length) / 2;
            MarkBounds.Top = Origin.Y;
            MarkBounds.Bottom = Origin.Y + MarkCell;
        }
        if (MarkBounds.Bottom <= MarkBounds.Top) return;

        var Top = (MarkBounds.Top + MarkBounds.Bottom - MarkCell) / 2;
        const uint ShowWithoutActivation = 0x0040 | 0x0010 | 0x0200 | 0x0001; // SHOWWINDOW | NOACTIVATE | NOOWNERZORDER | NOSIZE
        if (SetWindowPos(MarkLayer.Handle, new IntPtr(-1), MarkBounds.Left, Top, 0, 0, ShowWithoutActivation))
        {
            MarkLayerVisible = true;
            if (MarkLayer.RootVisual is DrawingVisual Visual)
                Visual.Transform = new MatrixTransform(MarkLayer.CompositionTarget.TransformFromDevice);
            MarkDraws++;
        }
    }

    private void PrepareMarkLayer(Point Anchor)
    {
        if (MarkCommand == 0) return;
        MarkBounds = default;
        // Create the overlay while the owner still has input capture. A
        // visible HWND created inside TrackPopupMenuEx can close its menu loop.
        var Layer = new HwndSourceParameters("CDir marks", MarkCell * PathMarks.Palette.Length, MarkCell)
        {
            PositionX = (int)Anchor.X, PositionY = (int)Anchor.Y, ParentWindow = Owner,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, initially hidden
            ExtendedWindowStyle = 0x080000A8, // NOACTIVATE | TOOLWINDOW | TRANSPARENT | TOPMOST
            UsesPerPixelOpacity = true
        };
        try
        {
            MarkLayer = new HwndSource(Layer);
            var Visual = DrawMarks(MarkCell, SelectedMark);
            Visual.Transform = new MatrixTransform(MarkLayer.CompositionTarget.TransformFromDevice);
            MarkLayer.RootVisual = Visual;
        }
        catch (Win32Exception) { CloseMarkLayer(); }
    }

    private void CloseMarkLayer()
    {
        MarkLayer?.Dispose();
        MarkLayer = null;
        MarkLayerVisible = false;
    }

    internal (int X, int Y) FirstMarkCenter => (MarkBounds.Left + MarkCell / 2, (MarkBounds.Top + MarkBounds.Bottom) / 2);

    internal void AddMarkRow(double Scale)
    {
        MarkCell = (int)Math.Round(24 * Scale);
        SelectedMark = PathMarks.Common(SelectionPaths);
        MarkCommand = NextBrowserCommand++;
        // Reserve a normal text row. MF_OWNERDRAW forces classic styling on the whole popup.
        if (!InsertMenu(MenuHandle, 0, 0x400, MarkCommand, new string('\u2003', 14))) throw new Win32Exception();
    }

    internal bool IsMarkCommand(uint Id) => MarkCommand != 0 && Id == MarkCommand;

    internal int MarkAt(int X, int Y)
    {
        var Offset = X - MarkBounds.Left;
        return MarkCell > 0 && Y >= MarkBounds.Top && Y < MarkBounds.Bottom && Offset >= 0
            && Offset < MarkCell * PathMarks.Palette.Length ? Offset / MarkCell : -1;
    }

    internal int ClickedMark()
    {
        var Position = GetMessagePos();
        return MarkAt((short)Position, (short)(Position >> 16));
    }

    private static DrawingVisual DrawMarks(int Cell, int Selected)
    {
        var Visual = new DrawingVisual();
        using (var Drawing = Visual.RenderOpen())
        {
            var Radius = Cell * .29;
            for (var I = 0; I < PathMarks.Palette.Length; I++)
            {
                var Center = new Point((I + .5) * Cell, Cell * .5);
                if (I == Selected)
                {
                    var Outer = Radius + Cell * .075;
                    Drawing.DrawEllipse(SystemColors.MenuTextBrush, null, Center, Outer, Outer);
                }
                Drawing.DrawEllipse(PathMarks.Palette[I], null, Center, Radius, Radius);
            }
        }
        return Visual;
    }

    internal static byte[] RenderMarkRow(int Cell, int Selected)
    {
        var Width = Cell * PathMarks.Palette.Length;
        var Visual = DrawMarks(Cell, Selected);
        var Bitmap = new RenderTargetBitmap(Width, Cell, 96, 96, PixelFormats.Pbgra32);
        Bitmap.Render(Visual);
        var Pixels = new byte[Width * Cell * 4];
        Bitmap.CopyPixels(Pixels, Width * 4, 0);
        return Pixels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { internal int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr Window, out NativeRect Rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr Window, ref ScreenPoint Origin);
    [DllImport("user32.dll")] private static extern uint GetMessagePos();
    [DllImport("user32.dll")] private static extern bool GetMenuItemRect(IntPtr Window, IntPtr Menu, uint Index, out NativeRect Rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr Window, IntPtr InsertAfter, int X, int Y, int Width, int Height, uint Flags);
}

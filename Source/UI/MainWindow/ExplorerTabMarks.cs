using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using CDir.Localization;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    internal void AddMarkRow(ContextMenu Menu, string PathName)
    {
        if (Menu.Items[0] is MenuItem { Header: UniformGrid }) Menu.Items.RemoveAt(0);
        if (string.IsNullOrEmpty(PathName) || ShellLocations.IsVirtual(PathName)) return;
        var Row = new UniformGrid { Rows = 1, MinWidth = 140 };
        var Names = LanguageService.Text("MarkColors").Split('|');
        var Current = PathMarks.Get(PathName);
        for (var I = 0; I < PathMarks.Palette.Length; I++)
        {
            var Index = I;
            var Dot = new Ellipse { Width = 14, Height = 14, Fill = PathMarks.Palette[I] };
            var Button = new Button
            {
                Content = Dot, Padding = new Thickness(0), Height = 22,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                ToolTip = Current == I ? LanguageService.Text("ClearMark") : Names[I]
            };
            if (Current == I)
            {
                Dot.Stroke = Menu.Foreground;
                Dot.StrokeThickness = 2;
            }
            Button.Click += (_, E) =>
            {
                E.Handled = true;
                Menu.IsOpen = false;
                this.ToggleMark([PathName], Index);
            };
            Row.Children.Add(Button);
        }
        Menu.Items.Insert(0, new MenuItem { Header = Row, Focusable = false,
            Template = (ControlTemplate)Menu.FindResource("MarkRowTemplate") });
    }

    private void ToggleMark(string[] Paths, int Index)
    {
        try { PathMarks.Toggle(Paths, Index); }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        { this.ShowNotice(LanguageService.Text("MarkSaveError", Error.Message), true); }
    }
}


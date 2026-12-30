namespace CDir.Models;

internal sealed class WorkspaceState
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<WorkspaceState>? OtherWindows { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset LastActivatedUtc { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 820;
    public bool Maximized { get; set; }
    public double UiZoomPercent { get; set; } = 100;
    public int ActiveTab { get; set; }
    public List<WorkspaceTabState> Tabs { get; set; } = [];
    public WorkspacePaneState? Layout { get; set; }
}

internal sealed class WorkspaceTabState
{
    public AppSettings Settings { get; set; } = new();
    public string Alias { get; set; } = "";
    public bool IsPinned { get; set; }
    public string Search { get; set; } = "";
    public string Group { get; set; } = "";
    public bool GroupDescending { get; set; }
    public string Sort { get; set; } = nameof(FileEntry.Name);
    public bool Descending { get; set; }
    public List<string> History { get; set; } = [];
    public List<string> HistoryTreeKeys { get; set; } = [];
    public int HistoryIndex { get; set; }
    public Dictionary<string, double> ColumnWidths { get; set; } = [];
    public List<string> SelectedPaths { get; set; } = [];
    public double ScrollOffset { get; set; }
    public double HorizontalScrollOffset { get; set; }
    public bool TerminalVisible { get; set; }
    public double TerminalHeight { get; set; } = 240;

    internal WorkspaceTabState WithCurrentHeader(AppSettings Settings, string Alias, bool IsPinned)
    {
        var Copy = (WorkspaceTabState)this.MemberwiseClone();
        Copy.Settings = Settings;
        Copy.Alias = Alias;
        Copy.IsPinned = IsPinned;
        return Copy;
    }
}

internal sealed class WorkspacePaneState
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowSidebar { get; set; }
    public string? Split { get; set; }
    public double Ratio { get; set; } = .5;
    public WorkspacePaneState? First { get; set; }
    public WorkspacePaneState? Second { get; set; }
    public List<int> Tabs { get; set; } = [];
    public int ActiveTab { get; set; }
}

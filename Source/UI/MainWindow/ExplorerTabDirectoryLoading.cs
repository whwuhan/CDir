using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private const int DirectoryFirstBatch = 64;
    private const int DirectoryReadBatch = 256;
    private const int DirectoryUiBatch = 64;
    private static readonly TimeSpan DirectoryUiBudget = TimeSpan.FromMilliseconds(4);
    private TaskCompletionSource? FolderListingCompletion;

    private IReadOnlyList<FileEntry> ReadDriveRows(FolderNode[] Roots)
    {
        var Drives = AppMain.SmokeTest ? Roots.Select(Node => new DriveEntry(Node.Name, Node.FullPath, "")) : this.Files.GetRoots();
        return Drives.Select(Drive => new FileEntry
        {
            Name = Drive.Name, FullPath = Drive.FullPath, IsDirectory = true, IsDrive = true, TypeKey = "DriveLocal"
        }).ToArray();
    }

    private static List<FileEntry> ReadFileBatch(IEnumerator<FileEntry> Reader, int Limit, CancellationToken Token)
    {
        var Rows = new List<FileEntry>(Limit);
        while (Rows.Count < Limit)
        {
            Token.ThrowIfCancellationRequested();
            if (!Reader.MoveNext()) break;
            Rows.Add(Reader.Current);
        }
        return Rows;
    }

    private static List<FileEntry> ReadCompleteFolder(IReadOnlyList<FileEntry> First, IEnumerator<FileEntry> Reader,
        CancellationToken Token)
    {
        var Rows = new List<FileEntry>(First);
        while (Reader.MoveNext())
        {
            Token.ThrowIfCancellationRequested();
            Rows.Add(Reader.Current);
        }
        return Rows;
    }

    private async Task PopulateFolderAsync(ObservableCollection<FileEntry> Rows, IEnumerator<FileEntry> Reader,
        int Navigation, CancellationToken Token)
    {
        bool Current() => !Token.IsCancellationRequested && !this.WindowClosed && Navigation == this.NavigationVersion
            && ReferenceEquals(this.FolderEntries, Rows);
        using var Reading = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var Batches = Channel.CreateUnbounded<List<FileEntry>>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });
        var Use12HourClock = this.Settings.Use12HourClock;
        var Producer = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    var Batch = ReadFileBatch(Reader, DirectoryReadBatch, Reading.Token);
                    // Format the values before the rows enter the UI's item source.
                    // The properties invalidate their caches if the settings change.
                    foreach (var Entry in Batch)
                    {
                        Entry.Use12HourClock = Use12HourClock;
                        _ = Entry.DisplayModified;
                        _ = Entry.DisplaySize;
                    }
                    if (Batch.Count > 0) Batches.Writer.TryWrite(Batch);
                    if (Batch.Count < DirectoryReadBatch) break;
                }
                Batches.Writer.TryComplete();
            }
            catch (Exception Error) { Batches.Writer.TryComplete(Error); }
        });
        // Let WPF paint the first view and let input through before publishing more rows.
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            await foreach (var Batch in Batches.Reader.ReadAllAsync(Token))
            {
                for (var Offset = 0; Offset < Batch.Count;)
                {
                    var ReleasedThumb = await this.WaitForFileThumbAsync(Token);
                    if (!Current()) return;
                    var Started = Stopwatch.GetTimestamp();
                    var End = Math.Min(Batch.Count, Offset + DirectoryUiBatch);
                    var Today = DateTime.Today;
                    var RestoreAnchor = ReferenceEquals(this.Entries, Rows) ? this.CaptureLoadingAnchor(ReleasedThumb) : null;
                    do
                    {
                        var Entry = Batch[Offset++];
                        Entry.Use12HourClock = this.Settings.Use12HourClock;
                        Entry.VersionStatus = this.CachedVersionStatus(Entry.FullPath);
                        this.AssignFileGroup(Entry, Today);
                        Rows.Add(Entry);
                    } while (Offset < End && Stopwatch.GetElapsedTime(Started) < DirectoryUiBudget);
                    RestoreAnchor?.Invoke();
                    this.UpdateCounts();
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }
        }
        finally
        {
            Reading.Cancel();
            await Producer;
        }
    }

    private Action? CaptureLoadingAnchor(bool KeepFirstRow = false)
    {
        if (this.ActiveFileItems.Items.Count == 0
            || FindVisualChild<ScrollViewer>(this.ActiveFileControl) is not { } Viewer) return null;
        var Items = this.ActiveFileItems.Items;
        if (this.IsDetailsView)
        {
            if (this.FileGroupProperty.Length != 0) return null;
            var Offset = Viewer.VerticalOffset;
            if ((!KeepFirstRow && Offset <= 0) || (int)Offset >= Items.Count) return null;
            var Index = (int)Offset;
            var Item = Items[Index];
            return () =>
            {
                var NewIndex = Items.IndexOf(Item);
                if (NewIndex >= 0 && NewIndex != Index) Viewer.ScrollToVerticalOffset(Offset + NewIndex - Index);
            };
        }
        if (FindVisualChild<FileTilePanel>(this.FileTiles) is not { } Tiles
            || (!KeepFirstRow && Viewer.VerticalOffset == 0 && Viewer.HorizontalOffset == 0)) return null;
        var First = Tiles.ViewportItems().First;
        if (First >= Items.Count) return null;
        var Anchor = Items[First];
        var Before = Tiles.ItemBounds(First);
        var OffsetInViewport = new Vector(Before.X - Viewer.HorizontalOffset, Before.Y - Viewer.VerticalOffset);
        return () =>
        {
            var Index = Items.IndexOf(Anchor);
            if (Index < 0 || !Tiles.Grouped && Index == First) return;
            Tiles.KeepViewportItem(Anchor, OffsetInViewport);
        };
    }
}

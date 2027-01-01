using System.Windows.Threading;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private CancellationTokenSource? FolderSizeCancellation;
    private Task FolderSizeTask = Task.CompletedTask;
    private Func<string, CancellationToken, Func<FolderSizeResult, Task>?, Task<FolderSizeResult?>> ReadFolderSize = FolderSizeService.MeasureAsync;

    private void CancelFolderSizes()
    {
        this.FolderSizeCancellation?.Cancel();
        this.FolderSizeCancellation = null;
    }

    private void QueueFolderSizes()
    {
        this.CancelFolderSizes();
        if (this.FolderListingCompletion is not null || !this.Settings.CalculateFolderSizes || this.WindowClosed || !this.IsTabSelected || this.IsVirtualLocation || this.Entries.Count == 0
            || this.Settings.HiddenColumns?.Contains(nameof(FileEntry.Size)) == true) return;
        var Cancellation = new CancellationTokenSource();
        this.FolderSizeCancellation = Cancellation;
        this.FolderSizeTask = this.UpdateFolderSizesAsync(this.Entries, this.NavigationVersion, Cancellation);
    }

    private void ApplyFolderSizePreference(bool Calculate)
    {
        if (Calculate == this.Settings.CalculateFolderSizes) return;
        this.Settings.CalculateFolderSizes = Calculate;
        if (Calculate) { this.QueueFolderSizes(); return; }
        this.CancelFolderSizes();
        var RestoreAnchor = this.CaptureLoadingAnchor();
        foreach (var Entry in this.Entries.Concat(this.FolderEntries).Distinct())
            if (Entry.IsDirectory && Entry.Size is not null)
                this.UpdateFileRowOrder(Entry, this.SortProperty == nameof(FileEntry.Size), Entry.ResetFolderSize);
        RestoreAnchor?.Invoke();
    }

    private async Task UpdateFolderSizesAsync(IReadOnlyList<FileEntry> Listed, int Version, CancellationTokenSource Cancellation)
    {
        var Token = Cancellation.Token;
        var Reader = this.ReadFolderSize;
        var Seen = new HashSet<FileEntry>();
        bool Current() => !Token.IsCancellationRequested && !this.WindowClosed && this.IsTabSelected
            && this.Settings.CalculateFolderSizes
            && Version == this.NavigationVersion && ReferenceEquals(Listed, this.Entries);
        try
        {
            await Task.Delay(350, Token);
            while (Current())
            {
                var Batch = this.View?.Cast<FileEntry>().Where(Entry => Entry.IsDirectory && !Entry.FolderSizeComplete && Seen.Add(Entry)).ToArray() ?? [];
                foreach (var Entry in Batch)
                {
                    if (!Current()) return;
                    async Task Apply(FolderSizeResult Result, bool Final)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!Current()) return;
                            var Sorted = this.SortProperty == nameof(FileEntry.Size);
                            if (Sorted && !Final) return;
                            var RestoreAnchor = Sorted ? this.CaptureLoadingAnchor() : null;
                            this.UpdateFileRowOrder(Entry, Sorted && Entry.Size != Result.Bytes,
                                () => Entry.UpdateFolderSize(Result.Bytes, Result.Complete));
                            RestoreAnchor?.Invoke();
                        }, DispatcherPriority.Background, Token);
                    }
                    var Result = await Task.Run(() => Reader(Entry.FullPath, Token, Size => Apply(Size, Final: false)), Token);
                    if (Result is { } Size) await Apply(Size, Final: true);
                    await Task.Delay(15, Token);
                }
                if (!this.Searching) break;
                await Task.Delay(200, Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception Error) when (Error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        finally
        {
            if (ReferenceEquals(this.FolderSizeCancellation, Cancellation)) this.FolderSizeCancellation = null;
            Cancellation.Dispose();
        }
    }
}

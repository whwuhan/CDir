using System.IO;
using System.Security.Cryptography;
using System.Xml.Linq;
using CDir.Localization;
using CDir.Models;

namespace CDir.Services;

internal sealed class PairedFileIntegration(string? TestRoot = null)
{
    private static readonly SemaphoreSlim TransferGate = new(1);
    private readonly VersionControlService Commands = new(Timeout: TimeSpan.FromMinutes(2));
    private sealed record Checkout(string Root, bool Git, string Tool);
    private sealed record SvnBase(string Checksum, string Uuid, string Path, string Revision, string ChangedRevision);
    private sealed record FileState(Checkout Checkout, string Relative, bool Tracked, bool Clean, bool Blocked,
        string Signature, string? Head = null, string? Blob = null, SvnBase? Pristine = null);
    private sealed record FileStamp(bool Exists, long Length, DateTime WriteTime)
    {
        internal static FileStamp Read(string PathName)
        {
            var File = new FileInfo(PathName);
            return File.Exists ? new(true, File.Length, File.LastWriteTimeUtc) : new(false, 0, default);
        }
    }

    internal sealed record Transfer(string Source, string Target, bool IsDirectory = false);
    private sealed record Prepared(Transfer File, FileState From, FileState To, FileStamp Source, FileStamp Target,
        byte[]? TargetHash, bool Conflict, bool SameContents);
    private sealed record Applied(Prepared Plan, FileState State, byte[] Hash, string? Backup, bool Added,
        string[] CreatedDirectories, string[] SvnParents);

    internal sealed class ConflictException(string Path, Func<CancellationToken, Task<bool>>? ForceCopy = null) : IOException(Path)
    {
        internal Func<CancellationToken, Task<bool>>? ForceCopy { get; } = ForceCopy;
    }

    internal sealed record BatchPlan(IReadOnlyList<Transfer> Conflicts, Func<bool, CancellationToken, Task<UndoBatch>> ApplyAsync);

    internal sealed class UndoBatch(IReadOnlyList<string> Targets, IReadOnlyList<string> RepositoryRoots,
        Func<CancellationToken, Task> Undo, Action Cleanup) : IDisposable
    {
        internal IReadOnlyList<string> Targets { get; } = Targets;
        internal IReadOnlyList<string> RepositoryRoots { get; } = RepositoryRoots;
        internal int Count => this.Targets.Count;
        internal Task UndoAsync(CancellationToken Token = default) => Undo(Token);
        public void Dispose() => Cleanup();
    }

    internal static string[] Destinations(IEnumerable<RepositoryPair> Pairs, string Source) =>
        Pairs.Where(Pair => Pair is not null).SelectMany(Pair => Pair.Destinations(Source)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal async Task<bool> ApplyAsync(string Source, string Target, CancellationToken Cancellation = default)
    {
        var Plan = await this.PrepareAsync([new(Source, Target)], Cancellation).ConfigureAwait(false);
        async Task<bool> Run(bool Force, CancellationToken Token)
        {
            using var Applied = await Plan.ApplyAsync(Force, Token).ConfigureAwait(false);
            return Applied.Count > 0;
        }
        if (Plan.Conflicts.Count > 0) throw new ConflictException(Target, Token => Run(true, Token));
        return await Run(false, Cancellation).ConfigureAwait(false);
    }

    internal async Task<BatchPlan> PrepareAsync(IReadOnlyList<Transfer> Files, CancellationToken Cancellation = default)
    {
        var Plans = new List<Prepared>();
        var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var Selection in Files.OrderBy(Item => Item.IsDirectory))
        {
            IEnumerable<Transfer> Items = Selection.IsDirectory ? this.ExpandFolder(Selection, Cancellation) : [Selection];
            foreach (var Item in Items)
            {
                Cancellation.ThrowIfCancellationRequested();
                if (Seen.Add(Item.Source + '\0' + Item.Target)
                    && await this.PrepareFileAsync(Item, Selection.IsDirectory, Cancellation).ConfigureAwait(false) is { } Plan)
                    Plans.Add(Plan);
            }
        }
        var Sources = Plans.Select(Plan => Plan.File.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var Targets = Plans.Select(Plan => Plan.File.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Targets.Count != Plans.Count || Sources.Overlaps(Targets)) throw Conflict(Plans[0].File.Target);
        return new(Plans.Where(Plan => Plan.Conflict).Select(Plan => Plan.File).ToArray(),
            (Force, Token) => this.ApplyBatchAsync(Plans, Force, Token));
    }

    private IEnumerable<Transfer> ExpandFolder(Transfer Folder, CancellationToken Cancellation)
    {
        var PathPair = new RepositoryPair(RepositoryPair.NormalizeFolder(Folder.Source), RepositoryPair.NormalizeFolder(Folder.Target));
        if (!PathPair.IsSeparate
            || TestRoot is not null && (!RepositoryPair.Within(TestRoot, PathPair.First) || !RepositoryPair.Within(TestRoot, PathPair.Second)))
            throw Conflict(Folder.Target);
        VerifyPath(PathPair.First);
        VerifyPath(PathPair.Second);
        if (File.Exists(PathPair.Second)) throw Conflict(Folder.Target);
        var Pending = new Stack<DirectoryInfo>();
        Pending.Push(new(PathPair.First));
        while (Pending.TryPop(out var Directory))
        {
            Cancellation.ThrowIfCancellationRequested();
            VerifyPath(Directory.FullName);
            foreach (var Entry in Directory.EnumerateFileSystemInfos())
            {
                Cancellation.ThrowIfCancellationRequested();
                if (Entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || Entry.Name.Equals(".svn", StringComparison.OrdinalIgnoreCase)
                    || (Entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (Entry is DirectoryInfo Child) Pending.Push(Child);
                else yield return new(Entry.FullName, Path.Combine(PathPair.Second, Path.GetRelativePath(PathPair.First, Entry.FullName)));
            }
        }
    }

    private async Task<Prepared?> PrepareFileAsync(Transfer File, bool FromFolder, CancellationToken Cancellation)
    {
        if (!Path.IsPathFullyQualified(File.Source) || !Path.IsPathFullyQualified(File.Target)) throw Conflict(File.Target);
        File = new(Path.GetFullPath(File.Source), Path.GetFullPath(File.Target));
        if (string.Equals(File.Source, File.Target, StringComparison.OrdinalIgnoreCase)
            || TestRoot is not null && (!RepositoryPair.Within(TestRoot, File.Source) || !RepositoryPair.Within(TestRoot, File.Target)))
            throw Conflict(File.Target);
        VerifyPath(File.Source);
        try
        {
            VerifyPath(File.Target);
            if (Directory.Exists(File.Target)) throw Conflict(File.Target);
        }
        catch (ConflictException) when (FromFolder)
        {
            // A recursive integration does not touch ignored source files, even
            // when their counterpart would otherwise be an obstruction.
            if ((await this.ReadStatesAsync(File.Source, Cancellation).ConfigureAwait(false)).All(IsIgnored)) return null;
            throw;
        }
        var Source = FileStamp.Read(File.Source);
        var Target = FileStamp.Read(File.Target);
        if (!Source.Exists) throw new FileNotFoundException(null, File.Source);
        byte[]? TargetHash = null;
        byte[]? SourceHash = null;
        if (FromFolder && Target.Exists && Source.Length == Target.Length)
        {
            TargetHash = await HashFileAsync(File.Target, Cancellation).ConfigureAwait(false);
            SourceHash = await HashFileAsync(File.Source, Cancellation).ConfigureAwait(false);
            if (SourceHash.AsSpan().SequenceEqual(TargetHash) && FileStamp.Read(File.Source) == Source && FileStamp.Read(File.Target) == Target) return null;
        }
        var SourceStates = await this.ReadStatesAsync(File.Source, Cancellation).ConfigureAwait(false);
        if (FromFolder && SourceStates.All(IsIgnored)) return null;
        var TargetStates = await this.ReadStatesAsync(File.Target, Cancellation).ConfigureAwait(false);
        var From = Choose(SourceStates, TargetStates, File.Source);
        if (FromFolder && IsIgnored(From)) return null;
        var To = Choose(TargetStates, [From], File.Target);
        if (string.Equals(From.Checkout.Root, To.Checkout.Root, StringComparison.OrdinalIgnoreCase)) throw Conflict(File.Target);

        var Same = false;
        var NeedsApproval = From.Blocked || To.Blocked;
        if (Target.Exists)
        {
            TargetHash ??= await HashFileAsync(File.Target, Cancellation).ConfigureAwait(false);
            SourceHash ??= await HashFileAsync(File.Source, Cancellation).ConfigureAwait(false);
            if (FromFolder && From.Clean && To.Tracked
                && (From.Blob is not null && From.Blob == To.Blob || From.Pristine is not null && From.Pristine.Checksum == To.Pristine?.Checksum)
                && FileStamp.Read(File.Source) == Source && FileStamp.Read(File.Target) == Target)
                return null; // The other side owns the only working-file edits.
            Same = !NeedsApproval && To.Tracked && SourceHash.AsSpan().SequenceEqual(TargetHash);
            if (!Same && !NeedsApproval)
                NeedsApproval = !To.Tracked || !To.Clean
                    || !await this.CanReplaceAsync(From, To, TargetHash, Cancellation).ConfigureAwait(false);
        }
        else if (!NeedsApproval)
            NeedsApproval = To.Tracked || !await this.CanAddAsync(From, To, Cancellation).ConfigureAwait(false);
        if (FileStamp.Read(File.Source) != Source || FileStamp.Read(File.Target) != Target) throw Conflict(File.Target);
        return new(File, From, To, Source, Target, TargetHash, NeedsApproval, Same);
    }

    private static bool IsIgnored(FileState State) => !State.Tracked
        && (State.Signature.StartsWith("!!", StringComparison.Ordinal) || State.Signature.StartsWith("ignored|", StringComparison.Ordinal));

    private async Task<UndoBatch> ApplyBatchAsync(IReadOnlyList<Prepared> Plans, bool Force, CancellationToken Cancellation)
    {
        if (!Force && Plans.Any(Plan => Plan.Conflict)) throw Conflict(Plans.First(Plan => Plan.Conflict).File.Target);
        await TransferGate.WaitAsync(Cancellation).ConfigureAwait(false);
        DirectoryInfo? Scratch = null;
        var Applied = new List<Applied>();
        try
        {
            // Recheck the whole selection before modifying any path.
            foreach (var Plan in Plans) await this.CheckPreparedAsync(Plan, Cancellation).ConfigureAwait(false);
            if (Plans.All(Plan => Plan.SameContents)) return new([], [], _ => Task.CompletedTask, () => { });
            Scratch = Directory.CreateTempSubdirectory("CDirPairedUndo-");
            foreach (var Plan in Plans.Where(Plan => !Plan.SameContents))
                await this.CopyFileAsync(Plan, Scratch.FullName, Applied, Cancellation).ConfigureAwait(false);
            var Owned = Scratch.FullName;
            return new(Applied.Select(File => File.Plan.File.Target).ToArray(),
                Applied.Select(File => File.Plan.To.Checkout.Root).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Token => this.UndoBatchAsync(Applied, Owned, Token), () => CleanScratch(Owned));
        }
        catch
        {
            if (Scratch is not null)
            {
                try
                {
                    await this.RestoreBatchAsync(Applied, Scratch.FullName, Verify: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception Rollback)
                {
                    throw new IOException(LanguageService.Text("PairRecoveryRequired", Scratch.FullName), Rollback);
                }
                CleanScratch(Scratch.FullName);
            }
            throw;
        }
        finally { TransferGate.Release(); }
    }

    private async Task CheckPreparedAsync(Prepared Plan, CancellationToken Cancellation)
    {
        VerifyPath(Plan.File.Source);
        VerifyPath(Plan.File.Target);
        if (FileStamp.Read(Plan.File.Source) != Plan.Source || FileStamp.Read(Plan.File.Target) != Plan.Target
            || Directory.Exists(Plan.File.Target)) throw Conflict(Plan.File.Target);
        var Source = Choose(await this.ReadStatesAsync(Plan.File.Source, Cancellation).ConfigureAwait(false), [Plan.To], Plan.File.Source);
        var Target = Choose(await this.ReadStatesAsync(Plan.File.Target, Cancellation).ConfigureAwait(false), [Plan.From], Plan.File.Target);
        if (Source != Plan.From || Target != Plan.To) throw Conflict(Plan.File.Target);
    }

    private async Task CopyFileAsync(Prepared Plan, string Scratch, List<Applied> AppliedFiles, CancellationToken Cancellation)
    {
        var Source = Plan.File.Source;
        var Target = Plan.File.Target;
        var Folder = Path.GetDirectoryName(Target)!;
        var NewFile = !Plan.Target.Exists;
        var Added = NewFile && !Plan.To.Tracked;
        var CreatedDirectories = new List<string>();
        var SvnParents = Added && !Plan.To.Checkout.Git
            ? await this.ReadUnversionedSvnParentsAsync(Plan.To.Checkout, Folder, Cancellation).ConfigureAwait(false) : [];
        var Temporary = TempBeside(Target);
        var Previous = Temporary + ".previous";
        var KeepPrevious = false;
        var Copied = false;
        try
        {
            for (var Next = Folder; !Directory.Exists(Next); Next = Path.GetDirectoryName(Next)!)
            {
                if (System.IO.File.Exists(Next)) throw Conflict(Target);
                CreatedDirectories.Add(Next);
            }
            VerifyPath(Folder);
            Directory.CreateDirectory(Folder);
            VerifyPath(Folder);
            // The native states were checked for the full batch and are checked
            // again after staging, immediately before changing the destination.
            VerifyPath(Source);
            await using (var Input = new FileStream(Source, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous))
            await using (var Output = new FileStream(Temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                if (FileStamp.Read(Source) != Plan.Source) throw Conflict(Source);
                await Input.CopyToAsync(Output, Cancellation).ConfigureAwait(false);
            }
            var IncomingHash = await HashFileAsync(Temporary, Cancellation).ConfigureAwait(false);
            await this.CheckPreparedAsync(Plan, Cancellation).ConfigureAwait(false);
            string? Backup = null;
            if (NewFile) System.IO.File.Move(Temporary, Target);
            else
            {
                if (!(await HashFileAsync(Target, Cancellation).ConfigureAwait(false)).AsSpan().SequenceEqual(Plan.TargetHash))
                    throw Conflict(Target);
                System.IO.File.Replace(Temporary, Target, Previous);
                KeepPrevious = true;
                try
                {
                    if (!(await HashFileAsync(Previous, CancellationToken.None).ConfigureAwait(false)).AsSpan().SequenceEqual(Plan.TargetHash))
                        throw Conflict(Target);
                    Backup = Path.Combine(Scratch, Guid.NewGuid().ToString("N") + ".original");
                    System.IO.File.Copy(Previous, Backup);
                    KeepPrevious = false;
                }
                catch
                {
                    if ((await HashFileAsync(Target, CancellationToken.None).ConfigureAwait(false)).AsSpan().SequenceEqual(IncomingHash))
                    {
                        System.IO.File.Replace(Previous, Target, null);
                        KeepPrevious = false;
                    }
                    throw;
                }
            }
            Copied = true;
            // Record the filesystem change before adding so a failed client call can be rolled back too.
            var Index = AppliedFiles.Count;
            AppliedFiles.Add(new(Plan, Plan.To, IncomingHash, Backup, Added, CreatedDirectories.ToArray(), SvnParents));
            if (Added) await this.AddAsync(Plan.To, Cancellation).ConfigureAwait(false);
            var Current = Choose(await this.ReadStatesAsync(Target, Cancellation).ConfigureAwait(false), [Plan.From], Target);
            if (Added && !IsAdded(Current)) throw Conflict(Target);
            AppliedFiles[Index] = AppliedFiles[Index] with { State = Current };
        }
        finally
        {
            TryDelete(Temporary);
            if (!KeepPrevious) TryDelete(Previous);
            if (!Copied) DeleteEmptyDirectories(CreatedDirectories);
        }
    }

    private async Task UndoBatchAsync(IReadOnlyList<Applied> Files, string Scratch, CancellationToken Cancellation)
    {
        await TransferGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try { await this.RestoreBatchAsync(Files, Scratch, Verify: true, Cancellation).ConfigureAwait(false); }
        finally { TransferGate.Release(); }
    }

    private async Task RestoreBatchAsync(IReadOnlyList<Applied> Files, string Scratch, bool Verify, CancellationToken Cancellation)
    {
        foreach (var File in Files) await this.CheckAppliedAsync(File, Verify, Cancellation).ConfigureAwait(false);

        var Restored = new List<(Applied File, string Copy, bool RemovedAdd, bool ChangedFile)>();
        var UnregisteredParents = new List<(Checkout Repo, string PathName)>();
        try
        {
            foreach (var File in Files.Reverse())
            {
                var Target = File.Plan.File.Target;
                var Copy = Path.Combine(Scratch, Guid.NewGuid().ToString("N") + ".applied");
                var Current = await this.CheckAppliedAsync(File, Verify, CancellationToken.None).ConfigureAwait(false);
                System.IO.File.Copy(Target, Copy);
                if (!(await HashFileAsync(Copy, CancellationToken.None).ConfigureAwait(false)).AsSpan().SequenceEqual(File.Hash))
                    throw Conflict(Target);
                var Index = Restored.Count;
                Restored.Add((File, Copy, false, false));
                if (File.Added && IsAdded(Current))
                {
                    await this.UnregisterAsync(Current, CancellationToken.None).ConfigureAwait(false);
                    Restored[Index] = (File, Copy, true, false);
                }
                if (File.Backup is { } Original) RestoreExisting(Original, Target);
                else System.IO.File.Delete(Target);
                Restored[Index] = (File, Copy, Restored[Index].RemovedAdd, true);
            }
            foreach (var (Repo, Parent) in Files.SelectMany(File => File.SvnParents.Select(Parent => (File.Plan.To.Checkout, Parent)))
                .Distinct().OrderByDescending(Item => Item.Parent.Length))
            {
                var Status = await this.SvnStatusAsync(Repo, Path.GetRelativePath(Repo.Root, Parent), CancellationToken.None).ConfigureAwait(false);
                if ((string?)Status?.Attribute("item") != "added") continue;
                // If another file was added here, keep its parent registration.
                var Descendants = await this.SvnAsync(Repo, ["status", "--xml", "--", Path.GetRelativePath(Repo.Root, Parent) + "@"], CancellationToken.None).ConfigureAwait(false);
                if (VersionControlService.ParseXml(Descendants).Descendants("wc-status").Count(Item =>
                    (string?)Item.Attribute("item") is "added" or "modified" or "deleted" or "replaced" or "conflicted") > 1) continue;
                await this.SvnAsync(Repo, ["revert", "--depth", "empty", "--", Path.GetRelativePath(Repo.Root, Parent) + "@"],
                    CancellationToken.None).ConfigureAwait(false);
                UnregisteredParents.Add((Repo, Parent));
            }
            DeleteEmptyDirectories(Files.SelectMany(File => File.CreatedDirectories).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(Path => Path.Length));
        }
        catch
        {
            try
            {
                foreach (var (Repo, Parent) in UnregisteredParents.AsEnumerable().Reverse())
                    await this.SvnAsync(Repo, ["add", "--parents", "--depth", "empty", "--", Path.GetRelativePath(Repo.Root, Parent) + "@"],
                        CancellationToken.None).ConfigureAwait(false);
                foreach (var (File, Copy, RemovedAdd, ChangedFile) in Restored.AsEnumerable().Reverse())
                {
                    var Target = File.Plan.File.Target;
                    if (ChangedFile)
                    {
                        if (File.Backup is not null) RestoreExisting(Copy, Target);
                        else System.IO.File.Copy(Copy, Target);
                    }
                    if (RemovedAdd) await this.AddAsync(File.Plan.To, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception Recovery)
            {
                throw new IOException(LanguageService.Text("PairRecoveryRequired", Scratch), Recovery);
            }
            throw;
        }
    }

    private async Task<FileState> CheckAppliedAsync(Applied File, bool Verify, CancellationToken Cancellation)
    {
        var Target = File.Plan.File.Target;
        VerifyPath(Target);
        if (!System.IO.File.Exists(Target)
            || !(await HashFileAsync(Target, Cancellation).ConfigureAwait(false)).AsSpan().SequenceEqual(File.Hash))
            throw Conflict(Target);
        var Current = Choose(await this.ReadStatesAsync(Target, Cancellation).ConfigureAwait(false), [File.Plan.From], Target);
        if (Verify && !SameFileState(Current, File.State) || !Verify && File.Added && Current.Tracked && !IsAdded(Current)) throw Conflict(Target);
        return Current;
    }

    private async Task<string[]> ReadUnversionedSvnParentsAsync(Checkout Repo, string Folder, CancellationToken Cancellation)
    {
        var Parents = new List<string>();
        for (var Current = Folder; !string.Equals(Current, Repo.Root, StringComparison.OrdinalIgnoreCase); Current = Path.GetDirectoryName(Current)!)
        {
            var Status = await this.SvnStatusAsync(Repo, Path.GetRelativePath(Repo.Root, Current), Cancellation).ConfigureAwait(false);
            if ((string?)Status?.Attribute("item") is not (null or "none" or "unversioned" or "ignored")) break;
            Parents.Add(Current);
        }
        return Parents.ToArray();
    }

    private Task<string> UnregisterAsync(FileState State, CancellationToken Cancellation) => State.Checkout.Git
        ? this.GitAsync(State.Checkout, ["update-index", "--force-remove", "--", State.Relative], Cancellation)
        : this.SvnAsync(State.Checkout, ["revert", "--depth", "empty", "--", State.Relative + "@"], Cancellation);

    private static bool SameFileState(FileState Current, FileState Expected) =>
        Current == Expected || Current.Checkout.Git && (Current with { Head = Expected.Head }) == Expected;

    private static bool IsAdded(FileState State) => State.Checkout.Git
        ? State.Tracked && State.Blob is null && State.Signature.StartsWith("A ", StringComparison.Ordinal)
        : State.Signature.StartsWith("added|", StringComparison.Ordinal);

    private static string TempBeside(string Target) => Path.Combine(Path.GetDirectoryName(Target)!, ".CDir-" + Guid.NewGuid().ToString("N") + ".tmp");

    private static void RestoreExisting(string Original, string Target)
    {
        var Temporary = TempBeside(Target);
        try
        {
            File.Copy(Original, Temporary);
            File.Replace(Temporary, Target, null);
        }
        finally { TryDelete(Temporary); }
    }

    private static void DeleteEmptyDirectories(IEnumerable<string> Directories)
    {
        foreach (var DirectoryPath in Directories)
            try { Directory.Delete(DirectoryPath); }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { }
    }

    private static void CleanScratch(string Scratch)
    {
        try
        {
            foreach (var PathName in Directory.EnumerateFiles(Scratch)) TryDelete(PathName);
            Directory.Delete(Scratch);
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { }
    }

    private async Task<FileState[]> ReadStatesAsync(string PathName, CancellationToken Cancellation)
    {
        for (string? Folder = Path.GetDirectoryName(PathName); Folder is not null; Folder = Path.GetDirectoryName(Folder))
        {
            if (TestRoot is not null && !RepositoryPair.Within(TestRoot, Folder)) break;
            var HasGit = Directory.Exists(Path.Combine(Folder, ".git")) || File.Exists(Path.Combine(Folder, ".git"));
            var HasSvn = Directory.Exists(Path.Combine(Folder, ".svn"));
            if (!HasGit && !HasSvn) continue;
            var States = new List<FileState>(2);
            var Relative = Path.GetRelativePath(Folder, PathName).Replace('\\', '/');
            if (HasGit) States.Add(await this.ReadGitAsync(Open(Folder, true), Relative, Cancellation).ConfigureAwait(false));
            if (HasSvn) States.Add(await this.ReadSvnAsync(Open(Folder, false), Relative, Cancellation).ConfigureAwait(false));
            return States.ToArray();
        }
        throw new InvalidOperationException(LanguageService.Text("PairRepositoryRequired", PathName));
    }

    private static Checkout Open(string Folder, bool Git)
    {
        var Tool = VersionControlService.FindExecutable(Git ? "git" : "svn");
        return Tool is not null ? new(Folder, Git, Tool)
            : throw new InvalidOperationException(LanguageService.Text("PairClientRequired", Git ? "Git" : "SVN"));
    }

    private static FileState Choose(FileState[] States, FileState[] Opposite, string PathName)
    {
        if (States.Length == 1) return States[0];
        var Owners = States.Where(State => State.Tracked).ToArray();
        if (Owners.Length == 1) return Owners[0];
        var Available = States.Where(State => !State.Blocked).ToArray();
        if (Owners.Length == 0 && Available.Length == 1) return Available[0];
        var OtherOwners = Opposite.Where(State => State.Tracked).ToArray();
        if (Owners.Length == 0 && (Opposite.Length == 1 || OtherOwners.Length == 1))
            return States.Single(State => State.Checkout.Git == (OtherOwners.FirstOrDefault() ?? Opposite[0]).Checkout.Git);
        throw Conflict(PathName);
    }

    private async Task<FileState> ReadGitAsync(Checkout Repo, string Relative, CancellationToken Cancellation)
    {
        var Root = (await this.GitAsync(Repo, ["rev-parse", "--show-toplevel"], Cancellation)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        if (!string.Equals(Path.GetFullPath(Root), Repo.Root, StringComparison.OrdinalIgnoreCase))
            throw Conflict(Path.Combine(Repo.Root, Relative));
        var Status = (await this.GitAsync(Repo, ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=all",
            "--ignored=matching", "--", Relative], Cancellation).ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var Index = (await this.GitAsync(Repo, ["ls-files", "-v", "--stage", "-z", "--", Relative], Cancellation).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var Head = (await this.GitAsync(Repo, ["rev-parse", "--verify", "--quiet", "HEAD"], Cancellation, AllowExitOne: true).ConfigureAwait(false)).Trim();
        var Blob = Head.Length == 0 ? null : await this.GitBlobAsync(Repo, Relative, Head, Cancellation).ConfigureAwait(false);
        var Tracked = Index.Length > 0 || Blob is not null || Status.Any(Row => !Row.StartsWith("??") && !Row.StartsWith("!!"));
        var Blocked = Index.Length > 1 || Index.Any(Row => !Row.StartsWith("H 100644 ") && !Row.StartsWith("H 100755 "))
            || Status.Any(Row => Row.Length < 3 || Row.StartsWith("!!") || Row.StartsWith("AA") || Row.StartsWith("DD")
                || Row[..2].Contains('U') || Row[..2].Contains('D') || Row[..2].Contains('T'));
        if (!Tracked && Status.Length == 0)
            Blocked |= (await this.Commands.RunAsync(Repo.Tool, Repo.Root, ["check-ignore", "--", "./" + Relative], Cancellation,
                AllowExitOne: true, IsolateGitConfig: TestRoot is not null).ConfigureAwait(false)).Length > 0;
        return new(Repo, Relative, Tracked, Status.Length == 0, Blocked, string.Join('\0', Status) + "|" + string.Join('\0', Index), Head, Blob);
    }

    private async Task<string?> GitBlobAsync(Checkout Repo, string Relative, string Commit, CancellationToken Cancellation, string? Alternate = null)
    {
        var Row = await this.GitAsync(Repo, ["ls-tree", "--full-tree", "-z", Commit, "--", Relative], Cancellation, Alternate: Alternate).ConfigureAwait(false);
        if (Row.Length == 0) return null;
        var Fields = Row.Split([' ', '\t'], 4);
        if (Fields.Length != 4 || Fields[1] != "blob" || Fields[0] is not ("100644" or "100755"))
            throw Conflict(Path.Combine(Repo.Root, Relative));
        return Fields[2];
    }

    private async Task<FileState> ReadSvnAsync(Checkout Repo, string Relative, CancellationToken Cancellation)
    {
        var Status = await this.SvnStatusAsync(Repo, Relative, Cancellation).ConfigureAwait(false);
        var Item = (string?)Status?.Attribute("item");
        var Tracked = Item is not (null or "none" or "unversioned" or "ignored");
        var Blocked = Item is not (null or "none" or "unversioned" or "normal" or "modified" or "added")
            || (string?)Status?.Attribute("tree-conflicted") == "true"
            || (string?)Status?.Attribute("file-external") == "true" || (string?)Status?.Attribute("switched") == "true"
            || (string?)Status?.Attribute("props") == "conflicted";
        SvnBase? Pristine = null;
        if (Tracked && !Blocked && Item != "added")
        {
            var Info = VersionControlService.ParseXml(await this.SvnAsync(Repo, ["info", "--xml", "--", Relative + "@"], Cancellation)
                .ConfigureAwait(false)).Root?.Element("entry");
            if ((string?)Info?.Attribute("kind") != "file"
                || (string?)Info.Element("wc-info")?.Element("checksum") is not { } Checksum
                || (string?)Info.Element("repository")?.Element("uuid") is not { } Uuid
                || (string?)Info.Element("relative-url") is not { } Url
                || (string?)Info.Attribute("revision") is not { } Revision
                || (string?)Info.Element("commit")?.Attribute("revision") is not { } Changed)
                Blocked = true;
            else Pristine = new(Checksum, Uuid, Uri.UnescapeDataString(Url[1..]), Revision, Changed);
        }
        // svn can emit XML attributes in a different order on consecutive calls.
        var Signature = Item + "|" + string.Join('\0', (Status?.Attributes() ?? [])
            .OrderBy(Attribute => Attribute.Name.LocalName, StringComparer.Ordinal).Select(Attribute => Attribute.ToString()));
        return new(Repo, Relative, Tracked, Item == "normal" && (string?)Status?.Attribute("props") is "normal" or "none", Blocked,
            Signature, Pristine: Pristine);
    }

    private async Task<XElement?> SvnStatusAsync(Checkout Repo, string Relative, CancellationToken Cancellation) =>
        VersionControlService.ParseXml(await this.SvnAsync(Repo, ["status", "--xml", "--depth", "empty", "--verbose",
            "--ignore-externals", "--no-ignore", "--", Relative + "@"], Cancellation).ConfigureAwait(false))
            .Descendants("wc-status").SingleOrDefault();

    private async Task<bool> CanReplaceAsync(FileState From, FileState To, byte[] TargetHash, CancellationToken Cancellation)
    {
        if (From.Checkout.Git && To.Checkout.Git)
        {
            if (From.Blob is null || To.Blob is null) return false;
            if (From.Blob == To.Blob) return true;
            var (Commit, Alternate) = await this.CommonGitBaseAsync(From, To, Cancellation).ConfigureAwait(false);
            return Commit is not null
                && await this.GitBlobAsync(From.Checkout, From.Relative, Commit, Cancellation, Alternate).ConfigureAwait(false) == To.Blob
                && await this.GitBlobAsync(From.Checkout, To.Relative, Commit, Cancellation, Alternate).ConfigureAwait(false) == To.Blob;
        }
        if (!From.Checkout.Git && !To.Checkout.Git)
        {
            if (From.Pristine is not { } SvnFrom || To.Pristine is not { } SvnTo) return false;
            if (SvnFrom.Checksum == SvnTo.Checksum) return true;
            if (SvnFrom.Uuid != SvnTo.Uuid || !long.TryParse(SvnFrom.Revision, out var SourceRevision)
                || !long.TryParse(SvnTo.ChangedRevision, out var TargetRevision) || TargetRevision >= SourceRevision) return false;
            try
            {
                var Hash = await this.HashSvnAsync(From, SvnTo.ChangedRevision, SHA1.HashDataAsync, Cancellation).ConfigureAwait(false);
                return string.Equals(Convert.ToHexString(Hash), SvnTo.Checksum, StringComparison.OrdinalIgnoreCase);
            }
            catch (InvalidOperationException) { return false; }
        }
        byte[]? Baseline = null;
        if (From.Blob is { } Blob)
            Baseline = await this.Commands.HashOutputAsync(From.Checkout.Tool, From.Checkout.Root,
                ["cat-file", "blob", Blob], SHA256.HashDataAsync, Cancellation, IsolateGitConfig: TestRoot is not null).ConfigureAwait(false);
        else if (From.Pristine is not null)
            Baseline = await this.HashSvnAsync(From, "BASE", SHA256.HashDataAsync, Cancellation).ConfigureAwait(false);
        return Baseline is not null && Baseline.AsSpan().SequenceEqual(TargetHash);
    }

    private async Task<bool> CanAddAsync(FileState From, FileState To, CancellationToken Cancellation)
    {
        if (From.Checkout.Git && To.Checkout.Git && From.Blob is not null && !string.IsNullOrEmpty(To.Head))
        {
            var (Commit, Alternate) = await this.CommonGitBaseAsync(From, To, Cancellation).ConfigureAwait(false);
            return Commit is not null
                && await this.GitBlobAsync(From.Checkout, From.Relative, Commit, Cancellation, Alternate).ConfigureAwait(false) is null
                && await this.GitBlobAsync(From.Checkout, To.Relative, Commit, Cancellation, Alternate).ConfigureAwait(false) is null;
        }
        if (!From.Checkout.Git && !To.Checkout.Git && From.Pristine is { } Pristine)
        {
            // A path introduced on this branch can be added. An inherited path might have been deleted on the other side.
            try
            {
                var Log = VersionControlService.ParseXml(await this.SvnAsync(From.Checkout,
                    ["log", "--xml", "--verbose", "--stop-on-copy", "--limit", "1", "-r", "1:" + Pristine.Revision,
                        "--", From.Relative + "@" + Pristine.Revision], Cancellation).ConfigureAwait(false));
                return Log.Descendants("path").Any(Entry => Entry.Value == Pristine.Path
                    && (string?)Entry.Attribute("action") == "A" && Entry.Attribute("copyfrom-path") is null);
            }
            catch (InvalidOperationException) { return false; }
        }
        return true;
    }

    private async Task<(string? Commit, string? Alternate)> CommonGitBaseAsync(FileState From, FileState To, CancellationToken Cancellation)
    {
        if (string.IsNullOrEmpty(From.Head) || string.IsNullOrEmpty(To.Head)) return (null, null);
        var Objects = (await this.GitAsync(To.Checkout, ["rev-parse", "--path-format=absolute", "--git-path", "objects"], Cancellation)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        if (!Path.IsPathFullyQualified(Objects)) return (null, null);
        var Alternate = "\"" + Objects.Replace('\\', '/') + "\"";
        try
        {
            var Bases = (await this.GitAsync(From.Checkout, ["merge-base", "--all", From.Head, To.Head], Cancellation,
                AllowExitOne: true, Alternate: Alternate).ConfigureAwait(false)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return (Bases.Length == 1 ? Bases[0] : null, Alternate);
        }
        catch (InvalidOperationException) { return (null, null); }
    }

    private Task<byte[]> HashSvnAsync(FileState State, string Revision,
        Func<Stream, CancellationToken, ValueTask<byte[]>> Hash, CancellationToken Cancellation) =>
        this.Commands.HashOutputAsync(State.Checkout.Tool, State.Checkout.Root, this.SvnArguments(
            ["cat", "--ignore-keywords", "-r", Revision, "--", State.Relative + "@" + State.Pristine!.Revision]), Hash, Cancellation);

    private Task<string> AddAsync(FileState To, CancellationToken Cancellation) => To.Checkout.Git
        ? this.GitAsync(To.Checkout, To.Blocked ? ["add", "--force", "--", To.Relative] : ["add", "--", To.Relative], Cancellation)
        : this.SvnAsync(To.Checkout, ["add", "--parents", "--depth", "empty", "--", To.Relative + "@"], Cancellation);

    private Task<string> GitAsync(Checkout Repo, string[] Arguments, CancellationToken Cancellation, bool AllowExitOne = false, string? Alternate = null) =>
        this.Commands.RunAsync(Repo.Tool, Repo.Root, ["--literal-pathspecs", .. Arguments], Cancellation, AllowExitOne, Alternate, TestRoot is not null);

    private Task<string> SvnAsync(Checkout Repo, string[] Arguments, CancellationToken Cancellation) =>
        this.Commands.RunAsync(Repo.Tool, Repo.Root, this.SvnArguments(Arguments), Cancellation);

    private string[] SvnArguments(string[] Arguments) => [Arguments[0], "--non-interactive", "--no-auth-cache",
        .. (TestRoot is null ? Array.Empty<string>() : new[] { "--config-dir", Path.Combine(TestRoot, "PairSvnConfig") }), .. Arguments[1..]];

    private static async Task<byte[]> HashFileAsync(string PathName, CancellationToken Cancellation)
    {
        await using var FileStream = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous);
        return await SHA256.HashDataAsync(FileStream, Cancellation).ConfigureAwait(false);
    }

    private static void VerifyPath(string PathName)
    {
        if (PathName.StartsWith(@"\\.\", StringComparison.Ordinal)) throw Conflict(PathName);
        for (string? Current = PathName; Current is not null; Current = Path.GetDirectoryName(Current))
        {
            var Name = Path.GetFileName(Current);
            if (Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || Name.Equals(".svn", StringComparison.OrdinalIgnoreCase)) throw Conflict(PathName);
            try { if ((File.GetAttributes(Current) & FileAttributes.ReparsePoint) != 0) throw Conflict(PathName); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void TryDelete(string PathName)
    {
        try { File.Delete(PathName); }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { }
    }

    private static ConflictException Conflict(string PathName) => new(PathName);
}

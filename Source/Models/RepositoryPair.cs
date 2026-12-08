using System.IO;

namespace CDir.Models;

internal sealed record RepositoryPair(string First, string Second)
{
    internal static string NormalizeFolder(string Folder)
    {
        if (!Path.IsPathFullyQualified(Folder) || Folder.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException(nameof(Folder));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
    }

    internal static bool Within(string Folder, string Item) => string.Equals(Folder, Item, StringComparison.OrdinalIgnoreCase)
        || Item.StartsWith(Path.EndsInDirectorySeparator(Folder) ? Folder : Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal bool IsSeparate => !Within(this.First, this.Second) && !Within(this.Second, this.First);

    internal IEnumerable<string> Destinations(string FilePath)
    {
        if (this.First is null || this.Second is null || !this.IsSeparate) yield break;
        if (Within(this.First, FilePath) && !string.Equals(this.First, FilePath, StringComparison.OrdinalIgnoreCase))
            yield return Path.Combine(this.Second, Path.GetRelativePath(this.First, FilePath));
        else if (Within(this.Second, FilePath) && !string.Equals(this.Second, FilePath, StringComparison.OrdinalIgnoreCase))
            yield return Path.Combine(this.First, Path.GetRelativePath(this.Second, FilePath));
    }
}

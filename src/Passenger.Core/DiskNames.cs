namespace Passenger.Core;

/// <summary>Paths compared as the disk that has them compares them, for what must not take one file for two: as
/// <see cref="PathNames.Comparer"/> does, and on macOS, whose disks have a letter with its accent and the letter with the
/// accent after it as one name, those for the same too. Where two are, one may be longer than the other, so that nothing is
/// cut off one by the other's length.</summary>
public static class DiskNames
{
    private static readonly PathComparer? Composing = OperatingSystem.IsMacOS() ? new(PathNames.IgnoresCase, Composes) : null;

    public static StringComparer Comparer { get; } = Composing ?? PathNames.Comparer;

    /// <summary>Whether two paths name one place.</summary>
    public static bool Same(string path, string other) => Comparer.Equals(path, other);

    /// <summary>Whether a path lies inside a folder, at any depth.</summary>
    public static bool IsUnder(string path, string folder) => PathNames.IsUnder(path, folder) || (Composing is { } composing && IsUnder(path, folder, composing));

    /// <summary>It by the path's own folder as deep as the other is.</summary>
    internal static bool IsUnder(ReadOnlySpan<char> path, ReadOnlySpan<char> folder, PathComparer names)
    {
        folder = folder.TrimEnd(PathNames.Separators);
        int deeper = path.CountAny(PathNames.Separators) - folder.CountAny(PathNames.Separators);
        foreach (ReadOnlySpan<char> above in PathNames.Above(path))
        {
            if (--deeper == 0)
            {
                return names.Same(above, folder);
            }
        }
        return false;
    }

    /// <summary>Whether a Mac's disk has both as one name: each of macOS's own does. NFS and the disks programs make (FUSE) take
    /// a name as it is given, as Linux does. Null for a folder that isn't there.</summary>
    private static bool? Composes(string folder)
    {
        try
        {
            return new DriveInfo(folder).DriveFormat is var system && system != "nfs" && !system.Contains("fuse", StringComparison.OrdinalIgnoreCase);
        }
        catch (DriveNotFoundException)
        {
            return null;
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}

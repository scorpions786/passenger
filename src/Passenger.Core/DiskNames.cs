namespace Passenger.Core;

/// <summary>Paths compared as the disk that has them compares them, for what must not take one file for two: as
/// <see cref="PathNames.Comparer"/> does, and on macOS, whose disks have a letter with its accent and the letter with the
/// accent after it as one name, those for the same too. Where two are, one may be longer than the other, so that nothing is
/// cut off one by the other's length.</summary>
public static class DiskNames
{
    private static readonly PathComparer? Composing = OperatingSystem.IsMacOS() ? new(PathNames.IgnoresCase, isComposing: true) : null;

    public static StringComparer Comparer { get; } = Composing ?? PathNames.Comparer;

    /// <summary>Whether two paths name one place.</summary>
    public static bool Same(string path, string other) => Comparer.Equals(path, other);

    /// <summary>Whether a path lies inside a folder, at any depth.</summary>
    public static bool IsUnder(string path, string folder) =>
        PathNames.IsUnder(path, folder) || (Composing is { } composing && composing.IsUnder(composing.Composed(path), composing.Composed(folder)));
}

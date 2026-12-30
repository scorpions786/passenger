using System.Globalization;

namespace Passenger.Core;

/// <summary>TFVC's own store at the top of a local workspace, a copy of every file there, which no walk of a folder
/// enters: $tf as Windows' clients name it and .tf as the others do, then with a number from 1 to 15 where the name was
/// taken. Whole names, never what begins so: main.tf and .tfignore are the person's.</summary>
public static class TfvcStore
{
    /// <summary>The store's names, each as written on every system: a folder opened here may have come from another.</summary>
    public static IReadOnlySet<string> Names { get; } = new HashSet<string>(new[] { "$tf", ".tf" }.SelectMany(name =>
        Enumerable.Range(0, 16).Select(n => n == 0 ? name : string.Create(CultureInfo.InvariantCulture, $"{name}{n}"))), StringComparer.Ordinal);

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> In = ((HashSet<string>)Names).GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Whether a folder of this name is the store, asked of a name inside a path, which takes no string of it.</summary>
    public static bool Is(ReadOnlySpan<char> name) => In.Contains(name);
}

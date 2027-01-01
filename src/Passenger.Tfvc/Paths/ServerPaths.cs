using System.Buffers;

namespace Passenger.Tfvc;

/// <summary>A server's paths (<c>$/Project/a.cs</c>): slashes between the names, case told apart nowhere, by the rules of
/// Microsoft's client (ported from its ServerPath.java and FileHelpers.java, named in the notices).</summary>
public static class ServerPaths
{
    public const string Root = "$/";

    /// <summary>The most characters one name has.</summary>
    private const int LongestName = 256;

    private static readonly SearchValues<char> Never = SearchValues.Create("\"/:<>\\|*?" + string.Concat(Enumerable.Range(0, ' ').Select(c => (char)c)));

    /// <summary>What tells two of them apart, for a table by them.</summary>
    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    public static bool Same(string path, string other) => Comparer.Equals(path, other);

    /// <summary>Whether a path is an item, or below it.</summary>
    public static bool Within(string path, string item) =>
        path.StartsWith(item, StringComparison.OrdinalIgnoreCase) && (path.Length == item.Length || item.EndsWith('/') || path[item.Length] == '/');

    /// <summary>The path of <paramref name="below"/>, names with slashes between them, under a folder.</summary>
    public static string Join(string folder, ReadOnlySpan<char> below) =>
        below.IsEmpty ? folder : folder.EndsWith('/') ? $"{folder}{below}" : $"{folder}/{below}";

    /// <summary>The names from a folder down to a path that <see cref="Within"/> says is its own; empty for the folder.</summary>
    public static ReadOnlySpan<char> Below(string path, string folder) => path.AsSpan(folder.Length).TrimStart('/');

    public static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Whether a server takes a file or folder of this name: one Windows takes, which the server's own rules are.</summary>
    public static bool TakesName(ReadOnlySpan<char> name) =>
        name.Length is > 0 and <= LongestName && name[0] != '$' && name[^1] != '.' && !char.IsWhiteSpace(name[^1]) && !name.ContainsAny(Never) && !IsDevice(name);

    private static bool IsDevice(ReadOnlySpan<char> name) => name.Length switch
    {
        3 => Is(name, "CON") || Is(name, "PRN") || Is(name, "AUX") || Is(name, "NUL"),
        4 => name[3] is >= '1' and <= '9' && (Is(name[..3], "COM") || Is(name[..3], "LPT")),
        _ => false,
    };

    private static bool Is(ReadOnlySpan<char> name, string device) => name.Equals(device, StringComparison.OrdinalIgnoreCase);
}

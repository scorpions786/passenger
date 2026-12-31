using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace Passenger.Tests.Tfvc;

/// <summary>Server paths ($/Project/a.cs) and local ones as they go over the wire (U:\home\anna\a.cs), as a
/// <see cref="StandInTfvc"/> reads them: neither tells case apart.</summary>
internal static partial class StandInPaths
{
    public const string Root = "$/";

    /// <summary>The longest server path a server of these versions has.</summary>
    public const int LongestServer = 399;

    /// <summary>Server paths in TEE's order, parents before what is in them.</summary>
    public static readonly Comparer<string> TopDown =
        Comparer<string>.Create((one, other) => string.CompareOrdinal(one.ToLowerInvariant(), other.ToLowerInvariant()));

    public static bool IsServer(string path) => path.StartsWith(Root, StringComparison.Ordinal);

    public static bool Same(string one, string other) => one.Equals(other, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a path is a folder or in it, however deep.</summary>
    public static bool Under(string path, string folder) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
        && (path.Length == folder.Length || folder[^1] is '/' or '\\' || path[folder.Length] is '/' or '\\');

    /// <summary>What a path becomes as a folder it is in, or is, becomes another.</summary>
    public static string Moved(string path, string folder, string to)
    {
        string rest = path[folder.Length..].TrimStart('/', '\\');
        return rest.Length == 0 ? to : Combined(to, rest.Replace(IsServer(to) ? '\\' : '/', IsServer(to) ? '/' : '\\'));
    }

    public static string Combined(string folder, string rest) => folder[^1] is '/' or '\\' ? folder + rest : folder + (IsServer(folder) ? '/' : '\\') + rest;

    /// <summary>A server path, then each folder it is in, the closest first and the root last.</summary>
    public static IEnumerable<string> Upward(string path)
    {
        for (; path != Root; path = Parent(path))
        {
            yield return path;
        }
        yield return Root;
    }

    /// <summary>The folder a path is in; the root's is itself.</summary>
    public static string Parent(string path)
    {
        int slash = path.LastIndexOfAny(['/', '\\']);
        return IsServer(path) ? path[..Math.Max(slash, Root.Length)].TrimEnd('/') is "$" or "" ? Root : path[..slash] : slash <= 2 ? path[..3] : path[..slash];
    }

    public static string Name(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>How many folders a path is below its root.</summary>
    public static int Depth(string path) => IsServer(path)
        ? path.Length == Root.Length ? 0 : path.Count(letter => letter == '/')
        : path.Length <= 3 ? 0 : path.Count(letter => letter == '\\');

    /// <summary>A path of this computer's as TFVC has it, on the wire and here: a Windows one as it is, any other on a drive U:.</summary>
    public static string Wire(string local) => local.StartsWith('/') ? "U:" + local.Replace('/', '\\') : local;

    /// <summary>A local path of the wire's as this computer writes it: <see cref="Wire"/> undone.</summary>
    public static string Native(string wire) => OperatingSystem.IsWindows() ? wire : wire["U:".Length..].Replace('\\', '/');

    public static bool IsPattern(string path) => path.AsSpan().ContainsAny('*', '?');

    /// <summary>Whether a path is one TEE writes, with a wildcard or without: canonical by its ServerPath, which takes no
    /// device's name and nothing that ends in a period or a space, and a local one on U: where this computer has no drives.</summary>
    public static bool Written(string path) => IsServer(path)
        ? path == Root || path.Length <= LongestServer && Server().IsMatch(path)
        : Local().IsMatch(path) && (OperatingSystem.IsWindows() || path.StartsWith("U:", StringComparison.Ordinal));

    [GeneratedRegex(@"^\$(/(?!\$|(?i:con|prn|aux|nul|com[1-9]|lpt[1-9])(/|\z))[^/\\:""<>|\x00-\x1f]{1,256}(?<![\s.]))+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Server();

    [GeneratedRegex(@"^[A-Za-z]:(\\|(\\(?!\.{1,2}(\\|\z))[^/\\:""<>|\x00-\x1f]+)+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Local();
}

/// <summary>Which items a request means: a path, or a folder with a pattern for the names in it, and how deep.</summary>
/// <param name="Path">The path without its pattern.</param>
/// <param name="Pattern">The last part where it has a wildcard; null for one item.</param>
/// <param name="Recursion">None, OneLevel or Full.</param>
/// <param name="DeletionId">Which of the items deleted at the path is meant; 0 for one that isn't deleted.</param>
internal sealed record StandInSpec(string Path, string? Pattern, string Recursion, int DeletionId)
{
    public bool IsServer => StandInPaths.IsServer(Path);

    /// <summary>The path as it was asked.</summary>
    public string Whole => Pattern is null ? Path : StandInPaths.Combined(Path, Pattern);

    /// <summary>Whether it means one path and nothing beside it.</summary>
    public bool IsOne => Pattern is null && Recursion == "None";

    /// <summary>Whether it means a path of its own kind, server or local, as TEE's ParsedItemSpec matches one.</summary>
    public bool Matches(string path)
    {
        bool direct = path.Length > Path.Length && StandInPaths.Under(path, Path) && StandInPaths.Same(StandInPaths.Parent(path), Path);
        return Recursion switch
        {
            "Full" => StandInPaths.Under(path, Path) && Named(path),
            "OneLevel" => (direct || StandInPaths.Same(path, Path)) && Named(path),
            _ => Pattern is null ? StandInPaths.Same(path, Path) : direct && Named(path),
        };
    }

    /// <summary>Whether a name is as the pattern has it; one without a period matches as if it ended in one, "*.*" too.</summary>
    private bool Named(string path)
    {
        string name = StandInPaths.Name(path);
        return Pattern is null || FileSystemName.MatchesSimpleExpression(Pattern, name)
            || !name.Contains('.', StringComparison.Ordinal) && FileSystemName.MatchesSimpleExpression(Pattern, name + ".");
    }
}

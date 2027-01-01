using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Which item of the server each file on this machine is, by the folders a workspace maps: the deepest one a path
/// lies in says, a cloaked one that it is kept off the machine, one mapped with its own files alone nothing of what is
/// further below. By the rules of Microsoft's client (ported from its WorkingFolder.java, named in the notices), but for
/// one: a file lying where the workspace would put another item is no item of it.</summary>
public sealed class Mappings
{
    private readonly Folder[] folders;

    /// <summary>The items mapped by themselves.</summary>
    private readonly HashSet<string> named;

    /// <summary>The mappings of a workspace's <paramref name="folders"/>. Asks the disk where each really is, so never on
    /// the window's thread.</summary>
    public Mappings(IReadOnlyList<WorkingFolder> folders)
    {
        this.folders = [.. folders.Where(f => f.Type == WorkingFolderType.Cloak || f.Local is { Length: > 0 })
            .Select(f => f.Type == WorkingFolderType.Cloak ? new Folder(f.ServerItem, null, null, f.Depth == RecursionType.OneLevel)
                : new Folder(f.ServerItem, LocalPaths.Real(f.Local!), Path.TrimEndingDirectorySeparator(f.Local!), f.Depth == RecursionType.OneLevel))];
        named = new HashSet<string>(this.folders.Select(f => f.Server), ServerPaths.Comparer);
        string[] mapped = [.. this.folders.Select(f => f.Here).OfType<string>()];
        Mapped = new LandingTops(mapped);
        Tops = [.. mapped.Where(m => !mapped.Any(other => PathNames.IsUnder(m, other))).Distinct(PathNames.Comparer)];
    }

    /// <summary>The folders on this machine the workspace has, none of them inside another.</summary>
    public IReadOnlyList<string> Tops { get; }

    /// <summary>All of them, those inside others too.</summary>
    internal LandingTops Mapped { get; }

    /// <summary>The server's item a file or folder is, there or not; null for one the workspace doesn't map or keeps off,
    /// and for a name no server takes.</summary>
    public string? ServerOf(string path) => ToServer(path) is { } item && ToHere(item) is { } here && PathNames.Same(here, path) ? item : null;

    /// <summary>The one of <see cref="Tops"/> a file or folder of the workspace's lies in; null for what is none of it.</summary>
    public string? TopOf(string path) => ServerOf(path) is null ? null : Tops.FirstOrDefault(top => PathNames.Within(path, top));

    /// <summary>The server's folders that between them hold all the workspace has in a folder of this machine: the folder's
    /// own item, and each folder mapped below it.</summary>
    public IReadOnlyList<string> Under(string folder) =>
        [.. folders.Where(f => f.Here is { } here && PathNames.IsUnder(here, folder)).Select(f => f.Server).Prepend(ServerOf(folder)).OfType<string>().Distinct(ServerPaths.Comparer)];

    /// <summary>Whether an item is mapped by itself, so that it may lie elsewhere than in its folder's place.</summary>
    internal bool Names(string item) => named.Contains(item);

    /// <summary>Where the workspace has a server's item on this machine, there or not; null where it has it nowhere.</summary>
    public string? LocalOf(string item) => ToHere(item) is { } here && ToServer(here) is { } back && ServerPaths.Same(back, item) ? here : null;

    /// <summary>Where an item is that its server says is at <paramref name="told"/>; null where that is where the folders put
    /// it, as it is but for one not got again since a folder was mapped otherwise, or spelled otherwise here. Asks the disk
    /// for such a one.</summary>
    internal string? Elsewhere(string item, string told) => ToHere(item, asMapped: true) is { } here && PathNames.Same(here, told) ? null : LocalPaths.Real(told);

    /// <summary>Where the disk has an item that its server says is at <paramref name="told"/>.</summary>
    internal string PlaceOf(string item, string told) => Elsewhere(item, told) ?? ToHere(item)!;

    /// <summary>A path as the workspace names it, which its server is told; null where that is as the disk does. What is mapped
    /// may be a whole drive, whose name ends with a separator.</summary>
    internal string? ToldOf(string path) => HereOf(path) is { Here: { } here, Mapped: { } mapped } && !string.Equals(here, mapped, StringComparison.Ordinal)
        ? Path.Join(mapped, PathNames.Below(path, here)) : null;

    /// <summary>The deepest mapped folder a path lies in.</summary>
    private Folder? HereOf(string path)
    {
        Folder? nearest = null;
        foreach (Folder folder in folders)
        {
            if (folder.Here is { } here && here.Length > (nearest?.Here!.Length ?? 0) && PathNames.Within(path, here))
            {
                nearest = folder;
            }
        }
        return nearest;
    }

    private string? ToServer(string path)
    {
        if (HereOf(path) is not { Here: { } top } nearest)
        {
            return null;
        }
        ReadOnlySpan<char> below = PathNames.Below(path, top);
        if ((nearest.OwnFilesOnly && below.ContainsAny(PathNames.Separators)) || !TakesNames(below))
        {
            return null;
        }
        string item = ServerPaths.Join(nearest.Server, PathNames.Slashed(below.ToString()));
        foreach (Folder folder in folders)
        {
            if (folder.Here is null && folder.Server.Length > nearest.Server.Length && ServerPaths.Within(item, folder.Server))
            {
                return null;
            }
        }
        return item;
    }

    /// <param name="asMapped">Whether by its folder's path as the workspace names it, not as the disk does.</param>
    private string? ToHere(string item, bool asMapped = false)
    {
        Folder? nearest = null;
        foreach (Folder folder in folders)
        {
            if (folder.Server.Length > (nearest?.Server.Length ?? 0) && ServerPaths.Within(item, folder.Server))
            {
                nearest = folder;
            }
        }
        // An item's names are looked at too: one that climbs or is spelled as no server would leads nowhere.
        if ((asMapped ? nearest?.Mapped : nearest?.Here) is not { } top || !TakesNames(ServerPaths.Below(item, nearest!.Server)))
        {
            return null;
        }
        ReadOnlySpan<char> below = ServerPaths.Below(item, nearest.Server);
        return below.IsEmpty ? top : Path.Join(top, OperatingSystem.IsWindows() ? below.ToString().Replace('/', '\\') : below);
    }

    private static bool TakesNames(ReadOnlySpan<char> below)
    {
        if (below.IsEmpty)
        {
            return true;
        }
        foreach (Range name in below.SplitAny(PathNames.Separators))
        {
            if (!ServerPaths.TakesName(below[name]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>A server's folder, and where it is here, as the disk names it and as the workspace does: null for one kept
    /// off this machine.</summary>
    private sealed record Folder(string Server, string? Here, string? Mapped, bool OwnFilesOnly);
}

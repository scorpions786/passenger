using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>The folders a workspace maps on this machine, those inside others too, and the files it maps by themselves. Each
/// may be a disk of its own mounted there, which Windows has as a link: what is asked of it is asked of that disk.</summary>
internal sealed class LandingTops(IEnumerable<string> tops)
{
    private readonly HashSet<string> tops = new(tops, PathNames.Comparer);
    private HashSet<string>? leading;

    /// <summary>The folders that lead to them.</summary>
    private HashSet<string> Leading
    {
        get
        {
            if (leading is null)
            {
                leading = new HashSet<string>(PathNames.Comparer);
                foreach (string top in tops)
                {
                    for (string? above = Path.GetDirectoryName(top); above is not null && leading.Add(above); above = Path.GetDirectoryName(above))
                    {
                    }
                }
            }
            return leading;
        }
    }

    public IReadOnlyCollection<string> All => tops;

    public bool Contains(string path) => tops.Contains(path);

    /// <summary>Whether a folder is one of them or leads to one, and may stand for that alone.</summary>
    public bool Leads(string folder) => tops.Contains(folder) || Leading.Contains(folder);

    /// <summary>Those a path is or lies in, the deepest first.</summary>
    public IEnumerable<string> Around(string path)
    {
        for (string? above = path; above is not null; above = Path.GetDirectoryName(above))
        {
            if (tops.TryGetValue(above, out string? top))
            {
                yield return top;
            }
        }
    }

    /// <summary>Whether a path is one of them that lies in no other.</summary>
    public bool IsOutermost(string path) => tops.Contains(path) && !Around(path).Skip(1).Any();

    /// <summary>What stands at a path, a link for itself but where a disk is mounted.</summary>
    public LandingThere There(string path) =>
        DiskGround.There(path) is var there && there == LandingThere.Link && tops.Contains(path) && Directory.Exists(path) ? LandingThere.Folder : there;

    /// <summary>Which folder a path is; null where none is there, or its disk doesn't say.</summary>
    public FileNumber? NumberOf(string folder) => FileIdentity.At(folder, follows: tops.Contains(folder));

    /// <summary>Whether a folder is there with anything of its own in it. One of these that lies in it is none of that, nor a
    /// folder that leads to such alone: they stand in the bare place of a disk that isn't mounted too, as what another disk
    /// is mounted in. Nor is what a system puts there by itself, on a blank disk too.</summary>
    public bool HoldsAny(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder).Any(one => tops.Contains(one) ? File.Exists(one) : !IsSystems(Path.GetFileName(one)) && (!Leading.Contains(one) || HoldsAny(one)));
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            // What it is refused, each file in it is too, and is left for that.
            return true;
        }
    }

    private static bool IsSystems(string name) => PathNames.IsSystemFile(name) || Systems.Contains(name);

    /// <summary>What Windows, macOS and Linux make at the top of each disk.</summary>
    private static readonly HashSet<string> Systems = new(StringComparer.OrdinalIgnoreCase)
    {
        "System Volume Information", "$RECYCLE.BIN", ".fseventsd", ".Spotlight-V100", ".Trashes", ".TemporaryItems", ".DocumentRevisions-V100", "lost+found",
    };
}

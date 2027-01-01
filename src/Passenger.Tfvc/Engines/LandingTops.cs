using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>The folders a workspace maps on this machine, those inside others too, and the files it maps by themselves. Each
/// may be a disk of its own mounted there, which Windows has as a link: what is asked of it is asked of that disk.</summary>
internal sealed class LandingTops(IEnumerable<string> tops)
{
    private readonly HashSet<string> tops = new(tops, PathNames.Comparer);

    public bool Contains(string path) => tops.Contains(path);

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

    /// <summary>Whether a folder is there with anything in it.</summary>
    public static bool HoldsAny(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder).Any();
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
}

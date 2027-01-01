using System.Runtime.InteropServices;
using Passenger.Core;

namespace Passenger.Vcs;

/// <summary>How each changed file is coloured, over every repository of a folder, and which files' colours one reading of
/// their changes moves from the reading before. A reading that finds what the last one did names no file and takes no
/// memory for the thousands it lists, so what shows the colours draws again only what another colour reached.</summary>
public sealed class ChangeColours
{
    private static readonly HashSet<string> None = [];

    private readonly Dictionary<string, Colour> colours = new(PathNames.Comparer);

    /// <summary>The latest reading's number, which every colour it found carries.</summary>
    private int reading;

    /// <summary>The lists it took, which never change once given.</summary>
    private IReadOnlyList<IChangedFile>[] taken = [];

    /// <summary>A file's colour, or null for one that did not change or was deleted, which no row shows.</summary>
    public ChangeKind? Of(string path) => colours.TryGetValue(path, out Colour held) ? held.Kind : null;

    /// <summary>Takes in the changes of each of <paramref name="repositories"/>, a file two list as the later one has it, and
    /// answers the files whose colour differs from before, those that have none any more among them. Lists it has taken
    /// already are not gone through again.</summary>
    public IReadOnlySet<string> Take(IReadOnlyList<IReadOnlyList<IChangedFile>> repositories)
    {
        if (Taken(repositories))
        {
            return None;
        }
        taken = [.. repositories];
        reading++;
        HashSet<string>? differ = null;
        int listed = 0;
        for (int r = 0; r < repositories.Count; r++)
        {
            IReadOnlyList<IChangedFile> changes = repositories[r];
            for (int i = 0; i < changes.Count; i++)
            {
                IChangedFile change = changes[i];
                if (change.Kind is ChangeKind.Deleted)
                {
                    continue;
                }
                ref Colour held = ref CollectionsMarshal.GetValueRefOrAddDefault(colours, change.Path, out bool known);
                bool again = known && held.Reading == reading;
                ChangeKind? before = !known ? null : again ? held.Before : held.Kind;
                held = new Colour(change.Kind, before, reading);
                listed += again ? 0 : 1;
                if (before != change.Kind)
                {
                    (differ ??= new HashSet<string>(PathNames.Comparer)).Add(change.Path);
                }
                else if (again)
                {
                    differ?.Remove(change.Path);
                }
            }
        }
        if (colours.Count > listed)
        {
            foreach ((string path, Colour held) in colours)
            {
                if (held.Reading != reading)
                {
                    colours.Remove(path);
                    (differ ??= new HashSet<string>(PathNames.Comparer)).Add(path);
                }
            }
        }
        return differ ?? None;
    }

    private bool Taken(IReadOnlyList<IReadOnlyList<IChangedFile>> lists)
    {
        for (int i = 0; i < lists.Count; i++)
        {
            if (i >= taken.Length || !ReferenceEquals(lists[i], taken[i]))
            {
                return false;
            }
        }
        return lists.Count == taken.Length;
    }

    /// <summary>A file's colour, the one the reading before the latest to list it gave it, and that latest's number.</summary>
    private readonly record struct Colour(ChangeKind Kind, ChangeKind? Before, int Reading);
}

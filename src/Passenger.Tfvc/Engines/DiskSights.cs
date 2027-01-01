using System.Collections.Concurrent;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What a plan sees of a workspace's folders as they are now, every place it may ask of looked at beforehand,
/// several at once.</summary>
internal sealed class DiskSights : ILandingSights
{
    private const int AtOnce = 8;

    private readonly Mappings mappings;
    private readonly JournalState state;
    private readonly ConcurrentDictionary<string, LandingSight> seen = new(PathNames.Comparer);
    private readonly Dictionary<string, bool> straight = new(PathNames.Comparer);
    private readonly HashSet<string> claimed;

    private DiskSights(Mappings mappings, JournalState state)
    {
        (this.mappings, this.state) = (mappings, state);
        claimed = new HashSet<string>(state.Batches.Where(batch => batch.Last == LandingLine.Claim)
            .SelectMany(batch => batch.Paths.Where(path => !batch.Backs[path.Unit]).SelectMany(path => (IEnumerable<string?>)[path.At, path.Was])).OfType<string>(), PathNames.Comparer);
    }

    public static DiskSights Of(IReadOnlyList<Landing> landings, Mappings mappings, JournalState state, CancellationToken cancel)
    {
        DiskSights sights = new(mappings, state);
        HashSet<string> here = new(landings.Select(landing => landing.From?.Local).OfType<string>(), PathNames.Comparer);
        string[] places = [.. here.Concat(landings.Select(landing => landing.To?.Local).OfType<string>()).Distinct(PathNames.Comparer)];
        ApartScheduler.ForEach("tfvc plan", places, AtOnce, cancel, place => sights.seen[place] = Look(place, here.Contains(place)));
        return sights;
    }

    public LandingSight At(string path) => seen.GetOrAdd(path, static path => Look(path, isHad: false));

    public LeftWhy? Barred(string path) =>
        !IsWritten(path) ? LeftWhy.NameNotTaken
        : !mappings.Tops.Any(top => PathNames.Within(path, top)) || !IsStraight(path) ? LeftWhy.OutsideMapping
        : state.Edits.ContainsKey(path) ? LeftWhy.CheckedOut
        : claimed.Contains(path) ? LeftWhy.ClaimedElsewhere : null;

    public string? Told(string path) => mappings.ToldOf(path);

    /// <summary>Whether a path is text a file system and a journal take as it is: half a character is none.</summary>
    private static bool IsWritten(string path)
    {
        for (int at = 0; at < path.Length; at++)
        {
            if (char.IsSurrogate(path[at]) && !(at + 1 < path.Length && char.IsSurrogatePair(path[at], path[++at])))
            {
                return false;
            }
        }
        return !path.Contains('\0');
    }

    /// <summary>Whether no link on the way leads elsewhere: a folder that is one may end anywhere.</summary>
    private bool IsStraight(string path)
    {
        if (mappings.Tops.Any(top => PathNames.Same(path, top)))
        {
            return true;
        }
        string folder = Path.GetDirectoryName(path)!;
        if (!straight.TryGetValue(folder, out bool isSo))
        {
            straight.Add(folder, isSo = PathNames.Same(PathNames.Canonical(folder), folder));
        }
        return isSo;
    }

    /// <param name="isHad">Whether the workspace has a file there: one still marked as the server's own isn't read, as it is
    /// proven before anything takes its place.</param>
    private static LandingSight Look(string path, bool isHad)
    {
        LandingThere there = DiskGround.There(path);
        if (there != LandingThere.File)
        {
            return new LandingSight(there);
        }
        try
        {
            if (isHad && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            {
                return new LandingSight(LandingThere.File);
            }
            using FileStream file = TfvcContents.Reading(path);
            return new LandingSight(LandingThere.File, TfvcContents.HashOf(file));
        }
        catch (Exception gone) when (gone is FileNotFoundException or DirectoryNotFoundException)
        {
            return new LandingSight(LandingThere.Nothing);
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            return new LandingSight(LandingThere.Other);
        }
    }
}

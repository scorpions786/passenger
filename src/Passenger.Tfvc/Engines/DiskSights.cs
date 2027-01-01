using System.Collections.Concurrent;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What a plan sees of a workspace's folders as they are now, every place it may ask of looked at beforehand,
/// several at once.</summary>
internal sealed class DiskSights : ILandingSights
{
    private const int AtOnce = 8;

    private readonly Mappings mappings;
    private readonly LandingTops tops;
    private readonly JournalState state;
    private readonly ConcurrentDictionary<string, LandingSight> seen = new(PathNames.Comparer);
    private readonly Dictionary<string, bool> straight = new(PathNames.Comparer);
    private readonly HashSet<string> claimed;
    private readonly HashSet<string> away;

    private DiskSights(Mappings mappings, JournalState state, IEnumerable<string> away)
    {
        this.away = new HashSet<string>(away, PathNames.Comparer);
        (this.mappings, tops, this.state) = (mappings, mappings.Mapped, state);
        claimed = new HashSet<string>(state.Batches.Where(batch => batch.Last == LandingLine.Claim)
            .SelectMany(batch => batch.Paths.Where(path => !batch.Backs[path.Unit]).SelectMany(path => (IEnumerable<string?>)[path.At, path.Was])).OfType<string>(), PathNames.Comparer);
    }

    /// <param name="away">Those of the workspace's folders that aren't to be believed: see <see cref="FoldersOf"/>.</param>
    public static DiskSights Of(IReadOnlyList<Landing> landings, Mappings mappings, JournalState state, IEnumerable<string> away, CancellationToken cancel)
    {
        DiskSights sights = new(mappings, state, away);
        HashSet<string> here = new(landings.Select(landing => landing.From?.Local).OfType<string>(), PathNames.Comparer);
        string[] places = [.. here.Concat(landings.Select(landing => landing.To?.Local).OfType<string>()).Distinct(PathNames.Comparer)];
        ApartScheduler.ForEach("tfvc plan", places, AtOnce, cancel, place => sights.seen[place] = sights.Look(place, here.Contains(place)));
        return sights;
    }

    /// <summary>The workspace's folders that something is to be landed in, as they are now: whether each has nothing in it or
    /// isn't there, and whether an item landed is from it. Asked before anything in them is looked at, so that one that is
    /// another folder by the time of the landing is known for it.</summary>
    public static (LandingFolder Folder, bool IsBare, bool IsHad)[] FoldersOf(IReadOnlyList<Landing> landings, LandingTops tops)
    {
        Dictionary<string, (bool IsFile, bool IsHad)> landed = new(PathNames.Comparer);
        foreach (Landing landing in landings)
        {
            foreach (LandingPlace place in PlacesOf(landing))
            {
                foreach (string top in tops.Around(place.Local))
                {
                    (bool isFile, bool isHad) = landed.GetValueOrDefault(top);
                    landed[top] = (isFile || (landing.Type != ItemType.Folder && PathNames.Same(place.Local, top)), isHad || (place == landing.From && IsIn(place.Local, landing.Type, top)));
                }
            }
        }
        return [.. landed.Select(one =>
        {
            // A file may be mapped by itself: the folder it is in says it then.
            string folder = one.Value.IsFile ? Path.GetDirectoryName(one.Key)! : one.Key;
            FileNumber? number = tops.NumberOf(folder);
            bool isThere = Directory.Exists(folder);
            return (new LandingFolder(one.Key, folder, isThere ? number : null, !isThere), !LandingTops.HoldsAny(folder), one.Value.IsHad);
        })];
    }

    /// <summary>Whether an item lies in one of the workspace's folders, which isn't empty then, or is the file mapped there.</summary>
    public static bool IsIn(string item, ItemType type, string top) => PathNames.IsUnder(item, top) || (type != ItemType.Folder && PathNames.Same(item, top));

    private static IEnumerable<LandingPlace> PlacesOf(Landing landing) => ((IEnumerable<LandingPlace?>)[landing.From, landing.To]).OfType<LandingPlace>();

    public LandingSight At(string path) => seen.GetOrAdd(path, path => Look(path, isHad: false));

    public LeftWhy? Barred(string path) =>
        !IsWritten(path) ? LeftWhy.NameNotTaken
        : !tops.Around(path).Any() || !IsStraight(path) ? LeftWhy.OutsideMapping
        : tops.Around(path).Any(away.Contains) ? LeftWhy.Away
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
        if (tops.Contains(path))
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
    private LandingSight Look(string path, bool isHad)
    {
        LandingThere there = tops.There(path);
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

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
    private readonly string[] away;

    private DiskSights(Mappings mappings, JournalState state, string[] away)
    {
        this.away = away;
        (this.mappings, this.state) = (mappings, state);
        claimed = new HashSet<string>(state.Batches.Where(batch => batch.Last == LandingLine.Claim)
            .SelectMany(batch => batch.Paths.Where(path => !batch.Backs[path.Unit]).SelectMany(path => (IEnumerable<string?>)[path.At, path.Was])).OfType<string>(), PathNames.Comparer);
    }

    /// <param name="away">Those of the workspace's folders that aren't to be believed: see <see cref="BareOf"/>.</param>
    public static DiskSights Of(IReadOnlyList<Landing> landings, Mappings mappings, JournalState state, string[] away, CancellationToken cancel)
    {
        DiskSights sights = new(mappings, state, away);
        HashSet<string> here = new(landings.Select(landing => landing.From?.Local).OfType<string>(), PathNames.Comparer);
        string[] places = [.. here.Concat(landings.Select(landing => landing.To?.Local).OfType<string>()).Distinct(PathNames.Comparer)];
        ApartScheduler.ForEach("tfvc plan", places, AtOnce, cancel, place => sights.seen[place] = sights.Look(place, here.Contains(place)));
        return sights;
    }

    /// <summary>The workspace's folders that something is to be landed in though they aren't there or have nothing in them,
    /// each with whether it isn't there and whether an item landed is from it.</summary>
    public static (string Top, bool IsMissing, bool IsHad)[] BareOf(IReadOnlyList<Landing> landings, Mappings mappings)
    {
        ILookup<string?, Landing> landed = landings.SelectMany(landing => PlacesOf(landing).Select(place => (Landing: landing, Top: mappings.Tops.FirstOrDefault(top => PathNames.Within(place.Local, top)))))
            .Distinct().ToLookup(one => one.Top, one => one.Landing, PathNames.Comparer);
        // A file may be mapped by itself: the folder it is in says it then.
        string FolderOf(string top) => landed[top].Any(landing => landing.Type != ItemType.Folder && PlacesOf(landing).Any(place => PathNames.Same(place.Local, top))) ? Path.GetDirectoryName(top)! : top;
        return [.. mappings.Tops.Where(top => landed.Contains(top) && !HoldsAny(FolderOf(top)))
            .Select(top => (top, !Directory.Exists(FolderOf(top)), landed[top].Any(landing => landing.From is { } had && IsIn(had.Local, landing.Type, top))))];
    }

    /// <summary>Whether an item lies in one of the workspace's folders, which isn't empty then, or is the file mapped there.</summary>
    public static bool IsIn(string item, ItemType type, string top) => PathNames.IsUnder(item, top) || (type != ItemType.Folder && PathNames.Same(item, top));

    private static IEnumerable<LandingPlace> PlacesOf(Landing landing) => ((IEnumerable<LandingPlace?>)[landing.From, landing.To]).OfType<LandingPlace>();

    private static bool HoldsAny(string folder)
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

    public LandingSight At(string path) => seen.GetOrAdd(path, path => Look(path, isHad: false));

    public LeftWhy? Barred(string path) =>
        !IsWritten(path) ? LeftWhy.NameNotTaken
        : !mappings.Tops.Any(top => PathNames.Within(path, top)) || !IsStraight(path) ? LeftWhy.OutsideMapping
        : away.Any(top => PathNames.Within(path, top)) ? LeftWhy.Away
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
    private LandingSight Look(string path, bool isHad)
    {
        LandingThere there = DiskGround.There(path);
        if (there == LandingThere.Link && mappings.Tops.Contains(path, PathNames.Comparer) && Directory.Exists(path))
        {
            // A disk mounted in a folder, which Windows has as a link.
            there = LandingThere.Folder;
        }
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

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
    private readonly ConcurrentDictionary<string, LandingSight> seen = new(DiskNames.Comparer);
    private readonly Dictionary<string, bool> straight = new(DiskNames.Comparer);
    private readonly HashSet<string> claimed;
    private readonly HashSet<string> away;

    private DiskSights(Mappings mappings, JournalState state, IEnumerable<string> away)
    {
        this.away = new HashSet<string>(away, DiskNames.Comparer);
        (this.mappings, tops, this.state) = (mappings, mappings.Mapped, state);
        claimed = new HashSet<string>(state.Batches.SelectMany(batch => batch.Paths.Where(path => batch.Holds(path.Unit)).SelectMany(path => (IEnumerable<string?>)[path.At, path.Was])).OfType<string>(), DiskNames.Comparer);
    }

    /// <param name="away">Those of the workspace's folders that aren't to be believed: see <see cref="FolderSights"/>.</param>
    public static DiskSights Of(IReadOnlyList<Landing> landings, Mappings mappings, JournalState state, IEnumerable<string> away, CancellationToken cancel)
    {
        DiskSights sights = new(mappings, state, away);
        HashSet<string> here = new(DiskNames.Comparer);
        // Where two items are told to be at one place, what stands there says whose it is.
        HashSet<string> twice = new(landings.Select(landing => landing.From?.Local).OfType<string>().Where(place => !here.Add(place)), DiskNames.Comparer);
        string[] places = [.. here.Concat(landings.Select(landing => landing.To?.Local).OfType<string>()).Distinct(DiskNames.Comparer)];
        ApartScheduler.ForEach("tfvc plan", places, AtOnce, cancel, place => sights.seen[place] = sights.Look(place, here.Contains(place) && !twice.Contains(place)));
        return sights;
    }

    public LandingSight At(string path) => seen.GetOrAdd(path, path => Look(path, isHad: false));

    public LeftWhy? Barred(string path) =>
        !IsWritten(path) ? LeftWhy.NameNotTaken
        : !tops.Around(path).Any() || !IsStraight(path) ? LeftWhy.OutsideMapping
        : tops.Around(path).Any(away.Contains) ? LeftWhy.Away
        : state.Edits.ContainsKey(path) ? LeftWhy.CheckedOut
        : claimed.Contains(path) ? LeftWhy.ClaimedElsewhere : null;

    public string? Told(string path) => mappings.ToldOf(path);

    public bool AreOne(string path, string other) => FileIdentity.AreOneEntry(path, other);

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

    /// <summary>Whether no link on the way from the workspace's folder leads elsewhere: a folder that is one may end
    /// anywhere. Asked of each folder itself, as a disk may have its name in other letters.</summary>
    private bool IsStraight(string path)
    {
        if (tops.Contains(path))
        {
            return true;
        }
        string folder = Path.GetDirectoryName(path)!;
        if (!straight.TryGetValue(folder, out bool isSo))
        {
            straight.Add(folder, isSo = tops.There(folder) != LandingThere.Link && IsStraight(folder));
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
        catch (IOException held) when (LockFiles.HeldElsewhere(held))
        {
            // For a moment, it may be: the landing tries again, and proves what it holds.
            return new LandingSight(isHad ? LandingThere.File : LandingThere.Held);
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            return new LandingSight(LandingThere.Other);
        }
    }
}

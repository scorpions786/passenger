using System.Collections.Immutable;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What stands at a path.</summary>
internal enum LandingThere
{
    Nothing,
    File,
    Folder,
    Link,

    /// <summary>A device, a pipe, or what can't be read.</summary>
    Other,

    /// <summary>A file another program holds, so that nobody can tell now what is in it.</summary>
    Held,
}

/// <param name="Hash">What a file holds; null where it wasn't read, as its mark says nobody changed it.</param>
internal readonly record struct LandingSight(LandingThere There, Md5? Hash = null);

/// <summary>What a plan has to know of the disk, the workspace and its journal.</summary>
internal interface ILandingSights
{
    LandingSight At(string path);

    /// <summary>Why nothing may be landed at a path, whatever it is; null where it may.</summary>
    LeftWhy? Barred(string path);

    /// <summary>The path as the workspace names it, where a link makes that another.</summary>
    string? Told(string path);

    /// <summary>Whether the disk has two paths that are spelled otherwise as one, where something stands.</summary>
    bool AreOne(string path, string other);
}

/// <summary>Makes of what is to become of each item the units it is landed in: items that share a path, here or at the
/// server, or of which one lies below what changes between file and folder, go together or not at all. Chains, swaps and
/// files in each other's way are no cases of their own, only units of several paths. What can't be landed is found here as
/// far as a look tells it; what changes after is found again as it is landed.</summary>
internal sealed class LandingPlanner
{
    private readonly IReadOnlyList<Landing> landings;
    private readonly ILandingSights sights;
    private readonly LeftWhy?[] left;
    private readonly int[] joined;

    /// <summary>Whether an item stays in its place, though that may be spelled otherwise.</summary>
    private readonly bool[] stays;

    /// <summary>The landing that has, or is to have, its item at each path here and at the server.</summary>
    private readonly Dictionary<string, int> from = new(DiskNames.Comparer);
    private readonly Dictionary<string, int> to = new(DiskNames.Comparer);
    private readonly Dictionary<string, int> toItem = new(ServerPaths.Comparer);

    /// <summary>The landings whose place another has, by a name that is one with theirs to the disk: they come nowhere.</summary>
    private readonly HashSet<int> lost = [];

    /// <summary>The landings whose item is here by what the server says alone: the file is another's by such a name.</summary>
    private readonly HashSet<int> absent = [];

    /// <summary>The paths that change between file and folder, and which they are to be.</summary>
    private readonly Dictionary<string, bool> turned = new(DiskNames.Comparer);

    private LandingPlanner(IReadOnlyList<Landing> landings, ILandingSights sights)
    {
        (this.landings, this.sights) = (landings, sights);
        left = new LeftWhy?[landings.Count];
        stays = new bool[landings.Count];
        joined = [.. Enumerable.Range(0, landings.Count)];
    }

    public static LandingPlan Plan(IReadOnlyList<Landing> landings, ILandingSights sights) => new LandingPlanner(landings, sights).Plan();

    private LandingPlan Plan()
    {
        for (int at = 0; at < landings.Count; at++)
        {
            Landing landing = landings[at];
            if (landing is { From: null, To: null })
            {
                throw new ArgumentException(null, nameof(landings));
            }
            stays[at] = IsStaying(landing);
            Joins(from, landing.From?.Local, at);
        }
        for (int at = 0; at < landings.Count; at++)
        {
            Joins(to, landings[at].To?.Local, at);
            Joins(toItem, landings[at].To?.Item, at);
        }
        for (int at = 0; at < landings.Count; at++)
        {
            left[at] ??= WhyNot(landings[at], at);
            JoinByPlace(at);
        }
        for (int at = 0; at < landings.Count && turned.Count > 0; at++)
        {
            JoinBelowTurned(at);
        }
        JoinGoingAbove();
        Dictionary<int, List<int>> units = [];
        for (int at = 0; at < landings.Count; at++)
        {
            int unit = UnitOf(at);
            (units.TryGetValue(unit, out List<int>? of) ? of : units[unit] = []).Add(at);
        }
        List<(LandingUnit Unit, int Turn, int Depth, string First)> planned = [];
        List<LandingLeft> passed = [];
        foreach (List<int> unit in units.Values)
        {
            if (unit.Select(at => left[at]).FirstOrDefault(why => why is not null) is { } first)
            {
                passed.AddRange(unit.Select(at => new LandingLeft(landings[at], left[at] ?? first)));
                continue;
            }
            LandingUnit made = Made(unit);
            int depth = made.Paths.Where(path => path is { Folder: false, After: null }).Select(path => path.At.AsSpan().Count(Path.DirectorySeparatorChar)).DefaultIfEmpty().Min();
            planned.Add((made, made.IsGoing ? 2 : made.IsFolders ? 0 : 1, -depth, made.Paths[0].At));
        }
        // Folders to be there come first, and those to go last, the deepest before what it lies in: only an empty one goes.
        return new LandingPlan([.. planned.OrderBy(one => one.Turn).ThenBy(one => one.Depth).ThenBy(one => one.First, StringComparer.Ordinal).Select(one => one.Unit)], passed);
    }

    /// <summary>Whether an item is to be where it is, by how the disk takes the two names: one that has é and e with its
    /// accent for the same renames nothing between them, and what is taken away by one is gone by the other.</summary>
    private bool IsStaying(Landing landing) => landing is { From: { } before, To: { } after } && (DiskNames.Same(before.Local, after.Local)
        || (sights.At(after.Local).There is LandingThere.File or LandingThere.Folder && sights.AreOne(before.Local, after.Local)));

    /// <summary>Notes who has a path. Two that have one, or are to, depend on each other, and neither is landed, but where the
    /// server has two names that are one to the disk alone.</summary>
    private void Joins(Dictionary<string, int> by, string? path, int at)
    {
        if (path is null || by.TryAdd(path, at))
        {
            return;
        }
        int other = by[path];
        if (by == toItem || PathNames.Same(path, (by == to ? landings[other].To : landings[other].From)!.Local) || !AreTold(by, path, at, other))
        {
            left[at] = left[other] = LeftWhy.Conflict;
            Join(at, other);
        }
    }

    /// <summary>Tells two items apart whose names are one to the disk. Two folders are one there. Of others one comes, which
    /// stays there already or else is the first, and one is there, the one that has what stands there: false for neither.</summary>
    private bool AreTold(Dictionary<string, int> by, string path, int at, int other)
    {
        if (landings[at].Type == ItemType.Folder && landings[other].Type == ItemType.Folder)
        {
            Join(at, other);
            return true;
        }
        if (by == to)
        {
            (int comes, int not) = stays[at] && !stays[other] ? (at, other) : (other, at);
            (to[path], left[not]) = (comes, LeftWhy.InTheWay);
            return lost.Add(not);
        }
        LandingSight sight = sights.At(path);
        bool Has(int one) => sight.There == LandingThere.Nothing || (landings[one] is { Type: ItemType.Folder } ? sight.There == LandingThere.Folder
            : sight.Hash is { } hash && (hash == landings[one].Stands || (stays[one] && hash == landings[one].Brings)));
        if (!Has(at) && !Has(other))
        {
            return false;
        }
        (int has, int hasNot) = Has(other) ? (other, at) : (at, other);
        (from[path], stays[hasNot]) = (has, false);
        return absent.Add(hasNot);
    }

    private LeftWhy? WhyNot(Landing landing, int at)
    {
        if (PlacesOf(landing).Select(sights.Barred).FirstOrDefault(why => why is not null) is { } barred)
        {
            return barred;
        }
        return (landing.From is { } place ? WhyNotFrom(landing, absent.Contains(at) ? new LandingSight(LandingThere.Nothing) : sights.At(place.Local), stays[at]) : null)
            ?? (landing.To is { } target && !stays[at] ? WhyNotTo(landing, target.Local, at) : null);
    }

    private static LeftWhy? WhyNotFrom(Landing landing, LandingSight sight, bool isStaying) => sight.There switch
    {
        LandingThere.Link => LeftWhy.IsLink,
        LandingThere.Other => LeftWhy.Refused,
        LandingThere.Held => LeftWhy.HeldByAnother,
        LandingThere.File when landing.Type == ItemType.Folder => isStaying ? LeftWhy.InTheWay : null,
        LandingThere.Folder when landing.Type != ItemType.Folder => LeftWhy.InTheWay,
        LandingThere.File => sight.Hash is null ? landing.Stands is null ? LeftWhy.EditedHere : null
            : sight.Hash == landing.Stands || (isStaying && sight.Hash == landing.Brings) ? null : LeftWhy.EditedHere,
        LandingThere.Nothing when landing.Carries => LeftWhy.EditedHere,
        _ => null,
    };

    /// <summary>What stands where an item is to go must be what it is to hold, or go itself.</summary>
    private LeftWhy? WhyNotTo(Landing landing, string path, int at)
    {
        LandingSight sight = sights.At(path);
        bool isFolder = landing.Type == ItemType.Folder;
        if (sight.There == LandingThere.Nothing)
        {
            return WhyNotBelow(path, at);
        }
        if (sight.There is LandingThere.Link or LandingThere.Other or LandingThere.Held)
        {
            return sight.There switch { LandingThere.Link => LeftWhy.IsLink, LandingThere.Held when !isFolder => LeftWhy.HeldByAnother, _ => LeftWhy.InTheWay };
        }
        bool isThere = sight.There == LandingThere.Folder;
        if (isThere == isFolder && (isFolder || (landing.Brings is { } brings && sight.Hash == brings)))
        {
            return null;
        }
        if (GoingFrom(path) is not { } goes || (landings[goes].Type == ItemType.Folder) != isThere)
        {
            return LeftWhy.InTheWay;
        }
        if (isThere != isFolder)
        {
            turned[path] = isFolder;
        }
        return null;
    }

    /// <summary>Whether a file stands where a folder above the path has to be: one that goes itself makes room.</summary>
    private LeftWhy? WhyNotBelow(string path, int at)
    {
        for (string? above = Path.GetDirectoryName(path); above is not null; above = Path.GetDirectoryName(above))
        {
            switch (sights.At(above).There)
            {
                case LandingThere.Nothing:
                    continue;
                case LandingThere.Folder:
                    return null;
                case LandingThere.File when GoingFrom(above) is { } goes && landings[goes].Type != ItemType.Folder:
                    turned[above] = true;
                    Join(at, goes);
                    return null;
                default:
                    return LeftWhy.InTheWay;
            }
        }
        return null;
    }

    /// <summary>The landing that takes its item away from a path.</summary>
    private int? GoingFrom(string path) =>
        from.TryGetValue(path, out int goes) && !stays[goes] ? goes : null;

    /// <summary>The landing that takes a folder off the disk: one another folder comes to stays there, whose item it is aside.</summary>
    private int? TakenAway(string path) => GoingFrom(path) is { } goes && landings[goes].Type == ItemType.Folder
        && !(to.TryGetValue(path, out int comes) && landings[comes].Type == ItemType.Folder) ? goes : null;

    private void JoinByPlace(int at)
    {
        // One that isn't here and doesn't come holds up nobody.
        if (landings[at].From is not { } place || (absent.Contains(at) && lost.Contains(at)))
        {
            return;
        }
        if (to.TryGetValue(place.Local, out int comes))
        {
            Join(at, comes);
        }
        if (toItem.TryGetValue(place.Item, out int takes) && !lost.Contains(takes))
        {
            Join(at, takes);
        }
    }

    private void JoinBelowTurned(int at)
    {
        foreach (string local in PlacesOf(landings[at]))
        {
            for (string? above = Path.GetDirectoryName(local); above is not null; above = Path.GetDirectoryName(above))
            {
                if (turned.ContainsKey(above) && (from.TryGetValue(above, out int turns) || to.TryGetValue(above, out turns)))
                {
                    Join(at, turns);
                }
            }
        }
    }

    /// <summary>Folders go after all else, the deepest first, as only an empty one goes. A unit that takes one away and has
    /// other items too would come before some and after others, so what goes above any of its items goes with it.</summary>
    private void JoinGoingAbove()
    {
        int[] goes = [.. Enumerable.Range(0, landings.Count).Where(at => landings[at].From is { } from && TakenAway(from.Local) == at)];
        HashSet<int> going = [.. goes.Select(UnitOf)];
        int[] members = [.. Enumerable.Range(0, landings.Count).Where(at => going.Contains(UnitOf(at))).GroupBy(UnitOf).Where(unit => unit.Skip(1).Any()).SelectMany(unit => unit)];
        foreach (string? local in members.Select(at => landings[at].From?.Local))
        {
            for (string? above = Path.GetDirectoryName(local); above is not null; above = Path.GetDirectoryName(above))
            {
                if (TakenAway(above) is { } folder)
                {
                    Join(from[local!], folder);
                }
            }
        }
    }

    private static IEnumerable<string> PlacesOf(Landing landing)
    {
        if (landing.From is { } place)
        {
            yield return place.Local;
        }
        if (landing.To is { } target)
        {
            yield return target.Local;
        }
    }

    private int UnitOf(int at)
    {
        while (joined[at] != at)
        {
            at = joined[at] = joined[joined[at]];
        }
        return at;
    }

    /// <summary>Two are one unit, which goes by its first.</summary>
    private void Join(int at, int other)
    {
        (at, other) = (UnitOf(at), UnitOf(other));
        joined[Math.Max(at, other)] = Math.Min(at, other);
    }

    private LandingUnit Made(List<int> unit)
    {
        SortedDictionary<string, JournalPath> paths = new(DiskNames.Comparer);
        foreach ((Landing landing, bool isStaying, bool isAbsent) in unit.Select(at => (landings[at], stays[at], absent.Contains(at))))
        {
            if (landing.From is { } place && !isStaying)
            {
                JournalPath path = paths.GetValueOrDefault(place.Local) ?? new JournalPath(place.Local, 0, 0);
                paths[place.Local] = isAbsent ? path : landing.Type == ItemType.Folder ? path with { Folder = path.Folder ?? false } : path with { Before = BeforeOf(landing, place.Local) };
            }
            if (landing.To is { } target)
            {
                JournalPath path = paths.GetValueOrDefault(target.Local) ?? new JournalPath(target.Local, 0, 0);
                paths[target.Local] = (landing.Type == ItemType.Folder ? path with { Folder = true } : Filled(path, landing, isStaying)) with { At = target.Local, Was = isStaying ? WasOf(landing) : null };
            }
        }
        // What stands there already stays: nobody takes it aside to put the same back.
        ImmutableArray<JournalPath> made = [.. paths.Values.Select(path => turned.TryGetValue(path.At, out bool isFolder) ? path with { Folder = isFolder } : path)
            .Select(path => path.Stands ? path with { Before = null } : path)];
        Dictionary<string, int> places = new(DiskNames.Comparer);
        foreach (JournalPath path in made)
        {
            places.Add(path.At, places.Count);
        }
        JournalHad? Had(LandingPlace? place, string? at) => place is null ? null
            : new(place.Item, places[at!], place.Version, (place.Told ?? sights.Told(place.Local) ?? place.Local) is { } told && !PathNames.Same(told, made[places[at!]].At) ? told : null);
        JournalRow Row(Landing landing, int at) => new(landing.ItemId, Had(landing.From, (stays[at] ? landing.To : landing.From)?.Local), Had(landing.To, landing.To?.Local), Lowers(landing, at));
        return new LandingUnit([.. unit.Select(at => landings[at])], made, [.. unit.Select(at => Row(landings[at], at))]);
    }

    /// <summary>A file that isn't there any more needs no way out.</summary>
    private JournalBefore? BeforeOf(Landing landing, string path) =>
        sights.At(path).There == LandingThere.File && landing.Stands is { } stands ? new JournalBefore(stands, landing.StandsIsServers) : null;

    private JournalPath Filled(JournalPath path, Landing landing, bool isStaying)
    {
        Md5? holds = landing.Carries ? landing.Brings ?? landing.Stands : landing.Brings;
        LandingSight sight = sights.At(landing.To!.Local);
        bool isNamedAnew = isStaying && (path with { Was = WasOf(landing) }).IsNamedAnew;
        bool stands = !isNamedAnew && sight.There == LandingThere.File && holds is { } brings && (sight.Hash ?? (isStaying ? landing.Stands : null)) == brings;
        return path with
        {
            Before = isStaying ? BeforeOf(landing, landing.To.Local) : path.Before,
            After = new JournalAfter(holds, landing.ReadOnly, landing.Executable, landing.Written),
            Stands = stands,
        };
    }

    /// <summary>How a file or folder that stays in its place was spelled, if it is its own name that gets other letters, or
    /// ones that only the disk takes for the same, so that nobody finds the one by the other.</summary>
    private static string? WasOf(Landing landing) => landing is { From.Local: { } was, To.Local: { } now }
        && (!Path.GetFileName(was.AsSpan()).SequenceEqual(Path.GetFileName(now.AsSpan())) || !PathNames.Same(was, now)) ? was : null;

    /// <summary>Whether the server must hear first that an item isn't here: it goes to an older version, or another comes
    /// where it was.</summary>
    private bool Lowers(Landing landing, int at) => landing.From is { } place
        && ((landing.To is { } target && target.Version < place.Version && landing.Type != ItemType.Folder)
            || (to.TryGetValue(place.Local, out int comes) && comes != at) || (toItem.TryGetValue(place.Item, out int takes) && takes != at));
}

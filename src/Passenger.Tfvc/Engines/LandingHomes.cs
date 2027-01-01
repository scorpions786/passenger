using System.Globalization;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Where the folders are that hold a batch's own files. A crash, a restart and the person may lie between the
/// batch and who settles it: a folder may have been renamed, copied or taken away, a disk may have got another number, as
/// some do at every start of the machine, or not be there. Only of a file whose disk is there can it be said that it is gone.</summary>
/// <param name="isKnown">Whether something of the batch's is in a home, by what its files are and not their names alone.</param>
internal sealed class LandingHomes(StageLine stage, Func<int, bool> isKnown)
{
    private readonly Lock gate = new();
    private readonly LandingTops tops = new(stage.Tops);

    /// <summary>The number each disk has now, by the one it had; null for one that isn't there, which is kept only where the
    /// batch is done with and just looked back at: in any other it may come back.</summary>
    private readonly Dictionary<ulong, ulong?> disks = [];

    /// <summary>The batch's own files by their names, as they were last looked for.</summary>
    private Dictionary<string, string>? found;

    /// <summary>The homes that weren't where they were as <see cref="found"/> was made.</summary>
    private readonly HashSet<int> gone = [];

    /// <summary>Whether the batch was done with: its files are then looked for only on a disk that is there.</summary>
    public bool IsDone { get; init; }

    /// <summary>Where a file of a home's is, or would be; null where it may be on a disk that isn't there.</summary>
    public string? Of(int home, string file)
    {
        JournalHome one = stage.Homes[home];
        string here = Path.Join(one.At, file);
        if (one.File == 0 && Directory.Exists(one.At))
        {
            // A disk that numbers nothing.
            return here;
        }
        lock (gate)
        {
            return DiskOf(one.Device) is not { } now ? null
                : IsThere(one, now) ? here
                : DiskAbove(one.At) != now ? null
                : Elsewhere(home, file) ?? (IsBare(one, now) ? null : here);
        }
    }

    /// <summary>The files in a folder that go by a batch's name.</summary>
    public static IEnumerable<string> FilesIn(string folder, string batch) =>
        Directory.EnumerateFiles(folder, batch + "*");

    private bool IsThere(JournalHome home, ulong disk) => tops.NumberOf(home.At) == new FileNumber(disk, home.File);

    /// <summary>The disk of the nearest folder that is there, a home itself among them.</summary>
    private ulong? DiskAbove(string folder)
    {
        for (string? above = folder; above is not null; above = Path.GetDirectoryName(above))
        {
            if (tops.NumberOf(above) is { } number)
            {
                return number.Volume;
            }
        }
        return null;
    }

    /// <summary>Whether the workspace's folder that a home lies in isn't there or has nothing in it, as where a disk isn't
    /// mounted, and isn't known for the one it was.</summary>
    private bool IsBare(JournalHome home, ulong disk)
    {
        string top = tops.Around(home.At).FirstOrDefault(home.At);
        return !tops.HoldsAny(top) && !stage.Homes.Any(one => DiskNames.Same(one.At, top) && IsThere(one, disk));
    }

    /// <summary>The number a disk has now. One it didn't have before is believed where a home that has its own number there
    /// still holds something of the batch's, or all its homes do have theirs, and not each is the top of a disk, as those
    /// have one number on all; or else where the batch's own files are, whatever numbers a disk gives.</summary>
    private ulong? DiskOf(ulong device)
    {
        if (disks.TryGetValue(device, out ulong? known))
        {
            return known;
        }
        JournalHome[] homes = [.. stage.Homes.Where(home => home.Device == device)];
        ILookup<ulong, int> places = stage.Homes.Index().Where(home => home.Item.Device == device).Select(home => (Home: home.Index, Now: tops.NumberOf(home.Item.At)))
            .Where(one => one.Now is { } now && now.Number == stage.Homes[one.Home].File).ToLookup(one => one.Now!.Value.Volume, one => one.Home);
        ulong? disk = places.Contains(device) ? device
            : places.FirstOrDefault(place => place.Any(isKnown)) is { } sure ? sure.Key
            : places.Count == 1 && places.Single() is { } only && only.Count() == homes.Length && only.Any(home => !IsTop(stage.Homes[home].At, only.Key)) ? only.Key
            : homes.Any(home => DiskAbove(home.At) == device) ? device : Holding(device);
        if (disk is not null || IsDone)
        {
            disks.Add(device, disk);
        }
        return disk;
    }

    private bool IsTop(string folder, ulong disk) => Path.GetDirectoryName(folder) is not { } above || tops.NumberOf(above)?.Volume != disk;

    /// <summary>The disk that has files of the batch's own that were on another by its number: in a home, or wherever the
    /// folder that held them went.</summary>
    private ulong? Holding(ulong device)
    {
        bool IsOf(string file) => HomeOf(Path.GetFileName(file.AsSpan())) is { } home && stage.Homes[home].Device == device;
        string? held = InHomes().SelectMany(one => one.Files).FirstOrDefault(IsOf) ?? (IsDone ? null : (found ?? Look()).Values.FirstOrDefault(IsOf));
        return held is null ? null : tops.NumberOf(Path.GetDirectoryName(held)!)?.Volume;
    }

    /// <summary>The home of one of the batch's own files, by its name.</summary>
    private int? HomeOf(ReadOnlySpan<char> name)
    {
        ReadOnlySpan<char> path = name[stage.Id.Length..];
        return int.TryParse(path[..Math.Max(path.IndexOfAnyExceptInRange('0', '9'), 0)], NumberStyles.None, CultureInfo.InvariantCulture, out int at) && at < stage.Paths.Length ? stage.Paths[at].Home : null;
    }

    private IEnumerable<(string Folder, IEnumerable<string> Files)> InHomes() => stage.Homes.Where(home => Directory.Exists(home.At)).Select(home => (home.At, FilesIn(home.At, stage.Id)));

    /// <summary>Where one of the batch's own files is now that its home isn't where it was; null where it is nowhere. Looked
    /// for only once for the homes that are gone by then, again for one that goes later, and where its folder went once more.</summary>
    private string? Elsewhere(int home, string file)
    {
        Dictionary<string, string> files = found is not null && gone.Contains(home) ? found : Look();
        if (files.TryGetValue(file, out string? at) && !Directory.Exists(Path.GetDirectoryName(at)))
        {
            files = Look();
        }
        return files.GetValueOrDefault(file);
    }

    /// <summary>Looks for the batch's own files in its homes and all through the workspace's folders.</summary>
    private Dictionary<string, string> Look()
    {
        gone.UnionWith(stage.Homes.Index().Where(one => !(disks.GetValueOrDefault(one.Item.Device) is { } disk && IsThere(one.Item, disk))).Select(one => one.Index));
        HashSet<ulong> homes = [.. stage.Homes.Select(one => one.File)];
        found = new(StringComparer.Ordinal);
        // Where a folder was copied its files are there twice: they are its own where it is the same folder, else where it was.
        foreach ((string folder, IEnumerable<string> files) in InHomes().Concat(stage.Tops.Where(Directory.Exists)
            .SelectMany(top => PathNames.FilesUnder(top, under => !tops.Contains(under), (folder, name) => name.StartsWith(stage.Id) ? Path.Join(folder, name) : null)).Select(one => (one.Folder, (IEnumerable<string>)one.Files))))
        {
            bool? isHome = null;
            foreach (string file in files)
            {
                if (!found.TryAdd(Path.GetFileName(file), file) && (isHome ??= tops.NumberOf(folder) is { } number && homes.Contains(number.Number)) == true)
                {
                    found[Path.GetFileName(file)] = file;
                }
            }
        }
        return found;
    }
}

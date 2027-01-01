using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Where the folders are that hold a batch's own files. A crash, a restart and the person may lie between the
/// batch and who settles it: a folder may have been renamed, copied or taken away, a disk may have got another number, as
/// some do at every start of the machine, or not be there. Only of a file whose disk is there can it be said that it is gone.</summary>
/// <param name="isKnown">Whether something of the batch's is in a home, by what its files are and not their names alone.</param>
internal sealed class LandingHomes(StageLine stage, Func<int, bool> isKnown)
{
    private readonly Lock gate = new();

    /// <summary>The number each disk has now, by the one it had.</summary>
    private readonly Dictionary<ulong, ulong> disks = [];

    private Dictionary<string, string>? found;

    /// <summary>The homes that weren't where they were as <see cref="found"/> was made.</summary>
    private readonly HashSet<int> gone = [];

    /// <summary>Where a file of a home's is, or would be; null where the disk the home is on isn't there.</summary>
    public string? Of(int home, string file)
    {
        JournalHome one = stage.Homes[home];
        string here = Path.Join(one.At, file);
        if (one.File == 0 && Directory.Exists(one.At))
        {
            // A disk that numbers nothing.
            return here;
        }
        ulong? disk;
        lock (gate)
        {
            disk = DiskOf(one.Device);
        }
        if (disk is not { } now || IsThere(one, now))
        {
            return disk is null ? null : here;
        }
        if (DiskAbove(one.At) != now)
        {
            return null;
        }
        lock (gate)
        {
            return Found(home).GetValueOrDefault(file, here);
        }
    }

    private static bool IsThere(JournalHome home, ulong disk) => FileIdentity.At(home.At) == new FileNumber(disk, home.File);

    /// <summary>The disk of the nearest folder that is there, a home itself among them.</summary>
    private static ulong? DiskAbove(string folder)
    {
        for (string? above = folder; above is not null; above = Path.GetDirectoryName(above))
        {
            if (FileIdentity.At(above) is { } number)
            {
                return number.Volume;
            }
        }
        return null;
    }

    /// <summary>The number a disk has now. One it didn't have before is believed where a home that has its own number there
    /// still holds something of the batch's, or all its homes do have theirs, and not each is the top of a disk, as those
    /// have one number on all.</summary>
    private ulong? DiskOf(ulong device)
    {
        if (disks.TryGetValue(device, out ulong known))
        {
            return known;
        }
        JournalHome[] homes = [.. stage.Homes.Where(home => home.Device == device)];
        ILookup<ulong, int> places = stage.Homes.Index().Where(home => home.Item.Device == device).Select(home => (Home: home.Index, Now: FileIdentity.At(home.Item.At)))
            .Where(one => one.Now is { } now && now.Number == stage.Homes[one.Home].File).ToLookup(one => one.Now!.Value.Volume, one => one.Home);
        ulong? disk = places.Contains(device) ? device
            : places.FirstOrDefault(place => place.Any(isKnown)) is { } sure ? sure.Key
            : places.Count == 1 && places.Single() is { } only && only.Count() == homes.Length && only.Any(home => !IsTop(stage.Homes[home].At, only.Key)) ? only.Key
            : homes.Any(home => DiskAbove(home.At) == device) ? device : null;
        if (disk is { } now)
        {
            disks.Add(device, now);
        }
        return disk;
    }

    private static bool IsTop(string folder, ulong disk) => Path.GetDirectoryName(folder) is not { } above || FileIdentity.At(above)?.Volume != disk;

    /// <summary>The batch's own files wherever they are in the workspace, as a folder that held some was renamed. All of it is
    /// walked, so only once for the folders that are gone by then, and again for one that goes later.</summary>
    private Dictionary<string, string> Found(int home)
    {
        if (found is not null && gone.Contains(home))
        {
            return found;
        }
        gone.Add(home);
        gone.UnionWith(stage.Homes.Index().Where(one => !(disks.TryGetValue(one.Item.Device, out ulong disk) && IsThere(one.Item, disk))).Select(one => one.Index));
        HashSet<ulong> homes = [.. stage.Homes.Select(one => one.File)];
        found = new(StringComparer.Ordinal);
        // Where a folder was copied its files are there twice: they are its own where it is the same folder, else where it was.
        foreach ((string folder, IEnumerable<string> files) in stage.Homes.Where(one => Directory.Exists(one.At)).Select(one => (one.At, Directory.EnumerateFiles(one.At, stage.Id + "*")))
            .Concat(stage.Tops.Where(Directory.Exists).SelectMany(top => PathNames.FilesUnder(top, _ => true, (folder, name) => name.StartsWith(stage.Id) ? Path.Join(folder, name) : null)).Select(one => (one.Folder, (IEnumerable<string>)one.Files))))
        {
            bool? isHome = null;
            foreach (string file in files)
            {
                if (!found.TryAdd(Path.GetFileName(file), file) && (isHome ??= FileIdentity.At(folder) is { } number && homes.Contains(number.Number)) == true)
                {
                    found[Path.GetFileName(file)] = file;
                }
            }
        }
        return found;
    }
}

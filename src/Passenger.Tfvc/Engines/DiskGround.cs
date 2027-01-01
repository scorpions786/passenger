using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Win32.SafeHandles;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A landing's hands on the disk: what <see cref="LandingRun"/> decides, done to a batch's files. With the kept
/// files' it is the only code of TFVC's that renames or deletes in a workspace's folders. Each verb is as few calls of the
/// system as it can be and answers what came of it; nothing is ever renamed over another file, and nothing is deleted but
/// the batch's own files, which nobody else knows by name.</summary>
internal sealed class DiskGround(StageLine stage, KeptFiles kept)
{
    private readonly ConcurrentDictionary<int, JournalBrought> brought = [];
    private readonly Dictionary<(int Path, LandingName Name), Stamp> looked = [];
    private readonly HashSet<Md5> keeps = [];
    private readonly HashSet<int> known = [];
    private Dictionary<string, string>? moved;

    /// <summary>A file as it was looked at, told from itself changed and from another without reading it.</summary>
    private readonly record struct Stamp(FileNumber? File, long Length, DateTime Written);

    /// <summary>The files brought so far, in the order of their paths.</summary>
    public ImmutableArray<JournalBrought> Brought
    {
        get => [.. brought.Values.OrderBy(one => one.Path)];
        init => brought = new(value.Select(one => KeyValuePair.Create(one.Path, one)));
    }

    /// <summary>Whether another program kept the last verb from being done, for now.</summary>
    public bool IsHeld { get; private set; }

    /// <summary>What the system last refused.</summary>
    public Exception? Refusal { get; private set; }

    /// <summary>What stands at a path, a link for itself.</summary>
    public static LandingThere There(string path)
    {
        FileInfo info = new(path);
        try
        {
            return (int)info.Attributes == -1 ? LandingThere.Nothing
                : FileLinks.Is(info) ? LandingThere.Link
                : (info.Attributes & FileAttributes.Directory) != 0 ? LandingThere.Folder
                : FileIdentity.Told && FileIdentity.Of(path) is null ? LandingThere.Other : LandingThere.File;
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            return LandingThere.Other;
        }
    }

    /// <summary>Writes the file for a path whole beside its place, on the disk, and gives it its staged name; answers why
    /// it can't be had, or null, and its length. Several may be written at once. What keeps every file from being written is
    /// thrown.</summary>
    public async Task<(LeftWhy? Why, long Length)> BringAsync(int path, Landing landing, ContentWriter contents, CancellationToken cancel)
    {
        JournalPath one = stage.Paths[path];
        if (Own(path, LandingName.New) is not { } made || Own(path, LandingName.Staged) is not { } whole)
        {
            return (LeftWhy.Away, 0);
        }
        string? had = landing.From is { } from && There(from.Local) == LandingThere.File ? from.Local : null;
        if (landing.Carries && had is null)
        {
            return (LeftWhy.EditedHere, 0);
        }
        string? was = had ?? (There(one.At) == LandingThere.File ? one.At : null);
        Md5 hash = default;
        DateTime? written = one.After!.Written?.UtcDateTime ?? (landing.Carries ? File.GetLastWriteTimeUtc(was!) : null);
        await AtomicFile.StageAsync(was ?? made, made, async into => hash = landing.Carries ? CopiedTo(into, was!) : await contents(landing, into, cancel).ConfigureAwait(false),
            file => Finish(file, was, one.After, written)).ConfigureAwait(false);
        if (one.After.Hash is { } meant && meant != hash)
        {
            return (landing.Carries ? LeftWhy.EditedHere : LeftWhy.Damaged, 0);
        }
        FileRenamed renamed = FileRenames.PutNew(made, whole);
        if (renamed != FileRenamed.Done)
        {
            return (renamed == FileRenamed.Unable ? LeftWhy.CannotHere : LeftWhy.Refused, 0);
        }
        Stamp stamp = StampOf(whole);
        brought[path] = new JournalBrought(path, stamp.File?.Number ?? 0, stamp.Length, stamp.Written, one.After.Hash is null ? hash : null);
        return (null, stamp.Length);
    }

    private static Md5 CopiedTo(FileStream into, string was)
    {
        using FileStream from = TfvcContents.Reading(was);
        return TfvcContents.HashOf(from, into);
    }

    /// <summary>Gives a file just written the marks and the moment it is to have; its mode else is the one of the file it follows.</summary>
    private static void Finish(SafeFileHandle file, string? was, JournalAfter after, DateTime? written)
    {
        if (written is { } moment)
        {
            File.SetLastWriteTimeUtc(file, moment);
        }
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(file, after.ReadOnly ? FileAttributes.ReadOnly : FileAttributes.Normal);
            return;
        }
        UnixFileMode mode = was is null ? File.GetUnixFileMode(file) : File.GetUnixFileMode(was);
        mode = after.Executable switch
        {
            true => mode | (UnixFileMode)(((int)mode & (int)Readers) >> 2),
            false => mode & ~Runners,
            null => mode,
        };
        File.SetUnixFileMode(file, Marked(mode, after.ReadOnly));
    }

    private const UnixFileMode Readers = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode Writers = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
    private const UnixFileMode Runners = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static UnixFileMode Marked(UnixFileMode mode, bool readOnly) => readOnly ? mode & ~Writers : mode | UnixFileMode.UserWrite;

    private static void Mark(string path, bool readOnly)
    {
        if (OperatingSystem.IsWindows())
        {
            FileAttributes had = File.GetAttributes(path);
            File.SetAttributes(path, readOnly ? had | FileAttributes.ReadOnly : had & ~FileAttributes.ReadOnly);
        }
        else
        {
            File.SetUnixFileMode(path, Marked(File.GetUnixFileMode(path), readOnly));
        }
    }

    /// <summary>Renames a file from one of a path's names to another. What is put in a path's place finds the folders above
    /// it, made where they are missing, and an empty folder there that is to be a file, or was made for it, gone.</summary>
    public LandingAnswer Move(int path, LandingName from, LandingName to) => Tried(() =>
    {
        JournalPath one = stage.Paths[path];
        string place = from == LandingName.Aside || to == LandingName.Aside ? one.Was ?? one.At : one.At;
        if (Own(path, from == LandingName.Place ? to : from) is not { } own)
        {
            return LandingSaid.Refused;
        }
        if (from == LandingName.Place)
        {
            LandingThere there = There(place);
            if (there != LandingThere.File || (to == LandingName.Staged && !IsOurs(path, StampOf(place))))
            {
                return there == LandingThere.Nothing || to == LandingName.Staged ? LandingSaid.Gone : LandingSaid.Taken;
            }
            return Said(FileRenames.SetAside(place, own));
        }
        string folder = Path.GetDirectoryName(place)!;
        if (!Directory.Exists(folder))
        {
            for (string? above = folder; above is not null; above = Path.GetDirectoryName(above))
            {
                if (There(above) is not (LandingThere.Nothing or LandingThere.Folder))
                {
                    return LandingSaid.Taken;
                }
            }
            Directory.CreateDirectory(folder);
        }
        else if (one.Folder is not null && There(place) == LandingThere.Folder && !IsEmptied(place))
        {
            return LandingSaid.Taken;
        }
        return Said(FileRenames.PutNew(own, place));
    });

    /// <summary>What one of a path's files holds. Where the drive it is on isn't there, nothing can be said of it.</summary>
    /// <param name="wentBack">Whether the path is as it was, so that a folder that was to go is there by right.</param>
    public LandingAnswer Look(int path, LandingName name, LandingPhase phase, bool wentBack)
    {
        (IsHeld, Refusal) = (false, null);
        JournalPath one = stage.Paths[path];
        if (Own(path, name == LandingName.Place ? LandingName.Staged : name) is not { } own)
        {
            return new LandingAnswer(LandingSaid.Refused);
        }
        string at = name == LandingName.Place ? one.At : own;
        LandingThere there = There(at);
        if (name == LandingName.Staged && there == LandingThere.File && FileIdentity.At(own) is { } number && number == FileIdentity.At(one.At))
        {
            // Placed by a link that a crash kept from losing its first name.
            File.Delete(own);
            there = LandingThere.Nothing;
        }
        if (there != LandingThere.File)
        {
            bool isFolder = there == LandingThere.Folder && name == LandingName.Place && one.Folder is not null;
            return new LandingAnswer(LandingSaid.Done, there == LandingThere.Nothing ? LandingHolds.Nothing
                : !isFolder ? LandingHolds.Other
                : phase is not (LandingPhase.Seeing or LandingPhase.SeeingAgain) ? LandingHolds.Nothing
                : one.Folder == true ? LandingHolds.After : wentBack ? LandingHolds.Before : LandingHolds.Nothing);
        }
        try
        {
            using FileStream file = TfvcContents.Reading(at);
            Stamp stamp = StampOf(at);
            Md5 hash = TfvcContents.HashOf(file);
            looked[(path, name)] = stamp;
            LandingHolds holds = Holds(one, path, name, hash, stamp);
            bool isKept = name != LandingName.Place && holds != LandingHolds.After && (keeps.Contains(hash) || (phase == LandingPhase.Cleaning && IsPlaced(path, hash)));
            return new LandingAnswer(LandingSaid.Done, holds, isKept);
        }
        catch (Exception gone) when (gone is FileNotFoundException or DirectoryNotFoundException)
        {
            return new LandingAnswer(LandingSaid.Done);
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            (IsHeld, Refusal) = (Of(refused) == LandingSaid.Held, refused);
            return new LandingAnswer(LandingSaid.Done, LandingHolds.Unread);
        }
    }

    /// <summary>Whether the disk no longer has what the batch did at a path and was done with: one of its own files is there
    /// again, or the file that went stands in its place.</summary>
    public bool IsLost(int path)
    {
        JournalPath one = stage.Paths[path];
        if (one.Stands || one is { Before: null, After: null })
        {
            return false;
        }
        bool isLeft = (one.After is not null && Own(path, LandingName.Staged) is { } staged && There(staged) == LandingThere.File)
            || (one.Before is not null && Own(path, LandingName.Aside) is { } aside && There(aside) == LandingThere.File);
        return isLeft || (one.Before is not null && There(one.At) == LandingThere.File && !IsOurs(path, StampOf(one.At)) && Look(path, LandingName.Place, LandingPhase.Finding, wentBack: false).Holds == LandingHolds.Before);
    }

    private LandingHolds Holds(JournalPath one, int path, LandingName name, Md5 hash, Stamp stamp)
    {
        bool isAfter = one.After is not null && HashOf(path) is { } after && after == hash;
        bool isBefore = one.Before is { } before && before.Hash == hash;
        return name switch
        {
            // Nobody but the landing knows that name before a file was taken back by it from its place.
            LandingName.Staged => !brought.ContainsKey(path) || (isAfter && IsOurs(path, stamp)) ? LandingHolds.After : LandingHolds.Other,
            LandingName.Aside => isBefore ? LandingHolds.Before : isAfter && !IsOnlyHere(hash) ? LandingHolds.After : LandingHolds.Other,
            _ => isAfter && !(isBefore && one.Was is { } was && IsSpelled(was)) ? LandingHolds.After : isBefore ? LandingHolds.Before : LandingHolds.Other,
        };
    }

    /// <summary>Whether bytes the server doesn't have go along with a move, so that they are nobody's to bring again.</summary>
    private bool IsOnlyHere(Md5 hash) => stage.Paths.Any(path => path.Before is { IsServers: false } before && before.Hash == hash);

    /// <summary>What a path is to hold, by what the server said or what was brought; null where that isn't known.</summary>
    private Md5? HashOf(int path) => stage.Paths[path].After?.Hash ?? (brought.TryGetValue(path, out JournalBrought one) ? one.Hash : null);

    /// <summary>Whether a file goes by a name in just these letters, where the disk takes others for the same.</summary>
    private static bool IsSpelled(string path) =>
        Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!).Any(one => Path.GetFileName(one.AsSpan()).SequenceEqual(Path.GetFileName(path.AsSpan())));

    /// <summary>Whether a file is the very one that was brought, not another with the same bytes.</summary>
    private bool IsOurs(int path, Stamp stamp) => brought.TryGetValue(path, out JournalBrought one) && (stamp.File?.Number ?? 0) == one.File && stamp.Written == one.Written;

    /// <summary>Whether a file of the same unit holds the same in its place, as one that was moved along does.</summary>
    private bool IsPlaced(int path, Md5 hash)
    {
        for (int at = 0; at < stage.Paths.Length; at++)
        {
            if (at != path && stage.Paths[at].Unit == stage.Paths[path].Unit && HashOf(at) == hash && There(stage.Paths[at].At) == LandingThere.File)
            {
                using FileStream file = TfvcContents.Reading(stage.Paths[at].At);
                return TfvcContents.HashOf(file) == hash;
            }
        }
        return false;
    }

    public LandingAnswer Keep(int path, LandingName name) => Tried(() =>
    {
        if (Own(path, name) is not { } own || There(own) != LandingThere.File)
        {
            return LandingSaid.Refused;
        }
        keeps.Add(kept.Keep(own, stage.Paths[path].At));
        return LandingSaid.Done;
    });

    /// <summary>Deletes one of the landing's own files, if it still is as it was looked at. On Windows nobody can write to it
    /// from the last look at its size and moment until it is gone.</summary>
    public LandingAnswer Delete(int path, LandingName name) => Tried(() =>
    {
        if (Own(path, name) is not { } own)
        {
            return LandingSaid.Refused;
        }
        if (There(own) == LandingThere.Nothing)
        {
            return LandingSaid.Gone;
        }
        using FileStream? alone = OperatingSystem.IsWindows() ? new(own, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0) : null;
        if (name != LandingName.New && (!looked.TryGetValue((path, name), out Stamp seen) || StampOf(own) != seen))
        {
            return LandingSaid.Taken;
        }
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(own, FileAttributes.Normal);
        }
        File.Delete(own);
        return LandingSaid.Done;
    });

    /// <summary>Ends what a batch does to the disk while its paths are still claimed: folders made and taken away, files that
    /// stood right already marked, and all of it flushed.</summary>
    public LandingAnswer Flush(ImmutableArray<bool> backs) => Tried(() =>
    {
        HashSet<string> folders = new(stage.Homes.Select(home => home.At), PathNames.Comparer);
        foreach ((int at, JournalPath path) in stage.Paths.Index())
        {
            string home = stage.Homes[path.Home].At;
            // A folder to be there, and one taken away for a file that then went back.
            if (backs[path.Unit] ? path.Folder == false && IsTurned(path.Unit) : path.Folder == true)
            {
                MakeFolder(path);
            }
            if (path is { Stands: true, After: { } after } && !backs[path.Unit])
            {
                Passing(() => MarkStanding(at, after.ReadOnly));
            }
            for (string? folder = Path.GetDirectoryName(path.At); folder is not null && PathNames.IsUnder(folder, home) && folders.Add(folder); folder = Path.GetDirectoryName(folder))
            {
            }
        }
        foreach (JournalPath path in stage.Paths.OrderByDescending(path => path.At.Length))
        {
            if (path is { Folder: false, After: null } && !backs[path.Unit] && There(path.At) == LandingThere.Folder && !stage.Tops.Contains(path.At, PathNames.Comparer))
            {
                Passing(() => Directory.Delete(path.At));
            }
        }
        FlushEach(folders);
        return LandingSaid.Done;
    });

    /// <summary>Has the disk keep that the landing's own files are gone.</summary>
    public LandingAnswer FlushHomes() => Tried(() =>
    {
        FlushEach(stage.Homes.Select(home => home.At));
        return LandingSaid.Done;
    });

    private static void FlushEach(IEnumerable<string> folders)
    {
        foreach (string folder in folders.Where(Directory.Exists))
        {
            FileRenames.Flush(folder);
        }
    }

    private bool IsTurned(int unit) => stage.Paths.Any(path => path.Unit == unit && path is { Folder: false, After: not null });

    private static void MakeFolder(JournalPath path)
    {
        if (path.Was is { } was && IsSpelled(was) && FileIdentity.At(was) == FileIdentity.At(path.At))
        {
            Passing(() => Directory.Move(was, path.At));
        }
        else if (There(path.At) == LandingThere.Nothing)
        {
            Passing(() => Directory.CreateDirectory(path.At));
        }
    }

    /// <summary>Does what is well without: a folder that isn't empty stays, one that can't be made is not told of, and a
    /// file whose mark can't be changed is as it was.</summary>
    private static void Passing(Action act)
    {
        try
        {
            act();
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Marks a file first and then reads it, as an editor that heeds the mark changes it no more; one that holds
    /// something else gets its mark back.</summary>
    private void MarkStanding(int path, bool readOnly)
    {
        string at = stage.Paths[path].At;
        if (There(at) != LandingThere.File)
        {
            return;
        }
        bool had = (File.GetAttributes(at) & FileAttributes.ReadOnly) != 0;
        if (had == readOnly)
        {
            return;
        }
        Mark(at, readOnly);
        using FileStream file = TfvcContents.Reading(at);
        if (TfvcContents.HashOf(file) != HashOf(path))
        {
            Mark(at, had);
        }
    }

    /// <summary>Takes away a folder with nothing in it but folders with nothing in them; false where there is anything.</summary>
    private static bool IsEmptied(string folder)
    {
        if (!IsEmpty(folder))
        {
            return false;
        }
        Remove(folder);
        return true;
    }

    private static bool IsEmpty(string folder) => Directory.EnumerateFileSystemEntries(folder).All(inside => There(inside) == LandingThere.Folder && IsEmpty(inside));

    /// <summary>Each folder by itself, as only one that is empty still goes so.</summary>
    private static void Remove(string folder)
    {
        foreach (string inside in Directory.GetDirectories(folder))
        {
            Remove(inside);
        }
        Directory.Delete(folder);
    }

    /// <summary>Where one of the landing's own files is, or would be: in its home, or in what that was renamed to. Null where
    /// the disk the home was on isn't there, as the file may still be.</summary>
    public string? Own(int path, LandingName name)
    {
        int at = stage.Paths[path].Home;
        JournalHome home = stage.Homes[at];
        string file = NameOf(stage.Id, path, name);
        string here = Path.Join(home.At, file);
        FileNumber? now = FileIdentity.At(home.At);
        if (now is { } same && (same == new FileNumber(home.Device, home.File) || home.File == 0 || (same.Number == home.File && IsKnown(at))))
        {
            return here;
        }
        string? above = home.At;
        while (above is not null && FileIdentity.At(above) is null)
        {
            above = Path.GetDirectoryName(above);
        }
        return above is null || FileIdentity.At(above)?.Volume != home.Device ? null : (moved ??= Found()).GetValueOrDefault(file, here);
    }

    /// <summary>The name of one of a batch's own files, as no one else's: it ends as a save's, which watchers pass over.</summary>
    public static string NameOf(string batch, int path, LandingName name) =>
        string.Create(CultureInfo.InvariantCulture, $"{batch}{path}{name switch { LandingName.New => 'n', LandingName.Staged => 's', _ => 'a' }}{AtomicFile.Saving}");

    /// <summary>Whether a home whose disk got another number since, as some do at every start of the machine, is the same:
    /// something of the landing's is there.</summary>
    private bool IsKnown(int home)
    {
        if (!known.Contains(home) && (Directory.EnumerateFiles(stage.Homes[home].At, stage.Id + "*").Any()
            || brought.Values.Any(one => stage.Paths[one.Path].Home == home && IsOurs(one.Path, StampOf(stage.Paths[one.Path].At)))))
        {
            known.Add(home);
        }
        return known.Contains(home);
    }

    /// <summary>The landing's own files wherever they are in the workspace, as a folder that held some was renamed.</summary>
    private Dictionary<string, string> Found() => stage.Tops.Where(Directory.Exists)
        .SelectMany(top => PathNames.FilesUnder(top, _ => true, (folder, name) => name.StartsWith(stage.Id) ? Path.Join(folder, name) : null).SelectMany(one => one.Files))
        .ToDictionary(file => Path.GetFileName(file), StringComparer.Ordinal);

    private static Stamp StampOf(string path)
    {
        FileInfo info = new(path);
        return info.Exists ? new Stamp(FileIdentity.At(path), info.Length, info.LastWriteTimeUtc) : default;
    }

    private static LandingSaid Said(FileRenamed renamed) => renamed switch
    {
        FileRenamed.Done => LandingSaid.Done,
        FileRenamed.Taken => LandingSaid.Taken,
        FileRenamed.Gone => LandingSaid.Gone,
        FileRenamed.Held => LandingSaid.Held,
        _ => LandingSaid.Refused,
    };

    private LandingAnswer Tried(Func<LandingSaid> act)
    {
        LandingSaid said;
        try
        {
            Refusal = null;
            said = act();
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            (Refusal, said) = (refused, Of(refused));
        }
        IsHeld = said == LandingSaid.Held;
        return new LandingAnswer(said);
    }

    /// <summary>Windows says of a file another program is just deleting that it is denied.</summary>
    private static LandingSaid Of(Exception refused) => refused switch
    {
        FileNotFoundException or DirectoryNotFoundException => LandingSaid.Gone,
        IOException held when LockFiles.HeldElsewhere(held) => LandingSaid.Held,
        UnauthorizedAccessException when OperatingSystem.IsWindows() => LandingSaid.Held,
        _ => LandingSaid.Refused,
    };
}

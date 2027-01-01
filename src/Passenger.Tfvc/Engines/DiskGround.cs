using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Win32.SafeHandles;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>The two renames a landing makes, for a test where the system refuses one.</summary>
/// <param name="PutNew">Gives a file a name where nothing stands under it.</param>
/// <param name="SetAside">Renames a file out of the way.</param>
internal sealed record DiskRenames(Func<string, string, FileRenamed> PutNew, Func<string, string, FileRenamed> SetAside)
{
    public static DiskRenames Real { get; } = new(FileRenames.PutNew, FileRenames.SetAside);
}

/// <summary>A landing's hands on the disk: what <see cref="LandingRun"/> decides, done to a batch's files. With the kept
/// files' it is the only code of TFVC's that renames or deletes in a workspace's folders. Each verb is as few calls of the
/// system as it can be and answers what came of it; nothing is ever renamed over another file, and nothing is deleted but
/// the batch's own files, which nobody else knows by name.</summary>
internal sealed class DiskGround(StageLine stage, KeptFiles kept)
{
    private readonly ConcurrentDictionary<int, JournalBrought> brought = [];
    private readonly Dictionary<(int Path, LandingName Name), JournalStamp> looked = [];
    private readonly HashSet<Md5> keeps = [];
    private readonly LandingTops tops = new(stage.Tops);
    private readonly Lazy<HashSet<Md5>> onlyHere = new(() => [.. stage.Paths.Where(path => path.Before is { IsServers: false }).Select(path => path.Before!.Hash)]);
    private readonly Lazy<ILookup<(int Unit, Md5 Hash), string>> places = new(() => stage.Paths
        .SelectMany(path => ((Md5?[])[path.Before?.Hash, path.After?.Hash]).OfType<Md5>().Select(hash => ((path.Unit, hash), path.At))).ToLookup(one => one.Item1, one => one.At));
    private LandingHomes? homes;
    private HashSet<int>? turned;
    private long waited;

    /// <summary>The files brought so far, in the order of their paths.</summary>
    public ImmutableArray<JournalBrought> Brought
    {
        get => [.. brought.Values.OrderBy(one => one.Path)];
        init => brought = new(value.Select(one => KeyValuePair.Create(one.Path, one)));
    }

    /// <summary>How long the files brought wait in all for other programs to let go of some.</summary>
    public TimeSpan MostWaiting { get; init; }

    internal DiskRenames Renames { get; init; } = DiskRenames.Real;

    /// <summary>Whether the batch was done with, and is only looked back at.</summary>
    public bool IsDone { get; init; }

    /// <summary>What of its own files a batch that is done with couldn't clean, so that their being there says nothing.</summary>
    public ImmutableArray<JournalLitter> Litter { get; init; } = [];

    /// <summary>Whether another program kept the last verb from being done, for now.</summary>
    public bool IsHeld { get; private set; }

    /// <summary>Whether the last verb wasn't done as the file system has no way to, so that none of this can be done there.</summary>
    public bool IsUnable { get; private set; }

    /// <summary>What the system last refused.</summary>
    public Exception? Refusal { get; private set; }

    /// <summary>What stands at a path, a link for itself.</summary>
    public static LandingThere There(string path)
    {
        FileInfo info = new(path);
        try
        {
            return (int)info.Attributes == -1 ? LandingThere.Nothing
                : FileLinks.Leads(info) ? LandingThere.Link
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
        (LeftWhy? not, FileStream? opened) = landing.Carries ? await OpenedAsync(was!, cancel).ConfigureAwait(false) : default;
        if (not is not null)
        {
            return (not, 0);
        }
        using FileStream? carried = opened;
        Md5 hash = default;
        DateTime? written = one.After!.Written?.UtcDateTime ?? (landing.Carries ? File.GetLastWriteTimeUtc(was!) : null);
        await AtomicFile.StageAsync(was ?? made, made, async into => hash = carried is not null ? TfvcContents.HashOf(carried, into) : await contents(landing, into, cancel).ConfigureAwait(false),
            file => Finish(file, was, one.After, written)).ConfigureAwait(false);
        if (one.After.Hash is { } meant && meant != hash)
        {
            return (landing.Carries ? LeftWhy.EditedHere : LeftWhy.Damaged, 0);
        }
        FileRenamed renamed = Renames.PutNew(made, whole);
        while (renamed == FileRenamed.Held && await WaitsAsync(cancel).ConfigureAwait(false))
        {
            renamed = Renames.PutNew(made, whole);
        }
        if (renamed != FileRenamed.Done)
        {
            return (renamed switch { FileRenamed.Unable => LeftWhy.CannotHere, FileRenamed.Held => LeftWhy.HeldByAnother, _ => LeftWhy.Refused }, 0);
        }
        JournalStamp stamp = StampOf(whole);
        brought[path] = new JournalBrought(path, stamp, one.After.Hash is null ? hash : null);
        return (null, stamp.Length);
    }

    /// <summary>Opens a file that goes along as it is, or answers why it can't be: that concerns it alone.</summary>
    private async Task<(LeftWhy? Why, FileStream? Opened)> OpenedAsync(string path, CancellationToken cancel)
    {
        while (true)
        {
            try
            {
                return (null, TfvcContents.Reading(path));
            }
            catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
            {
                if (Of(refused) is not LandingSaid.Held)
                {
                    return (LeftWhy.Refused, null);
                }
            }
            if (!await WaitsAsync(cancel).ConfigureAwait(false))
            {
                return (LeftWhy.HeldByAnother, null);
            }
        }
    }

    /// <summary>Waits a moment for another program, as a scanner that opens each new file, to let go of one; false once all
    /// that was waited is enough.</summary>
    private async ValueTask<bool> WaitsAsync(CancellationToken cancel)
    {
        if (Interlocked.Add(ref waited, BetweenTries.Ticks) > MostWaiting.Ticks)
        {
            return false;
        }
        await Task.Delay(BetweenTries, cancel).ConfigureAwait(false);
        return true;
    }

    /// <summary>How long is waited before a file another program holds is tried again.</summary>
    public static readonly TimeSpan BetweenTries = TimeSpan.FromMilliseconds(50);

    /// <summary>Gives a file just written the marks and the moment it is to have; its mode else is the one of the file it follows.</summary>
    private static void Finish(SafeFileHandle file, string? was, JournalAfter after, DateTime? written)
    {
        if (written is { } moment)
        {
            File.SetLastWriteTimeUtc(file, moment);
        }
        if (OperatingSystem.IsWindows())
        {
            const FileAttributes Persons = FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;
            File.SetAttributes(file, FileAttributes.Archive | (after.ReadOnly ? FileAttributes.ReadOnly : 0) | (was is null ? 0 : File.GetAttributes(was) & Persons));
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

    /// <summary>Gives a file the marks or the mode it is to have, whichever this system has.</summary>
    private static void Mark(string path, FileAttributes marks, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, marks);
        }
        else
        {
            File.SetUnixFileMode(path, mode);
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
            return LandingSaid.Away;
        }
        if (from == LandingName.Place)
        {
            LandingThere there = There(place);
            if (there != LandingThere.File || (to == LandingName.Staged && !IsOurs(path, StampOf(place))))
            {
                return there == LandingThere.Nothing || to == LandingName.Staged ? LandingSaid.Gone : LandingSaid.Taken;
            }
            return Said(Renames.SetAside(place, own), place);
        }
        string folder = Path.GetDirectoryName(place)!;
        if (!Directory.Exists(folder))
        {
            string above = folder;
            while (There(above) == LandingThere.Nothing && Path.GetDirectoryName(above) is { } next)
            {
                above = next;
            }
            if (tops.There(above) != LandingThere.Folder)
            {
                return LandingSaid.Taken;
            }
            Directory.CreateDirectory(folder);
        }
        else if (one.Folder is not null && There(place) == LandingThere.Folder && !IsEmptied(place))
        {
            return LandingSaid.Taken;
        }
        return Said(Renames.PutNew(own, place), place);
    });

    /// <summary>What one of a path's files holds. Where the drive it is on isn't there, nothing can be said of it.</summary>
    /// <param name="wentBack">Whether the path is as it was, so that a folder that was to go is there by right.</param>
    public LandingAnswer Look(int path, LandingName name, LandingPhase phase, bool wentBack)
    {
        JournalPath one = stage.Paths[path];
        string? own = null;
        LandingAnswer reached = Tried(() =>
        {
            own = Own(path, name == LandingName.Place ? LandingName.Staged : name);
            if (name == LandingName.Staged && own is not null && There(own) == LandingThere.File && FileIdentity.AreOne(own, one.At))
            {
                // Placed by a link that a crash kept from losing its first name.
                File.Delete(own);
            }
            return own is null ? LandingSaid.Away : LandingSaid.Done;
        });
        if (own is null || reached.Said != LandingSaid.Done)
        {
            return own is null ? reached : new LandingAnswer(LandingSaid.Done, LandingHolds.Unread);
        }
        string at = name == LandingName.Place ? one.At : own;
        LandingThere there = tops.There(at);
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
            using FileStream file = phase == LandingPhase.Cleaning && name != LandingName.Place ? Freeing(at, TfvcContents.Reading) : TfvcContents.Reading(at);
            JournalStamp stamp = StampOf(at);
            Md5 hash = TfvcContents.HashOf(file);
            looked[(path, name)] = stamp;
            LandingHolds holds = Holds(one, path, name, hash, stamp);
            if (phase == LandingPhase.Cleaning && name == LandingName.Staged && brought.ContainsKey(path) && IsOnlyHere(hash))
            {
                // A copy of the person's own text, which may be the last one.
                holds = LandingHolds.Other;
            }
            bool isKept = name != LandingName.Place && holds != LandingHolds.After && (keeps.Contains(hash) || (phase == LandingPhase.Cleaning && !(holds == LandingHolds.Before && one.Before!.IsServers) && IsPlaced(path, hash)));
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
    /// again, or the very file that went stands in its place, not one the person put back. Null where the disk isn't there or
    /// doesn't say.</summary>
    public bool? IsLost(int path)
    {
        JournalPath one = stage.Paths[path];
        if (one.Stands || one is { Before: null, After: null })
        {
            return false;
        }
        try
        {
            if (Own(path, LandingName.Staged) is not { } staged || Own(path, LandingName.Aside) is not { } aside)
            {
                return null;
            }
            return (one.After is not null && IsBack(path, LandingName.Staged, staged))
                || (one.Before is not null && (IsBack(path, LandingName.Aside, aside) || (IsHad(one) && Look(path, LandingName.Place, LandingPhase.Finding, wentBack: false).Holds == LandingHolds.Before)));
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool IsBack(int path, LandingName name, string own) => !Litter.Contains(new JournalLitter(path, name)) && There(own) == LandingThere.File;

    /// <summary>Whether the very file stands at a path that did as its batch was staged.</summary>
    private static bool IsHad(JournalPath path) => path.Had is { } had && There(path.At) == LandingThere.File && StampOf(path.At) == had
        && (path.Born is not { } born || FileIdentity.BornAt(path.At) is not { } now || now == born);

    private LandingHolds Holds(JournalPath one, int path, LandingName name, Md5 hash, JournalStamp stamp)
    {
        bool isAfter = one.After is not null && HashOf(path) is { } after && after == hash;
        bool isBefore = one.Before is { } before && before.Hash == hash;
        return name switch
        {
            // Nobody but the landing knows that name before a file was taken back by it from its place.
            LandingName.Staged => !brought.ContainsKey(path) || (isAfter && IsOurs(path, stamp)) ? LandingHolds.After : LandingHolds.Other,
            LandingName.Aside => isBefore ? LandingHolds.Before : isAfter && !IsOnlyHere(hash) ? LandingHolds.After : LandingHolds.Other,
            _ => isAfter && !(isBefore && one.IsNamedAnew && IsNamedStill(one, path, stamp)) ? LandingHolds.After : isBefore ? LandingHolds.Before : LandingHolds.Other,
        };
    }

    /// <summary>Whether a file that only gets another name for the same place has its first one still, by what its folder lists:
    /// one that spells all names its own way says nothing, so that the file itself is asked first whether it is the one brought.</summary>
    private bool IsNamedStill(JournalPath one, int path, JournalStamp stamp) => !(stamp.File != 0 && IsOurs(path, stamp)) && PathNames.IsSpelled(one.Was!);

    /// <summary>Whether bytes the server doesn't have go along with a move, so that they are nobody's to bring again.</summary>
    private bool IsOnlyHere(Md5 hash) => onlyHere.Value.Contains(hash);

    /// <summary>What a path is to hold, by what the server said or what was brought; null where that isn't known.</summary>
    private Md5? HashOf(int path) => stage.Paths[path].After?.Hash ?? (brought.TryGetValue(path, out JournalBrought one) ? one.Hash : null);

    /// <summary>Whether a file is the very one that was brought, not another with the same bytes.</summary>
    private bool IsOurs(int path, JournalStamp stamp) => brought.TryGetValue(path, out JournalBrought one) && stamp == one.File;

    /// <summary>Whether a file of the same unit holds the same in its place, as one that was moved along does, or went back.</summary>
    private bool IsPlaced(int path, Md5 hash)
    {
        foreach (string place in places.Value[(stage.Paths[path].Unit, hash)].Where(place => There(place) == LandingThere.File))
        {
            using FileStream file = TfvcContents.Reading(place);
            if (TfvcContents.HashOf(file) == hash)
            {
                return true;
            }
        }
        return false;
    }

    public LandingAnswer Keep(int path, LandingName name) => Tried(() =>
    {
        if (Own(path, name) is not { } own)
        {
            return LandingSaid.Away;
        }
        if (There(own) != LandingThere.File)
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
            return LandingSaid.Away;
        }
        if (There(own) == LandingThere.Nothing)
        {
            return LandingSaid.Gone;
        }
        using FileStream? alone = OperatingSystem.IsWindows() ? Freeing(own, own => new FileStream(own, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0)) : null;
        if (name != LandingName.New && (!looked.TryGetValue((path, name), out JournalStamp seen) || StampOf(own) != seen))
        {
            return LandingSaid.Taken;
        }
        return Freeing(own, own =>
        {
            AtomicFile.Remove(own);
            return LandingSaid.Done;
        });
    });

    /// <summary>Does to one of the landing's own files what the access list it got, from the file it was or was to replace,
    /// may refuse: then that goes, and only this user reaches it.</summary>
    private static T Freeing<T>(string own, Func<string, T> act)
    {
        try
        {
            return act(own);
        }
        catch (UnauthorizedAccessException) when (AtomicFile.Free(own))
        {
            return act(own);
        }
    }

    /// <summary>Ends what a batch does to the disk while its paths are still claimed: folders made and taken away, files that
    /// stood right already marked, and all of it flushed.</summary>
    public LandingAnswer Flush(ImmutableArray<bool> backs) => Tried(() =>
    {
        if (IsAway())
        {
            return LandingSaid.Away;
        }
        HashSet<string> folders = new(stage.Homes.Select(home => home.At), DiskNames.Comparer);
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
            for (string? folder = Path.GetDirectoryName(path.At); folder is not null && DiskNames.IsUnder(folder, home) && folders.Add(folder); folder = Path.GetDirectoryName(folder))
            {
            }
        }
        foreach (JournalPath path in stage.Paths.OrderByDescending(path => path.At.Length))
        {
            if (path is { Folder: false, After: null } && !backs[path.Unit] && There(path.At) == LandingThere.Folder && !tops.IsOutermost(path.At))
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
        if (IsAway())
        {
            return LandingSaid.Away;
        }
        FlushEach(stage.Homes.Select(home => home.At));
        return LandingSaid.Done;
    });

    /// <summary>Whether the disk of any home isn't there, so that nothing can be said of what was done on it.</summary>
    private bool IsAway() => Enumerable.Range(0, stage.Homes.Length).Any(home => Homes.Of(home, stage.Id) is null);

    private void FlushEach(IEnumerable<string> folders)
    {
        foreach (string folder in folders.Where(Directory.Exists))
        {
            kept.Flushes.Folder(folder);
        }
    }

    private bool IsTurned(int unit) => (turned ??= [.. stage.Paths.Where(path => path is { Folder: false, After: not null }).Select(path => path.Unit)]).Contains(unit);

    private static void MakeFolder(JournalPath path) => Passing(() =>
    {
        if (There(path.At) == LandingThere.Nothing)
        {
            Directory.CreateDirectory(path.At);
        }
        else if (path is { Was: { } was, IsNamedAnew: true } && PathNames.IsSpelled(was) && FileIdentity.At(was) == FileIdentity.At(path.At))
        {
            _ = FileRenames.Respell(was, path.At);
        }
    });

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
    /// something else, or that nobody can read now, is given back just what it had.</summary>
    private void MarkStanding(int path, bool readOnly)
    {
        string at = stage.Paths[path].At;
        if (There(at) != LandingThere.File)
        {
            return;
        }
        FileAttributes marks = File.GetAttributes(at);
        UnixFileMode mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(at);
        if (marks.HasFlag(FileAttributes.ReadOnly) == readOnly)
        {
            return;
        }
        Mark(at, readOnly ? marks | FileAttributes.ReadOnly : marks & ~FileAttributes.ReadOnly, Marked(mode, readOnly));
        bool isIt = false;
        try
        {
            using FileStream file = TfvcContents.Reading(at);
            isIt = TfvcContents.HashOf(file) == HashOf(path);
        }
        finally
        {
            if (!isIt)
            {
                Mark(at, marks, mode);
            }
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
    public string? Own(int path, LandingName name) => Homes.Of(stage.Paths[path].Home, NameOf(stage.Id, path, name));

    private LandingHomes Homes => LazyInitializer.EnsureInitialized(ref homes, () => new(stage, IsKnown) { IsDone = IsDone });

    /// <summary>The name of one of a batch's own files, as no one else's: it ends as a save's, which watchers pass over.</summary>
    public static string NameOf(string batch, int path, LandingName name) =>
        string.Create(CultureInfo.InvariantCulture, $"{batch}{path}{name switch { LandingName.New => 'n', LandingName.Staged => 's', _ => 'a' }}{AtomicFile.Saving}");

    /// <summary>Whether a home has something of the batch's: one of its own files, one it placed, or one it is to take away.</summary>
    private bool IsKnown(int home) => LandingHomes.FilesIn(stage.Homes[home].At, stage.Id).Any()
        || stage.Paths.Index().Any(one => one.Item.Home == home && (IsHad(one.Item) || (brought.ContainsKey(one.Index) && IsOurs(one.Index, StampOf(one.Item.At)))));

    /// <summary>What stands at a path, told from itself changed and from another without reading it.</summary>
    public static JournalStamp StampOf(string path)
    {
        FileInfo info = new(path);
        return info.Exists ? new JournalStamp(FileIdentity.Lasting(path) ?? 0, info.Length, info.LastWriteTimeUtc) : default;
    }

    private LandingSaid Said(FileRenamed renamed, string path)
    {
        if (renamed is FileRenamed.Held or FileRenamed.Refused or FileRenamed.Unable)
        {
            (Refusal, IsUnable) = (FileRenames.Refusal(path), renamed == FileRenamed.Unable);
        }
        return renamed switch
        {
            FileRenamed.Done => LandingSaid.Done,
            FileRenamed.Taken => LandingSaid.Taken,
            FileRenamed.Gone => LandingSaid.Gone,
            FileRenamed.Held => LandingSaid.Held,
            _ => LandingSaid.Refused,
        };
    }

    private LandingAnswer Tried(Func<LandingSaid> act)
    {
        LandingSaid said;
        try
        {
            (Refusal, IsUnable) = (null, false);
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

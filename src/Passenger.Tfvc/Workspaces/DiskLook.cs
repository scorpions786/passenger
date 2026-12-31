using System.IO.Enumeration;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A file here that is not what its workspace has of it, with no change pending on it to say so: changed after its
/// read-only mark was taken off by hand, or gone.</summary>
public sealed record LooseItem(string Path, HeldItem Held, bool Missing);

/// <summary>Looks at the disk for what a server workspace's server is not told: each file it has under a folder, with no
/// change pending on it, that is missing here or is writable and holds something else. A file still marked read-only is taken
/// to be what the server sent, so only the writable ones are read. One look at a time, never on the window's thread.</summary>
internal sealed class DiskLook(WorkspaceReading reading, string folder)
{
    private readonly HashSet<string> behind = new(ServerPaths.Comparer);

    /// <summary>The items the disk says the reading is behind on: marked read-only as a Get leaves a file, but another than
    /// the workspace is said to have, one it isn't said to have, or one said to be checked out. Somebody, as Visual Studio,
    /// did that since. No more of them than are worth asking for by name.</summary>
    public IReadOnlyCollection<string> Behind => behind;

    /// <summary>How many files' contents were read so far.</summary>
    public int Hashed { get; private set; }

    /// <summary>Everything under the folder, in the order of the server's paths.</summary>
    public IReadOnlyList<LooseItem> Whole(CancellationToken cancel) => [.. Enumerable.Range(0, reading.Items.FolderCount).SelectMany(at => In(at, cancel))];

    /// <summary><paramref name="before"/> as it is now that something was written, made or removed at
    /// <paramref name="changed"/>, files or whole folders: only what lies there is looked at.</summary>
    public IReadOnlyList<LooseItem> Again(IReadOnlyList<LooseItem> before, IReadOnlyCollection<string> changed, CancellationToken cancel)
    {
        SortedDictionary<string, LooseItem> now = new(ServerPaths.Comparer);
        // What the reading no longer has went by another name, as with the folder over it.
        foreach (LooseItem item in before.Where(item => reading.Items.Find(item.Held.Path) is not null))
        {
            now[item.Held.Path] = item;
        }
        HashSet<string> named = new(changed, PathNames.Comparer);
        foreach (string path in changed)
        {
            cancel.ThrowIfCancellationRequested();
            string? item = reading.Mappings.ServerOf(path);
            if (item is not null && reading.Items.Find(item) is { } held)
            {
                // Named beside its folder, it is looked at with that.
                if (Path.GetDirectoryName(path) is not { } over || !named.Contains(over) || IsApart(item))
                {
                    Put(held);
                }
                continue;
            }
            // Folders may be mapped into this one from elsewhere, and files by themselves.
            foreach (string mapped in reading.Mappings.Under(path))
            {
                if (reading.Items.Find(mapped) is { } alone)
                {
                    Put(alone);
                }
                foreach (int at in reading.Items.FoldersWithin(mapped))
                {
                    foreach (HeldItem file in reading.Items.FilesOf(at))
                    {
                        now.Remove(file.Path);
                    }
                    foreach (LooseItem loose in In(at, cancel))
                    {
                        now[loose.Held.Path] = loose;
                    }
                }
            }
            if (item is not null && reading.PendingOn(item) is null && File.Exists(path) && new FileInfo(path).IsReadOnly)
            {
                Doubt(item);
            }
        }
        return [.. now.Values];

        void Put(HeldItem held)
        {
            now.Remove(held.Path);
            if (At(held) is { } loose)
            {
                now[held.Path] = loose;
            }
        }
    }

    /// <summary>Whether a file may lie elsewhere than in its folder's place.</summary>
    private bool IsApart(string item) => reading.Items.PlaceOf(item) is not null || reading.Mappings.Names(item);

    private IEnumerable<LooseItem> In(int at, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        string server = reading.Items.FolderAt(at);
        string? here = !reading.Goes(server) && reading.Mappings.LocalOf(server) is { } mapped && PathNames.Within(mapped, folder) ? mapped : null;
        Dictionary<string, Entry>? there = here is null ? null : Entries(here);
        foreach (HeldItem held in reading.Items.FilesOf(at))
        {
            cancel.ThrowIfCancellationRequested();
            Entry entry = default;
            bool listed = there?.TryGetValue(ServerPaths.NameOf(held.Path), out entry) == true;
            LooseItem? loose = null;
            if (entry.Link || IsApart(held.Path))
            {
                loose = At(held);
            }
            else if (there is not null)
            {
                loose = Loosened(held, Path.Join(here, ServerPaths.NameOf(held.Path)), listed, entry.ReadOnly, entry.Length, readsMarked: false);
            }
            if (loose is not null)
            {
                yield return loose;
            }
        }
    }

    /// <summary>A folder's files by name, none where it is gone, null where it can't be read: one listing says of all of them
    /// whether they are there and marked, which asking for each would not.</summary>
    private static Dictionary<string, Entry>? Entries(string here)
    {
        Dictionary<string, Entry> there = new(PathNames.NamesIn(here));
        try
        {
            foreach (Entry entry in new FileSystemEnumerable<Entry>(here,
                (ref FileSystemEntry entry) => new Entry(entry.FileName.ToString(), entry.Attributes.HasFlag(FileAttributes.ReadOnly), entry.Length, FileLinks.Is(ref entry)),
                new EnumerationOptions { AttributesToSkip = default, IgnoreInaccessible = false }) { ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory })
            {
                there.TryAdd(entry.Name, entry);
            }
            return there;
        }
        catch (DirectoryNotFoundException)
        {
            return there;
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>One file, asked for by itself.</summary>
    private LooseItem? At(HeldItem held)
    {
        if (reading.LocalOf(held.Path) is not { } here || !PathNames.Within(here, folder))
        {
            return null;
        }
        try
        {
            FileInfo file = new(AtomicFile.Target(here));
            return Loosened(held, here, file.Exists, file.Exists && file.IsReadOnly, file.Exists ? file.Length : 0, readsMarked: true);
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What a file comes to: nothing where a pending change says it, or where it holds what the workspace has. One
    /// that can't be read, or that the server names no hash for, is not said to be changed. One marked read-only is no
    /// change either way, but may say the reading is behind: by its length, and by what it holds where <paramref name="readsMarked"/>.</summary>
    private LooseItem? Loosened(HeldItem held, string here, bool there, bool readOnly, long length, bool readsMarked)
    {
        if (reading.PendingOn(held.Path) is { } change)
        {
            if (there && readOnly && change.Change.HasFlag(ChangeKinds.Edit))
            {
                Doubt(held.Path);
            }
            return null;
        }
        if (reading.Goes(held.Path))
        {
            return null;
        }
        if (!there)
        {
            return new LooseItem(here, held, Missing: true);
        }
        bool differs = held.Hash is { } hash && (length != held.Length
            || ((!readOnly || (readsMarked && behind.Count <= WorkspaceReading.MostNamed)) && Holds(here) is { } holds && holds != hash));
        if (differs && readOnly)
        {
            Doubt(held.Path);
        }
        return differs && !readOnly ? new LooseItem(here, held, Missing: false) : null;
    }

    private void Doubt(string item)
    {
        if (behind.Count <= WorkspaceReading.MostNamed)
        {
            behind.Add(item);
        }
    }

    private Md5? Holds(string path)
    {
        try
        {
            using FileStream file = TfvcContents.Reading(path);
            Hashed++;
            return TfvcContents.HashOf(file);
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private readonly record struct Entry(string Name, bool ReadOnly, long Length, bool Link);
}

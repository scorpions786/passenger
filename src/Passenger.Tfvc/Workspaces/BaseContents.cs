using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What the files of a workspace were before the changes made here: from the file itself where it still holds that,
/// else from <paramref name="contents"/>, else from the server, which is asked once for however many are wanted. That a file
/// had no content before is said only where that is known; anything else is a failure to tell.</summary>
public sealed class BaseContents(WorkspaceReading reading, TfvcContents contents)
{
    /// <summary>The content each item began from, null for one that began here. Where the server has to be asked and
    /// <paramref name="server"/>, which signs in to it, can't, or it answers otherwise than the reading has it, the content's
    /// own task fails with a <see cref="TfvcFailure"/>, never one that is here. Reads files, so never on the window's thread.</summary>
    public IReadOnlyDictionary<string, Task<Stream?>> Open(Func<Task<TfvcServer>> server, Guid collection, IReadOnlyList<string> items, CancellationToken cancel)
    {
        Dictionary<string, Task<Stream?>> opened = new(ServerPaths.Comparer);
        List<string> wanted = [];
        foreach (string item in items.Distinct(ServerPaths.Comparer))
        {
            if (Here(collection, item, out Stream? content))
            {
                opened[item] = Task.FromResult(content);
            }
            else
            {
                wanted.Add(item);
            }
        }
        if (wanted.Count > 0)
        {
            Task<(TfvcServer Server, Dictionary<string, (string? Download, Md5? Hash)> Found)> asked = AskAsync(server, wanted, cancel);
            foreach (string item in wanted)
            {
                opened[item] = BringAsync(asked, item, cancel);
            }
        }
        return opened;
    }

    /// <summary>Whether what an item began from is known with no server asked: nothing, the file's own content where it is
    /// still marked read-only or is what its hash says, or one kept.</summary>
    private bool Here(Guid collection, string item, out Stream? content)
    {
        content = null;
        PendingItem? pending = reading.PendingOn(item);
        if (pending is not null && New(pending.Change, pending.Source))
        {
            return true;
        }
        HeldItem? held = reading.Items.Find(item);
        Md5? hash = pending is null ? held?.Hash : pending.Hash;
        content = OnDisk(item, hash, pending is null) ?? (hash is { } known ? contents.Open(collection, known) : null);
        return content is not null || (pending is null && held is null && !reading.ItemsKept);
    }

    /// <summary>Whether a change makes an item of nothing: a branch is made of its source.</summary>
    private static bool New(ChangeKinds change, string? source) => change.HasFlag(ChangeKinds.Add) && source is not { Length: > 0 };

    private FileStream? OnDisk(string item, Md5? hash, bool unchanged)
    {
        if (reading.LocalOf(item) is not { } here)
        {
            return null;
        }
        FileStream? file = null;
        try
        {
            file = TfvcContents.Reading(here);
            if ((unchanged && new FileInfo(AtomicFile.Target(here)).IsReadOnly) || (hash is { } known && TfvcContents.HashOf(file) == known))
            {
                return file;
            }
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException)
        {
        }
        file?.Dispose();
        return null;
    }

    /// <summary>Where to bring each from (null for one the server says is new), in one request for the files with a change
    /// pending and one for the rest: as Microsoft's client does, which has the server say what a change began from, whatever
    /// kind it is.</summary>
    private async Task<(TfvcServer Server, Dictionary<string, (string? Download, Md5? Hash)> Found)> AskAsync(Func<Task<TfvcServer>> signingIn, List<string> wanted, CancellationToken cancel)
    {
        TfvcServer server = await signingIn().ConfigureAwait(false);
        Dictionary<string, (string? Download, Md5? Hash)> found = new(ServerPaths.Comparer);
        ILookup<bool, ItemSpec> items = wanted.ToLookup(item => reading.PendingOn(item) is not null, item => new ItemSpec(item));
        if (items[true].Any())
        {
            WorkspaceReading.ThrowUntold(await server.PendingAsync(reading.Name, reading.Name, [.. items[true]], downloads: true, (_, change) =>
            {
                Told(change.ServerItem, New(change.Change, change.SourceServerItem) ? null : change.Download ?? string.Empty, change.Hash);
                return ValueTask.CompletedTask;
            }, cancel).ConfigureAwait(false));
        }
        if (items[false].Any())
        {
            await server.WorkspaceItemsAsync(reading.Name, new ItemQuery([.. items[false]]) { Type = ItemType.File, Downloads = true }, (_, item) =>
            {
                Told(item.ServerItem, item.Changeset > 0 ? item.Download ?? string.Empty : null, item.Hash);
                return ValueTask.CompletedTask;
            }, cancel).ConfigureAwait(false);
            // One an earlier start's reading knew nothing of, and the server neither, is new here.
            foreach (ItemSpec unknown in items[false].Where(asked => !found.ContainsKey(asked.Item) && reading.Items.Find(asked.Item) is null))
            {
                found[unknown.Item] = default;
            }
        }
        return (server, found);

        void Told(string item, string? download, Md5? hash)
        {
            if (download is not { Length: 0 })
            {
                found[item] = (download, hash);
            }
        }
    }

    private async Task<Stream?> BringAsync(Task<(TfvcServer Server, Dictionary<string, (string? Download, Md5? Hash)> Found)> asked, string item, CancellationToken cancel)
    {
        (TfvcServer server, Dictionary<string, (string? Download, Md5? Hash)> found) = await asked.ConfigureAwait(false);
        return !found.TryGetValue(item, out (string? Download, Md5? Hash) at)
            ? throw new TfvcFailure(TfvcFailureKind.Outdated, TfvcWords.Outdated(item: Words.Verbatim(item), server: server.Shown))
            : at.Download is { } download ? await contents.BringAsync(server, download, at.Hash, cancel).ConfigureAwait(false) : null;
    }
}

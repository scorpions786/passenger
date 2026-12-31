using Passenger.Core;
using Passenger.Text;
using Passenger.Tfvc;
using Passenger.Vcs;

namespace Passenger.App.Vcs;

/// <summary>A TFVC workspace's stored texts: each file as the version the workspace has of it, whatever is pending on it.
/// What is on this machine is read here, and a server asked for no more than the rest.</summary>
/// <param name="server">The workspace's server, asked off the window's thread; a <see cref="TfvcFailure"/> where it can't be.</param>
internal sealed class TfvcBaseTexts(WorkspaceReading first, Guid collection, TfvcContents contents, Func<Task<TfvcServer>> server, CancellationToken ending) : IBaseTexts
{
    private WorkspaceReading reading = first;

    public bool MayHave(string path) => reading.ItemOn(path) is { } item && BaseOf(reading, item) is { New: false };

    public BaseText Read(string path) => ReadAll([path])[path];

    public IReadOnlyDictionary<string, BaseText> ReadAll(IReadOnlyList<string> paths)
    {
        WorkspaceReading of = reading;
        Dictionary<string, string> items = paths.Select(path => (path, item: of.ItemOn(path))).Where(file => file.item is not null).ToDictionary(file => file.path, file => file.item!);
        Task<IReadOnlyDictionary<string, Task<Stream?>>> opening = OpenAsync(of, [.. items.Values]);
        return items.ToDictionary(file => file.Key, file =>
        {
            Task<(StoredBytes? Bytes, Words? Unread)> read = ReadAsync(opening, file.Value);
            return new BaseText(TfvcController.Named(of.VersionOn(file.Value)), OriginOf(of, file.Key, file.Value), BytesAsync(read)) { Unread = UnreadAsync(read) };
        });

        static async Task<StoredBytes?> BytesAsync(Task<(StoredBytes? Bytes, Words? Unread)> read) => (await read).Bytes;
        static async Task<Words?> UnreadAsync(Task<(StoredBytes? Bytes, Words? Unread)> read) => (await read).Unread;
    }

    private Task<IReadOnlyDictionary<string, Task<Stream?>>> OpenAsync(WorkspaceReading of, IReadOnlyList<string> items) =>
        BackgroundWork.Run(() => new BaseContents(of, contents).Open(server, collection, items, ending));

    /// <summary>One file's bytes, or why there are none though the version may have some.</summary>
    private static async Task<(StoredBytes? Bytes, Words? Unread)> ReadAsync(Task<IReadOnlyDictionary<string, Task<Stream?>>> opening, string item)
    {
        IReadOnlyDictionary<string, Task<Stream?>> opened = await opening;
        return await BackgroundWork.Run(async () =>
        {
            try
            {
                await using Stream? content = await opened[item];
                return (content is null ? null : await StoredBytes.ReadAsync(content), (Words?)null);
            }
            catch (Exception failed) when (failed is TfvcFailure or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                return (null, RefusedException.Of(failed));
            }
        });
    }

    /// <summary>TFVC keeps a file's bytes as they are, its line breaks with them.</summary>
    public Task<bool> BreaksStoredAlikeAsync(string path, BaseText text, FileText stored) => Task.FromResult(false);

    public async Task<BinaryChange?> BinaryChangeAsync(string path, BaseText text)
    {
        if (reading.ItemOn(path) is not { } item)
        {
            return null;
        }
        IReadOnlyDictionary<string, Task<Stream?>> opened = await OpenAsync(reading, [item]);
        return await BackgroundWork.Run(async () =>
        {
            await using Stream? content = await opened[item];
            return await StoredBytes.CompareAsync(content, path);
        });
    }

    /// <summary>Who changed each line is not asked of a server yet.</summary>
    public Task<IReadOnlyList<BlameLine>?> BlameAsync(string path, byte[] contents) => Task.FromResult<IReadOnlyList<BlameLine>?>(null);

    /// <summary>Takes a later reading, and gives those of the files <paramref name="read"/> that it has another content for.</summary>
    public IReadOnlyList<string> Take(WorkspaceReading next, IReadOnlyCollection<string> read)
    {
        WorkspaceReading before = reading;
        reading = next;
        return ReferenceEquals(before, next) ? [] : [.. read.Where(path => Of(before, path) != Of(next, path))];

        static (bool New, Md5? Hash, int Version)? Of(WorkspaceReading reading, string path) => reading.ItemOn(path) is { } item ? BaseOf(reading, item) : null;
    }

    /// <summary>What tells the content an item's change began from: that there is none, its hash, or, where the server
    /// gives none, its version. Null where the reading doesn't know the item.</summary>
    private static (bool New, Md5? Hash, int Version)? BaseOf(WorkspaceReading reading, string item)
    {
        if (reading.PendingOn(item) is { } pending)
        {
            bool isNew = pending.Change.HasFlag(ChangeKinds.Add) && pending.Source is not { Length: > 0 };
            return (isNew, pending.Hash, pending.Hash is null ? pending.Version : 0);
        }
        return reading.Items.Find(item) is { } held ? (false, held.Hash, held.Hash is null ? held.Version : 0)
            : reading.ItemsKept ? (false, null, 0) : null;
    }

    private static string OriginOf(WorkspaceReading reading, string path, string item) =>
        reading.PendingOn(item)?.Source is { Length: > 0 } source ? reading.Mappings.LocalOf(source) ?? path : path;
}

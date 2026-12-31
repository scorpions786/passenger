using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A changeset, and what it did to the file its history was asked of: how it changed it, by what name it left it
/// (<paramref name="Item"/>), and null of a folder's.</summary>
public sealed record ItemChangeset(int Number, string By, DateTimeOffset Date, string Comment, ChangeKinds Change, string? Item)
{
    /// <summary>Whether the file was there after it.</summary>
    public bool Leaves => Item is not null && !Change.HasFlag(ChangeKinds.Delete);
}

/// <summary>The changesets of a workspace's file or folder, and a file as one of them left it.</summary>
public static class ItemHistory
{
    /// <summary>How many changesets are asked for at a time, as Microsoft's client asks.</summary>
    public const int Page = 256;

    /// <summary>The newest changesets of an item, those not brought here yet among them, or the newest before
    /// <paramref name="before"/>; at most <paramref name="most"/>. Of what a change pending here renamed, or branched, those
    /// of what it was made from; none of an item that is new here.</summary>
    public static async Task<IReadOnlyList<ItemChangeset>> ReadAsync(TfvcServer server, WorkspaceReading reading, string item, bool folder, int? before, int most, CancellationToken cancel)
    {
        if (before is <= 1)
        {
            return [];
        }
        PendingItem? pending = reading.PendingOn(item);
        string asked = pending?.Source is { Length: > 0 } source ? source : item;
        if (pending is { Version: 0, Source: not { Length: > 0 } })
        {
            return [];
        }
        HistoryQuery query = new(new ItemSpec(asked, folder ? RecursionType.Full : RecursionType.None))
        {
            To = before is { } number ? new VersionSpec.Changeset(number - 1) : null,
            Most = most,
            Changes = !folder,
        };
        IReadOnlyList<ItemChangeset> found = await AskAsync(server, query, cancel).ConfigureAwait(false);
        // Renamed or deleted since at the server, it is known there by the version that is here.
        return found.Count > 0 || before is not null || reading.VersionOn(item) is not (> 0 and int here) ? found
            : await AskAsync(server, query with { Version = new VersionSpec.Changeset(here) }, cancel).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ItemChangeset>> AskAsync(TfvcServer server, HistoryQuery query, CancellationToken cancel) =>
        [.. (await server.HistoryAsync(null, query, cancel).ConfigureAwait(false)).Select(made =>
        {
            ChangesetChange? change = made.Changes.FirstOrDefault(change => change.Item.Type != ItemType.Folder);
            return new ItemChangeset(made.Number, made.OwnerShown is { Length: > 0 } shown ? shown : made.Owner, made.Date, made.Comment, change?.Kinds ?? ChangeKinds.None, change?.Item.ServerItem);
        })];

    /// <summary>A file as a changeset left it, from <paramref name="contents"/> where it is kept; null where it had none then.</summary>
    public static async Task<Stream?> OpenAsync(TfvcServer server, TfvcContents contents, string item, int changeset, CancellationToken cancel)
    {
        VersionedItem? found = null;
        await server.ItemsAsync(null, new ItemQuery([new ItemSpec(item)]) { Type = ItemType.File, Downloads = true }, new VersionSpec.Changeset(changeset), (_, one) =>
        {
            found ??= one;
            return ValueTask.CompletedTask;
        }, cancel).ConfigureAwait(false);
        return found?.Download is { Length: > 0 } download ? await contents.BringAsync(server, download, found.Hash, cancel).ConfigureAwait(false) : null;
    }
}

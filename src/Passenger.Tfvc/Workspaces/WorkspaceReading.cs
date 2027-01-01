using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A change a workspace has pending on the server.</summary>
/// <param name="Item">The item, by the name the change gives it.</param>
/// <param name="Source">What a rename or a branch brings it from.</param>
/// <param name="Version">The version the change is made on; 0 for what is new.</param>
/// <param name="Hash">That version's content, before the change.</param>
public sealed record PendingItem(string Item, string? Source, ItemType Type, ChangeKinds Change, LockLevel Lock, int Version, Md5? Hash, long Length);

/// <summary>A workspace as one reading of its server found it, whole and unchanging: what it maps, what it has of one of
/// this machine's folders, and every change pending in it. A local workspace's own state is on this machine, not the
/// server's, so of one only that it is local is known.</summary>
public sealed class WorkspaceReading
{
    /// <summary>How many items are asked for by name; all of them are quicker read together than more.</summary>
    internal const int MostNamed = 200;

    /// <summary>The changes that change which files the workspace has, or what they are called.</summary>
    private const ChangeKinds Moving = ChangeKinds.Rename | ChangeKinds.Delete | ChangeKinds.Undelete | ChangeKinds.Branch | ChangeKinds.Merge | ChangeKinds.Rollback | ChangeKinds.SourceRename | ChangeKinds.TargetRename;

    private readonly Dictionary<string, PendingItem> pending;

    /// <summary>What a change pending on it takes away whole.</summary>
    private readonly string[] going;

    internal WorkspaceReading(WorkspaceName name, string ownerShown, bool local, IReadOnlyList<WorkingFolder> folders, Mappings mappings, HeldItems items, IReadOnlyList<PendingItem> pending, DateTimeOffset readAt)
    {
        (Name, OwnerShown, Local, Folders, Mappings, Items, Pending, ReadAt) = (name, ownerShown, local, folders, mappings, items, pending, readAt);
        this.pending = new Dictionary<string, PendingItem>(pending.Count, ServerPaths.Comparer);
        foreach (PendingItem change in pending)
        {
            this.pending[change.Item] = change;
        }
        going = [.. pending.Where(change => change.Change.HasFlag(ChangeKinds.Delete) && change.Type == ItemType.Folder).Select(change => change.Item)];
    }

    public WorkspaceName Name { get; }

    public string OwnerShown { get; }

    /// <summary>Whether this machine keeps what it has, rather than the server: nothing below says what then.</summary>
    public bool Local { get; }

    public IReadOnlyList<WorkingFolder> Folders { get; }

    public Mappings Mappings { get; }

    /// <summary>What it has under the folder it was read for.</summary>
    public HeldItems Items { get; }

    public IReadOnlyList<PendingItem> Pending { get; }

    public DateTimeOffset ReadAt { get; }

    /// <summary>Whether what it has is what an earlier start read, but for the files asked for since: Visual Studio may have
    /// got others meanwhile, so what is not among them is not known to be new.</summary>
    public bool ItemsKept { get; internal init; }

    /// <summary>The items asked for by name for this reading, or null where all were read.</summary>
    internal IReadOnlyList<ItemSpec>? Asked { get; private init; }

    public PendingItem? PendingOn(string item) => pending.GetValueOrDefault(item);

    /// <summary>Whether a change pending on the item or on a folder over it takes it away.</summary>
    public bool Goes(string item) => PendingOn(item)?.Change.HasFlag(ChangeKinds.Delete) == true || going.Any(folder => ServerPaths.Within(item, folder));

    /// <summary>Where a file of the workspace is on this machine, there or not; null where it is nowhere here.</summary>
    public string? LocalOf(string item) => Items.PlaceOf(item) is not { } place ? Mappings.LocalOf(item) : place.Length > 0 ? place : null;

    /// <summary>The item a file on this machine is, or would be once added; null where the workspace has none there.</summary>
    public string? ItemOn(string path) => Mappings.ServerOf(path) is { } item && (Items.PlaceOf(item) is not { } place || PathNames.Same(place, path)) ? item : null;

    /// <summary>What an item here is called at the server as it was checked in, which a change pending on it, or on a folder
    /// over it, changes only here.</summary>
    public string CommittedOf(string item)
    {
        string held = Items.CommittedOf(item);
        if (!ServerPaths.Same(held, item))
        {
            return held;
        }
        for (int end = item.Length; end > ServerPaths.Root.Length; end = item.LastIndexOf('/', end - 1))
        {
            if (PendingOn(item[..end]) is { Source: { Length: > 0 } source })
            {
                return source + item[end..];
            }
        }
        return item;
    }

    /// <summary>The changeset an item here is of: the one a change pending on it is made on, else the one held; 0 where it is
    /// of none, or that is not known.</summary>
    public int VersionOn(string item) => PendingOn(item)?.Version ?? Items.Find(item)?.Version ?? 0;

    /// <summary>Asks a server how one of its workspaces stands: its folders, then its pending changes, then what it has under
    /// <paramref name="folder"/>: of that only the files whose changes came or went since <paramref name="last"/> and those
    /// <paramref name="doubted"/>, as the disk says otherwise of them, but all where there is no last, it mapped other
    /// folders, or null is doubted. A <see cref="TfvcFailure"/> where any of it was not told: what is told in part is no reading.</summary>
    public static async Task<WorkspaceReading> ReadAsync(TfvcServer server, WorkspaceName workspace, string folder, WorkspaceReading? last, IReadOnlyCollection<string>? doubted, DateTimeOffset now, CancellationToken cancel)
    {
        WorkspaceInfo told = await server.WorkspaceAsync(workspace, cancel).ConfigureAwait(false);
        WorkspaceName name = new(told.Name, told.Owner);
        if (told.Local)
        {
            return new WorkspaceReading(name, told.OwnerShown, true, told.Folders, new Mappings(told.Folders), HeldItems.None, [], now);
        }
        bool mappedAlike = last is { Local: false } && last.Folders.SequenceEqual(told.Folders);
        Mappings mappings = mappedAlike ? last!.Mappings : new Mappings(told.Folders);
        List<PendingItem> pending = [];
        IReadOnlyList<ItemFailure> failures = await server.PendingAsync(name, name, [new ItemSpec(ServerPaths.Root, RecursionType.Full)], downloads: false, (_, change) =>
        {
            pending.Add(new PendingItem(change.ServerItem, change.SourceServerItem, change.Type, change.Change, change.Lock, change.Version, change.Hash, change.Length));
            return ValueTask.CompletedTask;
        }, cancel).ConfigureAwait(false);
        ThrowUntold(failures);
        IReadOnlyList<string> roots = mappings.Under(folder);
        IReadOnlyList<ItemSpec>? named = mappedAlike && doubted is not null ? last!.Moved(pending, doubted, roots) : null;
        HeldItems.Gathering found = await HeldAsync(server, name, mappings, named ?? [.. roots.Select(item => new ItemSpec(item, RecursionType.Full))], cancel).ConfigureAwait(false);
        HeldItems items = named is null ? found.Made() : named.Count == 0 ? last!.Items : last!.Items.With(named, found);
        return new WorkspaceReading(name, told.OwnerShown, false, told.Folders, mappings, last?.Items.Same(items) == true ? last.Items : items, pending, now)
        {
            ItemsKept = named is not null && last!.ItemsKept,
            Asked = named,
        };
    }

    /// <summary>Throws where a server said it left something out of what was asked.</summary>
    internal static void ThrowUntold(IReadOnlyList<ItemFailure> failures)
    {
        if (failures.FirstOrDefault(failure => failure.Severity == SeverityType.Error) is { } failed)
        {
            throw new TfvcFailure(TfvcFailureKind.Fault, TfvcWords.PendingUntold(Words.Verbatim(failed.Message)));
        }
    }

    /// <summary>What of the items under <paramref name="roots"/> may be otherwise than this reading has them: those whose
    /// change came, went or is on another version, and those <paramref name="doubted"/>. Null for too many to name, or a
    /// folder that a root is in.</summary>
    private List<ItemSpec>? Moved(IReadOnlyList<PendingItem> now, IReadOnlyCollection<string> doubted, IReadOnlyList<string> roots)
    {
        Dictionary<string, ItemSpec> asked = new(ServerPaths.Comparer);
        bool all = false;
        void Ask(string? item, ItemType type)
        {
            if (item is { Length: > 0 } && roots.Any(root => ServerPaths.Within(item, root)))
            {
                asked[item] = new ItemSpec(item, type == ItemType.Folder ? RecursionType.Full : RecursionType.None);
            }
            else if (item is { Length: > 0 } && type == ItemType.Folder)
            {
                all |= roots.Any(root => ServerPaths.Within(root, item));
            }
        }
        HashSet<string> standing = new(ServerPaths.Comparer);
        foreach (PendingItem change in now)
        {
            standing.Add(change.Item);
            if (change != PendingOn(change.Item) && ((change.Change & Moving) != 0
                || (change.Type == ItemType.File && !change.Change.HasFlag(ChangeKinds.Add) && Items.Find(change.Item)?.Version != change.Version)))
            {
                Ask(change.Item, change.Type);
                Ask(change.Source, change.Type);
            }
        }
        foreach (PendingItem gone in Pending.Where(change => !standing.Contains(change.Item)))
        {
            Ask(gone.Item, gone.Type);
            Ask(gone.Source, gone.Type);
        }
        foreach (string item in doubted)
        {
            Ask(item, ItemType.File);
        }
        return all || asked.Count > MostNamed ? null : [.. asked.Values];
    }

    /// <summary>What a workspace has of the items asked for. An item with no version is one only a pending change makes.</summary>
    private static async Task<HeldItems.Gathering> HeldAsync(TfvcServer server, WorkspaceName name, Mappings mappings, IReadOnlyList<ItemSpec> asked, CancellationToken cancel)
    {
        HeldItems.Gathering gathering = new();
        if (asked.Count > 0)
        {
            await server.WorkspaceItemsAsync(name, new ItemQuery(asked) { Type = ItemType.File }, (_, item) =>
            {
                if (item is { Type: ItemType.File, Changeset: > 0 })
                {
                    gathering.Add(new HeldItem(item.ServerItem, item.Changeset, item.Hash, item.Length), item.CommittedServerItem,
                        item.Local is { Length: > 0 } told ? mappings.Elsewhere(item.ServerItem, told) : string.Empty);
                }
                return ValueTask.CompletedTask;
            }, cancel).ConfigureAwait(false);
        }
        return gathering;
    }

    /// <summary>Whether another reading says the same, whenever it was made.</summary>
    public bool Says(WorkspaceReading other) =>
        Name == other.Name && Local == other.Local && ReferenceEquals(Items, other.Items) && Folders.SequenceEqual(other.Folders) && Pending.SequenceEqual(other.Pending);
}

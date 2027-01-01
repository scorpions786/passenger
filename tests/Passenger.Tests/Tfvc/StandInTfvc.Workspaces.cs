using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>Workspaces, and what the server says of itself.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>What may be done with a workspace by its owner, and by everyone else: TEE's WorkspacePermissions.</summary>
    private const int OwnersPermissions = 15, OthersPermissions = 1;

    private readonly List<StandInWorkspace> workspaces = [];

    public IReadOnlyList<StandInWorkspace> Workspaces => Kept(workspaces);

    /// <summary>A workspace as a client of its computer made it. A folder is a server path and the local one it is mapped
    /// to, in this computer's own form or the wire's, or null to cloak it; a server path ending in /* maps one level.</summary>
    public StandInWorkspace AddWorkspace(string name, string owner, string computer, params (string Server, string? Local)[] folders)
    {
        StandInWorkspace made = new(this, name, owner, computer, [.. folders.Select(folder => new StandInFolder(
            folder.Server.EndsWith("/*", StringComparison.Ordinal) ? folder.Server[..^2] : folder.Server,
            folder.Local is null ? null : StandInPaths.Wire(folder.Local),
            folder.Server.EndsWith("/*", StringComparison.Ordinal)))]);
        lock (gate)
        {
            workspaces.Add(made);
        }
        return made;
    }

    /// <summary>Runs work on the state, as a request does, which no other then changes.</summary>
    internal T InState<T>(Func<T> work)
    {
        lock (gate)
        {
            return work();
        }
    }

    /// <summary>What a server says of itself, asked by TEE before it asks for what an older one lacks.</summary>
    private XElement GetRepositoryProperties()
    {
        const int EveryFeatureOfTee = 1919;
        return table.Answer("Repository v1.0", "GetRepositoryProperties", ("GetRepositoryPropertiesResult", Row("RepositoryProperties",
            ("id", "9f0b6d0e-3b0c-4b57-8f0e-6a3a1f6f2c11"), ("name", "$/"), ("lcset", changesets.Count), ("ver", "15.0"), ("features", EveryFeatureOfTee))));
    }

    /// <summary>The kinds of files an administrator told apart by their extensions, which TEE asks for before it merges a
    /// conflict by itself: none.</summary>
    private XElement QueryFileTypes() => table.Answer("Repository v1.0", "QueryFileTypes", ("QueryFileTypesResult", Array.Empty<XElement>()));

    private XElement GetServerSettings() => table.Answer("Repository v4.0", "GetServerSettings", ("GetServerSettingsResult", Row("ServerSettings",
        ("DefaultWorkspaceLocation", 0), ("DefaultLocalItemExclusionSet", Row("LocalItemExclusionSet", ("Exclusions", Array.Empty<string>()), ("Watermark", Guid.Empty.ToString("D")))),
        ("AllowAsynchronousCheckoutInServerWorkspaces", options.AsynchronousCheckOut), ("MaxAllowedServerPathLength", StandInPaths.LongestServer), ("StableHashString", "e8d9f6a1"))));

    private XElement QueryWorkspaces(XElement asked)
    {
        string? owner = Str(asked, "ownerName");
        string? computer = Str(asked, "computer");
        int permissions = Int(asked, "permissionsFilter");
        return table.Answer("Repository v4.0", "QueryWorkspaces", ("QueryWorkspacesResult", workspaces
            .Where(workspace => (owner is null || IsPerson(owner, workspace.Owner)) && (computer is null || workspace.Computer.Equals(computer, StringComparison.OrdinalIgnoreCase))
                && (Permissions(workspace) & permissions) == permissions)
            .Select(Row)));
    }

    private XElement QueryWorkspace(XElement asked) =>
        table.Answer("Repository v4.0", "QueryWorkspace", ("QueryWorkspaceResult", Row(Workspace(Str(asked, "workspaceName"), Str(asked, "ownerName")))));

    private XElement Row(StandInWorkspace workspace) => Row("Workspace", ("computer", workspace.Computer), ("islocal", workspace.IsLocal), ("name", workspace.Name),
        ("owner", workspace.Owner), ("ownerdisp", Display(workspace.Owner)), ("owneruniq", workspace.Owner), ("permissions", Permissions(workspace)),
        ("Comment", workspace.Comment ?? string.Empty), ("Folders", workspace.Folders.Select(folder => Row("WorkingFolder", ("item", folder.Server),
            ("type", folder.Local is null ? "Cloak" : "Map"), ("depth", folder.IsOneLevel ? 1 : 120), ("local", folder.Local)))),
        ("OwnerAliases", new[] { Display(workspace.Owner) }), ("LastAccessDate", Moment(changesets.Count)), ("Options", workspace.SetsFileTimeToCheckIn ? 1 : 0));

    private int Permissions(StandInWorkspace workspace) => IsPerson(".", workspace.Owner) ? OwnersPermissions : OthersPermissions;

    /// <summary>The workspace a request names, which a client must have right.</summary>
    private StandInWorkspace Workspace(string? name, string? owner) => string.IsNullOrEmpty(name) || string.IsNullOrEmpty(owner)
        ? throw new MalformedException("a workspace named without its name or its owner")
        : workspaces.FirstOrDefault(workspace => workspace.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && IsPerson(owner, workspace.Owner))
            ?? throw new RefusedException("WorkspaceNotFoundException", $"There is no workspace {name};{owner}");

    private StandInWorkspace Workspace(XElement asked) => Workspace(Str(asked, "workspaceName"), Str(asked, "ownerName") ?? Str(asked, "workspaceOwner"));

    /// <summary>The workspace of a request that goes by all that is pending there, each of it pended by a request too: what
    /// becomes of a row a test set (<see cref="StandInChange.Branch"/>) nothing says.</summary>
    private StandInWorkspace Modelled(XElement asked)
    {
        StandInWorkspace workspace = Workspace(asked);
        return workspace.Pends.Find(pend => pend.Told is not null) is { } told
            ? throw new NotModelledException($"{asked.Name.LocalName} in a workspace with a pending {Named(told.Types)}, {told.Target}")
            : workspace;
    }

    /// <summary>The workspace a request may name for its local paths; null where it names none.</summary>
    private StandInWorkspace? WorkspaceIfNamed(XElement asked) =>
        string.IsNullOrEmpty(Str(asked, "workspaceName")) ? null : Workspace(asked);

    /// <summary>Whether a name a request gives is a person's: "." the one signed in, else a unique name or a display one.</summary>
    private bool IsPerson(string named, string person)
    {
        string meant = named == "." ? SignedInUser : named;
        return meant.Equals(person, StringComparison.OrdinalIgnoreCase) || meant.Equals(Display(person), StringComparison.OrdinalIgnoreCase);
    }

    private string Display(string person) => person.Equals(SignedInUser, StringComparison.OrdinalIgnoreCase) ? options.UserDisplay : person;
}

/// <summary>One of a workspace's folders: mapped, or cloaked where it has no local path.</summary>
/// <param name="Local">In the wire's form.</param>
/// <param name="IsOneLevel">Whether only what is directly in it is mapped.</param>
public sealed record StandInFolder(string Server, string? Local, bool IsOneLevel = false);

/// <summary>An item a workspace holds: its number, the version last fetched and where it stands, in the wire's form.</summary>
public sealed record StandInHeld(int ItemId, string ServerPath, int Version, string Local);

/// <summary>A pending change as the server has it.</summary>
/// <param name="ServerPath">Its path with the change done.</param>
/// <param name="Source">Its path checked in; null for one added.</param>
/// <param name="Types">Its kinds as the wire names them, "Edit Lock".</param>
/// <param name="Lock">None, Checkin or CheckOut.</param>
/// <param name="Uploaded">Its content uploaded last; null where none was.</param>
public sealed record StandInPending(int Id, string ServerPath, string? Source, string Types, string Lock, string? Local, int Encoding, int Version, byte[]? Uploaded);

/// <summary>What stands on a workspace's disk as its client left it.</summary>
/// <param name="Path">Where, as this computer writes it.</param>
/// <param name="Bytes">A file's, those of its pending change where it has them; null for a folder.</param>
/// <param name="IsWritable">Whether a file isn't read-only: its content's change is pending, an add's too, or the workspace
/// is a local one (TEE's GetEngine).</param>
public sealed record StandInStanding(string Path, byte[]? Bytes, bool IsWritable);

/// <summary>A conflict not resolved.</summary>
/// <param name="Type">What found it: Get or Checkin.</param>
/// <param name="IsNamespace">Whether two items want one path, not two versions of one.</param>
public sealed record StandInConflict(int Id, string Type, string ServerPath, int TheirVersion, bool IsNamespace);

/// <summary>A workspace of a <see cref="StandInTfvc"/>: what it maps, what it holds, what is pending in it. A test sees and
/// sets here what the client's own requests would.</summary>
public sealed class StandInWorkspace
{
    private readonly StandInTfvc server;

    internal StandInWorkspace(StandInTfvc server, string name, string owner, string computer, IReadOnlyList<StandInFolder> folders)
    {
        this.server = server;
        Name = name;
        Owner = owner;
        Computer = computer;
        Folders = folders;
    }

    public string Name { get; }

    /// <summary>The unique name of its owner.</summary>
    public string Owner { get; }

    public string Computer { get; }

    public IReadOnlyList<StandInFolder> Folders { get; set; }

    public string? Comment { get; set; }

    /// <summary>Whether it is a local workspace, which the server only says of it.</summary>
    public bool IsLocal { get; set; }

    /// <summary>Whether it lists an item it was told to be gone while a change is pending on it. TEE's sources don't say what a
    /// real server does.</summary>
    public bool ListsWhatIsGone { get; set; } = true;

    /// <summary>Whether a file's time is set to its check-in's, for which the client is told every item checked in.</summary>
    public bool SetsFileTimeToCheckIn { get; set; }

    /// <summary>What it holds, by server path.</summary>
    public IReadOnlyList<StandInHeld> Held => server.InState<IReadOnlyList<StandInHeld>>(() =>
        [.. Rows.Values.Select(row => new StandInHeld(row.Item.Id, row.Path, row.Version, row.Local)).OrderBy(held => held.ServerPath, StandInPaths.TopDown)]);

    public IReadOnlyList<StandInPending> Pending => server.InState<IReadOnlyList<StandInPending>>(() => [.. Pends.Select(pend => new StandInPending(
        pend.Id, pend.Target, pend.Source, StandInTfvc.Named(pend.Types), pend.Lock, pend.Local, pend.Encoding, pend.Version, pend.Uploaded?.Bytes))]);

    /// <summary>What stands on its client's disk, folders before what is in them. A file pended without its content, as a
    /// client's own add is, isn't among it: the server doesn't know it.</summary>
    public IReadOnlyList<StandInStanding> Standing => server.InState<IReadOnlyList<StandInStanding>>(() => [.. Seen()
        .Where(seen => seen.Local is not null && (seen.Item.IsFolder || seen.Content is not null))
        .Select(seen => new StandInStanding(StandInPaths.Native(seen.Local!), seen.Content?.Bytes, IsLocal || seen.Pend is { IsEdited: true }))]);

    public IReadOnlyList<StandInConflict> Conflicts => server.InState<IReadOnlyList<StandInConflict>>(() => [.. ConflictRows.Select(conflict =>
        new StandInConflict(conflict.Id, conflict.Type, conflict.Pend.Target, conflict.Theirs.Changeset, conflict.IsNamespace))]);

    internal Dictionary<int, StandInHeldRow> Rows { get; } = [];

    internal List<StandInPend> Pends { get; } = [];

    internal List<StandInConflictRow> ConflictRows { get; } = [];

    /// <summary>The paths of the adds pending, and of those undone.</summary>
    internal HashSet<string> EverAdded { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Holds everything it maps as a changeset left it, or as it is now, as if the client had fetched it.</summary>
    public void Get(int version = int.MaxValue) => Get(StandInPaths.Root, version);

    /// <summary>Holds a file, or a folder with what is in it, as a changeset left it.</summary>
    public void Get(string serverPath, int version = int.MaxValue) => server.InState(() => server.SetHeld(this, serverPath, version));

    /// <summary>Pends changes as its own client would, holding first what they change. Files put one after another cost the
    /// same each, however many; a change of another kind looks through the whole workspace.</summary>
    public void Pend(params StandInChange[] changes) => server.InState(() => server.SetPending(this, changes));

    /// <summary>Locks an item: Checkin or CheckOut, or None to unlock it.</summary>
    public void Lock(string serverPath, string level) => server.InState(() => server.SetLock(this, serverPath, level));

    /// <summary>Drops the conflicts, as if each had been resolved elsewhere.</summary>
    public void ClearConflicts() => server.InState(() =>
    {
        ConflictRows.Clear();
        return true;
    });

    /// <summary>Where a server path stands locally, by the closest folder, as TEE's WorkingFolder has it; null where it isn't
    /// mapped, is cloaked, or another folder is mapped over it.</summary>
    internal string? LocalFor(string path)
    {
        StandInFolder? folder = Closest(path);
        string? local = folder?.Local is null ? null : StandInPaths.Moved(path, folder.Server, folder.Local);
        return local is not null && ServerFor(local).Path is { } back && StandInPaths.Same(back, path) ? local : null;
    }

    /// <summary>The server path of a local one; none where no folder maps it, or where its server path is cloaked.</summary>
    internal (string? Path, bool IsCloaked) ServerFor(string local)
    {
        StandInFolder? folder = Folders.Where(folder => folder.Local is not null && StandInPaths.Under(local, folder.Local)).MaxBy(folder => folder.Local!.Length);
        if (folder is null || folder.IsOneLevel && StandInPaths.Depth(local) > StandInPaths.Depth(folder.Local!) + 1)
        {
            return (null, false);
        }
        string path = StandInPaths.Moved(local, folder.Local!, folder.Server);
        return Closest(path)?.Local is null ? (null, true) : (path, false);
    }

    /// <summary>The path a checked-in one has in this workspace, its pending renames done.</summary>
    internal string TargetOf(string path) => new StandInPendIndex(Pends.Where(pend => pend.IsRenamed)).TargetOf(path);

    /// <summary>Everything in the workspace: what it holds, what its pending changes took away, what is pending beside.</summary>
    internal IReadOnlyList<StandInSeen> Seen()
    {
        StandInPendIndex pending = new(Pends);
        Dictionary<int, StandInSeen> seen = [];
        foreach ((StandInHeldRow row, bool isHeld) in Rows.Values.Select(row => (row, true)).Concat(Pends.SelectMany(pend => pend.Covered).Select(row => (row, false))))
        {
            StandInPend? pend = pending.Of(row.Item);
            string target = pend?.Target ?? pending.TargetOf(row.Path);
            seen.TryAdd(row.Item.Id, new StandInSeen(row.Item, row, isHeld, target, pend, pending.IsDeleted(target)));
        }
        foreach (StandInPend pend in Pends)
        {
            seen.TryAdd(pend.Item.Id, new StandInSeen(pend.Item, null, false, pend.Target, pend, pending.IsDeleted(pend.Target)));
        }
        return [.. seen.Values.OrderBy(one => one.Target, StandInPaths.TopDown)];
    }

    private StandInFolder? Closest(string path) => Folders.Where(folder => StandInPaths.Under(path, folder.Server)).MaxBy(folder => folder.Server.Length);
}

/// <summary>A row of the versions a workspace holds.</summary>
internal sealed record StandInHeldRow(StandInItem Item, int Version, string Local)
{
    public StandInRevision Revision => Item.At(Version)!;

    /// <summary>Its server path as that version had it.</summary>
    public string Path => Revision.Path;
}

/// <summary>An item as a workspace has it.</summary>
/// <param name="Row">The version it holds, or held as a pending change took it away; null for one added.</param>
/// <param name="IsHeld">Whether it is there still.</param>
/// <param name="Target">Its path with every pending change done.</param>
/// <param name="IsDeleted">Whether it is deleted, by itself or with a folder.</param>
internal sealed record StandInSeen(StandInItem Item, StandInHeldRow? Row, bool IsHeld, string Target, StandInPend? Pend, bool IsDeleted)
{
    /// <summary>Where it stands on the client's disk; null where it doesn't.</summary>
    public string? Local => IsHeld ? Row!.Local : Pend is { IsAdded: true } ? Pend.Local : null;

    public string? Source => Row?.Path;

    /// <summary>A file's content on the disk; null for a folder, and where the server doesn't know it.</summary>
    public StandInContent? Content => Pend is null ? Row!.Revision.Content : Pend.Uploaded ?? Pend.Original;
}

/// <summary>A pending change as the server keeps it.</summary>
internal sealed class StandInPend(int id, StandInItem item, string target, string? source, int version)
{
    public int Id => id;

    public StandInItem Item => item;

    public string? Source => source;

    /// <summary>The version it was made of.</summary>
    public int Version { get; set; } = version;

    public string Target { get; set; } = target;

    public string? Local { get; set; }

    public int Types { get; set; }

    public string Lock { get; set; } = "None";

    public int Encoding { get; set; }

    public StandInContent? Uploaded { get; set; }

    public DateTimeOffset Date { get; init; }

    /// <summary>What a deletion took away, or a rename out of the workspace's folders, which undoing it brings back.</summary>
    public List<StandInHeldRow> Covered { get; } = [];

    /// <summary>What a test said of a change no request pends; null for any other.</summary>
    public StandInTold? Told { get; set; }

    public bool IsAdded => source is null;

    public bool IsEdited => (Types & 2) != 0;

    public bool IsRenamed => source is not null && (Types & 8) != 0;

    public bool IsDeleted => (Types & 16) != 0;

    /// <summary>The item as the change was made of it; null for one added.</summary>
    public StandInRevision? Base => source is null ? null : item.At(Version);

    /// <summary>The content the change was made of, another file's for a branch; null for an add's and a folder's.</summary>
    public StandInContent? Original => Told?.Content ?? Base?.Content;
}

/// <summary>What a pending change's row says that a test set.</summary>
/// <param name="From">What a branch is of, checked in at <paramref name="FromVersion"/>.</param>
/// <param name="DeletionId">The deletion an undelete ends.</param>
/// <param name="Content">The content it brings to where there was none.</param>
internal sealed record StandInTold(string? From = null, int FromVersion = 0, int DeletionId = 0, StandInContent? Content = null);

/// <summary>Pending changes found by item and by path, as they are when this is made: a workspace of thousands is looked
/// through once for them, not once for each of its items.</summary>
internal sealed class StandInPendIndex
{
    private readonly Dictionary<StandInItem, StandInPend> items = [];
    private readonly Dictionary<string, StandInPend> renamed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> deleted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> folders = new(StringComparer.OrdinalIgnoreCase);

    public StandInPendIndex(IEnumerable<StandInPend> pends)
    {
        foreach (StandInPend pend in pends)
        {
            items.TryAdd(pend.Item, pend);
            if (pend.IsRenamed)
            {
                renamed.TryAdd(pend.Source!, pend);
            }
            if (pend.IsDeleted)
            {
                deleted.Add(pend.Target);
            }
            if (pend.Item.IsFolder)
            {
                folders[pend.Target] = folders.GetValueOrDefault(pend.Target) | pend.Types;
            }
        }
    }

    public StandInPend? Of(StandInItem item) => items.GetValueOrDefault(item);

    /// <summary>The path a checked-in one has, the pending renames done: by the closest folder's, or its own.</summary>
    public string TargetOf(string path)
    {
        StandInPend? moved = renamed.Count == 0 ? null : StandInPaths.Upward(path).Select(folder => renamed.GetValueOrDefault(folder)).FirstOrDefault(pend => pend is not null);
        return moved is null ? path : StandInPaths.Moved(path, moved.Source!, moved.Target);
    }

    /// <summary>Whether a path is pending its deletion, by itself or with a folder it is in.</summary>
    public bool IsDeleted(string target) => deleted.Count > 0 && StandInPaths.Upward(target).Any(deleted.Contains);

    /// <summary>The kinds pending on the folders a path is in.</summary>
    public int Around(string target) => folders.Count == 0 ? 0 : StandInPaths.Upward(target).Skip(1).Aggregate(0, (sum, folder) => sum | folders.GetValueOrDefault(folder));
}

/// <summary>A conflict as the server keeps it.</summary>
internal sealed record StandInConflictRow(int Id, string Type, StandInPend Pend, StandInItem TheirItem, StandInRevision Theirs, bool IsNamespace);

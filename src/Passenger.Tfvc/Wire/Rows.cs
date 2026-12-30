namespace Passenger.Tfvc;

/// <summary>A workspace, as its server keeps it.</summary>
public sealed class WorkspaceInfo
{
    public string Name { get; private set; } = string.Empty;

    /// <summary>Its owner as requests name them.</summary>
    public string Owner { get; private set; } = string.Empty;

    /// <summary>Its owner's name as a person reads it.</summary>
    public string OwnerShown { get; private set; } = string.Empty;

    public string Computer { get; private set; } = string.Empty;

    public string Comment { get; private set; } = string.Empty;

    /// <summary>Whether this machine keeps what it has (a local workspace), rather than the server.</summary>
    public bool Local { get; private set; }

    /// <summary>What the person asking may do with it: read 1, use 2, check in 4, administer 8.</summary>
    public int Permissions { get; private set; }

    /// <summary>1 where files are to have the moment they were checked in, as this machine's workspace asked.</summary>
    public int Options { get; private set; }

    public DateTimeOffset LastUsed { get; private set; }

    public IReadOnlyList<WorkingFolder> Folders { get; private set; } = [];

    internal static async ValueTask<WorkspaceInfo> ReadAsync(SoapReader soap)
    {
        WorkspaceInfo row = new();
        SoapReader.Place here = soap.Here();
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "name":
                    row.Name = soap.Text;
                    break;
                case "owner":
                    row.Owner = soap.Text;
                    break;
                case "ownerdisp":
                    row.OwnerShown = soap.Text;
                    break;
                case "computer":
                    row.Computer = soap.Text;
                    break;
                case "islocal":
                    row.Local = soap.Flag();
                    break;
                case "permissions":
                    row.Permissions = soap.Number();
                    break;
            }
        }
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            switch (soap.Name)
            {
                case "Comment":
                    row.Comment = await soap.TextAsync().ConfigureAwait(false);
                    break;
                case "Options":
                    row.Options = await soap.NumberAsync().ConfigureAwait(false);
                    break;
                case "LastAccessDate":
                    row.LastUsed = soap.Moment(await soap.TextAsync().ConfigureAwait(false));
                    break;
                case "Folders":
                    row.Folders = await soap.ListAsync("WorkingFolder", WorkingFolder.Read).ConfigureAwait(false);
                    break;
            }
        }
        return row;
    }
}

/// <summary>A server's folder a workspace maps to one on this machine, or keeps off it.</summary>
public sealed record WorkingFolder(string ServerItem, string? Local, WorkingFolderType Type, RecursionType Depth)
{
    /// <summary>The depths a mapping has: only the folder's own files, or everything below it.</summary>
    private const int OneLevel = 1;
    private const int Full = 120;

    internal static WorkingFolder Read(SoapReader soap)
    {
        (string server, string? local, WorkingFolderType type, RecursionType depth) = (string.Empty, null, WorkingFolderType.Map, RecursionType.Full);
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "item":
                    server = soap.Text;
                    break;
                case "local":
                    local = soap.Local();
                    break;
                case "type":
                    type = soap.Named<WorkingFolderType>();
                    break;
                case "depth":
                    depth = soap.Number() switch
                    {
                        OneLevel => RecursionType.OneLevel,
                        Full => RecursionType.Full,
                        _ => throw soap.Unexpected(soap.Text),
                    };
                    break;
            }
        }
        return new WorkingFolder(server, local, type, depth);
    }
}

/// <summary>An item at a version, and where a workspace's own state was asked, what it holds of it.</summary>
public sealed class VersionedItem
{
    public string ServerItem { get; private set; } = string.Empty;

    public ItemType Type { get; private set; }

    public int ItemId { get; private set; }

    /// <summary>The changeset that made this version.</summary>
    public int Changeset { get; private set; }

    public DateTimeOffset Date { get; private set; }

    public int DeletionId { get; private set; }

    /// <summary>A code page, or one of <see cref="FileEncodings"/>.</summary>
    public int Encoding { get; private set; } = FileEncodings.Unchanged;

    public long Length { get; private set; }

    public Md5? Hash { get; private set; }

    /// <summary>What <see cref="TfvcServer.DownloadAsync"/> brings it by, where that was asked for.</summary>
    public string? Download { get; private set; }

    /// <summary>Where the workspace has it on this machine, null where it doesn't.</summary>
    public string? Local { get; private set; }

    /// <summary>The change the workspace has pending on it.</summary>
    public ChangeKinds Change { get; private set; }

    /// <summary>What it is on the server while the workspace has renamed it.</summary>
    public string? CommittedServerItem { get; private set; }

    internal static VersionedItem Read(SoapReader soap)
    {
        VersionedItem row = new();
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "item":
                    row.ServerItem = soap.Text;
                    break;
                case "type":
                    row.Type = soap.Named<ItemType>();
                    break;
                case "itemid":
                    row.ItemId = soap.Number();
                    break;
                case "cs":
                    row.Changeset = soap.Number();
                    break;
                case "date":
                    row.Date = soap.Moment();
                    break;
                case "did":
                    row.DeletionId = soap.Number();
                    break;
                case "enc":
                    row.Encoding = soap.Number();
                    break;
                case "len":
                    row.Length = soap.Long();
                    break;
                case "hash":
                    row.Hash = soap.Hash();
                    break;
                case "durl":
                    row.Download = soap.Text;
                    break;
                case "li":
                    row.Local = soap.Local();
                    break;
                case "ct":
                    row.Change = soap.Bits();
                    break;
                case "csi":
                    row.CommittedServerItem = soap.Text;
                    break;
            }
        }
        return row;
    }
}

/// <summary>An item against a workspace: what it has, what is newest, and what is pending on it there and elsewhere.</summary>
public sealed class ExtendedItem
{
    /// <summary>The changeset the workspace has, 0 for none.</summary>
    public int LocalVersion { get; private set; }

    public int NewestVersion { get; private set; }

    public int DeletionId { get; private set; }

    public ItemType Type { get; private set; }

    public int Encoding { get; private set; } = FileEncodings.Folder;

    public int ItemId { get; private set; }

    public string? Local { get; private set; }

    /// <summary>Its path in the workspace, as a pending rename has it.</summary>
    public string? TargetServerItem { get; private set; }

    /// <summary>Its path on the server.</summary>
    public string? SourceServerItem { get; private set; }

    public ChangeKinds Change { get; private set; }

    /// <summary>Whether another workspace has a change pending on it.</summary>
    public bool ChangedElsewhere { get; private set; }

    public LockLevel Lock { get; private set; }

    public string? LockOwner { get; private set; }

    /// <summary>The lock's owner as a person reads them.</summary>
    public string? LockOwnerShown { get; private set; }

    public DateTimeOffset Date { get; private set; }

    internal static ExtendedItem Read(SoapReader soap)
    {
        ExtendedItem row = new();
        ChangeKinds byName = ChangeKinds.None;
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "lver":
                    row.LocalVersion = soap.Number();
                    break;
                case "latest":
                    row.NewestVersion = soap.Number();
                    break;
                case "did":
                    row.DeletionId = soap.Number();
                    break;
                case "type":
                    row.Type = soap.Named<ItemType>();
                    break;
                case "enc":
                    row.Encoding = soap.Number();
                    break;
                case "itemid":
                    row.ItemId = soap.Number();
                    break;
                case "local":
                    row.Local = soap.Local();
                    break;
                case "titem":
                    row.TargetServerItem = soap.Text;
                    break;
                case "sitem":
                    row.SourceServerItem = soap.Text;
                    break;
                case "chg":
                    byName = soap.Kinds();
                    break;
                case "chgEx":
                    row.Change = soap.Bits();
                    break;
                case "ochg":
                    row.ChangedElsewhere = soap.Flag();
                    break;
                case "lock":
                    row.Lock = soap.Named<LockLevel>();
                    break;
                case "lowner":
                    row.LockOwner = soap.Text;
                    break;
                case "lownerdisp":
                    row.LockOwnerShown = soap.Text;
                    break;
                case "date":
                    row.Date = soap.Moment();
                    break;
            }
        }
        row.Change = row.Change == ChangeKinds.None ? byName : row.Change;
        return row;
    }
}

/// <summary>What a workspace is to do on this machine for a Get, a pended change or an undo: bring a version, move, delete.</summary>
public sealed class GetOperation
{
    /// <summary>What a server writes for a path that is the target's own.</summary>
    private const string Same = "/";

    public ItemType Type { get; private set; }

    public int ItemId { get; private set; }

    /// <summary>Where the workspace has it now, null where it doesn't.</summary>
    public string? SourceLocal { get; private set; }

    /// <summary>Where it is to be, null where it is to go.</summary>
    public string? TargetLocal { get; private set; }

    public string TargetServerItem { get; private set; } = string.Empty;

    public string? SourceServerItem { get; private set; }

    /// <summary>The version to bring, 0 for none.</summary>
    public int ServerVersion { get; private set; }

    /// <summary>The version an undo goes back to, where it isn't what the workspace has.</summary>
    public int RevertToVersion { get; private set; } = -2;

    /// <summary>The version the workspace has, 0 for none.</summary>
    public int LocalVersion { get; private set; }

    public int DeletionId { get; private set; }

    public ChangeKinds Change { get; private set; }

    public LockLevel Lock { get; private set; }

    /// <summary>Whether what the workspace gets is the newest there is.</summary>
    public bool Newest { get; private set; } = true;

    public int PendingChangeId { get; private set; }

    /// <summary>Whether the version meets a change pending there, so nothing is brought until that is settled.</summary>
    public bool Conflict { get; private set; }

    public ChangeKinds ConflictingChange { get; private set; }

    public int ConflictingItemId { get; private set; }

    /// <summary>What <see cref="TfvcServer.DownloadAsync"/> brings the version by, null where nothing is to be brought;
    /// content destroyed at the server has one too, which that refuses.</summary>
    public string? Download { get; private set; }

    public int Encoding { get; private set; } = FileEncodings.Unchanged;

    /// <summary>When the version was checked in, for a workspace whose files have that moment.</summary>
    public DateTimeOffset VersionDate { get; private set; }

    public Md5? Hash { get; private set; }

    internal static async ValueTask<GetOperation> ReadAsync(SoapReader soap)
    {
        GetOperation row = new();
        SoapReader.Place here = soap.Here();
        (ChangeKinds byName, ChangeKinds conflictByName) = (ChangeKinds.None, ChangeKinds.None);
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "type":
                    row.Type = soap.Named<ItemType>();
                    break;
                case "itemid":
                    row.ItemId = soap.Number();
                    break;
                case "slocal":
                    row.SourceLocal = soap.Local();
                    break;
                case "tlocal":
                    row.TargetLocal = soap.Local();
                    break;
                case "titem":
                    row.TargetServerItem = soap.Text;
                    break;
                case "sitem":
                    row.SourceServerItem = soap.Text;
                    break;
                case "sver":
                    row.ServerVersion = soap.Number();
                    break;
                case "vrevto":
                    row.RevertToVersion = soap.Number();
                    break;
                case "lver":
                    row.LocalVersion = soap.Number();
                    break;
                case "did":
                    row.DeletionId = soap.Number();
                    break;
                case "chg":
                    byName = soap.Kinds();
                    break;
                case "chgEx":
                    row.Change = soap.Bits();
                    break;
                case "lock":
                    row.Lock = soap.Named<LockLevel>();
                    break;
                case "il":
                    row.Newest = soap.Flag();
                    break;
                case "pcid":
                    row.PendingChangeId = soap.Number();
                    break;
                case "cnflct":
                    row.Conflict = soap.Flag();
                    break;
                case "cnflctchg":
                    conflictByName = soap.Kinds();
                    break;
                case "cnflctchgEx":
                    row.ConflictingChange = soap.Bits();
                    break;
                case "cnflctitemid":
                    row.ConflictingItemId = soap.Number();
                    break;
                case "durl":
                    row.Download = soap.Text;
                    break;
                case "enc":
                    row.Encoding = soap.Number();
                    break;
                case "vsd":
                    row.VersionDate = soap.Moment();
                    break;
            }
        }
        row.Change = row.Change == ChangeKinds.None ? byName : row.Change;
        row.ConflictingChange = row.ConflictingChange == ChangeKinds.None ? conflictByName : row.ConflictingChange;
        row.SourceServerItem = row.SourceServerItem == Same ? row.TargetServerItem : row.SourceServerItem;
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "HashValue")
            {
                row.Hash = await soap.HashAsync().ConfigureAwait(false);
            }
        }
        return row;
    }
}

/// <summary>Who else works on an item a change was made to: what is pending there, whose it is and in which workspace;
/// <see cref="ServerItem"/> is the item above or below the changed one it is pending on, where it isn't that one.</summary>
public sealed record ItemWarning(WarningType Type, ChangeKinds Change, string User, string UserShown, string Workspace, string? ServerItem);

/// <summary>What a server says of one item of a request, in its own words, where it did the rest: that it passed the item
/// over, or, by <see cref="Severity"/> and <see cref="Warnings"/>, that it did as asked and somebody is to know more.</summary>
public sealed class ItemFailure
{
    /// <summary>The refusal's name, which tells one from another whatever language its words are in.</summary>
    public string Code { get; private set; } = string.Empty;

    public string Message { get; private set; } = string.Empty;

    public SeverityType Severity { get; private set; }

    public RequestType Request { get; private set; }

    public string? ServerItem { get; private set; }

    public string? Local { get; private set; }

    public int ItemId { get; private set; }

    public IReadOnlyList<ItemWarning> Warnings { get; private set; } = [];

    internal static async ValueTask<ItemFailure> ReadAsync(SoapReader soap)
    {
        ItemFailure row = new();
        SoapReader.Place here = soap.Here();
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "code":
                    row.Code = soap.Text;
                    break;
                case "sev":
                    row.Severity = soap.Named<SeverityType>();
                    break;
                case "req":
                    row.Request = soap.Named<RequestType>();
                    break;
                case "item":
                    row.ServerItem = soap.Text;
                    break;
                case "local":
                    row.Local = soap.Local();
                    break;
                case "itemid":
                    row.ItemId = soap.Number();
                    break;
            }
        }
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "Message")
            {
                row.Message = await soap.TextAsync().ConfigureAwait(false);
            }
            else if (soap.Name == "Warnings")
            {
                row.Warnings = await soap.ListAsync("Warning", Warned).ConfigureAwait(false);
            }
        }
        return row;
    }

    /// <summary>A warning; a server leaves out its kind where it is the usual one, a change pending on the item itself.</summary>
    private static ItemWarning Warned(SoapReader soap)
    {
        ItemWarning row = new(WarningType.ResourcePendingChangeWarning, ChangeKinds.None, string.Empty, string.Empty, string.Empty, null);
        ChangeKinds named = ChangeKinds.None;
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "wrn":
                    row = row with { Type = soap.Named<WarningType>() };
                    break;
                case "chg":
                    named = soap.Kinds();
                    break;
                case "chgEx":
                    row = row with { Change = soap.Bits() };
                    break;
                case "user":
                    row = row with { User = soap.Text };
                    break;
                case "userdisp":
                    row = row with { UserShown = soap.Text };
                    break;
                case "ws":
                    row = row with { Workspace = soap.Text };
                    break;
                case "cpp":
                    row = row with { ServerItem = soap.Text };
                    break;
            }
        }
        return row.Change == ChangeKinds.None ? row with { Change = named } : row;
    }
}

/// <summary>What holds pending changes: a workspace, or a shelveset.</summary>
public sealed record PendingSet(string Name, string Owner, string OwnerShown, string Computer, PendingSetType Type)
{
    internal static PendingSet Read(SoapReader soap)
    {
        (string name, string owner, string shown, string computer, PendingSetType type) = (string.Empty, string.Empty, string.Empty, string.Empty, PendingSetType.Workspace);
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "name":
                    name = soap.Text;
                    break;
                case "owner":
                    owner = soap.Text;
                    break;
                case "ownerdisp":
                    shown = soap.Text;
                    break;
                case "computer":
                    computer = soap.Text;
                    break;
                case "type":
                    type = soap.Named<PendingSetType>();
                    break;
            }
        }
        return new PendingSet(name, owner, shown, computer, type);
    }
}

/// <summary>A change pending on an item.</summary>
public sealed class PendingChange
{
    public int Id { get; private set; }

    public ChangeKinds Change { get; private set; }

    public DateTimeOffset Date { get; private set; }

    public ItemType Type { get; private set; }

    public string ServerItem { get; private set; } = string.Empty;

    /// <summary>Where a rename or a branch brings it from.</summary>
    public string? SourceServerItem { get; private set; }

    public string? Local { get; private set; }

    public string? SourceLocal { get; private set; }

    public int ItemId { get; private set; }

    /// <summary>The version the change is made on.</summary>
    public int Version { get; private set; }

    public int DeletionId { get; private set; }

    public int Encoding { get; private set; } = FileEncodings.Unchanged;

    public LockLevel Lock { get; private set; }

    /// <summary>The version's own content, before the change.</summary>
    public Md5? Hash { get; private set; }

    public long Length { get; private set; } = -1;

    /// <summary>The changed content the server was sent.</summary>
    public Md5? UploadedHash { get; private set; }

    public string? Download { get; private set; }

    public string? ShelvedDownload { get; private set; }

    internal static PendingChange Read(SoapReader soap)
    {
        PendingChange row = new();
        ChangeKinds byName = ChangeKinds.None;
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "pcid":
                    row.Id = soap.Number();
                    break;
                case "chg":
                    byName = soap.Kinds();
                    break;
                case "chgEx":
                    row.Change = soap.Bits();
                    break;
                case "date":
                    row.Date = soap.Moment();
                    break;
                case "type":
                    row.Type = soap.Named<ItemType>();
                    break;
                case "item":
                    row.ServerItem = soap.Text;
                    break;
                case "srcitem":
                    row.SourceServerItem = soap.Text;
                    break;
                case "local":
                    row.Local = soap.Local();
                    break;
                case "srclocal":
                    row.SourceLocal = soap.Local();
                    break;
                case "itemid":
                    row.ItemId = soap.Number();
                    break;
                case "ver":
                    row.Version = soap.Number();
                    break;
                case "did":
                    row.DeletionId = soap.Number();
                    break;
                case "enc":
                    row.Encoding = soap.Number();
                    break;
                case "lock":
                    row.Lock = soap.Named<LockLevel>();
                    break;
                case "hash":
                    row.Hash = soap.Hash();
                    break;
                case "len":
                    row.Length = soap.Long();
                    break;
                case "uhash":
                    row.UploadedHash = soap.Hash();
                    break;
                case "durl":
                    row.Download = soap.Text;
                    break;
                case "shelvedurl":
                    row.ShelvedDownload = soap.Text;
                    break;
            }
        }
        row.Change = row.Change == ChangeKinds.None ? byName : row.Change;
        return row;
    }
}

/// <summary>A change a changeset made.</summary>
public sealed record ChangesetChange(ChangeKinds Kinds, VersionedItem Item)
{
    internal static async ValueTask<ChangesetChange> ReadAsync(SoapReader soap)
    {
        SoapReader.Place here = soap.Here();
        (ChangeKinds byName, ChangeKinds kinds) = (ChangeKinds.None, ChangeKinds.None);
        while (soap.NextAttribute())
        {
            if (soap.Name == "type")
            {
                byName = soap.Kinds();
            }
            else if (soap.Name == "typeEx")
            {
                kinds = soap.Bits();
            }
        }
        VersionedItem? item = null;
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "Item")
            {
                item = VersionedItem.Read(soap);
            }
        }
        return new ChangesetChange(kinds == ChangeKinds.None ? byName : kinds, item ?? throw SoapReader.Without("Item"));
    }
}

/// <summary>A changeset.</summary>
public sealed class ChangesetInfo
{
    public int Number { get; private set; }

    /// <summary>Whose it is, as requests name them and as a person reads them.</summary>
    public string Owner { get; private set; } = string.Empty;

    public string OwnerShown { get; private set; } = string.Empty;

    /// <summary>Who checked it in, where that was somebody else (a gated build).</summary>
    public string Committer { get; private set; } = string.Empty;

    public string CommitterShown { get; private set; } = string.Empty;

    public DateTimeOffset Date { get; private set; }

    public string Comment { get; private set; } = string.Empty;

    /// <summary>Its notes (Code Reviewer), by name.</summary>
    public IReadOnlyList<(string Name, string Value)> Notes { get; private set; } = [];

    /// <summary>Its changes, where they were asked for.</summary>
    public IReadOnlyList<ChangesetChange> Changes { get; private set; } = [];

    internal static async ValueTask<ChangesetInfo> ReadAsync(SoapReader soap)
    {
        ChangesetInfo row = new();
        SoapReader.Place here = soap.Here();
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "cset":
                    row.Number = soap.Number();
                    break;
                case "owner":
                    row.Owner = soap.Text;
                    break;
                case "ownerdisp":
                    row.OwnerShown = soap.Text;
                    break;
                case "cmtr":
                    row.Committer = soap.Text;
                    break;
                case "cmtrdisp":
                    row.CommitterShown = soap.Text;
                    break;
                case "date":
                    row.Date = soap.Moment();
                    break;
            }
        }
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            switch (soap.Name)
            {
                case "Comment":
                    row.Comment = await soap.TextAsync().ConfigureAwait(false);
                    break;
                case "CheckinNote":
                    SoapReader.Place note = soap.Here();
                    while (await soap.ChildAsync(note).ConfigureAwait(false))
                    {
                        row.Notes = soap.Name == "Values" ? await soap.ListAsync("CheckinNoteFieldValue", Note).ConfigureAwait(false) : row.Notes;
                    }
                    break;
                case "Changes":
                    row.Changes = await soap.ListAsync("Change", ChangesetChange.ReadAsync).ConfigureAwait(false);
                    break;
            }
        }
        return row;
    }

    private static (string Name, string Value) Note(SoapReader soap)
    {
        (string name, string value) = (string.Empty, string.Empty);
        while (soap.NextAttribute())
        {
            (name, value) = soap.Name switch
            {
                "name" => (soap.Text, value),
                "val" => (name, soap.Text),
                _ => (name, value),
            };
        }
        return (name, value);
    }
}

/// <summary>A change of a workspace a server can't take together with a version, until it is settled.</summary>
public sealed class ConflictInfo
{
    public int Id { get; private set; }

    public ConflictType Type { get; private set; }

    public int PendingChangeId { get; private set; }

    public int Reason { get; private set; }

    /// <summary>The workspace's own: what is pending, where, and on which version.</summary>
    public ChangeKinds YourChange { get; private set; }

    public string? YourServerItem { get; private set; }

    /// <summary>Where the item came from, where the change is of its name.</summary>
    public string? YourSourceItem { get; private set; }

    public ItemType YourType { get; private set; }

    public int YourEncoding { get; private set; } = FileEncodings.Unchanged;

    public int YourVersion { get; private set; }

    /// <summary>What both came from.</summary>
    public string? BaseServerItem { get; private set; }

    public int BaseVersion { get; private set; }

    public string? BaseDownload { get; private set; }

    public Md5? BaseHash { get; private set; }

    public int BaseEncoding { get; private set; } = FileEncodings.Unchanged;

    /// <summary>What was done on the server since what both came from.</summary>
    public ChangeKinds BaseChange { get; private set; }

    /// <summary>The server's: what its version is.</summary>
    public ChangeKinds TheirChange { get; private set; }

    public string? TheirServerItem { get; private set; }

    public int TheirVersion { get; private set; }

    public string? TheirDownload { get; private set; }

    public Md5? TheirHash { get; private set; }

    public int TheirEncoding { get; private set; } = FileEncodings.Unchanged;

    /// <summary>Whether the two meet over a name, not over what the item holds.</summary>
    public bool OverName { get; private set; }

    /// <summary>What the server says of settling it, as a merge of the contents it does not take.</summary>
    public ConflictOptions Options { get; private set; }

    public string? SourceLocal { get; private set; }

    public string? TargetLocal { get; private set; }

    public Resolution Resolution { get; private set; }

    public bool Resolved { get; private set; }

    internal static ConflictInfo Read(SoapReader soap)
    {
        ConflictInfo row = new();
        (ChangeKinds yours, ChangeKinds since) = (ChangeKinds.None, ChangeKinds.None);
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "cid":
                    row.Id = soap.Number();
                    break;
                case "ctype":
                    row.Type = soap.Named<ConflictType>();
                    break;
                case "pcid":
                    row.PendingChangeId = soap.Number();
                    break;
                case "reason":
                    row.Reason = soap.Number();
                    break;
                case "ychg":
                    yours = soap.Kinds();
                    break;
                case "ychgEx":
                    row.YourChange = soap.Bits();
                    break;
                case "ysitem":
                    row.YourServerItem = soap.Text;
                    break;
                case "ysitemsrc":
                    row.YourSourceItem = soap.Text;
                    break;
                case "ytype":
                    row.YourType = soap.Named<ItemType>();
                    break;
                case "yenc":
                    row.YourEncoding = soap.Number();
                    break;
                case "yver":
                    row.YourVersion = soap.Number();
                    break;
                case "bsitem":
                    row.BaseServerItem = soap.Text;
                    break;
                case "bver":
                    row.BaseVersion = soap.Number();
                    break;
                case "bdurl":
                    row.BaseDownload = soap.Text;
                    break;
                case "bhash":
                    row.BaseHash = soap.Hash();
                    break;
                case "benc":
                    row.BaseEncoding = soap.Number();
                    break;
                case "bchg":
                    since = soap.Kinds();
                    break;
                case "bchgEx":
                    row.BaseChange = soap.Bits();
                    break;
                case "tctyp":
                    row.TheirChange = soap.Bits();
                    break;
                case "tsitem":
                    row.TheirServerItem = soap.Text;
                    break;
                case "tver":
                    row.TheirVersion = soap.Number();
                    break;
                case "tdurl":
                    row.TheirDownload = soap.Text;
                    break;
                case "thash":
                    row.TheirHash = soap.Hash();
                    break;
                case "tenc":
                    row.TheirEncoding = soap.Number();
                    break;
                case "isnamecflict":
                    row.OverName = soap.Flag();
                    break;
                case "copt":
                    row.Options = (ConflictOptions)soap.Number();
                    break;
                case "srclitem":
                    row.SourceLocal = soap.Local();
                    break;
                case "tgtlitem":
                    row.TargetLocal = soap.Local();
                    break;
                case "res":
                    row.Resolution = soap.Named<Resolution>();
                    break;
                case "isresolved":
                    row.Resolved = soap.Flag();
                    break;
            }
        }
        row.YourChange = row.YourChange == ChangeKinds.None ? yours : row.YourChange;
        row.BaseChange = row.BaseChange == ChangeKinds.None ? since : row.BaseChange;
        return row;
    }
}

/// <summary>What became of changes pended or undone, once they were: the items passed over, or done with a warning, and whether
/// the workspace's own folders changed with them, so that it is to be asked for again.</summary>
public sealed record PendResult(IReadOnlyList<ItemFailure> Failures, bool FoldersChanged);

/// <summary>What a check-in made: its changeset, null where nothing was checked in, as it was refused or all of it changed
/// nothing and was undone, and what the workspace is to do on this machine for it.</summary>
public sealed record CheckinResult(int? Changeset, DateTimeOffset Date, IReadOnlyList<string> Undone, IReadOnlyList<GetOperation> Updates);

/// <summary>How a server has its workspaces.</summary>
public sealed record ServerSettings(bool LocalWorkspacesByDefault, int LongestServerPath, bool AsynchronousCheckOut, IReadOnlyList<string> Exclusions);

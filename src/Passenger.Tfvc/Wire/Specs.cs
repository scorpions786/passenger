namespace Passenger.Tfvc;

/// <summary>What a request names: a server's path (<c>$/Project/a.cs</c>) or one on this machine, how far below it, and
/// which of the items deleted there, by its deletion's number.</summary>
public sealed record ItemSpec(string Item, RecursionType Recursion = RecursionType.None, int DeletionId = 0);

/// <summary>Which version a request asks for.</summary>
public abstract record VersionSpec
{
    private VersionSpec()
    {
    }

    public static VersionSpec Newest { get; } = new Latest();

    public sealed record Latest : VersionSpec;

    public sealed record Changeset(int Number) : VersionSpec;

    public sealed record Date(DateTimeOffset Moment) : VersionSpec;

    public sealed record Label(string Name, string? Scope) : VersionSpec;

    /// <summary>What a workspace holds.</summary>
    public sealed record Workspace(string Name, string Owner) : VersionSpec;
}

/// <summary>What a Get asks for: of an item, or of everything the workspace maps where that is null, at a version.</summary>
public sealed record GetRequest(ItemSpec? Item, VersionSpec Version);

/// <summary>A change to pend.</summary>
public sealed record ChangeRequest(RequestType Request, ItemSpec Item)
{
    public ItemType Type { get; init; } = ItemType.Any;

    /// <summary>Where a rename or a branch puts the item.</summary>
    public string? Target { get; init; }

    public ItemType TargetType { get; init; } = ItemType.Any;

    public int DeletionId { get; init; }

    /// <summary>A code page, or one of <see cref="FileEncodings"/>.</summary>
    public int Encoding { get; init; } = FileEncodings.Unchanged;

    public LockLevel Lock { get; init; } = LockLevel.Unchanged;

    public VersionSpec? Version { get; init; }
}

/// <summary>What a workspace now has of an item, told to the server after a Get, a move or a delete on this machine:
/// <see cref="Local"/> is null where nothing is left there.</summary>
public sealed record LocalVersionUpdate(string ServerItem, int ItemId, string? Local, int Version);

/// <summary>What a check-in says of itself beside its files.</summary>
public sealed record CheckinInfo(string Owner, string Comment)
{
    /// <summary>The notes a project asks for (Code Reviewer), by name.</summary>
    public IReadOnlyList<(string Name, string Value)> Notes { get; init; } = [];

    /// <summary>The work items told of it.</summary>
    public IReadOnlyList<(int Id, CheckinWorkItemAction Action)> WorkItems { get; init; } = [];

    /// <summary>Why the policies it failed are passed over, with each one's name and what it said; null where none is.</summary>
    public (string Comment, IReadOnlyList<(string Policy, string Said)> Failures)? PolicyOverride { get; init; }

    public CheckinFlags Flags { get; init; } = CheckinFlags.ValidateCheckinOwner;
}

using System.Collections.Immutable;

namespace Passenger.Tfvc;

/// <summary>An item at a version, where a workspace has it or is to have it.</summary>
/// <param name="Item">Its path at the server at that version, a rename still pending not counted.</param>
public sealed record LandingPlace(string Item, string Local, int Version);

/// <summary>What is to become of one item of a workspace on this machine: brought, replaced, moved or taken away, and the
/// server told of it. Its two places may be one.</summary>
/// <param name="From">Where the workspace has it; null where it doesn't yet.</param>
/// <param name="To">Where it is to have it; null where it is to go.</param>
public sealed record Landing(int ItemId, ItemType Type, LandingPlace? From, LandingPlace? To)
{
    /// <summary>What the file at <see cref="From"/> holds, or held as the person agreed to lose it: where it holds anything
    /// else, nothing is done.</summary>
    public Md5? Stands { get; init; }

    /// <summary>Whether the server has those bytes, so that they needn't be kept.</summary>
    public bool StandsIsServers { get; init; } = true;

    /// <summary>What the file at <see cref="To"/> is to hold; null where the server didn't say.</summary>
    public Md5? Brings { get; init; }

    /// <summary>Whether nothing is brought, the file going along as it is.</summary>
    public bool Carries { get; init; }

    public bool ReadOnly { get; init; }

    /// <summary>Whether the file may be run; null where the server doesn't say.</summary>
    public bool? Executable { get; init; }

    /// <summary>The moment the file is to have; null for now, or the one it has where it <see cref="Carries"/>.</summary>
    public DateTimeOffset? Written { get; init; }

    /// <summary>The changes known to be pending on it: with another, somebody checked it out meanwhile.</summary>
    public ChangeKinds Change { get; init; }
}

/// <summary>Writes what a file is to hold, and answers what that is by its hash. The stream can go back and be cut.</summary>
public delegate Task<Md5> ContentWriter(Landing landing, Stream into, CancellationToken cancel);

/// <summary>A file put in its place, or taken from it.</summary>
/// <param name="Was">Where what it held before can be read until the host answers; null where there was none.</param>
public sealed record LandedFile(string Path, bool IsThere, string? Was);

/// <summary>What the host is asked and told as files are landed, on any thread.</summary>
public sealed record LandingSeams
{
    /// <summary>Which of some files have changes in an editor that are not saved: those are left.</summary>
    public Func<IReadOnlyList<string>, ValueTask<IReadOnlySet<string>>>? InHand { get; init; }

    /// <summary>A file is about to be changed.</summary>
    public Action<string>? Writing { get; init; }

    public Func<LandedFile, ValueTask>? Wrote { get; init; }

    public Action<string>? Log { get; init; }
}

/// <summary>What became of a plan.</summary>
/// <param name="Ended">What ended it before its end, or null: what is in neither list then was not begun, or is settled by
/// the next operation.</param>
public sealed record LandingReport(IReadOnlyList<Landing> Landed, IReadOnlyList<LandingLeft> Left, Exception? Ended);

/// <summary>Why an item was left as it is. What depends on it is left with it.</summary>
public enum LeftWhy
{
    /// <summary>The file holds something else than it was taken to.</summary>
    EditedHere,

    /// <summary>The person, or another client, checked it out.</summary>
    CheckedOut,

    /// <summary>An operation that did not come to its end has the file still.</summary>
    ClaimedElsewhere,

    /// <summary>It has changes in an editor that are not saved.</summary>
    InHand,

    /// <summary>Something else stands where it was to go.</summary>
    InTheWay,

    /// <summary>Another program has the file open, and lets nobody move it.</summary>
    HeldByAnother,

    /// <summary>The system refuses it.</summary>
    Refused,

    /// <summary>A link stands there.</summary>
    IsLink,

    /// <summary>It lies, or is to lie, in none of the workspace's folders.</summary>
    OutsideMapping,

    /// <summary>No file here can have its name.</summary>
    NameNotTaken,

    /// <summary>Two items are to be in the same place.</summary>
    Conflict,

    /// <summary>The server has its content no more.</summary>
    Destroyed,

    /// <summary>It came otherwise than the server's checksum of it.</summary>
    Damaged,

    /// <summary>The file system here has no rename that is sure to replace nothing.</summary>
    CannotHere,

    /// <summary>The drive or folder it lies in isn't there.</summary>
    Away,

    /// <summary>The server didn't take what it was told of it.</summary>
    ServerRefused,
}

/// <summary>An item left as it is.</summary>
public sealed record LandingLeft(Landing Landing, LeftWhy Why);

/// <summary>What is to be landed, in the order it is, and what is left from the start.</summary>
public sealed class LandingPlan
{
    internal LandingPlan(ImmutableArray<LandingUnit> units, IReadOnlyList<LandingLeft> left)
    {
        (Units, Left) = (units, left);
        Count = units.Sum(unit => unit.Landings.Length);
    }

    /// <summary>How many items are to be landed.</summary>
    public int Count { get; }

    public IReadOnlyList<LandingLeft> Left { get; }

    internal ImmutableArray<LandingUnit> Units { get; }

    /// <summary>The workspace's folders on this machine.</summary>
    internal ImmutableArray<string> Tops { get; init; } = [];

    /// <summary>Those of them that weren't there and are to be made: any other that isn't there as files are landed was there.</summary>
    internal ImmutableArray<string> Making { get; init; } = [];
}

/// <summary>Items that depend on each other, landed together or not at all.</summary>
/// <param name="Paths">Their paths, in no batch yet: of unit and home 0.</param>
/// <param name="Rows">Their rows, one for each of them.</param>
internal sealed record LandingUnit(ImmutableArray<Landing> Landings, ImmutableArray<JournalPath> Paths, ImmutableArray<JournalRow> Rows)
{
    public bool IsFolders => Landings.All(landing => landing.Type == ItemType.Folder);

    /// <summary>Whether a folder of it is to be gone.</summary>
    public bool IsGoing => Paths.Any(path => path is { Folder: false, After: null });
}

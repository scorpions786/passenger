using System.Collections.Immutable;

namespace Passenger.Tfvc;

/// <summary>What a batch is to do, as <see cref="LandingRun"/> needs to know it: each path by what it holds before and is to
/// hold after, the paths of one unit side by side, and each row the server has of them. Nothing asked of it costs more the
/// more paths there are, as a folder moved is one unit of all its files.</summary>
internal sealed record LandingShape(ImmutableArray<LandingPath> Paths, ImmutableArray<LandingRow> Rows)
{
    /// <summary>Where each unit's paths begin, and after them where the last one's end.</summary>
    private readonly ImmutableArray<int> firsts = [.. Paths.Index().Where(one => one.Index == 0 || one.Item.Unit != Paths[one.Index - 1].Unit).Select(one => one.Index), Paths.Length];

    private readonly ILookup<int, int> rows = Rows.Index().SelectMany(row => (IEnumerable<(int? Path, int Row)>)[(row.Item.From, row.Index), (row.Item.To, row.Index)])
        .Where(one => one.Path is not null).Distinct().ToLookup(one => one.Path!.Value, one => one.Row);

    public int Units => firsts.Length - 1;

    /// <summary>What is known of the paths before any was looked at.</summary>
    public ImmutableList<LandingFound> Unseen { get; } = [.. Enumerable.Repeat(default(LandingFound), Paths.Length)];

    public int FirstOf(int unit) => firsts[unit];

    public int LastOf(int unit) => firsts[unit + 1] - 1;

    /// <summary>The rows that speak of a path.</summary>
    public IEnumerable<int> RowsAt(int path) => rows[path];

    /// <summary>The unit's next path from one on that is such a one.</summary>
    public int? NextOf(int unit, int from, Func<LandingPath, bool> such)
    {
        for (int at = from; at <= LastOf(unit); at++)
        {
            if (such(Paths[at]))
            {
                return at;
            }
        }
        return null;
    }
}

/// <summary>One path. What depends on another is one unit with it, landed whole or not at all.</summary>
/// <param name="Before">Whether a file stands there that is to go.</param>
/// <param name="After">Whether a file is to stand there.</param>
/// <param name="BeforeIsServers">Whether the server has the bytes that stand there, so that they needn't be kept.</param>
internal readonly record struct LandingPath(int Unit, bool Before, bool After, bool BeforeIsServers = true)
{
    /// <summary>Whether there may be a file of this name.</summary>
    public bool May(LandingName name) => name switch
    {
        LandingName.Place => true,
        LandingName.Aside => Before,
        _ => After,
    };
}

/// <summary>An item the workspace has, or is to have.</summary>
/// <param name="From">The path it is at; null where the workspace doesn't have it yet.</param>
/// <param name="To">The path it is to be at; null where it goes.</param>
/// <param name="Lowers">Whether the server is told before anything moves that it is not here: its version goes down, or
/// another item takes its place.</param>
internal readonly record struct LandingRow(int? From, int? To, bool Lowers = false);

/// <summary>How the server has a row: at neither version the landing knows, another client has been there.</summary>
internal enum RowStands
{
    Gone,
    From,
    To,
    Others,

    /// <summary>Another client's, where the landing was to put it.</summary>
    OthersThere,

    /// <summary>Another client's for good, as it has it somewhere else, or checked it out as the landing told otherwise:
    /// nothing that stands at the landing's places says anything of it.</summary>
    Theirs,
}

/// <summary>The files a path may have: what stands in its place, what is being written for it, that once it is whole, and
/// what stood there before. The last three are the landing's own, by names nobody else uses.</summary>
internal enum LandingName
{
    New,
    Staged,
    Aside,
    Place,
}

/// <summary>What a file holds, by its hash: what was there before, what is to be there, or something else.</summary>
internal enum LandingHolds
{
    Nothing,
    Before,
    After,
    Other,

    /// <summary>It is there, but can't be read.</summary>
    Unread,
}

internal readonly record struct LandingFound(LandingHolds Place, LandingHolds Staged, LandingHolds Aside)
{
    public LandingFound With(LandingName name, LandingHolds holds) => name switch
    {
        LandingName.Staged => this with { Staged = holds },
        LandingName.Aside => this with { Aside = holds },
        _ => this with { Place = holds },
    };
}

/// <summary>What the journal says of a batch.</summary>
internal enum LandingLine
{
    /// <summary>Its files may be there, and its lowered rows told. Nothing is claimed.</summary>
    Stage,

    /// <summary>Its paths are being changed.</summary>
    Claim,

    /// <summary>Each unit is in its places or back, and its paths are free.</summary>
    Landed,

    /// <summary>Nothing of it is left but what it names.</summary>
    Done,
}

internal enum LandingPhase
{
    Staging,
    Bringing,
    Lowering,
    Claiming,
    Clearing,
    Proving,
    Placing,
    Finding,
    Withdrawing,
    Checking,
    Restoring,
    Returning,
    Flushing,
    Deciding,
    Cleaning,
    Keeping,
    Deleting,
    Swept,
    Asking,
    Seeing,
    Telling,
    SeeingAgain,
    Correcting,
    Closing,
    Over,
    Stopped,
}

internal enum LandingVerb
{
    /// <summary>Writes a line to the journal, on the disk once it is answered.</summary>
    Write,

    /// <summary>Writes every new file whole beside its place and gives it its staged name.</summary>
    Bring,

    /// <summary>Tells the server that the rows to be lowered (<see cref="LandingRun.IsLowered"/>) are not here, but for those of
    /// units it has a change pending on, or refuses to hear of, which are left and stay as it has them.</summary>
    Lower,

    /// <summary>Renames a file, never over another. What was placed is taken back only while it is the very file that was
    /// staged: another program may have put the same bytes there, and told the server of them.</summary>
    Move,

    /// <summary>Hashes one file.</summary>
    Look,

    /// <summary>Has the disk keep the renames made so far.</summary>
    Flush,

    /// <summary>Copies a file to the kept ones.</summary>
    Keep,

    /// <summary>Takes one of the landing's own files away, unless it changed since it was looked at (<see cref="LandingSaid.Taken"/>).</summary>
    Delete,

    /// <summary>Asks the server how it has the rows.</summary>
    Ask,

    /// <summary>Tells the server each row that is wanted otherwise than known, and those of one it refuses by themselves.</summary>
    Tell,
}

/// <summary>What is to be done next.</summary>
internal readonly record struct LandingStep(LandingVerb Verb, int Path = 0, LandingName Name = default, LandingName To = default, LandingLine Line = default);

internal enum LandingSaid
{
    Done,

    /// <summary>Something stands where the file was to go, or the file is no longer what was looked at.</summary>
    Taken,

    /// <summary>The file isn't there.</summary>
    Gone,

    /// <summary>Another program holds it, longer than was waited.</summary>
    Held,
    Refused,

    /// <summary>The drive it is on isn't there: the file may still be, so that nothing can be said of it.</summary>
    Away,

    /// <summary>A file was checked out since it was last looked at, and the server told otherwise of it.</summary>
    CheckedOut,

    /// <summary>The server's answer never came: it may have done it.</summary>
    Lost,
}

/// <summary>How a step went.</summary>
/// <param name="Kept">Whether the bytes seen are among the kept ones.</param>
/// <param name="Rows">How the server has each row now, as it says or as it was told.</param>
/// <param name="Left">Of files brought, rows lowered, or a claim: the units that don't go on, each for a reason of its own.</param>
internal readonly record struct LandingAnswer(LandingSaid Said, LandingHolds Holds = default, bool Kept = false, ImmutableArray<RowStands> Rows = default, ImmutableArray<bool> Left = default);

/// <summary>What the server is to be told of a row, by what is on the disk.</summary>
internal static class LandingTeller
{
    /// <summary>A version is told only where its bytes were just seen. Of anything else a row that stands no higher than what
    /// may be there is left, and one that does is taken away: a version too high would have a later check-in undo other
    /// people's changes unseen, where one too low only asks the person once more.</summary>
    public static RowStands Wanted(LandingRow row, RowStands known, ImmutableList<LandingFound> found, bool wentBack, bool untouched)
    {
        LandingHolds? to = row.To is { } at ? found[at].Place : null;
        LandingHolds stands = found[(row.From ?? row.To)!.Value].Place;
        // What stands where the server says it does is the workspace's, whatever was put at the other place.
        bool holds = known switch
        {
            RowStands.From => stands == LandingHolds.Before,
            RowStands.Others => stands == LandingHolds.Other,
            RowStands.OthersThere => to == LandingHolds.Other,
            _ => known == RowStands.Theirs,
        };
        return holds ? known
            : to == LandingHolds.After ? RowStands.To
            : row.From is { } from && found[from].Place == LandingHolds.Before ? RowStands.From
            : known switch
            {
                // A lowered row's text may be made from what stood there for a moment, another item's or a newer one.
                RowStands.From => untouched || (!row.Lowers && (wentBack || row.To == row.From)) ? known : RowStands.Gone,
                RowStands.To => to == LandingHolds.Nothing ? known : RowStands.Gone,
                RowStands.Others => untouched || stands == LandingHolds.Nothing ? known : RowStands.Gone,
                RowStands.OthersThere => untouched || to == LandingHolds.Nothing ? known : RowStands.Gone,
                _ => known,
            };
    }

    /// <summary>Whether a row may be left as the server has it, where it refuses to hear otherwise: only one that is below
    /// whatever the landing may have put there.</summary>
    public static bool MayStay(LandingRow row, RowStands known) => known == RowStands.Gone || (known == RowStands.From && !row.Lowers);
}

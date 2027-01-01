using System.Collections.Immutable;
using System.Diagnostics;

namespace Passenger.Tfvc;

/// <summary>How a batch of files is put in its places, as a machine that only decides: <see cref="Next"/> says what to do,
/// and <see cref="Take"/> what is next by how that went. It touches no disk, server or clock, so the landing and the model
/// that runs it through every order of events (LandingModelTests) are one.
/// Each path is emptied into an aside first, every aside of a unit proven to hold what was to be replaced, and only then is
/// anything placed; no step replaces a file. How far it got is read from the names on the disk, so a unit that failed and
/// one a crash left are settled alike: placed whole, it is finished, else it goes back (<see cref="Resume"/>).</summary>
internal sealed class LandingRun
{
    /// <summary>How often a file that changes while it is kept is kept again before it is left and named.</summary>
    private const int MostKept = 3;

    private static readonly LandingName[] Ours = [LandingName.New, LandingName.Staged, LandingName.Aside];

    private LandingRun(LandingShape shape)
    {
        Shape = shape;
        Found = shape.Unseen;
        Backs = Untouched = [.. Enumerable.Repeat(false, shape.Units)];
        Known = [.. shape.Rows.Select(row => row.From is null ? RowStands.Gone : RowStands.From)];
        Wanted = Known;
    }

    private LandingRun(LandingRun other)
    {
        (Shape, Phase, At, Name, Tries, Resumed, Asks, IsTold) = (other.Shape, other.Phase, other.At, other.Name, other.Tries, other.Resumed, other.Asks, other.IsTold);
        (Found, Backs, Untouched, Known, Wanted, Litter) = (other.Found, other.Backs, other.Untouched, other.Known, other.Wanted, other.Litter);
    }

    public LandingShape Shape { get; }

    public LandingPhase Phase { get; private init; }

    /// <summary>The path it is at.</summary>
    public int At { get; private init; }

    /// <summary>Which of a path's own files it cleans.</summary>
    public LandingName Name { get; private init; }

    public int Tries { get; private init; }

    /// <summary>Whether it settles what another run left.</summary>
    public bool Resumed { get; private init; }

    /// <summary>Whether the server must be asked how it has the rows: an earlier run may have told it something, and what
    /// made a unit go back may have been another client, which tells it too.</summary>
    public bool Asks { get; private init; }

    /// <summary>Whether the server needs to hear nothing more, as only litter was left.</summary>
    public bool IsTold { get; private init; }

    /// <summary>What was last seen at each path.</summary>
    public ImmutableList<LandingFound> Found { get; private init; }

    /// <summary>Which units went back, or were never begun.</summary>
    public ImmutableArray<bool> Backs { get; private init; }

    /// <summary>Which of them were left before anything was done, so that how the server has them holds. Of one another run
    /// left that is known only where a file checked out is in the way: else it may have been told otherwise of it already.</summary>
    public ImmutableArray<bool> Untouched { get; private init; }

    /// <summary>The landing's own files that would not go, or kept changing as they were kept: the journal names them as it
    /// closes, and each later operation tries again.</summary>
    public ImmutableArray<(int Path, LandingName Name)> Litter { get; private init; } = [];

    /// <summary>How the server has each row, as far as is known.</summary>
    public ImmutableArray<RowStands> Known { get; private init; }

    /// <summary>How it is to have each, told by <see cref="LandingVerb.Tell"/> where it is another than known.</summary>
    public ImmutableArray<RowStands> Wanted { get; private init; }

    /// <summary>Ended, all of it done.</summary>
    public bool IsOver => Phase == LandingPhase.Over;

    /// <summary>Ended before its end: what the journal holds is settled by the next who has the workspace.</summary>
    public bool IsStopped => Phase == LandingPhase.Stopped;

    public static LandingRun Start(LandingShape shape) => new(shape);

    /// <summary>The run that settles what the journal says another left, whether that one failed or its process ended; of one
    /// that is done, what it named as litter.</summary>
    /// <param name="kept">The units it was kept from by a file checked out.</param>
    public static LandingRun Resume(LandingShape shape, LandingLine last, ImmutableArray<bool> backs, ImmutableArray<bool> kept)
    {
        LandingRun run = new(shape) { Resumed = true, Asks = true, Untouched = kept };
        return last switch
        {
            LandingLine.Stage => new LandingRun(run) { Backs = run.All }.Cleaned(),
            LandingLine.Claim => new LandingRun(run) { Backs = backs }.Finding(0),
            LandingLine.Landed => new LandingRun(run) { Backs = backs }.Cleaned(),
            LandingLine.Done => new LandingRun(run) { Backs = backs, IsTold = true }.Cleaned(),
            _ => throw new UnreachableException(),
        };
    }

    public LandingStep Next() => Phase switch
    {
        LandingPhase.Staging => new(LandingVerb.Write, Line: LandingLine.Stage),
        LandingPhase.Bringing => new(LandingVerb.Bring),
        LandingPhase.Lowering => new(LandingVerb.Lower),
        LandingPhase.Claiming => new(LandingVerb.Write, Line: LandingLine.Claim),
        LandingPhase.Clearing => Move(LandingName.Place, LandingName.Aside),
        LandingPhase.Proving => new(LandingVerb.Look, At, LandingName.Aside),
        LandingPhase.Placing or LandingPhase.Restoring => Move(LandingName.Staged, LandingName.Place),
        LandingPhase.Finding => new(LandingVerb.Look, At, Name),
        LandingPhase.Withdrawing => Move(LandingName.Place, LandingName.Staged),
        LandingPhase.Checking => new(LandingVerb.Look, At, LandingName.Staged),
        LandingPhase.Returning => Move(LandingName.Aside, LandingName.Place),
        LandingPhase.Flushing or LandingPhase.Swept => new(LandingVerb.Flush),
        LandingPhase.Deciding => new(LandingVerb.Write, Line: LandingLine.Landed),
        LandingPhase.Cleaning => new(LandingVerb.Look, At, Name),
        LandingPhase.Keeping => new(LandingVerb.Keep, At, Name),
        LandingPhase.Deleting => new(LandingVerb.Delete, At, Name),
        LandingPhase.Asking => new(LandingVerb.Ask),
        LandingPhase.Seeing or LandingPhase.SeeingAgain => new(LandingVerb.Look, At, LandingName.Place),
        LandingPhase.Telling or LandingPhase.Correcting => new(LandingVerb.Tell),
        LandingPhase.Closing => new(LandingVerb.Write, Line: LandingLine.Done),
        _ => throw new UnreachableException(),
    };

    public LandingRun Take(LandingAnswer answer) => Phase switch
    {
        LandingPhase.Staging => OrStop(answer, () => In(LandingPhase.Bringing)),
        LandingPhase.Bringing => answer.Said == LandingSaid.Done ? Without(answer.Left).Brought() : Without(All).Cleaned(),
        LandingPhase.Lowering => OrStop(answer, () => Without(answer.Left).Lowered()),
        LandingPhase.Claiming => OrStop(answer, () => Without(answer.Left).OrCleaned(run => run.Clearing(0))),
        LandingPhase.Clearing => answer.Said == LandingSaid.Done ? Clearing(At + 1, Unit) : Finding(Unit),
        LandingPhase.Proving => answer.Holds is LandingHolds.Before or LandingHolds.After ? Proving(At + 1) : Finding(Unit),
        LandingPhase.Placing => answer.Said == LandingSaid.Done ? Placing(At + 1, Unit) : Finding(Unit),
        LandingPhase.Finding => OrStop(answer, () => Seen(Name, answer.Holds).Finding(Unit, At, Name + 1)),
        LandingPhase.Withdrawing => answer.Said switch
        {
            LandingSaid.Done => In(LandingPhase.Checking),
            LandingSaid.Gone => Withdrawing(At - 1, Unit),
            _ => In(LandingPhase.Stopped),
        },
        LandingPhase.Checking => OrStop(answer, () => answer.Holds is LandingHolds.After or LandingHolds.Nothing ? Withdrawing(At - 1, Unit) : In(LandingPhase.Restoring)),
        LandingPhase.Restoring => IsBarred(answer) ? In(LandingPhase.Stopped) : Withdrawing(At - 1, Unit),
        LandingPhase.Returning => IsBarred(answer) ? In(LandingPhase.Stopped) : Returning(At + 1, Unit),
        LandingPhase.Flushing => OrStop(answer, () => In(LandingPhase.Deciding)),
        LandingPhase.Deciding => OrStop(answer, Cleaned),
        LandingPhase.Cleaning => OrStop(answer, () => Looked(answer)),
        LandingPhase.Keeping or LandingPhase.Deleting when answer.Said == LandingSaid.Away => In(LandingPhase.Stopped),
        LandingPhase.Keeping => answer.Said == LandingSaid.Done ? new LandingRun(this) { Phase = LandingPhase.Cleaning, Tries = Tries + 1 } : Littered(),
        LandingPhase.Deleting => answer.Said switch
        {
            LandingSaid.Done or LandingSaid.Gone => Cleaning(At, Name + 1),
            LandingSaid.Taken when Tries < MostKept => new LandingRun(this) { Phase = LandingPhase.Cleaning, Tries = Tries + 1 },
            _ => Littered(),
        },
        LandingPhase.Swept => OrStop(answer, () => IsTold || Shape.Rows.IsEmpty ? In(LandingPhase.Closing) : Asks ? In(LandingPhase.Asking) : Seeing(0)),
        LandingPhase.Asking => OrStop(answer, () => new LandingRun(this) { Known = answer.Rows, Wanted = answer.Rows }.Seeing(0)),
        LandingPhase.Seeing => OrStop(answer, () => Seen(LandingName.Place, answer.Holds).Seeing(At + 1)),
        LandingPhase.Telling => OrStop(answer, () => Told(answer.Rows)),
        LandingPhase.SeeingAgain => OrStop(answer, () => Seen(LandingName.Place, answer.Holds).SeeingAgain(At + 1)),
        LandingPhase.Correcting => OrStop(answer, () => In(answer.Rows.Zip(Wanted).All(row => row.First == row.Second || row.First == RowStands.Theirs) ? LandingPhase.Closing : LandingPhase.Stopped)),
        LandingPhase.Closing => answer.Said == LandingSaid.CheckedOut ? In(LandingPhase.Asking) : OrStop(answer, () => In(LandingPhase.Over)),
        _ => throw new UnreachableException(),
    };

    private int Unit => Shape.Paths[At].Unit;

    private LandingStep Move(LandingName from, LandingName to) => new(LandingVerb.Move, At, from, to);

    /// <summary>In a phase that is at no path, or goes on at this one, with what such a phase doesn't need forgotten.</summary>
    private LandingRun In(LandingPhase phase) => phase is LandingPhase.Checking or LandingPhase.Restoring or LandingPhase.Keeping or LandingPhase.Deleting
        ? new(this) { Phase = phase } : new(this) { Phase = phase, At = 0, Name = default, Tries = 0, Found = phase is LandingPhase.Telling ? Found : Shape.Unseen };

    private LandingRun OrStop(LandingAnswer answer, Func<LandingRun> next) => answer.Said == LandingSaid.Done ? next() : In(LandingPhase.Stopped);

    /// <summary>Whether a file could not be moved though nothing stands in its way.</summary>
    private static bool IsBarred(LandingAnswer answer) => answer.Said is LandingSaid.Held or LandingSaid.Refused or LandingSaid.Away;

    private ImmutableArray<bool> All => [.. Backs.Select(_ => true)];

    /// <summary>Without the units something was against before anything was moved: they are left as they are.</summary>
    private LandingRun Without(ImmutableArray<bool> left) => left.IsDefault ? this : new(this) { Backs = [.. Backs.Zip(left, (back, leave) => back || leave)], Untouched = [.. Untouched.Zip(left, (never, leave) => never || leave)] };

    private LandingRun OrCleaned(Func<LandingRun, LandingRun> next) => Backs.Contains(false) ? next(this) : Cleaned();

    private LandingRun Brought() => OrCleaned(run => run.In(Shape.Rows.Any(run.IsLowered) ? LandingPhase.Lowering : LandingPhase.Claiming));

    /// <summary>Whether the server is to be told before the claim that a row isn't here.</summary>
    public bool IsLowered(LandingRow row) => row.Lowers && !WentBack(row);

    /// <summary>A staged file that can't be read is the landing's own, as nobody else knows it. Any other may be another
    /// program's, and so is left or put back.</summary>
    private LandingRun Seen(LandingName name, LandingHolds holds) =>
        new(this) { Found = Found.SetItem(At, Found[At].With(name, holds is LandingHolds.Unread && name is LandingName.Staged ? LandingHolds.After : holds)) };

    private LandingRun Lowered()
    {
        ImmutableArray<RowStands> lowered = [.. Shape.Rows.Zip(Known, (row, known) => IsLowered(row) ? RowStands.Gone : known)];
        return new LandingRun(this) { Known = lowered, Wanted = lowered }.OrCleaned(run => run.In(LandingPhase.Claiming));
    }

    private LandingRun Clearing(int from) => Going(from) is { } unit ? Clearing(Shape.FirstOf(unit), unit) : In(LandingPhase.Flushing);

    /// <summary>The next unit from one on that wasn't left.</summary>
    private int? Going(int from) => Backs.IndexOf(false, Math.Min(from, Shape.Units)) is >= 0 and int unit ? unit : null;

    private LandingRun Clearing(int from, int unit) =>
        Shape.NextOf(unit, from, path => path.Before) is { } at ? new(this) { Phase = LandingPhase.Clearing, At = at } : Proving(Shape.FirstOf(unit), unit);

    private LandingRun Proving(int from) => Proving(from, Unit);

    private LandingRun Proving(int from, int unit) =>
        Shape.NextOf(unit, from, path => path.Before) is { } at ? new(this) { Phase = LandingPhase.Proving, At = at } : Placing(Shape.FirstOf(unit), unit);

    private LandingRun Placing(int from, int unit) =>
        Shape.NextOf(unit, from, path => path.After) is { } at ? new(this) { Phase = LandingPhase.Placing, At = at } : Clearing(unit + 1);

    private LandingRun Finding(int from) => Going(from) is { } unit ? Finding(unit, Shape.FirstOf(unit), LandingName.Staged) : In(LandingPhase.Flushing);

    /// <summary>Looks at what each path of a unit has, its place last, and then either finishes the unit or takes it back.</summary>
    private LandingRun Finding(int unit, int from, LandingName name)
    {
        for (int at = from; at <= Shape.LastOf(unit); (at, name) = (at + 1, LandingName.Staged))
        {
            for (LandingName one = name; one <= LandingName.Place; one++)
            {
                if (Shape.Paths[at].May(one))
                {
                    return new(this) { Phase = LandingPhase.Finding, At = at, Name = one };
                }
            }
        }
        return IsPlaced(unit) ? Settled(unit) : new LandingRun(this) { Backs = Backs.SetItem(unit, true), Asks = true }.Withdrawing(Shape.LastOf(unit), unit);
    }

    /// <summary>On to the next unit: of a run that settles what another left, which finds it first, or of its own.</summary>
    private LandingRun Settled(int unit) => Resumed ? Finding(unit + 1) : Clearing(unit + 1);

    /// <summary>Whether a unit is whole in its places, by what is there. A path to be placed is once its staged file left,
    /// unless what stood there went and nothing came; one to be emptied is once its file is aside or gone. Where no staged
    /// file left, nothing says the asides were proven, so they are looked at.</summary>
    private bool IsPlaced(int unit)
    {
        (bool whole, bool passed, bool proven) = (true, false, true);
        for (int at = Shape.FirstOf(unit); at <= Shape.LastOf(unit); at++)
        {
            (LandingPath path, LandingFound found) = (Shape.Paths[at], Found[at]);
            passed |= path.After && found.Staged == LandingHolds.Nothing;
            proven &= found.Aside is LandingHolds.Before or LandingHolds.Nothing;
            whole &= path is { Before: false, After: false } || (path.After
                ? found.Place == LandingHolds.After || (found.Staged == LandingHolds.Nothing && found.Place != LandingHolds.Nothing && (found.Aside != LandingHolds.Nothing || !path.Before))
                : found.Aside != LandingHolds.Nothing || found.Place == LandingHolds.Nothing);
        }
        return whole && (passed || proven);
    }

    /// <summary>Takes back what was placed and still is as placed, the last first. What another program wrote there stands,
    /// and goes there again where it was taken along in the instant.</summary>
    private LandingRun Withdrawing(int from, int unit)
    {
        for (int at = from; at >= Shape.FirstOf(unit); at--)
        {
            LandingFound found = Found[at];
            if (found.Staged == LandingHolds.Nothing && found.Place == LandingHolds.After && Shape.Paths[at].After)
            {
                return new(this) { Phase = LandingPhase.Withdrawing, At = at };
            }
            if (found is { Staged: LandingHolds.Before or LandingHolds.Other, Place: LandingHolds.Nothing })
            {
                return new(this) { Phase = LandingPhase.Restoring, At = at };
            }
        }
        return Returning(Shape.FirstOf(unit), unit);
    }

    private LandingRun Returning(int from, int unit)
    {
        for (int at = from; at <= Shape.LastOf(unit); at++)
        {
            if (Found[at].Aside != LandingHolds.Nothing)
            {
                return new(this) { Phase = LandingPhase.Returning, At = at };
            }
        }
        return Settled(unit);
    }

    private LandingRun Cleaned() => new LandingRun(this) { Found = Shape.Unseen }.Cleaning(0, default);

    /// <summary>The next of a path's own files there may be; what was never another program's, as it wasn't whole, goes unread.</summary>
    private LandingRun Cleaning(int at, LandingName name)
    {
        for (; at < Shape.Paths.Length; (at, name) = (at + 1, default))
        {
            foreach (LandingName one in Ours)
            {
                if (one >= name && Shape.Paths[at].May(one))
                {
                    return new(this) { Phase = one == LandingName.New ? LandingPhase.Deleting : LandingPhase.Cleaning, At = at, Name = one, Tries = 0 };
                }
            }
        }
        return In(LandingPhase.Swept);
    }

    /// <summary>A file goes only where its bytes are the server's or kept: others are kept first and looked at again.</summary>
    private LandingRun Looked(LandingAnswer answer) => answer.Holds == LandingHolds.Nothing ? Cleaning(At, Name + 1)
        : answer.Kept || answer.Holds == LandingHolds.After || (answer.Holds == LandingHolds.Before && Shape.Paths[At].BeforeIsServers) ? In(LandingPhase.Deleting)
        : Tries < MostKept ? In(LandingPhase.Keeping) : Littered();

    private LandingRun Littered() => new LandingRun(this) { Litter = Litter.Add((At, Name)) }.Cleaning(At, Name + 1);

    private LandingRun Seeing(int from)
    {
        for (int at = from; at < Shape.Paths.Length; at++)
        {
            if (Shape.RowsAt(at).Any(row => !IsAsItWas(row)))
            {
                return new(this) { Phase = LandingPhase.Seeing, At = at };
            }
        }
        LandingRun wants = new(this) { Wanted = [.. Shape.Rows.Select((row, at) => LandingTeller.Wanted(row, Known[at], Found, WentBack(row), Untouched[UnitOf(row)]))] };
        return wants.In(wants.Wanted.SequenceEqual(Known) ? LandingPhase.Closing : LandingPhase.Telling);
    }

    /// <summary>Whether nothing was done to a row's unit, nor the server told or asked of it, so that there is nothing to tell.</summary>
    private bool IsAsItWas(int row) => !Asks && Untouched[UnitOf(Shape.Rows[row])] && Known[row] == (Shape.Rows[row].From is null ? RowStands.Gone : RowStands.From);

    private bool WentBack(LandingRow row) => Backs[UnitOf(row)];

    private int UnitOf(LandingRow row) => Shape.Paths[(row.From ?? row.To)!.Value].Unit;

    /// <summary>A version told is looked at once more: a program that put another there meanwhile, and told the server so
    /// before it heard of this one, would otherwise be passed over. Rows it refused to hear of stay, where they may.</summary>
    private LandingRun Told(ImmutableArray<RowStands> rows) =>
        Shape.Rows.Select((row, at) => rows[at] == Wanted[at] || rows[at] == RowStands.Theirs || LandingTeller.MayStay(row, Known[at])).All(stays => stays)
            ? new LandingRun(this) { Wanted = rows }.SeeingAgain(0) : In(LandingPhase.Stopped);

    private LandingRun SeeingAgain(int from)
    {
        for (int at = from; at < Shape.Paths.Length; at++)
        {
            if (Shape.RowsAt(at).Any(row => IsRaised(row) && PathOf(row) == at))
            {
                return new(this) { Phase = LandingPhase.SeeingAgain, At = at };
            }
        }
        ImmutableArray<RowStands> proven = [.. Wanted.Select((wanted, row) => IsRaised(row) && Found[PathOf(row)!.Value].Place != Proof(wanted) ? RowStands.Gone : wanted)];
        return proven.SequenceEqual(Wanted) ? In(LandingPhase.Closing) : new LandingRun(this) { Known = Wanted, Wanted = proven }.In(LandingPhase.Correcting);
    }

    private bool IsRaised(int row) => Wanted[row] != Known[row] && Wanted[row] is (RowStands.From or RowStands.To);

    private int? PathOf(int row) => Wanted[row] == RowStands.To ? Shape.Rows[row].To : Shape.Rows[row].From;

    private static LandingHolds Proof(RowStands stands) => stands == RowStands.To ? LandingHolds.After : LandingHolds.Before;
}

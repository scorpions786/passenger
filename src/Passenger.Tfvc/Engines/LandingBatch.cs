using System.Collections.Immutable;
using System.Diagnostics;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Who does what a <see cref="LandingRun"/> decides.</summary>
internal interface ILandingHands
{
    ValueTask<LandingAnswer> DoAsync(LandingRun run, LandingStep step);
}

/// <summary>What a batch is landed with, the same for all of an operation's.</summary>
/// <param name="Write">Writes a line to the journal, as long as the operation still has the workspace.</param>
internal sealed record LandingTools(Func<Func<JournalState, JournalLine?>, JournalState> Write, TfvcServer Server, WorkspaceName Workspace, KeptFiles Kept, LandingSeams Seams)
{
    /// <summary>How much is brought before what isn't begun is left to the next batch.</summary>
    public long MostBytes { get; init; } = 64L << 20;

    /// <summary>How long a batch waits in all for other programs to let go of files.</summary>
    public TimeSpan MostWaiting { get; init; } = TimeSpan.FromSeconds(2);

    public DiskRenames Renames { get; init; } = DiskRenames.Real;
}

/// <summary>A batch of units on its way to its places, or one another operation left: each step of its
/// <see cref="LandingRun"/> done to the journal, the disk and the server, and noted why a unit is left as it is.</summary>
internal sealed class LandingBatch : ILandingHands
{
    private const int FilesAtOnce = 8;

    /// <summary>How many units a server refuses to hear of before all it is told is taken for refused.</summary>
    private const int MostRefused = 16;

    /// <summary>For how long files are brought before what isn't begun is left to the next batch.</summary>
    private static readonly TimeSpan MostBringing = TimeSpan.FromSeconds(15);

    private readonly LandingTools tools;
    private readonly ImmutableArray<Landing> landings;
    private readonly ContentWriter? contents;
    private readonly CancellationToken cancel;
    private readonly DiskGround ground;
    private readonly LeftWhy?[] why;
    private readonly LeftWhy?[] after;
    private readonly bool[] later;
    private readonly HashSet<int> heeded = [];
    private readonly Dictionary<int, HeldRow> has = [];
    private Dictionary<int, HeldRow> pending = [];
    private ImmutableArray<JournalLitter> litter;
    private TimeSpan waited;
    private int at;

    /// <summary>A batch to be landed: <paramref name="landings"/> are its rows'.</summary>
    public LandingBatch(LandingTools tools, StageLine stage, ImmutableArray<Landing> landings, ContentWriter contents, CancellationToken cancel)
        : this(tools, new JournalBatch(stage), cancel)
    {
        (this.landings, this.contents) = (landings, contents);
    }

    /// <summary>One that was left, as the journal has it.</summary>
    public LandingBatch(LandingTools tools, JournalBatch batch, CancellationToken cancel)
    {
        (this.tools, Stage, this.cancel) = (tools, batch.Stage, cancel);
        ground = new DiskGround(batch.Stage, tools.Kept) { Brought = batch.Brought, MostWaiting = tools.MostWaiting, Renames = tools.Renames };
        why = new LeftWhy?[batch.Backs.Length];
        after = new LeftWhy?[batch.Backs.Length];
        later = new bool[batch.Backs.Length];
        litter = batch.Last == LandingLine.Done ? batch.Litter : default;
        // What was waited for already and not let go of is only tried once more.
        waited = batch.Last == LandingLine.Done ? tools.MostWaiting : default;
    }

    public StageLine Stage { get; }

    /// <summary>What ended the batch before its end, or kept all of it from being brought.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>What a run that stopped was stopped by: where nothing refused anything, its disk isn't there.</summary>
    public Exception WhyStopped => Failure ?? ground.Refusal ?? new TfvcJournalFailure(TfvcJournalFailureKind.Away, TfvcWords.JournalAway(Stage.Homes[Stage.Paths[at].Home].At));

    /// <summary>Why a unit was left, where it was for a reason of its own; of one that <paramref name="wentBack"/> or was
    /// never begun why that was, of one in its places what is still not as it is to be.</summary>
    public LeftWhy? WhyOf(int unit, bool wentBack) => wentBack ? why[unit] : after[unit];

    /// <summary>Whether a unit is to be landed by another batch.</summary>
    public bool IsLater(int unit) => later[unit];

    /// <summary>Does all there is to do, until it is over or can't go on.</summary>
    public static async Task<LandingRun> RunAsync(LandingRun run, ILandingHands hands, Func<LandingRun, bool>? until = null)
    {
        while (!run.IsOver && !run.IsStopped && until?.Invoke(run) != true)
        {
            run = run.Take(await hands.DoAsync(run, run.Next()).ConfigureAwait(false));
        }
        return run;
    }

    /// <summary>Takes up once more, its wait all anew, a run that was stopped by a file held or refused as its unit went
    /// back: what a later operation would do, so that the units after it aren't held up too. Another is as it was.</summary>
    public LandingRun Again(LandingRun run)
    {
        if (!run.IsStopped || Failure is not null || ground.Refusal is null)
        {
            return run;
        }
        try
        {
            JournalState state = tools.Write(_ => null);
            waited = default;
            return state.Batch(Stage.Id) is { } now ? LandingRun.Resume(now.Shape, now.Last, now.Backs, state.KeptFrom(now)) : run;
        }
        catch (Exception refused) when (refused is TfvcJournalFailure or IOException or UnauthorizedAccessException)
        {
            Failure = refused;
            return run;
        }
    }

    public async ValueTask<LandingAnswer> DoAsync(LandingRun run, LandingStep step)
    {
        at = step.Path;
        LandingAnswer answer = step.Verb switch
        {
            LandingVerb.Write => await WriteAsync(run, step.Line).ConfigureAwait(false),
            LandingVerb.Bring => await BringAsync().ConfigureAwait(false),
            LandingVerb.Lower => await LowerAsync(run).ConfigureAwait(false),
            LandingVerb.Move => await HeldAsync(() => ground.Move(step.Path, step.Name, step.To)).ConfigureAwait(false),
            LandingVerb.Look => await LookAsync(run, step).ConfigureAwait(false),
            LandingVerb.Flush => run.Phase == LandingPhase.Flushing ? ground.Flush(run.Backs) : ground.FlushHomes(),
            LandingVerb.Keep => ground.Keep(step.Path, step.Name),
            LandingVerb.Delete => await HeldAsync(() => ground.Delete(step.Path, step.Name)).ConfigureAwait(false),
            LandingVerb.Ask => await AskAsync(run).ConfigureAwait(false),
            LandingVerb.Tell => await TellAsync(run).ConfigureAwait(false),
            _ => throw new UnreachableException(),
        };
        if (step.Verb is LandingVerb.Move or LandingVerb.Look)
        {
            why[Stage.Paths[step.Path].Unit] ??= WhyNot(run.Phase, answer);
        }
        return answer;
    }

    private LeftWhy? WhyNot(LandingPhase phase, LandingAnswer answer) => phase switch
    {
        LandingPhase.Clearing or LandingPhase.Proving or LandingPhase.Placing when answer.Said == LandingSaid.Away => LeftWhy.Away,
        LandingPhase.Proving when answer.Holds is not (LandingHolds.Before or LandingHolds.After) => answer.Holds == LandingHolds.Unread ? WhyUnread : LeftWhy.EditedHere,
        LandingPhase.Clearing or LandingPhase.Placing => answer.Said switch
        {
            LandingSaid.Gone => phase == LandingPhase.Clearing ? LeftWhy.EditedHere : LeftWhy.Refused,
            LandingSaid.Taken => LeftWhy.InTheWay,
            LandingSaid.Held => LeftWhy.HeldByAnother,
            LandingSaid.Refused => ground.IsUnable ? LeftWhy.CannotHere : LeftWhy.Refused,
            _ => null,
        },
        _ => null,
    };

    /// <summary>Why the file just looked at couldn't be read.</summary>
    private LeftWhy WhyUnread => ground.IsHeld ? LeftWhy.HeldByAnother : LeftWhy.Refused;

    /// <summary>Tries again what another program only keeps for a moment, as a scanner does each new file on Windows: all of a
    /// batch's tries share one wait, so that a program that lets go of nothing holds up no more than that.</summary>
    private async ValueTask<LandingAnswer> HeldAsync(Func<LandingAnswer> act)
    {
        LandingAnswer answer = act();
        while (ground.IsHeld && waited < tools.MostWaiting)
        {
            waited += DiskGround.BetweenTries;
            await Task.Delay(DiskGround.BetweenTries, CancellationToken.None).ConfigureAwait(false);
            answer = act();
        }
        return answer;
    }

    /// <summary>Looks at one of a path's files. What is told of a file checked out since it was landed, or left, here or by
    /// another client, is the version it was made from, whatever it holds by now.</summary>
    private async ValueTask<LandingAnswer> LookAsync(LandingRun run, LandingStep step)
    {
        JournalPath path = Stage.Paths[step.Path];
        bool wentBack = run.Backs[path.Unit];
        LandingAnswer seen = await HeldAsync(() => ground.Look(step.Path, step.Name, run.Phase, wentBack)).ConfigureAwait(false);
        if (run.Phase is not (LandingPhase.Seeing or LandingPhase.SeeingAgain) || seen.Said != LandingSaid.Done || seen.Holds is LandingHolds.After or LandingHolds.Before)
        {
            return seen;
        }
        JournalRow[] rows = [.. run.Shape.RowsAt(step.Path).Select(row => Stage.Rows[row])];
        (int ItemId, int Version)[] edits = EditOf(path) is { } edit ? [edit] : PendingOn(rows);
        if (path is { Stands: true, After: not null } && !wentBack)
        {
            // Nothing took its place, so nothing else tells the person that it isn't what it was taken for.
            after[path.Unit] ??= edits.Length > 0 ? LeftWhy.CheckedOut : seen.Holds == LandingHolds.Unread ? WhyUnread : LeftWhy.EditedHere;
        }
        return seen.Holds != LandingHolds.Other ? seen
            : seen with { Holds = edits.Select(edit => MadeFrom(step.Path, rows, edit)).FirstOrDefault(made => made != LandingHolds.Other, LandingHolds.Other) };
    }

    /// <summary>Which of a path's two versions a file checked out was made from, by what who checked it out was told or knew.</summary>
    private static LandingHolds MadeFrom(int path, JournalRow[] rows, (int ItemId, int Version) edit)
    {
        bool Is(JournalRow row, JournalHad? had) => had?.Path == path && row.ItemId == edit.ItemId && had.Version == edit.Version;
        return rows.Any(row => Is(row, row.To)) ? LandingHolds.After : rows.Any(row => Is(row, row.From)) ? LandingHolds.Before : LandingHolds.Other;
    }

    private (int ItemId, int Version)? EditOf(JournalPath path)
    {
        try
        {
            return tools.Write(_ => null).EditOf(path) is { } edit ? (edit.ItemId, edit.Version) : null;
        }
        catch (Exception refused) when (refused is TfvcJournalFailure or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Those of some rows' items that another client has checked out, as the server said when it was last asked: of two
    /// that change places, one of them stands elsewhere.</summary>
    private (int ItemId, int Version)[] PendingOn(JournalRow[] rows) =>
        [.. rows.Where(row => pending.GetValueOrDefault(row.ItemId).IsEdit).Select(row => (row.ItemId, pending[row.ItemId].Version))];

    /// <summary>Whether the file a row speaks of was checked out as the row left it.</summary>
    private bool IsCheckedOut(JournalState state, JournalRow row, bool wentBack) => (wentBack ? row.From : row.To) is { } had
        && state.EditOf(Stage.Paths[had.Path]) is { } edit && edit.ItemId == row.ItemId && edit.Version == had.Version;

    /// <summary>Whether a file was checked out after it was last looked at, and the server was told otherwise of it than who
    /// did so was: each is gone back for once, as the server may refuse to hear of it.</summary>
    private bool IsLate(JournalState state, LandingRun run)
    {
        bool isLate = false;
        foreach ((int at, JournalRow row) in Stage.Rows.Index())
        {
            bool wentBack = run.Backs[UnitOf(at)];
            isLate |= run.Wanted[at] != (wentBack ? RowStands.From : RowStands.To) && IsCheckedOut(state, row, wentBack) && heeded.Add(at);
        }
        return isLate;
    }

    private async ValueTask<LandingAnswer> WriteAsync(LandingRun run, LandingLine line)
    {
        ImmutableArray<bool> left = run.Backs;
        bool isLate = false;
        try
        {
            switch (line)
            {
                case LandingLine.Stage:
                    tools.Write(state =>
                    {
                        // Who checks a file out from now on is told the version that is here, so nothing before may go on.
                        _ = Barred(state, run.Backs);
                        return Stage;
                    });
                    break;
                case LandingLine.Claim:
                    tools.Write(state =>
                    {
                        left = Barred(state, run.Backs);
                        return left.Contains(false) ? new ClaimLine(Stage.Id, UnitsOf(left), ground.Brought) : null;
                    });
                    Announce(left);
                    break;
                case LandingLine.Landed:
                    tools.Write(_ => new LandedLine(Stage.Id, UnitsOf(run.Backs)));
                    await ShowAsync(run.Backs).ConfigureAwait(false);
                    break;
                case LandingLine.Done when litter.IsDefault || !litter.SequenceEqual(LitterOf(run)):
                    tools.Write(state => (isLate = litter.IsDefault && IsLate(state, run)) ? null : new DoneLine(Stage.Id, litter = LitterOf(run)));
                    break;
            }
            return new LandingAnswer(isLate ? LandingSaid.CheckedOut : LandingSaid.Done, Left: line == LandingLine.Claim ? left : default);
        }
        catch (Exception refused) when (refused is TfvcJournalFailure or IOException or UnauthorizedAccessException)
        {
            Failure ??= refused;
            return new LandingAnswer(LandingSaid.Refused);
        }
    }

    private static ImmutableArray<int> UnitsOf(ImmutableArray<bool> left) => [.. left.Index().Where(one => one.Item).Select(one => one.Index)];

    private static ImmutableArray<JournalLitter> LitterOf(LandingRun run) => [.. run.Litter.Select(one => new JournalLitter(one.Path, one.Name))];

    /// <summary>The units nothing may be done to, as the journal says now: a file of theirs was checked out since they were
    /// staged, or is another batch's still.</summary>
    private ImmutableArray<bool> Barred(JournalState state, ImmutableArray<bool> backs)
    {
        ImmutableArray<bool> edited = state.EditedIn(new JournalBatch(Stage));
        HashSet<int> claimed = state.Batches.Any(other => other.Id != Stage.Id && other.Last == LandingLine.Claim)
            ? [.. Stage.Paths.Where(path => state.ClaimOf(path.At) is not null).Select(path => path.Unit)] : [];
        for (int unit = 0; unit < why.Length; unit++)
        {
            why[unit] ??= backs[unit] || later[unit] ? null : edited[unit] ? LeftWhy.CheckedOut : claimed.Contains(unit) ? LeftWhy.ClaimedElsewhere : null;
        }
        return [.. backs.Select((back, unit) => back || edited[unit] || claimed.Contains(unit))];
    }

    private void Announce(ImmutableArray<bool> left)
    {
        foreach (JournalPath path in Stage.Paths.Where(path => !left[path.Unit]))
        {
            tools.Seams.Writing?.Invoke(path.At);
        }
    }

    /// <summary>Lets the host see what was replaced while it is still there.</summary>
    private async ValueTask ShowAsync(ImmutableArray<bool> backs)
    {
        if (tools.Seams.Wrote is not { } wrote)
        {
            return;
        }
        foreach ((int at, JournalPath path) in Stage.Paths.Index())
        {
            if (!backs[path.Unit] && (path.Before is not null || path.After is not null) && !path.Stands)
            {
                await wrote(new LandedFile(path.At, path.After is not null, path.Before is null ? null : ground.Own(at, LandingName.Aside))).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Brings the files, several at once. Units not begun once enough came are left to another batch; one whose file
    /// can't be had is left by itself; what would keep every file from coming ends it all.</summary>
    private async ValueTask<LandingAnswer> BringAsync()
    {
        long began = Stopwatch.GetTimestamp();
        long bytes = 0;
        bool[] begun = new bool[why.Length];
        Dictionary<int, Landing> brings = [];
        foreach ((int at, JournalRow row) in Stage.Rows.Index())
        {
            if (row.To is { } to && Stage.Paths[to.Path] is { After: not null, Stands: false })
            {
                brings[to.Path] = landings[at];
            }
        }
        bool Begins(int unit)
        {
            lock (begun)
            {
                later[unit] |= !begun[unit] && begun.Contains(true) && (Volatile.Read(ref bytes) >= tools.MostBytes || Stopwatch.GetElapsedTime(began) >= MostBringing);
                return begun[unit] = !later[unit] && why[unit] is null;
            }
        }
        try
        {
            await Parallel.ForEachAsync(brings.Order(Comparer<KeyValuePair<int, Landing>>.Create((one, other) => one.Key - other.Key)),
                new ParallelOptions { MaxDegreeOfParallelism = FilesAtOnce, CancellationToken = cancel }, async (one, token) =>
                {
                    int unit = Stage.Paths[one.Key].Unit;
                    if (!Begins(unit))
                    {
                        return;
                    }
                    (LeftWhy? not, long length) = await BringAsync(one.Key, one.Value, token).ConfigureAwait(false);
                    Interlocked.Add(ref bytes, length);
                    lock (begun)
                    {
                        why[unit] ??= not;
                    }
                }).ConfigureAwait(false);
            if (tools.Seams.InHand is { } inHand)
            {
                IReadOnlySet<string> edited = await inHand([.. Stage.Paths.Where(path => path.Before is not null).Select(path => path.At)]).ConfigureAwait(false);
                edited = new HashSet<string>(edited, DiskNames.Comparer);
                foreach (JournalPath path in Stage.Paths.Where(path => edited.Contains(path.At)))
                {
                    why[path.Unit] ??= LeftWhy.InHand;
                }
            }
        }
        catch (Exception failed) when (failed is IOException or UnauthorizedAccessException or TfvcFailure or OperationCanceledException)
        {
            Failure = failed;
            return new LandingAnswer(LandingSaid.Refused);
        }
        return new LandingAnswer(LandingSaid.Done, Left: [.. why.Select((not, unit) => not is not null || later[unit])]);
    }

    private async Task<(LeftWhy? Why, long Length)> BringAsync(int path, Landing landing, CancellationToken token)
    {
        try
        {
            return await ground.BringAsync(path, landing, contents!, token).ConfigureAwait(false);
        }
        catch (TfvcFailure none) when (none.Kind is TfvcFailureKind.Destroyed or TfvcFailureKind.Damaged)
        {
            return (none.Kind == TfvcFailureKind.Destroyed ? LeftWhy.Destroyed : LeftWhy.Damaged, 0);
        }
        catch (IOException held) when (LockFiles.HeldElsewhere(held))
        {
            return (LeftWhy.HeldByAnother, 0);
        }
        catch (Exception refused) when (refused is UnauthorizedAccessException or PathTooLongException or DirectoryNotFoundException or FileNotFoundException or FileStreamFailure
            || (refused is IOException disk && SystemFailures.IsReadOnlyDisk(disk)))
        {
            return (LeftWhy.Refused, 0);
        }
    }

    /// <summary>Tells the server that the rows to be lowered are not here, but for those another client got otherwise or
    /// checked out since they were planned: that is asked before, and after again, as it may have been between.</summary>
    private async ValueTask<LandingAnswer> LowerAsync(LandingRun run)
    {
        int[] rows = [.. Stage.Rows.Index().Where(row => run.IsLowered(run.Shape.Rows[row.Index])).Select(row => row.Index)];
        HashSet<int> left = [];
        bool isTold = false;
        bool IsTheirs(int row, HeldRow held) => (held.Change & ~landings[row].Change) != 0;
        int[] Going(int[] of, Func<int, LeftWhy?> whyNot)
        {
            foreach (int row in of)
            {
                if (whyNot(row) is { } not)
                {
                    left.Add(UnitOf(row));
                    why[UnitOf(row)] ??= not;
                }
            }
            return [.. of.Where(row => !left.Contains(UnitOf(row)))];
        }
        LandingAnswer lowered = await AskedAsync(async token =>
        {
            await HoldingAsync(rows.Select(row => Stage.Rows[row]), token).ConfigureAwait(false);
            ImmutableArray<RowStands> stands = Teller.Stands(Stage, has, pending);
            // One that is by neither of its names any more was renamed.
            int[] goes = Going(rows, row => !has.TryGetValue(Stage.Rows[row].ItemId, out HeldRow held) || IsTheirs(row, held) ? LeftWhy.CheckedOut : stands[row] != RowStands.From ? LeftWhy.EditedHere : null);
            if (goes.Length == 0)
            {
                return LandingSaid.Done;
            }
            Dictionary<int, HeldRow> had = new(has);
            HashSet<int> going = [.. goes];
            ImmutableArray<RowStands> gone = [.. run.Known.Select((known, row) => going.Contains(row) ? RowStands.Gone : known)];
            await tools.Server.HaveAsync(tools.Workspace, Teller.Updates(Stage, goes, run.Known, gone, has), token).ConfigureAwait(false);
            isTold = true;
            await PendingAsync(goes, token).ConfigureAwait(false);
            bool IsPending(int row) => IsTheirs(row, pending.GetValueOrDefault(Stage.Rows[row].ItemId));
            int[] stays = Going(goes, row => IsPending(row) ? LeftWhy.CheckedOut : null);
            // What another client put there meanwhile may be older than the version it was lowered from.
            async Task<bool> IsChanged(int row) => !IsPending(row) && Stage.Rows[row].From is { } from && Stage.Paths[from.Path].Before is not null
                && (await HeldAsync(() => ground.Look(from.Path, LandingName.Place, LandingPhase.Finding, wentBack: true)).ConfigureAwait(false)).Holds is not (LandingHolds.Before or LandingHolds.Nothing);
            Dictionary<int, HeldRow> back = [];
            foreach (int row in goes.Except(stays))
            {
                int item = Stage.Rows[row].ItemId;
                if (!await IsChanged(row).ConfigureAwait(false))
                {
                    back[item] = !IsPending(row) ? had[item] : pending[item].Local is null && (pending[item].Change & ChangeKinds.Rename) == 0 ? pending[item] with { Local = had[item].Local } : pending[item];
                }
            }
            await GiveBackAsync(back, token).ConfigureAwait(false);
            return LandingSaid.Done;
        }).ConfigureAwait(false);
        if (lowered.Said == LandingSaid.Refused && !isTold)
        {
            // It concerns those rows' units alone: the others go on.
            (Failure, lowered) = (null, new LandingAnswer(LandingSaid.Done));
            Going(rows, _ => LeftWhy.ServerRefused);
        }
        return lowered.Said == LandingSaid.Refused ? new LandingAnswer(LandingSaid.Lost) : lowered with { Left = [.. why.Select((_, unit) => left.Contains(unit))] };
    }

    /// <summary>Tells the server of items as it had them, or as who checked them out has them; of one that a rename took where
    /// nobody says it can't be told where it is.</summary>
    private async Task GiveBackAsync(IReadOnlyDictionary<int, HeldRow> rows, CancellationToken token)
    {
        LocalVersionUpdate[] back = [.. rows.Where(row => row.Value.Local is not null).OrderBy(row => row.Value.Local, StringComparer.Ordinal)
            .Select(row => new LocalVersionUpdate(row.Value.Item, row.Key, row.Value.Local, row.Value.Version))];
        await (back.Length == 0 ? Task.CompletedTask : tools.Server.HaveAsync(tools.Workspace, back, token)).ConfigureAwait(false);
    }

    /// <summary>Takes note of what is pending on some rows' items, each asked for by every name it may have: where that is, by
    /// its name at the server without it, and the version it was made on, whatever the workspace is told to have since.</summary>
    /// <param name="isAnywhere">Whether an item may have got a name nobody here knows, so that all that is pending is asked for.</param>
    private async Task PendingAsync(int[] rows, CancellationToken token, bool isAnywhere = false)
    {
        pending = [];
        ItemSpec[] asked = isAnywhere ? [new ItemSpec(ServerPaths.Root, RecursionType.Full)] : [.. rows.SelectMany(row => (IEnumerable<string?>)[Stage.Rows[row].From?.Item, Stage.Rows[row].To?.Item, has.GetValueOrDefault(Stage.Rows[row].ItemId).Item])
            .OfType<string>().Distinct(StringComparer.Ordinal).Select(item => new ItemSpec(item))];
        await (asked.Length == 0 ? Task.CompletedTask : tools.Server.PendingAsync(tools.Workspace, tools.Workspace, asked, downloads: false, (_, change) =>
        {
            string item = (change.Change & ChangeKinds.Rename) != 0 ? change.SourceServerItem ?? change.ServerItem : change.ServerItem;
            pending[change.ItemId] = new HeldRow(item, change.Local, change.Version, pending.GetValueOrDefault(change.ItemId).Change | change.Change);
            return ValueTask.CompletedTask;
        }, token)).ConfigureAwait(false);
    }

    private int UnitOf(int row) => Stage.Paths[(Stage.Rows[row].From ?? Stage.Rows[row].To)!.Path].Unit;

    private async ValueTask<LandingAnswer> AskAsync(LandingRun run)
    {
        LandingAnswer asked = await AskedAsync(async token =>
        {
            await HoldingAsync(Stage.Rows, token).ConfigureAwait(false);
            // One that was told to be gone is nobody's here, though another client has it checked out, maybe renamed since.
            int[] unsure = [.. Stage.Rows.Index().Where(row => has.TryGetValue(row.Item.ItemId, out HeldRow held) ? held.IsEdit : run.Resumed || row.Item.Lowers).Select(row => row.Index)];
            await PendingAsync(unsure, token, run.Resumed && unsure.Any(row => !has.ContainsKey(Stage.Rows[row].ItemId))).ConfigureAwait(false);
            return LandingSaid.Done;
        }).ConfigureAwait(false);
        return asked with { Rows = Teller.Stands(Stage, has, pending) };
    }

    /// <summary>Takes note of how the server has some rows, and of those it has nowhere.</summary>
    private async Task HoldingAsync(IEnumerable<JournalRow> rows, CancellationToken token)
    {
        Dictionary<int, HeldRow> held = [];
        HashSet<int> asked = [.. rows.Select(row => row.ItemId)];
        await tools.Server.WorkspaceItemsAsync(tools.Workspace, new ItemQuery(Teller.Asked(Stage, Stage.Rows.Where(row => asked.Contains(row.ItemId)))), (_, item) =>
        {
            held[item.ItemId] = new HeldRow(item.CommittedServerItem ?? item.ServerItem, item.Local, item.Changeset, item.Change);
            return ValueTask.CompletedTask;
        }, token).ConfigureAwait(false);
        foreach (int item in asked)
        {
            has.Remove(item);
            if (held.TryGetValue(item, out HeldRow one))
            {
                has.Add(item, one);
            }
        }
    }

    /// <summary>Tells the server of all rows at once, as it takes all or none; where it refuses, of half the units, and so on
    /// down to the ones it refuses, each of them once more, as what was against it may have been another's for a moment.
    /// What it took away is given back where another client checked it out since it was asked.</summary>
    private async ValueTask<LandingAnswer> TellAsync(LandingRun run)
    {
        ImmutableArray<RowStands> stands = run.Wanted;
        TfvcFailure? refusal = null;
        int refused = 0;
        async Task Tell(ArraySegment<IGrouping<int, int>> units, CancellationToken token, bool isAgain = false)
        {
            IReadOnlyList<LocalVersionUpdate> updates = Teller.Updates(Stage, units.SelectMany(unit => unit), run.Known, run.Wanted, has);
            try
            {
                await (updates.Count == 0 ? Task.CompletedTask : tools.Server.HaveAsync(tools.Workspace, updates, token)).ConfigureAwait(false);
            }
            catch (TfvcFailure fault) when (fault is { Kind: TfvcFailureKind.Fault, MayHaveRun: false, NoWorkspace: false } && refused < MostRefused)
            {
                if (units.Count > 1)
                {
                    await Tell(units[..(units.Count / 2)], token).ConfigureAwait(false);
                    await Tell(units[(units.Count / 2)..], token).ConfigureAwait(false);
                    return;
                }
                if (!isAgain)
                {
                    await Tell(units, token, isAgain: true).ConfigureAwait(false);
                    return;
                }
                after[units[0].Key] ??= LeftWhy.ServerRefused;
                (refusal, refused) = (fault, refused + 1);
                tools.Seams.Log?.Invoke($"TFVC: the server refuses {updates[0].ServerItem}: {fault.Message}");
                stands = [.. stands.Select((stand, row) => units[0].Contains(row) ? run.Known[row] : stand)];
            }
        }
        LandingAnswer told = await AskedAsync(async token =>
        {
            await Tell(Stage.Rows.Index().Select(row => row.Index).Where(row => run.Wanted[row] != run.Known[row]).GroupBy(UnitOf).ToArray(), token).ConfigureAwait(false);
            int[] taken = [.. stands.Index().Where(row => row.Item != run.Known[row.Index] && (row.Item == RowStands.Gone || run.Known[row.Index] == RowStands.To)).Select(row => row.Index)];
            if (taken.Length > 0)
            {
                await PendingAsync(taken, token).ConfigureAwait(false);
                HashSet<int> theirs = [.. taken.Where(row => pending.GetValueOrDefault(Stage.Rows[row].ItemId) is { IsEdit: true, Local: not null })];
                await GiveBackAsync(theirs.ToDictionary(row => Stage.Rows[row].ItemId, row => pending[Stage.Rows[row].ItemId]), token).ConfigureAwait(false);
                stands = [.. stands.Select((stand, row) => theirs.Contains(row) ? RowStands.Theirs : stand)];
            }
            return LandingSaid.Done;
        }).ConfigureAwait(false);
        told = told with { Rows = stands };
        Failure ??= run.Take(told).IsStopped ? refusal : null;
        return told;
    }

    /// <summary>Asks the server something that goes on for a while yet when the person no longer waits, as what it is told of
    /// has been done.</summary>
    private async ValueTask<LandingAnswer> AskedAsync(Func<CancellationToken, Task<LandingSaid>> ask)
    {
        using CancellationTokenSource ends = new();
        using CancellationTokenRegistration ended = cancel.Register(() => ends.CancelAfter(AfterCancel));
        try
        {
            return new LandingAnswer(await ask(ends.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException given)
        {
            Failure ??= given;
            return new LandingAnswer(LandingSaid.Lost);
        }
        catch (TfvcFailure failed)
        {
            Failure ??= failed;
            return new LandingAnswer(failed.MayHaveRun || failed.Kind != TfvcFailureKind.Fault ? LandingSaid.Lost : LandingSaid.Refused);
        }
    }

    private static readonly TimeSpan AfterCancel = TimeSpan.FromSeconds(10);
}

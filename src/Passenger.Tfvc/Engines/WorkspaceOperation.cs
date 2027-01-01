using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>One operation on a workspace's files, which no other may change until this is disposed. One thread at a time.</summary>
public sealed class WorkspaceOperation : IAsyncDisposable
{
    private readonly WorkspaceOperations of;
    private readonly WorkspaceLock held;
    private readonly LandingTools tools;
    private string? log;

    internal WorkspaceOperation(WorkspaceOperations of, WorkspaceLock held)
    {
        (this.of, this.held) = (of, held);
        tools = of.ToolsOf(Write);
    }

    /// <summary>What earlier operations left that can't be settled now, and why.</summary>
    public IReadOnlyList<(HeldPath Path, Exception Why)> Unsettled { get; private set; } = [];

    /// <summary>Looks at the disk and works out in what order all of it can be landed, and what has to be left. A folder of
    /// the workspace's that is gone or empty though it has items there may be a disk that isn't mounted: all in it is left
    /// (<see cref="LeftWhy.Away"/>), or it would be landed beneath. Only where that isn't plain is the server asked.</summary>
    /// <param name="isEmptied">Whether the person said that it is so by their own hand.</param>
    public async Task<LandingPlan> PlanAsync(IReadOnlyList<Landing> landings, Mappings mappings, CancellationToken cancel, bool isEmptied = false)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        (string Top, bool IsMissing, bool IsHad)[] bare = DiskSights.BareOf(landings, mappings);
        List<string> away = [];
        foreach ((string top, bool _, bool isHad) in isEmptied ? [] : bare)
        {
            if (isHad || await IsHadAsync(top, mappings, cancel).ConfigureAwait(false))
            {
                away.Add(top);
            }
        }
        LandingPlan plan = LandingPlanner.Plan(landings, DiskSights.Of(landings, mappings, of.Journal.Read(), [.. away], cancel));
        return new LandingPlan(plan.Units, plan.Left) { Tops = [.. mappings.Tops], Making = [.. bare.Where(one => one.IsMissing).Select(one => one.Top).Except(away)] };
    }

    /// <summary>Whether the workspace has any item in one of its folders, as the server says.</summary>
    private async Task<bool> IsHadAsync(string top, Mappings mappings, CancellationToken cancel)
    {
        bool isHad = false;
        string told = mappings.ToldOf(top) ?? top;
        await tools.Server.WorkspaceItemsAsync(tools.Workspace, new ItemQuery([new ItemSpec(told, RecursionType.OneLevel)]), (_, item) =>
        {
            isHad |= item.Local is { } local && DiskSights.IsIn(local, item.Type, told);
            return ValueTask.CompletedTask;
        }, cancel).ConfigureAwait(false);
        return isHad;
    }

    /// <summary>Lands a plan, some hundred files at a time, each batch done and told before the next is begun. What can't be
    /// landed is left as it is and said; what ends it all, a server or disk that fails or <paramref name="cancel"/>, is in
    /// the report beside what was landed before.</summary>
    public async Task<LandingReport> LandAsync(LandingPlan plan, ContentWriter contents, CancellationToken cancel)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        List<Landing> landed = [];
        List<LandingLeft> left = [];
        HashSet<string> staying = new(PathNames.Comparer);
        void Leave(LandingLeft one)
        {
            left.Add(one);
            for (string? above = Path.GetDirectoryName((one.Landing.From ?? one.Landing.To)!.Local); above is not null && staying.Add(above); above = Path.GetDirectoryName(above))
            {
            }
        }
        foreach (LandingLeft one in plan.Left)
        {
            Leave(one);
        }
        LinkedList<LandingUnit> waiting = new(plan.Units);
        HashSet<string> leaving = new(plan.Units.SelectMany(unit => unit.Paths).Where(path => path.Folder == false).Select(path => path.At), PathNames.Comparer);
        Exception? ended = null;
        while (waiting.Count > 0 && ended is null)
        {
            if (cancel.IsCancellationRequested)
            {
                ended = new OperationCanceledException(cancel);
                break;
            }
            ImmutableArray<LandingUnit> units = Taken(waiting, unit => unit.Paths.Any(path => path.Folder == false && staying.Contains(path.At)), Leave);
            if (units.IsEmpty)
            {
                break;
            }
            LandingBatch batch;
            try
            {
                batch = new LandingBatch(tools, StageOf(units, plan.Tops, plan.Making, leaving), [.. units.SelectMany(unit => unit.Landings)], contents, cancel);
            }
            catch (Exception refused) when (refused is IOException or UnauthorizedAccessException or TfvcJournalFailure)
            {
                ended = refused;
                break;
            }
            LandingRun run = await LandingBatch.RunAsync(LandingRun.Start(new JournalBatch(batch.Stage).Shape), of.Through(batch)).ConfigureAwait(false);
            ended = run.IsStopped ? batch.WhyStopped : batch.Failure;
            bool isLanded = of.Journal.Read().Batch(batch.Stage.Id) is { Last: LandingLine.Landed or LandingLine.Done };
            for (int unit = units.Length - 1; unit >= 0; unit--)
            {
                if (batch.WhyOf(unit, run.Backs[unit]) is { } why)
                {
                    foreach (Landing landing in units[unit].Landings)
                    {
                        Leave(new LandingLeft(landing, why));
                    }
                }
                else if (batch.IsLater(unit))
                {
                    waiting.AddFirst(units[unit]);
                }
                else if (isLanded && !run.Backs[unit])
                {
                    landed.AddRange(units[unit].Landings);
                }
            }
        }
        return new LandingReport(landed, left, ended);
    }

    /// <summary>Lets others have the workspace. What is not settled is theirs to settle.</summary>
    public ValueTask DisposeAsync()
    {
        held.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The next units a batch holds: one of any size, or several of no more files than
    /// <see cref="WorkspaceOperations.MostFiles"/>. Folders that go wait until it is known what became of the files in them:
    /// one that still holds a file left in it is left too, or the server would take it for gone.</summary>
    private ImmutableArray<LandingUnit> Taken(LinkedList<LandingUnit> waiting, Func<LandingUnit, bool> isHolding, Action<LandingLeft> leave)
    {
        ImmutableArray<LandingUnit>.Builder taken = ImmutableArray.CreateBuilder<LandingUnit>();
        for (int files = 0; waiting.First is { Value: { } next } && (files == 0 || (files + next.Paths.Length <= of.MostFiles && next.IsGoing == taken[0].IsGoing)); waiting.RemoveFirst())
        {
            if (next.IsGoing && isHolding(next))
            {
                foreach (Landing landing in next.Landings)
                {
                    leave(new LandingLeft(landing, LeftWhy.InTheWay));
                }
                continue;
            }
            taken.Add(next);
            files += next.Paths.Length;
        }
        return taken.ToImmutable();
    }

    /// <summary>A batch of units as the journal names it. Each path's own files lie in the nearest folder that is there and
    /// stays, so that none has to be made before its paths are claimed, and none is in the way of a folder that goes.</summary>
    internal static StageLine StageOf(ImmutableArray<LandingUnit> units, ImmutableArray<string> tops, ImmutableArray<string> making, IReadOnlySet<string> leaving)
    {
        ImmutableArray<JournalPath>.Builder paths = ImmutableArray.CreateBuilder<JournalPath>();
        ImmutableArray<JournalRow>.Builder rows = ImmutableArray.CreateBuilder<JournalRow>();
        Dictionary<string, int> homes = new(PathNames.Comparer);
        Dictionary<string, string> near = new(PathNames.Comparer);
        HashSet<string> used = new(PathNames.Comparer);
        string Near(string folder)
        {
            if (!near.TryGetValue(folder, out string? home))
            {
                near.Add(folder, home = used.Contains(folder) || (!leaving.Contains(folder) && Directory.Exists(folder)) ? folder : Near(Path.GetDirectoryName(folder)!));
            }
            return home;
        }
        foreach ((int unit, LandingUnit one) in units.Index())
        {
            int first = paths.Count;
            foreach (JournalPath path in one.Paths)
            {
                string top = tops.First(top => PathNames.Within(path.At, top));
                // A file mapped by itself is a top too, and lies in a folder that isn't the workspace's.
                string folder = path.Folder is null && PathNames.Same(path.At, top) ? Path.GetDirectoryName(top)! : top;
                if (used.Add(top) && !Directory.Exists(folder))
                {
                    Directory.CreateDirectory(making.Contains(top, PathNames.Comparer) ? folder : throw new TfvcJournalFailure(TfvcJournalFailureKind.Away, TfvcWords.JournalAway(folder)));
                }
                string home = PathNames.Same(path.At, folder) ? folder : Near(Path.GetDirectoryName(path.At)!);
                if (!homes.TryGetValue(home, out int number))
                {
                    homes.Add(home, number = homes.Count);
                }
                paths.Add(path with { Unit = unit, Home = number, Had = path.Before is null ? null : DiskGround.StampOf(path.At) });
            }
            JournalHad? Shifted(JournalHad? had) => had is null ? null : had with { Path = had.Path + first };
            rows.AddRange(one.Rows.Select(row => row with { From = Shifted(row.From), To = Shifted(row.To) }));
        }
        return new StageLine(Guid.NewGuid().ToString("N")[..16], [.. used], [.. homes.OrderBy(home => home.Value).Select(home =>
        {
            FileNumber number = FileIdentity.At(home.Key) ?? default;
            return new JournalHome(home.Key, number.Volume, number.Number);
        })], paths.ToImmutable(), rows.ToImmutable());
    }

    /// <summary>Settles what earlier operations left, the oldest first. A server that fails is thrown, as nothing new is
    /// begun before it heard of what was; what the disk refuses stays, and nothing else may touch its files.</summary>
    internal async Task SettleAsync(CancellationToken cancel)
    {
        JournalState state = Write(_ => null);
        List<(HeldPath, Exception)> unsettled = [];
        foreach (JournalBatch batch in of.IsLookedBack ? [.. state.Open] : LookedBack(state))
        {
            LandingBatch hands = new(tools, batch, cancel);
            LandingRun run = await LandingBatch.RunAsync(LandingRun.Resume(batch.Shape, batch.Last, batch.Backs, Write(_ => null).EditedIn(batch)), of.Through(hands)).ConfigureAwait(false);
            if (!run.IsStopped)
            {
                continue;
            }
            Exception why = hands.WhyStopped;
            if (why is not (IOException or UnauthorizedAccessException or TfvcJournalFailure { Kind: TfvcJournalFailureKind.Away }))
            {
                ExceptionDispatchInfo.Throw(why);
            }
            JournalBatch now = of.Journal.Read().Batch(batch.Id) ?? batch;
            unsettled.AddRange(now.Paths.Where(path => !now.Backs[path.Unit]).Select(path => (new HeldPath(path.At, WorkspaceOperations.WhyHeld(now), now.Id), why)));
        }
        Unsettled = unsettled;
        of.Journal.Tidy();
        log = of.Journal.Read().Begun?.Log;
    }

    /// <summary>Settles on the disk alone the batches that are in some files' way, as their process ended: the server is told
    /// by the next operation.</summary>
    internal async Task SettleDiskAsync(IReadOnlyList<EditedPath> files)
    {
        JournalState state = Write(_ => null);
        foreach (JournalBatch batch in state.Batches.Where(batch => files.Any(file => batch.Claims(file.At))))
        {
            LandingBatch hands = new(tools, batch, CancellationToken.None);
            LandingRun run = await LandingBatch.RunAsync(LandingRun.Resume(batch.Shape, batch.Last, batch.Backs, state.EditedIn(batch)), of.Through(hands), run => run.Phase > LandingPhase.Deciding).ConfigureAwait(false);
            if (run.IsStopped)
            {
                ExceptionDispatchInfo.Throw(hands.WhyStopped);
            }
        }
    }

    /// <summary>The batches to settle, and with them the last ones done of which the disk lost something since, as a power
    /// cut may do: taken up again as if they had ended in their midst.</summary>
    private IReadOnlyList<JournalBatch> LookedBack(JournalState state)
    {
        HashSet<string> since = new(state.Edits.Keys, PathNames.Comparer);
        bool isAway = false;
        foreach (JournalBatch batch in state.Batches.Reverse())
        {
            if (batch is { Last: LandingLine.Done, IsOpen: false })
            {
                bool[] kept = [.. batch.Backs];
                DiskGround ground = new(batch.Stage, tools.Kept) { Brought = batch.Brought };
                foreach ((int at, JournalPath path) in batch.Paths.Index())
                {
                    kept[path.Unit] |= since.Contains(path.At);
                }
                bool[] lost = [.. kept.Select(_ => false)];
                foreach ((int at, JournalPath path) in batch.Paths.Index())
                {
                    bool? isLost = kept[path.Unit] ? false : ground.IsLost(at);
                    lost[path.Unit] |= isLost == true;
                    isAway |= isLost is null;
                }
                if (lost.Contains(true))
                {
                    state = Write(now => now.Batch(batch.Id) is null ? null : new ClaimLine(batch.Id, [.. lost.Index().Where(one => !one.Item).Select(one => one.Index)], batch.Brought));
                }
            }
            since.UnionWith(batch.Paths.Select(path => path.At));
        }
        // Only now, as all that was lost is claimed again: had that failed, the next operation would look once more.
        of.IsLookedBack = !isAway;
        return [.. state.Open];
    }

    /// <summary>Writes to the journal as long as this still has the workspace: what it wrote before must be there, and the
    /// lock be the one it took.</summary>
    private JournalState Write(Func<JournalState, JournalLine?> next)
    {
        JournalState written = of.Journal.Write(state =>
        {
            if (!held.IsHeld || (log is not null && state.Begun?.Log != log))
            {
                throw new TfvcJournalFailure(TfvcJournalFailureKind.Replaced, TfvcWords.JournalReplaced);
            }
            return next(state);
        });
        log ??= written.Begun?.Log;
        return written;
    }
}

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
    /// <param name="emptied">Those of an earlier plan's <see cref="LandingPlan.Away"/> that the person said are so by their
    /// own hand.</param>
    public async Task<LandingPlan> PlanAsync(IReadOnlyList<Landing> landings, Mappings mappings, CancellationToken cancel, IReadOnlyCollection<string>? emptied = null)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        FolderSights sights = new(mappings);
        (LandingFolder Folder, bool IsBare, bool IsHad)[] folders = sights.Of(landings);
        HashSet<string> own = new(emptied ?? [], PathNames.Comparer);
        List<string> away = [];
        foreach ((LandingFolder folder, bool isBare, bool isHad) in folders)
        {
            if (isBare && !own.Contains(folder.Top) && (isHad || await IsHadAsync(folder.Top, mappings, sights, cancel).ConfigureAwait(false)))
            {
                away.Add(folder.Top);
            }
        }
        LandingPlan plan = LandingPlanner.Plan(landings, DiskSights.Of(landings, mappings, of.Journal.Read(), away, cancel));
        return new LandingPlan(plan.Units, plan.Left) { Away = away, Folders = [.. folders.Select(one => one.Folder)], Mapped = mappings.Mapped };
    }

    /// <summary>Whether the workspace has any item in one of its folders, as the server says: all there are may lie deep in it,
    /// which is asked only where none lies right in it.</summary>
    private async Task<bool> IsHadAsync(string top, Mappings mappings, FolderSights sights, CancellationToken cancel)
    {
        bool isHad = false;
        foreach (RecursionType depth in (RecursionType[])[RecursionType.OneLevel, RecursionType.Full])
        {
            await tools.Server.WorkspaceItemsAsync(tools.Workspace, new ItemQuery([new ItemSpec(mappings.ToldOf(top) ?? top, depth)]), (_, item) =>
            {
                isHad = isHad || sights.IsHad(top, item);
                return ValueTask.CompletedTask;
            }, cancel).ConfigureAwait(false);
            if (isHad)
            {
                break;
            }
        }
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
        Dictionary<string, LandingFolder> folders = plan.Folders.ToDictionary(folder => folder.Top, PathNames.Comparer);
        LandingTops tops = new(folders.Keys);
        HashSet<string> unmade = Made(folders, tops, plan.Units);
        LinkedList<LandingUnit> waiting = [];
        foreach (LandingUnit unit in plan.Units)
        {
            if (unmade.Count > 0 && unit.Paths.Any(path => tops.Around(path.At).Any(unmade.Contains)))
            {
                foreach (Landing landing in unit.Landings)
                {
                    Leave(new LandingLeft(landing, LeftWhy.Refused));
                }
            }
            else
            {
                waiting.AddLast(unit);
            }
        }
        // The one disk a unit is on, 0 where it doesn't say; null for one on several.
        ulong? DiskOf(LandingUnit unit) => unit.Paths.Select(path => tops.Around(path.At).Select(top => folders[top].Number?.Volume).FirstOrDefault(disk => disk is not null) ?? 0).Distinct().Take(2).ToArray() is [ulong only] ? only : null;
        HashSet<string> leaving = new(plan.Units.SelectMany(unit => unit.Paths).Where(path => path.Folder == false).Select(path => path.At), PathNames.Comparer);
        Exception? ended = null;
        while (waiting.Count > 0 && ended is null)
        {
            if (cancel.IsCancellationRequested)
            {
                ended = new OperationCanceledException(cancel);
                break;
            }
            ImmutableArray<LandingUnit> units = Taken(waiting, unit => unit.Paths.Any(path => path.Folder == false && staying.Contains(path.At)), DiskOf, Leave);
            if (units.IsEmpty)
            {
                break;
            }
            LandingBatch batch;
            try
            {
                batch = new LandingBatch(tools, StageOf(units, folders, leaving, plan.Mapped), [.. units.SelectMany(unit => unit.Landings)], contents, cancel);
            }
            catch (Exception refused) when (refused is IOException or UnauthorizedAccessException or TfvcJournalFailure)
            {
                ended = refused;
                break;
            }
            LandingRun first = await LandingBatch.RunAsync(LandingRun.Start(new JournalBatch(batch.Stage).Shape), of.Through(batch)).ConfigureAwait(false);
            LandingRun run = await LandingBatch.RunAsync(batch.Again(first), of.Through(batch)).ConfigureAwait(false);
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
                else if (batch.IsLater(unit) || (run.Backs[unit] && !first.Backs[unit]))
                {
                    // One the first run never came to was given up by the second.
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
    /// <see cref="WorkspaceOperations.MostFiles"/>, all on one disk, as one that goes away holds up all of its batch. Folders
    /// that go wait until it is known what became of the files in them: one that still holds a file left in it is left too,
    /// or the server would take it for gone.</summary>
    private ImmutableArray<LandingUnit> Taken(LinkedList<LandingUnit> waiting, Func<LandingUnit, bool> isHolding, Func<LandingUnit, ulong?> diskOf, Action<LandingLeft> leave)
    {
        ImmutableArray<LandingUnit>.Builder taken = ImmutableArray.CreateBuilder<LandingUnit>();
        bool IsBeside(LandingUnit next) => next.IsGoing == taken[0].IsGoing && diskOf(next) is { } disk && disk == diskOf(taken[0]);
        for (int files = 0; waiting.First is { Value: { } next } && (files == 0 || (files + next.Paths.Length <= of.MostFiles && IsBeside(next))); waiting.RemoveFirst())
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
    /// <param name="folders">Those of the workspace's that are landed in, by what is mapped; one that is there by now is told.</param>
    private StageLine StageOf(ImmutableArray<LandingUnit> units, Dictionary<string, LandingFolder> folders, IReadOnlySet<string> leaving, LandingTops mapped)
    {
        LandingTops tops = new(folders.Keys);
        ImmutableArray<JournalPath>.Builder paths = ImmutableArray.CreateBuilder<JournalPath>();
        ImmutableArray<JournalRow>.Builder rows = ImmutableArray.CreateBuilder<JournalRow>();
        Dictionary<string, int> homes = new(PathNames.Comparer);
        Dictionary<string, string> near = new(PathNames.Comparer);
        HashSet<string> used = new(PathNames.Comparer);
        // Folders that stay whatever becomes of their items: a disk's own, and those in no other.
        HashSet<string> staying = new(PathNames.Comparer);
        string Near(string folder)
        {
            if (staying.Contains(folder))
            {
                return folder;
            }
            if (!near.TryGetValue(folder, out string? home))
            {
                // One in a folder that goes does so too, though nobody says it, unless it is where a disk is mounted.
                string above = Path.GetDirectoryName(folder)!;
                home = Near(above);
                near.Add(folder, home = Directory.Exists(folder) && ((PathNames.Same(home, above) && !leaving.Contains(folder)) || of.Mounts(folder)) ? folder : home);
            }
            return home;
        }
        foreach ((int unit, LandingUnit one) in units.Index())
        {
            int first = paths.Count;
            foreach (JournalPath path in one.Paths)
            {
                LandingFolder? outer = null;
                foreach (string top in tops.Around(path.At).Reverse())
                {
                    LandingFolder folder = used.Add(top) ? folders[top] = Reached(folders[top], tops, isInAnother: outer is not null) : folders[top];
                    if (outer is null || (folder.Number is { } number && number.Volume != outer.Number?.Volume))
                    {
                        staying.Add(folder.At);
                    }
                    outer ??= folder;
                }
                string home = PathNames.Same(path.At, outer!.At) ? outer.At : Near(Path.GetDirectoryName(path.At)!);
                if (!homes.TryGetValue(home, out int at))
                {
                    homes.Add(home, at = homes.Count);
                }
                paths.Add(path with { Unit = unit, Home = at, Had = path.Before is null ? null : DiskGround.StampOf(path.At), Born = path.Before is null ? null : FileIdentity.BornAt(path.At) });
            }
            JournalHad? Shifted(JournalHad? had) => had is null ? null : had with { Path = had.Path + first };
            rows.AddRange(one.Rows.Select(row => row with { From = Shifted(row.From), To = Shifted(row.To) }));
        }
        return new StageLine(Guid.NewGuid().ToString("N")[..16], [.. mapped.All], [.. homes.OrderBy(home => home.Value).Select(home =>
        {
            FileNumber number = tops.NumberOf(home.Key) ?? default;
            return new JournalHome(home.Key, number.Volume, number.Number);
        })], paths.ToImmutable(), rows.ToImmutable());
    }

    /// <summary>Makes those of the workspace's folders that aren't there, lie in no other and are landed in, before the files are
    /// put into batches: only then is it known which disk each is on. Answers those that can't be made, as where a drive isn't
    /// there.</summary>
    private static HashSet<string> Made(Dictionary<string, LandingFolder> folders, LandingTops tops, ImmutableArray<LandingUnit> units)
    {
        HashSet<string> making = new(folders.Values.Where(folder => folder.IsMaking && tops.IsOutermost(folder.Top)).Select(folder => folder.Top), PathNames.Comparer);
        HashSet<string> unmade = new(PathNames.Comparer);
        foreach (string top in making.Count == 0 ? [] : units.SelectMany(unit => unit.Paths).SelectMany(path => tops.Around(path.At)).Where(making.Remove))
        {
            try
            {
                folders[top] = Reached(folders[top], tops, isInAnother: false);
            }
            catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
            {
                unmade.Add(top);
            }
        }
        return unmade;
    }

    /// <summary>One of the workspace's folders as something is about to be landed in it: made, where it was to be, or the very
    /// one that was there as the landing was planned. What stands in the place of a disk that went is another.</summary>
    /// <param name="isInAnother">Whether it lies in another, in which the landing makes it as any folder.</param>
    private static LandingFolder Reached(LandingFolder folder, LandingTops tops, bool isInAnother)
    {
        if (folder.IsMaking && isInAnother && !Directory.Exists(folder.At))
        {
            return folder;
        }
        if (folder.IsMaking)
        {
            Directory.CreateDirectory(folder.At);
            return folder with { Number = tops.NumberOf(folder.At), IsMaking = false };
        }
        return Directory.Exists(folder.At) && (folder.Number is not { } was || tops.NumberOf(folder.At) == was)
            ? folder : throw new TfvcJournalFailure(TfvcJournalFailureKind.Away, TfvcWords.JournalAway(folder.At));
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
            LandingRun run = await LandingBatch.RunAsync(LandingRun.Resume(batch.Shape, batch.Last, batch.Backs, Write(_ => null).KeptFrom(batch)), of.Through(hands)).ConfigureAwait(false);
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
            LandingRun run = await LandingBatch.RunAsync(LandingRun.Resume(batch.Shape, batch.Last, batch.Backs, state.KeptFrom(batch)), of.Through(hands), run => run.Phase > LandingPhase.Deciding).ConfigureAwait(false);
            if (run.IsStopped)
            {
                ExceptionDispatchInfo.Throw(hands.WhyStopped);
            }
        }
    }

    /// <summary>Looks back at the last batches done, and asks no server: for a file that is checked out before any operation.</summary>
    internal void LookBack() => LookedBack(Write(_ => null));

    /// <summary>The batches to settle, and with them the last ones done of which the disk lost something since, as a power
    /// cut may do: taken up again as if they had ended in their midst. One that is taken up so, or still is, says what becomes
    /// of its files; any other hides nothing that an older one lost, as it did nothing to them, or that is lost too.</summary>
    private IReadOnlyList<JournalBatch> LookedBack(JournalState state)
    {
        HashSet<string> since = new(state.Edits.Keys, PathNames.Comparer);
        bool isAway = false;
        foreach (JournalBatch batch in state.Batches.Reverse())
        {
            bool[] taken = [.. batch.Backs.Select(back => !back && batch.Last is (LandingLine.Claim or LandingLine.Landed))];
            if (batch.Last == LandingLine.Done)
            {
                bool[] kept = [.. batch.Backs];
                DiskGround ground = new(batch.Stage, tools.Kept) { Brought = batch.Brought, Litter = batch.Litter, IsDone = true };
                foreach ((int at, JournalPath path) in batch.Paths.Index())
                {
                    kept[path.Unit] |= since.Contains(path.At);
                }
                foreach ((int at, JournalPath path) in batch.Paths.Index())
                {
                    bool? isLost = kept[path.Unit] ? false : ground.IsLost(at);
                    taken[path.Unit] |= isLost == true;
                    isAway |= isLost is null;
                }
                if (taken.Contains(true))
                {
                    state = Write(now => now.Batch(batch.Id) is null ? null : new ClaimLine(batch.Id, [.. taken.Index().Where(one => !one.Item).Select(one => one.Index)], batch.Brought));
                }
            }
            since.UnionWith(batch.Paths.Where(path => taken[path.Unit]).Select(path => path.At));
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

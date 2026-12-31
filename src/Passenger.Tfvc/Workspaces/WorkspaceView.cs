namespace Passenger.Tfvc;

/// <summary>How a workspace stands for a folder opened in it, unchanging: the last reading of its server, and what the disk
/// says beside it.</summary>
/// <param name="Loose">The files that are not what the workspace has of them though nothing is pending on them, in the
/// order of their server paths.</param>
/// <param name="Doubted">Whether something was found on the disk since that the reading doesn't account for, so the server
/// is worth asking before its turn comes.</param>
public sealed record WorkspaceState(WorkspaceReading Reading, IReadOnlyList<LooseItem> Loose, bool Doubted)
{
    /// <summary>Whether another says the same, whenever it was read.</summary>
    public bool Says(WorkspaceState other) => Reading.Says(other.Reading) && Loose.SequenceEqual(other.Loose);
}

/// <summary>Follows a server workspace for a folder opened in it: how the last start left it, how its server says it stands,
/// and the disk beside both. Any thread but the window's may ask; what one ask finds the next begins with, and a server
/// that is slow to answer keeps no look at the disk waiting.</summary>
public sealed class WorkspaceView(WorkspaceName workspace, string folder, Guid collection, KeptReadings kept, TimeProvider clock)
{
    private readonly SemaphoreSlim turn = new(1);
    private volatile WorkspaceState? state;
    private DiskLook? look;

    /// <summary>The items asked about for being doubted whose doubt the server's answer did not end.</summary>
    private HashSet<string> answered = new(ServerPaths.Comparer);
    private int hashed;

    public WorkspaceState? State => state;

    /// <summary>How many files' contents were read so far.</summary>
    public int Hashed => Volatile.Read(ref hashed);

    /// <summary>Begins with the last reading an earlier start kept, if there is one: false where there is none.</summary>
    public async Task<bool> BeginAsync(CancellationToken cancel)
    {
        if (kept.Read(collection, workspace, folder) is not { } reading)
        {
            return false;
        }
        await InTurnAsync(() => state is null ? Look(reading, null, cancel) : state, cancel).ConfigureAwait(false);
        return true;
    }

    /// <summary>Asks the server how the workspace stands, all of it where <paramref name="anew"/>, and looks at the disk
    /// where that says otherwise than before. A <see cref="TfvcFailure"/> leaves the state as it was.</summary>
    public async Task<WorkspaceState> ReadAsync(TfvcServer server, bool anew, CancellationToken cancel)
    {
        (WorkspaceState? before, string[] seen, string[]? doubted) = await InTurnAsync<(WorkspaceState?, string[], string[]?)>(() =>
            (state, [.. Doubts()], anew ? null : [.. Doubts().Except(answered, ServerPaths.Comparer)]), cancel).ConfigureAwait(false);
        WorkspaceReading reading = await WorkspaceReading.ReadAsync(server, workspace, folder, before?.Reading, doubted, clock.GetUtcNow(), cancel).ConfigureAwait(false);
        WorkspaceState now = await InTurnAsync(() =>
        {
            // What the disk came to say while the server was asked may be newer than its answer, so it is still to be asked about.
            string[] since = [.. Doubts().Except(seen, ServerPaths.Comparer)];
            WorkspaceState found = Look(reading, before is null || anew || reading.Asked is null ? null : Touched(before.Reading, reading, [.. doubted ?? [], .. since]), cancel);
            answered = new HashSet<string>(Doubts().Except(since, ServerPaths.Comparer), ServerPaths.Comparer);
            return state = found with { Doubted = Doubts().Any(item => !answered.Contains(item)) };
        }, cancel).ConfigureAwait(false);
        if (reading.Local)
        {
            kept.Forget(collection, workspace, folder);
        }
        else
        {
            kept.Keep(collection, folder, reading);
        }
        return now;
    }

    /// <summary>Looks at what something wrote, made or removed at these paths, files or folders, or at everything where they
    /// are null; asks no server.</summary>
    public Task LookAsync(IReadOnlyCollection<string>? changed, CancellationToken cancel) =>
        InTurnAsync(() => state is { } stands ? Look(stands.Reading, changed, cancel) : null, cancel);

    /// <summary>Forgets what was kept of it, for a workspace the server no longer has.</summary>
    public void Forget() => kept.Forget(collection, workspace, folder);

    /// <summary>The disk beside a reading: all of the folder where <paramref name="changed"/> is null, else those paths alone.</summary>
    private WorkspaceState Look(WorkspaceReading reading, IReadOnlyCollection<string>? changed, CancellationToken cancel)
    {
        DiskLook at = look is { } standing && state?.Reading == reading ? standing : new DiskLook(reading, folder);
        int before = at.Hashed;
        IReadOnlyList<LooseItem> loose = changed is null || state is null ? at.Whole(cancel) : at.Again(state.Loose, changed, cancel);
        Interlocked.Add(ref hashed, at.Hashed - before);
        look = at;
        string[] doubts = [.. loose.Select(item => item.Held.Path), .. at.Behind];
        answered.IntersectWith(doubts);
        return state = new WorkspaceState(reading, loose, doubts.Any(item => !answered.Contains(item)));
    }

    /// <summary>The items the disk says otherwise of than the reading.</summary>
    private IEnumerable<string> Doubts() => (state?.Loose ?? []).Select(item => item.Held.Path).Concat(look?.Behind ?? []);

    /// <summary>Where on this machine one reading may say otherwise than the one before.</summary>
    private static IReadOnlyCollection<string> Touched(WorkspaceReading before, WorkspaceReading now, IReadOnlyCollection<string> doubted)
    {
        HashSet<PendingItem> moved = [.. before.Pending];
        moved.SymmetricExceptWith(now.Pending);
        return [.. moved.SelectMany(change => new[] { change.Item, change.Source }).Concat(doubted).Concat((now.Asked ?? []).Select(spec => spec.Item))
            .OfType<string>().Distinct(ServerPaths.Comparer).Select(item => now.Mappings.LocalOf(item)).OfType<string>()];
    }

    private async Task<T> InTurnAsync<T>(Func<T> work, CancellationToken cancel)
    {
        await turn.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return work();
        }
        finally
        {
            turn.Release();
        }
    }
}

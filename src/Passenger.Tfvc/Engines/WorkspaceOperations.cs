using System.Collections.Immutable;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Why a file of a workspace is not to be changed by anything else just now.</summary>
public enum HeldWhy
{
    /// <summary>It is being replaced, or was as its process ended.</summary>
    Landing,

    /// <summary>It was replaced, and the server isn't told yet.</summary>
    Untold,

    /// <summary>The person checked it out.</summary>
    CheckedOut,
}

/// <param name="Operation">What <see cref="WorkspaceOperations.ForgetAsync"/> takes; null for a file checked out.</param>
public sealed record HeldPath(string At, HeldWhy Why, string? Operation);

/// <summary>All that changes the files of one workspace here, one operation at a time across every Passenger: none leaves a
/// file half written, loses a byte that neither the server nor the kept files have, or tells the server of a version that
/// isn't there, however it ends. What it was doing is in a journal beside its locks, and settled by the next. Nothing here
/// is for the window's thread.</summary>
/// <param name="journals">The folder of all workspaces' journals, the person's alone and never a cache's.</param>
public sealed class WorkspaceOperations(string journals, TfvcServer server, WorkspaceName workspace, LandingSeams seams)
{
    private static readonly TimeSpan BetweenLooks = TimeSpan.FromMilliseconds(20);

    private readonly JournalFile journal = new(Path.Join(journals, FolderOf(server.InstanceId, workspace)), server.InstanceId, workspace);

    /// <summary>What stands between a batch's decisions and its hands, for a test that stops it there.</summary>
    internal Func<ILandingHands, ILandingHands> Through { get; set; } = hands => hands;

    /// <summary>What reads a file that is checked out, for a test that does something else meanwhile.</summary>
    internal Func<string, Md5?> Hashes { get; set; } = HashOf;

    /// <summary>Whether something is mounted at a folder, as no test can mount anything.</summary>
    internal Func<string, bool> Mounts { get; set; } = FileIdentity.IsMounted;

    /// <summary>How many files and bytes a batch holds.</summary>
    internal int MostFiles { get; set; } = 400;

    internal long MostBytes { get; set; } = 64L << 20;

    internal TimeSpan MostWaiting { get; set; } = TimeSpan.FromSeconds(2);

    internal DiskRenames Renames { get; set; } = DiskRenames.Real;

    internal JournalFile Journal => journal;

    internal DiskFlushes Flushes
    {
        get => journal.Flushes;
        set => journal.Flushes = value;
    }

    /// <summary>Whether the last batches done were looked back at: whoever has the workspace does that once, as a power cut
    /// that took some of it back ended every process.</summary>
    internal bool IsLookedBack { get; set; }

    private static string FolderOf(Guid collection, WorkspaceName workspace) =>
        FileNames.Safe(workspace.Name) + "-" + FileNames.Hash($"{collection:N}|{workspace.Name}|{workspace.Owner}".ToUpperInvariant(), 16);

    /// <summary>Waits until no other operation has the workspace, and settles what earlier ones left: what can't be, as its
    /// disk isn't there, is in <see cref="WorkspaceOperation.Unsettled"/>.</summary>
    public async Task<WorkspaceOperation> BeginAsync(CancellationToken cancel)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        WorkspaceOperation operation = new(this, await WorkspaceLock.TakeAsync(journal, cancel).ConfigureAwait(false));
        try
        {
            await operation.SettleAsync(cancel).ConfigureAwait(false);
            return operation;
        }
        catch
        {
            await operation.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The files nothing else may change now, and why.</summary>
    public async Task<IReadOnlyList<HeldPath>> HeldAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        JournalState state = journal.Read();
        return [.. state.Batches.Where(batch => batch.Last is LandingLine.Claim or LandingLine.Landed)
                .SelectMany(batch => batch.Paths.Where(path => !batch.Backs[path.Unit]).Select(path => new HeldPath(path.At, WhyHeld(batch), batch.Id))),
            .. state.Edits.Values.Select(edit => new HeldPath(edit.At, HeldWhy.CheckedOut, null))];
    }

    internal static HeldWhy WhyHeld(JournalBatch batch) => batch.Last == LandingLine.Claim ? HeldWhy.Landing : HeldWhy.Untold;

    /// <summary>Notes that the person checks files out, so that no operation replaces them, and answers which version each was
    /// made from, in their order, but for one whose item was just moved or taken away. One checked out already stays as it
    /// was noted. Waits for a file that is being replaced, and settles it itself where the process that did it ended.</summary>
    /// <param name="files">By a reading of the server that no more than the last few batches ended since, each with what its
    /// version holds where that is known: else the lower holds where a landing left another and nobody knows the text.</param>
    public async Task<IReadOnlyList<EditedPath>> EditAsync(IReadOnlyList<EditedPath> files, CancellationToken cancel)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        journal.MakeFolder();
        if (!IsLookedBack && WorkspaceLock.Try(journal) is { } first)
        {
            await using WorkspaceOperation operation = new(this, first);
            operation.LookBack();
        }
        HashSet<string>? over = null;
        while (true)
        {
            EditedPath?[] edited = new EditedPath?[files.Count];
            List<(int At, JournalTold Told)> unsure = [];
            bool isClaimed = false;
            journal.Write(state =>
            {
                // What ends from now on, the reading the files come from can't have known.
                over ??= [.. state.Batches.Select(batch => batch.Id)];
                over.ExceptWith(state.Batches.Where(batch => batch.Last != LandingLine.Done).Select(batch => batch.Id));
                isClaimed = files.Any(file => state.ClaimOf(file.At) is not null);
                List<EditedPath> added = [];
                foreach ((int at, EditedPath file) in isClaimed ? [] : files.Index())
                {
                    if (state.Edits.GetValueOrDefault(file.At) is { } had)
                    {
                        edited[at] = had;
                        continue;
                    }
                    JournalTold? told = state.Tells(file.At, over);
                    edited[at] = told is null ? file : told.Of(file);
                    if (told is not null && !told.Is(file) && (file.ItemId != 0 || told.IsOver))
                    {
                        // Once it is noted nothing replaces it, so that it is read after: until then at the lower of the two.
                        edited[at] = edited[at] is { } left && (left.ItemId != file.ItemId || left.Version < file.Version) ? left : file;
                        unsure.Add((at, told));
                    }
                    if (edited[at] is { } noted)
                    {
                        added.Add(noted);
                    }
                }
                return added.Count == 0 ? null : new EditLine([.. added]);
            });
            if (!isClaimed)
            {
                Correct(files, edited, unsure);
                return [.. edited.OfType<EditedPath>()];
            }
            if (WorkspaceLock.Try(journal) is { } taken)
            {
                await using WorkspaceOperation operation = new(this, taken);
                await operation.SettleDiskAsync(files).ConfigureAwait(false);
            }
            await Task.Delay(BetweenLooks, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Has files just noted be at the version their text was made from, where the journal and who checked them out say
    /// different ones.</summary>
    private void Correct(IReadOnlyList<EditedPath> files, EditedPath?[] edited, List<(int At, JournalTold Told)> unsure)
    {
        List<(EditedPath Noted, EditedPath? Made)> wrong = [];
        foreach ((int at, JournalTold told) in unsure)
        {
            EditedPath noted = edited[at]!;
            edited[at] = told.IsOlderThan(files[at], Hashes(noted.At)) ? files[at] : told.Of(files[at]);
            if (edited[at] != noted)
            {
                wrong.Add((noted, edited[at]));
            }
        }
        if (wrong.Count > 0)
        {
            // One that was let go of meanwhile stays so.
            journal.Write(state => wrong.Where(one => one.Made is not null && state.Edits.GetValueOrDefault(one.Noted.At) == one.Noted).Select(one => one.Made!).ToImmutableArray() is { Length: > 0 } made ? new EditLine(made) : null);
            journal.Write(state => wrong.Where(one => one.Made is null && state.Edits.GetValueOrDefault(one.Noted.At) == one.Noted).Select(one => one.Noted.At).ToImmutableArray() is { Length: > 0 } freed ? new FreeLine(freed) : null);
        }
    }

    private static Md5? HashOf(string path)
    {
        try
        {
            using FileStream file = TfvcContents.Reading(path);
            return TfvcContents.HashOf(file);
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Notes that files are no longer checked out.</summary>
    public async Task FreeAsync(IReadOnlyList<string> files)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        journal.Write(state => files.Where(state.Edits.ContainsKey).ToImmutableArray() is { Length: > 0 } freed ? new FreeLine(freed) : null);
    }

    /// <summary>Gives up an operation whose disk won't come back, at the person's word: what it was replacing there stays as
    /// it is, and the server is told nothing of it.</summary>
    public async Task ForgetAsync(string operation, CancellationToken cancel)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using WorkspaceLock taken = await WorkspaceLock.TakeAsync(journal, cancel).ConfigureAwait(false);
        journal.Write(state => state.Batch(operation) is { Last: LandingLine.Claim } batch ? new LandedLine(operation, [.. Enumerable.Range(0, batch.Backs.Length)]) : null);
        journal.Write(state => state.Batch(operation) is { IsOpen: true } ? new DoneLine(operation, []) : null);
    }

    internal LandingTools ToolsOf(Func<Func<JournalState, JournalLine?>, JournalState> write) =>
        new(write, server, workspace, new KeptFiles(Path.Join(journal.Folder, "kept")) { Flushes = Flushes }, seams) { MostBytes = MostBytes, MostWaiting = MostWaiting, Renames = Renames };
}

/// <summary>A workspace held against every other operation on it, in this process or another, for as long as this lives.</summary>
internal sealed class WorkspaceLock : IDisposable
{
    private readonly FileStream held;
    private readonly FileNumber? number;

    private WorkspaceLock(JournalFile journal, FileStream held)
    {
        this.held = held;
        try
        {
            // Where a disk takes every lock and keeps none, a second one is given too.
            LockFiles.Hold(PathOf(journal), TimeSpan.Zero).Dispose();
            throw new TfvcJournalFailure(TfvcJournalFailureKind.Unlocked, TfvcWords.JournalUnlocked(journal.Folder));
        }
        catch (IOException refused) when (LockFiles.HeldElsewhere(refused))
        {
            number = FileIdentity.At(held.Name);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Whether the lock file is still the one held: another in its place keeps nobody out.</summary>
    public bool IsHeld => number is null || FileIdentity.At(held.Name) == number;

    public static async Task<WorkspaceLock> TakeAsync(JournalFile journal, CancellationToken cancel)
    {
        journal.MakeFolder();
        return new WorkspaceLock(journal, await LockFiles.HoldAsync(PathOf(journal), cancel).ConfigureAwait(false));
    }

    /// <summary>The workspace held, if nobody else has it now.</summary>
    public static WorkspaceLock? Try(JournalFile journal)
    {
        try
        {
            return new WorkspaceLock(journal, LockFiles.Hold(PathOf(journal), TimeSpan.Zero));
        }
        catch (IOException refused) when (LockFiles.HeldElsewhere(refused))
        {
            return null;
        }
    }

    public void Dispose() => held.Dispose();

    private static string PathOf(JournalFile journal) => Path.Join(journal.Folder, "operation");
}

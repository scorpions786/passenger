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

    /// <summary>How many files and bytes a batch holds.</summary>
    internal int MostFiles { get; set; } = 400;

    internal long MostBytes { get; set; } = 64L << 20;

    internal TimeSpan MostWaiting { get; set; } = TimeSpan.FromSeconds(2);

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

    /// <summary>Notes that the person checks files out, so that no operation replaces them, and answers which version each
    /// was made from: one just landed may be newer than the workspace's last reading says, and one whose item was just moved
    /// or taken away is the workspace's no more and not answered. Waits for a file that is being replaced, and settles it
    /// itself where the process that did it ended.</summary>
    public async Task<IReadOnlyList<EditedPath>> EditAsync(IReadOnlyList<EditedPath> files, CancellationToken cancel)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        HashSet<string> waitedFor = [];
        Dictionary<string, Md5?> holds = new(PathNames.Comparer);
        while (true)
        {
            List<EditedPath> edited = [];
            List<string> unread = [];
            bool isClaimed = false;
            journal.Write(state =>
            {
                string[] claims = [.. files.Select(file => state.ClaimOf(file.At)?.Id).OfType<string>()];
                waitedFor.UnionWith(claims);
                isClaimed = claims.Length > 0;
                if (isClaimed)
                {
                    return null;
                }
                List<EditedPath> added = [];
                foreach (EditedPath file in files)
                {
                    if (!state.Tells(file.At, waitedFor, out JournalTold? told))
                    {
                        // One checked out already, as another window of the same reading did.
                        EditedPath? had = state.Edits.GetValueOrDefault(file.At) is { } one && one.ItemId == file.ItemId && one.Version >= file.Version ? one : null;
                        edited.Add(had ?? file);
                        added.AddRange(had is null ? [file] : []);
                    }
                    else if (told is not null && told.At.Version != file.Version && told.ItemId == file.ItemId && !holds.ContainsKey(file.At))
                    {
                        unread.Add(file.At);
                    }
                    else if (told is not null)
                    {
                        edited.Add(IsLater(file, told, holds.GetValueOrDefault(file.At)) ? file : file with { Item = told.At.Item, ItemId = told.ItemId, Version = told.At.Version, Hash = told.Hash });
                        added.Add(edited[^1]);
                    }
                }
                return unread.Count > 0 || added.Count == 0 ? null : new EditLine([.. added]);
            });
            if (!isClaimed && unread.Count == 0)
            {
                return edited;
            }
            if (!isClaimed)
            {
                // Read with nobody waiting for the journal meanwhile.
                unread.ForEach(file => holds[file] = HashOf(file));
                continue;
            }
            holds.Clear();
            if (WorkspaceLock.Try(journal) is { } taken)
            {
                await using WorkspaceOperation operation = new(this, taken);
                await operation.SettleDiskAsync(files).ConfigureAwait(false);
            }
            await Task.Delay(BetweenLooks, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Whether who checks a file out knows better than a batch the server wasn't told of: where another client was at
    /// it since, which shows by its text. Text nobody knows is taken for what the batch left, changed.</summary>
    private static bool IsLater(EditedPath read, JournalTold told, Md5? holds) =>
        read.ItemId == told.ItemId && read.Version != told.At.Version && holds is not null && told.Hash is not null && holds != told.Hash && (read.Version != told.Other || holds == told.OtherHash);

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
        new(write, server, workspace, new KeptFiles(Path.Join(journal.Folder, "kept")) { Flushes = Flushes }, seams) { MostBytes = MostBytes, MostWaiting = MostWaiting };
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

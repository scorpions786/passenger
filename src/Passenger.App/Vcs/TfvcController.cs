using System.Globalization;
using Passenger.Core;
using Passenger.Tfvc;
using Passenger.Vcs;

namespace Passenger.App.Vcs;

/// <summary>How far what is shown of a TFVC workspace can be relied on.</summary>
public enum TfvcStanding
{
    /// <summary>Its server has never answered, and is being asked.</summary>
    Looking,

    /// <summary>As the server last said, which it did when last asked.</summary>
    Current,

    /// <summary>As an earlier answer had it: the server has not answered since, or refused.</summary>
    Stale,

    /// <summary>The server can't be reached; what is shown is an earlier answer's.</summary>
    Offline,

    /// <summary>The person is not signed in to its server, or that refused their sign-in.</summary>
    SignedOut,

    /// <summary>The folder is not trusted, so no server is asked.</summary>
    Untrusted,

    /// <summary>A local workspace, whose changes are kept on this machine in Visual Studio's own form: none are shown.</summary>
    Local,
}

/// <summary>A TFVC server workspace that a folder is opened in, as the window shows it: its pending changes, the files
/// changed with none pending, how far both can be relied on, and its files' stored texts and history. Its server is asked
/// as the folder opens, as the person asks, and as they come back to the window after a while; never by an edit, a save or
/// a change on the disk. Nothing here changes a file or the workspace. A UI-thread object.</summary>
public sealed class TfvcController : VersionedFolder
{
    /// <summary>How old the last try is before coming back to the window asks again.</summary>
    public static readonly TimeSpan AsksAgainAfter = TimeSpan.FromMinutes(5);

    private readonly string folder;
    private readonly TfvcAccounts accounts;
    private readonly TfvcContents contents;
    private readonly Func<bool> trusted;
    private readonly TimeProvider clock;
    private readonly WorkspaceView view;
    private readonly CancellationTokenSource ending = new();

    private TfvcConnection? connection;
    private Task<TfvcServer>? connecting;

    /// <summary>Which sign-in the connection is by: what one before it still answers is not heard.</summary>
    private int signIn;

    private Task asking = Task.CompletedTask;
    private bool asksAnew;

    /// <summary>What the ask under way is by (<see cref="By"/>).</summary>
    private (int SignIn, bool Trusted) asksBy;
    private (long Timestamp, DateTimeOffset At)? tried;
    private bool ended;

    private Lists? shown;
    private TfvcBaseTexts? texts;

    /// <summary>The failure last said, which is said once however often it comes again.</summary>
    private TfvcFailureKind? said;

    internal TfvcController(KnownWorkspace workspace, string folder, TfvcAccounts accounts, TfvcContents contents, KeptReadings kept, Func<bool> trusted, TimeProvider clock)
    {
        (Workspace, this.folder, this.accounts, this.contents, this.trusted, this.clock) = (workspace, folder, accounts, contents, trusted, clock);
        view = new WorkspaceView(workspace.Name, folder, workspace.Id ?? Guid.Empty, kept, clock);
        Standing = workspace.Local ? TfvcStanding.Local : trusted() ? TfvcStanding.Looking : TfvcStanding.Untrusted;
    }

    /// <summary>The workspace as it was found on this machine, by the address its server was signed in to.</summary>
    public KnownWorkspace Workspace { get; }

    /// <summary>Its server, as a person knows it.</summary>
    public string Server => Workspace.Collection.Authority;

    public TfvcStanding Standing { get; private set; }

    /// <summary>Why the standing is what it is; null while current, or looking.</summary>
    public Words? Why { get; private set; }

    /// <summary>When the server last said what is shown; null where it never has, or says the workspace is a local one, whose
    /// changes it isn't told.</summary>
    public DateTimeOffset? ReadAt => shown?.State.Reading.ReadAt;

    /// <summary>Why nothing is known of how the workspace stands; null where something is.</summary>
    public Words? WhyUnknown => ReadAt is not null ? null : Why ?? TfvcAppWords.NeverRead(workspace: Workspace.Name.Name, server: Server);

    /// <summary>What it maps as last read, the same until it maps otherwise; null where nothing is known of it.</summary>
    internal Mappings? Mapped => shown?.State.Reading.Mappings;

    /// <summary>The changes pending, by path; the same list until they change. One that only locks an item is none.</summary>
    public IReadOnlyList<VersionedChange> Changes => shown?.Changes ?? [];

    /// <summary>The files that are not what the workspace has of them, with no change pending, by path; the same list until
    /// they change.</summary>
    public IReadOnlyList<VersionedChange> NotPending => shown?.NotPending ?? [];

    /// <summary>How often the server was asked how the workspace stands.</summary>
    public int Reads { get; private set; }

    /// <summary>How many files were read to be told from what the workspace has.</summary>
    public int Hashed => view.Hashed;

    /// <summary>Whether the server is asked now.</summary>
    public bool Asks => !asking.IsCompleted;

    /// <summary>The changes, the standing or why it stands so are others: never raised by an answer that says the same.</summary>
    public event EventHandler? Changed;

    /// <summary>The server answered, be it the same as before: <see cref="ReadAt"/> is another.</summary>
    public event EventHandler? Answered;

    /// <summary>What the person is told of a server that failed, once.</summary>
    public event EventHandler<Words>? Message;

    /// <summary>The server has no such workspace any more, and what else it has of this computer's is given, null where that
    /// was not told.</summary>
    internal event EventHandler<IReadOnlyList<WorkspaceInfo>?>? Gone;

    public override string? RootOf(string path) => shown is { State.Reading: { Local: false } reading } ? reading.Mappings.TopOf(path)
        : Workspace.Folders.Where(top => PathNames.Within(path, top)).MinBy(top => top.Length);

    /// <summary>What the changes on this folder's rows are coloured by: those pending, then those that are not.</summary>
    internal IReadOnlyList<IReadOnlyList<IChangedFile>> Coloured => [NotPending, Changes];

    /// <summary>Shows how an earlier start left the workspace, until its server answers; asks nothing.</summary>
    internal async Task BeginAsync()
    {
        if (!Workspace.Local && await BackgroundWork.Run(() => view.BeginAsync(ending.Token)))
        {
            await LandAsync(trusted() ? TfvcStanding.Stale : TfvcStanding.Untrusted);
        }
    }

    /// <summary>What an ask is by, the sign-in and the folder's trust: once either is another, what an earlier ask answers is
    /// not heard.</summary>
    private (int SignIn, bool Trusted) By => (signIn, trusted());

    /// <summary>Whether it was last asked by another sign-in or trust than it would be now.</summary>
    internal bool AsksOtherwise => asksBy != By;

    /// <summary>Asks the server how the workspace stands, all of it where <paramref name="anew"/>, as the person asks, for whom
    /// a sign-in whose answer was lost goes again; an ask while one is under way is that one. It ends once the answer is shown,
    /// or why there is none; it never fails for a server's sake.</summary>
    public Task AskAsync(bool anew = false)
    {
        UiThread.Check();
        if (ended || (Asks && asksBy == By && (asksAnew || !anew)))
        {
            return asking;
        }
        if (anew)
        {
            connection?.SendAgain();
        }
        (asksAnew, asksBy) = (anew || (Asks && asksAnew), By);
        return asking = ReadAsync(asking, asksAnew);
    }

    /// <summary>Asks the server where the last try is a while ago, or where the disk says otherwise than the last answer.</summary>
    public Task AskIfDueAsync() => IsDue ? AskAsync() : Asks ? asking : Task.CompletedTask;

    /// <summary>A computer's sleep counts for the time of day alone, and a clock put back for the other.</summary>
    private bool IsDue => !Asks && Standing is not (TfvcStanding.Local or TfvcStanding.Untrusted) && (tried is not { } last
        || clock.GetElapsedTime(last.Timestamp) >= AsksAgainAfter || clock.GetUtcNow() - last.At >= AsksAgainAfter
        || (Standing == TfvcStanding.Current && view.State is { Doubted: true }));

    private async Task ReadAsync(Task before, bool anew)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        if (ended)
        {
            return;
        }
        if (Workspace.Local)
        {
            Show(null, TfvcStanding.Local, IsLocal);
            return;
        }
        if (!trusted())
        {
            Show(shown, TfvcStanding.Untrusted, Refusals.Untrusted);
            return;
        }
        if (Standing is TfvcStanding.Untrusted)
        {
            ShowAsked();
        }
        tried = (clock.GetTimestamp(), clock.GetUtcNow());
        (int, bool) by = By;
        try
        {
            TfvcServer server = await ServerAsync(again: true);
            Reads++;
            await BackgroundWork.Run(() => view.ReadAsync(server, anew, ending.Token));
            if (by == By)
            {
                said = null;
                await LandAsync(TfvcStanding.Current);
                SayDiskLooked();
            }
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested || by != By)
        {
        }
        catch (TfvcFailure failure) when (!ended && by == By)
        {
            bool first = said != failure.Kind && connection is not null;
            said = failure.Kind;
            if (first)
            {
                Message?.Invoke(this, failure.Why);
            }
            Show(shown, StandingOf(failure.Kind), failure.Why);
            if (failure.NoWorkspace)
            {
                await LoseAsync();
            }
        }
        catch (TfvcFailure)
        {
            // The folder was left, or its trust or the sign-in is another, which asks again.
        }
    }

    private Words IsLocal => TfvcAppWords.LocalWorkspace(workspace: Workspace.Name.Name);

    private static TfvcStanding StandingOf(TfvcFailureKind kind) => kind switch
    {
        TfvcFailureKind.Untrusted => TfvcStanding.Untrusted,
        TfvcFailureKind.SignInRefused or TfvcFailureKind.NoWayToSignIn or TfvcFailureKind.PlainHttp or TfvcFailureKind.PlainHttpUnagreed => TfvcStanding.SignedOut,
        TfvcFailureKind.Unavailable or TfvcFailureKind.Busy or TfvcFailureKind.Lost => TfvcStanding.Offline,
        _ => TfvcStanding.Stale,
    };

    /// <summary>Forgets a workspace its server no longer has, and asks that once for those it has of this computer's.</summary>
    private async Task LoseAsync()
    {
        (int, bool) by = By;
        IReadOnlyList<WorkspaceInfo>? others = null;
        try
        {
            TfvcServer server = await ServerAsync();
            others = await BackgroundWork.Run(() =>
            {
                view.Forget();
                return server.WorkspacesAsync(TfvcAccounts.Asker, TfvcServer.Computer, ending.Token);
            });
        }
        catch (Exception unlisted) when (unlisted is TfvcFailure or OperationCanceledException)
        {
        }
        // Another sign-in meanwhile asks for itself.
        if (!ended && by == By)
        {
            Gone?.Invoke(this, others);
        }
    }

    /// <summary>Its server, signed in to once however many ask; a <see cref="TfvcFailure"/> where it can't be, the last one's
    /// but where it is tried <paramref name="again"/>.</summary>
    private Task<TfvcServer> ServerAsync(bool again = false)
    {
        UiThread.Check();
        return connecting is null || (again && IsUnconnected) ? connecting = ConnectAsync() : connecting;
    }

    private bool IsUnconnected => connecting is { IsFaulted: true } or { IsCanceled: true };

    private async Task<TfvcServer> ConnectAsync()
    {
        int by = signIn;
        if (connection is null)
        {
            if (!trusted())
            {
                throw new TfvcFailure(TfvcFailureKind.Untrusted, Refusals.Untrusted);
            }
            TfvcConnection made = await accounts.ConnectionAsync(folder, Workspace.Collection, Workspace.Id)
                ?? throw new TfvcFailure(TfvcFailureKind.SignInRefused, TfvcAppWords.NotSignedIn(server: Server));
            if (ended || by != signIn)
            {
                made.Dispose();
                throw new OperationCanceledException();
            }
            connection = made;
        }
        TfvcConnection through = connection;
        TfvcServer server = await BackgroundWork.Run(() => TfvcServer.ConnectAsync(through, ending.Token));
        return Workspace.Id is not { } id || id == server.InstanceId ? server
            : throw new TfvcFailure(TfvcFailureKind.Elsewhere, TfvcAppWords.AnotherCollection(server: Server, workspace: Workspace.Name.Name));
    }

    /// <summary>Has the server asked by the person's sign-in as it now stands.</summary>
    internal void SignInAgain()
    {
        UiThread.Check();
        signIn++;
        IdeErrors.Observe(LetGoAsync());
        connecting = null;
        said = null;
        if (Standing is TfvcStanding.SignedOut)
        {
            ShowAsked();
        }
    }

    /// <summary>Why the server could not be asked holds no more, as it is asked now.</summary>
    private void ShowAsked() => Show(shown, shown is null ? TfvcStanding.Looking : TfvcStanding.Stale, null);

    /// <summary>Closes the connection once no sign-in is on its way through it.</summary>
    private Task LetGoAsync()
    {
        TfvcConnection? through = connection;
        connection = null;
        return through is null ? Task.CompletedTask : BackgroundWork.Unheld(async () =>
        {
            through.Dispose();
            await through.SettledAsync();
        });
    }

    /// <summary>Something wrote, made or removed these, files or folders of the opened folder's, or any where they are null:
    /// only the disk is asked. A folder is looked through only where it <paramref name="cameOrWent"/>, as Windows names one
    /// too as a file in it is written.</summary>
    internal async Task LookAsync(IReadOnlyCollection<string>? paths, IReadOnlyCollection<string> cameOrWent)
    {
        UiThread.Check();
        if (ended || shown is not { State.Reading: { Local: false } reading })
        {
            return;
        }
        IReadOnlyCollection<string> read = [.. Files.Read];
        string[] replaced = [];
        try
        {
            replaced = await BackgroundWork.Run(async () =>
            {
                HashSet<string> moved = new(cameOrWent, PathNames.Comparer);
                string[]? here = paths is null ? null : [.. paths.Where(path => reading.Mappings.Under(path).Count > 0 && (moved.Contains(path) || !Directory.Exists(path)))];
                if (here is not [])
                {
                    await view.LookAsync(here, ending.Token);
                }
                // One still marked read-only is what the workspace has of it: another program's Get replaced it.
                return read.Where(path => here?.Any(changed => PathNames.Within(path, changed)) != false && File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)).ToArray();
            });
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested)
        {
        }
        if (!ended)
        {
            Files.ReadAgain(replaced);
            await LandAsync();
            SayDiskLooked();
        }
    }

    /// <summary>Shows the state as it stands, its lists made off the window's thread; made again where another look or answer
    /// came meanwhile. A look at the disk names no <paramref name="standing"/>: it is what an answer has made of it by then.</summary>
    private async Task LandAsync(TfvcStanding? standing = null)
    {
        (int, bool) by = By;
        Lists? before = shown;
        while (!ended && view.State is { } state && !ReferenceEquals(state, before?.State))
        {
            Lists made = await BackgroundWork.Run(() => Lists.Of(state, before));
            before = ReferenceEquals(view.State, state) ? made : shown;
            if (ReferenceEquals(before, made))
            {
                break;
            }
        }
        bool answered = standing is TfvcStanding.Current;
        if (answered && by != By)
        {
            return;
        }
        if (before is { State.Reading.Local: true })
        {
            Show(null, TfvcStanding.Local, IsLocal);
        }
        else
        {
            Show(before, standing ?? Standing, standing is null ? Why : null, answered);
        }
        if (answered && !ended)
        {
            Answered?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <param name="answered">Whether it is the server's answer that is shown.</param>
    private void Show(Lists? next, TfvcStanding standing, Words? why, bool answered = false)
    {
        if (ended)
        {
            return;
        }
        bool same = ReferenceEquals(next?.Changes, shown?.Changes) && ReferenceEquals(next?.NotPending, shown?.NotPending) && ReferenceEquals(next?.State.Reading.Mappings, Mapped)
            && standing == Standing && why?.English == Why?.English;
        (shown, Standing, Why) = (next, standing, why);
        if (next is { State.Reading: { Local: false } reading })
        {
            CompareWith(reading, answered);
        }
        else if (texts is not null)
        {
            // Turned local, it has no version known here for an open file to be compared with.
            texts = null;
            Files.CompareWith(null);
            Files.ReadAgain();
        }
        if (!same)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The open files are compared with what a reading has of them: only those it has another content for are read
    /// again, and once the server answers, those that could not be read before.</summary>
    private void CompareWith(WorkspaceReading reading, bool answered)
    {
        if (texts is null)
        {
            texts = new TfvcBaseTexts(reading, Workspace.Id ?? Guid.Empty, contents, () => UiThread.InvokeAsync(() => ServerAsync()), ending.Token);
            Files.CompareWith(texts);
            Files.ReadAgain();
            return;
        }
        IReadOnlyList<string> moved = texts.Take(reading, Files.Read);
        Files.ReadAgain(answered ? [.. moved.Union(Files.Unread)] : moved);
    }

    /// <summary>Why the version a file is of can't be shown beside it: nothing is known of the workspace, it has no such place,
    /// or that version could not be read. Null where it was, or where the file is new.</summary>
    public async Task<Words?> WhyNoVersionAsync(string path)
    {
        try
        {
            WorkspaceReading reading = await ReadingAsync();
            if (ItemOf(reading, path) is null)
            {
                return TfvcAppWords.NotMapped(path: path, workspace: Workspace.Name.Name);
            }
        }
        catch (RefusedOperationException never)
        {
            return never.Why;
        }
        return await WhyUnreadAsync(path);
    }

    private static string? ItemOf(WorkspaceReading reading, string path) => reading.ItemOn(path) ?? reading.Mappings.ServerOf(path);

    /// <summary>The changesets of a file or folder of the workspace, the newest first, or those before one; a
    /// <see cref="TfvcFailure"/> where the server can't say.</summary>
    /// <param name="ifDue">Whether the server is asked first how the workspace stands, where it was not for a while.</param>
    public async Task<IReadOnlyList<ItemChangeset>> HistoryAsync(string path, int? before, int most, CancellationToken cancel, bool ifDue = false)
    {
        WorkspaceReading reading = await ReadingAsync(again: IsUnconnected || (ifDue && IsDue)).WaitAsync(cancel);
        TfvcServer server = await ServerAsync();
        using CancellationTokenSource asked = CancellationTokenSource.CreateLinkedTokenSource(cancel, ending.Token);
        return await BackgroundWork.Run(() =>
        {
            string item = ItemOf(reading, path) ?? throw new RefusedOperationException(TfvcAppWords.NotMapped(path: path, workspace: Workspace.Name.Name));
            bool isFolder = reading.Items.Find(item) is null && reading.PendingOn(item)?.Type != ItemType.File;
            return ItemHistory.ReadAsync(server, reading, item, isFolder, before, most, asked.Token);
        }, asked.Token);
    }

    /// <summary>A file as a changeset left it, read in the open file's encoding; null where it had none then.</summary>
    public async Task<FileVersion?> VersionAsync(string item, int changeset, string path, CancellationToken cancel)
    {
        TfvcServer server = await ServerAsync();
        using CancellationTokenSource asked = CancellationTokenSource.CreateLinkedTokenSource(cancel, ending.Token);
        return await TrackedFiles.ReadAsync(BackgroundWork.Run(async () =>
        {
            await using Stream? content = await ItemHistory.OpenAsync(server, contents, item, changeset, asked.Token);
            return content is null ? null : await StoredBytes.ReadAsync(content);
        }, asked.Token), Files.EncodingOf(path), path);
    }

    /// <summary>The last answer, asked for where there has been none, or <paramref name="again"/>.</summary>
    private async Task<WorkspaceReading> ReadingAsync(bool again = false)
    {
        if (shown is null || again)
        {
            await (Asks || Standing is TfvcStanding.Local or TfvcStanding.Untrusted ? asking : AskAsync());
        }
        return shown?.State.Reading ?? throw new RefusedOperationException(WhyUnknown!);
    }

    /// <summary>A changeset as people name it.</summary>
    public static string Named(int changeset) => string.Create(CultureInfo.InvariantCulture, $"C{changeset}");

    /// <summary>The version an open file is compared with, as people name it; null where that is not known.</summary>
    public string? VersionOf(string path) =>
        shown?.State.Reading is { Local: false } reading && reading.ItemOn(path) is { } item && reading.VersionOn(item) is > 0 and int version ? Named(version) : null;

    /// <summary>The change pending on a file, or that it is changed with none; null for neither.</summary>
    public VersionedChange? ChangeOf(string path) =>
        Changes.FirstOrDefault(change => PathNames.Same(change.Path, path)) ?? NotPending.FirstOrDefault(change => PathNames.Same(change.Path, path));

    /// <summary>Whether this is the workspace found again, by the same address.</summary>
    internal bool Is(KnownWorkspace found) => found.Id == Workspace.Id && found.Collection == Workspace.Collection && found.Local == Workspace.Local
        && ServerPaths.Comparer.Equals(found.Name.Name, Workspace.Name.Name) && ServerPaths.Comparer.Equals(found.Name.Owner, Workspace.Name.Owner);

    /// <summary>Lets go of the open files and the server; the task ends once a sign-in on its way has.</summary>
    internal Task EndAsync()
    {
        UiThread.Check();
        if (ended)
        {
            return Task.CompletedTask;
        }
        ended = true;
        ending.Cancel();
        Files.DetachAll();
        return LetGoAsync();
    }

    /// <summary>What is shown of one state: its lists, each the one shown before where it says the same, and holding the same
    /// changes as that where they are the same, so that what shows them tells the others by looking at no more than that.</summary>
    private sealed record Lists(WorkspaceState State, IReadOnlyList<VersionedChange> Changes, IReadOnlyList<VersionedChange> NotPending)
    {
        public static Lists Of(WorkspaceState state, Lists? before)
        {
            WorkspaceReading reading = state.Reading;
            bool alike = before is not null && (ReferenceEquals(before.State.Reading, reading)
                || (before.State.Reading.Folders.SequenceEqual(reading.Folders) && before.State.Reading.Pending.SequenceEqual(reading.Pending)));
            return new Lists(state,
                alike ? before!.Changes : Kept(reading.Pending.Select(change => Made(reading, change)).OfType<VersionedChange>(), before?.Changes),
                before is not null && before.State.Loose.SequenceEqual(state.Loose) ? before.NotPending
                    : Kept(state.Loose.Select(item => new VersionedChange(item.Path, item.Missing ? ChangeKind.Deleted : ChangeKind.Modified,
                        ChangeTraits.NotPending | (item.Missing ? ChangeTraits.Missing : ChangeTraits.Edited), null, false, item.Held.Path)), before?.NotPending));
        }

        private static VersionedChange[] Kept(IEnumerable<VersionedChange> made, IReadOnlyList<VersionedChange>? before)
        {
            HashSet<VersionedChange> known = [.. before ?? []];
            return [.. made.Select(change => known.TryGetValue(change, out VersionedChange? same) ? same : change).OrderBy(change => change.Path, PathNames.Comparer)];
        }

        private static VersionedChange? Made(WorkspaceReading reading, PendingItem pending)
        {
            ChangeKinds what = pending.Change & ~ChangeKinds.Lock;
            if (what == ChangeKinds.None)
            {
                return null;
            }
            ChangeKind kind = (what & (ChangeKinds.Delete | ChangeKinds.SourceRename)) != 0 ? ChangeKind.Deleted
                : (what & (ChangeKinds.Add | ChangeKinds.Branch | ChangeKinds.Undelete)) != 0 ? ChangeKind.Added
                : what.HasFlag(ChangeKinds.Rename) ? ChangeKind.Renamed : ChangeKind.Modified;
            string? here = reading.LocalOf(pending.Item);
            ChangeTraits traits = (what.HasFlag(ChangeKinds.Edit) && !what.HasFlag(ChangeKinds.Add) ? ChangeTraits.Edited : 0)
                | (what.HasFlag(ChangeKinds.Rename) ? ChangeTraits.Renamed : 0) | (what.HasFlag(ChangeKinds.Merge) ? ChangeTraits.Merged : 0)
                | (what.HasFlag(ChangeKinds.Encoding) && !what.HasFlag(ChangeKinds.Add) ? ChangeTraits.Encoding : 0)
                | (pending.Lock is LockLevel.None or LockLevel.Unchanged ? 0 : ChangeTraits.Locked) | (here is null ? ChangeTraits.Elsewhere : 0);
            string? source = pending.Source is { Length: > 0 } from && !ServerPaths.Same(from, pending.Item) ? reading.Mappings.LocalOf(from) ?? from : null;
            return new VersionedChange(here ?? pending.Item, kind, traits, source, pending.Type == ItemType.Folder, pending.Item);
        }
    }
}

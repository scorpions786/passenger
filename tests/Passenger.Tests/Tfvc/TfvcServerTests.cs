using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>Passenger's TFVC client (<see cref="TfvcServer"/>) against a server of its own (<see cref="StandInTfvc"/>), which
/// fails a test for a request that is not as Microsoft's client writes it: what each operation asks and answers, what
/// becomes of a sign-in the server refuses, and what is done about an answer that never came.</summary>
[Collection(Beside.Name)]
public class TfvcServerTests
{
    private const string Token = "not-a-real-token";
    private const string User = @"CORP\anna";
    private static readonly DateTimeOffset Saved = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly WorkspaceName Work = new("WORK", User);
    private static readonly string Folder = Path.Combine(TestRun.Root, "shop");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Whether .NET signs in by its own NTLM, as it does where the tests' runtime is told to.</summary>
    private static bool ManagedNtlm => AppContext.TryGetSwitch("System.Net.Security.UseManagedNtlm", out bool on) && on;

    [Fact]
    public Task A_file_is_brought_changed_and_checked_in_on_either_kind_of_server() => Cases.EachAsync<StandInTfvcOptions>(
    [
        new() { User = User },
        new() { User = User, Hosted = true, CapitalDetail = true, Chunked = true, Gzip = true, GzipFiles = true },
        new() { User = User, AccessPointsHoldDirectory = true, AsynchronousCheckOut = true },
    ], async options =>
    {
        byte[] picture = RandomNumberGenerator.GetBytes(200_000);
        await using StandInTfvc tfvc = new(options);
        tfvc.Commit("Starts", StandInChange.Put("$/Shop/a.cs", "one\r\n"), StandInChange.Put("$/Shop/pic.bin", picture));
        tfvc.AddWorkspace(Work.Name, Work.Owner, TfvcServer.Computer, ("$/Shop", Folder), ("$/Shop/obj", null));
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        Assert.Equal((tfvc.InstanceId, options.Hosted, options.UserDisplay), (server.InstanceId, server.Hosted, server.User.Name));
        Assert.Equal(options.AsynchronousCheckOut, (await server.SettingsAsync(Cancel)).AsynchronousCheckOut);

        WorkspaceInfo workspace = Assert.Single(await server.WorkspacesAsync(User, TfvcServer.Computer, Cancel));
        Assert.Equal((Work.Name, false), (workspace.Name, workspace.Local));
        Assert.Contains(new WorkingFolder("$/Shop", Folder, WorkingFolderType.Map, RecursionType.Full), workspace.Folders);
        Assert.Contains(workspace.Folders, folder => folder is { ServerItem: "$/Shop/obj", Type: WorkingFolderType.Cloak });

        Dictionary<string, byte[]> brought = await BringAsync(server);
        Assert.Equal(["a.cs", "pic.bin"], brought.Keys.Order(StringComparer.Ordinal));
        Assert.True(brought["pic.bin"].AsSpan().SequenceEqual(picture), "A file came otherwise than it was checked in");
        Assert.Empty(await BringAsync(server));

        List<GetOperation> pended = [];
        PendResult passed = await server.PendAsync(Work, [new ChangeRequest(RequestType.Edit, new ItemSpec(Path.Combine(Folder, "a.cs")))], PendChangesOptions.None, Into(pended), Cancel);
        Assert.True(passed is { Failures: [], FoldersChanged: false }, "The change was passed over, or the workspace's folders taken for changed");
        Assert.Equal((Path.Combine(Folder, "a.cs"), ChangeKinds.Edit), (Assert.Single(pended).TargetLocal, pended[0].Change & ChangeKinds.Edit));
        List<PendingChange> pending = await PendingAsync(server);
        Assert.Equal(("$/Shop/a.cs", ItemType.File), (Assert.Single(pending).ServerItem, pending[0].Type));

        byte[] changed = Encoding.UTF8.GetBytes("one\r\ntwo\r\n");
        await UploadAsync(server, "$/Shop/a.cs", changed);
        (CheckinResult made, List<ItemFailure> conflicts, List<ItemFailure> failures) =
            await server.CheckInAsync(Work, ["$/Shop/a.cs"], new CheckinInfo(User, "Adds two\r\nlines") { Notes = [("Code Reviewer", "Sam")] }, Cancel);

        Assert.True(conflicts.Count == 0 && failures.Count == 0, $"The check-in was refused: {string.Join(", ", conflicts.Concat(failures).Select(failure => failure.Code))}");
        Assert.Equal(tfvc.Latest, made.Changeset);
        Assert.Equal(changed, tfvc.Content("$/Shop/a.cs"));
        Assert.Empty(await PendingAsync(server));
        ChangesetInfo newest = (await server.HistoryAsync(null, new HistoryQuery(new ItemSpec("$/Shop/a.cs")) { Changes = true }, Cancel))[0];
        // XML makes one line break of a "\r\n" on the way back, which the stand-in sends as it is on every system.
        byte[] sent = tfvc.Asked[^1].Answer!.Body;
        Assert.Contains("Adds two\r\nlines", Encoding.UTF8.GetString(options.Gzip ? StandInTfvc.Unpacked(sent) : sent), StringComparison.Ordinal);
        Assert.Equal((tfvc.Latest, "Adds two\nlines"), (newest.Number, newest.Comment));
        Assert.Equal("Adds two\r\nlines", tfvc.Changesets[^1].Comment);
        ChangesetInfo whole = await server.ChangesetAsync(newest.Number, changes: true, downloads: false, Cancel);
        Assert.Equal(("$/Shop/a.cs", ("Code Reviewer", "Sam")), (Assert.Single(whole.Changes).Item.ServerItem, Assert.Single(whole.Notes)));
    }, options => $"hosted {options.Hosted}, asynchronous check-out {options.AsynchronousCheckOut}");

    [Fact]
    public async Task What_is_more_than_a_server_gives_at_once_is_told_to_be_and_comes_in_parts()
    {
        await using StandInTfvc tfvc = new(new StandInTfvcOptions { User = User });
        tfvc.Commit("Starts", [.. Enumerable.Range(1, 5).Select(number => StandInChange.Put($"$/Shop/{number}.cs", "one\r\n"))]);
        tfvc.AddWorkspace(Work.Name, Work.Owner, TfvcServer.Computer, ("$/Shop", Folder));
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        (string[] all, bool more) = await GottenAsync(server, GetOptions.None);
        Assert.False(more, "Everything came, and more is said to be left");

        server.MostOperations = 2;
        (string[] shown, more) = await GottenAsync(server, GetOptions.Preview);
        Assert.Equal((2, true), (shown.Length, more));
        (string[] whole, more) = await GottenAsync(server, GetOptions.GetAll);
        Assert.Equal((all.Length, false), (whole.Length, more));
        List<string> brought = [];
        do
        {
            List<GetOperation> part = [];
            more = await server.GetAsync(Work, [new GetRequest(null, VersionSpec.Newest)], GetOptions.None, (_, operation) => Added(part, operation), Cancel);
            brought.AddRange(part.Select(operation => operation.TargetServerItem));
            await server.HaveAsync(Work, [.. part.Select(operation => new LocalVersionUpdate(operation.TargetServerItem, operation.ItemId, operation.TargetLocal, operation.ServerVersion))], Cancel);
        }
        while (more);
        Assert.Equal(all.Order(StringComparer.Ordinal), brought.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task What_a_workspace_holds_is_told_apart_from_what_is_newest_and_undone()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        int first = tfvc.Latest;
        int second = tfvc.Commit("Changes it elsewhere", StandInChange.Put("$/Shop/a.cs", "changed elsewhere\r\n"));

        List<VersionedItem> held = [];
        ItemQuery files = new([new ItemSpec("$/Shop", RecursionType.Full)]) { Type = ItemType.File };
        await server.WorkspaceItemsAsync(Work, files, (_, item) => Added(held, item), Cancel);
        List<VersionedItem> newest = [];
        await server.ItemsAsync(null, files, VersionSpec.Newest, (_, item) => Added(newest, item), Cancel);
        List<ExtendedItem> states = [];
        await server.ItemStatesAsync(Work, files, (_, item) => Added(states, item), Cancel);

        VersionedItem here = held.Single(item => item.ServerItem == "$/Shop/a.cs");
        Assert.Equal((first, Path.Combine(Folder, "a.cs")), (here.Changeset, here.Local));
        Assert.Equal(second, newest.Single(item => item.ServerItem == "$/Shop/a.cs").Changeset);
        ExtendedItem state = states.Single(item => item.SourceServerItem == "$/Shop/a.cs");
        Assert.Equal((first, second), (state.LocalVersion, state.NewestVersion));

        List<GetOperation> operations = [];
        await server.PendAsync(Work, [Edit("$/Shop/b.cs")], PendChangesOptions.None, Into(operations), Cancel);
        operations.Clear();
        Assert.Empty((await server.UndoAsync(Work, [new ItemSpec("$/Shop/b.cs")], Into(operations), Cancel)).Failures);
        Assert.Equal("$/Shop/b.cs", Assert.Single(operations).TargetServerItem);
        Assert.Empty(await PendingAsync(server));
        Assert.Empty(await server.ConflictsAsync(Work, null, Cancel));
    }

    [Fact]
    public async Task Others_work_on_a_file_is_told_beside_a_change_to_it_and_as_a_conflict_once_they_check_it_in()
    {
        await using StandInTfvc tfvc = Shop();
        StandInWorkspace theirs = tfvc.AddWorkspace("THEIRS", @"CORP\ben", "OTHER", ("$/Shop", Path.Combine(TestRun.Root, "theirs")));
        theirs.Pend(StandInChange.Put("$/Shop/a.cs", "theirs\r\n"));
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);

        List<GetOperation> pended = [];
        ItemFailure warned = Assert.Single((await server.PendAsync(Work, [Edit("$/Shop/a.cs"), Edit("$/Shop/b.cs")], PendChangesOptions.None, Into(pended), Cancel)).Failures);

        // Told beside the change, which was made.
        Assert.Equal(["$/Shop/a.cs", "$/Shop/b.cs"], pended.Select(operation => operation.TargetServerItem));
        Assert.Equal((SeverityType.Warning, "$/Shop/a.cs"), (warned.Severity, warned.ServerItem));
        ItemWarning warning = Assert.Single(warned.Warnings);
        Assert.Equal((WarningType.ResourcePendingChangeWarning, @"CORP\ben", "THEIRS"), (warning.Type, warning.User, warning.Workspace));
        Assert.True(warning.Change.HasFlag(ChangeKinds.Edit), $"Their edit is told as {warning.Change}");

        int since = tfvc.Commit("Changes it elsewhere", StandInChange.Put("$/Shop/a.cs", "changed elsewhere\r\n"));
        await server.GetAsync(Work, [new GetRequest(null, VersionSpec.Newest)], GetOptions.None, (_, _) => ValueTask.CompletedTask, Cancel);
        ConflictInfo conflict = Assert.Single(await server.ConflictsAsync(Work, null, Cancel));
        Assert.Equal((since, "$/Shop/a.cs"), (conflict.TheirVersion, conflict.TheirServerItem));
        Assert.True(conflict.YourChange.HasFlag(ChangeKinds.Edit) && conflict.TheirChange.HasFlag(ChangeKinds.Edit) && conflict.BaseChange.HasFlag(ChangeKinds.Edit),
            $"Both edited it, told as {conflict.YourChange} here, {conflict.TheirChange} there and {conflict.BaseChange} since");
        foreach ((string? download, Md5? hash, string content) in ((string?, Md5?, string)[])[(conflict.BaseDownload, conflict.BaseHash, "one\r\n"), (conflict.TheirDownload, conflict.TheirHash, "changed elsewhere\r\n")])
        {
            using MemoryStream brought = new();
            await server.DownloadAsync(download!, brought, hash, Cancel);
            Assert.NotNull(hash);
            Assert.Equal(content, Encoding.UTF8.GetString(brought.ToArray()));
        }

        // Checked in with a file that is free to go, neither goes.
        await UploadAsync(server, "$/Shop/a.cs", "ours\r\n"u8.ToArray());
        await UploadAsync(server, "$/Shop/b.cs", "ours\r\n"u8.ToArray());
        (CheckinResult made, List<ItemFailure> conflicts, List<ItemFailure> failures) = await server.CheckInAsync(Work, ["$/Shop/a.cs", "$/Shop/b.cs"], new CheckinInfo(User, "Both"), Cancel);
        Assert.Null(made.Changeset);
        Assert.Contains(conflicts.Concat(failures), failure => failure.ServerItem == "$/Shop/a.cs");
        Assert.Equal((since, 2), (tfvc.Latest, (await PendingAsync(server)).Count));
    }

    [Fact]
    public async Task A_refused_password_is_sent_once_however_many_ask_and_after_a_restart()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        string kept = TestFolders.Create("signins");
        TfvcCredentials wrong = TfvcCredentials.Token("mistyped", Saved);
        using TfvcConnection first = Connection(tfvc, wrong, new TfvcSignIns(kept));
        Task<TfvcFailure>[] asking = [.. Enumerable.Range(0, 8).Select(_ => Waiting.Apart(() => RefusedAsync(first)))];
        Assert.All(await Task.WhenAll(asking), refused => Assert.Equal(TfvcFailureKind.SignInRefused, refused.Kind));
        Assert.Equal(1, tfvc.FailedLogOns);

        // Another Passenger, or this one started again, which has only the folder to know it by.
        TfvcSignIns later = new(kept);
        using (TfvcConnection connection = Connection(tfvc, wrong, later))
        {
            Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
            Assert.Equal(1, tfvc.FailedLogOns);

            // Only the person's asking sends it again, by whichever Passenger asks next, once for both.
            await connection.TryAgainAsync(Cancel);
            Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(first)).Kind);
            Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
            Assert.Equal(2, tfvc.FailedLogOns);
        }
        Assert.DoesNotContain(Directory.EnumerateFiles(kept), file => File.ReadAllText(file).Contains("mistyped", StringComparison.Ordinal));

        // One saved since is another, and is tried.
        using TfvcConnection right = Connection(tfvc, TfvcCredentials.Token(Token, Saved.AddMinutes(1)), later);
        await TfvcServer.ConnectAsync(right, Cancel);
        Assert.Equal(2, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task A_wrong_password_sent_is_not_sent_again_for_an_answer_nobody_waited_for_or_that_was_lost()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        TfvcCredentials wrong = TfvcCredentials.Token("mistyped", Saved);
        using (TfvcConnection connection = Connection(tfvc, wrong))
        {
            using CancellationTokenSource stop = new();
            StandInHeldAnswer held = tfvc.Hold(StandInTfvc.RefusedSignIn);
            Task<TfvcServer> asking = TfvcServer.ConnectAsync(connection, stop.Token);
            await held.Reached;
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);

            // The next request waits for what became of the password, though the one that sent it is given up.
            Task<TfvcFailure> next = RefusedAsync(connection);
            held.Dispose();
            Assert.Equal(TfvcFailureKind.SignInRefused, (await next).Kind);
            Assert.Equal(1, tfvc.FailedLogOns);
        }

        string kept = TestFolders.Create("signins");
        using TfvcConnection other = Connection(tfvc, wrong, new TfvcSignIns(kept));
        TfvcSignIns theirs = new(kept);
        using TfvcConnection beside = Connection(tfvc, wrong, theirs);
        using TfvcConnection between = Connection(tfvc, TfvcCredentials.Token("mistyped too", Saved.AddMinutes(1)), theirs);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task reached = tfvc.Drop(StandInTfvc.RefusedSignIn, StandInDrop.After, released.Task);
        tfvc.Drop(StandInTfvc.RefusedSignIn, StandInDrop.After);
        Task<TfvcFailure> sent = RefusedAsync(other);
        await reached;

        // Those waiting by then, another Passenger's behind its other token too, don't send it: it may have been refused.
        Task<TfvcFailure>[] waiting = [.. Enumerable.Range(0, 3).Select(_ => RefusedAsync(other)), RefusedAsync(between), RefusedAsync(beside)];
        released.SetResult();
        Assert.All(await Task.WhenAll([sent, .. waiting]), lost => Assert.Equal((TfvcFailureKind.Lost, false), (lost.Kind, lost.MayHaveRun)));
        Assert.Equal(3, tfvc.FailedLogOns);

        // Nor does what is asked for later, by any of the sign-in's connections, until the person asks for it to go again.
        using TfvcConnection later = Connection(tfvc, wrong, theirs);
        Assert.All(await Task.WhenAll(RefusedAsync(other), RefusedAsync(beside), RefusedAsync(later)), unsent => Assert.Equal((TfvcFailureKind.Lost, false), (unsent.Kind, unsent.MayHaveRun)));
        Assert.Equal(3, tfvc.FailedLogOns);
        later.SendAgain();
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(beside)).Kind);
        Assert.Equal(4, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task A_connection_closed_as_its_password_is_out_ends_at_once_and_still_hears_that_it_was_refused()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        TfvcCredentials wrong = TfvcCredentials.Token("mistyped", Saved);
        TfvcSignIns signIns = new(TestFolders.Create("signins"));
        using TfvcConnection closing = Connection(tfvc, wrong, signIns);
        using TfvcConnection beside = Connection(tfvc, wrong, signIns);
        StandInHeldAnswer held = tfvc.Hold(StandInTfvc.RefusedSignIn);
        Task<TfvcFailure> sent = RefusedAsync(closing);
        await held.Reached;
        Task<TfvcFailure> waiting = RefusedAsync(closing);
        Task<TfvcFailure> next = RefusedAsync(beside);

        closing.Dispose();
        Assert.Equal((TfvcFailureKind.Lost, TfvcFailureKind.Unavailable), ((await sent).Kind, (await waiting).Kind));
        held.Dispose();

        Assert.Equal(TfvcFailureKind.SignInRefused, (await next).Kind);
        Assert.Equal(TfvcFailureKind.Unavailable, (await RefusedAsync(closing)).Kind);
        Assert.Equal(1, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task A_question_out_as_its_connection_closes_ends_with_it_and_not_with_a_sign_in_tried_beside_it()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        string kept = TestFolders.Create("signins");
        TfvcSignIns signIns = new(kept);
        using TfvcConnection closing = Connection(tfvc, signIns: signIns);
        using TfvcConnection beside = Connection(tfvc, signIns: signIns);
        TfvcServer server = await TfvcServer.ConnectAsync(closing, Cancel);
        using StandInHeldAnswer older = tfvc.Hold("QueryWorkspaces");
        Task<List<WorkspaceInfo>> question = server.WorkspacesAsync(User, null, Cancel);
        await older.Reached;
        tfvc.SignIn = StandInSignIn.Token("another");
        Assert.Equal(TfvcFailureKind.SignInRefused, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);
        await closing.TryAgainAsync(Cancel);
        StandInHeldAnswer held = tfvc.Hold(StandInTfvc.RefusedSignIn);
        Task<ServerSettings> tried = server.SettingsAsync(Cancel);
        await held.Reached;
        Task<TfvcFailure> next = RefusedAsync(beside);

        closing.Dispose();
        Assert.Equal(TfvcFailureKind.Lost, (await Assert.ThrowsAsync<TfvcFailure>(() => question)).Kind);
        Assert.Equal(TfvcFailureKind.Lost, (await Assert.ThrowsAsync<TfvcFailure>(() => tried)).Kind);

        // Had the question ended only with the attempt, that would have been given up by now, and nobody told of its refusal.
        Task settled = closing.SettledAsync();
        Assert.False(settled.IsCompleted, "A process that waits for its sign-ins ends before the server answered this one");
        held.Dispose();
        await settled;
        Assert.True(new TfvcSignIns(kept).Refused(closing.Collection, TfvcCredentials.Token(Token, Saved).Who), "The next start sends the refused sign-in again");
        Assert.Equal(TfvcFailureKind.SignInRefused, (await next).Kind);
        Assert.Equal(2, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task A_sign_in_that_waited_its_turn_is_not_sent_for_a_folder_trusted_no_longer()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        TfvcSignIns signIns = new(null);
        bool trusted = true;
        using TfvcConnection first = Connection(tfvc, signIns: signIns);
        using TfvcConnection second = Connection(tfvc, TfvcCredentials.Token(Token, Saved.AddDays(1)), signIns, () => trusted);
        StandInHeldAnswer held = tfvc.Hold("Connect");
        Task<TfvcServer> signing = TfvcServer.ConnectAsync(first, Cancel);
        await held.Reached;
        Task<TfvcServer> waiting = TfvcServer.ConnectAsync(second, Cancel);
        trusted = false;
        held.Dispose();
        await signing;
        int asked = tfvc.Asked.Count;
        Assert.Equal(TfvcFailureKind.Untrusted, (await Assert.ThrowsAsync<TfvcFailure>(() => waiting)).Kind);
        Assert.Equal(asked, tfvc.Asked.Count);
    }

    [Fact]
    public async Task A_refusal_that_comes_late_does_not_refuse_the_sign_in_the_server_took_since()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        tfvc.SignIn = StandInSignIn.Token("another");
        StandInHeldAnswer held = tfvc.Hold(StandInTfvc.RefusedSignIn);
        Task<List<WorkspaceInfo>> late = server.WorkspacesAsync(User, null, Cancel);
        await held.Reached;
        Assert.Equal(TfvcFailureKind.SignInRefused, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);

        tfvc.SignIn = StandInSignIn.Token(Token);
        await connection.TryAgainAsync(Cancel);
        await server.SettingsAsync(Cancel);
        held.Dispose();

        Assert.Single(await late);
        await server.SettingsAsync(Cancel);
        Assert.Equal(2, tfvc.FailedLogOns);
    }

    /// <summary>As where a virus scanner holds the file, to itself or not; a root's delete is refused by no folder.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trying_again_sends_the_sign_in_though_the_file_that_says_it_was_refused_cannot_go(bool unreadable)
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        string kept = TestFolders.Create("signins");
        TfvcSignIns signIns = new(kept);
        tfvc.SignIn = StandInSignIn.Token("another");
        using TfvcConnection connection = Connection(tfvc, signIns: signIns);
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
        tfvc.SignIn = StandInSignIn.Token(Token);
        string file = Assert.Single(Directory.GetFiles(kept, "*.txt"));

        using (Undeletable(kept, file, unreadable))
        {
            Assert.SkipWhen(!OperatingSystem.IsWindows() && Libc.Access(kept, Libc.MayWrite) == 0, "The test runs as root, who deletes a file from a read-only folder all the same");
            await connection.TryAgainAsync(Cancel);
        }
        using (Undeletable(kept, file))
        {
            Assert.True(File.Exists(file), "The file went, so nothing was tested");
            await TfvcServer.ConnectAsync(connection, Cancel);
            await HearsAnothersAsync(2);
        }
        await connection.TryAgainAsync(Cancel);
        Assert.False(File.Exists(file), "What was refused stands though the person tried again");
        await HearsAnothersAsync(3);

        // What another Passenger is refused once the person tries again there counts here, in the file that stayed or one made anew.
        async Task HearsAnothersAsync(int failed)
        {
            tfvc.SignIn = StandInSignIn.Token("another");
            using TfvcConnection another = Connection(tfvc, signIns: new TfvcSignIns(kept));
            await another.TryAgainAsync(Cancel);
            using TfvcConnection beside = Connection(tfvc, signIns: signIns);
            foreach (TfvcConnection asking in (TfvcConnection[])[another, beside])
            {
                Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(asking)).Kind);
                Assert.Equal(failed, tfvc.FailedLogOns);
            }
            tfvc.SignIn = StandInSignIn.Token(Token);
        }
    }

    [Fact]
    public Task A_refusal_of_the_sign_in_is_known_however_the_server_answers_it() => Cases.EachAsync<StandInRefusal>(Enum.GetValues<StandInRefusal>(), async how =>
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        tfvc.Refusal = how;
        using TfvcConnection connection = Connection(tfvc, TfvcCredentials.Token("mistyped", Saved));

        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
        Assert.Equal(1, tfvc.FailedLogOns);
    });

    [Fact]
    public async Task A_token_taken_back_by_the_server_is_refused_at_its_next_request_and_sent_no_more()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        tfvc.SignIn = StandInSignIn.Token("another");

        foreach (int _ in Enumerable.Range(0, 2))
        {
            TfvcFailure refused = await Assert.ThrowsAsync<TfvcFailure>(() => server.WorkspacesAsync(User, null, Cancel));
            Assert.Equal((TfvcFailureKind.SignInRefused, false), (refused.Kind, refused.MayHaveRun));
        }
        Assert.Equal(1, tfvc.FailedLogOns);
    }

    [Fact]
    public Task An_account_signs_in_and_a_wrong_one_costs_one_logon() => Cases.EachAsync<(string Name, string[] Ways, bool Taken)>(
    [
        (User, ["Negotiate", "NTLM"], true),
        (User, ["Negotiate"], true),
        (User, ["NTLM"], true),
        (@"CORP\ben", ["Negotiate", "NTLM"], false),
        (@"CORP\ben", ["Negotiate"], false),
        (@"CORP\ben", ["NTLM"], false),
    ], async row =>
    {
        Assert.SkipWhen(OperatingSystem.IsLinux() && !ManagedNtlm, "NTLM with a user and a password needs the gss-ntlmssp package on Linux, which a machine may lack");
        await using StandInTfvc tfvc = Shop(StandInSignIn.Account(User, row.Ways));
        string kept = TestFolders.Create("signins");
        TfvcCredentials account = TfvcCredentials.Account(row.Name, "not-a-password", Saved);
        TfvcSignIns signIns = new(kept);
        using TfvcConnection connection = Connection(tfvc, account, signIns, overHttp: true);
        Task<TfvcFailureKind?>[] asking = [.. Enumerable.Range(0, 4).Select(_ => Waiting.Apart(() => KindAsync(connection)))];

        Assert.All(await Task.WhenAll(asking), kind => Assert.Equal(row.Taken ? null : TfvcFailureKind.SignInRefused, kind));
        Assert.Equal(row.Taken ? 0 : 1, tfvc.FailedLogOns);
        if (!row.Taken)
        {
            // The account is one for the whole server, so another of its collections, asked by any Passenger, isn't sent it.
            Uri another = new(tfvc.Collection, "../Another/");
            foreach (TfvcSignIns known in (TfvcSignIns[])[signIns, new(kept), new(kept, keeps: false)])
            {
                using TfvcConnection beside = new(another, account, known, () => true, overHttp: true);
                Assert.Equal(TfvcFailureKind.SignInRefused, await KindAsync(beside));
            }
            Assert.Equal(1, tfvc.FailedLogOns);
            string[] files = Directory.GetFiles(kept);
            Assert.DoesNotContain(files, file => (file + File.ReadAllText(file)).Contains("ben", StringComparison.OrdinalIgnoreCase));

            // One nobody is at reads what others keep and writes nothing of its own, sending a refused account once all the same.
            string read = TestFolders.Create("signins-read");
            using TfvcConnection unkept = Connection(tfvc, account, new TfvcSignIns(read, keeps: false), overHttp: true);
            Assert.Equal([TfvcFailureKind.SignInRefused, TfvcFailureKind.SignInRefused], [await KindAsync(unkept), await KindAsync(unkept)]);
            Assert.Equal(2, tfvc.FailedLogOns);
            Assert.Empty(Directory.EnumerateFileSystemEntries(read));
        }
    }, row => $"{row.Name} by {string.Join(" or ", row.Ways)}");

    [Fact]
    public async Task An_account_the_server_took_stays_taken_whatever_becomes_of_it_elsewhere()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux() && !ManagedNtlm, "NTLM with a user and a password needs the gss-ntlmssp package on Linux, which a machine may lack");
        await using StandInTfvc tfvc = Shop(StandInSignIn.Account(User));
        TfvcSignIns signIns = new(TestFolders.Create("signins"));
        TfvcCredentials account = TfvcCredentials.Account(User, "not-a-password", Saved);
        using TfvcConnection connection = Connection(tfvc, account, signIns, overHttp: true);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);

        // Refused by another collection, it may only have no part in that one.
        tfvc.SignIn = StandInSignIn.Account(@"CORP\ben");
        using TfvcConnection beside = new(new Uri(tfvc.Collection, "../Another/"), account, signIns, () => true, overHttp: true);
        TfvcFailure refused = await RefusedAsync(beside);
        Assert.Equal((TfvcFailureKind.SignInRefused, TfvcWords.RefusedHere(server: beside.Server, collection: Words.Verbatim(beside.Collection.AbsoluteUri)).English), (refused.Kind, refused.Why.English));
        tfvc.SignIn = StandInSignIn.Account(User);
        await server.SettingsAsync(Cancel);
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(beside)).Kind);
        Assert.Equal(1, tfvc.FailedLogOns);

        // Trying one again signs none in anew that is signed in.
        int before = tfvc.LogOns;
        await connection.TryAgainAsync(Cancel);
        await server.SettingsAsync(Cancel);
        Assert.Equal(before, tfvc.LogOns);

        // A refusal of a request the account didn't go with, as of one whose ticket ran out, refuses nobody.
        tfvc.AnswerOnce("GetServerSettings", 401);
        await server.SettingsAsync(Cancel);
        Assert.Equal(1, tfvc.FailedLogOns);

        // Its password changed at the server, one whose refusal is lost isn't sent again by itself, for a file neither.
        string file = (await NewestAsync(server, "$/Shop/a.cs")).Download!;
        tfvc.SignIn = StandInSignIn.Account(@"CORP\ben");
        tfvc.Drop(StandInTfvc.RefusedSignIn, StandInDrop.After);
        Assert.Equal(TfvcFailureKind.Lost, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);
        Assert.Equal(2, tfvc.FailedLogOns);
        connection.SendAgain();
        tfvc.Drop(StandInTfvc.RefusedSignIn, StandInDrop.After);
        Assert.Equal(TfvcFailureKind.Lost, (await Assert.ThrowsAsync<TfvcFailure>(() => server.DownloadAsync(file, Stream.Null, null, Cancel))).Kind);
        Assert.Equal(3, tfvc.FailedLogOns);
    }

    /// <summary>As its password changed, or its access to one collection was taken away.</summary>
    [Fact]
    public async Task An_account_refused_by_a_collection_that_took_it_is_refused_for_the_server_until_another_takes_it_again()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux() && !ManagedNtlm, "NTLM with a user and a password needs the gss-ntlmssp package on Linux, which a machine may lack");
        await using StandInTfvc tfvc = Shop(StandInSignIn.Account(User));
        TfvcSignIns signIns = new(TestFolders.Create("signins"));
        TfvcCredentials account = TfvcCredentials.Account(User, "not-a-password", Saved);
        using TfvcConnection shop = Connection(tfvc, account, signIns, overHttp: true);
        TfvcServer server = await TfvcServer.ConnectAsync(shop, Cancel);
        using TfvcConnection bank = new(new Uri(tfvc.Collection, "../Bank/"), account, signIns, () => true, overHttp: true);
        await BankTakesItAsync();

        // Opened again, the collection is the one that took the account before.
        tfvc.SignIn = StandInSignIn.Account(@"CORP\ben");
        using (TfvcConnection again = Connection(tfvc, account, signIns, overHttp: true))
        {
            Assert.Equal(TfvcWords.AccountRefused(again.Server).English, (await RefusedAsync(again)).Why.English);
        }
        Assert.Equal(TfvcFailureKind.SignInRefused, await KindAsync(bank));
        Assert.Equal(1, tfvc.FailedLogOns);

        // Taken again by one alone, it may only have no part in the other, however that stood before.
        tfvc.SignIn = StandInSignIn.Account(User);
        await bank.TryAgainAsync(Cancel);
        await BankTakesItAsync();
        tfvc.SignIn = StandInSignIn.Account(@"CORP\ben");
        TfvcFailure refused = await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel));
        Assert.Equal(TfvcWords.RefusedHere(server: shop.Server, collection: Words.Verbatim(shop.Collection.AbsoluteUri)).English, refused.Why.English);
        tfvc.SignIn = StandInSignIn.Account(User);
        await BankTakesItAsync();
        Assert.Equal(2, tfvc.FailedLogOns);

        // It has no TFVC, which the server says only to an account it takes.
        async Task BankTakesItAsync()
        {
            tfvc.AnswerOnce(string.Empty, 404);
            Assert.Equal(TfvcFailureKind.NoTfvc, await KindAsync(bank));
        }
    }

    /// <summary>As a refused sign-in is tried again while the file of its refusal is held by another program, and is refused.</summary>
    [Fact]
    public async Task A_sign_in_refused_anew_is_not_sent_again_once_the_file_of_the_refusal_before_can_be_read()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token("another"));
        string kept = TestFolders.Create("signins");
        TfvcSignIns signIns = new(kept);
        using TfvcConnection connection = Connection(tfvc, signIns: signIns);
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);

        using (Undeletable(kept, Assert.Single(Directory.GetFiles(kept, "*.txt")), unreadable: true))
        {
            Assert.SkipWhen(!OperatingSystem.IsWindows() && Libc.Access(kept, Libc.MayWrite) == 0, "The test runs as root, who deletes a file from a read-only folder all the same");
            await connection.TryAgainAsync(Cancel);
            Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
            Assert.Equal(2, tfvc.FailedLogOns);
        }
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
        Assert.Equal(2, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task What_a_Passenger_signed_in_all_along_is_refused_counts_where_the_refusal_before_was_overruled()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        string kept = TestFolders.Create("signins");
        using TfvcConnection allAlong = Connection(tfvc, signIns: new TfvcSignIns(kept));
        TfvcServer server = await TfvcServer.ConnectAsync(allAlong, Cancel);
        TfvcSignIns signIns = new(kept);
        using TfvcConnection connection = Connection(tfvc, signIns: signIns);
        tfvc.SignIn = StandInSignIn.Token("another");
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);

        using (Undeletable(kept, Assert.Single(Directory.GetFiles(kept, "*.txt"))))
        {
            Assert.SkipWhen(!OperatingSystem.IsWindows() && Libc.Access(kept, Libc.MayWrite) == 0, "The test runs as root, who deletes a file from a read-only folder all the same");
            await connection.TryAgainAsync(Cancel);
        }
        Assert.Equal(TfvcFailureKind.SignInRefused, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
        Assert.Equal(2, tfvc.FailedLogOns);
    }

    /// <summary>As with a home folder on a share that dropped for a while.</summary>
    [Fact]
    public async Task Trying_again_counts_though_the_folder_of_what_was_refused_is_away()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token("another"));
        string kept = TestFolders.Create("signins");
        string away = kept + "-away";
        TfvcSignIns signIns = new(kept);
        using TfvcConnection connection = Connection(tfvc, signIns: signIns);
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);

        Directory.Move(kept, away);
        await File.Create(kept).DisposeAsync();
        Assert.Equal(TfvcFailureKind.SignInRefused, (await RefusedAsync(connection)).Kind);
        Assert.Equal(1, tfvc.FailedLogOns);
        await connection.TryAgainAsync(Cancel);
        File.Delete(kept);
        Directory.Move(away, kept);

        tfvc.SignIn = StandInSignIn.Token(Token);
        await TfvcServer.ConnectAsync(connection, Cancel);
        Assert.Equal(1, tfvc.FailedLogOns);
    }

    /// <summary>The other connection's sign-in taken just before the refusal comes, after it, and once that is closed.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_refusal_told_late_undoes_no_sign_in_of_another_connection_that_went_later(bool underWay, bool closed)
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        string kept = TestFolders.Create("signins");
        TfvcSignIns signIns = new(kept);
        using TfvcConnection connection = Connection(tfvc, signIns: signIns);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        tfvc.SignIn = StandInSignIn.Token("another");
        StandInHeldAnswer refused = tfvc.Hold(StandInTfvc.RefusedSignIn);
        Task<List<WorkspaceInfo>> late = server.WorkspacesAsync(User, null, Cancel);
        await refused.Reached;

        tfvc.SignIn = StandInSignIn.Token(Token);
        using TfvcConnection since = Connection(tfvc, signIns: signIns);
        StandInHeldAnswer taking = tfvc.Hold("Connect");
        Task<TfvcServer> connecting = TfvcServer.ConnectAsync(since, Cancel);
        await taking.Reached;
        if (!underWay)
        {
            taking.Dispose();
            await connecting;
        }
        refused.Dispose();
        if (underWay)
        {
            Assert.True(Waiting.Until(() => signIns.Refused(connection.Collection, TfvcCredentials.Token(Token, Saved).Who), TimeSpan.FromSeconds(30)), "The late refusal never counted, so nothing was tested");
        }
        if (closed)
        {
            since.Dispose();
            Assert.Equal(TfvcFailureKind.Lost, (await Assert.ThrowsAsync<TfvcFailure>(() => connecting)).Kind);
        }
        taking.Dispose();

        await late;
        using TfvcConnection restarted = Connection(tfvc, signIns: new TfvcSignIns(kept));
        await TfvcServer.ConnectAsync(restarted, Cancel);
        Assert.Equal(1, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task A_refusal_of_a_request_that_went_later_stands_though_an_earlier_one_is_told_taken_after_it()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        TfvcSignIns signIns = new(null);
        using TfvcConnection connection = Connection(tfvc, signIns: signIns);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        using TfvcConnection beside = Connection(tfvc, signIns: signIns);
        StandInHeldAnswer taking = tfvc.Hold("Connect");
        Task<TfvcServer> connecting = TfvcServer.ConnectAsync(beside, Cancel);
        await taking.Reached;

        tfvc.SignIn = StandInSignIn.Token("another");
        Task<ServerSettings> later = server.SettingsAsync(Cancel);
        Assert.True(Waiting.Until(() => signIns.Refused(connection.Collection, TfvcCredentials.Token(Token, Saved).Who), TimeSpan.FromSeconds(30)), "The later request was not refused, so nothing was tested");
        taking.Dispose();

        Assert.Equal(TfvcFailureKind.SignInRefused, (await Assert.ThrowsAsync<TfvcFailure>(() => later)).Kind);
        TfvcServer taken = await connecting;
        Assert.Equal(TfvcFailureKind.SignInRefused, (await Assert.ThrowsAsync<TfvcFailure>(() => taken.SettingsAsync(Cancel))).Kind);
        Assert.Equal(1, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task A_refusal_told_late_undoes_no_sign_in_the_server_took_since()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux() && !ManagedNtlm, "NTLM with a user and a password needs the gss-ntlmssp package on Linux, which a machine may lack");
        await using StandInTfvc tfvc = Shop(StandInSignIn.Account(User));
        string kept = TestFolders.Create("signins");
        TfvcSignIns signIns = new(kept);
        TfvcCredentials account = TfvcCredentials.Account(User, "not-a-password", Saved);
        using TfvcConnection connection = Connection(tfvc, account, signIns, overHttp: true);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        tfvc.SignIn = StandInSignIn.Account(@"CORP\ben");
        StandInHeldAnswer refused = tfvc.Hold(StandInTfvc.RefusedSignIn);
        Task<List<WorkspaceInfo>> late = server.WorkspacesAsync(User, null, Cancel);
        await refused.Reached;

        // The server takes the account again, as one unlocked, and a request whose sign-in ran out goes with it anew.
        tfvc.SignIn = StandInSignIn.Account(User);
        await server.SettingsAsync(Cancel);
        tfvc.AnswerOnce("GetServerSettings", 401);
        StandInHeldAnswer taking = tfvc.Hold("GetServerSettings");
        Task<ServerSettings> anew = server.SettingsAsync(Cancel);
        await taking.Reached;
        refused.Dispose();
        Assert.True(Waiting.Until(() => signIns.Refused(new Uri(tfvc.Collection, "/"), account.Who), TimeSpan.FromSeconds(30)), "The late refusal never counted, so nothing was tested");
        taking.Dispose();

        await anew;
        await late;
        using TfvcConnection beside = Connection(tfvc, account, signIns, overHttp: true);
        await TfvcServer.ConnectAsync(beside, Cancel);
        using TfvcConnection restarted = Connection(tfvc, account, new TfvcSignIns(kept), overHttp: true);
        await TfvcServer.ConnectAsync(restarted, Cancel);
        Assert.Equal(1, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task A_refusal_counts_though_another_request_let_go_of_the_sign_in_meanwhile()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux() && !ManagedNtlm, "NTLM with a user and a password needs the gss-ntlmssp package on Linux, which a machine may lack");
        await using StandInTfvc tfvc = Shop(StandInSignIn.Account(User));
        using TfvcConnection connection = Connection(tfvc, TfvcCredentials.Account(User, "not-a-password", Saved), overHttp: true);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        tfvc.SignIn = StandInSignIn.Account(@"CORP\ben");
        StandInHeldAnswer held = tfvc.Hold(StandInTfvc.RefusedSignIn);
        Task<List<WorkspaceInfo>> sent = server.WorkspacesAsync(User, null, Cancel);
        await held.Reached;

        // A page to sign in on names no way an account goes, so this one is refused with nothing of it sent.
        tfvc.Refusal = StandInRefusal.Page;
        Assert.Equal(TfvcFailureKind.NoWayToSignIn, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);
        tfvc.Refusal = StandInRefusal.Challenge;
        held.Dispose();

        Assert.Equal(TfvcFailureKind.SignInRefused, (await Assert.ThrowsAsync<TfvcFailure>(() => sent)).Kind);
        Assert.Equal(TfvcFailureKind.SignInRefused, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);
        Assert.Equal(1, tfvc.FailedLogOns);
    }

    [Fact]
    public async Task An_account_is_not_sent_to_a_server_that_takes_none()
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        using TfvcConnection connection = Connection(tfvc, TfvcCredentials.Account(User, "not-a-password", Saved), overHttp: true);

        Assert.Equal(TfvcFailureKind.NoWayToSignIn, await KindAsync(connection));
        Assert.Equal(0, tfvc.LogOns);
    }

    [Fact]
    public async Task Nothing_is_asked_where_it_may_not_be()
    {
        await using StandInTfvc tfvc = Shop();
        bool trusted = false;
        using TfvcConnection connection = Connection(tfvc, trusted: () => trusted);
        Assert.Equal(TfvcFailureKind.Untrusted, await KindAsync(connection));
        Assert.Empty(tfvc.Asked);
        trusted = true;
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        int asked = tfvc.Asked.Count;
        trusted = false;
        Assert.Equal(TfvcFailureKind.Untrusted, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);
        Assert.Equal(asked, tfvc.Asked.Count);

        // Refused before a name is looked up: no such host is ever reached. A password in the address is not kept.
        Uri plain = new("http://anna:not-a-password@tfs.example.invalid:8080/tfs/Shop");
        using TfvcConnection token = new(plain, TfvcCredentials.Token(Token, Saved), new TfvcSignIns(null), () => true);
        using TfvcConnection account = new(plain, TfvcCredentials.Account(User, "not-a-password", Saved), new TfvcSignIns(null), () => true);
        Assert.Equal(TfvcFailureKind.PlainHttp, await KindAsync(token));
        Assert.Equal(TfvcFailureKind.PlainHttpUnagreed, await KindAsync(account));
        Assert.Empty(token.Collection.UserInfo);
    }

    /// <summary>The hosts named are none there is, so a request of one would fail for another reason.</summary>
    [Fact]
    public Task A_sign_in_goes_to_no_host_it_is_not_for_though_the_server_names_it() => Cases.EachAsync<(TfvcCredentials By, string Named)>(
    [
        (TfvcCredentials.Token(Token, Saved), "http://files.example.invalid/download.ashx"),
        (TfvcCredentials.Account(User, "not-a-password", Saved), "http://files.example.invalid/download.ashx"),
        (TfvcCredentials.Account(User, "not-a-password", Saved), "https://files.example.invalid/download.ashx"),
    ], async row =>
    {
        await using StandInTfvc tfvc = Shop();
        using (TfvcConnection own = Connection(tfvc))
        {
            await TfvcServer.ConnectAsync(own, Cancel);
        }
        StandInAnswer known = Assert.Single(tfvc.AskedOf("Connect")).Answer!;
        XDocument naming = XDocument.Parse(Encoding.UTF8.GetString(known.Body));
        XElement downloads = naming.Descendants().Single(element => (string?)element.Attribute("identifier") == "29b91065-1314-41d5-ab70-0bfa9896a51d");
        downloads.SetAttributeValue("relativeToSetting", 3);
        downloads.Elements().Remove();
        downloads.Add(new XElement(downloads.Name.Namespace + "LocationMappings",
            new XElement(downloads.Name.Namespace + "LocationMapping", new XAttribute("accessMappingMoniker", "Files"), new XAttribute("location", row.Named))));
        tfvc.AnswerOnce("Connect", 200, naming.ToString(SaveOptions.DisableFormatting), known.Type);

        using TfvcConnection connection = Connection(tfvc, row.By, overHttp: true);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        VersionedItem item = await NewestAsync(server, "$/Shop/a.cs");
        using MemoryStream brought = new();
        Assert.Equal(TfvcFailureKind.Elsewhere, (await Assert.ThrowsAsync<TfvcFailure>(() => server.DownloadAsync(item.Download!, brought, item.Hash, Cancel))).Kind);
    }, row => $"{(row.By.Network is null ? "a token" : "an account")} to {row.Named}");

    [Fact]
    public async Task A_change_whose_answer_is_lost_is_never_sent_again_and_a_question_is()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);

        foreach ((int asked, StandInDrop when) in ((int, StandInDrop)[])[(1, StandInDrop.After), (2, StandInDrop.Partway)])
        {
            tfvc.Drop("PendChanges", when);
            TfvcFailure lost = await Assert.ThrowsAsync<TfvcFailure>(() => server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel));

            Assert.Equal((TfvcFailureKind.Lost, true), (lost.Kind, lost.MayHaveRun));
            Assert.Equal(asked, tfvc.AskedOf("PendChanges").Count);
            Assert.Single(await PendingAsync(server));
        }

        int before = tfvc.AskedOf("QueryPendingSets").Count;
        tfvc.Drop("QueryPendingSets", StandInDrop.Before);
        Assert.Single(await PendingAsync(server));
        Assert.Equal(before + 2, tfvc.AskedOf("QueryPendingSets").Count);

        // A connection closed under a request loses its answer too.
        StandInHeldAnswer held = tfvc.Hold("PendChanges");
        Task<PendResult> pending = server.PendAsync(Work, [Edit("$/Shop/b.cs")], PendChangesOptions.None, Into([]), Cancel);
        await held.Reached;
        connection.Dispose();
        TfvcFailure closed = await Assert.ThrowsAsync<TfvcFailure>(() => pending);
        Assert.Equal((TfvcFailureKind.Lost, true), (closed.Kind, closed.MayHaveRun));
        Assert.Equal(TfvcFailureKind.Unavailable, (await Assert.ThrowsAsync<TfvcFailure>(() => server.SettingsAsync(Cancel))).Kind);
        held.Dispose();
    }

    [Fact]
    public async Task A_connection_closed_as_an_answer_is_read_ends_the_reading()
    {
        await using StandInTfvc tfvc = Shop();
        tfvc.Commit("Adds many", [.. Enumerable.Range(0, 2000).Select(at => StandInChange.Put($"$/Shop/many/{at}.cs", "x"))]);
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        int read = 0;

        TfvcFailure closed = await Assert.ThrowsAsync<TfvcFailure>(() => server.ItemsAsync(null, new ItemQuery([new ItemSpec("$/Shop", RecursionType.Full)]), VersionSpec.Newest, (_, _) =>
        {
            read++;
            connection.Dispose();
            return ValueTask.CompletedTask;
        }, Cancel));

        Assert.Equal((TfvcFailureKind.Lost, false), (closed.Kind, closed.MayHaveRun));
        Assert.True(read < 2000, "The answer was read to its end though the connection was closed at its first row");
    }

    [Fact]
    public async Task What_a_row_is_handed_to_fails_with_its_own_failure_and_not_as_the_servers()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        IOException full = new("The disk is full");

        Assert.Same(full, await Assert.ThrowsAsync<IOException>(() => server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, _ => throw full, Cancel)));
        Assert.Same(full, await Assert.ThrowsAsync<IOException>(() =>
            server.ItemsAsync(null, new ItemQuery([new ItemSpec("$/Shop", RecursionType.Full)]), VersionSpec.Newest, (_, _) => throw full, Cancel)));

        // The server had made the change before it was told.
        Assert.Single(await PendingAsync(server));
    }

    [Fact]
    public async Task A_server_asking_to_be_left_alone_is()
    {
        await using StandInTfvc tfvc = Shop();
        PassingClock clock = new();
        using TfvcConnection connection = Connection(tfvc, clock: clock);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);

        // Asked for in an answer that is given: the next request waits it out.
        tfvc.AddHeaders("GetServerSettings", ("Retry-After", "20"));
        await server.SettingsAsync(Cancel);
        await server.SettingsAsync(Cancel);
        Assert.Equal([TimeSpan.FromSeconds(20)], clock.Waited());

        tfvc.AnswerOnce("QueryWorkspaces", 429, headers: ("Retry-After", "30"));
        Assert.Single(await server.WorkspacesAsync(User, null, Cancel));
        Assert.Equal([TimeSpan.FromSeconds(30)], clock.Waited());

        // One that changes something is the caller's to send again, once it is told how long to wait.
        tfvc.AnswerOnce("PendChanges", 429, headers: ("Retry-After", "40"));
        TfvcFailure busy = await Assert.ThrowsAsync<TfvcFailure>(() =>
            server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel));
        Assert.Equal((TfvcFailureKind.Busy, TimeSpan.FromSeconds(40), false), (busy.Kind, busy.Wait, busy.MayHaveRun));

        VersionedItem item = await NewestAsync(server, "$/Shop/a.cs");
        Assert.Equal([TimeSpan.FromSeconds(40)], clock.Waited());
        tfvc.AnswerOnce("Download", 429, headers: ("Retry-After", "50"));
        using MemoryStream brought = new();
        await server.DownloadAsync(item.Download!, brought, item.Hash, Cancel);
        Assert.Equal([TimeSpan.FromSeconds(50)], clock.Waited());

        // Asked five times in all at most, one lost on the way among them.
        int before = tfvc.AskedOf("QueryWorkspaces").Count;
        foreach (int at in Enumerable.Range(0, 10))
        {
            if (at is 2 or 9)
            {
                tfvc.Drop("QueryWorkspaces", StandInDrop.Before);
            }
            else
            {
                tfvc.AnswerOnce("QueryWorkspaces", 429, headers: ("Retry-After", "1"));
            }
        }
        foreach ((TfvcFailureKind kind, int asked) in ((TfvcFailureKind, int)[])[(TfvcFailureKind.Busy, 5), (TfvcFailureKind.Lost, 10)])
        {
            Assert.Equal(kind, (await Assert.ThrowsAsync<TfvcFailure>(() => server.WorkspacesAsync(User, null, Cancel))).Kind);
            Assert.Equal(before + asked, tfvc.AskedOf("QueryWorkspaces").Count);
        }
    }

    [Fact]
    public async Task How_long_a_server_asks_for_is_told_as_its_word_only_where_it_says_and_an_hour_is_not_waited_for()
    {
        await using StandInTfvc tfvc = Shop();
        PassingClock clock = new();
        using TfvcConnection connection = Connection(tfvc, clock: clock);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);

        tfvc.AnswerOnce("PendChanges", 429);
        TfvcFailure busy = await Assert.ThrowsAsync<TfvcFailure>(() => server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel));
        Assert.Equal((TfvcFailureKind.Busy, null, false), (busy.Kind, busy.Wait, busy.MayHaveRun));
        await server.SettingsAsync(Cancel);
        Assert.Single(clock.Waited());

        tfvc.AnswerOnce("QueryWorkspaces", 429, headers: ("Retry-After", "3600"));
        busy = await Assert.ThrowsAsync<TfvcFailure>(() => server.WorkspacesAsync(User, null, Cancel));
        Assert.Equal((TfvcFailureKind.Busy, TimeSpan.FromHours(1)), (busy.Kind, busy.Wait));
        Assert.Empty(clock.Waited());
    }

    [Fact]
    public Task An_answer_that_is_none_of_the_servers_is_told_for_what_it_is() => Cases.EachAsync<(int Status, string Body, string? Type, (string, string)[] Headers, TfvcFailureKind Kind, bool MayHaveRun)>(
    [
        (200, "<html>Welcome to the hotel</html>", "text/html", [], TfvcFailureKind.NotUnderstood, true),
        (200, "<Envelope xmlns=\"http://www.w3.org/2003/05/soap-envelope\"><Body>", "application/soap+xml", [], TfvcFailureKind.NotUnderstood, true),
        (200, "", "application/soap+xml", [], TfvcFailureKind.NotUnderstood, true),
        (302, "", null, [("Location", "https://elsewhere.example.invalid/tfs")], TfvcFailureKind.Elsewhere, false),
        (302, "", null, [], TfvcFailureKind.Unavailable, true),
        // A hotel's own sign-in page is none of the server's.
        (302, "", null, [("Location", "https://hotel.example.invalid/_signin")], TfvcFailureKind.Elsewhere, false),
        (203, "<html>Welcome to the hotel</html>", "text/html", [], TfvcFailureKind.NotUnderstood, true),
        (400, "", null, [], TfvcFailureKind.Fault, false),
        (413, "<html>Too large</html>", "text/html", [], TfvcFailureKind.Fault, false),
        (403, "", null, [], TfvcFailureKind.Denied, false),
        (404, "", null, [], TfvcFailureKind.NoTfvc, false),
        (407, "", null, [], TfvcFailureKind.Unavailable, false),
        (500, "<html>Oops</html>", "text/html", [], TfvcFailureKind.Unavailable, true),
        (503, "", null, [], TfvcFailureKind.Unavailable, true),
    ], async row =>
    {
        await using StandInTfvc tfvc = Shop(StandInSignIn.Token(Token));
        using TfvcConnection connection = Connection(tfvc);

        // The first answer a sign-in gets among them refuses nobody, though the person may have to ask for it to go again.
        tfvc.AnswerOnce("Connect", row.Status, row.Body, row.Type, row.Headers);
        Assert.Equal(row.Kind, await KindAsync(connection));
        connection.SendAgain();
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        tfvc.AnswerOnce("QueryWorkspaces", row.Status, row.Body, row.Type, row.Headers);
        TfvcFailure read = await Assert.ThrowsAsync<TfvcFailure>(() => server.WorkspacesAsync(User, null, Cancel));
        Assert.Equal((row.Kind, false), (read.Kind, read.MayHaveRun));
        Assert.Single(await server.WorkspacesAsync(User, null, Cancel));

        tfvc.AnswerOnce("PendChanges", row.Status, row.Body, row.Type, row.Headers);
        TfvcFailure changed = await Assert.ThrowsAsync<TfvcFailure>(() => server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel));
        Assert.Equal((row.Kind, row.MayHaveRun), (changed.Kind, changed.MayHaveRun));
        Assert.Equal(row.MayHaveRun ? TfvcWords.MayBeDone(changed.Unsent().Why).English : changed.Unsent().Why.English, changed.Why.English);
        Assert.Single(tfvc.AskedOf("PendChanges"));
    }, row => $"{row.Status} {row.Type} {row.Body} {string.Join(", ", row.Headers)}");

    [Fact]
    public async Task A_packed_answer_cut_short_is_told_from_one_that_does_not_unpack()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        await server.WorkspacesAsync(User, null, Cancel);
        byte[] whole = Packed(tfvc.AskedOf("QueryWorkspaces")[^1].Answer!.Body);

        foreach ((byte[] sent, Words why) in ((byte[], Words)[])[(whole[..(whole.Length / 2)], TfvcWords.EndsEarly), ("<html>Welcome</html>"u8.ToArray(), TfvcWords.NotPacked)])
        {
            tfvc.AnswerOnce("QueryWorkspaces", 200, sent, "application/soap+xml", ("Content-Encoding", "gzip"));
            TfvcFailure unread = await Assert.ThrowsAsync<TfvcFailure>(() => server.WorkspacesAsync(User, null, Cancel));
            Assert.Equal((TfvcFailureKind.NotUnderstood, TfvcWords.NotUnderstood(server: connection.Server, operation: Words.Code("QueryWorkspaces"), why: why).English), (unread.Kind, unread.Why.English));
        }
    }

    [Fact]
    public async Task What_a_server_says_of_a_refusal_is_told_and_no_secret_in_an_address_is()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);

        tfvc.AnswerOnce("QueryWorkspaces", 403, headers: ("X-TFS-ServiceError", "Basic+is%20off"));
        TfvcFailure denied = await Assert.ThrowsAsync<TfvcFailure>(() => server.WorkspacesAsync(User, null, Cancel));
        Assert.Equal((TfvcFailureKind.Denied, TfvcWords.DeniedSaying(server: connection.Server, said: Words.Verbatim("Basic is off")).English), (denied.Kind, denied.Why.English));

        string service = tfvc.AskedOf("QueryWorkspaces")[^1].Path[connection.Collection.AbsolutePath.Length..];
        tfvc.AnswerOnce("QueryWorkspaces", 302, headers: ("Location", $"https://anna:hidden@moved.example.invalid/Shop/{service}?token=hidden"));
        TfvcFailure moved = await Assert.ThrowsAsync<TfvcFailure>(() => server.WorkspacesAsync(User, null, Cancel));
        Assert.Equal(TfvcWords.SendsOn(server: connection.Server, other: Words.Verbatim("https://moved.example.invalid/Shop/")).English, moved.Why.English);
    }

    [Fact]
    public async Task An_answer_that_leaves_out_what_became_of_a_change_is_not_taken_for_one_that_tells()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        await server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel);
        StandInAnswer pended = tfvc.AskedOf("PendChanges")[^1].Answer!;
        string told = Encoding.UTF8.GetString(pended.Body);
        string names = tfvc.AskedOf("PendChanges")[^1].Request!.Name.NamespaceName;

        // The server changed the workspace's own folders on the way.
        tfvc.AnswerOnce("PendChanges", 200, told.Replace("<changePendedFlags>1<", "<changePendedFlags>3<", StringComparison.Ordinal), pended.Type);
        Assert.True((await server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel)).FoldersChanged, "The workspace's folders changed and nobody is told");

        foreach (string result in (string[])["", "<CheckInResult/>", "<CheckInResult/><failures><Failure code=\"X\" sev=\"Warning\"/></failures>"])
        {
            tfvc.AnswerOnce("CheckIn", 200, $"<s:Envelope xmlns:s=\"{SoapWriter.Envelope}\"><s:Body><CheckInResponse xmlns=\"{names}\">{result}</CheckInResponse></s:Body></s:Envelope>", "application/soap+xml");
            TfvcFailure untold = await Assert.ThrowsAsync<TfvcFailure>(() => server.CheckInAsync(Work, ["$/Shop/a.cs"], new CheckinInfo(User, "x"), Cancel));
            Assert.Equal((TfvcFailureKind.NotUnderstood, true), (untold.Kind, untold.MayHaveRun));
        }
    }

    [Fact]
    public async Task A_refusal_comes_with_its_name_and_what_the_server_says_beside()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        tfvc.FaultOnce("CheckIn", "ActionDeniedBySubscriberException", "Gated", ("SubscriberType", "Build"), ("StatusCode", 1));

        TfvcFailure refused = await Assert.ThrowsAsync<TfvcFailure>(() => server.CheckInAsync(Work, ["$/Shop/a.cs"], new CheckinInfo(User, "x"), Cancel));

        Assert.Equal((TfvcFailureKind.Fault, "ActionDeniedBySubscriberException", false), (refused.Kind, refused.Fault?.Code, refused.MayHaveRun));
        Assert.Equal(1, refused.Fault!.Properties["StatusCode"]);

        tfvc.Refuse(new StandInFailure("PendChanges", "$/Shop/a.cs", "ItemLockedException", "Ben has it"));
        List<GetOperation> pended = [];
        IReadOnlyList<ItemFailure> passed = (await server.PendAsync(Work, [Edit("$/Shop/a.cs"), Edit("$/Shop/b.cs")], PendChangesOptions.None, Into(pended), Cancel)).Failures;
        Assert.Equal(("ItemLockedException", "$/Shop/a.cs"), (Assert.Single(passed).Code, passed[0].ServerItem));
        Assert.Equal("$/Shop/b.cs", Assert.Single(pended).TargetServerItem);
    }

    [Fact]
    public Task A_changed_files_content_reaches_the_server_whole_whatever_its_size() => Cases.EachAsync<(string Name, byte[] Bytes)>(
    [
        ("empty", []),
        ("words", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("the same line\r\n", 1000)))),
        ("two parts and a little, that packs into less", [.. Enumerable.Range(0, (9 << 20) + 7).Select(at => (byte)(at >> 13))]),
        ("two parts and a little, that doesn't", RandomNumberGenerator.GetBytes((9 << 20) + 7)),
    ], async row =>
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        await server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel);

        await UploadAsync(server, "$/Shop/a.cs", row.Bytes);
        await server.CheckInAsync(Work, ["$/Shop/a.cs"], new CheckinInfo(User, row.Name), Cancel);

        Assert.True(tfvc.Content("$/Shop/a.cs").AsSpan().SequenceEqual(row.Bytes), "The server has other content than was sent");
        VersionedItem item = await NewestAsync(server, "$/Shop/a.cs");
        using MemoryStream back = new();
        Assert.Equal(row.Bytes.Length, await server.DownloadAsync(item.Download!, back, item.Hash, Cancel));
        Assert.True(back.ToArray().AsSpan().SequenceEqual(row.Bytes), "The content came back otherwise than it went");
    }, row => row.Name);

    [Fact]
    public async Task A_file_whose_answer_breaks_off_is_brought_again_and_one_that_differs_is_refused()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        VersionedItem item = await NewestAsync(server, "$/Shop/a.cs");

        tfvc.Drop("Download", StandInDrop.After);
        using MemoryStream brought = new();
        await server.DownloadAsync(item.Download!, brought, item.Hash, Cancel);
        Assert.Equal("one\r\n", Encoding.UTF8.GetString(brought.ToArray()));

        // Broken off twice partway it is brought from its beginning, and a third time told as lost.
        foreach (int times in (int[])[2, 3])
        {
            int before = tfvc.AskedOf("Download").Count;
            foreach (int _ in Enumerable.Range(0, times))
            {
                tfvc.Drop("Download", StandInDrop.Partway);
            }
            brought.SetLength(0);
            Task<long> bringing = server.DownloadAsync(item.Download!, brought, item.Hash, Cancel);
            if (times == 3)
            {
                Assert.Equal(TfvcFailureKind.Lost, (await Assert.ThrowsAsync<TfvcFailure>(() => bringing)).Kind);
            }
            else
            {
                await bringing;
                Assert.Equal("one\r\n", Encoding.UTF8.GetString(brought.ToArray()));
            }
            Assert.Equal(before + 3, tfvc.AskedOf("Download").Count);
        }

        // Packed, it may break off inside an answer that is whole, and not every file has a checksum to tell it by.
        byte[] whole = Packed("one\r\n"u8);
        foreach ((Md5? hash, int lacks) in ((Md5?, int)[])[(item.Hash, 11), (null, 11), (null, 1)])
        {
            int before = tfvc.AskedOf("Download").Count;
            tfvc.AnswerOnce("Download", 200, whole[..^lacks], "application/gzip");
            brought.SetLength(0);
            await server.DownloadAsync(item.Download!, brought, hash, Cancel);
            Assert.Equal("one\r\n", Encoding.UTF8.GetString(brought.ToArray()));
            Assert.Equal(before + 2, tfvc.AskedOf("Download").Count);
        }

        // One that came whole and is damaged would come so again.
        foreach (byte[] wrong in (byte[][])[[.. whole[..^8], (byte)(whole[^8] ^ 1), .. whole[^7..]], "one\r\n"u8.ToArray()])
        {
            int before = tfvc.AskedOf("Download").Count;
            tfvc.AnswerOnce("Download", 200, wrong, "application/gzip");
            Assert.Equal(TfvcFailureKind.Damaged, (await Assert.ThrowsAsync<TfvcFailure>(() => server.DownloadAsync(item.Download!, brought, null, Cancel))).Kind);
            Assert.Equal(before + 1, tfvc.AskedOf("Download").Count);
        }

        using MemoryStream other = new();
        TfvcFailure damaged = await Assert.ThrowsAsync<TfvcFailure>(() => server.DownloadAsync(item.Download!, other, Md5.Of(MD5.HashData("two\r\n"u8)), Cancel));
        Assert.Equal(TfvcFailureKind.Damaged, damaged.Kind);

        // A refusal is known by its name, however long its words are or if they can't be read.
        foreach ((byte[] words, (string, string)[] packed) in ((byte[], (string, string)[])[])[("TF1: gone"u8.ToArray(), []), (new byte[100_000], []), (Broken("TF1: gone"u8), [("Content-Encoding", "gzip")])])
        {
            tfvc.AnswerOnce("Download", 500, words, "text/plain", [(TfvcServer.FileRefusal, "DestroyedContentUnavailableException"), .. packed]);
            TfvcFailure gone = await Assert.ThrowsAsync<TfvcFailure>(() => server.DownloadAsync(item.Download!, other, item.Hash, Cancel));
            Assert.Equal((TfvcFailureKind.Fault, "DestroyedContentUnavailableException"), (gone.Kind, gone.Fault?.Code));
        }
    }

    [Fact]
    public Task What_comes_in_a_files_place_is_never_written_as_the_file() => Cases.EachAsync<(int Status, string? Type, (string, string)[] Headers, TfvcFailureKind Kind)>(
    [
        (200, "text/html", [], TfvcFailureKind.NotUnderstood),
        (200, "application/json", [], TfvcFailureKind.NotUnderstood),
        (200, "application/octet-stream", [("Content-Encoding", "br")], TfvcFailureKind.NotUnderstood),
        (200, "application/octet-stream", [("Content-Encoding", "gzip, gzip")], TfvcFailureKind.NotUnderstood),
        (500, "text/html", [], TfvcFailureKind.Unavailable),
        (404, "text/html", [], TfvcFailureKind.Fault),
        (403, "text/html", [], TfvcFailureKind.Denied),
    ], async row =>
    {
        // Sent in chunks it doesn't say how long it is, so its type alone tells that it is no file.
        await using StandInTfvc tfvc = Shop(chunked: true);
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        VersionedItem item = await NewestAsync(server, "$/Shop/a.cs");
        tfvc.AnswerOnce("Download", row.Status, "<html>Welcome</html>", row.Type, row.Headers);
        using MemoryStream brought = new();

        Assert.Equal(row.Kind, (await Assert.ThrowsAsync<TfvcFailure>(() => server.DownloadAsync(item.Download!, brought, null, Cancel))).Kind);
        Assert.Equal(0, brought.Length);
    }, row => $"{row.Status} {row.Type} {string.Join(", ", row.Headers)}");

    [Fact]
    public async Task Content_the_server_has_destroyed_is_told_as_that_and_not_asked_for()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        using MemoryStream brought = new();

        Assert.Equal(TfvcFailureKind.Destroyed, (await Assert.ThrowsAsync<TfvcFailure>(() => server.DownloadAsync("type=rsa&fid=1023&ts=1", brought, null, Cancel))).Kind);
        Assert.Empty(tfvc.AskedOf("Download"));
    }

    [Fact]
    public Task A_file_this_machine_cannot_read_through_is_told_so_and_not_as_the_servers_failure() => Cases.EachAsync<(string Name, Exception? Failure)>(
    [
        ("a disk that fails", new IOException("The disk failed")),
        ("a file cut short as it goes", null),
    ], async row =>
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        await server.PendAsync(Work, [Edit("$/Shop/a.cs")], PendChangesOptions.None, Into([]), Cancel);
        using ReadOnce content = new(RandomNumberGenerator.GetBytes(100_000), row.Failure);

        Exception told = await Assert.ThrowsAnyAsync<IOException>(() => server.UploadAsync(Work, "$/Shop/a.cs", content, Md5.Of(MD5.HashData("x"u8)), Cancel));

        Assert.True(row.Failure is null ? told is DiskRefusedException : told == row.Failure, $"It was told as {told}");
        Assert.Empty(tfvc.Uploads);
    }, row => row.Name);

    [Fact]
    public async Task Work_given_up_ends_at_once_with_the_servers_answer_unread()
    {
        await using StandInTfvc tfvc = Shop();
        using TfvcConnection connection = Connection(tfvc);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        using CancellationTokenSource stop = new();
        using StandInHeldAnswer held = tfvc.Hold("QueryWorkspaces");

        Task<List<WorkspaceInfo>> asking = server.WorkspacesAsync(User, null, stop.Token);
        await held.Reached;
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
    }

    /// <summary>A server with a project of two files, and a workspace on this machine that has them.</summary>
    private static StandInTfvc Shop(StandInSignIn? signIn = null, bool chunked = false)
    {
        StandInTfvc tfvc = new(new StandInTfvcOptions { User = User, SignIn = signIn ?? StandInSignIn.Anyone, Chunked = chunked });
        tfvc.Commit("Starts", StandInChange.Put("$/Shop/a.cs", "one\r\n"), StandInChange.Put("$/Shop/b.cs", "b\r\n"));
        tfvc.AddWorkspace(Work.Name, Work.Owner, TfvcServer.Computer, ("$/Shop", Folder)).Get();
        return tfvc;
    }

    private static TfvcConnection Connection(StandInTfvc tfvc, TfvcCredentials? credentials = null, TfvcSignIns? signIns = null, Func<bool>? trusted = null, bool overHttp = false, TimeProvider? clock = null) =>
        new(tfvc.Collection, credentials ?? TfvcCredentials.Token(Token, Saved), signIns ?? new TfvcSignIns(null), trusted ?? (() => true), overHttp, clock: clock);

    /// <summary>Asks what brings the workspace to the newest, and whether there may be more.</summary>
    private static async Task<(string[] Items, bool More)> GottenAsync(TfvcServer server, GetOptions options)
    {
        List<GetOperation> operations = [];
        bool more = await server.GetAsync(Work, [new GetRequest(null, VersionSpec.Newest)], options, (_, operation) => Added(operations, operation), Cancel);
        return ([.. operations.Select(operation => operation.TargetServerItem)], more);
    }

    /// <summary>Brings what the workspace lacks and tells the server it has it: each file's content by its name.</summary>
    private static async Task<Dictionary<string, byte[]>> BringAsync(TfvcServer server)
    {
        List<GetOperation> operations = [];
        await server.GetAsync(Work, [new GetRequest(null, VersionSpec.Newest)], GetOptions.None, (_, operation) => Added(operations, operation), Cancel);
        Dictionary<string, byte[]> brought = new(StringComparer.Ordinal);
        foreach (GetOperation file in operations.Where(operation => operation.Type == ItemType.File))
        {
            using MemoryStream content = new();
            await server.DownloadAsync(file.Download!, content, file.Hash, Cancel);
            brought[Path.GetFileName(file.TargetLocal!)] = content.ToArray();
        }
        if (operations.Count > 0)
        {
            await server.HaveAsync(Work, [.. operations.Select(operation => new LocalVersionUpdate(operation.TargetServerItem, operation.ItemId, operation.TargetLocal, operation.ServerVersion))], Cancel);
        }
        return brought;
    }

    private static async Task<List<PendingChange>> PendingAsync(TfvcServer server)
    {
        List<PendingChange> pending = [];
        Assert.Empty(await server.PendingAsync(Work, Work, [new ItemSpec("$/", RecursionType.Full)], downloads: false, (_, change) => Added(pending, change), Cancel));
        return pending;
    }

    private static async Task<VersionedItem> NewestAsync(TfvcServer server, string serverItem)
    {
        List<VersionedItem> items = [];
        await server.ItemsAsync(null, new ItemQuery([new ItemSpec(serverItem)]) { Downloads = true }, VersionSpec.Newest, (_, item) => Added(items, item), Cancel);
        return Assert.Single(items);
    }

    private static async Task UploadAsync(TfvcServer server, string serverItem, byte[] bytes)
    {
        using MemoryStream content = new(bytes);
        await server.UploadAsync(Work, serverItem, content, Md5.Of(MD5.HashData(bytes)), Cancel);
    }

    private static Task<TfvcFailure> RefusedAsync(TfvcConnection connection) => Assert.ThrowsAsync<TfvcFailure>(() => TfvcServer.ConnectAsync(connection, Cancel));

    /// <summary>What kept a connection from being made, or null where it was.</summary>
    private static async Task<TfvcFailureKind?> KindAsync(TfvcConnection connection)
    {
        try
        {
            await TfvcServer.ConnectAsync(connection, Cancel);
            return null;
        }
        catch (TfvcFailure refused)
        {
            return refused.Kind;
        }
    }

    private static ChangeRequest Edit(string serverItem) => new(RequestType.Edit, new ItemSpec(serverItem));

    /// <summary>Bytes packed by gzip, and then what gzip doesn't write.</summary>
    private static byte[] Broken(ReadOnlySpan<byte> bytes)
    {
        using MemoryStream packed = new();
        using GZipStream gzip = new(packed, CompressionLevel.Optimal, leaveOpen: true);
        gzip.Write(bytes);
        gzip.Flush();
        packed.WriteByte(7);
        return packed.ToArray();
    }

    private static byte[] Packed(ReadOnlySpan<byte> bytes)
    {
        using MemoryStream packed = new();
        using (GZipStream gzip = new(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(bytes);
        }
        return packed.ToArray();
    }

    /// <summary>A file that can be read and written and not deleted until disposed: open on Windows, else in a folder closed to writes.</summary>
    private static IDisposable Undeletable(string folder, string file, bool unreadable = false)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileStream(file, FileMode.Open, FileAccess.Read, unreadable ? FileShare.None : FileShare.ReadWrite);
        }
        Reopened reopened = new((folder, File.GetUnixFileMode(folder)), (file, File.GetUnixFileMode(file)));
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        if (unreadable)
        {
            File.SetUnixFileMode(file, UnixFileMode.None);
        }
        return reopened;
    }

    private sealed class Reopened(params (string Path, UnixFileMode Mode)[] before) : IDisposable
    {
        public void Dispose()
        {
            if (!OperatingSystem.IsWindows())
            {
                foreach ((string path, UnixFileMode mode) in before)
                {
                    File.SetUnixFileMode(path, mode);
                }
            }
        }
    }

    private static Func<GetOperation, ValueTask> Into(List<GetOperation> operations) => operation => Added(operations, operation);

    private static ValueTask Added<T>(List<T> rows, T row)
    {
        rows.Add(row);
        return ValueTask.CompletedTask;
    }

    /// <summary>A file read through once, as it is packed, and then no more: failing, or at its end too early.</summary>
    private sealed class ReadOnce(byte[] bytes, Exception? failure) : MemoryStream(bytes)
    {
        private bool read;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (read)
            {
                return failure is null ? 0 : throw failure;
            }
            int got = await base.ReadAsync(buffer, cancellationToken);
            read = Position == Length;
            return got;
        }
    }

    /// <summary>A clock on which any wait is over at once, its time gone by.</summary>
    private sealed class PassingClock : TimeProvider
    {
        private readonly List<TimeSpan> waited = [];
        private long now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref now);

        /// <summary>What was waited since this was last asked.</summary>
        public TimeSpan[] Waited()
        {
            lock (waited)
            {
                TimeSpan[] since = [.. waited];
                waited.Clear();
                return since;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (waited)
            {
                waited.Add(dueTime);
            }
            Interlocked.Add(ref now, dueTime.Ticks);
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}

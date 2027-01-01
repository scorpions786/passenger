using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>How a workspace stands for a folder opened in it, against a server of the test's own (<see cref="TfvcRig"/>): what
/// each reading asks, what the disk alone says, what is kept for the next start, and where a file's stored text and
/// history come from.</summary>
[Collection(Beside.Name)]
public sealed class WorkspaceViewTests
{
    private const string A = "$/Shop/src/a.cs";
    private const string B = "$/Shop/src/b.cs";
    private const string C = "$/Shop/lib/c.cs";

    /// <summary>What every reading asks: the workspace, and what is pending in it.</summary>
    private static readonly string[] Changes = ["QueryWorkspace", "QueryPendingSets"];

    /// <summary>What one asks that has files to ask about.</summary>
    private static readonly string[] Items = [.. Changes, "QueryWorkspaceItems"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_workspace_is_read_whole_once_and_then_asked_only_for_what_changed_since()
    {
        await using Reader of = await Reader.OfAsync(Put(A), Put(B), Put(C));
        Assert.False(await of.View.BeginAsync(Cancel), "A workspace never read was begun with something kept");
        await of.AsksAsync(Items);
        WorkspaceState first = of.State;
        Assert.Equal(("", "", false, 3, 0), (Pending(first), Loose(first), first.Doubted, first.Reading.Items.Count, of.View.Hashed));

        // Nothing new: the same is said, and what it holds is not asked for again.
        await of.AsksAsync(Changes);
        Assert.True(of.State.Says(first), "The same answer is taken for another");
        Assert.Same(first.Reading.Items, of.State.Reading.Items);

        of.Rig.Pend(StandInChange.Put(A, "edited"), StandInChange.Put("$/Shop/src/new.cs", "new"));
        await of.AsksAsync(Changes);
        Assert.Equal($"{A} Edit, $/Shop/src/new.cs Add", Pending(of.State));
        Assert.Empty(Loose(of.State));

        // A change that moves files is asked about by name, and so is one that is gone again.
        of.Rig.Pend(StandInChange.Rename(B, "$/Shop/lib/b.cs"), StandInChange.Delete(C));
        await of.AsksAsync(Items);
        Assert.Equal($"$/Shop/lib/b.cs Rename, {C} Delete, {A} Edit, $/Shop/src/new.cs Add", Pending(of.State));
        Assert.Empty(Loose(of.State));
        Assert.Equal((B, of.Rig.PathOf("$/Shop/lib/b.cs")), (of.State.Reading.PendingOn("$/Shop/lib/b.cs")!.Source, of.State.Reading.LocalOf("$/Shop/lib/b.cs")));

        // Other folders mapped: everything is another.
        of.Rig.Change(workspace => workspace.Folders = [.. workspace.Folders, new StandInFolder("$/Shop/src", null)]);
        await of.AsksAsync(Items);
        Assert.Null(of.State.Reading.ItemOn(of.Rig.PathOf(A)));
    }

    [Fact]
    public async Task What_the_disk_says_otherwise_than_the_server_is_found_with_no_request_and_asked_about_once()
    {
        await using Reader of = await Reader.OfAsync(Put(A), Put(B), Put(C), StandInChange.Put("$/Shop/read.md", "read"));
        await of.AsksAsync(Items);

        // As long as it was, so that only reading it tells; one of another length is not read.
        of.Write(A, "$/Shop/src/x.cs");
        of.Write("$/Shop/read.md", "longer");
        of.Delete(C);
        Assert.Empty(await of.Rig.RequestsAsync(() => of.View.LookAsync([of.Rig.PathOf(A), of.Rig.PathOf("$/Shop/read.md"), Path.GetDirectoryName(of.Rig.PathOf(C))!], Cancel)));
        Assert.Equal($"{C} missing, $/Shop/read.md changed, {A} changed", Loose(of.State));
        Assert.Equal((true, 1), (of.State.Doubted, of.View.Hashed));

        // The server knows of none of them, which is an answer: it is not asked about them again.
        await of.AsksAsync(Items);
        Assert.Equal((3, false), (of.State.Loose.Count, of.State.Doubted));
        await of.AsksAsync(Changes);
        of.Write("$/Shop/read.md", "read");
        await of.View.LookAsync([of.Rig.PathOf("$/Shop/read.md")], Cancel);

        // Changed back, it is as it was; a file's own content is read once for each look.
        of.Write(A, "$/Shop/src/a.cs");
        await of.View.LookAsync([of.Rig.PathOf(A)], Cancel);
        Assert.Equal($"{C} missing", Loose(of.State));

        // Visual Studio got a newer version: marked read-only, it is no change, and the server is worth asking.
        of.Rig.Server.Commit("theirs", StandInChange.Put(B, "theirs"));
        of.Rig.Change(workspace => workspace.Get(B));
        await of.View.LookAsync([of.Rig.PathOf(B)], Cancel);
        Assert.Equal(($"{C} missing", true), (Loose(of.State), of.State.Doubted));
        await of.AsksAsync(Items);
        Assert.Equal((of.Rig.Server.Latest, false), (of.State.Reading.VersionOn(B), of.State.Doubted));

        // Checked out there and saved here: the server's word ends it.
        of.Rig.Pend(StandInChange.Put("$/Shop/read.md", "edited"));
        await of.View.LookAsync([of.Rig.PathOf("$/Shop/read.md")], Cancel);
        Assert.True(of.State.Doubted, "A file made writable elsewhere is no reason to ask");
        await of.AsksAsync(Items);
        Assert.Equal(("$/Shop/read.md Edit", $"{C} missing"), (Pending(of.State), Loose(of.State)));

        // What the disk came to say while the server was asked may be newer than its answer: it is asked about next.
        of.Rig.Pend(StandInChange.Delete(C));
        using (StandInHeldAnswer held = of.Rig.Server.Hold("QueryPendingSets"))
        {
            Task<WorkspaceState> reading = of.View.ReadAsync(of.Server, anew: false, Cancel);
            await held.Reached;
            of.Write(A, "$/Shop/src/x.cs");
            await of.View.LookAsync([of.Rig.PathOf(A)], Cancel);
            held.Dispose();
            await reading;
        }
        Assert.Equal(($"{A} changed", true), (Loose(of.State), of.State.Doubted));
        await of.AsksAsync(Items);
        Assert.Equal(($"{A} changed", false), (Loose(of.State), of.State.Doubted));

        // The folder over it renamed there, it is by its new name what the disk says of that.
        of.Rig.Pend(StandInChange.Rename("$/Shop/src", "$/Shop/source"));
        await of.AsksAsync(Items);
        Assert.Empty(Loose(of.State));
    }

    [Fact]
    public async Task The_last_answer_outlasts_a_server_that_fails_and_the_next_start_begins_with_it()
    {
        await using Reader of = await Reader.OfAsync(Put(A), Put(B));
        of.Rig.Pend(StandInChange.Put(A, "edited"));
        await of.AsksAsync(Items);
        WorkspaceState last = of.State;

        of.Rig.Server.Away = true;
        Assert.Equal(TfvcFailureKind.Lost, (await Assert.ThrowsAsync<TfvcFailure>(() => of.View.ReadAsync(of.Server, anew: true, Cancel))).Kind);
        Assert.Same(last, of.State);
        WorkspaceView next = of.Next();
        Assert.Empty(await of.Rig.RequestsAsync(() => next.BeginAsync(Cancel)));
        Assert.Equal((Pending(last), last.Reading.ReadAt, true), (Pending(next.State!), next.State!.Reading.ReadAt, next.State.Reading.ItemsKept));
        Assert.Equal(last.Reading.Items.Count, next.State.Reading.Items.Count);
        of.Rig.Server.Away = false;

        // An answer that leaves something out is none.
        of.Rig.Server.FaultOnce("QueryPendingSets", "IdentityNotFoundException", "Nobody of that name.");
        Assert.Equal(TfvcFailureKind.Fault, (await Assert.ThrowsAsync<TfvcFailure>(() => of.View.ReadAsync(of.Server, anew: false, Cancel))).Kind);
        Assert.Same(last, of.State);

        WorkspaceView gone = new(new WorkspaceName("GONE", of.Rig.Workspace.Owner), of.Rig.Folder, of.Server.InstanceId, of.Kept, TimeProvider.System);
        Assert.True((await Assert.ThrowsAsync<TfvcFailure>(() => gone.ReadAsync(of.Server, anew: false, Cancel))).NoWorkspace, "A workspace its server has not is not told as that");
        next.Forget();
        Assert.False(await of.Next().BeginAsync(Cancel), "A workspace forgotten was begun with what was kept of it");

        // Of a local workspace nothing is asked but what it is, and what was kept of it as a server's is no more.
        of.Rig.Pend(StandInChange.Put(B, "edited"));
        await of.View.ReadAsync(of.Server, anew: false, Cancel);
        Assert.True(await of.Next().BeginAsync(Cancel), "A workspace read is not kept for the next start");
        of.Rig.Change(workspace => workspace.IsLocal = true);
        await of.AsksAsync("QueryWorkspace");
        Assert.True(of.State.Reading.Local, "A local workspace was read as the server's");
        Assert.False(await of.Next().BeginAsync(Cancel), "A workspace turned local was begun with what was pending in it before");
    }

    /// <summary>Each file's stored text, what the server is asked for it the first time, and that it is not asked again.</summary>
    [Fact]
    public async Task A_files_stored_text_is_taken_from_this_computer_and_from_the_server_once()
    {
        await using Reader of = await Reader.OfAsync(Put(A), Put(B), Put(C), Put("$/Shop/d.cs"), Put("$/Shop/e.cs"), Put("$/Shop/f.cs"), Put("$/Shop/same.cs"));
        of.Rig.Pend(StandInChange.Put(B, "edited"), StandInChange.Put("$/Shop/new.cs", "new"), StandInChange.Rename("$/Shop/d.cs", "$/Shop/moved.cs"),
            StandInChange.Branch("$/Shop/e.cs", "$/Shop/branched.cs", "of its own"u8.ToArray()), StandInChange.Put("$/Shop/same.cs", "$/Shop/same.cs"));
        of.Write(C, "by hand");
        await of.AsksAsync(Items);

        await Cases.EachAsync<(string Item, string? Text, string[] Asked)>(
        [
            (A, A, []),
            ("$/Shop/new.cs", null, []),
            ("$/Shop/moved.cs", "$/Shop/d.cs", []),
            ("$/Shop/same.cs", "$/Shop/same.cs", []),
            (B, B, ["QueryPendingSets", "download"]),
            (C, C, ["QueryWorkspaceItems", "download"]),
            ("$/Shop/branched.cs", "$/Shop/e.cs", ["QueryPendingSets", "download"]),
        ], async row =>
        {
            Assert.Equal(row.Asked, await of.RequestsAsync(async () => Assert.Equal(row.Text, await of.TextAsync(row.Item))));
            Assert.Empty(await of.RequestsAsync(async () => Assert.Equal(row.Text, await of.TextAsync(row.Item))));
        }, row => row.Item);

        // Offline, what is here is still given, and what is not is not said to be new.
        of.Write("$/Shop/f.cs", "by hand");
        of.Rig.Server.Away = true;
        IReadOnlyDictionary<string, Task<Stream?>> opened = of.Open(A, "$/Shop/f.cs");
        Assert.Equal(A, await ReadAsync(opened[A]));
        await Assert.ThrowsAsync<TfvcFailure>(() => opened["$/Shop/f.cs"]);
        of.Rig.Server.Away = false;

        // Asked for by several at once, it is brought once; and changed at the server since, it is not what was asked for.
        int before = of.Contents.Downloads;
        string?[] together = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => of.TextAsync("$/Shop/f.cs")));
        Assert.All(together, text => Assert.Equal("$/Shop/f.cs", text));
        Assert.Equal(1, of.Contents.Downloads - before);
        of.Rig.Server.DestroyContent("$/Shop/d.cs");
        of.Write("$/Shop/moved.cs", "by hand");
        Assert.Equal(TfvcFailureKind.Destroyed, (await Assert.ThrowsAsync<TfvcFailure>(() => of.TextAsync("$/Shop/moved.cs"))).Kind);
    }

    /// <summary>A server that no longer has a pending change it told of: what was asked for is another now.</summary>
    [Fact]
    public async Task A_stored_text_the_server_says_otherwise_of_is_refused_and_not_taken_for_none()
    {
        await using Reader of = await Reader.OfAsync(Put(A));
        of.Rig.Pend(StandInChange.Put(A, "edited"));
        await of.AsksAsync(Items);
        WorkspaceState told = of.State;
        of.Rig.Server.AnswerOnce("QueryPendingSets", 200, of.Rig.Server.AskedOf("QueryPendingSets")[^1].Answer!.Body.Length > 0 ? Emptied(of.Rig) : "", "application/soap+xml; charset=utf-8");
        Assert.Equal(TfvcFailureKind.Outdated, (await Assert.ThrowsAsync<TfvcFailure>(() => of.TextAsync(A))).Kind);
        Assert.Same(told, of.State);

        static string Emptied(TfvcRig rig)
        {
            string answered = System.Text.Encoding.UTF8.GetString(rig.Server.AskedOf("QueryPendingSets")[^1].Answer!.Body);
            int from = answered.IndexOf("<PendingChange ", StringComparison.Ordinal);
            int to = answered.LastIndexOf("</PendingChanges>", StringComparison.Ordinal);
            return answered[..from] + answered[to..];
        }
    }

    [Fact]
    public async Task A_files_history_is_told_by_the_page_through_its_renames_and_each_version_opens()
    {
        await using Reader of = await Reader.OfAsync(Put(A), Put(B), Put("$/Shop/lib/deep/d.cs"));
        int first = of.Rig.Server.Latest;
        int second = of.Rig.Server.Commit("Changes it", StandInChange.Put(A, "second"));
        int third = of.Rig.Server.Commit("Moves it", StandInChange.Rename(A, C));
        int fourth = of.Rig.Server.Commit("Another", StandInChange.Put(B, "another"));
        await of.AsksAsync(Items);

        // Held at its first version, it has another name in the newest.
        IReadOnlyList<ItemChangeset> all = await of.HistoryAsync(A, null, ItemHistory.Page);
        Assert.Equal([first], all.Select(made => made.Number));
        of.Rig.Change(workspace => workspace.Get());
        await of.View.ReadAsync(of.Server, anew: true, Cancel);
        all = await of.HistoryAsync(C, null, ItemHistory.Page);
        Assert.Equal([(third, C), (second, A), (first, A)], all.Select(made => (made.Number, made.Item!)));
        Assert.Equal(("Changes it", true), (all[1].Comment, all[1].Leaves));
        Assert.Equal([(second, A)], (await of.HistoryAsync(C, third, 1)).Select(made => (made.Number, made.Item!)));
        Assert.Equal([fourth, third, second, first], (await of.HistoryAsync("$/Shop", null, ItemHistory.Page, folder: true)).Select(made => made.Number));

        Assert.Equal("second", await ReadAsync(ItemHistory.OpenAsync(of.Server, of.Contents, A, second, Cancel)));
        Assert.Null(await ItemHistory.OpenAsync(of.Server, of.Contents, C, first, Cancel));

        // One renamed here has the history it had, and one new here none, which nothing is asked for.
        of.Rig.Pend(StandInChange.Rename(B, "$/Shop/src/z.cs"), StandInChange.Put("$/Shop/new.cs", "new"));
        await of.View.ReadAsync(of.Server, anew: false, Cancel);
        Assert.Equal([fourth, first], (await of.HistoryAsync("$/Shop/src/z.cs", null, ItemHistory.Page)).Select(made => made.Number));
        Assert.Empty(await of.Rig.RequestsAsync(async () => Assert.Empty(await of.HistoryAsync("$/Shop/new.cs", null, ItemHistory.Page))));

        // So has what is in a folder renamed here, and what the server has by another name by now, read on too.
        of.Rig.Pend(StandInChange.Rename("$/Shop/lib", "$/Shop/library"));
        await of.View.ReadAsync(of.Server, anew: false, Cancel);
        Assert.Equal([third, second, first], (await of.HistoryAsync("$/Shop/library/c.cs", null, ItemHistory.Page)).Select(made => made.Number));
        Assert.Equal([first], (await of.HistoryAsync("$/Shop/library/deep", null, ItemHistory.Page, folder: true)).Select(made => made.Number));
        of.Rig.Server.Commit("Moves it on", StandInChange.Rename(C, "$/Shop/c.cs"));
        Assert.Equal([third], (await of.HistoryAsync("$/Shop/library/c.cs", null, 1)).Select(made => made.Number));
        Assert.Equal([second, first], (await of.HistoryAsync("$/Shop/library/c.cs", third, ItemHistory.Page)).Select(made => made.Number));
    }

    /// <summary>A file whose text is its own path.</summary>
    private static StandInChange Put(string path) => StandInChange.Put(path, path);

    private static string Pending(WorkspaceState state) => Listed(state.Reading.Pending.Select(change =>
        $"{change.Item} {new[] { ChangeKinds.Add, ChangeKinds.Delete, ChangeKinds.Rename, ChangeKinds.Edit }.First(kind => change.Change.HasFlag(kind))}"));

    private static string Loose(WorkspaceState state) => Listed(state.Loose.Select(item => $"{item.Held.Path} {(item.Missing ? "missing" : "changed")}"));

    private static string Listed(IEnumerable<string> items) => string.Join(", ", items.Order(StringComparer.Ordinal));

    private static async Task<string?> ReadAsync(Task<Stream?> opening)
    {
        await using Stream? content = await opening;
        if (content is null)
        {
            return null;
        }
        using StreamReader reader = new(content);
        return await reader.ReadToEndAsync(Cancel);
    }

    /// <summary>A rig's workspace followed as a folder opened in it is.</summary>
    private sealed class Reader : IAsyncDisposable
    {
        private readonly TfvcConnection connection;
        private readonly string cache = TestFolders.Create("tfvc-cache-");

        private Reader(TfvcRig rig, TfvcConnection connection, TfvcServer server)
        {
            (Rig, this.connection, Server) = (rig, connection, server);
            Kept = new KeptReadings(Path.Combine(cache, "workspaces"));
            Contents = new TfvcContents(Path.Combine(cache, "contents"));
            View = Next();
        }

        public TfvcRig Rig { get; }

        public TfvcServer Server { get; }

        public KeptReadings Kept { get; }

        public TfvcContents Contents { get; }

        public WorkspaceView View { get; }

        public WorkspaceState State => View.State!;

        public static async Task<Reader> OfAsync(params StandInChange[] files)
        {
            TfvcRig rig = new(files);
            TfvcConnection connection = TfvcRigTests.Connection(rig);
            return new Reader(rig, connection, await TfvcServer.ConnectAsync(connection, Cancel));
        }

        /// <summary>The workspace as another start of Passenger's follows it.</summary>
        public WorkspaceView Next() => new(new WorkspaceName(Rig.Workspace.Name, Rig.Workspace.Owner), Rig.Folder, Server.InstanceId, Kept, TimeProvider.System);

        /// <summary>Reads the workspace as its server has it now, which takes these requests.</summary>
        public async Task AsksAsync(params string[] operations) =>
            Assert.Equal(operations, await Rig.RequestsAsync(() => View.ReadAsync(Server, anew: false, Cancel)));

        /// <summary>What is asked, a file's content told by its method alone.</summary>
        public async Task<string[]> RequestsAsync(Func<Task> act) => [.. (await Rig.RequestsAsync(act)).Select(operation => operation.StartsWith("Query", StringComparison.Ordinal) ? operation : "download")];

        /// <summary>Writes a file as someone who took its mark off does.</summary>
        public void Write(string item, string text)
        {
            string file = Rig.PathOf(item);
            File.SetAttributes(file, FileAttributes.Normal);
            File.WriteAllText(file, text);
        }

        /// <summary>Deletes a file, which Windows does only once its read-only mark is off.</summary>
        public void Delete(string item)
        {
            string file = Rig.PathOf(item);
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        public IReadOnlyDictionary<string, Task<Stream?>> Open(params string[] items) => new BaseContents(State.Reading, Contents).Open(() => Task.FromResult(Server), Server.InstanceId, items, Cancel);

        public Task<string?> TextAsync(string item) => ReadAsync(Open(item)[item]);

        public Task<IReadOnlyList<ItemChangeset>> HistoryAsync(string item, int? before, int most, bool folder = false) =>
            ItemHistory.ReadAsync(Server, State.Reading, item, folder, before, most, Cancel);

        public async ValueTask DisposeAsync()
        {
            connection.Dispose();
            await Rig.DisposeAsync();
            TestFolders.Delete(cache);
        }
    }
}

using Avalonia.Headless.XUnit;
using Passenger.App;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>The rig of the tests of a TFVC workspace, <see cref="TfvcRig"/>: what Passenger finds of it on this computer, what
/// stands in its folder, and what it says was asked.</summary>
[Collection(Beside.Name)]
public sealed class TfvcRigTests
{
    internal static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rigs_workspace_is_written_down_on_this_computer_while_it_lasts()
    {
        await using TfvcRig lasting = new();
        TfvcRig rig = new(StandInChange.Put("$/Shop/src/a.cs", "one"));
        string file = rig.PathOf("$/Shop/src/a.cs");
        IReadOnlyList<KnownWorkspace> known = KnownWorkspaces.Read();
        KnownWorkspace found = Assert.Single(known, one => one.Collection == rig.Server.Collection);
        Assert.Equal((rig.Server.InstanceId, new WorkspaceName(rig.Workspace.Name, rig.Workspace.Owner), TfvcServer.Computer, false), (found.Id, found.Name, found.Computer, found.Local));
        Assert.Equal([rig.Folder], found.Folders);
        Assert.Same(found, KnownWorkspaces.Holding(known, file));
        Assert.Contains(known, one => one.Collection == lasting.Server.Collection);

        await rig.DisposeAsync();
        known = KnownWorkspaces.Read();
        Assert.DoesNotContain(known, one => one.Collection == rig.Server.Collection);
        Assert.Contains(known, one => one.Collection == lasting.Server.Collection);
        Assert.False(File.Exists(file) || Directory.Exists(rig.Folder), "The folder of a rig disposed is still there");
    }

    /// <summary>The folder after each change at the server: every file with what it holds, one read-only marked so.</summary>
    [Fact]
    public async Task A_file_stands_read_only_until_a_change_of_its_content_is_pended()
    {
        await using TfvcRig rig = new(StandInChange.Put("$/Shop/src/a.cs", "a"), StandInChange.Put("$/Shop/src/b.cs", "b"), StandInChange.Put("$/Shop/old/c.cs", "c"), StandInChange.Put("$/Shop/d.cs", "d"));
        Assert.Equal(["d.cs: d, read-only", "old/c.cs: c, read-only", "src/a.cs: a, read-only", "src/b.cs: b, read-only"], Standing(rig));

        File.WriteAllText(Path.Combine(rig.Folder, "own.txt"), "own");
        rig.Pend(StandInChange.Put("$/Shop/src/a.cs", "edited"), StandInChange.Put("$/Shop/src/new.cs", "new"), StandInChange.Delete("$/Shop/old"), StandInChange.Rename("$/Shop/src/b.cs", "$/Shop/lib/b.cs"),
            StandInChange.Branch("$/Shop/d.cs", "$/Shop/e.cs"));
        rig.Change(workspace => workspace.Lock("$/Shop/d.cs", "Checkin"));
        Assert.Equal(["d.cs: d, read-only", "e.cs: d, read-only", "lib/b.cs: b, read-only", "own.txt: own", "src/a.cs: edited", "src/new.cs: new"], Standing(rig));
        Assert.False(Directory.Exists(rig.PathOf("$/Shop/old")), "A folder pending its deletion still stands");

        // What another person checks in comes with a Get alone, and what the test wrote itself stays.
        File.WriteAllText(rig.PathOf("$/Shop/src/a.cs"), "by hand");
        rig.Server.Commit("theirs", StandInChange.Put("$/Shop/f.cs", "f"));
        Assert.False(File.Exists(rig.PathOf("$/Shop/f.cs")), "A file checked in elsewhere came without a Get");
        rig.Change(workspace => workspace.Get("$/Shop/f.cs"));
        Assert.Equal(["d.cs: d, read-only", "e.cs: d, read-only", "f.cs: f, read-only", "lib/b.cs: b, read-only", "own.txt: own", "src/a.cs: by hand", "src/new.cs: new"], Standing(rig));

        // A local workspace has nothing read-only, and is written down as one.
        rig.Change(workspace => workspace.IsLocal = true);
        Assert.Equal(["d.cs: d", "e.cs: d", "f.cs: f", "lib/b.cs: b", "own.txt: own", "src/a.cs: by hand", "src/new.cs: new"], Standing(rig));
        Assert.True(Assert.Single(KnownWorkspaces.Read(), one => one.Collection == rig.Server.Collection).Local, "A workspace made a local one is written down as the server's still");

        static string[] Standing(TfvcRig rig) => [.. Directory.EnumerateFiles(rig.Folder, "*", SearchOption.AllDirectories)
            .Select(file => $"{PathNames.Route(file, rig.Folder)}: {File.ReadAllText(file)}{((File.GetAttributes(file) & FileAttributes.ReadOnly) == 0 ? "" : ", read-only")}").Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task What_is_asked_during_an_act_is_told_by_its_operations()
    {
        await using TfvcRig rig = new(StandInChange.Put("$/Shop/a.cs", "a"));
        using TfvcConnection connection = Connection(rig);
        TfvcServer server = await TfvcServer.ConnectAsync(connection, Cancel);
        rig.Pend(StandInChange.Put("$/Shop/a.cs", "edited"));

        Assert.Equal(["QueryPendingSets", "QueryPendingSets"], await rig.RequestsAsync(async () =>
        {
            Assert.Equal(["$/Shop/a.cs"], await PendingAsync(rig, server));
            await PendingAsync(rig, server);
        }));
        Assert.Empty(await rig.RequestsAsync(() => Task.CompletedTask));
        rig.Server.Away = true;
        Assert.NotEmpty(await rig.RequestsAsync(() => Assert.ThrowsAsync<TfvcFailure>(() => PendingAsync(rig, server))));
        rig.Server.Away = false;
        Assert.Single(await PendingAsync(rig, server));
    }

    internal static TfvcConnection Connection(TfvcRig rig) =>
        new(rig.Server.Collection, TfvcCredentials.Token("not-a-real-token", DateTimeOffset.UnixEpoch), new TfvcSignIns(null), () => true, overHttp: true);

    /// <summary>The server paths Passenger's client is told are pending.</summary>
    internal static async Task<List<string>> PendingAsync(TfvcRig rig, TfvcServer server)
    {
        List<string> pending = [];
        WorkspaceName mine = new(rig.Workspace.Name, rig.Workspace.Owner);
        await server.PendingAsync(mine, mine, [new ItemSpec("$/", RecursionType.Full)], downloads: false, (_, change) =>
        {
            pending.Add(change.ServerItem);
            return ValueTask.CompletedTask;
        }, Cancel);
        return pending;
    }
}

/// <summary><see cref="TfvcRig"/> under a window, whose thread it counts and ends on.</summary>
public sealed class TfvcRigInAWindowTests
{
    [AvaloniaFact]
    public void What_is_asked_while_a_window_works_is_counted_and_the_rig_ends_on_its_thread()
    {
        TfvcRig rig = new(StandInChange.Put("$/Shop/a.cs", "a"));
        using (rig)
        {
            MainWindow window = Ui.OpenFolder(rig.Folder, languageServer: false);
            using (TfvcConnection connection = TfvcRigTests.Connection(rig))
            {
                TfvcServer server = Ui.Await(Waiting.Apart(() => TfvcServer.ConnectAsync(connection, TfvcRigTests.Cancel)), "the client to sign in");
                Assert.Single(rig.Requests(() => Ui.Await(Waiting.Apart(() => TfvcRigTests.PendingAsync(rig, server)), "the pending changes")), "QueryPendingSets");
            }
            window.Close();
        }
        Assert.DoesNotContain(KnownWorkspaces.Read(), one => one.Collection == rig.Server.Collection);
    }
}

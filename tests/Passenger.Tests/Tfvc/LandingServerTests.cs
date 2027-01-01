using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>A workspace brought from any version to any other by Passenger's own engine, against a server of its own
/// (<see cref="StandInTfvc"/>): the files are then what the server takes them for, whatever it was asked in between.</summary>
[Collection(Beside.Name)]
public sealed class LandingServerTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static StandInChange Rename(string from, string to) => StandInChange.Rename("$/Shop/" + from, "$/Shop/" + to);

    private static StandInChange Delete(string path) => StandInChange.Delete("$/Shop/" + path);

    /// <summary>Each from what was there and back again.</summary>
    [Fact]
    public Task Any_change_checked_in_is_brought_and_taken_back() => Cases.EachAsync<(string Named, StandInChange[] Changes)>(
    [
        ("a file changed", [Put("a", "a2")]),
        ("a file added", [Put("n/m/c", "c")]),
        ("a file deleted", [Delete("a")]),
        ("a file renamed", [Rename("a", "z/a")]),
        ("a file renamed and changed", [Rename("a", "z/a"), Put("z/a", "a2")]),
        ("two that swap", [Rename("a", "t"), Rename("b", "a"), Rename("t", "b")]),
        ("a chain", [Rename("b", "c"), Rename("a", "b")]),
        ("one deleted and another in its place", [Delete("a"), Put("a", "new")]),
        ("a folder renamed", [Rename("d", "e")]),
        ("a folder deleted", [Delete("d")]),
        ("a folder that becomes a file", [Delete("d"), Put("d", "file")]),
        ("a file that becomes a folder", [Delete("a"), Put("a/b/c", "below")]),
        ("a file moved below its own name", [Rename("a", "t"), Rename("t", "a/a")]),
        ("a file spelled otherwise", [Rename("a", "A")]),
        ("a file spelled otherwise and changed", [Rename("a", "A"), Put("A", "a2")]),
        ("a folder spelled otherwise", [Rename("d", "D")]),
        ("a folder spelled otherwise and one of its files changed", [Rename("d", "D"), Put("D/x", "x2")]),
        ("folders that go, one for a file of the other", [Rename("a", "t"), Rename("d/x", "a/s/x"), Delete("d")]),
    ], async one =>
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"), Put("d/x", "x1"), Put("d/s/y", "y1"));
        int before = rig.Server.Latest;
        int after = rig.Server.Commit(one.Named, one.Changes);
        await rig.LandAsync(after);
        await rig.LandAsync(before);
        await rig.LandAsync(after);
        Assert.Empty(rig.Kept);
    });

    [Fact]
    public async Task Any_version_is_reached_from_any_other()
    {
        Random random = new(4711);
        await using LandingRig rig = new(Put("a", "0"), Put("b", "1"), Put("c/d", "2"));
        List<int> versions = [rig.Server.Latest];
        for (int commit = 0; commit < 12; commit++)
        {
            HashSet<string> files = [.. rig.Server.Items().Where(path => path.Length > TfvcRig.Project.Length && rig.Server.Content(path) is not null).Select(path => path[(TfvcRig.Project.Length + 1)..])];
            List<StandInChange> changes = [];
            for (int change = random.Next(1, 5); change > 0 && files.Count > 1; change--)
            {
                string file = files.ElementAt(random.Next(files.Count));
                string name = string.Join('/', Enumerable.Range(0, random.Next(1, 4)).Select(_ => "abcd"[random.Next(4)]));
                bool isFree = !files.Any(other => PathNames.Same(other, name) || other.StartsWith(name + "/", StringComparison.Ordinal) || name.StartsWith(other + "/", StringComparison.Ordinal));
                switch (random.Next(4))
                {
                    case 0:
                        changes.Add(Put(file, $"{commit} {change}"));
                        break;
                    case 1:
                        changes.Add(Delete(file));
                        files.Remove(file);
                        break;
                    case 2 when isFree && !rig.Server.Items().Contains("$/Shop/" + name):
                        changes.Add(Rename(file, name));
                        files.Remove(file);
                        files.Add(name);
                        break;
                    case 3 when isFree && !rig.Server.Items().Contains("$/Shop/" + name):
                        changes.Add(Put(name, $"{commit} {change} new"));
                        files.Add(name);
                        break;
                }
            }
            if (changes.Count > 0)
            {
                versions.Add(rig.Server.Commit($"{commit}", [.. changes]));
            }
        }
        for (int get = 0; get < 30; get++)
        {
            await rig.LandAsync(versions[random.Next(versions.Count)]);
        }
        Assert.Empty(rig.Kept);
    }

    /// <summary>What is there that the operation may not take away, and what is then left for which reason; all else is landed.</summary>
    [Fact]
    public Task What_is_not_the_servers_stays_and_all_else_is_landed() => Cases.EachAsync<(string Named, Action<LandingRig> Before, LandingSeams? Seams, string[] Left, string? Stays)>(
    [
        ("an edited file", rig => LandingRig.Write(rig.PathOf("$/Shop/a"), "mine"), null, ["a EditedHere"], "a"),
        ("a file with unsaved changes", _ => { }, new() { InHand = files => ValueTask.FromResult<IReadOnlySet<string>>(files.Where(file => Path.GetFileName(file) == "a").ToHashSet()) }, ["a InHand"], null),
        ("a folder in a file's place", rig =>
        {
            File.SetAttributes(rig.PathOf("$/Shop/a"), FileAttributes.Normal);
            File.Delete(rig.PathOf("$/Shop/a"));
            Directory.CreateDirectory(rig.PathOf("$/Shop/a"));
            LandingRig.Write(rig.PathOf("$/Shop/a/b"), "mine");
        }, null, ["a InTheWay"], "a/b"),
        ("a file where one is added", rig =>
        {
            Directory.CreateDirectory(rig.PathOf("$/Shop/n"));
            LandingRig.Write(rig.PathOf("$/Shop/n/new"), "mine");
        }, null, ["n/new InTheWay"], "n/new"),
        ("a file no server knows in a folder deleted", rig => LandingRig.Write(rig.PathOf("$/Shop/d/o"), "mine"), null, [], "d/o"),
        ("an edited file in a folder deleted", rig => LandingRig.Write(rig.PathOf("$/Shop/d/x"), "mine"), null, ["d InTheWay", "d/x EditedHere"], "d/x"),
        ("an edited file in a folder renamed", rig => LandingRig.Write(rig.PathOf("$/Shop/r/y"), "mine"), null, ["r InTheWay", "r/y EditedHere"], "r/y"),
        ("a file that comes damaged", rig => rig.Server.AnswerOnce("Download", 200, [1, 2, 3], "application/octet-stream"), null, ["a Damaged"], null),
        ("a file that was deleted here", rig =>
        {
            File.SetAttributes(rig.PathOf("$/Shop/a"), FileAttributes.Normal);
            File.Delete(rig.PathOf("$/Shop/a"));
        }, null, [], null),
        .. OperatingSystem.IsWindows() ? (ReadOnlySpan<(string, Action<LandingRig>, LandingSeams?, string[], string?)>)[] :
        [("a link", rig =>
        {
            File.Move(rig.PathOf("$/Shop/a"), rig.PathOf("$/Shop/own"));
            File.CreateSymbolicLink(rig.PathOf("$/Shop/a"), rig.PathOf("$/Shop/own"));
        }, null, ["a IsLink"], null)],
    ], async one =>
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"), Put("d/x", "x1"), Put("r/y", "y1"), Put("r/z", "z1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"), Delete("d"), Put("n/new", "n"), Rename("r", "q"));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(one.Seams, server);
        operations.MostFiles = 1;
        LandingReport report = await rig.GetAsync(operations, server, planned: () => one.Before(rig), plannedAgain: true);
        Assert.Null(report.Ended);
        Assert.Equal(one.Left, report.Left.Select(left => $"{PathNames.Relative((left.Landing.From ?? left.Landing.To)!.Local, rig.Folder)!.Replace('\\', '/')} {left.Why}").Order(StringComparer.Ordinal));
        Assert.Equal("b2", File.ReadAllText(rig.PathOf("$/Shop/b")));
        Assert.Equal("z1", File.ReadAllText(rig.PathOf("$/Shop/q/z")));
        if (one.Stays is { } stays)
        {
            Assert.Equal("mine", File.ReadAllText(rig.PathOf("$/Shop/" + stays)));
        }
        rig.CheckSettled();
        Assert.Empty(rig.Kept);

        // What was left is brought once nothing is in its way.
        foreach (string file in new DirectoryInfo(rig.Folder).EnumerateFiles("*", SearchOption.AllDirectories).Where(file => file.LinkTarget is not null || File.ReadAllText(file.FullName) is "mine" or "a1").Select(file => file.FullName).ToArray())
        {
            new FileInfo(file) { IsReadOnly = false }.Delete();
        }
        if (Directory.Exists(rig.PathOf("$/Shop/a")))
        {
            Directory.Delete(rig.PathOf("$/Shop/a"));
        }
        LandingReport again = await rig.GetAsync(await rig.OpenAsync(server: server), server);
        Assert.Empty(again.Left);
        Assert.Equal(["a", "b", "n/new", "q/y", "q/z"], rig.Workspace.Standing.Where(held => held.Bytes is not null).Select(held => PathNames.Relative(held.Path, rig.Folder)!.Replace('\\', '/')).Order(StringComparer.Ordinal));
        Assert.True(!Directory.Exists(rig.PathOf("$/Shop/r")), "A renamed folder's old one stays empty once its last file moved");
    });

    /// <summary>A change whose answer never came may have been made: what the server has is asked before it is told again. A
    /// question is only asked again, unless some of its answer was taken in.</summary>
    [Fact]
    public Task An_answer_that_never_came_is_settled_by_the_next_operation() => Cases.EachAsync<(string Named, string Operation, StandInDrop When, bool Up)>(
    [
        .. new[] { StandInDrop.Before, StandInDrop.After, StandInDrop.Partway }.SelectMany(when => new[] { ("up", "UpdateLocalVersion", when, true), ("down", "UpdateLocalVersion", when, false), ("down", "QueryWorkspaceItems", when, false), ("down", "QueryPendingSets", when, false) })
            .Select(one => ($"{one.Item1} {one.Item2} {one.when}", one.Item2, one.when, one.Item4)),
    ], async one =>
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"), Put("d/x", "x1"));
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("All", Put("a", "a2"), Rename("b", "c"), Delete("d"));
        if (!one.Up)
        {
            await rig.LandAsync(after);
        }
        int version = one.Up ? after : before;
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        LandingReport report = await rig.GetAsync(operations, server, version, planned: () => rig.Server.Drop(one.Operation, one.When));
        Assert.Equal(one.Operation == "UpdateLocalVersion" || one.When == StandInDrop.Partway, report.Ended is TfvcFailure);
        await (await operations.BeginAsync(Cancel)).DisposeAsync();
        rig.CheckFiles();
        await rig.LandAsync(version);
    });

    /// <summary>The server takes all it is told at once or nothing: a refusal holds up only what it is of.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_the_server_refuses_to_hear_of_holds_up_nothing_else(bool up)
    {
        await using LandingRig rig = new([.. Enumerable.Range(0, 8).Select(file => Put($"f{file}", "1"))]);
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("All", [.. Enumerable.Range(0, 8).Select(file => Put($"f{file}", "2"))]);
        if (!up)
        {
            await rig.LandAsync(after);
        }
        int version = up ? after : before;
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server, version, planned: () => rig.Server.FaultOnce("UpdateLocalVersion", "SomeException", "no"));
        Assert.Null(report.Ended);
        Assert.Equal(up ? [] : Enumerable.Repeat(LeftWhy.ServerRefused, 8), report.Left.Select(left => left.Why));
        rig.CheckFiles();
        await rig.LandAsync(version);
    }

    /// <summary>Visual Studio has a file checked out, or renamed, that this was to take back to an older version, before the
    /// server is asked of it, between that and its being told, or after.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Staging), false)]
    [InlineData(nameof(LandingPhase.Staging), true)]
    [InlineData(nameof(LandingPhase.Lowering), false)]
    [InlineData(nameof(LandingPhase.Lowering), true)]
    [InlineData("between", false)]
    [InlineData("between", true)]
    public async Task What_another_client_has_checked_out_keeps_its_version_and_its_text(string when, bool isRenamed)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"));
        await rig.LandAsync(after);
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        void Pends() => rig.Workspace.Pend(isRenamed ? Rename("a", "z") : Put("a", "the other's"));
        operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            if (run.Phase.ToString() == when)
            {
                Pends();
            }
            if (when != "between" || run.Phase != LandingPhase.Lowering)
            {
                return await act();
            }
            using StandInHeldAnswer asked = rig.Server.Hold("UpdateLocalVersion");
            ValueTask<LandingAnswer> lowers = act();
            await asked.Reached;
            Pends();
            asked.Dispose();
            return await lowers;
        });
        LandingReport report = await rig.GetAsync(operations, server, before);
        Assert.Null(report.Ended);
        Assert.Equal(["a CheckedOut"], report.Left.Select(left => $"{Path.GetFileName(left.Landing.From!.Local)} {left.Why}"));
        Assert.Equal(("a2", "b1"), (File.ReadAllText(rig.PathOf("$/Shop/a")), File.ReadAllText(rig.PathOf("$/Shop/b"))));
        Assert.Equal([("$/Shop/a", after), ("$/Shop/b", before)], rig.Workspace.Held.Where(held => held.ServerPath != TfvcRig.Project).Select(held => (held.ServerPath, held.Version)));
        rig.CheckSettled();
    }

    /// <summary>The server took the files for gone, and then fails to answer what is asked next: it isn't left at that.</summary>
    [Fact]
    public async Task A_question_refused_after_the_server_was_told_leaves_it_to_the_next_operation()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int before = rig.Server.Latest;
        await rig.LandAsync(rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2")));
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, act) =>
        {
            if (run.Phase == LandingPhase.Lowering)
            {
                rig.Server.FaultOnce("QueryPendingSets", "SomeException", "no");
            }
            return act();
        });
        LandingReport report = await rig.GetAsync(operations, server, before);
        Assert.IsType<TfvcFailure>(report.Ended);
        Assert.Empty(report.Landed);
        operations.Through = hands => hands;
        await rig.SettleAsync(operations);
        Assert.Equal(["a2", "b2"], rig.Workspace.Standing.Where(held => held.Bytes is not null).Select(held => File.ReadAllText(held.Path)));
        rig.CheckFiles();
        await rig.LandAsync(before);
    }

    /// <summary>The server refuses one file's new version, each time it is told: the file is there and its version below it, so
    /// that the next Get brings it again, and this one says so.</summary>
    [Fact]
    public async Task What_the_server_never_heard_of_is_not_told_as_landed()
    {
        await using LandingRig rig = new(Put("a", "a1"));
        int before = rig.Server.Latest;
        rig.Server.Commit("All", Put("a", "a2"));
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server, planned: () =>
        {
            rig.Server.FaultOnce("UpdateLocalVersion", "SomeException", "no");
            rig.Server.FaultOnce("UpdateLocalVersion", "SomeException", "no");
        });
        Assert.Empty(report.Landed);
        Assert.Equal(LeftWhy.ServerRefused, Assert.Single(report.Left).Why);
        Assert.Equal((before, "a2"), (rig.Workspace.Held.Single(held => held.ServerPath == "$/Shop/a").Version, File.ReadAllText(rig.PathOf("$/Shop/a"))));
        rig.CheckSettled();
        await rig.LandAsync();
    }

    /// <summary>Checked in again as it was, so that only the version is told; but the file here isn't what its mark says.</summary>
    [Fact]
    public async Task A_marked_file_that_holds_something_else_is_named_and_not_told()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int before = rig.Server.Latest;
        rig.Server.Commit("All", Put("a", "a1"), Put("b", "b1"));
        string a = rig.PathOf("$/Shop/a");
        LandingRig.Write(a, "mine");
        File.SetAttributes(a, FileAttributes.ReadOnly);
        TfvcServer server = await rig.ConnectAsync();
        LandingReport report = await rig.GetAsync(await rig.OpenAsync(server: server), server);
        Assert.Equal((a, LeftWhy.EditedHere), (Assert.Single(report.Left).Landing.To!.Local, report.Left[0].Why));
        Assert.Equal(("mine", before), (File.ReadAllText(a), rig.Workspace.Held.Single(held => held.ServerPath == "$/Shop/a").Version));
        Assert.Equal(rig.PathOf("$/Shop/b"), Assert.Single(report.Landed).To!.Local);
        rig.CheckSettled();
    }

    /// <summary>A batch holds no more bytes than it is given: what comes after waits for the next, is brought by it, and isn't
    /// looked at before.</summary>
    [Fact]
    public async Task Many_files_of_many_bytes_are_landed_in_as_many_batches_as_it_takes()
    {
        const int files = 150;
        static StandInChange[] All(int version) => [.. Enumerable.Range(0, files).Select(file => Put($"d{file % 7}/f{file}", $"{file} {version} {new string('.', 1000)}"))];
        await using LandingRig rig = new(All(1));
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("All", All(2));
        foreach (int version in (int[])[after, before])
        {
            TfvcServer server = await rig.ConnectAsync();
            WorkspaceOperations operations = await rig.OpenAsync(server: server);
            operations.MostBytes = 20_000;
            List<string> looked = [];
            int batches = 0;
            operations.Through = hands => new LandingStopsTests.Hands(hands, (run, step, act) =>
            {
                LandingBatch batch = (LandingBatch)hands;
                batches += run.Phase == LandingPhase.Staging ? 1 : 0;
                if (step is { Verb: LandingVerb.Look, Name: LandingName.Place } && batch.IsLater(batch.Stage.Paths[step.Path].Unit))
                {
                    looked.Add(batch.Stage.Paths[step.Path].At);
                }
                return act();
            });
            LandingReport report = await rig.GetAsync(operations, server, version);
            Assert.Null(report.Ended);
            Assert.Empty(report.Left);
            Assert.Equal(files, report.Landed.Select(landing => landing.ItemId).Distinct().Count());
            Assert.Equal(files, report.Landed.Count);
            Assert.InRange(batches, 4, files);
            Assert.Empty(looked);
            rig.CheckAt(version);
        }
    }

    [Fact]
    public async Task What_is_cancelled_was_landed_whole_or_not_begun()
    {
        bool isOver = false;
        for (int stop = 0; !isOver; stop++)
        {
            await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"), Put("c", "c1"));
            int after = rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"), Delete("c"));
            TfvcServer server = await rig.ConnectAsync();
            WorkspaceOperations operations = await rig.OpenAsync(server: server);
            operations.MostFiles = 1;
            using CancellationTokenSource cancel = new();
            int step = 0;
            operations.Through = hands => new LandingStopsTests.Hands(hands, (_, _, act) =>
            {
                if (step++ == stop)
                {
                    cancel.Cancel();
                }
                return act();
            });
            LandingReport report = await rig.GetAsync(operations, server, after, cancel.Token);
            isOver = !cancel.IsCancellationRequested;
            Assert.True(report.Ended is OperationCanceledException || report.Landed.Count == 3, $"Cancelled at step {stop}, the report says neither that nor that all is done");
            rig.CheckFiles();
            await rig.LandAsync(after);
        }
    }

    /// <summary>A Get's own request and the workspace's reading are its caller's.</summary>
    [Fact]
    public async Task The_server_is_asked_once_a_batch_and_three_times_more_where_a_version_goes_down()
    {
        await using LandingRig rig = new([.. Enumerable.Range(0, 30).Select(file => Put($"f{file}", "1"))]);
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("All", [.. Enumerable.Range(0, 30).Select(file => Put($"f{file}", "2"))]);
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.MostFiles = 10;

        async Task<string[]> Asked(int version)
        {
            int asked = rig.Server.Asked.Count;
            Assert.Equal(30, (await rig.GetAsync(operations, server, version)).Landed.Count);
            return [.. rig.Server.AskedSince(asked).Select(one => one.Operation).Where(operation => operation is "UpdateLocalVersion" or "QueryWorkspaceItems" or "QueryPendingSets").Skip(1)];
        }
        Assert.Equal(["UpdateLocalVersion", "UpdateLocalVersion", "UpdateLocalVersion"], await Asked(after));
        Assert.Equal(Enumerable.Repeat<string[]>(["QueryWorkspaceItems", "UpdateLocalVersion", "QueryPendingSets", "UpdateLocalVersion"], 3).SelectMany(one => one), await Asked(before));
        rig.CheckAt(before);
    }
}

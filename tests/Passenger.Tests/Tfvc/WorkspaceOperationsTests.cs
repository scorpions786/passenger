using System.Collections;
using System.Globalization;
using System.Text;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>What several operations on one workspace are to each other, in one Passenger or more: one at a time, none going
/// on once it lost the workspace, a file the person checked out left alone, and what one left settled by whoever comes next,
/// a machine that lost its power or a drive that is away included.</summary>
[Collection(Beside.Name)]
public sealed class WorkspaceOperationsTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    /// <summary>Two versions of two files, the first here.</summary>
    private static async Task<(LandingRig Rig, TfvcServer Server, WorkspaceOperations Operations)> RigAsync()
    {
        LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        rig.Server.Commit("All", Put("a", "a2"), Put("b", "b2"));
        TfvcServer server = await rig.ConnectAsync();
        return (rig, server, await rig.OpenAsync(server: server));
    }

    /// <summary>A file as the server has it now.</summary>
    /// <param name="text">What that version holds; null where who reads it isn't told.</param>
    private static EditedPath Edited(LandingRig rig, string name, string? text = null)
    {
        StandInHeld held = rig.Workspace.Held.Single(held => held.ServerPath == "$/Shop/" + name);
        return new EditedPath(rig.PathOf(held.ServerPath), held.ServerPath, held.ItemId, held.Version, text is null ? null : LandingRig.HashOf(text));
    }

    /// <summary>A file stands as it did before a batch whose rename of it never reached the disk as the power went.</summary>
    private static void Undo(LandingRig rig, string batch, string at, string text)
    {
        LandingRig.Write(at, text);
        rig.Retell(stage => stage.Id != batch ? stage : stage with { Paths = [.. stage.Paths.Select(one => one.At == at ? one with { Had = DiskGround.StampOf(at), Born = FileIdentity.BornAt(at) } : one)] });
    }

    [Fact]
    public async Task An_operation_waits_for_the_one_that_has_the_workspace()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        WorkspaceOperations others = await rig.OpenAsync(server: server);
        WorkspaceOperation first = await operations.BeginAsync(Cancel);
        using CancellationTokenSource given = new();
        Task<WorkspaceOperation> second = others.BeginAsync(given.Token);
        Task<WorkspaceOperation> third = operations.BeginAsync(Cancel);
        given.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.False(third.IsCompleted, "Two operations have one workspace at once");
        await first.DisposeAsync();
        await (await third).DisposeAsync();
    }

    /// <summary>A program makes a file anew where an item was just moved from, before the server heard of the move: it is
    /// nobody's, whatever the workspace's last reading says.</summary>
    [Fact]
    public async Task A_file_made_where_an_item_left_is_not_that_item()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        rig.Server.Commit("Moved", StandInChange.Rename("$/Shop/a", "$/Shop/c"));
        EditedPath was = Edited(rig, "a");
        await rig.StopAtAsync(server, LandingPhase.Cleaning);
        LandingRig.Write(was.At, "another's");
        Assert.Empty(await operations.EditAsync([was], Cancel));
        Assert.Equal(rig.Server.Latest, Assert.Single(await operations.EditAsync([was with { At = rig.PathOf("$/Shop/c") }], Cancel)).Version);
        await rig.SettleAsync(operations);
        Assert.Equal(("another's", "a2"), (File.ReadAllText(was.At), File.ReadAllText(rig.PathOf("$/Shop/c"))));
        rig.CheckSettled();
    }

    /// <summary>The server is about to be told that a file no one knows the text of is gone, when the person checks it out.</summary>
    [Fact]
    public async Task A_file_checked_out_after_it_was_looked_at_stays_the_workspaces()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        EditedPath was = Edited(rig, "a");
        await rig.StopAtAsync(server, LandingPhase.Cleaning);
        LandingRig.Write(was.At, "another's");
        WorkspaceOperations others = await rig.OpenAsync(server: server);
        operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            if (run.Phase is LandingPhase.Telling or LandingPhase.Closing && (await others.HeldAsync()).All(held => held.Why != HeldWhy.CheckedOut))
            {
                Assert.Equal(rig.Server.Latest, Assert.Single(await others.EditAsync([was], Cancel)).Version);
            }
            return await act();
        });
        await rig.SettleAsync(operations);
        Assert.Contains(await operations.HeldAsync(), held => held.Why == HeldWhy.CheckedOut);
        Assert.Equal((rig.Server.Latest, "another's"), (Edited(rig, "a").Version, File.ReadAllText(was.At)));
        rig.CheckSettled();
    }

    /// <summary>The folder of journals cleared, by a person or a program that cleans up, while an operation goes on.</summary>
    [Theory]
    [InlineData("journal")]
    [InlineData("operation.lock")]
    public async Task An_operation_that_lost_the_workspace_writes_nothing_more(string lost)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() && lost == "operation.lock", "Windows lets nobody delete a lock file that is held");
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        await rig.SettleAsync(operations);
        await operations.EditAsync([Edited(rig, "b")], Cancel);
        LandingReport report = await rig.GetAsync(operations, server, planned: () =>
        {
            string gone = Path.Join(Path.GetDirectoryName(rig.Journal), lost);
            File.Delete(gone);
            if (lost == "operation.lock")
            {
                File.WriteAllBytes(gone, []);
            }
        });
        Assert.Equal(TfvcJournalFailureKind.Replaced, Assert.IsType<TfvcJournalFailure>(report.Ended).Kind);
        Assert.Empty(report.Landed);
        Assert.Equal("a1", File.ReadAllText(rig.PathOf("$/Shop/a")));
        await operations.FreeAsync([rig.PathOf("$/Shop/b")]);
        await rig.LandAsync();
    }

    [Fact]
    public async Task A_file_checked_out_is_left_until_it_is_let_go_of()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        EditedPath asked = Edited(rig, "a");
        Assert.Equal(asked, Assert.Single(await operations.EditAsync([asked], Cancel)));
        WorkspaceOperations others = await rig.OpenAsync(server: server);
        Assert.Equal(new HeldPath(asked.At, HeldWhy.CheckedOut, null), Assert.Single(await others.HeldAsync()));
        LandingReport report = await rig.GetAsync(others, server);
        Assert.Equal((asked.At, LeftWhy.CheckedOut), (Assert.Single(report.Left).Landing.To!.Local, report.Left[0].Why));
        Assert.Equal("a1", File.ReadAllText(asked.At));

        await others.FreeAsync([asked.At]);
        Assert.Empty(await operations.HeldAsync());
        await rig.LandAsync();
    }

    /// <summary>Checked out once all is planned, which no look at the disk shows.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 3)]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    public async Task A_file_checked_out_as_it_is_about_to_be_replaced_is_left(bool up, int phase)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        if (!up)
        {
            await rig.LandAsync();
        }
        int has = Edited(rig, "a").Version;
        WorkspaceOperations others = await rig.OpenAsync(server: server);
        operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            if ((int)run.Phase == phase)
            {
                // As the App has it that has not asked the server for a while.
                Assert.Equal(up && phase == 0 ? 0 : has, Assert.Single(await others.EditAsync([new EditedPath(rig.PathOf("$/Shop/a"), "$/Shop/a", 0, 0, null)], Cancel)).Version);
                LandingRig.Write(rig.PathOf("$/Shop/a"), "mine");
            }
            return await act();
        });
        LandingReport report = await rig.GetAsync(operations, server, up ? rig.Server.Latest : rig.Server.Latest - 1);
        Assert.Equal(LeftWhy.CheckedOut, Assert.Single(report.Left).Why);
        Assert.Equal(("mine", up ? "b2" : "b1"), (File.ReadAllText(rig.PathOf("$/Shop/a")), File.ReadAllText(rig.PathOf("$/Shop/b"))));
        rig.CheckSettled();
        Assert.Equal(has, Edited(rig, "a").Version);
    }

    /// <summary>The workspace's last reading has the version before, which the new text was not made from.</summary>
    [Fact]
    public async Task A_checkout_is_of_the_version_that_is_there_before_the_server_hears_of_it()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        EditedPath asked = Edited(rig, "a");
        await rig.StopAtAsync(server, LandingPhase.Cleaning);
        Assert.Equal([HeldWhy.Untold, HeldWhy.Untold], (await operations.HeldAsync()).Select(held => held.Why));
        int requests = rig.Server.Asked.Count;
        EditedPath edited = Assert.Single(await operations.EditAsync([asked], Cancel));
        Assert.Equal((asked.At, rig.Server.Latest), (edited.At, edited.Version));
        Assert.NotNull(edited.Hash);
        Assert.Equal(requests, rig.Server.Asked.Count);
        LandingRig.Write(asked.At, "mine");
        await rig.SettleAsync(operations);
        Assert.Equal("mine", File.ReadAllText(asked.At));
        Assert.Equal(edited.Version, rig.Workspace.Held.Single(held => held.ServerPath == "$/Shop/a").Version);
    }

    /// <summary>The person waits for the disk alone, never for a server.</summary>
    [Fact]
    public async Task A_checkout_settles_what_a_process_that_ended_was_replacing()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        EditedPath asked = Edited(rig, "a");
        await rig.StopAtAsync(server, LandingPhase.Placing);
        Assert.False(File.Exists(asked.At), "The process did not end as the file was away");
        Assert.Equal([HeldWhy.Landing, HeldWhy.Landing], (await operations.HeldAsync()).Select(held => held.Why));
        int requests = rig.Server.Asked.Count;
        EditedPath edited = Assert.Single(await operations.EditAsync([asked], Cancel));
        Assert.Equal(requests, rig.Server.Asked.Count);
        Assert.Equal("a" + (edited.Version == rig.Server.Latest ? 2 : 1).ToString(CultureInfo.InvariantCulture), File.ReadAllText(asked.At));
        await operations.FreeAsync([asked.At]);
        await rig.LandAsync();
    }

    /// <summary>A file that is checked out, which says when it is asked for.</summary>
    /// <param name="before">Is called as each look at the journal begins.</param>
    /// <param name="within">Is called as the journal is read.</param>
    private sealed class Asked(EditedPath file, Action before, Action within) : IReadOnlyList<EditedPath>
    {
        public int Count
        {
            get
            {
                before();
                return 1;
            }
        }

        public EditedPath this[int index] => file;

        public IEnumerator<EditedPath> GetEnumerator()
        {
            within();
            yield return file;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <param name="isOver">Whether the landing goes on to its end before the checkout looks again.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_waits_for_a_file_that_is_being_replaced(bool isOver)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        WorkspaceOperations others = await rig.OpenAsync(server: server);
        // Changed again by the time it is looked at: the landing wasn't over as the checkout was asked for, so its text is of it.
        others.Hashes = _ => LandingRig.HashOf("changed since");
        TaskCompletionSource looked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Asked asked = new(Edited(rig, "a"), () =>
        {
            if (isOver && looked.Task.IsCompleted)
            {
                // A count can't be awaited.
                Blocking.Until(ended.Task);
            }
        }, () => looked.TrySetResult());
        Task<IReadOnlyList<EditedPath>>? edits = null;
        bool isEarly = false;
        operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            if (run.Phase == LandingPhase.Clearing)
            {
                edits ??= others.EditAsync(asked, Cancel);
                await Task.WhenAny(looked.Task, edits);
            }
            isEarly |= run.Phase <= LandingPhase.Deciding && edits?.IsCompleted == true;
            if (!isOver && run.Phase > LandingPhase.Deciding)
            {
                // Answered before the landing is over: it waits for its disk alone.
                await edits!;
            }
            return await act();
        });
        LandingReport report = await rig.GetAsync(operations, server);
        ended.SetResult();
        Assert.Equal(2, report.Landed.Count);
        Assert.Equal(rig.Server.Latest, Assert.Single(await edits!).Version);
        Assert.False(isEarly, "A file was checked out as it was being replaced");
        rig.CheckFiles();
    }

    /// <summary>A disk may forget the last renames as its power goes, though the server was told and the journal closed. What
    /// the person put back themselves is no such file, though it holds the same.</summary>
    [Theory]
    [InlineData("taken back")]
    [InlineData("taken back, then edited")]
    [InlineData("never was")]
    [InlineData("never was, and another's own file stayed")]
    [InlineData("put back by the person")]
    [InlineData("put back by the person, and numbered as the one that went")]
    public async Task What_a_power_cut_took_back_is_landed_again(string what)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        bool isLittered = what.EndsWith("stayed", StringComparison.Ordinal);
        bool neverWas = what.StartsWith("never was", StringComparison.Ordinal);
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, step, act) => isLittered && step.Verb == LandingVerb.Delete && Path.GetFileName(((LandingBatch)hands).Stage.Paths[step.Path].At) == "b"
            ? ValueTask.FromResult(new LandingAnswer(LandingSaid.Held)) : act());
        Assert.Equal(2, (await rig.GetAsync(operations, server)).Landed.Count);
        JournalBatch done = rig.JournalOf().Batches.Last();
        Assert.Equal(isLittered, done.IsOpen);
        int path = done.Paths.Select(one => Path.GetFileName(one.At)).ToList().IndexOf("a");
        string at = rig.PathOf("$/Shop/a");
        string Own(LandingName name) => Path.Join(rig.Folder, DiskGround.NameOf(done.Id, path, name));
        bool isCopied = what.StartsWith("put back", StringComparison.Ordinal);
        if (neverWas || isCopied)
        {
            LandingRig.Write(at, "a1");
            // The very file that went, where no rename reached the disk, or a copy that a disk gave its number.
            DateTime? born = FileIdentity.BornAt(at);
            Assert.SkipWhen(born is null && what.EndsWith("went", StringComparison.Ordinal), "The disk keeps no moment a file was made");
            JournalPath Told(JournalPath one) => what == "put back by the person" ? one : one with { Had = DiskGround.StampOf(at), Born = isCopied ? born!.Value.AddMinutes(-1) : born };
            rig.Retell(stage => stage with { Paths = [.. stage.Paths.Select(one => one.At == at ? Told(one) : one)] });
        }
        else
        {
            File.Move(at, Own(LandingName.Staged));
            File.WriteAllText(Own(LandingName.Aside), "a1");
            if (what == "taken back, then edited")
            {
                File.WriteAllText(at, "mine");
            }
        }

        // One that can't note what it found leaves it to the next.
        WorkspaceOperations next = await rig.OpenAsync(server: server);
        if (what == "taken back" || neverWas)
        {
            next.Flushes = DiskFlushes.Real with { File = _ => throw new IOException("No room") };
            await Assert.ThrowsAsync<IOException>(() => rig.SettleAsync(next));
            next.Flushes = DiskFlushes.Real;
        }
        await rig.SettleAsync(next);
        rig.CheckSettled();
        Assert.Empty(rig.Own);
        string stands = File.ReadAllText(at);
        StandInHeld? held = rig.Workspace.Held.SingleOrDefault(held => held.ServerPath == "$/Shop/a");
        if (what == "taken back, then edited")
        {
            Assert.Equal("mine", stands);
        }
        else if (isCopied)
        {
            Assert.Equal(("a1", rig.Server.Latest), (stands, held?.Version));
        }
        else
        {
            Assert.True(held is null || stands == (held.Version == rig.Server.Latest ? "a2" : "a1"), $"The server takes version {held?.Version} to be there, where {stands} is");
            LandingRig.Write(at, stands);
            await rig.GetAsync(await rig.OpenAsync(server: server), server);
            Assert.Equal(("a2", "b2"), (File.ReadAllText(at), File.ReadAllText(rig.PathOf("$/Shop/b"))));
        }
    }

    /// <summary>A process ended before it told the server what it landed, and another client was at the file since: whose word
    /// holds shows by the text. Where nobody knows that, the lower version does.</summary>
    [Theory]
    [InlineData("a2", 0, 1)]
    [InlineData("a3", 2, 2)]
    [InlineData("a1", 0, 0)]
    [InlineData("edited from the third", 2, 1)]
    [InlineData("edited from what was landed", 0, 1)]
    public async Task A_checkout_believes_a_newer_reading_where_the_text_bears_it_out(string stands, int read, int expected)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int[] versions = [Edited(rig, "a").Version, rig.Server.Latest, rig.Server.Commit("Third", Put("a", "a3"))];
        await rig.StopAtAsync(server, LandingPhase.Cleaning, versions[1]);
        EditedPath was = Edited(rig, "a", string.Create(CultureInfo.InvariantCulture, $"a{read + 1}")) with { Version = versions[read] };
        rig.Workspace.Get("$/Shop/a", versions[read]);
        if (stands != "a2")
        {
            LandingRig.Write(was.At, stands);
        }
        Assert.Equal(versions[expected], Assert.Single(await operations.EditAsync([was], Cancel)).Version);
        LandingRig.Write(was.At, "mine");
        await rig.SettleAsync(operations);
        rig.CheckSettled();
        Assert.Equal((versions[expected], "mine"), (Edited(rig, "a").Version, File.ReadAllText(was.At)));
    }

    /// <summary>A window that hasn't read the workspace again says what was there before, of a file another has checked out.</summary>
    [Fact]
    public Task A_second_checkout_changes_nothing_of_the_first() => Cases.EachAsync<(string Named, Func<LandingRig, TfvcServer, int[], Task<EditedPath>> Reading, bool IsTold, int Version)>(
    [
        ("a newer version was landed", async (rig, _, versions) =>
        {
            EditedPath was = Edited(rig, "a");
            await rig.LandAsync(versions[1]);
            return was;
        }, true, 1),
        ("an older one was", async (rig, _, versions) =>
        {
            await rig.LandAsync(versions[1]);
            EditedPath was = Edited(rig, "a");
            await rig.LandAsync(versions[0]);
            return was;
        }, true, 0),
        ("an older one was, and the server not told", async (rig, server, versions) =>
        {
            await rig.LandAsync(versions[1]);
            EditedPath was = Edited(rig, "a");
            await rig.StopAtAsync(server, LandingPhase.Cleaning, versions[0]);
            return was;
        }, false, 0),
        ("a newer one was, the server not told, and another client went back", async (rig, server, versions) =>
        {
            await rig.StopAtAsync(server, LandingPhase.Cleaning, versions[1]);
            LandingRig.Write(rig.PathOf("$/Shop/a"), "a1");
            return Edited(rig, "a");
        }, false, 0),
        ("another item was, and the server not told", async (rig, server, versions) =>
        {
            EditedPath was = Edited(rig, "a");
            await rig.StopAtAsync(server, LandingPhase.Cleaning, versions[2]);
            return was;
        }, false, 2),
    ], async one =>
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int[] versions = [Edited(rig, "a").Version, rig.Server.Latest, rig.Server.Commit("Another", StandInChange.Rename("$/Shop/a", "$/Shop/c"), Put("a", "another"))];
        EditedPath was = await one.Reading(rig, server, versions);
        WorkspaceOperations others = await rig.OpenAsync(server: server);
        EditedPath first = Assert.Single(await operations.EditAsync([one.IsTold ? Edited(rig, "a") : was], Cancel));
        Assert.Equal(versions[one.Version], first.Version);
        LandingRig.Write(first.At, "mine");
        long length = new FileInfo(rig.Journal).Length;
        Assert.Equal(first, Assert.Single(await others.EditAsync([was], Cancel)));
        Assert.Equal(length, new FileInfo(rig.Journal).Length);
        await rig.SettleAsync(operations);
        Assert.Equal(first, Assert.Single(await others.EditAsync([was], Cancel)));
        Assert.Equal(first, Assert.Single(rig.JournalOf().Edits).Value);
        EditedPath told = Edited(rig, "a");
        Assert.Equal((first.ItemId, first.Version), (told.ItemId, told.Version));
    });

    /// <summary>What ends while the file is read, the reading the checkout came with can't have known either.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Cleaning), 2, 0)]
    [InlineData(nameof(LandingPhase.Bringing), 0, 1)]
    public async Task A_checkout_that_reads_the_file_as_its_landing_ends_has_the_version_that_stands(string phase, int read, int expected)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int[] versions = [Edited(rig, "a").Version, rig.Server.Latest, rig.Server.Commit("Third", Put("a", "a3"))];
        bool isGivenUp = phase == nameof(LandingPhase.Bringing);
        await rig.LandAsync(versions[1]);
        EditedPath was = Edited(rig, "a") with { Version = versions[read] };
        await rig.StopAtAsync(server, Enum.Parse<LandingPhase>(phase), versions[isGivenUp ? 2 : 0]);
        int reads = 0;
        Func<string, Md5?> hashes = operations.Hashes;
        operations.Hashes = path =>
        {
            reads++;
            operations.Journal.Write(state => new DoneLine(Assert.Single(state.Open).Id, []));
            return hashes(path);
        };
        EditedPath edited = Assert.Single(await operations.EditAsync([was], Cancel));
        Assert.Equal((1, versions[expected]), (reads, edited.Version));
        Assert.Equal("a" + (expected + 1).ToString(CultureInfo.InvariantCulture), File.ReadAllText(was.At));
        Assert.Equal(edited, Assert.Single(rig.JournalOf().Edits).Value);
    }

    /// <summary>It is noted before the file is read, however long that takes, so that nothing is landed over it meanwhile; and one
    /// that is let go of then stays so.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_is_noted_before_the_file_is_read(bool isFreed)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int[] versions = [rig.Server.Latest, rig.Server.Commit("Third", Put("a", "a3"))];
        EditedPath was = Edited(rig, "a");
        await rig.StopAtAsync(server, LandingPhase.Cleaning, versions[0]);
        WorkspaceOperations others = await rig.OpenAsync(server: server);
        Func<string, Md5?> hashes = operations.Hashes;
        LandingReport? report = null;
        async Task GetAsync() => report = await rig.GetAsync(others, server, versions[1]);
        operations.Hashes = path =>
        {
            // The checkout reads on a thread of the pool, where nothing waits for it meanwhile.
            Assert.Equal(was.Version, Assert.Single(rig.JournalOf().Edits).Value.Version);
            Blocking.Until(isFreed ? others.FreeAsync([path]) : GetAsync());
            return hashes(path);
        };
        EditedPath edited = Assert.Single(await operations.EditAsync([was], Cancel));
        Assert.Equal((versions[0], "a2"), (edited.Version, File.ReadAllText(was.At)));
        if (isFreed)
        {
            Assert.Empty(rig.JournalOf().Edits);
        }
        else
        {
            Assert.Equal(LeftWhy.CheckedOut, Assert.Single(report!.Left).Why);
            Assert.Equal(edited, Assert.Single(rig.JournalOf().Edits).Value);
        }
    }

    /// <summary>A process ended before it told the server that it took a file away, or put another item there; another client
    /// brought what is there now since.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_believes_a_reading_of_what_another_client_brought_since(bool isAnotherItem)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("Gone", [StandInChange.Delete("$/Shop/a"), .. isAnotherItem ? (StandInChange[])[StandInChange.Rename("$/Shop/b", "$/Shop/a")] : []]);
        int brought = isAnotherItem ? rig.Server.Commit("New", StandInChange.Delete("$/Shop/a"), Put("a", "c3")) : before;
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Cleaning, after);
        rig.Workspace.Get(brought);
        string a = rig.PathOf("$/Shop/a");
        LandingRig.Write(a, isAnotherItem ? "c3" : "a1");
        EditedPath read = Edited(rig, "a");
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        Assert.Equal(read, Assert.Single(await operations.EditAsync([read], Cancel)) with { Hash = null });
        LandingRig.Write(a, "mine");
        await rig.SettleAsync(operations);
        Assert.Equal(read, Edited(rig, "a"));
        LandingReport report = await rig.GetAsync(operations, server, after);
        Assert.Contains(LeftWhy.CheckedOut, report.Left.Select(left => left.Why));
        Assert.Equal("mine", File.ReadAllText(a));
    }

    /// <summary>Nothing was done to the file yet, and the version its checkout knew of is an old one's.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Bringing))]
    [InlineData(nameof(LandingPhase.Claiming))]
    public async Task A_file_checked_out_before_it_was_claimed_stays_as_the_server_has_it(string phase)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        EditedPath was = Edited(rig, "a");
        await rig.StopAtAsync(server, Enum.Parse<LandingPhase>(phase));
        await operations.EditAsync([was with { Version = 1 }], Cancel);
        LandingRig.Write(was.At, "mine");
        await rig.SettleAsync(operations);
        Assert.Equal((was.Version, "mine"), (Edited(rig, "a").Version, File.ReadAllText(was.At)));
        Assert.Empty(rig.Own);
        rig.CheckSettled();
    }

    /// <summary>A batch that had nothing to put anywhere, as all of it stood right, is over on the disk once it is decided.</summary>
    [Fact]
    public async Task A_checkout_asks_no_server_where_a_batch_had_no_files_of_its_own()
    {
        await using LandingRig rig = new(Put("b", "b1"));
        rig.Server.Commit("Added", Put("a", "a1"));
        LandingRig.Write(rig.PathOf("$/Shop/a"), "a1");
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, act) => run.Phase == LandingPhase.Deciding ? throw new LandingStopsTests.Stopped() : act());
        await Assert.ThrowsAsync<LandingStopsTests.Stopped>(() => new LandingGet(server, rig.Name, rig.Folder) { As = landing => landing with { Stands = landing.Brings } }.GetAsync(operations));
        int asked = rig.Server.Asked.Count;
        Assert.Equal(rig.Server.Latest, Assert.Single(await (await rig.OpenAsync(server: server)).EditAsync([new EditedPath(rig.PathOf("$/Shop/a"), "$/Shop/a", rig.JournalOf().Batches[0].Stage.Rows[0].ItemId, 1, null)], Cancel)).Version);
        Assert.Equal(asked, rig.Server.Asked.Count);
    }

    /// <summary>Whether the landing since went down to an older version or up, and the version another client brought after it,
    /// if any.</summary>
    public static MatrixTheoryData<bool, int> Since => new([false, true], [-1, 0, 2]);

    /// <summary>A window's reading may be older than a landing that is over, or newer, as another client was at the file since:
    /// each file checked out gets the version that stands there, in the order they were asked of.</summary>
    [Theory]
    [MemberData(nameof(Since))]
    public async Task A_checkout_has_the_version_that_stands_whenever_its_reading_is_from(bool isDown, int brought)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int[] versions = [Edited(rig, "a").Version, rig.Server.Latest, rig.Server.Commit("Third", Put("a", "a3"))];
        int stands = isDown ? 0 : 1;
        await rig.LandAsync(versions[1 - stands]);
        EditedPath[] read = [Edited(rig, "b"), Edited(rig, "a")];
        await rig.GetAsync(await rig.OpenAsync(server: server), server, versions[stands]);
        string a = rig.PathOf("$/Shop/a");
        if (brought >= 0)
        {
            stands = brought;
            rig.Workspace.Get("$/Shop/a", versions[stands]);
            string text = string.Create(CultureInfo.InvariantCulture, $"a{stands + 1}");
            LandingRig.Write(a, text);
            read[1] = Edited(rig, "a", text);
        }
        IReadOnlyList<EditedPath> edited = await operations.EditAsync(read, Cancel);
        Assert.Equal(read.Select(one => one.At), edited.Select(one => one.At));
        Assert.Equal([Edited(rig, "b").Version, versions[stands]], edited.Select(one => one.Version));
        LandingRig.Write(a, "mine");
        await rig.SettleAsync(operations);
        Assert.Equal((versions[stands], "mine"), (Edited(rig, "a").Version, File.ReadAllText(a)));
    }

    /// <summary>Another program changed the file since, so that nobody can say what its text was made from.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_of_text_nobody_knows_has_the_lower_version(bool isDown)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int[] versions = [Edited(rig, "a").Version, rig.Server.Latest];
        await rig.LandAsync(versions[isDown ? 1 : 0]);
        EditedPath read = Edited(rig, "a");
        await rig.GetAsync(await rig.OpenAsync(server: server), server, versions[isDown ? 0 : 1]);
        LandingRig.Write(read.At, "theirs");
        Assert.Equal(versions[0], Assert.Single(await operations.EditAsync([read], Cancel)).Version);
    }

    /// <summary>More batches end while a file is read than are remembered.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_has_the_version_that_stands_though_its_landing_is_forgotten_as_it_reads(bool isDown)
    {
        string[] names = ["a", "b", "c", "d", "e", "f"];
        await using LandingRig rig = new([.. names.Select(name => Put(name, "1"))]);
        int[] versions = [rig.Server.Latest, rig.Server.Commit("All", [.. names.Select(name => Put(name, "2"))])];
        await rig.LandAsync(versions[isDown ? 1 : 0]);
        EditedPath read = Edited(rig, "a");
        TfvcServer server = await rig.ConnectAsync();
        (WorkspaceOperations gets, WorkspaceOperations person) = (await rig.OpenAsync(server: server), await rig.OpenAsync(server: server));
        (TaskCompletionSource reads, TaskCompletionSource over) = (new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
        Func<string, Md5?> hashes = person.Hashes;
        person.Hashes = path =>
        {
            reads.TrySetResult();
            Blocking.Until(over.Task);
            return hashes(path);
        };
        Task<IReadOnlyList<EditedPath>>? edit = null;
        gets.MostFiles = 1;
        gets.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            bool isIts = ((LandingBatch)hands).Stage.Paths[0].At == read.At;
            if (isIts && run.Phase == LandingPhase.Clearing)
            {
                edit ??= person.EditAsync([read], Cancel);
            }
            LandingAnswer answer = await act();
            if (isIts && run.Phase == LandingPhase.Deciding)
            {
                await Task.WhenAny(reads.Task, edit!);
            }
            return answer;
        });
        try
        {
            Assert.Equal(names.Length, (await rig.GetAsync(gets, server, versions[isDown ? 0 : 1])).Landed.Count);
            Assert.DoesNotContain(rig.JournalOf().Batches, batch => batch.IndexOf(read.At) is not null);
        }
        finally
        {
            over.SetResult();
        }
        Assert.Equal(versions[isDown ? 0 : 1], Assert.Single(await edit!).Version);
    }

    /// <summary>Another program has the file as all is landed, so that it is left; and it is checked out by then, by a reading
    /// of a version that isn't here any more.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Claiming))]
    [InlineData(nameof(LandingPhase.Clearing))]
    [InlineData(nameof(LandingPhase.Cleaning))]
    [InlineData(nameof(LandingPhase.Telling))]
    public async Task A_checkout_of_a_file_that_was_left_has_the_version_that_stands(string phase)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int[] versions = [Edited(rig, "a").Version, rig.Server.Latest, rig.Server.Commit("Third", Put("a", "a3"), Put("b", "b3"))];
        await rig.LandAsync();
        EditedPath read = Edited(rig, "a");
        await rig.LandAsync(versions[0]);
        WorkspaceOperations gets = await rig.OpenAsync(new LandingSeams { InHand = files => ValueTask.FromResult<IReadOnlySet<string>>(files.Where(file => file == read.At).ToHashSet()) }, server);
        EditedPath? edited = null;
        gets.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            if (run.Phase == Enum.Parse<LandingPhase>(phase) && edited is null)
            {
                edited = Assert.Single(await operations.EditAsync([read], Cancel));
                LandingRig.Write(read.At, "mine");
            }
            return await act();
        });
        await rig.GetAsync(gets, server, versions[1]);
        Assert.Equal(versions[0], edited?.Version);
        Assert.Equal((versions[0], versions[1], "mine"), (Edited(rig, "a").Version, Edited(rig, "b").Version, File.ReadAllText(read.At)));
        rig.CheckSettled();
    }

    /// <summary>Whether the file was there as the landing was staged, and which version another client brought after its
    /// process ended.</summary>
    public static MatrixTheoryData<bool, int> Brought => new([false, true], [0, 1, 2, 3]);

    [Theory]
    [MemberData(nameof(Brought))]
    public async Task A_checkout_believes_a_reading_of_what_was_brought_since_its_landing_was_staged(bool wasThere, int brought)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int[] versions = [rig.Server.Latest, .. Enumerable.Range(2, 3).Select(at => rig.Server.Commit("Next", Put("a", string.Create(CultureInfo.InvariantCulture, $"a{at}"))))];
        await rig.LandAsync(versions[2]);
        string a = rig.PathOf("$/Shop/a");
        if (!wasThere)
        {
            File.SetAttributes(a, FileAttributes.Normal);
            File.Delete(a);
        }
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Bringing);
        rig.Workspace.Get("$/Shop/a", versions[brought]);
        LandingRig.Write(a, string.Create(CultureInfo.InvariantCulture, $"a{brought + 1}"));
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        Assert.Equal(versions[brought], Assert.Single(await operations.EditAsync([Edited(rig, "a")], Cancel)).Version);
        LandingRig.Write(a, "mine");
        await rig.SettleAsync(operations);
        Assert.Equal((versions[brought], "mine"), (Edited(rig, "a").Version, File.ReadAllText(a)));
        rig.CheckSettled();
    }

    /// <summary>A batch is done but for a file of its own that another program held: that it is there says nothing of a power
    /// cut, and what it was for may have been changed since.</summary>
    [Fact]
    public async Task What_could_not_be_cleaned_is_not_taken_for_what_a_power_cut_took_back()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        operations.Through = hands => new LandingStopsTests.Hands(hands, (_, step, act) => step.Verb == LandingVerb.Delete ? ValueTask.FromResult(new LandingAnswer(LandingSaid.Held)) : act());
        Assert.Equal(2, (await rig.GetAsync(operations, server)).Landed.Count);
        Assert.NotEmpty(rig.Own);
        LandingRig.Write(rig.PathOf("$/Shop/a"), "mine");
        await rig.SettleAsync(await rig.OpenAsync(server: server));
        rig.CheckSettled();
        Assert.Empty(rig.Own);
        Assert.Equal((rig.Server.Latest, "mine"), (Edited(rig, "a").Version, File.ReadAllText(rig.PathOf("$/Shop/a"))));
    }

    /// <summary>A file the power took back is checked out before any operation looked for such.</summary>
    [Fact]
    public async Task A_checkout_of_what_a_power_cut_took_back_has_the_version_it_went_back_to()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        int first = Edited(rig, "a").Version;
        await rig.LandAsync();
        string a = rig.PathOf("$/Shop/a");
        Undo(rig, rig.JournalOf().Batches.Last().Id, a, "a1");
        Assert.Equal(first, Assert.Single(await operations.EditAsync([Edited(rig, "a")], Cancel)).Version);
        LandingRig.Write(a, "mine");
        await rig.SettleAsync(operations);
        Assert.InRange(rig.Workspace.Held.SingleOrDefault(held => held.ServerPath == "$/Shop/a")?.Version ?? 0, 0, first);
        Assert.Equal("mine", File.ReadAllText(a));
    }

    /// <summary>A later batch named the file the power took back, and did nothing to it or landed it once more.</summary>
    [Theory]
    [InlineData("given up")]
    [InlineData("ended")]
    [InlineData("landed")]
    public async Task What_a_power_cut_took_back_is_found_behind_a_later_landing(string later)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations) = await RigAsync();
        await using LandingRig _ = rig;
        await rig.LandAsync();
        string batch = rig.JournalOf().Batches.Last().Id, a = rig.PathOf("$/Shop/a");
        rig.Server.Commit("Third", Put("a", "a3"), Put("b", "b3"));
        switch (later)
        {
            case "given up":
                using (CancellationTokenSource stops = new())
                {
                    operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
                    {
                        await (run.Phase == LandingPhase.Bringing ? stops.CancelAsync() : Task.CompletedTask);
                        return await act();
                    });
                    Assert.NotNull((await rig.GetAsync(operations, server, cancel: stops.Token)).Ended);
                }
                break;
            case "ended":
                await rig.StopAtAsync(server, LandingPhase.Bringing);
                break;
            default:
                await rig.LandAsync();
                break;
        }
        Undo(rig, batch, a, "a1");
        await rig.SettleAsync(await rig.OpenAsync(server: server));
        rig.CheckSettled();
        Assert.DoesNotContain(rig.Workspace.Held, held => held.ServerPath == "$/Shop/a" && held.Version == rig.Server.Latest - (later == "landed" ? 0 : 1));
        await rig.GetAsync(await rig.OpenAsync(server: server), server);
        rig.CheckAt();
    }

    /// <summary>Three Passengers and a person who edits, all at once and for real: each operation is whole, and what was
    /// checked out stays as the person wrote it.</summary>
    [Fact]
    public async Task Several_at_once_come_to_what_one_after_another_would()
    {
        await using LandingRig rig = new([.. Enumerable.Range(0, 12).Select(file => Put($"d{file % 3}/f{file}", $"{file} 1"))]);
        int[] versions = [rig.Server.Latest, .. Enumerable.Range(2, 4).Select(version => rig.Server.Commit("All", [.. Enumerable.Range(0, 12).Where(file => file % version != 0).Select(file => Put($"d{file % 3}/f{file}", $"{file} {version}"))]))];
        async Task Gets(int seed)
        {
            Random random = new(seed);
            TfvcServer server = await rig.ConnectAsync();
            WorkspaceOperations operations = await rig.OpenAsync(server: server);
            operations.MostFiles = 5;
            for (int get = 0; get < 12; get++)
            {
                LandingReport report = await rig.GetAsync(operations, server, versions[random.Next(versions.Length)]);
                Assert.Null(report.Ended);
                Assert.All(report.Left, left => Assert.True(left.Why is LeftWhy.CheckedOut or LeftWhy.EditedHere, $"{left.Landing.To?.Local} is left as {left.Why}"));
            }
        }
        async Task Edits()
        {
            WorkspaceOperations operations = await rig.OpenAsync();
            for (int edit = 0; edit < 40; edit++)
            {
                string at = rig.PathOf($"$/Shop/d{edit % 3}/f{edit % 12}");
                await operations.EditAsync([new EditedPath(at, $"$/Shop/d{edit % 3}/f{edit % 12}", 0, 0, null)], Cancel);
                string had = File.ReadAllText(at);
                LandingRig.Write(at, $"mine {edit}");
                await using (await operations.BeginAsync(Cancel))
                {
                    Assert.Equal($"mine {edit}", File.ReadAllText(at));
                    StandInHeld held = rig.Workspace.Held.Single(held => PathNames.Same(StandInPaths.Native(held.Local!), at));
                    Assert.Equal(had, Encoding.UTF8.GetString(rig.Server.Content(held.ServerPath, held.Version)!));
                }
                File.WriteAllText(at, had);
                File.SetAttributes(at, File.GetAttributes(at) | FileAttributes.ReadOnly);
                await operations.FreeAsync([at]);
            }
        }
        await Task.WhenAll(Gets(1), Gets(2), Gets(3), Edits());
        await rig.LandAsync();
        Assert.Empty(rig.Kept);
    }
}

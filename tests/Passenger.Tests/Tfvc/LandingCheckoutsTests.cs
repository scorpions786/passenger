using System.Globalization;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>A file checked out as a landing has it in hand, here or by another client as Visual Studio: whatever becomes of
/// the landing, its text stays and the server goes on having it at the version it was made from.</summary>
[Collection(Beside.Name)]
public sealed class LandingCheckoutsTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static StandInChange Rename(string from, string to) => StandInChange.Rename("$/Shop/" + from, "$/Shop/" + to);

    /// <summary>Three versions of two files, one of them here.</summary>
    private static async Task<(LandingRig Rig, TfvcServer Server, WorkspaceOperations Operations, int[] Versions)> RigAsync(int here)
    {
        LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int[] versions = [rig.Server.Latest, rig.Server.Commit("Second", Put("a", "a2"), Put("b", "b2")), rig.Server.Commit("Third", Put("a", "a3"), Put("b", "b3"))];
        await rig.LandAsync(versions[here]);
        TfvcServer server = await rig.ConnectAsync();
        return (rig, server, await rig.OpenAsync(server: server), versions);
    }

    private static StandInHeld? HeldOf(LandingRig rig, string name) => rig.Workspace.Held.SingleOrDefault(held => held.ServerPath == "$/Shop/" + name);

    /// <summary>A file as the server has it now.</summary>
    /// <param name="text">What that version holds; null where who reads it isn't told.</param>
    private static EditedPath Edited(LandingRig rig, string name, string? text = null)
    {
        StandInHeld held = HeldOf(rig, name)!;
        return new EditedPath(rig.PathOf(held.ServerPath), held.ServerPath, held.ItemId, held.Version, text is null ? null : LandingRig.HashOf(text));
    }

    private static void Check(LandingRig rig, string name, int version, string text, string? at = null)
    {
        string path = rig.PathOf("$/Shop/" + (at ?? name));
        StandInHeld? held = HeldOf(rig, name);
        Assert.Equal((version, path), (held?.Version, held is null ? null : StandInPaths.Native(held.Local)));
        Assert.Equal(text, File.ReadAllText(path));
        rig.CheckSettled();
    }

    /// <summary>Another client checks a file out and writes into it.</summary>
    private static void Takes(LandingRig rig, string name)
    {
        rig.Workspace.Pend(Put(name, "the other's"));
        LandingRig.Write(rig.PathOf("$/Shop/" + name), "the other's");
    }

    /// <summary>Does something once the answer to a phase's request is made and not yet heard.</summary>
    private static Func<ILandingHands, ILandingHands> Between(LandingRig rig, LandingPhase phase, string operation, Action act) => hands => new LandingStopsTests.Hands(hands, async (run, _, does) =>
    {
        if (run.Phase != phase)
        {
            return await does();
        }
        using StandInHeldAnswer asked = rig.Server.Hold(operation);
        ValueTask<LandingAnswer> answer = does();
        await asked.Reached;
        act();
        asked.Dispose();
        return await answer;
    });

    /// <summary>Does something as a phase begins, the first time one does.</summary>
    internal static Func<ILandingHands, ILandingHands> At(LandingPhase phase, Func<Task> act)
    {
        bool did = false;
        return hands => new LandingStopsTests.Hands(hands, async (run, _, does) =>
        {
            if (run.Phase == phase && !did)
            {
                did = true;
                await act();
            }
            return await does();
        });
    }

    private static Func<ILandingHands, ILandingHands> At(LandingPhase phase, Action act) => At(phase, () =>
    {
        act();
        return Task.CompletedTask;
    });

    /// <summary>Two files change places.</summary>
    private static StandInChange[] Swap { get; } = [Rename("a", "t"), Rename("b", "a"), Rename("t", "b")];

    /// <summary>Another client brings a version of a file.</summary>
    private static void Brings(LandingRig rig, string name, int version, string text)
    {
        rig.Workspace.Get("$/Shop/" + name, version);
        LandingRig.Write(rig.PathOf("$/Shop/" + name), text);
        File.SetAttributes(rig.PathOf("$/Shop/" + name), FileAttributes.ReadOnly);
    }

    /// <summary>A file that was to go back to an older version: before the server is asked of it, as it is asked, once it
    /// answered, and once it was told that the file is gone.</summary>
    [Theory]
    [InlineData(nameof(LandingPhase.Staging), false)]
    [InlineData(nameof(LandingPhase.Staging), true)]
    [InlineData(nameof(LandingPhase.Lowering), false)]
    [InlineData(nameof(LandingPhase.Lowering), true)]
    [InlineData("QueryWorkspaceItems", false)]
    [InlineData("QueryWorkspaceItems", true)]
    [InlineData("UpdateLocalVersion", false)]
    public async Task What_another_client_has_checked_out_keeps_its_version_and_its_text(string when, bool isRenamed)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations, int[] versions) = await RigAsync(1);
        await using LandingRig _ = rig;
        void Acts()
        {
            if (when == "UpdateLocalVersion")
            {
                // What the server has for gone is brought again before it is checked out.
                rig.Workspace.Get("$/Shop/a", versions[1]);
            }
            rig.Workspace.Pend(isRenamed ? Rename("a", "z") : Put("a", "the other's"));
            if (isRenamed)
            {
                File.Move(rig.PathOf("$/Shop/a"), rig.PathOf("$/Shop/z"));
            }
        }
        bool isBefore = Enum.TryParse(when, out LandingPhase phase);
        operations.Through = isBefore ? At(phase, Acts) : Between(rig, LandingPhase.Lowering, when, Acts);
        LandingReport report = await rig.GetAsync(operations, server, versions[0]);
        Assert.Null(report.Ended);
        Assert.Equal(["a CheckedOut"], report.Left.Select(left => $"{Path.GetFileName(left.Landing.From!.Local)} {left.Why}"));
        Check(rig, "a", versions[1], "a2", isRenamed ? "z" : null);
        Check(rig, "b", versions[0], "b1");
        // One that has it as the server is first asked is never told to be gone, not even for a moment.
        string item = HeldOf(rig, "a")!.ItemId.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(isBefore, !rig.Server.AskedOf("UpdateLocalVersion").SelectMany(asked => asked.Request!.Descendants())
            .Any(update => update.Attribute("itemid")?.Value == item && update.Attribute("tlocal") is null));
    }

    /// <summary>The other client has gone back to an older version still, so neither the one planned nor the one it was at.</summary>
    [Theory]
    [InlineData("QueryWorkspaceItems")]
    [InlineData("UpdateLocalVersion")]
    public async Task A_file_gone_back_further_is_not_given_back_at_a_version_above_it(string when)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations, int[] versions) = await RigAsync(2);
        await using LandingRig _ = rig;
        operations.Through = Between(rig, LandingPhase.Lowering, when, () =>
        {
            rig.Workspace.Get("$/Shop/a", versions[0]);
            Takes(rig, "a");
        });
        LandingReport report = await rig.GetAsync(operations, server, versions[1]);
        Assert.Equal(LeftWhy.CheckedOut, Assert.Single(report.Left).Why);
        Check(rig, "a", versions[0], "the other's");
    }

    /// <summary>The request that fails, whether its answer is lost or it is refused, and whether the server still lists the
    /// file afterwards.</summary>
    public static MatrixTheoryData<string, bool, bool> Failing => new(["QueryPendingSets", "UpdateLocalVersion"], [false, true], [false, true]);

    /// <summary>The server was told that the file is gone, and nothing came of giving it back.</summary>
    [Theory]
    [MemberData(nameof(Failing))]
    public async Task What_could_not_be_given_back_is_by_the_next_operation(string operation, bool isLost, bool isListed)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations, int[] versions) = await RigAsync(1);
        await using LandingRig _ = rig;
        rig.Workspace.ListsWhatIsGone = isListed;
        void Fails()
        {
            if (isLost)
            {
                rig.Server.Drop(operation, StandInDrop.Partway);
                return;
            }
            rig.Server.FaultOnce(operation, "SomeException", "no");
        }
        operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            if (run.Phase != LandingPhase.Lowering)
            {
                return await act();
            }
            using StandInHeldAnswer asked = rig.Server.Hold("QueryWorkspaceItems");
            using StandInHeldAnswer? pending = operation == "QueryPendingSets" ? null : rig.Server.Hold("QueryPendingSets");
            ValueTask<LandingAnswer> lowers = act();
            await asked.Reached;
            Takes(rig, "a");
            if (pending is null)
            {
                Fails();
            }
            asked.Dispose();
            if (pending is not null)
            {
                await pending.Reached;
                Fails();
                pending.Dispose();
            }
            return await lowers;
        });
        await rig.GetAsync(operations, server, versions[0]);
        operations.Through = hands => hands;
        await rig.SettleAsync(operations);
        Check(rig, "a", versions[1], "the other's");
    }

    /// <summary>Checked out here or not, and the phase at which the process ends; none for a last answer that never comes.</summary>
    public static MatrixTheoryData<bool, string> Ends => new([false, true], ["Bringing", "Lowering", "Claiming", "Clearing", "Cleaning", "Telling", ""]);

    /// <summary>Two files go back to an older version, one of them is checked out as they are brought, and the process ends or
    /// the last answer never comes.</summary>
    /// <param name="isHere">Whether in Passenger, with a reading older than what is here.</param>
    /// <param name="ends">The phase it ends at, if any.</param>
    [Theory]
    [MemberData(nameof(Ends))]
    public async Task What_is_checked_out_keeps_its_row_however_the_landing_ends(bool isHere, string ends)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations, int[] versions) = await RigAsync(2);
        await using LandingRig _ = rig;
        operations.Through = hands => new LandingStopsTests.Hands(hands, async (run, _, act) =>
        {
            if (run.Phase == (isHere ? LandingPhase.Staging : LandingPhase.Bringing) && File.ReadAllText(rig.PathOf("$/Shop/a")) == "a3")
            {
                if (isHere)
                {
                    await operations.EditAsync([Edited(rig, "a") with { Version = versions[1] }], Cancel);
                    LandingRig.Write(rig.PathOf("$/Shop/a"), "the other's");
                }
                else
                {
                    Takes(rig, "a");
                }
            }
            if (ends.Length == 0 && run.Phase == LandingPhase.Telling)
            {
                rig.Server.Drop("UpdateLocalVersion", StandInDrop.Before);
            }
            return run.Phase.ToString() == ends ? throw new LandingStopsTests.Stopped() : await act();
        });
        if (ends.Length == 0)
        {
            Assert.IsType<TfvcFailure>((await rig.GetAsync(operations, server, versions[0])).Ended);
        }
        else
        {
            await Assert.ThrowsAsync<LandingStopsTests.Stopped>(() => rig.GetAsync(operations, server, versions[0]));
        }
        operations.Through = hands => hands;
        await rig.SettleAsync(operations);
        Check(rig, "a", versions[2], "the other's");
        string b = File.ReadAllText(rig.PathOf("$/Shop/b"));
        Check(rig, "b", versions[b[1] - '1'], b);
        Assert.Empty(rig.Own);
    }

    /// <summary>The server heard of the version landed and its answer was lost; another client then checked the file out.</summary>
    [Fact]
    public async Task What_was_checked_out_since_it_was_landed_keeps_the_version_landed()
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations, int[] versions) = await RigAsync(0);
        await using LandingRig _ = rig;
        Assert.IsType<TfvcFailure>((await rig.GetAsync(operations, server, versions[1], planned: () => rig.Server.Drop("UpdateLocalVersion", StandInDrop.After))).Ended);
        Takes(rig, "a");
        await rig.SettleAsync(operations);
        Check(rig, "a", versions[1], "the other's");
        Check(rig, "b", versions[1], "b2");
    }

    /// <summary>A landing cut short tells that a file stands as it did, and hears nothing of another client that brought an older
    /// version just then, in which somebody wrote without checking it out.</summary>
    /// <param name="isBegun">Whether a file had been moved by then, and another of the same landing was checked out since.</param>
    /// <param name="isEnded">Whether that process ends too, before it takes the version back.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_version_told_over_an_older_one_another_client_brought_is_taken_back(bool isBegun, bool isEnded)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int first = rig.Server.Latest;
        rig.Server.Commit("Moved", Rename("b", "c"));
        int second = rig.Server.Commit("Moved too", Rename("a", "b"));
        rig.Server.Commit("Third", Put("b", "a3"), Put("c", "b3"));
        await rig.LandAsync();
        TfvcServer server = await rig.ConnectAsync();
        EditedPath c = Edited(rig, "c");
        await rig.StopAtAsync(server, isBegun ? LandingPhase.Placing : LandingPhase.Claiming, first);
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        if (isBegun)
        {
            Assert.Equal(c.Version, Assert.Single(await operations.EditAsync([c], Cancel)).Version);
            LandingRig.Write(c.At, "mine");
        }
        operations.Through = hands => new LandingStopsTests.Hands(hands, (run, _, does) =>
        {
            if (run.Phase == LandingPhase.Telling)
            {
                rig.Workspace.Get("$/Shop/b", second);
                LandingRig.Write(rig.PathOf("$/Shop/b"), "a1, changed");
            }
            return isEnded && run.Phase == LandingPhase.Correcting ? throw new LandingStopsTests.Stopped() : does();
        });
        if (isEnded)
        {
            await Assert.ThrowsAsync<LandingStopsTests.Stopped>(() => rig.SettleAsync(operations));
            operations = await rig.OpenAsync(server: server);
        }
        await rig.SettleAsync(operations);
        Assert.InRange(HeldOf(rig, "b")?.Version ?? 0, 0, second);
        Assert.Equal("a1, changed", File.ReadAllText(rig.PathOf("$/Shop/b")));
        Check(rig, "c", c.Version, isBegun ? "mine" : "b3");
    }

    /// <summary>Another client gets a version that is none of the landing's, and the file is then checked out here by the
    /// server's own word.</summary>
    /// <param name="isEnded">Whether the process had ended by then, in a landing that gives the file another's name.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkout_of_a_version_the_landing_knows_nothing_of_keeps_it(bool isEnded)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations, int[] versions) = await RigAsync(isEnded ? 0 : 2);
        await using LandingRig _ = rig;
        async Task Checks()
        {
            rig.Workspace.Get("$/Shop/b", versions[1]);
            LandingRig.Write(rig.PathOf("$/Shop/b"), "b2");
            Assert.Equal(versions[1], Assert.Single(await operations.EditAsync([Edited(rig, "b", "b2")], Cancel)).Version);
            LandingRig.Write(rig.PathOf("$/Shop/b"), "mine");
        }
        if (isEnded)
        {
            await rig.StopAtAsync(server, LandingPhase.Bringing, rig.Server.Commit("Renamed", StandInChange.Delete("$/Shop/a"), Rename("b", "a"), Put("a", "b4")));
            await Checks();
            await rig.SettleAsync(operations);
        }
        else
        {
            operations.Through = At(LandingPhase.Bringing, () => File.ReadAllText(rig.PathOf("$/Shop/b")) == "b3" ? Checks() : Task.CompletedTask);
            LandingReport report = await rig.GetAsync(operations, server, versions[0]);
            Assert.Equal(rig.PathOf("$/Shop/b"), Assert.Single(report.Left).Landing.From!.Local);
        }
        Check(rig, "b", versions[1], "mine");
    }

    /// <summary>Two files that were to change places go back further at another client, which checks one of them out: the other
    /// is not given back at a version above its text either.</summary>
    [Theory]
    [InlineData("QueryWorkspaceItems")]
    [InlineData("UpdateLocalVersion")]
    [InlineData("QueryPendingSets")]
    public async Task What_goes_with_a_file_gone_back_further_is_not_given_back_above_its_text(string when)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int first = rig.Server.Latest;
        int second = rig.Server.Commit("Changed places", Swap);
        rig.Server.Commit("And again", [.. Swap, Put("a", "a3"), Put("b", "b3")]);
        await rig.LandAsync();
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.Through = Between(rig, LandingPhase.Lowering, when, () =>
        {
            Brings(rig, "a", first, "a1");
            Brings(rig, "b", first, "b1");
            Takes(rig, "a");
        });
        Assert.Equal(2, (await rig.GetAsync(operations, server, second)).Left.Count);
        await rig.SettleAsync(operations);
        Check(rig, "a", first, "the other's");
        Assert.Equal("b1", File.ReadAllText(rig.PathOf("$/Shop/b")));
        Assert.InRange(HeldOf(rig, "b")?.Version ?? 0, 0, first);
    }

    /// <summary>The process ended that was to have two files change places, and another client checks out either or both.</summary>
    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    [InlineData("a b")]
    public async Task What_is_checked_out_of_two_that_were_to_change_places_keeps_its_row(string taken)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int first = rig.Server.Latest;
        rig.Server.Commit("Changed places", Swap);
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Bringing);
        Array.ForEach(taken.Split(' '), name => Takes(rig, name));
        int told = rig.Server.AskedOf("UpdateLocalVersion").Count;
        for (int operation = 0; operation < 2; operation++)
        {
            await rig.SettleAsync(await rig.OpenAsync(server: server));
            Check(rig, "a", first, taken.Contains('a') ? "the other's" : "a1");
            Check(rig, "b", first, taken.Contains('b') ? "the other's" : "b1");
        }
        // Not even for a moment.
        Assert.Equal(told, rig.Server.AskedOf("UpdateLocalVersion").Count);
    }

    /// <summary>Whether two files were to change places, and whether the one another client went back with is checked out.</summary>
    public static MatrixTheoryData<bool, bool> GoneBack => new([false, true], [false, true]);

    /// <summary>A process ended before it did anything, and another client brought a version that landing knows nothing of.</summary>
    [Theory]
    [MemberData(nameof(GoneBack))]
    public async Task A_version_brought_since_a_landing_ended_stays_the_one_the_server_has(bool isSwap, bool isTaken)
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int first = rig.Server.Latest;
        await rig.LandAsync(rig.Server.Commit("Second", Put("a", "a2")));
        rig.Server.Commit("Third", isSwap ? Swap : [Put("a", "a3"), Put("b", "b3")]);
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Bringing);
        Brings(rig, "a", first, "a1");
        if (isTaken)
        {
            Takes(rig, "a");
        }
        for (int operation = 0; operation < 2; operation++)
        {
            await rig.SettleAsync(await rig.OpenAsync(server: server));
            Check(rig, "a", first, isTaken ? "the other's" : "a1");
            Check(rig, "b", first, "b1");
        }
    }

    /// <summary>A process ended before its landing did anything, and one of two files that were to change places is checked
    /// out, which another program holds as the next operation begins: what can't be read is the person's all the same.</summary>
    [Fact]
    public async Task What_is_checked_out_before_its_landing_began_keeps_its_row_though_it_is_held()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int first = rig.Server.Latest;
        rig.Server.Commit("Changed places", Swap);
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Bringing);
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        EditedPath a = Assert.Single(await operations.EditAsync([Edited(rig, "a")], Cancel));
        LandingRig.Write(a.At, "mine");
        using (new FileStream(a.At, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await rig.SettleAsync(operations);
        }
        Check(rig, "a", first, "mine");
        Check(rig, "b", first, "b1");
    }

    /// <summary>Two files were to change places and get new text, and another client has them do so, one of them at the version
    /// before: that is where the landing was to put it, and at another version.</summary>
    [Fact]
    public async Task A_version_brought_to_where_a_landing_was_to_put_another_stays()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int second = rig.Server.Commit("Second", Swap), third = rig.Server.Commit("Third", Put("a", "b3"), Put("b", "a3"));
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Bringing);
        Brings(rig, "b", second, "a1");
        Brings(rig, "a", third, "b3");
        for (int operation = 0; operation < 2; operation++)
        {
            await rig.SettleAsync(await rig.OpenAsync(server: server));
            Check(rig, "a", third, "b3");
            Check(rig, "b", second, "a1");
        }
    }

    /// <summary>Another client checks a file out and writes into it between the last look at it and what the server is then
    /// told: it made its text from the version the server had then.</summary>
    /// <param name="isResumed">Whether the landing is another's, whose last answer was lost.</param>
    [Theory]
    [InlineData(nameof(LandingPhase.Seeing), false, 0)]
    [InlineData(nameof(LandingPhase.Seeing), true, 1)]
    [InlineData(nameof(LandingPhase.SeeingAgain), false, 1)]
    public async Task What_is_checked_out_as_the_server_hears_of_it_keeps_its_row(string phase, bool isResumed, int version)
    {
        (LandingRig rig, TfvcServer server, WorkspaceOperations operations, int[] versions) = await RigAsync(0);
        await using LandingRig _ = rig;
        if (isResumed)
        {
            Assert.IsType<TfvcFailure>((await rig.GetAsync(operations, server, versions[1], planned: () => rig.Server.Drop("UpdateLocalVersion", StandInDrop.After))).Ended);
        }
        operations.Through = At(Enum.Parse<LandingPhase>(phase), () => Takes(rig, "a"));
        await (isResumed ? rig.SettleAsync(operations) : rig.GetAsync(operations, server, versions[1]));
        Check(rig, "a", versions[version], "the other's");
        Check(rig, "b", versions[1], "b2");
    }

    /// <summary>A file was landed by another name and the process ended before the server heard, so that it is brought again to
    /// where the server has it: there it is the workspace's, edited or not.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("there")]
    [InlineData("here")]
    public async Task What_is_brought_again_to_where_the_server_has_it_is_the_workspaces(string edited)
    {
        await using LandingRig rig = new(Put("d/x", "one"), Put("b", "b1"));
        int first = rig.Server.Latest;
        rig.Server.Commit("Moved", Rename("d/x", "e/x"));
        rig.Server.Commit("Changed", Put("e/x", "three"));
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Flushing);
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        Brings(rig, "d/x", first, "one");
        switch (edited)
        {
            case "there":
                Takes(rig, "d/x");
                break;
            case "here":
                Assert.Equal(first, Assert.Single(await operations.EditAsync([Edited(rig, "d/x")], Cancel)).Version);
                LandingRig.Write(rig.PathOf("$/Shop/d/x"), "the other's");
                break;
        }
        await rig.SettleAsync(operations);
        Check(rig, "d/x", first, edited.Length == 0 ? "one" : "the other's");
        if (edited.Length == 0)
        {
            Assert.Empty((await rig.GetAsync(operations, server)).Left);
            rig.CheckAt();
        }
    }

    /// <summary>A file was landed by a new name and the process ended before the server heard; it got yet another name, by
    /// which another client has it now.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_got_a_name_a_landing_left_knows_nothing_of_is_who_brought_its(bool isTaken)
    {
        await using LandingRig rig = new(Put("a", "one"), Put("z", "z"));
        rig.Server.Commit("Moved", Rename("a", "b"));
        TfvcServer server = await rig.ConnectAsync();
        await rig.StopAtAsync(server, LandingPhase.Flushing);
        rig.Server.Commit("Moved again", Rename("b", "c"));
        int last = rig.Server.Commit("Changed", Put("c", "five"));
        Brings(rig, "c", last, "five");
        if (isTaken)
        {
            Takes(rig, "c");
        }
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        await rig.SettleAsync(operations);
        if (isTaken)
        {
            Check(rig, "c", last, "the other's");
            return;
        }
        Assert.Empty((await rig.GetAsync(operations, server)).Left);
        rig.CheckAt();
    }

    /// <summary>A landing given up before it touched anything is over: the next Passenger to start has nothing to do for it,
    /// though each file stands as it did.</summary>
    [Fact]
    public async Task A_landing_that_was_given_up_is_not_taken_for_one_undone_by_a_power_cut()
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"));
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("All", Rename("a", "n/a"), Rename("b", "a"), Put("a", "b2"), Put("n/a", "a2"));
        await rig.LandAsync(after);
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        using CancellationTokenSource stops = new();
        operations.Through = At(LandingPhase.Bringing, stops.CancelAsync);
        Assert.IsType<OperationCanceledException>((await rig.GetAsync(operations, server, before, stops.Token)).Ended, exactMatch: false);
        Takes(rig, "a");
        int asked = rig.Server.Asked.Count;
        await rig.SettleAsync(await rig.OpenAsync(server: server));
        Check(rig, "a", after, "the other's");
        Assert.Equal(asked, rig.Server.Asked.Count);
    }
}

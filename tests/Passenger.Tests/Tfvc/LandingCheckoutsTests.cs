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

    private static EditedPath Edited(LandingRig rig, string name)
    {
        StandInHeld held = HeldOf(rig, name)!;
        return new EditedPath(rig.PathOf(held.ServerPath), held.ServerPath, held.ItemId, held.Version, null);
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

    private static Func<ILandingHands, ILandingHands> At(LandingPhase phase, Func<Task> act) => hands => new LandingStopsTests.Hands(hands, async (run, _, does) =>
    {
        if (run.Phase == phase)
        {
            await act();
        }
        return await does();
    });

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
        operations.Through = isBefore ? At(phase, () =>
        {
            Acts();
            return Task.CompletedTask;
        }) : Between(rig, LandingPhase.Lowering, when, Acts);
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
            Assert.Equal(versions[1], Assert.Single(await operations.EditAsync([Edited(rig, "b")], Cancel)).Version);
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

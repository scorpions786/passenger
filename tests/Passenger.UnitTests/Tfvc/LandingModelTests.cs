using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>A landing taken through every order of events that a few acts of other programs, crashes and refusals allow, for
/// each kind of batch there is. The deep worlds allow more of them at once than anyone waits for every day.</summary>
public sealed class LandingModelTests(ITestOutputHelper output)
{
    /// <summary>Each kind of batch, and how many thousand states it has in the worlds of every day: far fewer and something
    /// is no longer tried, far more and a test takes too long.</summary>
    private static readonly Dictionary<string, (ModelPath[] Paths, ModelRow[] Rows, int Thousands)> Shapes = new()
    {
        ["new"] = ([new(0, 1)], [new(null, 0)], 18),
        ["replaced"] = ([new(1, 2)], [new(0, 0)], 58),
        ["deleted"] = ([new(1, 0)], [new(0, null)], 17),
        ["already right"] = ([new(1, 1)], [new(0, 0)], 11),
        ["right unseen"] = ([new(1, 2, IsThere: true)], [new(0, 0)], 57),
        ["going down"] = ([new(1, 2)], [new(0, 0, Version: 3, Next: 1, Lowers: true)], 63),
        ["undone"] = ([new(1, 2, IsServers: false)], [new(0, 0, Version: 1, Next: 1)], 70),
        ["in the way"] = ([new(1, 2)], [new(0, null, Lowers: true), new(null, 0)], 61),
        ["moved"] = ([new(1, 0), new(0, 1)], [new(0, 1)], 91),
        ["moved along"] = ([new(1, 0, IsServers: false), new(0, 1)], [new(0, 1)], 123),
        ["moved and changed"] = ([new(1, 0), new(0, 2)], [new(0, 1)], 91),
        ["moved over a deleted"] = ([new(1, 0), new(2, 1)], [new(0, 1), new(1, null, Lowers: true)], 40),
        ["swapped"] = ([new(1, 2), new(2, 1)], [new(0, 1, Lowers: true), new(1, 0, Lowers: true)], 74),
        ["two units"] = ([new(1, 2), new(3, 4, Unit: 1)], [new(0, 0), new(1, 1)], 76),
        ["two units, one down"] = ([new(1, 2), new(3, 4, Unit: 1)], [new(0, 0, Version: 3, Next: 1, Lowers: true), new(1, 1)], 81),
        ["folder into file"] = ([new(0, 3), new(1, 0), new(2, 0)], [new(null, 0), new(1, null), new(2, null)], 43),
        ["chain"] = ([new(1, 0), new(2, 1), new(0, 2)], [new(0, 1), new(1, 2, Lowers: true)], 81),
        ["cycle"] = ([new(1, 3), new(2, 1), new(3, 2)], [new(0, 1, Lowers: true), new(1, 2, Lowers: true), new(2, 0, Lowers: true)], 193),
    };

    public static TheoryData<string> Kinds => [.. Shapes.Keys];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void No_order_of_events_loses_a_byte_or_leaves_the_server_above_the_disk(string kind)
    {
        // A batch of several files has as many orders with one act as one of a single file with two.
        int acts = Shapes[kind].Paths.Count(path => path.Stands != 0) > 1 ? 1 : 2;
        int states = Hold(kind,
            new() { Acts = acts, Crashes = 1 },
            new() { Acts = 1, Crashes = 1, Refusals = 1 },
            new() { Acts = 1, Crashes = 1, PowerCuts = true },
            new() { Acts = acts, Crashes = 1, Holds = true },
            new() { Acts = acts, Crashes = 1, Folders = true },
            new() { Acts = acts, Crashes = 1, Client = OtherClient.AnotherVersion },
            new() { Acts = acts, Crashes = 1, Client = OtherClient.AnotherVersionThere },
            new() { Acts = acts, Crashes = 1, Client = OtherClient.TheSame },
            new() { Acts = 1, Crashes = 2, Links = true });
        Assert.InRange(states / 1000.0, Shapes[kind].Thousands / 2.0, Shapes[kind].Thousands * 2.0);
    }

    /// <summary>Some ten million states, half a minute: run by name after a change to <see cref="LandingRun"/>.</summary>
    [Theory(Explicit = true)]
    [MemberData(nameof(Kinds))]
    public void Nor_does_any_order_of_more_events_at_once(string kind) =>
        Hold(kind,
            new() { Acts = 2, Crashes = 2, Refusals = 1 },
            new() { Acts = 1, Crashes = 2, Refusals = 2 },
            new() { Acts = 2, Crashes = 2, PowerCuts = true },
            new() { Acts = 1, Crashes = 1, Refusals = 1, PowerCuts = true, Links = true },
            new() { Acts = 2, Crashes = 1, Refusals = 1, Holds = true },
            new() { Acts = 2, Crashes = 1, Refusals = 1, Folders = true },
            new() { Acts = 2, Crashes = 1, Refusals = 1, Client = OtherClient.AnotherVersion },
            new() { Acts = 2, Crashes = 1, Refusals = 1, Client = OtherClient.AnotherVersionThere },
            new() { Acts = 2, Crashes = 1, Refusals = 1, Client = OtherClient.TheSame },
            new() { Acts = 2, Crashes = 1, Refusals = 1, Client = OtherClient.TheSame, RowsByPath = true },
            new() { Acts = 2, Crashes = 2, Holds = true, Links = true });

    private int Hold(string kind, params ReadOnlySpan<LandingEvents> worlds)
    {
        int states = 0;
        foreach (LandingEvents events in worlds)
        {
            LandingModel model = new([.. Shapes[kind].Paths], [.. Shapes[kind].Rows], events);
            BrokenRule? broken = model.Broken();
            Assert.True(broken is null, $"{kind}, {events}: {broken?.Rule}: {broken?.Told}");
            states += model.States;
        }
        output.WriteLine($"{kind}: {states} states");
        return states;
    }

    /// <summary>Keeps the model honest: what a landing without one of its rules does is found, as a break of what the rule is for.</summary>
    [Fact]
    public void Each_rule_of_the_landing_is_needed()
    {
        LandingEvents acts = new() { Acts = 2, Crashes = 1 };
        LandingEvents refusal = new() { Acts = 1, Crashes = 1, Refusals = 1 };
        LandingEvents powerCut = new() { Acts = 1, Crashes = 1, PowerCuts = true };
        (LandingFaults Without, string Kind, LandingEvents Events, LandingRule Broken)[] cases =
        [
            (LandingFaults.Overwrites, "new", acts, LandingRule.NewestStands),
            (LandingFaults.ProvesNothing, "replaced", acts, LandingRule.NewestStands),
            (LandingFaults.DeletesUnseen, "replaced", acts, LandingRule.NoByteIsLost),
            (LandingFaults.DeletesAsSeen, "replaced", acts, LandingRule.NoByteIsLost),
            (LandingFaults.FlushesNothing, "going down", powerCut, LandingRule.NothingIsMissing),
            (LandingFaults.FlushesNothing, "replaced", powerCut, LandingRule.ServerIsNotAbove),
            (LandingFaults.TellsUnseen, "replaced", acts, LandingRule.ServerIsNotAbove),
            (LandingFaults.TellsOnce, "replaced", acts, LandingRule.ServerIsNotAbove),
            (LandingFaults.AsksNothing, "replaced", acts, LandingRule.ServerIsNotAbove),
            (LandingFaults.WithdrawsNothing, "moved", powerCut, LandingRule.LandedOrAsItWas),
            (LandingFaults.WithdrawsOthers, "swapped", acts with { Client = OtherClient.TheSame }, LandingRule.NewestStands),
            (LandingFaults.StartsAnew, "replaced", refusal, LandingRule.NothingIsMissing),
            (LandingFaults.TakesAwayForGone, "replaced", refusal, LandingRule.NothingIsLeft),
            (LandingFaults.DeletesLast, "moved along", acts with { Folders = true }, LandingRule.NoByteIsLost),
        ];
        foreach ((LandingFaults without, string kind, LandingEvents events, LandingRule rule) in cases)
        {
            BrokenRule? broken = new LandingModel([.. Shapes[kind].Paths], [.. Shapes[kind].Rows], events, without).Broken();
            Assert.True(broken?.Rule == rule, $"{without} in {kind} breaks {broken?.Rule.ToString() ?? "nothing"}, and was to break {rule}: {broken?.Told}");
        }
    }

    /// <summary>A landing that doesn't lower a row first leaves the server above the disk until it tells it, and for good where
    /// it never comes to that.</summary>
    [Theory]
    [InlineData("going down")]
    [InlineData("in the way")]
    [InlineData("swapped")]
    [InlineData("chain")]
    public void What_goes_down_or_gives_its_place_to_another_must_be_lowered_first(string kind)
    {
        ModelRow[] rows = [.. Shapes[kind].Rows.Select(row => row with { Lowers = false })];
        BrokenRule? broken = new LandingModel([.. Shapes[kind].Paths], [.. rows], new()).Broken();
        Assert.Equal(LandingRule.ServerIsNotAbove, broken?.Rule);
    }
}

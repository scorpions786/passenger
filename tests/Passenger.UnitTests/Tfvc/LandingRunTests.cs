using System.Collections.Immutable;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>What a batch's run costs, whatever its steps come to, which <see cref="LandingModelTests"/> holds.</summary>
public sealed class LandingRunTests
{
    /// <summary>A folder moved with all its files is one unit, however many they are: each step may cost no more the more
    /// there are.</summary>
    [Fact]
    public void A_step_costs_no_more_in_a_large_unit()
    {
        _ = Cost(16);
        (long small, int few) = Cost(250);
        (long large, int many) = Cost(1000);
        Assert.InRange(many, few * 3, few * 5);
        Assert.True(large < small * 6, $"A unit of 1,000 files allocates {large} bytes and one of 250 {small}: its files cost more the more there are");
    }

    private static (long Bytes, int Steps) Cost(int files)
    {
        LandingShape shape = new([.. Enumerable.Range(0, files).Select(_ => new LandingPath(0, Before: true, After: true))], [.. Enumerable.Range(0, files).Select(file => new LandingRow(file, file))]);
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        LandingRun run = LandingRun.Start(shape);
        int steps = 0;
        while (!run.IsOver)
        {
            Assert.False(run.IsStopped, $"The run stopped in {run.Phase}");
            run = run.Take(Answer(run, run.Next()));
            steps++;
        }
        return (GC.GetAllocatedBytesForCurrentThread() - before, steps);
    }

    /// <summary>Each step as it goes where nothing is in the way.</summary>
    private static LandingAnswer Answer(LandingRun run, LandingStep step) => step.Verb switch
    {
        LandingVerb.Look => new LandingAnswer(LandingSaid.Done, step.Name switch
        {
            LandingName.Aside => LandingHolds.Before,
            LandingName.Place => LandingHolds.After,
            _ => LandingHolds.Nothing,
        }),
        LandingVerb.Tell => new LandingAnswer(LandingSaid.Done, Rows: run.Wanted),
        _ => new LandingAnswer(LandingSaid.Done),
    };
}

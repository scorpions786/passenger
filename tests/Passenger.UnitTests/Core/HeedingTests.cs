using System.IO.Pipelines;
using Passenger.Core;

namespace Passenger.UnitTests.Core;

/// <summary>A stream given up on once it falls silent (<see cref="Streams.Heeding"/>).</summary>
public class HeedingTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_comes_in_time_is_read_to_its_end()
    {
        Pipe pipe = new();
        await using Stream heeding = Heeding(pipe, TimeSpan.FromDays(1), Cancel);
        await pipe.Writer.WriteAsync(new byte[] { 1, 2 }, Cancel);
        byte[] read = new byte[8];

        Assert.Equal(2, await heeding.ReadAsync(read, Cancel));
        await pipe.Writer.WriteAsync(new byte[] { 3 }, Cancel);
        Assert.Equal(1, await heeding.ReadAsync(read, Cancel));
        await pipe.Writer.CompleteAsync();
        Assert.Equal(0, await heeding.ReadAsync(read, Cancel));
    }

    [Fact]
    public async Task Silence_is_the_failure_given_for_it_and_giving_up_is_not()
    {
        await using Stream silent = Heeding(new Pipe(), TimeSpan.Zero, Cancel);
        await Assert.ThrowsAsync<TimeoutException>(() => silent.ReadAsync(new byte[1], Cancel).AsTask());

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        await using Stream stopped = Heeding(new Pipe(), TimeSpan.FromDays(1), stop.Token);
        Task<int> reading = stopped.ReadAsync(new byte[1], Cancel).AsTask();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    [Fact]
    public async Task What_ends_the_reading_for_everyone_is_its_own_failure()
    {
        using CancellationTokenSource ended = new();
        await using Stream reading = Streams.Heeding(new Pipe().Reader.AsStream(), TimeSpan.FromDays(1), () => new TimeoutException(), Cancel, ended.Token);
        Task<int> read = reading.ReadAsync(new byte[1], Cancel).AsTask();
        await ended.CancelAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => read);
    }

    private static Stream Heeding(Pipe pipe, TimeSpan silence, CancellationToken cancel) =>
        Streams.Heeding(pipe.Reader.AsStream(), silence, () => new TimeoutException(), cancel);
}

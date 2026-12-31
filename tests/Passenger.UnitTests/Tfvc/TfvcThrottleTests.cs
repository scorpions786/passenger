using System.Net;
using System.Net.Http.Headers;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>How a TFVC server's asking to be left alone is kept (<see cref="TfvcThrottle"/>), on a clock the test moves.</summary>
public class TfvcThrottleTests
{
    private readonly Clock clock = new();

    [Fact]
    public void A_wait_is_taken_from_any_answer_by_its_length_or_its_moment_on_the_servers_clock() => Cases.Each<(RetryConditionHeaderValue? Wait, TimeSpan Left)>(
    [
        (null, TimeSpan.Zero),
        (new RetryConditionHeaderValue(TimeSpan.FromSeconds(30)), TimeSpan.FromSeconds(30)),
        // The server's clock is a day off this one's.
        (new RetryConditionHeaderValue(clock.GetUtcNow().AddDays(1).AddSeconds(20)), TimeSpan.FromSeconds(20)),
        (new RetryConditionHeaderValue(clock.GetUtcNow().AddDays(1).AddSeconds(-20)), TimeSpan.Zero),
    ], row =>
    {
        TfvcThrottle throttle = new(clock);
        using HttpResponseMessage answer = new(HttpStatusCode.OK);
        answer.Headers.Date = clock.GetUtcNow().AddDays(1);
        answer.Headers.RetryAfter = row.Wait;

        throttle.Heard(answer);

        Assert.Equal(row.Left, throttle.Left());
    }, row => $"{row.Wait}");

    [Fact]
    public async Task A_request_goes_once_the_longest_wait_asked_for_is_over()
    {
        TfvcThrottle throttle = new(clock);
        throttle.Guess(TimeSpan.FromSeconds(2));
        Assert.True(throttle.IsGuess, "A wait no server named would be told as the server's");
        throttle.Hold(TimeSpan.FromSeconds(40));
        throttle.Hold(TimeSpan.FromSeconds(10));
        throttle.Guess(TimeSpan.FromSeconds(10));
        Assert.False(throttle.IsGuess, "A wait the server named is lost to a shorter guess");

        Task<bool> passed = throttle.PassAsync(TestContext.Current.CancellationToken).AsTask();
        clock.Move(TimeSpan.FromSeconds(39));
        Assert.False(passed.IsCompleted, "A request went before the server's time was up");
        clock.Move(TimeSpan.FromSeconds(1));

        Assert.True(await passed);
        Assert.Equal(TimeSpan.Zero, throttle.Left());
        Assert.True(await throttle.PassAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_wait_past_the_longest_is_told_at_once_and_a_wait_can_be_given_up()
    {
        TfvcThrottle throttle = new(clock);
        throttle.Hold(TfvcThrottle.Longest + TimeSpan.FromSeconds(1));
        Assert.False(await throttle.PassAsync(TestContext.Current.CancellationToken));

        clock.Move(TimeSpan.FromSeconds(2));
        using CancellationTokenSource stop = new();
        Task<bool> waits = throttle.PassAsync(stop.Token).AsTask();
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waits);
    }

    /// <summary>A clock that stands until it is moved, its timers going off as it passes them.</summary>
    private sealed class Clock : TimeProvider
    {
        private readonly List<Timer> timers = [];
        private DateTimeOffset now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => now;

        public override long GetTimestamp() => now.UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer timer = new(this, callback, state);
            timer.Change(dueTime, period);
            timers.Add(timer);
            return timer;
        }

        public void Move(TimeSpan by)
        {
            now += by;
            foreach (Timer timer in timers.ToArray())
            {
                timer.Passed();
            }
        }

        private sealed class Timer(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? due;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                return true;
            }

            public void Passed()
            {
                if (due <= clock.now)
                {
                    due = null;
                    callback(state);
                }
            }

            public void Dispose() => due = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

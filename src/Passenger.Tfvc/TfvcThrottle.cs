using System.Net.Http.Headers;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>How long a server asks to be left alone, heard on every answer, a success too (Azure DevOps Services slows a
/// person down before it refuses them), and kept by every request of its connection.</summary>
internal sealed class TfvcThrottle(TimeProvider clock)
{
    /// <summary>The longest a request waits its turn; past it the wait is the person's to know of.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(5);

    private readonly Lock gate = new();
    private long until;
    private bool asked;
    private bool guessed;

    /// <summary>Whether the wait is none the server named.</summary>
    public bool IsGuess
    {
        get
        {
            lock (gate)
            {
                return guessed;
            }
        }
    }

    /// <summary>Takes in how long an answer asks to be left alone.</summary>
    public void Heard(HttpResponseMessage answer)
    {
        if (answer.Headers.RetryAfter is { } wait && Of(wait, answer.Headers.Date) is { } left && left > TimeSpan.Zero)
        {
            Hold(left);
        }
    }

    /// <summary>Lets no request go for a while; a longer one asked for before stands.</summary>
    public void Hold(TimeSpan wait) => Hold(wait, guess: false);

    /// <summary>As <see cref="Hold(TimeSpan)"/>, for a server that wants to be left alone and doesn't say how long.</summary>
    public void Guess(TimeSpan wait) => Hold(wait, guess: true);

    private void Hold(TimeSpan wait, bool guess)
    {
        lock (gate)
        {
            long ends = clock.GetTimestamp() + (long)(Math.Min(wait.TotalSeconds, TimeSpan.FromDays(1).TotalSeconds) * clock.TimestampFrequency);
            if (asked && ends <= until)
            {
                return;
            }
            (until, asked, guessed) = (ends, true, guess);
        }
    }

    /// <summary>What is left of the wait; zero where a request may go.</summary>
    public TimeSpan Left()
    {
        lock (gate)
        {
            TimeSpan left = asked ? clock.GetElapsedTime(clock.GetTimestamp(), until) : TimeSpan.Zero;
            asked = left > TimeSpan.Zero;
            return asked ? left : TimeSpan.Zero;
        }
    }

    /// <summary>Waits until a request may go: true at once, or once the wait is over; false where it is past
    /// <see cref="Longest"/>, unwaited.</summary>
    public async ValueTask<bool> PassAsync(CancellationToken cancel)
    {
        while (Left() is { } left && left > TimeSpan.Zero)
        {
            if (left > Longest)
            {
                return false;
            }
            await Task.Delay(left, clock, cancel).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>A moment is told against the server's own clock, which may not be this machine's.</summary>
    private TimeSpan? Of(RetryConditionHeaderValue wait, DateTimeOffset? now) => wait.Delta ?? (wait.Date - (now ?? clock.GetUtcNow()));
}

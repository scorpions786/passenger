using System.Text;

namespace Passenger.Tests.Tfvc;

/// <summary>What a test plans for the requests to come: an answer held, a connection dropped, another answer.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>What a plan names for the next whole logon refused, whatever its request asks: its refusal held, or lost.</summary>
    public const string RefusedSignIn = "a refused sign-in";

    private readonly Dictionary<string, Queue<Planned>> plans = new(StringComparer.Ordinal);
    private readonly List<StandInFailure> failuresPlanned = [];

    /// <summary>Whether the server is away until this is false again: each connection is closed at its request, which is
    /// counted and neither done nor held to a sign-in, and what is planned waits.</summary>
    public bool Away
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    }

    /// <summary>Holds the next answer of an operation, which is done first, until disposed.</summary>
    public StandInHeldAnswer Hold(string operation)
    {
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return new StandInHeldAnswer(Hold(operation, released.Task), released);
    }

    /// <summary>Holds the next answer of an operation, which is done first, until the task ends. The task given back ends as
    /// the operation is done and its answer held.</summary>
    public Task Hold(string operation, Task until)
    {
        Planned planned = new() { Until = until };
        Plan(operation, planned);
        return planned.Reached.Task;
    }

    /// <summary>Drops the connection of an operation's next request, instead of doing it or once it is done: the lost answer.
    /// .NET's client asks again by itself, unsaid, for a request without a body whose kept connection goes: a download.</summary>
    public void Drop(string operation, StandInDrop when) => Plan(operation, new Planned { Drops = when });

    /// <summary>The same once the task ends, the operation done: the task given back ends as it is.</summary>
    public Task Drop(string operation, StandInDrop when, Task until)
    {
        Planned planned = new() { Drops = when, Until = until };
        Plan(operation, planned);
        return planned.Reached.Task;
    }

    /// <summary>Answers an operation's next request with this, in place of doing it: a proxy's page, a server too busy.</summary>
    public void AnswerOnce(string operation, int status, string body = "", string? type = null, params (string Name, string Value)[] headers) =>
        AnswerOnce(operation, status, Encoding.UTF8.GetBytes(body), type, headers);

    /// <summary>The same with bytes: a file that comes other than it was.</summary>
    public void AnswerOnce(string operation, int status, byte[] body, string? type = null, params (string Name, string Value)[] headers) =>
        Plan(operation, new Planned { Instead = new Reply(status, type, body, Lines(headers)) });

    /// <summary>Answers an operation's next request with a fault, in place of doing it: an exception by its name, with the
    /// properties TEE reads (texts, whole numbers, true or false, lists of texts).</summary>
    public void FaultOnce(string operation, string name, string message, params (string Name, object Value)[] properties) =>
        Plan(operation, new Planned { Instead = Fault(name, message, properties) });

    /// <summary>Adds headers to the next answer of an operation, which is done as ever.</summary>
    public void AddHeaders(string operation, params (string Name, string Value)[] headers) => Plan(operation, new Planned { Headers = Lines(headers) });

    /// <summary>Refuses an item in the next request that would pend, undo or check in its change: a failure in an answer
    /// that is otherwise given, for a refusal whose name TEE doesn't tell.</summary>
    public void Refuse(StandInFailure failure)
    {
        lock (gate)
        {
            failuresPlanned.Add(failure);
        }
    }

    private void Plan(string operation, Planned planned)
    {
        lock (gate)
        {
            if (!plans.TryGetValue(operation, out Queue<Planned>? queue))
            {
                plans[operation] = queue = new Queue<Planned>();
            }
            queue.Enqueue(planned);
        }
    }

    private Planned? TakePlanned(string operation)
    {
        lock (gate)
        {
            return plans.TryGetValue(operation, out Queue<Planned>? queue) && queue.TryDequeue(out Planned? planned) ? planned : null;
        }
    }

    /// <summary>The refusal planned for an item in an operation, used up.</summary>
    private StandInFailure? TakeFailure(string operation, string serverPath)
    {
        int at = failuresPlanned.FindIndex(failure => failure.Operation == operation && StandInPaths.Same(failure.ServerPath, serverPath));
        if (at < 0)
        {
            return null;
        }
        StandInFailure failure = failuresPlanned[at];
        failuresPlanned.RemoveAt(at);
        return failure;
    }

    private static string Lines((string Name, string Value)[] headers) => string.Concat(headers.Select(header => $"{header.Name}: {header.Value}\r\n"));

    /// <summary>What a test planned and nothing met: it checked something else than it says.</summary>
    private IEnumerable<string> Unmet() =>
    [
        .. plans.SelectMany(plan => plan.Value.Select(_ => $"planned for the next {(plan.Key.Length == 0 ? "request of no operation" : plan.Key)}, which never came")),
        .. failuresPlanned.Select(failure => $"refused in {failure.Operation}, where nothing asked for {failure.ServerPath}"),
        .. expected.Where(start => !notModelled.Exists(what => what.StartsWith(start, StringComparison.Ordinal))).Select(start => $"expected as not modelled, and never asked for: {start}"),
    ];

    /// <summary>What happens to one request to come.</summary>
    private sealed class Planned
    {
        public Reply? Instead { get; init; }

        public StandInDrop? Drops { get; init; }

        public Task? Until { get; init; }

        public string? Headers { get; init; }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>When a connection is dropped.</summary>
public enum StandInDrop
{
    /// <summary>Before the operation is done.</summary>
    Before,

    /// <summary>Once it is done, before a byte of its answer.</summary>
    After,

    /// <summary>Once it is done, halfway through its answer.</summary>
    Partway,
}

/// <summary>An answer held back: reached once the operation is done, sent as this is disposed.</summary>
public sealed class StandInHeldAnswer : IDisposable
{
    private readonly TaskCompletionSource released;

    internal StandInHeldAnswer(Task reached, TaskCompletionSource released) => (Reached, this.released) = (reached, released);

    public Task Reached { get; }

    public void Dispose() => released.TrySetResult();
}

/// <summary>A refusal of one item in an answer that is otherwise given.</summary>
/// <param name="Operation">PendChanges, UndoPendingChanges or CheckIn.</param>
/// <param name="Code">The name of its exception, "ItemNotFoundException".</param>
/// <param name="AsConflict">Whether a check-in tells it among its conflicts, not its failures.</param>
public sealed record StandInFailure(string Operation, string ServerPath, string Code, string Message, string Severity = "Error", bool AsConflict = false);

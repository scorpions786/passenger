using System.Collections.Immutable;
using System.Diagnostics;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>The journal's two locks run through every order of events: two operations and a check-out of one file, each of
/// which may fail or have its process killed at any step. What the journal says comes from <see cref="JournalState"/>. An
/// operation holds the workspace's lock to its end and the journal's for one line; a check-out waits holding nothing, and
/// tries for the workspace's lock each time it looks, as nobody else may be left to settle the claim it waits for.</summary>
public sealed class JournalLocksModelTests(ITestOutputHelper output)
{
    /// <summary>Where somebody is. Those before <see cref="Begins"/> need the journal's lock: first it is taken, then the step done and it let go.</summary>
    private enum At
    {
        Looks,
        Stages,
        Claims,
        Lands,
        Closes,
        Asks,
        Finds,
        Begins,
        Moves,
        Tells,
        Ends,
        Tries,
        LetsGo,
        Over,
        Dead,
    }

    /// <summary>A rule of the locks broken on purpose.</summary>
    public enum Fault
    {
        None,
        CheckOutTriesForTheWorkspaceNever,
        CheckOutIgnoresClaims,
        ClaimIgnoresEdits,
        WorkspaceIsLetGoBeforeItLanded,
        ClaimIsSettledWithoutTheWorkspace,
    }

    private readonly record struct Actor(At At, bool HasJournal = false, string Batch = "", bool IsOwn = false);

    /// <summary>One instant; the locks as the one who holds them, -1 for nobody.</summary>
    private readonly record struct Instant(Actor First, Actor Second, Actor CheckOut, int Workspace, int Journal, string Lines, int Kills, int Failures)
    {
        public Actor this[int who] => who switch { 0 => First, 1 => Second, _ => CheckOut };

        public Instant With(int who, Actor actor) => who switch { 0 => this with { First = actor }, 1 => this with { Second = actor }, _ => this with { CheckOut = actor } };
    }

    private const int CheckOut = 2;
    private static readonly string File = PathNames.Canonical(Path.Join(Path.GetTempPath(), "a.cs"));

    private readonly Dictionary<string, JournalState> journals = new() { [""] = JournalState.Empty.With(new BegunLine(JournalText.Form, "log", Guid.Empty, "shop", "jane")) };

    [Fact]
    public void No_order_of_events_lets_two_change_a_file_or_leaves_one_waiting()
    {
        (string? broken, int states) = Run(Fault.None);
        output.WriteLine($"{states} states");
        Assert.True(broken is null, broken);
        Assert.InRange(states, 2_000, 9_000);
    }

    [Theory]
    [InlineData(Fault.CheckOutTriesForTheWorkspaceNever)]
    [InlineData(Fault.CheckOutIgnoresClaims)]
    [InlineData(Fault.ClaimIgnoresEdits)]
    [InlineData(Fault.WorkspaceIsLetGoBeforeItLanded)]
    [InlineData(Fault.ClaimIsSettledWithoutTheWorkspace)]
    public void Each_rule_of_the_locks_is_needed(Fault fault)
    {
        string? broken = Run(fault).Broken;
        output.WriteLine($"{fault}: {broken}");
        Assert.NotNull(broken);
    }

    /// <summary>Every instant there can be, and why one breaks a rule: two at the files at once, a file changed that is checked
    /// out, a claim left by one that ended well, or somebody who never ends though nothing more goes wrong.</summary>
    private (string? Broken, int States) Run(Fault fault)
    {
        List<Instant> states = [new(new(At.Begins), new(At.Begins), new(At.Asks), -1, -1, "", Kills: 2, Failures: 1)];
        Dictionary<Instant, int> ids = new() { [states[0]] = 0 };
        List<(int From, int To)> ways = [];
        for (int at = 0; at < states.Count; at++)
        {
            if (WhyBroken(states[at]) is { } broken)
            {
                return ($"{broken}: {states[at]}", states.Count);
            }
            foreach ((Instant next, bool isGood) in Next(states[at], fault))
            {
                if (!ids.TryGetValue(next, out int id))
                {
                    id = states.Count;
                    states.Add(next);
                    ids.Add(next, id);
                }
                if (isGood)
                {
                    ways.Add((at, id));
                }
            }
        }
        bool[] ends = [.. states.Select(state => Enumerable.Range(0, 3).All(who => state[who].At is At.Over or At.Dead))];
        ILookup<int, int> into = ways.ToLookup(way => way.To, way => way.From);
        Stack<int> reached = new(Enumerable.Range(0, states.Count).Where(at => ends[at]));
        while (reached.TryPop(out int at))
        {
            foreach (int from in into[at].Where(from => !ends[from]))
            {
                ends[from] = true;
                reached.Push(from);
            }
        }
        int stuck = Array.IndexOf(ends, false);
        return (stuck < 0 ? null : $"somebody waits for ever: {states[stuck]}", states.Count);
    }

    private string? WhyBroken(Instant now)
    {
        Actor[] moving = [.. Enumerable.Range(0, 3).Select(who => now[who]).Where(actor => actor.At == At.Moves)];
        return moving.Length > 1 ? "two change the files at once"
            : moving.Length == 1 && !journals[now.Lines].Edits.IsEmpty ? "a file is changed that is checked out"
            : Enumerable.Range(0, 2).Any(who => now[who].At == At.Ends) && now.Failures == 1 && journals[now.Lines].Open.Any() ? "an operation ends well and leaves something open"
            : null;
    }

    private IEnumerable<(Instant Next, bool IsGood)> Next(Instant now, Fault fault)
    {
        for (int who = 0; who < 3; who++)
        {
            Actor actor = now[who];
            if (actor.At is At.Over or At.Dead)
            {
                continue;
            }
            if (Step(now, who, actor, fault) is { } next)
            {
                yield return (next, true);
            }
            if (now.Kills > 0)
            {
                // The system lets go of a dead process's locks.
                yield return (now.With(who, new Actor(At.Dead)) with { Kills = now.Kills - 1, Workspace = now.Workspace == who ? -1 : now.Workspace, Journal = now.Journal == who ? -1 : now.Journal }, false);
            }
            if (now.Failures > 0 && now.Workspace == who)
            {
                yield return (now.With(who, new Actor(who == CheckOut ? At.LetsGo : At.Ends)) with { Failures = now.Failures - 1, Journal = now.Journal == who ? -1 : now.Journal }, false);
            }
        }
    }

    /// <summary>What somebody does next; null while they wait.</summary>
    private Instant? Step(Instant now, int who, Actor actor, Fault fault)
    {
        if (actor.At < At.Begins && !actor.HasJournal)
        {
            return now.Journal == -1 ? now.With(who, actor with { HasJournal = true }) with { Journal = who } : null;
        }
        JournalState journal = journals[now.Lines];
        Instant free = now with { Journal = now.Journal == who ? -1 : now.Journal };
        Instant Goes(At at, string? batch = null, bool? isOwn = null) => free.With(who, new Actor(at, false, batch ?? actor.Batch, isOwn ?? actor.IsOwn));
        Instant Writes(JournalLine line, At at, string? batch = null, bool? isOwn = null) => Goes(at, batch, isOwn) with { Lines = With(now.Lines, line) };
        switch (actor.At)
        {
            case At.Begins:
                return now.Workspace == -1 ? Goes(At.Looks) with { Workspace = who } : null;
            case At.Looks:
                return journal.Open.FirstOrDefault() is { } left ? Goes(left.Last == LandingLine.Claim ? At.Moves : At.Tells, left.Id, false) : Goes(At.Stages);
            case At.Stages:
                string id = $"{who}";
                return Writes(new StageLine(id, [], [new JournalPath(File, 0, 0) { After = new(default(Md5), true) }], []), At.Claims, id, true);
            case At.Claims:
                bool isLeft = fault != Fault.ClaimIgnoresEdits && journal.EditedIn(journal.Batch(actor.Batch)!)[0];
                return isLeft ? Goes(At.Closes) : Writes(new ClaimLine(actor.Batch, [], []), At.Moves);
            case At.Moves:
                return fault == Fault.WorkspaceIsLetGoBeforeItLanded && who != CheckOut ? Goes(At.Lands) with { Workspace = -1 } : Goes(At.Lands);
            case At.Lands:
                // Somebody else may have settled it, where a rule is broken.
                bool isClaimed = journal.Batch(actor.Batch)?.Last == LandingLine.Claim;
                At then = who == CheckOut ? At.LetsGo : At.Tells;
                return isClaimed ? Writes(new LandedLine(actor.Batch, [], []), then) : Goes(then);
            case At.Tells:
                return Goes(At.Closes);
            case At.Closes:
                return Writes(new DoneLine(actor.Batch, []), actor.IsOwn ? At.Ends : At.Looks);
            case At.Ends:
                return Goes(At.Over, "") with { Workspace = now.Workspace == who ? -1 : now.Workspace };
            case At.Asks:
                return journal.ClaimOf(File) is null || fault == Fault.CheckOutIgnoresClaims ? Writes(new EditLine([new EditedPath(File, "$/a.cs", 1, 1, null)]), At.Over) : Goes(At.Tries);
            case At.Tries:
                return fault == Fault.ClaimIsSettledWithoutTheWorkspace ? Goes(At.Finds)
                    : now.Workspace == -1 && fault != Fault.CheckOutTriesForTheWorkspaceNever ? Goes(At.Finds) with { Workspace = who } : Goes(At.Asks);
            case At.Finds:
                return journal.ClaimOf(File) is { } claim ? Goes(At.Moves, claim.Id) : Goes(At.LetsGo);
            case At.LetsGo:
                return Goes(At.Asks, "") with { Workspace = now.Workspace == who ? -1 : now.Workspace };
            default:
                throw new UnreachableException();
        }
    }

    private string With(string lines, JournalLine line)
    {
        string key = $"{lines} {line switch { BatchLine of => $"{of.GetType().Name[0]}{of.Id}", _ => "E" }}";
        if (!journals.ContainsKey(key))
        {
            journals.Add(key, journals[lines].With(line));
        }
        return key;
    }
}

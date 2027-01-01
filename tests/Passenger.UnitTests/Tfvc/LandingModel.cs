using System.Collections.Immutable;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>How many of each event may come, at any instant, while a batch lands.</summary>
internal sealed record LandingEvents
{
    /// <summary>What other programs do: an edit begun and ended, a delete, a get by another client.</summary>
    public int Acts { get; init; }

    /// <summary>The process ends, or with <see cref="PowerCuts"/> the machine does.</summary>
    public int Crashes { get; init; }

    /// <summary>A step is refused, or the answer to a request never comes.</summary>
    public int Refusals { get; init; }

    public bool PowerCuts { get; init; }

    /// <summary>Whether a program that has a file open keeps it from being renamed and deleted, as on Windows.</summary>
    public bool Holds { get; init; }

    /// <summary>Whether a program may take a folder away with all that is in it, the landing's own files too.</summary>
    public bool Folders { get; init; }

    /// <summary>Whether a rename is a second name given and the first taken, as where no other leaves what stands there.</summary>
    public bool Links { get; init; }

    public OtherClient Client { get; init; }

    /// <summary>Whether the server knows an item by where it stands, so that a file said to be gone takes along whatever
    /// stands there now.</summary>
    public bool RowsByPath { get; init; }
}

/// <summary>Which version a second TFVC client gets in the same workspace.</summary>
internal enum OtherClient
{
    None,
    AnotherVersion,

    /// <summary>Another version too, where the landing is to put the item.</summary>
    AnotherVersionThere,
    TheSame,
}

/// <summary>What a path holds as the landing starts and is to hold, each a number from 1 to 4; 0 for no file.</summary>
/// <param name="IsServers">Whether the server has what stands there; where it hasn't, nor has it what goes along with a move.</param>
/// <param name="IsThere">Whether it holds the latter already, which the plan, by its mark alone, didn't see.</param>
internal readonly record struct ModelPath(int Stands, int Meant, int Unit = 0, bool IsServers = true, bool IsThere = false);

/// <summary>An item and the version it goes from and to.</summary>
internal readonly record struct ModelRow(int? From, int? To, int Version = 1, int Next = 3, bool Lowers = false);

/// <summary>What holds however a landing goes.</summary>
internal enum LandingRule
{
    /// <summary>A file the landing deletes is one the server has or that is kept, but for what a program has yet to write
    /// through a handle it still has.</summary>
    NoByteIsLost,

    /// <summary>The server believes no version above the one a text is or was made from: a check-in would undo unseen what
    /// came between. Only a program that writes after the last look and tells nobody may make it so.</summary>
    ServerIsNotAbove,

    /// <summary>What another program last left in a place stands there in the end.</summary>
    NewestStands,
    PlacesAreLeft,
    NothingIsMissing,

    /// <summary>None of the landing's own files is left that the journal doesn't name.</summary>
    NothingIsLeft,

    /// <summary>What another client has and told the server of is the workspace's for as long as it stands there.</summary>
    OthersStay,

    /// <summary>Crashes and lost answers alone leave each unit, disk and server, landed whole or as it was.</summary>
    LandedOrAsItWas,
    ComesToRest,
}

/// <summary>A rule that doesn't hold, and the shortest way there.</summary>
internal sealed record BrokenRule(LandingRule Rule, string Told);

/// <summary>A landing run through every order of events that a few acts, crashes and refusals allow. The machine is the
/// product's own <see cref="LandingRun"/>; the world under it is a disk of a few names, a journal and a server's rows.
/// One state is one instant between two system calls. Each is looked at once, and what must hold is asked of it there, or
/// where nothing more is going on; a state that breaks a rule is told with the shortest way to it.</summary>
internal sealed partial class LandingModel
{
    private const int Dead = -1;
    private const int Quiet = -2;

    /// <summary>The contents that are no shape's: what other programs write, and what the second client gets.</summary>
    private const int FirstWritten = 5;
    private const int Gets = 7;

    private readonly ImmutableArray<ModelPath> paths;
    private readonly ImmutableArray<ModelRow> rows;
    private readonly LandingEvents events;
    private readonly LandingShape shape;
    private readonly LandingFaults faults;
    private readonly int servers;
    private readonly int onlyHere;

    private readonly List<LandingRun> runs = [];
    private readonly Dictionary<UInt128, int> runIds = [];
    private readonly Dictionary<(int Run, int Answer), int> taken = [];
    private readonly List<(int Before, ulong Disk)> pasts = [(0, 0)];
    private readonly Dictionary<(int Before, ulong Disk), int> pastIds = [];

    private readonly List<World> states = [];
    private readonly List<int> parents = [];
    private readonly Dictionary<World, int> ids = [];
    private readonly List<int> calm = [];
    private readonly List<(World World, string? Said)> next = [];
    private bool tells;

    public LandingModel(ImmutableArray<ModelPath> paths, ImmutableArray<ModelRow> rows, LandingEvents events, LandingFaults faults = LandingFaults.None)
    {
        (this.paths, this.rows, this.events, this.faults) = (paths, rows, events, faults);
        shape = new LandingShape(
            [.. paths.Select(path => new LandingPath(path.Unit, path.Stands != 0 && path.Stands != path.Meant, path.Meant != 0 && path.Stands != path.Meant, path.IsServers))],
            [.. rows.Select(row => new LandingRow(row.From, row.To, row.Lowers))]);
        servers = 1 << Gets;
        foreach (ModelPath path in paths)
        {
            servers |= (path.IsServers ? 1 << path.Stands : 0) | 1 << path.Meant;
        }
        onlyHere = paths.Where(path => !path.IsServers && paths.Any(other => other.Meant == path.Stands)).Aggregate(0, (all, path) => all | 1 << path.Stands);
        servers &= ~onlyHere;
    }

    public int States => states.Count;

    /// <summary>Runs every order of events, and answers what breaks a rule, told step by step; null where nothing does.</summary>
    public BrokenRule? Broken()
    {
        World start = new() { Run = IdOf(LandingRun.Start(shape)), Acts = events.Acts, Crashes = events.Crashes, Refusals = events.Refusals };
        for (int path = 0; path < paths.Length; path++)
        {
            start.Put(path, LandingName.Place, paths[path].IsThere ? paths[path].Meant : paths[path].Stands);
        }
        for (int row = 0; row < rows.Length; row++)
        {
            start.Row(row, rows[row].From is null ? RowStands.Gone : RowStands.From);
        }
        Found(start, -1);
        for (int at = 0; at < states.Count; at++)
        {
            if ((WhyBroken(states[at]) ?? Follow(at)) is { } broken)
            {
                return Told(at, broken);
            }
        }
        return Endless();
    }

    private BrokenRule? Follow(int at)
    {
        next.Clear();
        BrokenRule? broken = Steps(states[at]);
        for (int one = 0; one < next.Count; one++)
        {
            int id = Found(next[one].World, at);
            if (one == 0)
            {
                calm[at] = id;
            }
        }
        return broken;
    }

    private int Found(World world, int parent)
    {
        if (!ids.TryGetValue(world, out int id))
        {
            id = states.Count;
            ids.Add(world, id);
            states.Add(world);
            parents.Add(parent);
            calm.Add(-1);
        }
        return id;
    }

    /// <summary>Whether from some state the landing never comes to rest, though nothing more goes wrong.</summary>
    private BrokenRule? Endless()
    {
        byte[] ends = new byte[states.Count];
        List<int> way = [];
        for (int from = 0; from < states.Count; from++)
        {
            way.Clear();
            int at = from;
            for (; at >= 0 && ends[at] == 0; at = calm[at])
            {
                ends[at] = 1;
                way.Add(at);
            }
            if (at >= 0 && ends[at] == 1)
            {
                return Told(at, new(LandingRule.ComesToRest, "it never comes to rest"));
            }
            way.ForEach(one => ends[one] = 2);
        }
        return null;
    }

    private BrokenRule Told(int at, BrokenRule broken)
    {
        List<int> way = [];
        for (int one = at; one >= 0; one = parents[one])
        {
            way.Insert(0, one);
        }
        tells = true;
        List<string> said = [$"   start: {Shown(states[way[0]])}"];
        for (int one = 1; one < way.Count; one++)
        {
            next.Clear();
            Steps(states[way[one - 1]]);
            said.Add($"{one,3} {next.First(step => step.World == states[way[one]]).Said}: {Shown(states[way[one]])}");
        }
        tells = false;
        return broken with { Told = $"{broken.Told}, after {way.Count - 1} steps of {states.Count} states\n{string.Join("\n", said)}" };
    }

    private int IdOf(LandingRun run)
    {
        if (run.IsOver)
        {
            return Quiet;
        }
        if (run.IsStopped)
        {
            return Dead;
        }
        UInt128 key = Packed(run);
        if (!runIds.TryGetValue(key, out int id))
        {
            id = runs.Count;
            runs.Add(run);
            runIds.Add(key, id);
        }
        return id;
    }

    private static UInt128 Packed(LandingRun run)
    {
        UInt128 key = (UInt128)(ulong)run.Phase;
        int shift = 5;
        void Put(int value, int bits)
        {
            key |= (UInt128)(ulong)value << shift;
            shift += bits;
        }
        Put(run.At, 2);
        Put((int)run.Name, 2);
        Put(run.Tries, 3);
        Put((run.Resumed ? 1 : 0) | (run.Asks ? 2 : 0), 2);
        foreach (LandingFound found in run.Found)
        {
            Put((int)found.Place | (int)found.Staged << 3 | (int)found.Aside << 6, 9);
        }
        foreach (bool back in run.Backs.Concat(run.Untouched))
        {
            Put(back ? 1 : 0, 1);
        }
        for (int row = 0; row < run.Known.Length; row++)
        {
            Put((int)run.Known[row] | (int)run.Wanted[row] << 3, 6);
        }
        foreach ((int path, LandingName name) in run.Litter)
        {
            key |= UInt128.One << (shift + path * 3 + (int)name);
        }
        return key;
    }

    /// <summary>The run after an answer, worked out once for each.</summary>
    private int After(int run, LandingSaid said, LandingHolds holds = default, bool kept = false, int rowsAre = 0, int left = 0)
    {
        int answer = (int)said | (int)holds << 4 | (kept ? 1 : 0) << 7 | rowsAre << 8 | left << 17;
        if (!taken.TryGetValue((run, answer), out int after))
        {
            ImmutableArray<RowStands> server = [.. rows.Select((_, row) => (RowStands)(rowsAre >> (3 * row) & 7))];
            after = IdOf(runs[run].Take(new LandingAnswer(said, holds, kept, server, left == 0 ? default : Units(left))));
            taken.Add((run, answer), after);
        }
        return after;
    }
}

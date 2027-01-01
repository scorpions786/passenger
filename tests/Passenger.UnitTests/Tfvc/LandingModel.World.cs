using System.Collections.Immutable;
using System.Diagnostics;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>A rule of the landing broken on purpose, as the world under it would break it: each must be found.</summary>
internal enum LandingFaults
{
    None,

    /// <summary>A rename replaces what stands there.</summary>
    Overwrites,

    /// <summary>What was put aside is taken for what was to be replaced.</summary>
    ProvesNothing,

    /// <summary>A file is deleted without a look at what it holds.</summary>
    DeletesUnseen,

    /// <summary>A file is deleted as it was looked at, whatever was written to it since.</summary>
    DeletesAsSeen,

    /// <summary>The journal says a batch landed before the disk has it.</summary>
    FlushesNothing,

    /// <summary>A version is told without a look at what stands there.</summary>
    TellsUnseen,

    /// <summary>A version told is not looked at once more.</summary>
    TellsOnce,

    /// <summary>A landing that settles another's takes the server to have what it last had.</summary>
    AsksNothing,

    /// <summary>What was placed stays when its unit goes back.</summary>
    WithdrawsNothing,

    /// <summary>What another client put there is taken for what was placed.</summary>
    WithdrawsOthers,

    /// <summary>What was left is begun again instead of settled.</summary>
    StartsAnew,

    /// <summary>A file whose drive is away is taken to be gone.</summary>
    TakesAwayForGone,

    /// <summary>A copy of a text the server hasn't is taken for one the landing can bring again.</summary>
    DeletesLast,
}

internal sealed partial class LandingModel
{
    private static int Bits(ulong of, int at, int count) => (int)(of >> at) & ((1 << count) - 1);

    private static ulong With(ulong of, int at, int count, int value) => (of & ~(((1UL << count) - 1) << at)) | ((ulong)value << at);

    /// <summary>One instant, in 24 bytes: what each name holds, what is kept, the server's rows, the journal, who else is at
    /// work, how many events may still come, and where the landing is.</summary>
    private record struct World
    {
        private const int PathBits = 19;
        private const int AllPaths = 3 * PathBits;

        private ulong disk;
        private ulong rest;

        /// <summary>The run the landing is at, <see cref="Dead"/> while nobody settles what the journal has open, or <see cref="Quiet"/>.</summary>
        public int Run { get; set; }

        /// <summary>The disks there were since it last was made to keep its renames: one of them is what a power cut leaves.</summary>
        public int Past { get; set; }

        public readonly ulong Disk => disk & ((1UL << AllPaths) - 1);

        public void Cut(int path, ulong to) => disk = With(disk, path * PathBits, PathBits, Bits(to, path * PathBits, PathBits));

        public readonly int At(int path, LandingName name) => Bits(disk, path * PathBits + (int)name * 3, 3);

        public void Put(int path, LandingName name, int content) => disk = With(disk, path * PathBits + (int)name * 3, 3, content);

        /// <summary>What another program last left at a path: what it wrote, or 1 where it deleted it.</summary>
        public readonly int Newest(int path) => Bits(disk, path * PathBits + 12, 3);

        public void Newest(int path, int content) => disk = With(disk, path * PathBits + 12, 3, content);

        /// <summary>Whether another program wrote a file since the landing last looked at it; never one being written.</summary>
        public readonly bool Unseen(int path, LandingName name) => Bits(disk, path * PathBits + 14 + (int)name, 1) != 0;

        public void Unseen(int path, LandingName name, bool isSo) => disk = With(disk, path * PathBits + 14 + (int)name, 1, isSo ? 1 : 0);

        /// <summary>Whether the staged name and the place are one file.</summary>
        public readonly bool Linked(int path) => Bits(disk, path * PathBits + 18, 1) != 0;

        public void Linked(int path, bool isSo) => disk = With(disk, path * PathBits + 18, 1, isSo ? 1 : 0);

        public readonly bool Kept(int content) => Bits(disk, AllPaths + content - 1, 1) != 0;

        public void Keep(int content) => disk = With(disk, AllPaths + content - 1, 1, 1);

        public readonly RowStands Row(int row) => (RowStands)Bits(rest, 52 + row * 3, 3);

        public void Row(int row, RowStands stands) => rest = With(rest, 52 + row * 3, 3, (int)stands);

        public readonly int Rows => Bits(rest, 52, 9);

        /// <summary>The row another client last told the server of, one more than its number; 0 once the landing asked and the
        /// server had it otherwise again, as it told of it in the same instant, or couldn't read what stands there.</summary>
        public int TheirRow { readonly get => Bits(rest, 0, 2); set => rest = With(rest, 0, 2, value); }

        /// <summary>Whether a program took a text that the server hasn't from where a person sees it, or wrote another over it.</summary>
        public bool IsThrownAway { readonly get => Bits(rest, 2, 1) != 0; set => rest = With(rest, 2, 1, value ? 1 : 0); }

        /// <summary>The journal's last line of the batch, one more than its number; 0 where it has none.</summary>
        public int Line { readonly get => Bits(rest, 6, 3); set => rest = With(rest, 6, 3, value); }

        public readonly bool IsOpen => Line != 0 && Line != (int)LandingLine.Done + 1;

        public int Backs { readonly get => Bits(rest, 9, 3); set => rest = With(rest, 9, 3, value); }

        public readonly bool Litter(int path, LandingName name) => Bits(rest, 12 + path * 3 + (int)name, 1) != 0;

        public void SetLitter(int path, LandingName name) => rest = With(rest, 12 + path * 3 + (int)name, 1, 1);

        /// <summary>Whether another program has a file open, which one, by what name it goes now, and what it read there.</summary>
        public bool HasOpen { readonly get => Bits(rest, 21, 1) != 0; set => rest = With(rest, 21, 1, value ? 1 : 0); }

        public int OpenPath { readonly get => Bits(rest, 22, 2); set => rest = With(rest, 22, 2, value); }

        /// <summary><see cref="LandingName.New"/> where the file has no name any more.</summary>
        public LandingName OpenName { readonly get => (LandingName)Bits(rest, 24, 2); set => rest = With(rest, 24, 2, (int)value); }

        public int Read { readonly get => Bits(rest, 26, 3); set => rest = With(rest, 26, 3, value); }

        /// <summary>The row whose file another client got and hasn't told the server of, one more than its number.</summary>
        public int Gets { readonly get => Bits(rest, 29, 2); set => rest = With(rest, 29, 2, value); }

        /// <summary>Whether the server has a row from the other client.</summary>
        public readonly bool IsOthers(int row) => Bits(rest, 31 + row, 1) != 0;

        public void IsOthers(int row, bool isSo) => rest = With(rest, 31 + row, 1, isSo ? 1 : 0);

        /// <summary>Whether the landing asked since the other client told the server something.</summary>
        public bool HasAsked { readonly get => Bits(rest, 50, 1) != 0; set => rest = With(rest, 50, 1, value ? 1 : 0); }

        /// <summary>Whether a text taken along with what was withdrawn, before a crash, could not be read after it: nothing then
        /// tells it from the landing's own file, so it is kept, or left and named, instead of put back.</summary>
        public bool IsMistaken { readonly get => Bits(rest, 51, 1) != 0; set => rest = With(rest, 51, 1, value ? 1 : 0); }

        /// <summary>How many texts other programs wrote, and what each was made from.</summary>
        public int Written { readonly get => Bits(rest, 34, 2); set => rest = With(rest, 34, 2, value); }

        public readonly int MadeFrom(int content) => Bits(rest, 36 + (content - FirstWritten) * 3, 3);

        public void MadeFrom(int content, int from) => rest = With(rest, 36 + (content - FirstWritten) * 3, 3, from);

        public int Acts { readonly get => Bits(rest, 42, 2); set => rest = With(rest, 42, 2, value); }

        public int Crashes { readonly get => Bits(rest, 44, 2); set => rest = With(rest, 44, 2, value); }

        public int Refusals { readonly get => Bits(rest, 46, 2); set => rest = With(rest, 46, 2, value); }

        /// <summary>Whether anything at all came between.</summary>
        public bool HasEvents { readonly get => Bits(rest, 48, 1) != 0; set => rest = With(rest, 48, 1, value ? 1 : 0); }

        /// <summary>Whether it was more than crashes and lost answers, which must leave nothing behind.</summary>
        public bool IsSpoiled { readonly get => Bits(rest, 49, 1) != 0; set => rest = With(rest, 49, 1, value ? 1 : 0); }
    }

    private BrokenRule? Steps(World world)
    {
        if (world.HasOpen && events.Holds && world.Run != Quiet)
        {
            // First, as the way to rest: a program that holds a file lets go of it.
            Add(world with { HasOpen = false, OpenPath = 0, OpenName = 0, Read = 0 }, tells ? "it lets go of the file" : null);
        }
        BrokenRule? broken = null;
        if (world.Run >= 0)
        {
            broken = Lands(world, runs[world.Run]);
        }
        else if (world.Run == Dead)
        {
            bool isAnew = faults == LandingFaults.StartsAnew;
            LandingRun run = isAnew ? LandingRun.Start(shape) : LandingRun.Resume(shape, (LandingLine)(world.Line - 1), Units(world.Backs), Units(0));
            Add(world with { Run = IdOf(run) }, tells ? "the next operation settles it" : null);
        }
        if (world.Gets != 0)
        {
            Tells(world);
        }
        if (world.Run != Quiet)
        {
            Crash(world);
            Others(world);
        }
        return broken;
    }

    private void Add(World world, string? said)
    {
        if (world.Run == Dead && !world.IsOpen)
        {
            world.Run = Quiet;
        }
        if (world.Run == Quiet)
        {
            // Nothing that may still come matters: what is open there is written after the last look.
            world = world with { HasOpen = false, OpenPath = 0, OpenName = 0, Read = 0, Acts = 0, Crashes = 0, Refusals = 0 };
        }
        if (world.Crashes == 0 || world.Run == Quiet)
        {
            world.Past = 0;
        }
        next.Add((world, said));
    }

    /// <summary>Takes note of the disk before it changes, as a power cut may bring it back.</summary>
    private World Changing(World world)
    {
        if (events.PowerCuts && world.Crashes > 0)
        {
            (int, ulong) past = (world.Past, world.Disk);
            if (!pastIds.TryGetValue(past, out int id))
            {
                id = pasts.Count;
                pasts.Add(past);
                pastIds.Add(past, id);
            }
            world.Past = id;
        }
        return world;
    }

    private static World Refused(World world) => world with { Refusals = world.Refusals - 1, HasEvents = true, IsSpoiled = true };

    private static World Lost(World world) => world with { Refusals = world.Refusals - 1, HasEvents = true };

    private LandingHolds Holds(int path, LandingName name, int content) => content == 0 ? LandingHolds.Nothing
        : content == Gets && events.Client == OtherClient.TheSame ? (name != LandingName.Staged || faults == LandingFaults.WithdrawsOthers ? LandingHolds.After : LandingHolds.Other)
        : content == paths[path].Meant ? LandingHolds.After
        : content == paths[path].Stands ? LandingHolds.Before
        : LandingHolds.Other;

    private static bool IsHeld(World world, LandingEvents events, int path, LandingName name) => events.Holds && world.HasOpen && world.OpenPath == path && world.OpenName == name;

    /// <summary>Every way the landing's next step may go, the good one first.</summary>
    private BrokenRule? Lands(World world, LandingRun run)
    {
        LandingStep step = run.Next();
        string? said = tells ? $"{run.Phase} {step.Verb}{(step.Verb is LandingVerb.Write ? $" {step.Line}" : step.Verb is LandingVerb.Move ? $" {step.Path} {step.Name} to {step.To}" : step.Verb is LandingVerb.Look or LandingVerb.Delete or LandingVerb.Keep ? $" {step.Path} {step.Name}" : null)}" : null;
        void Goes(World to, LandingSaid answer, LandingHolds holds = default, bool kept = false, int rowsAre = 0, int left = 0) =>
            Add(to with { Run = After(world.Run, answer, holds, kept, rowsAre, left) }, tells ? $"{said} ({answer}{(holds == default ? null : $", {holds}")}{(left == 0 ? null : $", units {left:b} left")})" : null);
        bool mayRefuse = world.Refusals > 0;
        switch (step.Verb)
        {
            case LandingVerb.Write:
                World written = world with { Line = (int)step.Line + 1, Backs = run.Backs.Select((back, unit) => back ? 1 << unit : 0).Sum() };
                foreach ((int path, LandingName name) in step.Line == LandingLine.Done ? run.Litter : [])
                {
                    written.SetLitter(path, name);
                }
                Goes(written, LandingSaid.Done);
                if (step.Line == LandingLine.Done && world.Acts > 0 && world.Line != written.Line)
                {
                    // A file was checked out since it was looked at, and the server told otherwise of it.
                    Goes(world with { Acts = world.Acts - 1, HasEvents = true }, LandingSaid.CheckedOut);
                }
                if (mayRefuse)
                {
                    Goes(Refused(world), LandingSaid.Refused);
                    Goes(Refused(written), LandingSaid.Refused);
                }
                for (int left = 1; left <= AllUnits && step.Line == LandingLine.Claim && mayRefuse; left++)
                {
                    // Checked out as it was staged. With no unit to go on, nothing is claimed.
                    bool isNone = (left | written.Backs) == AllUnits;
                    Goes(Lost(isNone ? world : written with { Backs = written.Backs | left }), LandingSaid.Done, left: left);
                }
                return null;
            case LandingVerb.Bring:
                Goes(Brought(world, shape.Paths.Length) with { Past = 0 }, LandingSaid.Done);
                for (int left = 1; left < AllUnits && mayRefuse; left++)
                {
                    Goes(Lost(Brought(world, shape.Paths.Length, left)) with { Past = 0 }, LandingSaid.Done, left: left);
                }
                for (int path = 0; path < shape.Paths.Length; path++)
                {
                    if (shape.Paths[path].After && mayRefuse)
                    {
                        Goes(Refused(Brought(world, path)), LandingSaid.Refused);
                    }
                    if (shape.Paths[path].After && world.Crashes > 0)
                    {
                        Add(Brought(world, path) with { Run = Dead, Crashes = world.Crashes - 1, HasEvents = true }, tells ? "the process ends as it brings them" : null);
                    }
                }
                return null;
            case LandingVerb.Lower:
                World Lowered(int left)
                {
                    World to = world;
                    for (int row = 0; row < rows.Length; row++)
                    {
                        if (run.IsLowered(shape.Rows[row]) && (left >> UnitOf(row) & 1) == 0)
                        {
                            to.Row(row, RowStands.Gone);
                            to.IsOthers(row, false);
                        }
                    }
                    return to;
                }
                Goes(Lowered(0), LandingSaid.Done);
                if (mayRefuse)
                {
                    Goes(Refused(world), LandingSaid.Refused);
                    Goes(Lost(world), LandingSaid.Lost);
                    Goes(Lost(Lowered(0)), LandingSaid.Lost);
                }
                for (int left = 1; left <= AllUnits && mayRefuse; left++)
                {
                    // Checked out by another client, which the server alone knows.
                    Goes(Lost(Lowered(left)), LandingSaid.Done, left: left);
                }
                return null;
            case LandingVerb.Move:
                Moves(world, run, step, Goes, mayRefuse);
                return null;
            case LandingVerb.Look:
                Looks(world, run, step, Goes, mayRefuse);
                return null;
            case LandingVerb.Flush:
                Goes(faults == LandingFaults.FlushesNothing ? world : world with { Past = 0 }, LandingSaid.Done);
                if (mayRefuse)
                {
                    Goes(Refused(world), LandingSaid.Refused);
                }
                return null;
            case LandingVerb.Keep:
                World kept = world;
                if (world.At(step.Path, step.Name) is not 0 and int content)
                {
                    kept.Keep(content);
                }
                Goes(kept, LandingSaid.Done);
                if (mayRefuse)
                {
                    Goes(Refused(world), LandingSaid.Refused);
                    Goes(Refused(world), LandingSaid.Away);
                }
                return null;
            case LandingVerb.Delete:
                return Deletes(world, step, Goes, mayRefuse);
            case LandingVerb.Ask:
                Goes(world with { HasAsked = true, TheirRow = world.TheirRow is > 0 and int theirs && world.Row(theirs - 1) == ToldBy(theirs - 1) ? theirs : 0 }, LandingSaid.Done, rowsAre: faults == LandingFaults.AsksNothing ? run.Known.Select((known, row) => (int)known << (3 * row)).Sum() : world.Rows);
                if (mayRefuse)
                {
                    Goes(Refused(world), LandingSaid.Refused);
                }
                return null;
            case LandingVerb.Tell:
                (World told, int rowsAre) = Told(world, run, AllUnits);
                Goes(told, LandingSaid.Done, rowsAre: rowsAre);
                if (mayRefuse)
                {
                    for (int units = 0; units < AllUnits; units++)
                    {
                        (World partly, rowsAre) = Told(world, run, units);
                        Goes(Refused(partly), LandingSaid.Done, rowsAre: rowsAre);
                    }
                    Goes(Lost(world), LandingSaid.Lost);
                    Goes(Lost(told), LandingSaid.Lost);
                }
                return null;
            default:
                throw new UnreachableException();
        }
    }

    private int AllUnits => (1 << shape.Units) - 1;

    private ImmutableArray<bool> Units(int of) => [.. Enumerable.Range(0, shape.Units).Select(unit => (of >> unit & 1) != 0)];

    /// <summary>The new files of the paths before one, each whole beside its place, and that one's begun; of units that
    /// are left, begun too.</summary>
    private World Brought(World world, int count, int left = 0)
    {
        for (int path = 0; path < shape.Paths.Length; path++)
        {
            if (shape.Paths[path].After && path <= count)
            {
                world.Put(path, path < count && (left >> paths[path].Unit & 1) == 0 ? LandingName.Staged : LandingName.New, paths[path].Meant);
            }
        }
        return world;
    }

    private delegate void Going(World to, LandingSaid answer, LandingHolds holds = default, bool kept = false, int rowsAre = 0, int left = 0);

    private void Moves(World world, LandingRun run, LandingStep step, Going goes, bool mayRefuse)
    {
        int content = world.At(step.Path, step.Name);
        int there = world.At(step.Path, step.To);
        bool isWithdrawn = step is { Name: LandingName.Place, To: LandingName.Staged };
        if (isWithdrawn && faults == LandingFaults.WithdrawsNothing || content == 0
            || isWithdrawn && content == Gets && faults != LandingFaults.WithdrawsOthers)
        {
            goes(world, LandingSaid.Gone);
            return;
        }
        if (IsHeld(world, events, step.Path, step.Name) || there != 0 && IsHeld(world, events, step.Path, step.To))
        {
            goes(world, LandingSaid.Held);
            return;
        }
        if (there != 0 && !(faults == LandingFaults.Overwrites && step.To == LandingName.Place))
        {
            goes(world, LandingSaid.Taken);
            return;
        }
        World moved = Changing(world);
        if (events.Links && step is { Name: LandingName.Staged, To: LandingName.Place })
        {
            moved.Put(step.Path, LandingName.Place, content);
            moved.Linked(step.Path, true);
            if (world.Crashes > 0)
            {
                Add(moved with { Run = Dead, Crashes = world.Crashes - 1, HasEvents = true }, tells ? "the process ends with both names given" : null);
            }
            moved = Changing(moved);
            moved.Linked(step.Path, false);
        }
        moved.Put(step.Path, step.Name, 0);
        moved.Put(step.Path, step.To, content);
        moved.Unseen(step.Path, step.Name, false);
        moved.Unseen(step.Path, step.To, false);
        if (world.HasOpen && world.OpenPath == step.Path)
        {
            moved.OpenName = world.OpenName == step.Name ? step.To : world.OpenName == step.To ? LandingName.New : world.OpenName;
        }
        int first = next.Count;
        goes(moved, LandingSaid.Done);
        if (events.Links && first > 0 && next[first - 1].World.Run == Dead)
        {
            // The good way stays the first of them.
            (next[first - 1], next[first]) = (next[first], next[first - 1]);
        }
        if (mayRefuse)
        {
            goes(Refused(world), LandingSaid.Refused);
            goes(Refused(moved), LandingSaid.Refused);
        }
    }

    private void Looks(World world, LandingRun run, LandingStep step, Going goes, bool mayRefuse)
    {
        World seen = world;
        if (step.Name == LandingName.Staged && world.Linked(step.Path))
        {
            // A rename cut short between its two names is ended by whoever looks.
            seen = Changing(seen);
            seen.Put(step.Path, LandingName.Staged, 0);
            seen.Linked(step.Path, false);
        }
        seen.Unseen(step.Path, step.Name, false);
        int content = seen.At(step.Path, step.Name);
        LandingHolds holds = (faults, run.Phase) switch
        {
            (LandingFaults.ProvesNothing, LandingPhase.Proving) => LandingHolds.Before,
            (LandingFaults.TellsUnseen, LandingPhase.Seeing) => LandingHolds.After,
            (LandingFaults.TellsOnce, LandingPhase.SeeingAgain) => LandingHolds.After,
            (not LandingFaults.DeletesLast, LandingPhase.Cleaning) when step.Name != LandingName.Place && IsOnlyHere(content) => LandingHolds.Other,
            _ => Holds(step.Path, step.Name, content),
        };
        bool isPlaced = run.Phase == LandingPhase.Cleaning && IsOnlyHere(content) && IsPlaced(seen, content);
        goes(seen, LandingSaid.Done, holds, content != 0 && (seen.Kept(content) || isPlaced || faults == LandingFaults.DeletesUnseen));
        if (mayRefuse)
        {
            if (content != 0)
            {
                bool isMistaken = run.Phase == LandingPhase.Finding && step.Name == LandingName.Staged && holds == LandingHolds.Other;
                goes(Refused(seen) with { IsMistaken = seen.IsMistaken || isMistaken, TheirRow = 0 }, LandingSaid.Done, LandingHolds.Unread);
            }
            goes(Refused(world), faults == LandingFaults.TakesAwayForGone ? LandingSaid.Done : LandingSaid.Away);
        }
    }

    private BrokenRule? Deletes(World world, LandingStep step, Going goes, bool mayRefuse)
    {
        int content = world.At(step.Path, step.Name);
        if (content != 0 && IsHeld(world, events, step.Path, step.Name))
        {
            goes(world, LandingSaid.Held);
            return null;
        }
        if (content != 0 && step.Name != LandingName.New && world.Unseen(step.Path, step.Name) && faults is not (LandingFaults.DeletesAsSeen or LandingFaults.DeletesUnseen))
        {
            goes(world, LandingSaid.Taken);
            return null;
        }
        World gone = content == 0 ? world : Changing(world);
        gone.Put(step.Path, step.Name, 0);
        if (step.Name != LandingName.New)
        {
            gone.Unseen(step.Path, step.Name, false);
        }
        gone.Linked(step.Path, false);
        if (world.HasOpen && world.OpenPath == step.Path && world.OpenName == step.Name)
        {
            gone.OpenName = LandingName.New;
        }
        goes(gone, LandingSaid.Done);
        if (mayRefuse)
        {
            if (content != 0)
            {
                goes(Refused(world), LandingSaid.Refused);
            }
            goes(Refused(world), LandingSaid.Away);
        }
        return step.Name == LandingName.Place ? new(LandingRule.PlacesAreLeft, $"the landing deletes what stands at {step.Path}")
            : content != 0 && step.Name != LandingName.New && (servers >> content & 1) == 0 && !world.Kept(content) && !(IsOnlyHere(content) && (world.IsThrownAway || IsPlaced(world, content)))
                ? new(LandingRule.NoByteIsLost, $"{step.Name} of {step.Path} is deleted with the only copy of {content}") : null;
    }

    /// <summary>Whether a text that goes along with a move is one the server hasn't.</summary>
    private bool IsOnlyHere(int content) => content != 0 && (onlyHere >> content & 1) != 0;

    private bool IsPlaced(World world, int content) => Enumerable.Range(0, paths.Length).Any(path => world.At(path, LandingName.Place) == content);

    /// <summary>The server told of some units' rows: of all at once, or where it refuses that, of each unit by itself. What
    /// it took is told with the world.</summary>
    private (World World, int Rows) Told(World world, LandingRun run, int units)
    {
        int rowsAre = 0;
        World told = world;
        bool isWhole = IsTold(ref told, run, units);
        for (int unit = 0; unit < shape.Units; unit++)
        {
            World one = isWhole ? told : world;
            bool isTold = (units >> unit & 1) != 0 && (isWhole || IsTold(ref one, run, 1 << unit));
            world = isTold ? one : world;
            for (int row = 0; row < rows.Length; row++)
            {
                rowsAre |= UnitOf(row) == unit ? (int)(isTold ? run.Wanted : run.Known)[row] << (3 * row) : 0;
            }
        }
        return (world, rowsAre);
    }

    private int UnitOf(int row) => paths[(rows[row].From ?? rows[row].To)!.Value].Unit;

    /// <summary>The server takes what is told of every row, or none: it refuses to hear that an item is gone which it no
    /// longer has where another stands now.</summary>
    private bool IsTold(ref World world, LandingRun run, int units)
    {
        bool Tells(int row) => (units >> UnitOf(row) & 1) != 0 && run.Wanted[row] != run.Known[row];
        for (int row = 0; row < rows.Length; row++)
        {
            if (!Tells(row) || run.Wanted[row] != RowStands.Gone)
            {
                continue;
            }
            int path = PathOf(row, run.Known[row]);
            World had = world;
            int there = Enumerable.Range(0, rows.Length).FirstOrDefault(other => other != row && had.Row(other) is not RowStands.Gone and RowStands stands && PathOf(other, stands) == path, -1);
            if (events.RowsByPath && there >= 0)
            {
                world.Row(there, RowStands.Gone);
            }
            else if (there >= 0 && world.Row(row) == RowStands.Gone)
            {
                return false;
            }
            world.Row(row, RowStands.Gone);
            world.IsOthers(row, false);
        }
        for (int row = 0; row < rows.Length; row++)
        {
            if (Tells(row) && run.Wanted[row] != RowStands.Gone)
            {
                Raise(ref world, row, run.Wanted[row], isOthers: false);
            }
        }
        return true;
    }

    /// <summary>The server has an item at a place, where it has no other then.</summary>
    private void Raise(ref World world, int row, RowStands stands, bool isOthers)
    {
        for (int other = 0; other < rows.Length; other++)
        {
            if (other != row && world.Row(other) != RowStands.Gone && PathOf(other, world.Row(other)) == PathOf(row, stands))
            {
                world.Row(other, RowStands.Gone);
                world.IsOthers(other, false);
            }
        }
        world.Row(row, stands);
        world.IsOthers(row, isOthers);
    }

    private int PathOf(int row, RowStands stands) => (stands is RowStands.To or RowStands.OthersThere ? rows[row].To ?? rows[row].From : rows[row].From ?? rows[row].To)!.Value;

    /// <summary>The process ends, or the machine does: each folder then has the renames up to one of them, whichever it is.</summary>
    private void Crash(World world)
    {
        if (world.Crashes == 0)
        {
            return;
        }
        World dead = world with { Run = Dead, Crashes = world.Crashes - 1, HasEvents = true };
        if (world.Run != Dead)
        {
            Add(dead, tells ? "the process ends" : null);
        }
        if (world.Past == 0)
        {
            return;
        }
        dead = dead with { Past = 0, HasOpen = false, OpenPath = 0, OpenName = 0, Read = 0, Gets = 0 };
        List<World> cuts = [dead];
        for (int path = 0; path < paths.Length; path++)
        {
            foreach (World cut in cuts.ToArray())
            {
                for (int past = world.Past; past != 0; past = pasts[past].Before)
                {
                    World one = cut;
                    one.Cut(path, pasts[past].Disk);
                    if (!cuts.Contains(one))
                    {
                        cuts.Add(one);
                    }
                }
            }
        }
        foreach (World cut in cuts)
        {
            Add(cut, tells ? "the power fails" : null);
        }
    }

    /// <summary>What other programs may do now.</summary>
    private void Others(World world)
    {
        if (world.HasOpen)
        {
            Ends(world);
        }
        if (world.Acts == 0)
        {
            return;
        }
        World acted = world with { Acts = world.Acts - 1, HasEvents = true, IsSpoiled = true };
        for (int path = 0; path < paths.Length; path++)
        {
            int content = world.At(path, LandingName.Place);
            if (!world.HasOpen)
            {
                Add(acted with { HasOpen = true, OpenPath = path, OpenName = content == 0 ? LandingName.New : LandingName.Place, Read = content }, tells ? $"a program opens {path}" : null);
            }
            if (content != 0 && !IsHeld(world, events, path, LandingName.Place))
            {
                World gone = Changing(acted);
                Writes(ref gone, path, 0);
                Add(gone, tells ? $"a program deletes {path}" : null);
            }
            if (events.Folders && !world.HasOpen && (content != 0 || world.At(path, LandingName.Aside) != 0))
            {
                World gone = Changing(acted);
                Writes(ref gone, path, 0);
                gone.Put(path, LandingName.Aside, 0);
                gone.Unseen(path, LandingName.Aside, false);
                Add(gone, tells ? $"a program deletes the folder of {path}" : null);
            }
        }
        for (int row = 0; row < rows.Length && events.Client != OtherClient.None && world.Gets == 0; row++)
        {
            int? to = events.Client == OtherClient.AnotherVersion ? rows[row].From : rows[row].To;
            if (to is not { } path || world.At(path, LandingName.Place) == Gets || IsHeld(world, events, path, LandingName.Place))
            {
                continue;
            }
            World got = Changing(acted) with { Gets = row + 1 };
            Writes(ref got, path, Gets);
            if (events.Client != OtherClient.AnotherVersion && rows[row].From is { } from && from != path && world.At(from, LandingName.Place) != 0 && !IsHeld(world, events, from, LandingName.Place))
            {
                Writes(ref got, from, 0);
            }
            Add(got, tells ? $"another client gets {path}" : null);
        }
    }

    /// <summary>A program puts a file of its own in a place, or none.</summary>
    private void Writes(ref World world, int path, int content)
    {
        world.IsThrownAway |= IsOnlyHere(world.At(path, LandingName.Place));
        world.Put(path, LandingName.Place, content);
        world.Newest(path, content == 0 ? 1 : content);
        world.Unseen(path, LandingName.Place, true);
        world.Linked(path, false);
        if (world.HasOpen && world.OpenPath == path && world.OpenName == LandingName.Place)
        {
            world.OpenName = LandingName.New;
        }
    }

    /// <summary>A program that read a file writes what it made of it: over the name, or into the very file it read.</summary>
    private void Ends(World world)
    {
        int content = FirstWritten + world.Written;
        World ended = Changing(world) with { HasOpen = false, OpenPath = 0, OpenName = 0, Read = 0, Written = world.Written + 1 };
        ended.MadeFrom(content, world.Read is >= FirstWritten and < Gets ? world.MadeFrom(world.Read) : world.Read);
        int path = world.OpenPath;
        World over = ended;
        Writes(ref over, path, content);
        Add(over, tells ? $"it writes {content} at {path}" : null);
        if (world.OpenName == LandingName.New)
        {
            return;
        }
        World into = ended;
        bool isNewest = world.Newest(path) >= FirstWritten && world.At(path, world.OpenName) == world.Newest(path);
        into.IsThrownAway |= IsOnlyHere(world.At(path, world.OpenName));
        into.Put(path, world.OpenName, content);
        into.Unseen(path, world.OpenName, true);
        if (world.Linked(path) && world.OpenName is LandingName.Place or LandingName.Staged)
        {
            into.Put(path, LandingName.Place, content);
            into.Put(path, LandingName.Staged, content);
        }
        if (into.At(path, LandingName.Place) == content)
        {
            into.Unseen(path, LandingName.Place, true);
            isNewest = true;
        }
        if (isNewest)
        {
            // Written into bytes the server has as they were aside, it is kept, as it is in those that stood there first.
            into.Newest(path, IsMeant(path, world.Newest(path)) && world.OpenName == LandingName.Aside ? 0 : content);
        }
        Add(into, tells ? $"it writes {content} into the file it has open, now {world.OpenName}" : null);
    }

    /// <summary>The other client tells the server what it got.</summary>
    private void Tells(World world)
    {
        int row = world.Gets - 1;
        World told = world with { Gets = 0, HasAsked = false };
        Raise(ref told, row, ToldBy(row), isOthers: true);
        told.TheirRow = row + 1;
        Add(told, tells ? "the other client tells the server" : null);
    }

    /// <summary>How the server has a row once the other client told it.</summary>
    private RowStands ToldBy(int row) => events.Client == OtherClient.TheSame ? RowStands.To
        : events.Client == OtherClient.AnotherVersionThere && rows[row].From is { } from && from != rows[row].To ? RowStands.OthersThere : RowStands.Others;

    /// <summary>What a state breaks: at every instant, that the server believes no version above what the landing put there;
    /// and where nothing more goes on, that each file is where it belongs and nothing is left.</summary>
    private BrokenRule? WhyBroken(World world)
    {
        bool isQuiet = world.Run == Quiet && world.Gets == 0;
        for (int row = 0; row < rows.Length; row++)
        {
            RowStands stands = world.Row(row);
            if (stands == RowStands.Gone)
            {
                continue;
            }
            int path = PathOf(row, stands);
            int content = world.At(path, LandingName.Place);
            // A program that tells nobody may write after the last look, or over what another client got, which may itself tell last.
            bool isExcused = content is >= FirstWritten and < Gets && (world.Unseen(path, LandingName.Place) || world.IsOthers(row)) || world.IsOthers(row) && !(isQuiet && world.HasAsked);
            if (content != 0 && (isQuiet || content < FirstWritten) && !isExcused && Origin(world, content, row) < Version(row, stands))
            {
                return new(LandingRule.ServerIsNotAbove, $"the server has row {row} at version {Version(row, stands)}, above what stands at {path}");
            }
        }
        if (isQuiet && world.HasAsked && world.TheirRow != 0 && WhyNotTheirs(world) is { } broken)
        {
            return broken;
        }
        return isQuiet ? WhyUnsettled(world) : null;
    }

    /// <summary>Whether what another client got is no longer the workspace's though it stands where it said.</summary>
    private BrokenRule? WhyNotTheirs(World world)
    {
        int row = world.TheirRow - 1;
        return world.At(PathOf(row, ToldBy(row)), LandingName.Place) == Gets && world.Row(row) != ToldBy(row)
            ? new(LandingRule.OthersStay, $"row {row} is another client's, which stands at {PathOf(row, ToldBy(row))}, and the server has it {world.Row(row)}") : null;
    }

    private BrokenRule? WhyUnsettled(World world)
    {
        for (int path = 0; path < paths.Length; path++)
        {
            (int stands, int newest) = (world.At(path, LandingName.Place), world.Newest(path));
            for (LandingName name = LandingName.New; name < LandingName.Place; name++)
            {
                if (world.At(path, name) != 0 && !world.Litter(path, name))
                {
                    return new(LandingRule.NothingIsLeft, $"{name} of {path} is left and nothing says so");
                }
            }
            if (newest > 1 && stands != newest && !world.IsMistaken && !(IsMeant(path, newest) && IsMeant(path, stands is >= FirstWritten and < Gets ? world.MadeFrom(stands) : stands)))
            {
                return new(LandingRule.NewestStands, $"what another program left at {path} no longer stands there");
            }
            if (stands == 0 && newest == 0 && (world.Line == 0 || (world.Backs >> paths[path].Unit & 1) != 0 ? paths[path].Stands : paths[path].Meant) != 0)
            {
                return new(LandingRule.NothingIsMissing, $"nothing stands at {path}, and nobody took it away");
            }
        }
        for (int unit = 0; unit < shape.Units && !world.IsSpoiled; unit++)
        {
            bool isAfter = Is(world, unit, path => path.Meant, row => row.To is null ? RowStands.Gone : RowStands.To);
            if (!isAfter && (!world.HasEvents || !Is(world, unit, path => path.IsThere ? path.Meant : path.Stands, row => row.From is null ? RowStands.Gone : RowStands.From)))
            {
                return new(LandingRule.LandedOrAsItWas, $"unit {unit} is neither landed nor as it was");
            }
        }
        return null;
    }

    /// <summary>Whether a text is what the landing brings there: another client may have got just that.</summary>
    private bool IsMeant(int path, int content) => content == paths[path].Meant || (content == Gets && events.Client == OtherClient.TheSame);

    private bool Is(World world, int unit, Func<ModelPath, int> holds, Func<ModelRow, RowStands> stands) =>
        paths.Select((path, at) => path.Unit != unit || world.At(at, LandingName.Place) == holds(path)).All(one => one)
            && rows.Select((row, at) => UnitOf(at) != unit || world.Row(at) == stands(row)).All(one => one);

    private int Version(int row, RowStands stands) => stands switch
    {
        RowStands.From => rows[row].Version,
        RowStands.To => rows[row].Next,
        _ => 2,
    };

    /// <summary>The newest version of an item that a text is, or was made from; one made from nothing claims none.</summary>
    private int Origin(World world, int content, int row)
    {
        if (content is >= FirstWritten and < Gets)
        {
            content = world.MadeFrom(content);
            if (content == 0)
            {
                return int.MaxValue;
            }
        }
        if (content == Gets)
        {
            return events.Client == OtherClient.TheSame ? rows[row].Next : 2;
        }
        int from = rows[row].From is { } before && paths[before].Stands == content ? rows[row].Version : 0;
        int to = rows[row].To is { } after && paths[after].Meant == content ? rows[row].Next : 0;
        return Math.Max(from, to);
    }

    private string Shown(World world)
    {
        string names = string.Join("  ", paths.Select((_, path) => $"{path}:" + string.Concat(Enum.GetValues<LandingName>().Where(name => world.At(path, name) != 0).Select(name => $" {name}={world.At(path, name)}"))));
        string told = string.Join(",", rows.Select((_, row) => world.Row(row)));
        return $"{names} | server {told} | journal {(world.Line == 0 ? "nothing" : (LandingLine)(world.Line - 1))}";
    }
}

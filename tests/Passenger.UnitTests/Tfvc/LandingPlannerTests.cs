using System.Collections.Immutable;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>What is to become of each item makes units that never share a path, each with what goes, what comes and which
/// rows the server must be told of first.</summary>
public sealed class LandingPlannerTests
{
    private static readonly string Top = OperatingSystem.IsWindows() ? @"C:\shop" : "/shop";

    private static string At(string path) => Path.Join([Top, .. path.Split('/')]);

    private static Md5 Hash(int of) => Md5.Of([.. Enumerable.Repeat((byte)of, Md5.Length)]);

    private static int NumberOf(Md5 hash) => hash[0];

    /// <summary>A disk of files that hold a number each, and folders, which hold 0. It tells names apart as this system's do,
    /// but takes é for e and its accent, as a Mac's disk does.</summary>
    private sealed class Disk(Dictionary<string, int> given) : ILandingSights
    {
        private readonly Dictionary<string, int> holds = new(given, PathNames.Comparer);

        public Dictionary<string, LandingSight> Others { get; } = [];

        public Dictionary<string, LeftWhy> Bars { get; } = [];

        public LandingSight At(string path)
        {
            string name = NameOf(path);
            return Others.TryGetValue(name, out LandingSight other) ? other
                : holds.TryGetValue(name, out int held) || holds.TryGetValue(name.Normalize(), out held) ? held == 0 ? new(LandingThere.Folder) : new(LandingThere.File, Hash(held))
                : name.Length == 0 || holds.Keys.Any(one => one.StartsWith(name + "/", StringComparison.Ordinal)) ? new(LandingThere.Folder) : new(LandingThere.Nothing);
        }

        public LeftWhy? Barred(string path) => Bars.TryGetValue(NameOf(path), out LeftWhy why) ? why : null;

        public string? Told(string path) => null;

        public bool AreOne(string path, string other) => path.Normalize() == other.Normalize();
    }

    private static string NameOf(string path) => PathNames.Slashed(path[Top.Length..]).TrimStart('/');

    /// <summary>A file's landing: what it holds where the workspace has it, and is to hold.</summary>
    private static Landing File(int id, string? from, int stands, string? to, int brings, int version = 3, int next = 5) =>
        new(id, ItemType.File, from is null ? null : new($"$/Shop/{from}", At(from), version), to is null ? null : new($"$/Shop/{to}", At(to), next))
        {
            Stands = stands == 0 ? null : Hash(stands),
            Brings = brings == 0 ? null : Hash(brings),
        };

    private static Landing Folder(int id, string? from, string? to) =>
        new(id, ItemType.Folder, from is null ? null : new($"$/Shop/{from}", At(from), 3), to is null ? null : new($"$/Shop/{to}", At(to), 5));

    /// <summary>A plan in a few words: each unit's paths, what goes and comes there, and its rows, a lowered one marked.</summary>
    private static string Told(LandingPlan plan)
    {
        static string Number(Md5? hash) => hash is { } known ? $"{NumberOf(known)}" : "?";
        static string Path(JournalPath path) => $"{NameOf(path.At)}:{(path.Before is { } before ? $"-{Number(before.Hash)}{(before.IsServers ? null : "!")}" : null)}"
            + $"{(path.After is { } after ? $"{(path.Stands ? "=" : "+")}{Number(after.Hash)}" : null)}{path.Folder switch { true => "+/", false => "-/", _ => null }}{(path.Was is { } was ? $"~{NameOf(was)}" : null)}";
        static string Row(JournalRow row) => $"{row.ItemId}:{row.From?.Path}>{row.To?.Path}{(row.Lowers ? "v" : null)}";
        return string.Join(" | ", plan.Units.Select(unit => $"{string.Join(' ', unit.Paths.Select(Path))} ({string.Join(' ', unit.Rows.Select(Row))})"))
            + string.Concat(plan.Left.Select(left => $" ; {left.Landing.ItemId} {left.Why}"));
    }

    private static string Planned(Dictionary<string, int> disk, params Landing[] landings) => Told(LandingPlanner.Plan(landings, new Disk(disk)));

    [Fact]
    public void Items_that_share_a_path_are_one_unit()
    {
        Assert.Equal("new:+1 (1:>0)", Planned([], File(1, null, 0, "new", 1)));
        Assert.Equal("a:-1+2 (1:0>0) | b:-3+4 (2:0>0)", Planned(new() { ["b"] = 3, ["a"] = 1 }, File(2, "b", 3, "b", 4), File(1, "a", 1, "a", 2)));
        Assert.Equal("a:-1 (1:0>)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, null, 0)));
        Assert.Equal("a:-1 d/b:+2 (1:0>1)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, "d/b", 2)));
        Assert.Equal("a:-1+2 b:-2+1 (1:0>1v 2:1>0v)", Planned(new() { ["a"] = 1, ["b"] = 2 }, File(1, "a", 1, "b", 1), File(2, "b", 2, "a", 2)));
        Assert.Equal("a:-1 b:-2+1 c:+2 (1:0>1 2:1>2v)", Planned(new() { ["a"] = 1, ["b"] = 2 }, File(1, "a", 1, "b", 1), File(2, "b", 2, "c", 2)));
        Assert.Equal("a:-1+3 b:-2+1 c:-3+2 (1:0>1v 2:1>2v 3:2>0v)", Planned(new() { ["a"] = 1, ["b"] = 2, ["c"] = 3 }, File(1, "a", 1, "b", 1), File(2, "b", 2, "c", 2), File(3, "c", 3, "a", 3)));
        Assert.Equal("a:-1+2 (1:0>v 2:>0)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, null, 0), File(2, null, 0, "a", 2)));
    }

    [Fact]
    public void A_version_that_goes_down_is_told_first()
    {
        Assert.Equal("a:-1+2 (1:0>0v)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, "a", 2, version: 5, next: 3)));
        Assert.Equal("a:-1!+2 (1:0>0)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, "a", 2, version: 3, next: 3) with { StandsIsServers = false }));
    }

    [Fact]
    public void What_stands_right_is_only_told()
    {
        Assert.Equal("a:=1 (1:0>0)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, "a", 1)));
        Assert.Equal("a:=2 (1:0>0)", Planned(new() { ["a"] = 2 }, File(1, "a", 1, "a", 2)));
        Assert.Equal("a:=2 (1:>0)", Planned(new() { ["a"] = 2 }, File(1, null, 0, "a", 2)));
        Assert.Equal("a:-1 b:=1 (1:0>1)", Planned(new() { ["a"] = 1, ["b"] = 1 }, File(1, "a", 1, "b", 1)));
        Assert.Equal("a:-1!+? (1:0>0)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, "a", 0) with { StandsIsServers = false }));
        Assert.Equal("a:-1! b:+1 (1:0>1)", Planned(new() { ["a"] = 1 }, File(1, "a", 1, "b", 0) with { Carries = true, StandsIsServers = false }));
    }

    /// <summary>A file that gets another spelling of its name stays where it is: taken from the one it would be gone by the
    /// other. One whose folder alone does so isn't moved at all.</summary>
    [Fact]
    public void What_the_disk_takes_for_the_same_name_stays()
    {
        const string One = "caf\u00e9", Two = "cafe\u0301";
        Assert.Equal($"{Two}:-1+1~{One} (1:0>0)", Planned(new() { [One] = 1 }, File(1, One, 1, Two, 1)));
        Assert.Equal($"{Two}:-1+2~{One} (1:0>0)", Planned(new() { [One] = 1 }, File(1, One, 1, Two, 2)));
        Assert.Equal($"{Two}:+/~{One} (1:0>0) | {Two}/a:=1~{One}/a (2:0>0) | {Two}/b:-2+3~{One}/b (3:0>0)", Planned(new() { [One] = 0, [One + "/a"] = 1, [One + "/b"] = 2 },
            Folder(1, One, Two), File(2, One + "/a", 1, Two + "/a", 1), File(3, One + "/b", 2, Two + "/b", 3)));
        Assert.Equal(" ; 1 EditedHere", Planned(new() { [One] = 9 }, File(1, One, 1, Two, 2)));
        // Another item comes to what is its name by the other still. Where the system takes both for one, the one there is kept up.
        Assert.Equal(DiskNames.Same(One, Two) ? $"{Two}:-1+1~{One} (1:0>0v) ; 2 InTheWay" : " ; 1 InTheWay ; 2 InTheWay", Planned(new() { [One] = 1 }, File(1, One, 1, Two, 1), File(2, null, 0, One, 2)));
    }

    [Fact]
    public void A_file_not_there_any_more_is_brought_or_told()
    {
        Assert.Equal("a:+2 (1:0>0)", Planned([], File(1, "a", 1, "a", 2)));
        Assert.Equal("a: (1:0>)", Planned([], File(1, "a", 1, null, 0)));
        Assert.Equal(" ; 1 EditedHere", Planned([], File(1, "a", 1, "b", 1) with { Carries = true }));
    }

    [Fact]
    public void What_cannot_be_landed_is_left_with_all_that_depends_on_it()
    {
        Assert.Equal(" ; 1 EditedHere", Planned(new() { ["a"] = 9 }, File(1, "a", 1, "a", 2)));
        Assert.Equal(" ; 1 InTheWay", Planned(new() { ["a"] = 9 }, File(1, null, 0, "a", 2)));
        Assert.Equal(" ; 1 InTheWay", Planned(new() { ["a"] = 0 }, File(1, null, 0, "a", 2)));
        Assert.Equal(" ; 1 InTheWay", Planned(new() { ["a"] = 9 }, Folder(1, null, "a")));
        Assert.Equal(" ; 1 InTheWay", Planned(new() { ["a"] = 9 }, File(1, null, 0, "a/b", 2)));
        Assert.Equal(" ; 1 InTheWay", Planned(new() { ["a"] = 1, ["b"] = 9 }, File(1, "a", 1, "b", 1)));
        Assert.Equal(" ; 1 Conflict ; 2 Conflict", Planned([], File(1, null, 0, "a", 1), File(2, null, 0, "a", 2)));
        Assert.Equal("d:+4 (3:>0) ; 1 EditedHere ; 2 EditedHere", Planned(new() { ["a"] = 1, ["b"] = 9 }, File(1, "a", 1, "b", 1), File(2, "b", 2, "c", 2), File(3, null, 0, "d", 4)));

        Disk disk = new(new() { ["a"] = 1, ["b"] = 2 }) { Others = { ["l"] = new(LandingThere.Link), ["p"] = new(LandingThere.Other), ["r"] = new(LandingThere.File), ["h"] = new(LandingThere.Held) }, Bars = { ["b"] = LeftWhy.CheckedOut, ["x"] = LeftWhy.OutsideMapping } };
        Assert.Equal("r:-3+4 (6:0>0) ; 1 IsLink ; 5 IsLink ; 2 Refused ; 3 CheckedOut ; 4 OutsideMapping ; 7 HeldByAnother ; 8 InTheWay", Told(LandingPlanner.Plan(
            [File(1, "l", 1, null, 0), File(2, "p", 1, "p", 2), File(3, "b", 2, null, 0), File(4, "a", 1, "x", 1), File(5, "c", 1, "l", 1), File(6, "r", 3, "r", 4), File(7, null, 0, "h", 1), Folder(8, null, "h/f")], disk)));
    }

    [Fact]
    public void What_changes_between_file_and_folder_goes_with_all_below_it()
    {
        Dictionary<string, int> folder = new() { ["p"] = 0, ["p/a"] = 1, ["p/q"] = 0, ["p/q/b"] = 2, ["z"] = 8 };
        Assert.Equal("z:-8+9 (6:0>0) | p:+3-/ p/a:-1 p/q:-/ p/q/b:-2 (1:0>v 2:1> 3:2> 4:3> 5:>0)", Planned(folder,
            Folder(1, "p", null), File(2, "p/a", 1, null, 0), Folder(3, "p/q", null), File(4, "p/q/b", 2, null, 0), File(5, null, 0, "p", 3), File(6, "z", 8, "z", 9)));
        Assert.Equal("p:-1+/ p/a:+2 p/b:+3 (1:0>v 2:>0 3:>1 4:>2)", Planned(new() { ["p"] = 1 },
            File(1, "p", 1, null, 0), Folder(2, null, "p"), File(3, null, 0, "p/a", 2), File(4, null, 0, "p/b", 3)));
        Assert.Equal("p:-1+/ p/a:+2 (1:0> 3:>1)", Planned(new() { ["p"] = 1 }, File(1, "p", 1, null, 0), File(3, null, 0, "p/a", 2)));
        Assert.Equal(" ; 1 EditedHere ; 2 EditedHere ; 3 EditedHere", Planned(new() { ["p"] = 0, ["p/a"] = 9 }, Folder(1, "p", null), File(2, "p/a", 1, null, 0), File(3, null, 0, "p", 3)));
    }

    /// <summary>A folder goes only once it is empty, so after all it held, in whichever batch that is.</summary>
    [Fact]
    public void Folders_to_be_there_come_first_and_those_to_go_last_the_deepest_first()
    {
        Assert.Equal("m:+/ (9:>0) | a/b/x:-1 n/b/x:+1 (3:0>1) | a/y:-2 n/y:+2 (4:0>1) | a/b:-/ n/b:+/ (2:0>1) | a:-/ n:+/ (1:0>1)", Planned(new() { ["a"] = 0, ["a/b"] = 0, ["a/b/x"] = 1, ["a/y"] = 2 },
            Folder(1, "a", "n"), Folder(2, "a/b", "n/b"), File(3, "a/b/x", 1, "n/b/x", 1), File(4, "a/y", 2, "n/y", 2), Folder(9, null, "m")));
    }

    /// <summary>A unit that takes folders away comes after all files, so one that holds a file of it goes with it.</summary>
    [Fact]
    public void A_folder_goes_after_the_file_in_it_that_another_folder_waits_for()
    {
        Dictionary<string, int> disk = new() { ["a"] = 0, ["a/s"] = 0, ["d"] = 0, ["d/x"] = 1 };
        Assert.Equal("a:+1-/ a/s:-/ d:-/ d/x:-1 (1:0>v 2:1> 3:2> 4:3>0)", Planned(disk, Folder(1, "a", null), Folder(2, "a/s", null), Folder(3, "d", null), File(4, "d/x", 1, "a", 1)));
    }

    /// <summary>A folder another comes to stays on the disk, so what is below it needn't wait, nor be left with what is
    /// below it too.</summary>
    [Fact]
    public void Of_two_folders_that_swap_names_only_what_can_not_be_touched_is_left()
    {
        Dictionary<string, int> holds = new() { ["a"] = 0, ["a/s"] = 0, ["a/t"] = 0, ["b"] = 0, ["b/s"] = 0, ["b/t"] = 0 };
        Landing[] swaps = [Folder(1, "a", "b"), Folder(2, "b", "a"), Folder(3, "a/s", "b/s"), Folder(4, "b/s", "a/s"), Folder(5, "a/t", "b/t"), Folder(6, "b/t", "a/t")];
        LandingPlan plan = LandingPlanner.Plan(swaps, new Disk(holds) { Bars = { ["a/s"] = LeftWhy.IsLink } });
        Assert.Equal([3, 4], plan.Left.Select(left => left.Landing.ItemId).Order());
        Assert.Equal([2, 2], plan.Units.Select(unit => unit.Landings.Length));
    }

    /// <summary>Where the disk takes two spellings for one name, the file itself gets the other; else it is another file.</summary>
    [Fact]
    public void A_name_spelled_otherwise_is_one_file_where_the_disk_says_so()
    {
        Dictionary<string, int> disk = new() { ["a"] = 1 };
        Assert.Equal(PathNames.Same("a", "A") ? "A:-1+1~a (1:0>0)" : "A:+1 a:-1 (1:1>0)", Planned(disk, File(1, "a", 1, "A", 1)));
        Assert.Equal(PathNames.Same("a", "A") ? "D:+/~d (1:0>0)" : "D:+/ d:-/ (1:1>0)", Planned(new() { ["d"] = 0 }, Folder(1, "d", "D")));
    }

    /// <summary>Any change of a tree into another: each path is in one unit, and its units done one after the other, each
    /// taking away all it has to before it puts anything, make the one tree of the other.</summary>
    [Fact]
    public void Any_tree_becomes_any_other()
    {
        Random random = new(20270101);
        for (int round = 0; round < 400; round++)
        {
            (Dictionary<int, (string Path, int Holds)> had, Dictionary<int, (string Path, int Holds)> has) = (Tree(random, 0), Tree(random, 100));
            Landing[] landings = [.. had.Keys.Union(has.Keys).Order().Select(id => LandingOf(id, had.TryGetValue(id, out (string, int) from) ? from : null, has.TryGetValue(id, out (string, int) to) ? to : null))];
            random.Shuffle(landings);
            Dictionary<string, int> disk = had.Values.ToDictionary(one => one.Path, one => one.Holds);
            LandingPlan plan = LandingPlanner.Plan(landings, new Disk(new(disk)));
            Assert.Empty(plan.Left);
            Assert.Equal(landings.Length, plan.Count);
            Assert.Equal(plan.Units.Sum(unit => unit.Paths.Length), plan.Units.SelectMany(unit => unit.Paths).Select(path => path.At).Distinct(PathNames.Comparer).Count());
            foreach (LandingUnit unit in plan.Units)
            {
                Do(unit, disk);
            }
            Assert.Equal(has.Values.Select(one => (one.Path, one.Holds)).Order(), disk.Select(one => (one.Key, one.Value)).Order());
        }
    }

    private static void Do(LandingUnit unit, Dictionary<string, int> disk)
    {
        foreach (JournalPath path in unit.Paths.Where(path => path.Before is not null))
        {
            Assert.True(disk.Remove(NameOf(path.At), out int held) && Hash(held) == path.Before!.Hash, $"{NameOf(path.At)} isn't what was to go: {Told(new LandingPlan([unit], []))}");
        }
        Remove(unit, disk);
        foreach (JournalPath path in unit.Paths.Where(path => path.Folder == true || path.After is not null))
        {
            string name = NameOf(path.At);
            Assert.False(name.Contains('/') && disk.GetValueOrDefault(name[..name.LastIndexOf('/')]) != 0, $"{name} is put below a file");
            int holds = path.After is { } after ? NumberOf(after.Hash!.Value) : 0;
            Assert.Equal(path.Stands || (path.Folder == true && disk.ContainsKey(name)), disk.ContainsKey(name));
            disk[name] = holds;
        }
    }

    private static void Remove(LandingUnit unit, Dictionary<string, int> disk)
    {
        foreach (string folder in unit.Paths.Where(path => path.Folder == false).Select(path => NameOf(path.At)).Reverse())
        {
            if (disk.GetValueOrDefault(folder, 1) == 0 && !disk.Keys.Any(name => name.StartsWith(folder + "/", StringComparison.Ordinal)))
            {
                disk.Remove(folder);
            }
        }
    }

    private static Landing LandingOf(int id, (string Path, int Holds)? from, (string Path, int Holds)? to)
    {
        bool isFolder = (from ?? to)!.Value.Holds == 0;
        return isFolder ? Folder(id, from?.Path, to?.Path) : File(id, from?.Path, from?.Holds ?? 0, to?.Path, to?.Holds ?? 0);
    }

    /// <summary>A few items, folders by even numbers, each in a folder there is; another tree has some of the same.</summary>
    private static Dictionary<int, (string Path, int Holds)> Tree(Random random, int holds)
    {
        Dictionary<int, (string Path, int Holds)> tree = [];
        HashSet<string> names = [];
        int[] ids = [.. Enumerable.Range(1, 12)];
        random.Shuffle(ids);
        foreach (int id in ids.Take(random.Next(1, 12)))
        {
            string[] folders = [.. tree.Values.Where(one => one.Holds == 0).Select(one => one.Path + "/"), ""];
            string path = folders[random.Next(folders.Length)] + (char)('a' + random.Next(4));
            if (names.Add(path))
            {
                tree.Add(id, (path, id % 2 == 0 ? 0 : 1 + random.Next(3) + holds * random.Next(2)));
            }
        }
        return tree;
    }
}

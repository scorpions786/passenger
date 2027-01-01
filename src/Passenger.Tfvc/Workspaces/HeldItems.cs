using System.Runtime.InteropServices;

namespace Passenger.Tfvc;

/// <summary>A file of its server's as a workspace has it, before any change made here.</summary>
/// <param name="Path">Its path as the server spells it.</param>
/// <param name="Version">The changeset that made what the workspace has.</param>
/// <param name="Hash">Null where the server names none.</param>
public readonly record struct HeldItem(string Path, int Version, Md5? Hash, long Length);

/// <summary>The files a workspace has, unchanging, in arrays: a workspace of 100,000 keeps about 100 bytes for each, where
/// an object and two strings for each would be several times that.</summary>
public sealed class HeldItems
{
    public static readonly HeldItems None = new Gathering().Made();

    /// <summary>The folders with a file in them, in order.</summary>
    private readonly string[] folders;

    /// <summary>Where each folder's rows end; they begin where those of the folder before it do.</summary>
    private readonly int[] ends;
    private readonly Row[] rows;

    /// <summary>The rows' names, one after another.</summary>
    private readonly char[] names;

    /// <summary>What the few items a pending rename moved are called on the server.</summary>
    private readonly Dictionary<string, string> moved;

    /// <summary>Where the few are that are elsewhere than their workspace's folders put them, or nowhere here.</summary>
    private readonly Dictionary<string, string> places;

    private HeldItems(Guid stamp, string[] folders, int[] ends, Row[] rows, char[] names, Dictionary<string, string> moved, Dictionary<string, string> places) =>
        (Stamp, this.folders, this.ends, this.rows, this.names, this.moved, this.places) = (stamp, folders, ends, rows, names, moved, places);

    /// <summary>Its own, by which a file that goes with these knows them.</summary>
    internal Guid Stamp { get; }

    public int Count => rows.Length;

    public int FolderCount => folders.Length;

    /// <summary>A file by its path, whatever case it is asked for in; null for one the workspace doesn't have.</summary>
    public HeldItem? Find(string item)
    {
        int slash = item.LastIndexOf('/');
        int folder = slash <= 0 ? -1 : Array.BinarySearch(folders, slash == 1 ? ServerPaths.Root : item[..slash], ServerPaths.Comparer);
        if (folder < 0)
        {
            return null;
        }
        ReadOnlySpan<char> name = item.AsSpan(slash + 1);
        (int low, int high) = (StartOf(folder), ends[folder] - 1);
        while (low <= high)
        {
            int middle = low + ((high - low) / 2);
            int order = NameOf(middle).CompareTo(name, StringComparison.OrdinalIgnoreCase);
            if (order == 0)
            {
                return At(folder, middle);
            }
            (low, high) = order < 0 ? (middle + 1, high) : (low, middle - 1);
        }
        return null;
    }

    /// <summary>What an item is called on the server, which a rename pending on it or on a folder over it changes only here.</summary>
    public string CommittedOf(string item) => moved.GetValueOrDefault(item) ?? item;

    /// <summary>Where a file is that its server says is elsewhere than the workspace's folders put it, empty for one that is
    /// nowhere on this machine; null for every other.</summary>
    internal string? PlaceOf(string item) => places.GetValueOrDefault(item);

    /// <summary>Whether they are the same files at the same versions in the same places.</summary>
    internal bool Same(HeldItems other) =>
        folders.AsSpan().SequenceEqual(other.folders) && ends.AsSpan().SequenceEqual(other.ends) && names.AsSpan().SequenceEqual(other.names)
        && rows.AsSpan().SequenceEqual(other.rows) && Alike(moved, other.moved) && Alike(places, other.places);

    private static bool Alike(Dictionary<string, string> one, Dictionary<string, string> other) =>
        one.Count == other.Count && one.All(each => other.TryGetValue(each.Key, out string? value) && value == each.Value);

    /// <summary>These but for what <paramref name="asked"/> names, which is as <paramref name="answered"/> has it.</summary>
    internal HeldItems With(IReadOnlyList<ItemSpec> asked, Gathering answered)
    {
        HashSet<string> files = new(asked.Where(spec => spec.Recursion == RecursionType.None).Select(spec => spec.Item), ServerPaths.Comparer);
        string[] whole = [.. asked.Where(spec => spec.Recursion != RecursionType.None).Select(spec => spec.Item)];
        for (int folder = 0; folder < folders.Length; folder++)
        {
            if (whole.Any(item => ServerPaths.Within(folders[folder], item)))
            {
                continue;
            }
            foreach (HeldItem item in FilesOf(folder))
            {
                if (!files.Contains(item.Path))
                {
                    answered.Add(item, CommittedOf(item.Path), PlaceOf(item.Path));
                }
            }
        }
        return answered.Made();
    }

    /// <summary>Which folders lie at or below one of the server's, by their number.</summary>
    public IEnumerable<int> FoldersWithin(string folder)
    {
        int own = Array.BinarySearch(folders, folder, ServerPaths.Comparer);
        if (own >= 0 && folder != ServerPaths.Root)
        {
            yield return own;
        }
        // Those below begin alike, so they lie together; "$/a-b" may lie between "$/a" and them.
        string beginning = folder.EndsWith('/') ? folder : folder + "/";
        int first = Array.BinarySearch(folders, beginning, ServerPaths.Comparer);
        for (int at = first < 0 ? ~first : first; at < folders.Length && folders[at].StartsWith(beginning, StringComparison.OrdinalIgnoreCase); at++)
        {
            yield return at;
        }
    }

    public string FolderAt(int folder) => folders[folder];

    public IEnumerable<HeldItem> FilesOf(int folder)
    {
        for (int at = StartOf(folder); at < ends[folder]; at++)
        {
            yield return At(folder, at);
        }
    }

    private int StartOf(int folder) => folder == 0 ? 0 : ends[folder - 1];

    private ReadOnlySpan<char> NameOf(int row) => names.AsSpan((row == 0 ? 0 : rows[row - 1].NameEnd)..rows[row].NameEnd);

    private HeldItem At(int folder, int row) =>
        new(ServerPaths.Join(folders[folder], NameOf(row)), rows[row].Version, rows[row].Hash == default ? null : rows[row].Hash, rows[row].Length);

    /// <summary>Writes them for <see cref="Read"/>, on this machine: numbers as it holds them.</summary>
    internal void Write(BinaryWriter to)
    {
        to.Write(Stamp.ToByteArray());
        to.Write(folders.Length);
        for (int at = 0; at < folders.Length; at++)
        {
            to.Write(folders[at]);
            to.Write(ends[at]);
        }
        to.Write(rows.Length);
        to.Write(MemoryMarshal.AsBytes(rows));
        to.Write(names.Length);
        to.Write(MemoryMarshal.AsBytes(names));
        foreach (Dictionary<string, string> few in new[] { moved, places })
        {
            to.Write(few.Count);
            foreach ((string item, string value) in few)
            {
                to.Write(item);
                to.Write(value);
            }
        }
    }

    /// <summary>What <see cref="Write"/> wrote; an <see cref="InvalidDataException"/> where it is not that.</summary>
    internal static HeldItems Read(BinaryReader from)
    {
        Span<byte> stamp = stackalloc byte[16];
        from.BaseStream.ReadExactly(stamp);
        string[] folders = new string[Counted(from, sizeof(int))];
        int[] ends = new int[folders.Length];
        for (int at = 0; at < folders.Length; at++)
        {
            folders[at] = from.ReadString();
            ends[at] = from.ReadInt32();
        }
        Row[] rows = new Row[Counted(from, Marshal.SizeOf<Row>())];
        from.BaseStream.ReadExactly(MemoryMarshal.AsBytes(rows.AsSpan()));
        char[] names = new char[Counted(from, sizeof(char))];
        from.BaseStream.ReadExactly(MemoryMarshal.AsBytes(names.AsSpan()));
        (Dictionary<string, string> moved, Dictionary<string, string> places) = (Few(from), Few(from));
        return Rises(ends, end => end, rows.Length) && Rises(rows, row => row.NameEnd, names.Length)
            ? new HeldItems(new Guid(stamp), folders, ends, rows, names, moved, places) : throw new InvalidDataException();
    }

    private static Dictionary<string, string> Few(BinaryReader from)
    {
        Dictionary<string, string> few = new(ServerPaths.Comparer);
        for (int left = Counted(from, sizeof(short)); left > 0; left--)
        {
            few[from.ReadString()] = from.ReadString();
        }
        return few;
    }

    /// <summary>How many of something a file says it holds: no more than it has room for.</summary>
    private static int Counted(BinaryReader from, int least) =>
        from.ReadInt32() is >= 0 and int count && count <= (from.BaseStream.Length - from.BaseStream.Position) / least ? count : throw new InvalidDataException();

    private static bool Rises<T>(T[] ordered, Func<T, int> end, int last)
    {
        int before = 0;
        foreach (T each in ordered)
        {
            if (end(each) < before)
            {
                return false;
            }
            before = end(each);
        }
        return before == last;
    }

    /// <summary>A file: no hash is all noughts, which no content's is.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Row(Md5 Hash, long Length, int Version, int NameEnd);

    /// <summary>Gathers them as a server's answer comes, in any order; one told twice is held once.</summary>
    internal sealed class Gathering
    {
        private readonly Dictionary<string, int> numbers = new(ServerPaths.Comparer);
        private readonly List<string> folders = [];
        private readonly List<char> names = [];
        private readonly List<(int Folder, int Name, Row Row)> rows = [];
        private readonly Dictionary<string, string> moved = new(ServerPaths.Comparer);
        private readonly Dictionary<string, string> places = new(ServerPaths.Comparer);

        /// <param name="committed">What it is called on the server, where that is something else.</param>
        /// <param name="place">Where it is, as <see cref="PlaceOf"/> says it.</param>
        public void Add(HeldItem item, string? committed = null, string? place = null)
        {
            int slash = item.Path.LastIndexOf('/');
            if (slash <= 0)
            {
                return;
            }
            ReadOnlySpan<char> folder = slash == 1 ? ServerPaths.Root : item.Path.AsSpan(0, slash);
            if (!numbers.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(folder, out int number))
            {
                number = folders.Count;
                folders.Add(folder.ToString());
                numbers.Add(folders[number], number);
            }
            int name = names.Count;
            names.AddRange(item.Path.AsSpan(slash + 1));
            rows.Add((number, name, new Row(item.Hash ?? default, item.Length, item.Version, names.Count)));
            if (committed is { Length: > 0 } && !ServerPaths.Same(committed, item.Path))
            {
                moved[item.Path] = committed;
            }
            if (place is not null)
            {
                places[item.Path] = place;
            }
        }

        public HeldItems Made()
        {
            string[] ordered = [.. folders];
            int[] numbered = [.. Enumerable.Range(0, ordered.Length)];
            Array.Sort(ordered, numbered, ServerPaths.Comparer);
            int[] order = new int[numbered.Length];
            for (int at = 0; at < numbered.Length; at++)
            {
                order[numbered[at]] = at;
            }
            rows.Sort((one, other) => order[one.Folder] != order[other.Folder] ? order[one.Folder].CompareTo(order[other.Folder]) : Name(one).CompareTo(Name(other), StringComparison.OrdinalIgnoreCase));
            int[] ends = new int[ordered.Length];
            List<Row> kept = new(rows.Count);
            List<char> spelled = new(names.Count);
            for (int at = 0; at < rows.Count; at++)
            {
                (int Folder, int Name, Row Row) row = rows[at];
                if (at == 0 || rows[at - 1].Folder != row.Folder || !Name(rows[at - 1]).Equals(Name(row), StringComparison.OrdinalIgnoreCase))
                {
                    spelled.AddRange(Name(row));
                    kept.Add(row.Row with { NameEnd = spelled.Count });
                }
                ends[order[row.Folder]] = kept.Count;
            }
            return new HeldItems(Guid.NewGuid(), ordered, ends, [.. kept], [.. spelled], moved, places);
        }

        private ReadOnlySpan<char> Name((int Folder, int Name, Row Row) row) => CollectionsMarshal.AsSpan(names)[row.Name..row.Row.NameEnd];
    }
}

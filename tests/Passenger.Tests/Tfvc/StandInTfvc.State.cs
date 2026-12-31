using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>What the server holds: every item with its history, and the changesets that made it.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>A change's kinds as TEE's whole numbers have them on the wire, a bit each.</summary>
    private const int Added = 1, Edited = 2, Encoded = 4, Renamed = 8, Deleted = 16, Undeleted = 32, Branched = 64, Merged = 128, Locked = 256;

    private const int FolderEncoding = -3, BinaryEncoding = -1, Unchanged = -2, Utf8 = 65001;

    /// <summary>The number TEE knows a file by whose content was destroyed.</summary>
    private const int DestroyedFile = 1023;

    /// <summary>Who made what the server began with.</summary>
    private const string ServerAccount = @"CORP\tfsservice";

    private static readonly (int Bit, string Name)[] Kinds =
        [(Added, "Add"), (Edited, "Edit"), (Encoded, "Encoding"), (Renamed, "Rename"), (Deleted, "Delete"), (Undeleted, "Undelete"), (Branched, "Branch"), (Merged, "Merge"), (Locked, "Lock")];

    private readonly Dictionary<int, StandInItem> items = [];
    private readonly Dictionary<string, StandInItem> current = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, StandInContent> contents = [];
    private readonly List<StandInChangeset> changesets = [];
    private int nextItem = 1;
    private int nextFile = DestroyedFile;
    private int nextDeletion;

    /// <summary>The changesets in order, the first the one that made the root.</summary>
    public IReadOnlyList<StandInChangeset> Changesets => Kept(changesets);

    /// <summary>The newest changeset's number.</summary>
    public int Latest => Changesets[^1].Number;

    private XNamespace Space => table.Namespace("Repository v5.0");

    /// <summary>A path of this computer's as the client must send it.</summary>
    public static string Wire(string local) => StandInPaths.Wire(local);

    /// <summary>Checks changes in as another person's client would, and gives the changeset's number.</summary>
    public int Commit(string comment, params StandInChange[] changes) => Commit(new StandInCheckIn(comment), changes);

    /// <summary>Checks changes in as a person's client would, in their order: folders not there yet are made on the way.</summary>
    public int Commit(StandInCheckIn checkIn, params StandInChange[] changes)
    {
        lock (gate)
        {
            int number = changesets.Count + 1;
            foreach (StandInChange change in changes)
            {
                Make(number, change);
            }
            Close(new StandInChangeset(number, checkIn.Owner, checkIn.Owner, checkIn.Date ?? Moment(number), checkIn.Comment, [])
            {
                Notes = checkIn.Notes,
                PolicyOverride = checkIn.PolicyOverride,
                PolicyFailures = checkIn.PolicyFailures,
            });
            return number;
        }
    }

    /// <summary>A file's bytes in a changeset, or the newest; null where there is none.</summary>
    public byte[]? Content(string serverPath, int version = int.MaxValue)
    {
        lock (gate)
        {
            return items.Values.Select(item => item.At(version)).FirstOrDefault(at => at is { DeletionId: 0 } && StandInPaths.Same(at.Path, serverPath))?.Content?.Bytes;
        }
    }

    /// <summary>The items there now, by server path.</summary>
    public IReadOnlyList<string> Items()
    {
        lock (gate)
        {
            return [.. current.Keys.Order(StandInPaths.TopDown)];
        }
    }

    /// <summary>Destroys the content of a file's newest version, which keeps its place in the history.</summary>
    public void DestroyContent(string serverPath)
    {
        lock (gate)
        {
            StandInItem item = There(serverPath);
            item.Revisions[^1] = item.Latest with { Content = item.Latest.Content! with { Id = DestroyedFile } };
        }
    }

    /// <summary>When a changeset is made that says no date: an hour after the one before, so that a date means the same in
    /// every run.</summary>
    public static DateTimeOffset Moment(int changeset) => new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).AddHours(changeset);

    private DateTimeOffset DateOf(int changeset) => changesets[changeset - 1].Date;

    private StandInItem There(string serverPath) =>
        current.GetValueOrDefault(serverPath) ?? throw new InvalidOperationException($"The stand-in has no {serverPath}");

    private void Make(int number, StandInChange change)
    {
        switch (change.Kind)
        {
            case StandInChangeKind.Put when current.TryGetValue(change.ServerPath, out StandInItem? item):
                int recoded = change.Encoding == item.Latest.Encoding ? 0 : Encoded;
                Write(item, item.Latest with { Changeset = number, Types = Edited | recoded, Encoding = change.Encoding, Content = NewContent(change.Content!), From = null });
                break;
            case StandInChangeKind.Put:
                WriteNew(new StandInItem(++nextItem, isFolder: false), number, change.ServerPath, change.Encoding, NewContent(change.Content!));
                break;
            case StandInChangeKind.Folder:
                MakeFolder(number, change.ServerPath);
                break;
            case StandInChangeKind.Delete:
                WriteDeleted(There(change.ServerPath), number);
                break;
            case StandInChangeKind.Branch or StandInChangeKind.Undelete or StandInChangeKind.Merge:
                throw new InvalidOperationException($"The stand-in checks no {change.Kind} in: a workspace's row can be set to one ({change.ServerPath})");
            default:
                if (current.ContainsKey(change.To!) && !StandInPaths.Same(change.To!, change.ServerPath))
                {
                    throw new InvalidOperationException($"The stand-in already has {change.To}");
                }
                There(change.ServerPath);
                WriteMoved(number, path => StandInPaths.Under(path, change.ServerPath) ? StandInPaths.Moved(path, change.ServerPath, change.To!) : path);
                break;
        }
    }

    /// <summary>Every folder down to a path, those that aren't there yet made.</summary>
    private void MakeFolder(int number, string path)
    {
        if (path == StandInPaths.Root || current.TryGetValue(path, out StandInItem? there) && there.IsFolder)
        {
            return;
        }
        if (there is not null)
        {
            throw new InvalidOperationException($"The stand-in has a file at {path}, where a folder is to be");
        }
        WriteNew(new StandInItem(++nextItem, isFolder: true), number, path, FolderEncoding, null);
    }

    private void WriteNew(StandInItem item, int number, string path, int encoding, StandInContent? content)
    {
        MakeFolder(number, StandInPaths.Parent(path));
        items[item.Id] = item;
        Write(item, new StandInRevision(number, path, encoding) { Types = Added | Encoded | (item.IsFolder ? 0 : Edited), Content = content });
    }

    /// <summary>Deletes an item with all that is in it, under one deletion's number.</summary>
    private void WriteDeleted(StandInItem root, int number)
    {
        nextDeletion++;
        string folder = root.Latest.Path;
        foreach (StandInItem item in current.Values.Where(item => StandInPaths.Under(item.Latest.Path, folder)).ToArray())
        {
            Write(item, item.Latest with { Changeset = number, Types = Deleted, DeletionId = nextDeletion, ByParent = item != root, From = null });
        }
    }

    /// <summary>Moves every item whose path becomes another, all at once, so that two can trade names. An item keeps its
    /// number through it: history follows it.</summary>
    private void WriteMoved(int number, Func<string, string> to)
    {
        (StandInItem Item, string To)[] moved = [.. current.Values.Select(item => (item, to(item.Latest.Path))).Where(move => move.Item2 != move.item.Latest.Path)];
        foreach ((StandInItem item, string _) in moved)
        {
            current.Remove(item.Latest.Path);
        }
        // Folders before what is in them, or one that is moved with a file would be made anew for the file.
        foreach ((StandInItem item, string path) in moved.OrderBy(move => move.To, StandInPaths.TopDown))
        {
            MakeFolder(number, StandInPaths.Parent(path));
            Write(item, item.Latest with { Changeset = number, Path = path, Types = Renamed, From = item.Latest.Path });
        }
    }

    /// <summary>An item's next version; more than one change to it in a changeset are one.</summary>
    private void Write(StandInItem item, StandInRevision revision)
    {
        if (item.Revisions.Count > 0)
        {
            StandInRevision last = item.Latest;
            if (current.GetValueOrDefault(last.Path) == item)
            {
                current.Remove(last.Path);
            }
            if (last.Changeset == revision.Changeset)
            {
                item.Revisions.RemoveAt(item.Revisions.Count - 1);
                revision = revision with { Types = revision.Types | last.Types, From = last.From ?? revision.From };
            }
        }
        item.Revisions.Add(revision);
        if (revision.DeletionId == 0)
        {
            current[revision.Path] = item;
        }
    }

    /// <summary>Keeps a changeset with the changes made under its number.</summary>
    private void Close(StandInChangeset changeset) => changesets.Add(changeset with
    {
        Changes = [.. Made(changeset.Number).Select(made => new StandInCommitted(made.Item.Id, made.Revision.Path, Named(made.Revision.Types), made.Revision.From))],
    });

    /// <summary>What a changeset changed, in TEE's order of paths.</summary>
    private IEnumerable<(StandInItem Item, StandInRevision Revision)> Made(int changeset) => items.Values
        .SelectMany(item => item.Revisions.Where(revision => revision.Changeset == changeset).Select(revision => (Item: item, Revision: revision)))
        .OrderBy(made => made.Revision.Path, StandInPaths.TopDown);

    private StandInContent NewContent(byte[] bytes)
    {
        StandInContent content = new(++nextFile, bytes, MD5.HashData(bytes));
        contents[content.Id] = content;
        return content;
    }

    /// <summary>A change's kinds by name, as the table's ChangeType lists them.</summary>
    internal static string Named(int types) => types == 0 ? "None" : string.Join(' ', Kinds.Where(kind => (types & kind.Bit) != 0).Select(kind => kind.Name));

    /// <summary>A file's address after the download service's: a query some of whose values are escaped already and some, the
    /// collection's path, are not, as TEE warns.</summary>
    private string DownloadUrl(int file) => $"fid={file}&ts=637134336000000000&s={Uri.EscapeDataString(Signature(file))}&cp={CollectionPath}/";

    private string? DownloadUrl(StandInContent? content) => content is null ? null : DownloadUrl(content.Id);

    private static string Signature(int file) => Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes($"signed {file}")));

    private XElement Row(string type, params (string Name, object? Value)[] members) => table.Row(Space, type, members);

    private static XElement[] Rows(XElement asked, string name) => [.. asked.Element(asked.Name.Namespace + name)?.Elements() ?? []];

    private static string? Str(XElement asked, string name) => asked.Element(asked.Name.Namespace + name)?.Value;

    private static int Int(XElement asked, string name) => Number(Str(asked, name) ?? "0");

    private static bool Flag(XElement asked, string name) => Str(asked, name) == "true";

    private static string? At(XElement row, string name) => row.Attribute(name)?.Value;

    /// <summary>A date a client sends. TEE writes every one in UTC and says so; one that says no zone a server could read as
    /// its own hour, but for the first moment there is, which is no date.</summary>
    private static DateTimeOffset Date(string text)
    {
        DateTimeOffset date = DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        return date == DateTimeOffset.MinValue || text[^1] == 'Z' || text.LastIndexOfAny(['+', '-']) > text.IndexOf('T', StringComparison.Ordinal) ? date : throw new NotModelledException($"the date {text} without its zone");
    }

    private static int Number(string text) => int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Refuses the filters of attributes and of a changeset's properties. An item's, which TEE sends with most
    /// requests off Windows, are taken: no item here has a property to answer with.</summary>
    private static void NoFilters(XElement asked)
    {
        foreach (string name in new[] { "itemAttributeFilters", "changesetPropertyFilters" })
        {
            if (Rows(asked, name).Length > 0)
            {
                throw new NotModelledException($"{asked.Name.LocalName} with {name}");
            }
        }
    }

    /// <summary>Refuses the bits of a request's options beyond those modelled.</summary>
    private static int Options(XElement asked, string name, int modelled)
    {
        int given = Int(asked, name);
        return (given & ~modelled) == 0 ? given : throw new NotModelledException($"{asked.Name.LocalName} with {name} {given & ~modelled}");
    }

    /// <summary>The items a request names. As TEE's ParsedItemSpec has it, a path with full recursion that is no folder's
    /// means everything of that name, in the folder it is in and below.</summary>
    private StandInSpec Spec(XElement row)
    {
        string path = At(row, "item") ?? throw new MalformedException("an ItemSpec without an item");
        string recursion = At(row, "recurse") ?? "None";
        string name = StandInPaths.Name(path);
        bool isPattern = StandInPaths.IsPattern(name) || recursion == "Full" && name.Length > 0 && !IsFolder(path);
        string folder = isPattern ? StandInPaths.Parent(path) : path;
        if (!StandInPaths.Written(path) || StandInPaths.IsPattern(folder))
        {
            throw new MalformedException($"the path \"{path}\", which TEE doesn't write");
        }
        return new StandInSpec(folder, isPattern ? name : null, recursion, Number(At(row, "did") ?? "0"));
    }

    /// <summary>Whether a path is or was a folder's, on the server or in a workspace.</summary>
    private bool IsFolder(string path)
    {
        string?[] places = [path, .. StandInPaths.IsServer(path) ? [] : workspaces.Select(workspace => workspace.ServerFor(path).Path)];
        return items.Values.Any(item => item.IsFolder && item.Revisions.Exists(revision => places.Contains(revision.Path, StringComparer.OrdinalIgnoreCase)))
            || workspaces.Any(workspace => workspace.Seen().Any(seen => seen.Item.IsFolder && (places.Contains(seen.Target, StringComparer.OrdinalIgnoreCase) || places.Contains(seen.Local, StringComparer.OrdinalIgnoreCase))));
    }
}

/// <summary>A change another person's client checks in, or pends.</summary>
public sealed record StandInChange
{
    private StandInChange(StandInChangeKind kind, string serverPath) => (Kind, ServerPath) = (kind, serverPath);

    public string ServerPath { get; }

    internal StandInChangeKind Kind { get; }

    internal string? To { get; private init; }

    internal string? From { get; private init; }

    internal byte[]? Content { get; private init; }

    internal int Encoding { get; private init; }

    /// <summary>A file's text in an encoding, by its code page; UTF-8 without a mark where none is given.</summary>
    public static StandInChange Put(string serverPath, string text, int encoding = 65001) =>
        Put(serverPath, encoding == 65001 ? new UTF8Encoding(false).GetBytes(text) : (CodePagesEncodingProvider.Instance.GetEncoding(encoding) ?? System.Text.Encoding.GetEncoding(encoding)).GetBytes(text), encoding);

    /// <summary>A file's bytes, with the encoding the server keeps for it: -1, binary, where none is given.</summary>
    public static StandInChange Put(string serverPath, byte[] bytes, int encoding = -1) => new(StandInChangeKind.Put, serverPath) { Content = bytes, Encoding = encoding };

    public static StandInChange Folder(string serverPath) => new(StandInChangeKind.Folder, serverPath);

    /// <summary>Deletes a file, or a folder with all that is in it.</summary>
    public static StandInChange Delete(string serverPath) => new(StandInChangeKind.Delete, serverPath);

    /// <summary>Renames or moves a file, or a folder with all that is in it.</summary>
    public static StandInChange Rename(string from, string to) => new(StandInChangeKind.Rename, from) { To = to };

    /// <summary>Pends a file branched from another's newest version, edited since where content is given. This kind and the
    /// two below only set a workspace's row as a server has it, as TEE reads one (PendingChange.java): no request here pends
    /// or undoes one, or checks it in.</summary>
    public static StandInChange Branch(string from, string to, byte[]? edited = null) => new(StandInChangeKind.Branch, to) { From = from, Content = edited };

    /// <summary>Pends a file deleted on the server brought back, by the number of its deletion.</summary>
    public static StandInChange Undelete(string serverPath, byte[]? edited = null) => new(StandInChangeKind.Undelete, serverPath) { Content = edited };

    /// <summary>Pends a merge into a file: of content where some is given, else only recorded.</summary>
    public static StandInChange Merge(string serverPath, byte[]? edited = null) => new(StandInChangeKind.Merge, serverPath) { Content = edited };
}

internal enum StandInChangeKind
{
    Put,
    Folder,
    Delete,
    Rename,
    Branch,
    Undelete,
    Merge,
}

/// <summary>What another person says of a changeset they check in.</summary>
public sealed record StandInCheckIn(string Comment)
{
    /// <summary>The unique name of who checks it in.</summary>
    public string Owner { get; init; } = @"CORP\ben";

    /// <summary>When; where none is given an hour after the one before (<see cref="StandInTfvc.Moment"/>).</summary>
    public DateTimeOffset? Date { get; init; }

    /// <summary>The check-in notes by name.</summary>
    public IReadOnlyDictionary<string, string> Notes { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Why the check-in policies were overridden; null where they weren't.</summary>
    public string? PolicyOverride { get; init; }

    /// <summary>The policies that failed, each its name and what it said.</summary>
    public IReadOnlyList<(string Policy, string Message)> PolicyFailures { get; init; } = [];
}

/// <summary>A changeset as the server keeps it.</summary>
public sealed record StandInChangeset(int Number, string Owner, string Committer, DateTimeOffset Date, string? Comment, IReadOnlyList<StandInCommitted> Changes)
{
    /// <summary>The check-in notes by name.</summary>
    public IReadOnlyDictionary<string, string> Notes { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Why the check-in policies were overridden; null where they weren't.</summary>
    public string? PolicyOverride { get; init; }

    /// <summary>The policies that failed, each its name and what it said.</summary>
    public IReadOnlyList<(string Policy, string Message)> PolicyFailures { get; init; } = [];

    /// <summary>The work items named, each with what was asked for it: None, Resolve or Associate.</summary>
    public IReadOnlyList<(int Id, string Action)> WorkItems { get; init; } = [];
}

/// <summary>One item's change in a changeset.</summary>
/// <param name="Types">Its kinds as the wire names them, "Add Edit Encoding".</param>
/// <param name="From">What it was renamed from.</param>
public sealed record StandInCommitted(int ItemId, string ServerPath, string Types, string? From);

/// <summary>One file or folder through its history, by its number.</summary>
internal sealed class StandInItem(int id, bool isFolder)
{
    public int Id => id;

    public bool IsFolder => isFolder;

    public string Type => isFolder ? "Folder" : "File";

    public List<StandInRevision> Revisions { get; } = [];

    public StandInRevision Latest => Revisions[^1];

    /// <summary>The item as a changeset left it; null before it was there.</summary>
    public StandInRevision? At(int changeset) => Revisions.LastOrDefault(revision => revision.Changeset <= changeset);

    /// <summary>The kinds of every change since a changeset, up to a version.</summary>
    public int Done(int since, StandInRevision upTo) =>
        Revisions.Where(revision => revision.Changeset > since && revision.Changeset <= upTo.Changeset).Aggregate(0, (sum, revision) => sum | revision.Types);
}

/// <summary>An item as one changeset left it.</summary>
internal sealed record StandInRevision(int Changeset, string Path, int Encoding)
{
    public int Types { get; init; }

    public string? From { get; init; }

    /// <summary>The number of the deletion that ended it; 0 while it is there.</summary>
    public int DeletionId { get; init; }

    /// <summary>Whether it was deleted with a folder it was in, not by itself.</summary>
    public bool ByParent { get; init; }

    public StandInContent? Content { get; init; }
}

/// <summary>A file's bytes with the number they are downloaded by and their MD5.</summary>
internal sealed record StandInContent(int Id, byte[] Bytes, byte[] Hash);

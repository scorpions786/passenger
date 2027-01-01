using System.Collections.Immutable;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What a batch's lines come to.</summary>
internal sealed record JournalBatch(StageLine Stage)
{
    private LandingShape? shape;
    private Dictionary<string, int>? places;
    private HashSet<int>? spoken;
    private HashSet<int>? lowered;

    public string Id => Stage.Id;

    public ImmutableArray<JournalPath> Paths => Stage.Paths;

    public LandingLine Last { get; private init; } = LandingLine.Stage;

    /// <summary>The units left before the claim, or gone back since.</summary>
    public ImmutableArray<bool> Backs { get; private init; } = [.. new bool[Stage.Paths.IsEmpty ? 0 : Stage.Paths[^1].Unit + 1]];

    /// <summary>Which of them were left before anything was done to a file of theirs: all, until it claims.</summary>
    public ImmutableArray<bool> Unbegun { get; private init; } = [.. Enumerable.Repeat(true, Stage.Paths.IsEmpty ? 0 : Stage.Paths[^1].Unit + 1)];

    public ImmutableArray<JournalBrought> Brought { get; private init; } = [];

    public ImmutableArray<JournalLitter> Litter { get; private init; } = [];

    /// <summary>Its lines as they stand, the newest of each kind: what a journal begun anew takes over.</summary>
    public ImmutableArray<JournalLine> Lines { get; private init; } = [Stage];

    /// <summary>Whether something of it is still to be settled.</summary>
    public bool IsOpen => Last != LandingLine.Done || !Litter.IsEmpty;

    public LandingShape Shape => shape ??= new(
        [.. Paths.Select(path => new LandingPath(path.Unit, path.Before is not null, path.After is not null && !path.Stands, path.Before is not { IsServers: false }))],
        [.. Stage.Rows.Select(row => new LandingRow(row.From?.Path, row.To?.Path, row.Lowers))]);

    /// <summary>Which of its paths one is, found without going through them: a person may check out the hundred thousand files
    /// of one unit at once, and nobody writes to the journal meanwhile.</summary>
    public int? IndexOf(string path) => (places ??= Placed()).TryGetValue(path, out int at) ? at : null;

    /// <summary>Each of its paths by its name, and by the one it had where the disk takes both for one.</summary>
    private Dictionary<string, int> Placed()
    {
        Dictionary<string, int> placed = new(Paths.Length, DiskNames.Comparer);
        foreach ((int at, string? name) in Paths.Index().Select(one => (one.Index, (string?)one.Item.At)).Concat(Paths.Index().Select(one => (one.Index, one.Item.Was))))
        {
            _ = name is not null && placed.TryAdd(name, at);
        }
        return placed;
    }

    /// <summary>Whether it is changing a path, or its process ended as it was.</summary>
    public bool Claims(string path) => Last == LandingLine.Claim && IndexOf(path) is { } at && !Backs[Paths[at].Unit];

    /// <summary>Whether it still has anything to say of a unit's items.</summary>
    public bool SpeaksOf(int unit) => (spoken ??= [.. Stage.Rows.Select(UnitOf)]).Contains(unit);

    /// <summary>Whether nothing else may be planned for a unit's files: they are being changed, or the server may have been told
    /// that an item of theirs isn't here, so that another landing would take it for a new one.</summary>
    public bool Holds(int unit) => Last == LandingLine.Claim ? !Backs[unit]
        : Last == LandingLine.Stage && (lowered ??= [.. Stage.Rows.Where(row => row.Lowers).Select(UnitOf)]).Contains(unit);

    /// <summary>It with one more of its lines; null where that can't come next.</summary>
    public JournalBatch? With(BatchLine line) => line switch
    {
        ClaimLine claim when Last == LandingLine.Stage => Claimed(claim, Stage),
        ClaimLine claim when Last == LandingLine.Done => Claimed(claim, Stage with { Rows = [.. Stage.Rows.Where(row => !claim.Left.Contains(UnitOf(row)))] }),
        LandedLine landed when Last == LandingLine.Claim => this with { Last = LandingLine.Landed, Backs = Without(landed.Backs), Lines = Lines.Add(line) },
        DoneLine done when Last != LandingLine.Claim => this with
        {
            // One that never claimed did nothing to any file.
            Last = LandingLine.Done, Backs = Last == LandingLine.Stage ? Unbegun : Backs, Litter = done.Litter,
            Lines = Lines[^1] is DoneLine ? Lines.SetItem(Lines.Length - 1, line) : Lines.Add(line),
        },
        _ => null,
    };

    /// <summary>What a path is to hold, by what the server said or what was brought; null where that isn't known.</summary>
    public Md5? HashOf(JournalHad had) => Paths[had.Path].After?.Hash
        ?? (Sorted.FirstAtOrAfter(Brought.AsSpan(), one => one.Path, had.Path) is int at && at < Brought.Length && Brought[at].Path == had.Path ? Brought[at].Hash : null);

    public int UnitOf(JournalRow row) => Paths[(row.From ?? row.To)!.Path].Unit;

    /// <summary>It claimed, with the rows it still speaks for: taken up again, it has nothing to say of the units that are as
    /// they were done with.</summary>
    private JournalBatch Claimed(ClaimLine claim, StageLine stage) => this with
    {
        Stage = stage, shape = null, spoken = null, Last = LandingLine.Claim, Backs = Without(claim.Left), Unbegun = [.. Backs.Select((_, unit) => claim.Left.Contains(unit))],
        Brought = claim.Brought, Litter = [], Lines = [stage, claim],
    };

    private ImmutableArray<bool> Without(ImmutableArray<int> units) => [.. Backs.Select((back, unit) => back || units.Contains(unit))];
}

/// <summary>What a batch left at a path.</summary>
/// <param name="At">The item's version there; null where it took the item away.</param>
/// <param name="Hash">What its file holds, where that is known.</param>
/// <param name="Known">What else the batch knows an item at that path by: its other version, or the item that stood there
/// before. Who says one of those may have read it before the batch.</param>
internal sealed record JournalTold(int ItemId, JournalHad? At, Md5? Hash, ImmutableArray<(int ItemId, int Version, Md5? Hash)> Known)
{
    /// <summary>Whether nothing stood there, though the workspace had the item: whatever does came after the batch.</summary>
    public bool WasNothing { get; init; }

    /// <summary>Whether the server was told of it all before who checks the file out asked: their reading may be newer or older.</summary>
    public bool IsOver { get; init; }

    /// <summary>Whether who checks a file out knows better: where another client was at it since, which shows by its text. Text
    /// nobody knows is what the batch left, changed, where who asks may have read the server before it. Else it may be of
    /// either version, and the lower holds: by a higher one, a check-in would undo what is between the two unseen.</summary>
    public bool IsOlderThan(EditedPath read, Md5? holds)
    {
        if ((holds is not null && holds == Hash) || (!IsOver && Is(read)))
        {
            return false;
        }
        (int, int, Md5? Hash)[] known = [.. Known.Where(one => (one.ItemId, one.Version) == (read.ItemId, read.Version))];
        bool isReadings = holds is not null && (holds == read.Hash || known.Any(one => one.Hash == holds));
        bool mayBeReadings = IsOver || (holds is not null && known.Length == 0 && (At is null || Hash is not null || WasNothing));
        return isReadings || (mayBeReadings && (At is not { } at || ItemId != read.ItemId || read.Version <= at.Version));
    }

    public bool Is(EditedPath read) => At is { } at && (ItemId, at.Version) == (read.ItemId, read.Version);

    /// <summary>A file as the batch left it; null where it took the item away.</summary>
    public EditedPath? Of(EditedPath read) => At is { } at ? read with { Item = at.Item, ItemId = ItemId, Version = at.Version, Hash = Hash ?? (Is(read) ? read.Hash : null) } : null;
}

/// <summary>What a journal's lines come to: the batches under way or left, and the files checked out. Every process of
/// Passenger's that reads the same lines comes to the same.</summary>
internal sealed record JournalState
{
    /// <summary>How many batches that are done are remembered: a power cut may take back what the last of them did.</summary>
    private const int MostRecent = 4;

    public static readonly JournalState Empty = new();

    public BegunLine? Begun { get; private init; }

    /// <summary>Those with something to settle, and the last that were done, the oldest first.</summary>
    public ImmutableArray<JournalBatch> Batches { get; private init; } = [];

    public ImmutableDictionary<string, EditedPath> Edits { get; private init; } = ImmutableDictionary.Create<string, EditedPath>(DiskNames.Comparer);

    public IEnumerable<JournalBatch> Open => Batches.Where(batch => batch.IsOpen);

    public JournalBatch? Batch(string id) => Batches.FirstOrDefault(batch => batch.Id == id);

    /// <summary>The batch that is changing a path; whether its process still lives, only who has the workspace knows.</summary>
    public JournalBatch? ClaimOf(string path) => Batches.FirstOrDefault(batch => batch.Claims(path));

    /// <summary>The units of a batch that a file checked out is in the way of.</summary>
    public ImmutableArray<bool> EditedIn(JournalBatch batch)
    {
        bool[] edited = new bool[batch.Backs.Length];
        foreach (JournalPath path in Edits.IsEmpty ? [] : batch.Paths)
        {
            edited[path.Unit] |= EditOf(path) is not null;
        }
        return [.. edited];
    }

    /// <summary>A batch's path as it was checked out, by either of its names.</summary>
    public EditedPath? EditOf(JournalPath path) => Edits.GetValueOrDefault(path.At) ?? (path.Was is { } was ? Edits.GetValueOrDefault(was) : null);

    /// <summary>The units a file checked out kept a batch from, so that the server has them as they are.</summary>
    public ImmutableArray<bool> KeptFrom(JournalBatch batch) => [.. batch.Unbegun.Zip(EditedIn(batch), (unbegun, edited) => unbegun && edited)];

    /// <summary>What the batches remembered know of a path that a reading of the server may not: what the last of them that did
    /// anything there landed, or found as it was staged and left, or that it took the item away. Null where none does.</summary>
    /// <param name="over">The batches that were over as it was first asked.</param>
    public JournalTold? Tells(string path, IReadOnlySet<string> over)
    {
        foreach (JournalBatch batch in Batches.Reverse().Where(batch => batch.Last != LandingLine.Claim))
        {
            if (batch.IndexOf(path) is not { } at)
            {
                continue;
            }
            int unit = batch.Paths[at].Unit;
            if (!batch.SpeaksOf(unit))
            {
                // The server heard of it, and what an older batch says is over.
                return null;
            }
            bool isOver = over.Contains(batch.Id);
            if (isOver && batch.Unbegun[unit])
            {
                continue;
            }
            JournalRow[] rows = [.. batch.Shape.RowsAt(at).Select(row => batch.Stage.Rows[row])];
            bool isLeft = batch.Last == LandingLine.Stage || batch.Backs[unit];
            JournalRow? was = rows.FirstOrDefault(row => row.From?.Path == at);
            if (rows.FirstOrDefault(row => (isLeft ? row.From : row.To)?.Path == at) is { } stands)
            {
                Md5? before = stands.From is { } from ? batch.Paths[from.Path].Before?.Hash : null;
                Md5? after = stands.To is { } to ? batch.HashOf(to) : null;
                JournalTold told = isLeft ? new JournalTold(stands.ItemId, stands.From, before ?? (stands.From == stands.To || batch.Paths[at].Stands ? after : null), stands.To is { } other ? [(stands.ItemId, other.Version, after)] : [])
                    : new JournalTold(stands.ItemId, stands.To, after, [.. ((JournalRow?[])[was, stands]).Where(row => row?.From is not null).Select(row => (row!.ItemId, row.From!.Version, batch.Paths[row.From.Path].Before?.Hash))]);
                return told with { IsOver = isOver, WasNothing = isLeft && batch.Paths[at] is { Before: null, Stands: false } };
            }
            if (!isLeft && was is { From: { } left })
            {
                return new JournalTold(was.ItemId, null, null, [(was.ItemId, left.Version, batch.Paths[at].Before?.Hash)]);
            }
        }
        return null;
    }

    /// <summary>The lines that say what this is, for a journal begun anew.</summary>
    public IEnumerable<JournalLine> Lines => Batches.SelectMany(batch => batch.Lines).Concat(Edits.IsEmpty ? [] : [new EditLine([.. Edits.Values.OrderBy(edit => edit.At, StringComparer.Ordinal)])]);

    /// <summary>It with one more line. Throws <see cref="InvalidDataException"/> at a line that can't come next.</summary>
    public JournalState With(JournalLine line) => line switch
    {
        BegunLine begun when Begun is null => this with { Begun = begun },
        _ when Begun is null => throw new InvalidDataException(),
        StageLine stage when Batch(stage.Id) is null => this with { Batches = Batches.Add(new JournalBatch(stage)) },
        BatchLine of when Batch(of.Id) is { } batch => WithBatch(batch, batch.With(of) ?? throw new InvalidDataException()),
        EditLine edit => this with { Edits = Edits.SetItems(edit.Paths.Select(path => KeyValuePair.Create(path.At, path))) },
        FreeLine free => this with { Edits = Edits.RemoveRange(free.Paths) },
        _ => throw new InvalidDataException(),
    };

    private JournalState WithBatch(JournalBatch was, JournalBatch now)
    {
        ImmutableArray<JournalBatch> batches = Batches.SetItem(Batches.IndexOf(was), now);
        int over = now.IsOpen ? 0 : batches.Count(batch => !batch.IsOpen) - MostRecent;
        return this with { Batches = over > 0 ? batches.Remove(batches.First(batch => !batch.IsOpen)) : batches };
    }
}

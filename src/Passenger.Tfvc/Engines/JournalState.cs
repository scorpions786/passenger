using System.Collections.Immutable;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What a batch's lines come to.</summary>
internal sealed record JournalBatch(StageLine Stage)
{
    private LandingShape? shape;
    private HashSet<string>? names;

    public string Id => Stage.Id;

    public ImmutableArray<JournalPath> Paths => Stage.Paths;

    public LandingLine Last { get; private init; } = LandingLine.Stage;

    /// <summary>The units left before the claim, or gone back since.</summary>
    public ImmutableArray<bool> Backs { get; private init; } = [.. new bool[Stage.Paths.IsEmpty ? 0 : Stage.Paths[^1].Unit + 1]];

    public ImmutableArray<JournalBrought> Brought { get; private init; } = [];

    public ImmutableArray<JournalLitter> Litter { get; private init; } = [];

    /// <summary>Its lines as they stand, the newest of each kind: what a journal begun anew takes over.</summary>
    public ImmutableArray<JournalLine> Lines { get; private init; } = [Stage];

    /// <summary>Whether something of it is still to be settled.</summary>
    public bool IsOpen => Last != LandingLine.Done || !Litter.IsEmpty;

    public LandingShape Shape => shape ??= new(
        [.. Paths.Select(path => new LandingPath(path.Unit, path.Before is not null, path.After is not null && !path.Stands, path.Before is not { IsServers: false }))],
        [.. Stage.Rows.Select(row => new LandingRow(row.From?.Path, row.To?.Path, row.Lowers))]);

    /// <summary>Whether a path is one of its, asked before anything is looked for in it: a person may check out a hundred
    /// thousand files at once, and nobody writes to the journal meanwhile.</summary>
    public bool Has(string path) => (names ??= new(Paths.SelectMany(one => (IEnumerable<string?>)[one.At, one.Was]).OfType<string>(), PathNames.Comparer)).Contains(path);

    /// <summary>Whether it is changing a path, or its process ended as it was.</summary>
    public bool Claims(string path) => Last == LandingLine.Claim && Has(path) && Paths.Any(one => !Backs[one.Unit] && (PathNames.Same(one.At, path) || (one.Was is { } was && PathNames.Same(was, path))));

    /// <summary>It with one more of its lines; null where that can't come next.</summary>
    public JournalBatch? With(BatchLine line) => line switch
    {
        ClaimLine claim when Last == LandingLine.Stage => Claimed(claim, Stage),
        ClaimLine claim when Last == LandingLine.Done => Claimed(claim, Stage with { Rows = [.. Stage.Rows.Where(row => !claim.Left.Contains(UnitOf(row)))] }),
        LandedLine landed when Last == LandingLine.Claim => this with { Last = LandingLine.Landed, Backs = Without(landed.Backs), Lines = Lines.Add(line) },
        DoneLine done when Last != LandingLine.Claim => this with { Last = LandingLine.Done, Litter = done.Litter, Lines = Lines[^1] is DoneLine ? Lines.SetItem(Lines.Length - 1, line) : Lines.Add(line) },
        _ => null,
    };

    /// <summary>What a path is to hold, by what the server said or what was brought; null where that isn't known.</summary>
    public Md5? HashOf(JournalHad had) => Paths[had.Path].After?.Hash ?? Brought.FirstOrDefault(one => one.Path == had.Path).Hash;

    public int UnitOf(JournalRow row) => Paths[(row.From ?? row.To)!.Path].Unit;

    /// <summary>It claimed, with the rows it still speaks for: taken up again, it has nothing to say of the units that are as
    /// they were done with.</summary>
    private JournalBatch Claimed(ClaimLine claim, StageLine stage) => this with
    {
        Stage = stage, shape = null, Last = LandingLine.Claim, Backs = Without(claim.Left), Brought = claim.Brought, Litter = [], Lines = [stage, claim],
    };

    private ImmutableArray<bool> Without(ImmutableArray<int> units) => [.. Backs.Select((back, unit) => back || units.Contains(unit))];
}

/// <summary>An item that a batch left at a path.</summary>
/// <param name="Hash">What its file holds, where that is known.</param>
/// <param name="Other">The batch's other version of it, and <paramref name="OtherHash"/> what that holds.</param>
internal sealed record JournalTold(int ItemId, JournalHad At, Md5? Hash, int? Other, Md5? OtherHash);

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

    public ImmutableDictionary<string, EditedPath> Edits { get; private init; } = ImmutableDictionary.Create<string, EditedPath>(PathNames.Comparer);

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
            edited[path.Unit] |= Edits.ContainsKey(path.At) || (path.Was is { } was && Edits.ContainsKey(was));
        }
        return [.. edited];
    }

    /// <summary>Whether the batches not yet settled know better than an earlier reading of the server what the workspace has
    /// at a path: what one of them landed there, or found as it was staged and left, or nothing where it took the item away.</summary>
    /// <param name="waitedFor">Batches settled only now, for who waited until they were.</param>
    public bool Tells(string path, IReadOnlySet<string> waitedFor, out JournalTold? stands)
    {
        stands = null;
        foreach (JournalBatch batch in Batches.Reverse().Where(batch => batch.Last != LandingLine.Claim && batch.Has(path)))
        {
            bool isTold = batch.Last == LandingLine.Done && !waitedFor.Contains(batch.Id);
            if (batch.Paths.Any(one => PathNames.Same(one.At, path) && (isTold || !batch.Stage.Rows.Any(row => batch.UnitOf(row) == one.Unit))))
            {
                // The server heard of it, and what an older batch says is over.
                return false;
            }
            if (isTold)
            {
                continue;
            }
            bool isGone = false;
            foreach (JournalRow row in batch.Stage.Rows)
            {
                bool isLeft = batch.Last == LandingLine.Stage || batch.Backs[batch.UnitOf(row)];
                if ((isLeft ? row.From : row.To) is { } had && PathNames.Same(batch.Paths[had.Path].At, path))
                {
                    Md5? before = row.From is { } was ? batch.Paths[was.Path].Before?.Hash : null;
                    Md5? after = row.To is { } goes ? batch.HashOf(goes) : null;
                    stands = isLeft ? new JournalTold(row.ItemId, had, before ?? (row.From == row.To || batch.Paths[had.Path].Stands ? after : null), row.To?.Version, after)
                        : new JournalTold(row.ItemId, had, after, row.From?.Version, before);
                    return true;
                }
                isGone |= !isLeft && row.From is { } from && PathNames.Same(batch.Paths[from.Path].At, path);
            }
            if (isGone)
            {
                return true;
            }
        }
        return false;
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

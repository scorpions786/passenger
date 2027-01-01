using System.Collections.Immutable;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What a batch's lines come to.</summary>
internal sealed record JournalBatch(StageLine Stage)
{
    private LandingShape? shape;

    public string Id => Stage.Id;

    public ImmutableArray<JournalPath> Paths => Stage.Paths;

    public LandingLine Last { get; private init; } = LandingLine.Stage;

    /// <summary>The units left before the claim, or gone back since.</summary>
    public ImmutableArray<bool> Backs { get; private init; } = [.. new bool[Stage.Paths.IsEmpty ? 0 : Stage.Paths[^1].Unit + 1]];

    public ImmutableArray<JournalBrought> Brought { get; private init; } = [];

    public ImmutableArray<JournalStamp> Stamps { get; private init; } = [];

    public ImmutableArray<JournalLitter> Litter { get; private init; } = [];

    /// <summary>Its lines as they stand, the newest of each kind: what a journal begun anew takes over.</summary>
    public ImmutableArray<JournalLine> Lines { get; private init; } = [Stage];

    /// <summary>Whether something of it is still to be settled.</summary>
    public bool IsOpen => Last != LandingLine.Done || !Litter.IsEmpty;

    public LandingShape Shape => shape ??= new(
        [.. Paths.Select(path => new LandingPath(path.Unit, path.Before is not null, path.After is not null && !path.Stands, path.Before is not { IsServers: false }))],
        [.. Stage.Rows.Select(row => new LandingRow(row.From?.Path, row.To?.Path, row.Lowers))]);

    /// <summary>What a path is to hold, by what the server said or what was brought; null where that isn't known.</summary>
    public Md5? HashOf(int path) => Paths[path].After?.Hash ?? Brought.FirstOrDefault(brought => brought.Path == path).Hash;

    /// <summary>Whether it is changing a path, or its process ended as it was.</summary>
    public bool Claims(string path) => Last == LandingLine.Claim && Paths.Any(one => !Backs[one.Unit] && (PathNames.Same(one.At, path) || (one.Was is { } was && PathNames.Same(was, path))));

    /// <summary>It with one more of its lines; null where that can't come next.</summary>
    public JournalBatch? With(BatchLine line) => line switch
    {
        ClaimLine claim when Last == LandingLine.Stage => this with { Last = LandingLine.Claim, Backs = Without(claim.Left), Brought = claim.Brought, Lines = Lines.Add(line) },
        LandedLine landed when Last == LandingLine.Claim => this with { Last = LandingLine.Landed, Backs = Without(landed.Backs), Stamps = landed.Stamps, Lines = Lines.Add(line) },
        DoneLine done when Last != LandingLine.Claim => this with { Last = LandingLine.Done, Litter = done.Litter, Lines = Lines[^1] is DoneLine ? Lines.SetItem(Lines.Length - 1, line) : Lines.Add(line) },
        _ => null,
    };

    private ImmutableArray<bool> Without(ImmutableArray<int> units) => [.. Backs.Select((back, unit) => back || units.Contains(unit))];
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

    /// <summary>What the workspace has at a path where the server doesn't know it yet: the item and version last landed there.</summary>
    public JournalRow? LandedAt(string path) => Batches.Where(batch => batch.Last == LandingLine.Landed)
        .SelectMany(batch => batch.Stage.Rows.Where(row => row.To is { } to && !batch.Backs[batch.Paths[to.Path].Unit] && PathNames.Same(batch.Paths[to.Path].At, path))).LastOrDefault();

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

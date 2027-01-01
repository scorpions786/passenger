using System.Collections.Immutable;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>An item as a server says a workspace has it.</summary>
internal readonly record struct HeldRow(string Item, string? Local, int Version, ChangeKinds Change)
{
    public bool IsEdit => (Change & ChangeKinds.Edit) != 0;
}

/// <summary>A batch's rows in a server's words: what it is asked of them, how it has them by its answer, and what it is
/// told where it is to have them otherwise.</summary>
internal static class Teller
{
    /// <summary>The items that answer how the server has some rows, wherever it may have them: each place by its server path
    /// and by its path here.</summary>
    public static IReadOnlyList<ItemSpec> Asked(StageLine stage, IEnumerable<JournalRow> rows) =>
        [.. rows.SelectMany(row => (IEnumerable<JournalHad?>)[row.From, row.To]).OfType<JournalHad>()
            .SelectMany(had => (IEnumerable<string>)[had.Item, LocalOf(stage, had)]).Distinct(StringComparer.Ordinal).Select(item => new ItemSpec(item))];

    /// <param name="pending">What is pending on them, where that was asked: one the server has by none of its names may be
    /// checked out by another.</param>
    public static ImmutableArray<RowStands> Stands(StageLine stage, IReadOnlyDictionary<int, HeldRow> has, IReadOnlyDictionary<int, HeldRow> pending) =>
        [.. stage.Rows.Select(row => has.GetValueOrDefault(row.ItemId) is { Local: { } local } held
            ? Is(stage, row.To, held) ? RowStands.To
                : Is(stage, row.From, held) ? RowStands.From
                : IsAt(stage, row.From, local) ? RowStands.Others
                : !IsAt(stage, row.To, local) ? RowStands.Theirs
                : row.From is null ? RowStands.Others : RowStands.OthersThere
            : pending.GetValueOrDefault(row.ItemId) is { IsEdit: true, Local: { } other } && !IsAt(stage, row.From, other) && !IsAt(stage, row.To, other) ? RowStands.Theirs : RowStands.Gone)];

    private static bool IsAt(StageLine stage, JournalHad? had, string local) => had is not null && PathNames.Same(LocalOf(stage, had), local);

    private static bool Is(StageLine stage, JournalHad? had, HeldRow held) => had?.Version == held.Version && IsAt(stage, had, held.Local!);

    /// <summary>What is told of the rows that are to stand otherwise than is known, in an order a server can take it in: what
    /// is gone first, as a path holds one item, then folders before what they hold, then files.</summary>
    public static IReadOnlyList<LocalVersionUpdate> Updates(StageLine stage, IEnumerable<int> rows, ImmutableArray<RowStands> known, ImmutableArray<RowStands> wanted, IReadOnlyDictionary<int, HeldRow> has)
    {
        List<LocalVersionUpdate> gone = [];
        List<(bool IsFile, LocalVersionUpdate Update)> there = [];
        foreach (int at in rows.Where(at => wanted[at] != known[at]))
        {
            JournalRow row = stage.Rows[at];
            if (wanted[at] == RowStands.Gone)
            {
                (string item, int version) = known[at] switch
                {
                    RowStands.Others or RowStands.OthersThere when has.TryGetValue(row.ItemId, out HeldRow held) => (held.Item, held.Version),
                    RowStands.To => (row.To!.Item, row.To.Version),
                    _ => ((row.From ?? row.To)!.Item, (row.From ?? row.To)!.Version),
                };
                gone.Add(new LocalVersionUpdate(item, row.ItemId, null, version));
            }
            else if ((wanted[at] == RowStands.To ? row.To : row.From) is { } place && !(known[at] is RowStands.From or RowStands.To && IsOne(row)))
            {
                there.Add((stage.Paths[place.Path].After is not null || stage.Paths[place.Path].Before is not null, new LocalVersionUpdate(place.Item, row.ItemId, LocalOf(stage, place), place.Version)));
            }
        }
        return [.. gone, .. there.OrderBy(one => one.IsFile).ThenBy(one => one.Update.Local, StringComparer.Ordinal).Select(one => one.Update)];
    }

    /// <summary>Whether an item stays where and at what it was, as one that only got its mark.</summary>
    private static bool IsOne(JournalRow row) => row is { From: { } from, To: { } to } && from == to;

    private static string LocalOf(StageLine stage, JournalHad had) => had.Told ?? stage.Paths[had.Path].At;
}

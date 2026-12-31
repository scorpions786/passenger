using Passenger.Vcs;

namespace Passenger.UnitTests.Vcs;

/// <summary>The files whose colour a reading of every repository's changes moves: those newly changed, changed another way
/// and no longer changed, never one that stands as it did, so ten thousand files pending cost a reading that finds one
/// more of them what a hundred do.</summary>
public sealed class ChangeColoursTests
{
    private static readonly string Root = Path.Join(Path.GetTempPath(), "colours", "Shop");

    [Fact]
    public void A_reading_names_only_the_files_whose_colour_it_moves() => Cases.All(
        ("a file is named as it comes to be changed another way and as it was", A_file_is_named_as_it_comes_to_be_changed_another_way_and_as_it_was),
        ("a file deleted has no colour", A_file_deleted_has_no_colour),
        ("a file two repositories list is coloured as the later has it", A_file_two_repositories_list_is_coloured_as_the_later_has_it),
        ("one file among ten thousand costs what it does among a hundred and none costs nothing", One_file_among_ten_thousand_costs_what_it_does_among_a_hundred_and_none_costs_nothing));

    private static FileChange Changed(string name, ChangeKind kind = ChangeKind.Modified) => new(Path.Join(Root, name), kind);

    private static string[] Named(IReadOnlySet<string> differ) => [.. differ.Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)];

    private void A_file_is_named_as_it_comes_to_be_changed_another_way_and_as_it_was()
    {
        ChangeColours colours = new();
        Assert.Equal(["Order.cs", "Till.cs"], Named(colours.Take([[Changed("Order.cs"), Changed("Till.cs", ChangeKind.Unversioned)]])));
        Assert.Equal(ChangeKind.Modified, colours.Of(Path.Join(Root, "Order.cs")));
        Assert.Equal(ChangeKind.Unversioned, colours.Of(Path.Join(Root, "Till.cs")));
        Assert.Empty(colours.Take([[Changed("Till.cs", ChangeKind.Unversioned), Changed("Order.cs")]]));

        Assert.Equal(["Till.cs"], Named(colours.Take([[Changed("Order.cs"), Changed("Till.cs", ChangeKind.Added)]])));
        Assert.Equal(ChangeKind.Added, colours.Of(Path.Join(Root, "Till.cs")));

        Assert.Equal(["Order.cs"], Named(colours.Take([[Changed("Till.cs", ChangeKind.Added)]])));
        Assert.Null(colours.Of(Path.Join(Root, "Order.cs")));
        Assert.Equal(["Till.cs"], Named(colours.Take([])));
        Assert.Null(colours.Of(Path.Join(Root, "Till.cs")));
        Assert.Empty(colours.Take([[]]));
    }

    private void A_file_deleted_has_no_colour()
    {
        ChangeColours colours = new();
        Assert.Empty(colours.Take([[Changed("Order.cs", ChangeKind.Deleted)]]));
        colours.Take([[Changed("Order.cs")]]);
        Assert.Equal(["Order.cs"], Named(colours.Take([[Changed("Order.cs", ChangeKind.Deleted)]])));
        Assert.Null(colours.Of(Path.Join(Root, "Order.cs")));
    }

    /// <summary>The folder's own repository comes first and one it holds after it, whose word on its own files is the last;
    /// read again alike, the file stands as it did, whatever the first says of it.</summary>
    private void A_file_two_repositories_list_is_coloured_as_the_later_has_it()
    {
        ChangeColours colours = new();
        IReadOnlyList<IReadOnlyList<FileChange>> both = [[Changed("Lib.cs", ChangeKind.Unversioned)], [Changed("Lib.cs")]];
        Assert.Equal(["Lib.cs"], Named(colours.Take(both)));
        Assert.Equal(ChangeKind.Modified, colours.Of(Path.Join(Root, "Lib.cs")));
        Assert.Empty(colours.Take(both));
        Assert.Equal(["Lib.cs"], Named(colours.Take([both[0], []])));
        Assert.Equal(ChangeKind.Unversioned, colours.Of(Path.Join(Root, "Lib.cs")));
    }

    private void One_file_among_ten_thousand_costs_what_it_does_among_a_hundred_and_none_costs_nothing()
    {
        (long again, long one) few = Allocated(100);
        (long again, long one) many = Allocated(10_000);
        Assert.True(few.again == 0 && many.again == 0,
            $"Reading the same changes again allocated {few.again:N0} bytes over 100 files and {many.again:N0} over 10,000: every refresh that finds nothing new pays for every file pending");
        Assert.True(many.one < few.one * 2, $"One file more changed allocated {few.one:N0} bytes among 100 and {many.one:N0} among 10,000: it pays for every file pending");

        // What the least of three rounds allocates: the changes read again as they were, and with one file changed another way.
        static (long Again, long One) Allocated(int count)
        {
            FileChange[] changes = [.. Enumerable.Range(0, count).Select(i => Changed($"Order{i}.cs"))];
            FileChange[] added = [.. changes[..^1], changes[^1] with { Kind = ChangeKind.Added }];
            IReadOnlyList<IReadOnlyList<FileChange>> same = [changes];
            IReadOnlyList<IReadOnlyList<FileChange>> another = [added];
            ChangeColours colours = new();
            colours.Take(same);
            long again = long.MaxValue;
            long one = long.MaxValue;
            for (int round = 0; round < 3; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                int none = colours.Take(same).Count;
                again = Math.Min(again, GC.GetAllocatedBytesForCurrentThread() - before);
                before = GC.GetAllocatedBytesForCurrentThread();
                int differ = colours.Take(another).Count;
                one = Math.Min(one, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Equal((0, 1), (none, differ));
                Assert.Single(colours.Take(same));
            }
            return (again, one);
        }
    }
}

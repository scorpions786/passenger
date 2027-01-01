using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>How the server is to have an item once a landing is over, by what stands at its two places and how it has it.</summary>
public sealed class LandingTellerTests
{
    private static readonly LandingRow Moved = new(0, 1);
    private static readonly LandingRow Changed = new(0, 0);

    /// <summary>What stands at the place it came from and at the one it goes to.</summary>
    [Fact]
    public void A_row_is_told_by_what_stands_there() => Cases.Each<(string Named, LandingRow Row, RowStands Known, LandingHolds From, LandingHolds To, bool Untouched, RowStands Wanted)>(
    [
        ("landed", Moved, RowStands.From, LandingHolds.Nothing, LandingHolds.After, false, RowStands.To),
        ("landed, and there is another file where it was", Moved, RowStands.From, LandingHolds.Other, LandingHolds.After, false, RowStands.To),
        ("landed, and the file that was is brought again to where the server has it", Moved, RowStands.From, LandingHolds.Before, LandingHolds.After, false, RowStands.From),
        ("went back after the server was told", Moved, RowStands.To, LandingHolds.Before, LandingHolds.Nothing, false, RowStands.From),
        ("told, and then deleted by the person", Moved, RowStands.To, LandingHolds.Nothing, LandingHolds.Nothing, false, RowStands.To),
        ("told, and another client put its own there", Moved, RowStands.To, LandingHolds.Nothing, LandingHolds.Other, false, RowStands.Gone),
        ("another client brought a version where it was", Moved, RowStands.Others, LandingHolds.Other, LandingHolds.Nothing, false, RowStands.Others),
        ("and the landing's stands at the other place", Moved, RowStands.Others, LandingHolds.Other, LandingHolds.After, false, RowStands.Others),
        ("another client's, and nothing is anywhere", Moved, RowStands.Others, LandingHolds.Nothing, LandingHolds.Nothing, false, RowStands.Others),
        ("another client's, and the landing's stands", Moved, RowStands.Others, LandingHolds.Nothing, LandingHolds.After, false, RowStands.To),
        ("another client brought a version where it goes", Moved, RowStands.OthersThere, LandingHolds.Nothing, LandingHolds.Other, false, RowStands.OthersThere),
        ("and what was stands where it was", Moved, RowStands.OthersThere, LandingHolds.Before, LandingHolds.Other, false, RowStands.OthersThere),
        ("but the landing's stands there", Moved, RowStands.OthersThere, LandingHolds.Nothing, LandingHolds.After, false, RowStands.To),
        ("but it was taken away again", Moved, RowStands.OthersThere, LandingHolds.Other, LandingHolds.Nothing, false, RowStands.OthersThere),
        ("another client has it elsewhere, whatever stands here", Moved, RowStands.Theirs, LandingHolds.Before, LandingHolds.After, false, RowStands.Theirs),
        ("another client's, and it can't be read", Moved, RowStands.Others, LandingHolds.Unread, LandingHolds.Nothing, false, RowStands.Gone),
        ("but the landing did nothing there", Moved, RowStands.Others, LandingHolds.Unread, LandingHolds.Nothing, true, RowStands.Others),
        ("another client's where it goes, and it can't be read", Moved, RowStands.OthersThere, LandingHolds.Nothing, LandingHolds.Unread, false, RowStands.Gone),
        ("but the landing did nothing there", Moved, RowStands.OthersThere, LandingHolds.Nothing, LandingHolds.Unread, true, RowStands.OthersThere),
        ("nobody has it, and it is there", Changed, RowStands.Gone, LandingHolds.After, LandingHolds.After, false, RowStands.To),
        ("nobody has it, and who knows what is there", Changed, RowStands.Gone, LandingHolds.Other, LandingHolds.Other, false, RowStands.Gone),
    ], one => Assert.Equal(one.Wanted, LandingTeller.Wanted(one.Row, one.Known, [new(one.From, default, default), new(one.To, default, default)], wentBack: false, one.Untouched)));
}

using System.Globalization;
using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>What the stand-in tells a client of pending changes, held to what TEE reads of it, or tells itself where it
/// stands in for the server (LocalDataAccessLayer): each row is one place where a client would go wrong by another answer.</summary>
public sealed partial class StandInTfvcTests
{
    [Fact]
    public Task What_a_client_is_told_is_as_microsofts_client_has_it() => Cases.AllAsync(
        ("an item at its own path has no source path but a slash", An_item_at_its_own_path_has_a_slash_for_its_source),
        ("everything asked for again, a file checked out is told as that", Everything_again_tells_a_file_checked_out_as_that),
        ("a version is said by path alone, of the item there now", A_version_is_said_by_path_alone),
        ("an add is said to have moved at version 0", An_add_is_said_to_have_moved_at_version_0),
        ("a conflict of names has the other item's number", A_conflict_of_names_has_the_other_items_number),
        ("a folder's deletion leaves the locks in it", A_folders_deletion_leaves_the_locks_in_it),
        ("nothing but undone changes is a check-in failed", Nothing_but_undone_changes_is_a_check_in_failed),
        ("a check-in tells what it made to a client that sets files' times", A_check_in_tells_what_it_made),
        ("a file and the folder it was moved into are checked in as those they were", A_file_and_the_folder_it_was_moved_into_stay_the_same),
        ("a rename out of the folders takes the file off the disk", A_rename_out_of_the_folders_takes_the_file_off_the_disk),
        ("a rename tells each item's own changes with it", A_rename_tells_each_items_own_changes),
        ("a rename back to its name in a renamed folder is none", A_rename_back_in_a_renamed_folder_is_none),
        ("an undone rename in a renamed folder goes back in that folder", An_undone_rename_goes_back_in_its_renamed_folder),
        ("an undone folder's rename takes an add in it back", An_undone_rename_takes_an_add_back),
        ("an undone change has its folder's undone kinds too", An_undone_change_has_its_folders_kinds_too),
        ("a file named with recursion is every file of its name", A_file_named_with_recursion_is_every_file_of_its_name));

    /// <summary>What a change is refused for, and which path its row names, in which of its two places.</summary>
    [Fact]
    public Task A_refused_change_names_the_path_microsofts_client_does() => Cases.EachAsync(
        new (string Kind, string Item, string More, string Code, string? Server, string? Local)[]
        {
            ("Rename", "$/A/one.cs", "target=\"$/A/added.cs\"", "ChangeAlreadyPendingException", "$/A/one.cs", null),
            ("Rename", "$/A/one.cs", "target=\"$/A/two.cs\"", "ItemExistsException", null, $@"{Work}\two.cs"),
            ("Rename", "$/A/edited.cs", "target=\"$/A/cloaked/edited.cs\"", "TargetCloakedException", "$/A/edited.cs", null),
            ("Rename", "$/A/one.cs", $"target=\"{Work}\\cloaked\\one.cs\"", "ItemCloakedException", null, $@"{Work}\cloaked\one.cs"),
            ("Rename", "$/A/one.cs", $"target=\"{Work[..2]}\\elsewhere\\one.cs\"", "ItemNotMappedException", null, $@"{Work[..2]}\elsewhere\one.cs"),
            ("Rename", "$/A/one.cs", "target=\"$/A/deleted/one.cs\"", "PendingParentDeleteException", "$/A/deleted/one.cs", null),
            ("Rename", "$/A/one.cs", "target=\"$/A/*.cs\"", "WildcardNotAllowedException", "$/A/*.cs", null),
            ("Rename", "$/A/one.cs", "target=\"$/one.cs\" targettype=\"File\"", "InvalidProjectPendingChangeException", "$/one.cs", null),
            ("Rename", $@"{Work}\gone.cs", "target=\"$/A/back.cs\"", "ItemNotFoundException", null, $@"{Work}\gone.cs"),
            ("Edit", $@"{Work}\sub", string.Empty, "NotAllowedOnFolderException", null, $@"{Work}\sub"),
            ("Add", $@"{Work}\two.cs", "type=\"File\" enc=\"65001\"", "ItemExistsException", null, $@"{Work}\two.cs"),
            ("Add", $@"{Work}\edited.cs", "type=\"File\" enc=\"65001\"", "ChangeAlreadyPendingException", null, $@"{Work}\edited.cs"),
            ("Add", $@"{Work}\cloaked\new.cs", "type=\"File\" enc=\"65001\"", "ItemCloakedException", null, $@"{Work}\cloaked\new.cs"),
            ("Delete", $@"{Work}\edited.cs", string.Empty, "PendingDeleteConflictChangeException", "$/A/edited.cs", null),
        },
        async row =>
        {
            await using StandInTfvc server = new();
            server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"), StandInChange.Put("$/A/edited.cs", "edited"),
                StandInChange.Put("$/A/gone.cs", "gone"), StandInChange.Put("$/A/deleted/in.cs", "in"), StandInChange.Put("$/A/sub/in.cs", "in"));
            StandInWorkspace mine = server.AddWorkspace("Mine", @"CORP\anna", "BOX", ("$/A", Work), ("$/A/cloaked", null));
            mine.Get();
            mine.Pend(StandInChange.Put("$/A/added.cs", "added"), StandInChange.Put("$/A/edited.cs", "more"), StandInChange.Delete("$/A/deleted"), StandInChange.Delete("$/A/gone.cs"));
            using Client client = new(server);
            XElement failure = Assert.Single((await client.PendAnyAsync(row.Kind, row.Item, row.More)).Element(Types + "failures")!.Elements());
            Assert.Equal((row.Code, row.Server, row.Local), (At(failure, "code"), At(failure, "item"), At(failure, "local")));
        },
        row => $"{row.Kind} {row.Item} {row.More}");

    private static async Task An_item_at_its_own_path_has_a_slash_for_its_source()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        Mine(server).Get();
        using Client client = new(server);
        Assert.Equal("/", At((await client.PendAsync("Edit", "$/A/one.cs")).Single(), "sitem"));
        Assert.Equal(("$/A/one.cs", "$/A/uno.cs"), Paths((await client.PendAsync("Rename", "$/A/one.cs", "target=\"$/A/uno.cs\"")).Single()));
    }

    private static async Task Everything_again_tells_a_file_checked_out_as_that()
    {
        await using StandInTfvc server = new();
        int version = server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Pend(StandInChange.Put("$/A/one.cs", "mine"));
        using Client client = new(server);
        XElement told = Assert.Single(await client.GetAsync(options: 2), operation => At(operation, "titem") == "$/A/one.cs");
        Assert.Equal(("Edit", "2", mine.Pending.Single().Id, version, version, null), (At(told, "chg"), At(told, "chgEx"), Whole(told, "pcid"), Whole(told, "sver"), Whole(told, "lver"), At(told, "cnflct")));
        Assert.True(At(told, "durl") is not null, "A file checked out is told without its address, as one deleted is");
    }

    private static async Task A_version_is_said_by_path_alone()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        server.Commit("two", StandInChange.Delete("$/A/one.cs"));
        int again = server.Commit("three", StandInChange.Put("$/A/one.cs", "again"));
        StandInWorkspace mine = Mine(server);
        using Client client = new(server);
        await client.SayAsync(("$/A/one.cs", again, $@"{Work}\one.cs"));
        Assert.Equal(again, mine.Held.Single().Version);
        Assert.True(Assert.Single((await client.ItemsAsync("$/A/one.cs", "None"))) is { } item && Whole(item, "itemid") == mine.Held.Single().ItemId, "The workspace holds the item that was deleted, not the one there now");
        await client.SayAsync(("$/A/one.cs", again, null));
        Assert.Empty(mine.Held);
    }

    private static async Task An_add_is_said_to_have_moved_at_version_0()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        mine.Pend(StandInChange.Put("$/A/src/new.cs", "new"));
        using Client client = new(server);
        XElement[] moved = await client.PendAsync("Rename", "$/A/src", "target=\"$/A/lib\"");
        XElement added = moved.Single(operation => At(operation, "titem") == "$/A/lib/new.cs");
        Assert.Equal(("/", "Add Edit Encoding", 0, 0), (At(added, "sitem"), At(added, "chg"), Whole(added, "sver"), Whole(added, "lver")));
        await client.AcknowledgeAsync(moved);
        Assert.Equal($@"{Work}\lib\new.cs", mine.Pending.Single(pending => pending.ServerPath == "$/A/lib/new.cs").Local);
        await client.SayAsync(("$/A/lib/new.cs", 0, $@"{Work}\lib\newer.cs"));
        Assert.Equal($@"{Work}\lib\newer.cs", mine.Pending.Single(pending => pending.ServerPath == "$/A/lib/new.cs").Local);
    }

    private static async Task A_conflict_of_names_has_the_other_items_number()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Folder("$/A"));
        StandInWorkspace mine = Mine(server);
        mine.Pend(StandInChange.Put("$/A/new.cs", "mine"));
        server.Commit("two", StandInChange.Put("$/A/new.cs", "theirs"));
        using Client client = new(server);
        XElement told = (await client.GetAsync()).Single(operation => At(operation, "titem") == "$/A/new.cs");
        // TEE tells an old server's conflict of names from others by this number: another than the item's own.
        Assert.Equal(("1", false), (At(told, "nmscnflct"), At(told, "cnflctitemid") is null || At(told, "cnflctitemid") == At(told, "itemid")));
    }

    private static async Task A_folders_deletion_leaves_the_locks_in_it()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/src/two.cs", "two"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        mine.Lock("$/A/src/one.cs", "CheckOut");
        mine.Pend(StandInChange.Delete("$/A/src/two.cs"));
        using Client client = new(server);
        await client.AcknowledgeAsync(await client.PendAsync("Delete", "$/A/src"));
        Assert.Equal([("$/A/src", "Delete"), ("$/A/src/one.cs", "Delete Lock")], mine.Pending.OrderBy(pending => pending.ServerPath, StringComparer.Ordinal).Select(pending => (pending.ServerPath, pending.Types)));
        await client.UndoAsync("$/A/src", "Full");
        Assert.Empty(mine.Pending);
    }

    private static async Task Nothing_but_undone_changes_is_a_check_in_failed()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        Mine(server).Get();
        using Client client = new(server);
        await client.PendAsync("Edit", "$/A/one.cs");
        XElement result = (await client.CheckInAsync("$/A/one.cs")).Element(Types + "CheckInResult")!;
        Assert.Equal((0, 3, "$/A/one.cs"), (Whole(result, "cset"), Whole(result, "state"), result.Element(Types + "UndoneServerItems")!.Value));
    }

    private static async Task A_check_in_tells_what_it_made()
    {
        await using StandInTfvc server = new();
        int before = server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"), StandInChange.Put("$/A/three.cs", "three"));
        StandInWorkspace mine = Mine(server);
        mine.SetsFileTimeToCheckIn = true;
        mine.Get();
        mine.Pend(StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Put("$/A/two.cs", "more"), StandInChange.Delete("$/A/three.cs"), StandInChange.Put("$/A/made/new.cs", "new"));
        using Client client = new(server);
        XElement result = (await client.CheckInAsync()).Element(Types + "CheckInResult")!;
        Assert.Equal(
            [
                ("$/A/lib", "$/A/src", "Rename", before, before + 1, $@"{Work}\lib"),
                ("$/A/lib/one.cs", "$/A/src/one.cs", "Rename", before, before + 1, $@"{Work}\lib\one.cs"),
                ("$/A/made", "/", "Add Encoding", 0, before + 1, $@"{Work}\made"),
                ("$/A/made/new.cs", "/", "Add Edit Encoding", 0, before + 1, $@"{Work}\made\new.cs"),
                ("$/A/three.cs", "/", "Delete", before, before + 1, null),
                ("$/A/two.cs", "/", "Edit", before, before + 1, $@"{Work}\two.cs"),
            ],
            result.Descendants(Types + "GetOperation").Select(told => (At(told, "titem"), At(told, "sitem"), At(told, "chg"), Whole(told, "lver"), Whole(told, "sver"), At(told, "tlocal")))
                .OrderBy(told => told.Item1, StringComparer.Ordinal));
        Assert.True(result.Descendants(Types + "GetOperation").Single(told => At(told, "titem") == "$/A/made") is { } made && At(made, "slocal") is null, "A folder made on the way is told as one the client had");
    }

    private static async Task A_file_and_the_folder_it_was_moved_into_stay_the_same()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Folder("$/A/lib"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        int[] before = [.. mine.Held.Select(held => held.ItemId).Order()];
        mine.Pend(StandInChange.Rename("$/A/one.cs", "$/A/lib/one.cs"), StandInChange.Rename("$/A/lib", "$/A/new"));
        using Client client = new(server);
        await client.CheckInAsync();
        Assert.Equal(["$/", "$/A", "$/A/new", "$/A/new/one.cs"], server.Items());
        Assert.Equal(before, mine.Held.Select(held => held.ItemId).Order());
    }

    private static async Task A_rename_out_of_the_folders_takes_the_file_off_the_disk()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Folder("$/B/in"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        using Client client = new(server);
        XElement[] moved = await client.PendAsync("Rename", "$/A/one.cs", "target=\"$/B/in/one.cs\"");
        Assert.Equal(($@"{Work}\one.cs", null), (At(moved.Single(), "slocal"), At(moved.Single(), "tlocal")));
        await client.AcknowledgeAsync(moved);
        Assert.Equal(("$/B/in/one.cs", null), (mine.Pending.Single().ServerPath, mine.Pending.Single().Local));
        XElement back = Assert.Single(await client.UndoAsync("$/B/in/one.cs"));
        Assert.Equal((null, $@"{Work}\one.cs", 0, true), (At(back, "slocal"), At(back, "tlocal"), Whole(back, "lver"), At(back, "durl") is not null));
    }

    private static async Task A_rename_tells_each_items_own_changes()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/src/two.cs", "two"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        mine.Pend(StandInChange.Put("$/A/src/one.cs", "more"));
        using Client client = new(server);
        XElement[] moved = await client.PendAsync("Rename", "$/A/src", "target=\"$/A/lib\"");
        // The client leaves a file with an edit as it is: told of the rename alone, it could fetch it over what the person wrote.
        Assert.Equal([("$/A/lib", "Rename", false), ("$/A/lib/one.cs", "Edit Rename", false), ("$/A/lib/two.cs", "Rename", true)],
            moved.Select(told => (At(told, "titem"), At(told, "chg"), At(told, "pcid") is null)));
    }

    private static async Task A_rename_back_in_a_renamed_folder_is_none()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        using Client client = new(server);
        await client.AcknowledgeAsync(await client.PendAsync("Rename", "$/A/src", "target=\"$/A/lib\""));
        await client.AcknowledgeAsync(await client.PendAsync("Rename", "$/A/lib/one.cs", "target=\"$/A/lib/uno.cs\""));
        await client.AcknowledgeAsync(await client.PendAsync("Rename", "$/A/lib/uno.cs", "target=\"$/A/lib/one.cs\""));
        Assert.Equal(["$/A/lib"], mine.Pending.Select(pending => pending.ServerPath));
        Assert.Equal([$@"{Work}\lib", $@"{Work}\lib\one.cs"], mine.Held.Where(held => held.ServerPath.StartsWith("$/A/src", StringComparison.Ordinal)).Select(held => held.Local));
    }

    private static async Task An_undone_rename_goes_back_in_its_renamed_folder()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        mine.Pend(StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Rename("$/A/lib/one.cs", "$/A/lib/uno.cs"));
        using Client client = new(server);
        XElement back = Assert.Single(await client.UndoAsync("$/A/lib/uno.cs"));
        Assert.Equal(("$/A/lib/one.cs", $@"{Work}\lib\uno.cs", $@"{Work}\lib\one.cs"), (At(back, "titem"), At(back, "slocal"), At(back, "tlocal")));
        Assert.Equal(["$/A/lib"], mine.Pending.Select(pending => pending.ServerPath));
    }

    private static async Task An_undone_rename_takes_an_add_back()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        mine.Pend(StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Put("$/A/lib/new.cs", "new"));
        using Client client = new(server);
        XElement added = (await client.UndoAsync("$/A/lib", "Full")).Single(operation => At(operation, "chg")!.StartsWith("Add", StringComparison.Ordinal));
        Assert.Equal(("$/A/lib/new.cs", "$/A/src/new.cs", $@"{Work}\lib\new.cs", $@"{Work}\src\new.cs"), (At(added, "sitem"), At(added, "titem"), At(added, "slocal"), At(added, "tlocal")));
    }

    private static async Task An_undone_change_has_its_folders_kinds_too()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/src/two.cs", "two"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        mine.Pend(StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Put("$/A/lib/one.cs", "more"));
        using Client client = new(server);
        Assert.Equal([("$/A/src", "Rename"), ("$/A/src/one.cs", "Edit Rename"), ("$/A/src/two.cs", "Rename")],
            (await client.UndoAsync("$/A/lib", "Full")).Select(told => (At(told, "titem"), At(told, "chg"))).OrderBy(told => told.Item1, StringComparer.Ordinal));
    }

    private static async Task A_file_named_with_recursion_is_every_file_of_its_name()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/src/two.cs", "two"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        using Client client = new(server);
        await client.PendAsync("Edit", "$/A/one.cs", recursion: "Full");
        Assert.Equal(["$/A/one.cs", "$/A/src/one.cs"], mine.Pending.Select(pending => pending.ServerPath).Order(StringComparer.Ordinal));
        Assert.Equal(2, (await client.UndoAsync("$/A/one.cs", "Full")).Length);
        Assert.Equal(["$/A/one.cs", "$/A/src/one.cs"], (await client.ItemsAsync("$/A/one.cs", "Full")).Select(item => At(item, "item")));
    }

    private static string? At(XElement row, string name) => row.Attribute(name)?.Value;

    /// <summary>A row's whole number, 0 where it is left out as the table's default.</summary>
    private static int Whole(XElement row, string name) => int.Parse(At(row, name) ?? "0", CultureInfo.InvariantCulture);

    private static (string? Source, string? Target) Paths(XElement operation) => (At(operation, "sitem"), At(operation, "titem"));
}

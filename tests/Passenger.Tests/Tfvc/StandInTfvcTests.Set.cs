using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>What a test sets in the stand-in that no client asks for: an outage that lasts, changes pended in thousands, and
/// those of the kinds no request here pends.</summary>
public sealed partial class StandInTfvcTests
{
    private static async Task A_server_that_is_away_answers_nothing_until_it_is_back()
    {
        await using StandInTfvc server = new(new() { SignIn = StandInSignIn.Token("secret") });
        using Client client = new(server) { Authorization = new("Basic", Convert.ToBase64String("anyone:secret"u8)) };
        server.AnswerOnce("GetServerSettings", 503);
        server.Away = true;
        for (int asked = 1; asked <= 2; asked++)
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.AskAsync(Repository4, "<GetServerSettings/>"));
            Assert.Equal((asked, asked, 0), (server.Asked.Count, server.Connections, server.LogOns));
        }
        server.Away = false;
        // What was planned waited: it is for an answer.
        Assert.Equal(503, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
        Assert.Equal(200, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
        Assert.Equal([503, 200], server.AskedSince(2).Select(asked => asked.Status));
    }

    private static async Task Files_put_at_once_are_pended_as_one_after_another()
    {
        StandInChange[] changes =
        [
            StandInChange.Put("$/A/two.cs", "more"), StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Delete("$/A/old"), StandInChange.Put("$/A/lib/one.cs", "more", 1252),
            StandInChange.Put("$/A/src/one.cs", "at the old name"), StandInChange.Put("$/A/two.cs", "and more"), StandInChange.Put("$/A/new.cs", "new"), StandInChange.Put("$/a/NEW.cs", "newer"),
        ];
        string[] atOnce = await PendedAsync(mine => mine.Pend(changes));
        string[] inTurn = await PendedAsync(mine => Array.ForEach(changes, change => mine.Pend(change)));
        Assert.Equal(inTurn, atOnce);
        Assert.Equal(["$/A/lib Rename", "$/A/lib/one.cs Edit Encoding", "$/A/new.cs Add Edit Encoding", "$/A/old Delete", "$/A/src/one.cs Add Edit Encoding", "$/A/two.cs Edit"],
            atOnce.Where(row => row.Contains('|', StringComparison.Ordinal)).Select(row => row.Split(" |")[0]).Order(StringComparer.Ordinal));

        static async Task<string[]> PendedAsync(Action<StandInWorkspace> pend)
        {
            await using StandInTfvc server = new();
            server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"), StandInChange.Put("$/A/old/three.cs", "three"));
            StandInWorkspace mine = Mine(server);
            pend(mine);
            return
            [
                .. mine.Pending.Select(row => $"{row.ServerPath} {row.Types} | {row.Id} {row.Source} {row.Version} {row.Encoding} {row.Local} {Encoding.UTF8.GetString(row.Uploaded ?? [])}"),
                .. mine.Held.Select(held => held.ToString()),
            ];
        }
    }

    /// <summary>The cost is counted in what the thread allocates, the same on every machine: looking through the workspace for
    /// each file, four times the files would allocate sixteen times as much.</summary>
    private static async Task Thousands_of_files_are_pended_at_a_cost_that_grows_with_their_number()
    {
        const int Few = 1000, Many = 4 * Few;
        await using StandInTfvc small = new();
        await using StandInTfvc large = new();
        long few = Pended(small, Few);
        long many = Pended(large, Many);
        Assert.True(many < 8 * few, $"{Many} files pended allocate {many} bytes and {Few} of them {few}: the workspace is looked through again for each");

        using Client client = new(large);
        (int _, XElement sets) = await client.AskAsync(Repository5, $"<QueryPendingSets><generateDownloadUrls>true</generateDownloadUrls>{LongestPath}</QueryPendingSets>");
        ILookup<string?, XElement> told = sets.Descendants(Types + "PendingChange").ToLookup(row => At(row, "chg"));
        Assert.Equal((Many - Many / 4, Many / 4), (told["Edit"].Count(row => At(row, "durl") is not null), told["Add Edit Encoding"].Count(row => At(row, "durl") is null)));

        // The last quarter is added; of the rest, checked out, a third is held before.
        static long Pended(StandInTfvc server, int files)
        {
            server.Commit("one", [.. Enumerable.Range(0, files - files / 4).Select(number => Put(number, "one"))]);
            StandInWorkspace mine = Mine(server);
            mine.Get("$/A/0");
            StandInChange[] changes = [.. Enumerable.Range(0, files).Select(number => Put(number, "two"))];
            long before = GC.GetAllocatedBytesForCurrentThread();
            mine.Pend(changes);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(files, mine.Pending.Count);
            return allocated;
        }

        static StandInChange Put(int number, string text) => StandInChange.Put(string.Create(CultureInfo.InvariantCulture, $"$/A/{number % 3}/{number}.cs"), text);
    }

    private static async Task A_kind_of_change_only_a_test_sets_is_told_with_its_contents_address()
    {
        await using StandInTfvc server = new();
        int first = server.Commit("one", [.. new[] { "source", "gone", "seen", "merged", "locked" }.Select(name => StandInChange.Put($"$/A/{name}.cs", name))]);
        int second = server.Commit("two", StandInChange.Put("$/A/source.cs", "newer"));
        int third = server.Commit("three", StandInChange.Delete("$/A/gone.cs"));
        StandInWorkspace mine = Mine(server);
        mine.Get(second - 1);
        mine.Get("$/A/gone.cs");
        mine.Pend(StandInChange.Branch("$/A/source.cs", "$/A/branch.cs"), StandInChange.Undelete("$/A/gone.cs"), StandInChange.Merge("$/A/seen.cs"), StandInChange.Merge("$/A/merged.cs", "both"u8.ToArray()));
        mine.Lock("$/A/locked.cs", "Checkin");

        using Client client = new(server);
        (int _, XElement sets) = await client.AskAsync(Repository5, $"<QueryPendingSets><generateDownloadUrls>true</generateDownloadUrls>{LongestPath}</QueryPendingSets>");
        Dictionary<string, XElement> rows = sets.Descendants(Types + "PendingChange").ToDictionary(row => At(row, "item")!, StringComparer.Ordinal);
        foreach ((string name, string kinds, int version, int fromVersion, int deletion, string content) in new[]
        {
            ("branch", "Branch", 0, second, 0, "newer"), ("gone", "Undelete", third, 0, 1, "gone"), ("seen", "Merge", first, 0, 0, "seen"), ("merged", "Edit Merge", first, 0, 0, "merged"),
            ("locked", "Lock", first, 0, 0, "locked"),
        })
        {
            XElement row = rows[$"$/A/{name}.cs"];
            Assert.Equal((name, kinds, version, fromVersion, deletion), (name, At(row, "chg"), Whole(row, "ver"), Whole(row, "svrfm"), Whole(row, "did")));
            Assert.Equal((fromVersion == 0 ? null : "$/A/source.cs", $@"{Work}\{name}.cs", name == "locked" ? "Checkin" : null), (At(row, "srcitem"), At(row, "local"), At(row, "lock")));
            Assert.Equal(content, Encoding.UTF8.GetString(await client.DownloadAsync(row)));
        }
        (int _, XElement held) = await client.AskAsync(Repository4, "<QueryWorkspaceItems><workspaceName>Mine</workspaceName><workspaceOwner>.</workspaceOwner><items><ItemSpec item=\"$/A\" recurse=\"Full\"/></items>"
            + "<deletedState>NonDeleted</deletedState><itemType>File</itemType><generateDownloadUrls>false</generateDownloadUrls><options>0</options></QueryWorkspaceItems>");
        Assert.Equal([("branch", 64, 0), ("gone", 32, 0), ("locked", 256, first), ("merged", 130, first), ("seen", 128, first), ("source", 0, first)],
            held.Descendants(Types + "WorkspaceItem").Select(item => (At(item, "item")![4..^3], Whole(item, "ct"), Whole(item, "cs"))));

        // What becomes of such a row nothing says, so nothing is made up.
        foreach (string asked in new[]
        {
            $"<UndoPendingChanges>{InMine}<items><ItemSpec item=\"$/A/branch.cs\"/></items>{LongestPath}</UndoPendingChanges>",
            $"<Get>{InMine}<requests><GetRequest><VersionSpec xsi:type=\"LatestVersionSpec\"/></GetRequest></requests><maxResults>0</maxResults><options>0</options>{LongestPath}</Get>",
        })
        {
            server.Expect($"{asked[1..asked.IndexOf('>', StringComparison.Ordinal)]} in a workspace");
            (int status, XElement fault) = await client.AskAsync(Repository5, asked);
            Assert.Equal((500, "NotModelledException"), (status, Named(fault)));
        }
        Assert.Throws<InvalidOperationException>(() => mine.Pend(StandInChange.Merge("$/A/seen.cs")));
        Assert.Throws<InvalidOperationException>(() => server.Commit("four", StandInChange.Merge("$/A/seen.cs")));
    }
}

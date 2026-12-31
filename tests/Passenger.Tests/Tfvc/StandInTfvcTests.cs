using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Passenger.Tests.Debugging.Helpers;

namespace Passenger.Tests.Tfvc;

/// <summary>The TFVC stand-in itself, driven with a bare HTTP client and envelopes written by hand as TEE writes them: it
/// keeps a server's state, answers in every form a server may, and fails the test for a request no server would take.</summary>
[Collection(Beside.Name)]
public sealed partial class StandInTfvcTests
{
    private const string Repository1 = "Repository v1.0", Repository4 = "Repository v4.0", Repository5 = "Repository v5.0";
    private const string InMine = "<workspaceName>Mine</workspaceName><ownerName>.</ownerName>";
    private const string LongestPath = "<maxClientPathLength>399</maxClientPathLength>";
    private static readonly XNamespace Types = "http://schemas.microsoft.com/TeamFoundation/2005/06/VersionControl/ClientServices/03";
    private static readonly XNamespace Places = "http://microsoft.com/webservices/";
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly string Work = OperatingSystem.IsWindows() ? @"C:\work" : @"U:\work";

    [Fact]
    public Task A_client_is_answered_from_a_servers_state() => Cases.AllAsync(
        ("the location service leads to each service, in both styles", The_location_service_leads_to_each_service),
        ("a commit is seen by a query and a download with its MD5", A_commit_is_seen_by_a_query_and_a_download),
        ("a check-out, an upload and a check-in make a changeset", A_check_out_an_upload_and_a_check_in_make_a_changeset),
        ("what a client says it fetched isn't told again", What_a_client_says_it_fetched_is_not_told_again),
        ("an add, a rename and a deletion are pended, undone and checked in", An_add_a_rename_and_a_deletion_are_undone_and_checked_in),
        ("a newer version than a pending change's is a conflict", A_newer_version_than_a_pending_changes_is_a_conflict),
        ("history and changesets come in parts", History_and_changesets_come_in_parts),
        ("what cannot be pended is a failure beside what can", What_cannot_be_pended_is_a_failure),
        ("a file comes in ranges, one sent again too", A_file_comes_in_ranges),
        ("every question asked beside is answered as the table has it", Every_question_is_answered_as_the_table_has_it),
        ("files put at once are pended as one after another", Files_put_at_once_are_pended_as_one_after_another),
        ("thousands of files are pended at a cost that grows with their number", Thousands_of_files_are_pended_at_a_cost_that_grows_with_their_number),
        ("a kind of change only a test sets is told with its content's address", A_kind_of_change_only_a_test_sets_is_told_with_its_contents_address));

    [Fact]
    public Task A_test_chooses_how_a_client_is_answered() => Cases.AllAsync(
        ("a token signs in, and a refused one is counted", A_token_signs_in_and_a_refused_one_is_counted),
        ("an account signs in by NTLM on its connection alone", An_account_signs_in_on_its_connection_alone),
        ("a request not signed in is refused in each way", A_request_not_signed_in_is_refused_in_each_way),
        ("an answer is held, lost, replaced or given more headers", An_answer_is_held_lost_replaced_or_given_more_headers),
        ("a server that is away answers nothing until it is back", A_server_that_is_away_answers_nothing_until_it_is_back),
        ("a fault names its exception and its properties", A_fault_names_its_exception_and_its_properties));

    /// <summary>What a request is that the stand-in refuses, and whether as one no server takes or as one it doesn't model.</summary>
    [Fact]
    public Task A_request_no_server_takes_fails_the_test() => Cases.EachAsync(
        new (string Name, string Service, string Request, bool IsModelled)[]
        {
            ("a misspelt element", Repository4, "<QueryWorkspace><workspaceNam>Mine</workspaceNam><ownerName>.</ownerName></QueryWorkspace>", true),
            ("elements out of order", Repository4, "<QueryWorkspace><ownerName>.</ownerName><workspaceName>Mine</workspaceName></QueryWorkspace>", true),
            ("an unknown attribute", Repository1, $"<QueryConflicts>{InMine}<items><ItemSpec item=\"$/A\" recursive=\"Full\"/></items></QueryConflicts>", true),
            ("an enumeration's value that isn't one", Repository1, $"<QueryConflicts>{InMine}<items><ItemSpec item=\"$/A\" recurse=\"All\"/></items></QueryConflicts>", true),
            ("a number left out", Repository4, "<QueryWorkspaces><ownerName>.</ownerName></QueryWorkspaces>", true),
            ("a derived type that doesn't say it is one", Repository5, $"<Get>{InMine}<requests><GetRequest><VersionSpec/></GetRequest></requests><maxResults>0</maxResults><options>0</options>{LongestPath}</Get>", true),
            ("a local path as the system writes it", Repository1, $"<QueryConflicts>{InMine}<items><ItemSpec item=\"/work/a.cs\"/></items></QueryConflicts>", true),
            ("everything again, in parts that would never end", Repository5, $"<Get>{InMine}<requests/><maxResults>1</maxResults><options>2</options>{LongestPath}</Get>", true),
            ("a type said of an operation", Repository4, "<GetServerSettings xsi:type=\"GetServerSettings\"/>", true),
            ("a type said of a list", Repository5, $"<Get>{InMine}<requests xsi:type=\"ArrayOfGetRequest\"/><maxResults>0</maxResults><options>0</options>{LongestPath}</Get>", true),
            ("a text where elements go", Repository5, $"<Get>{InMine}<requests><GetRequest>all</GetRequest></requests><maxResults>0</maxResults><options>0</options>{LongestPath}</Get>", true),
            ("a text where elements go that may all be left out", Repository5, CheckInOf("$/A").Replace("<info cset=\"-1\"/>", "<info cset=\"-1\"><CheckinNote>text</CheckinNote></info>", StringComparison.Ordinal), true),
            ("a text where an operation's elements go", Repository4, "<QueryWorkspaces>all<permissionsFilter>0</permissionsFilter></QueryWorkspaces>", true),
            ("a truth in capitals", Repository5, $"<QueryPendingSets><generateDownloadUrls>True</generateDownloadUrls>{LongestPath}</QueryPendingSets>", true),
            ("an element that says it is nothing", Repository4, "<QueryWorkspaces><ownerName xsi:nil=\"true\"/><permissionsFilter>0</permissionsFilter></QueryWorkspaces>", true),
            ("a version of a type that is none", Repository5, $"<Get>{InMine}<requests><GetRequest><VersionSpec xsi:type=\"ItemSpec\" item=\"$/A\"/></GetRequest></requests><maxResults>0</maxResults><options>0</options>{LongestPath}</Get>", true),
            ("a workspace without its name", Repository4, "<QueryWorkspace><ownerName>.</ownerName></QueryWorkspace>", true),
            ("a server path that ends in a slash", Repository1, Conflicts("$/A/"), true),
            ("a server path with a part from a dollar", Repository1, Conflicts("$/A/$one.cs"), true),
            ("a server path that ends in a period", Repository1, Conflicts("$/A/one."), true),
            ("a server path that ends in a space", Repository1, Conflicts("$/A/one "), true),
            ("a server path of a device's name", Repository1, Conflicts("$/A/con/one.cs"), true),
            ("a server path with too long a name", Repository1, Conflicts("$/A/" + new string('a', 257)), true),
            ("a server path that is too long", Repository1, Conflicts("$/A/" + new string('a', 200) + "/" + new string('b', 200)), true),
            ("a server path with backslashes", Repository1, Conflicts(@"$/A\one.cs"), true),
            ("a local path with slashes", Repository1, Conflicts(Work.Replace('\\', '/')), true),
            ("a local path that ends in a backslash", Repository1, Conflicts($@"{Work}\"), true),
            ("a version held of a slash", Repository5, Holding("lver=\"2\" sitem=\"/\""), true),
            ("a version held that never was", Repository5, Holding($"tlocal=\"{Work}\\one.cs\" lver=\"7\" sitem=\"$/A/one.cs\""), true),
            ("a version held of nothing pending", Repository5, Holding($"tlocal=\"{Work}\\one.cs\" lver=\"0\" sitem=\"$/A/one.cs\""), true),
            ("a version held of an item that is another", Repository5, Holding($"tlocal=\"{Work}\" lver=\"1\" sitem=\"$/\" itemid=\"9\""), true),
            ("an operation it doesn't have", Repository4, "<QueryWorkspaceNames/>", true),
            ("an operation not modelled", Repository1, "<CheckAuthentication/>", false),
            ("an option not modelled", Repository5, $"<Get>{InMine}<requests/><maxResults>0</maxResults><options>8</options>{LongestPath}</Get>", false),
        },
        async row =>
        {
            StandInTfvc server = new();
            StandInWorkspace mine = Mine(server);
            using Client client = new(server);
            (int status, XElement _) = await client.AskAsync(row.Service, row.Request);
            Assert.True(status == 500, $"{row.Name} was answered with {status}, as if a server took it");
            Assert.True((row.IsModelled ? server.Malformed : server.NotModelled).Count > 0, $"{row.Name} was kept as neither malformed nor not modelled");
            await Assert.ThrowsAsync<Xunit.Sdk.FailException>(async () => await server.DisposeAsync());
        },
        row => row.Name);

    [Fact]
    public async Task What_a_test_says_it_expects_does_not_fail_it()
    {
        await using StandInTfvc server = new();
        server.Expect(Repository1);
        using Client client = new(server);
        (int status, XElement fault) = await client.AskAsync(Repository1, "<CheckAuthentication/>");
        Assert.Equal(500, status);
        Assert.NotEqual(string.Empty, Named(fault));
    }

    /// <summary>One misreading of the protocol must not be able to hide in both the client and what its tests hold it to.</summary>
    [Fact]
    public void The_stand_in_names_nothing_of_the_client_it_tests()
    {
        string folder = Path.Combine(Debuggees.Root, "tests", "Passenger.Tests", "Tfvc");
        string[] files = [.. Directory.GetFiles(folder, "StandInTfvc*.cs").Where(file => !Path.GetFileName(file).StartsWith("StandInTfvcTests", StringComparison.Ordinal)), Path.Combine(folder, "TfvcTable.cs")];
        Assert.True(files.Length > 5, $"Only {files.Length} of the stand-in's sources were found, so the rule reads the wrong folder");
        string[] naming = [.. files.Where(file => OfTheClient().IsMatch(File.ReadAllText(file))).Select(file => Path.GetFileName(file))];
        Assert.True(naming.Length == 0, $"{string.Join(", ", naming)} names Passenger.Tfvc: what the stand-in takes from the client it can't find wrong in it");
    }

    private static async Task The_location_service_leads_to_each_service()
    {
        foreach (StandInTfvcOptions options in new StandInTfvcOptions[] { new(), new() { AccessPointsHoldDirectory = true, Gzip = true }, new() { Hosted = true, Chunked = true } })
        {
            await using StandInTfvc server = new(options);
            using Client client = new(server);
            (int _, XElement answer) = await client.AskAsync("Location v3.0", "<Connect><connectOptions>1</connectOptions><lastChangeId>-1</lastChangeId><features>0</features></Connect>");
            XElement data = answer.Descendants(Places + "LocationServiceData").Single();
            XElement[] services = [.. data.Descendants(Places + "ServiceDefinition")];
            Assert.True(services.Length == 17, $"{services.Length} services were told, not every one");
            string directory = answer.Element(Places + "ConnectResult")!.Attribute("WebApplicationRelativeDirectory")!.Value;
            string point = data.Descendants(Places + "AccessMapping").Single().Attribute("AccessPoint")!.Value.TrimEnd('/');
            string root = options.AccessPointsHoldDirectory ? point : point + directory;
            XElement newest = services.Single(service => service.Attribute("serviceType")!.Value == "ISCCProvider5.2");
            string address = options.Hosted ? newest.Descendants(Places + "LocationMapping").Single().Attribute("location")!.Value : root + newest.Attribute("relativePath")!.Value;
            Assert.Equal(server.Collection.AbsoluteUri + "/VersionControl/v5.0/Repository.asmx", address);
            (int _, XElement again) = await client.AskAsync("Location v3.0", $"<Connect><connectOptions>1</connectOptions><lastChangeId>{server.LastChangeId}</lastChangeId><features>0</features></Connect>");
            Assert.True(!again.Descendants(Places + "ServiceDefinition").Any(), "A client whose services are fresh was told them again");
        }
        await using StandInTfvc old = new(new() { Without = ["ISCCProvider5", "ISCCProvider5.1", "ISCCProvider5.2"] });
        using Client asking = new(old);
        Assert.Equal(404, (await asking.AskAsync(Repository5, $"<UpdateLocalVersion>{InMine}{LongestPath}</UpdateLocalVersion>")).Status);
    }

    private static async Task A_commit_is_seen_by_a_query_and_a_download()
    {
        foreach (bool isPacked in new[] { false, true })
        {
            await using StandInTfvc server = new(new() { GzipFiles = isPacked, Gzip = isPacked });
            int first = server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one\r\n"), StandInChange.Put("$/A/empty.bin", []));
            server.Commit("two", StandInChange.Put("$/A/src/one.cs", "two"));
            using Client client = new(server);
            XElement item = (await client.ItemsAsync("$/A/src/*.cs", "None", $"<version xsi:type=\"ChangesetVersionSpec\" cs=\"{first}\"/>")).Single();
            Assert.Equal((first, "$/A/src/one.cs"), (int.Parse(item.Attribute("cs")!.Value, null), item.Attribute("item")!.Value));
            byte[] bytes = await client.DownloadAsync(item);
            Assert.Equal("one\r\n"u8, bytes);
            Assert.Equal(Convert.ToBase64String(MD5.HashData(bytes)), item.Attribute("hash")!.Value);
            Assert.Equal(["$/A", "$/A/empty.bin", "$/A/src", "$/A/src/one.cs"], (await client.ItemsAsync("$/A", "Full")).Select(found => found.Attribute("item")!.Value));
            Assert.Empty(await client.DownloadAsync((await client.ItemsAsync("$/A/empty.bin", "None")).Single()));
            Assert.Equal(2, server.Downloads.Count);
        }
    }

    private static async Task A_check_out_an_upload_and_a_check_in_make_a_changeset()
    {
        await using StandInTfvc server = new();
        int before = server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        using Client client = new(server);
        XElement edited = (await client.PendAsync("Edit", $@"{Work}\one.cs")).Single();
        Assert.Equal((mine.Pending.Single().Id.ToString((IFormatProvider?)null), $@"{Work}\one.cs"), (edited.Attribute("pcid")!.Value, edited.Attribute("tlocal")!.Value));
        await client.PendAsync("Edit", $@"{Work}\two.cs");
        Assert.Equal(200, await client.UploadAsync("$/A/one.cs", "newer"u8.ToArray()));
        XElement answer = await client.CheckInAsync("$/A/one.cs", "$/A/two.cs");
        XElement result = answer.Element(Types + "CheckInResult")!;
        Assert.Equal(before + 1, int.Parse(result.Attribute("cset")!.Value, null));
        Assert.True(result.Descendants(Types + "string").Single().Value == "$/A/two.cs", "A file checked out and not changed was checked in, or its change is still pending");
        StandInChangeset made = server.Changesets[^1];
        Assert.Equal(("said", "Anna", "checked", 7), (made.Comment, made.Notes["Reviewer"], made.PolicyOverride, made.WorkItems.Single().Id));
        Assert.Equal("$/A/one.cs", made.Changes.Single().ServerPath);
        Assert.Equal("newer"u8, server.Content("$/A/one.cs")!);
        Assert.Empty(mine.Pending);
        Assert.True(mine.Held.Single(held => held.ServerPath == "$/A/one.cs").Version == before + 1, "The workspace doesn't hold what it checked in, though the server sees to that");
    }

    private static async Task What_a_client_says_it_fetched_is_not_told_again()
    {
        await using StandInTfvc server = new();
        int first = server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"));
        StandInWorkspace mine = Mine(server);
        using Client client = new(server);
        XElement[] operations = await client.GetAsync();
        Assert.Equal(["$/A", "$/A/one.cs", "$/A/two.cs"], operations.Select(operation => operation.Attribute("titem")!.Value));
        await client.AcknowledgeAsync(operations);
        Assert.Equal(3, mine.Held.Count);
        Assert.Empty(await client.GetAsync());
        server.Commit("two", StandInChange.Put("$/A/one.cs", "newer"), StandInChange.Delete("$/A/two.cs"));
        operations = await client.GetAsync();
        Assert.Equal([($@"{Work}\two.cs", null, first), ($@"{Work}\one.cs", $@"{Work}\one.cs", first)],
            operations.Select(operation => (operation.Attribute("slocal")!.Value, operation.Attribute("tlocal")?.Value, int.Parse(operation.Attribute("lver")!.Value, null))));
        await client.AcknowledgeAsync(operations);
        Assert.Equal(["$/A", "$/A/one.cs"], mine.Held.Select(held => held.ServerPath));
        Assert.True((await client.GetAsync(options: 2)).Length == 2, "Asked for everything again, the server didn't tell of what is held already");
    }

    private static async Task An_add_a_rename_and_a_deletion_are_undone_and_checked_in()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        using Client client = new(server);
        XElement[] moved = await client.PendAsync("Rename", $@"{Work}\src", $"target=\"{Work}\\lib\"");
        Assert.Equal([$@"{Work}\lib", $@"{Work}\lib\one.cs"], moved.Select(operation => operation.Attribute("tlocal")!.Value));
        await client.AcknowledgeAsync(moved);
        XElement[] gone = await client.PendAsync("Delete", "$/A/two.cs");
        Assert.True(gone.Single().Attribute("tlocal") is null, "A deletion left its file where it was");
        await client.AcknowledgeAsync(gone);
        await client.PendAsync("Add", $@"{Work}\three.cs", "enc=\"65001\" type=\"File\"");
        Assert.Equal(["Rename", "Add Edit Encoding", "Delete"], mine.Pending.OrderBy(pending => pending.ServerPath, StringComparer.Ordinal).Select(pending => pending.Types));

        (int _, XElement undone) = await client.AskAsync(Repository5, $"<UndoPendingChanges>{InMine}<items><ItemSpec item=\"$/A\" recurse=\"Full\"/></items>{LongestPath}</UndoPendingChanges>");
        Dictionary<string, XElement> back = undone.Descendants(Types + "GetOperation").ToDictionary(operation => operation.Attribute("titem")!.Value, StringComparer.Ordinal);
        Assert.Equal(["$/A/src", "$/A/src/one.cs", "$/A/three.cs", "$/A/two.cs"], back.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(($@"{Work}\lib\one.cs", $@"{Work}\src\one.cs"), (back["$/A/src/one.cs"].Attribute("slocal")!.Value, back["$/A/src/one.cs"].Attribute("tlocal")!.Value));
        Assert.True(back["$/A/two.cs"].Attribute("slocal") is null && back["$/A/two.cs"].Attribute("durl") is not null, "A deletion undone doesn't give the file back");
        Assert.Empty(mine.Pending);

        mine.Get();
        mine.Pend(StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Delete("$/A/two.cs"), StandInChange.Put("$/A/three.cs", "three"));
        await client.CheckInAsync();
        Assert.Equal(["$/", "$/A", "$/A/lib", "$/A/lib/one.cs", "$/A/three.cs"], server.Items());
        Assert.Equal(["$/A", "$/A/lib", "$/A/lib/one.cs", "$/A/three.cs"], mine.Held.Select(held => held.ServerPath));
    }

    private static async Task A_newer_version_than_a_pending_changes_is_a_conflict()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Pend(StandInChange.Put("$/A/one.cs", "mine"));
        int theirs = server.Commit("two", StandInChange.Put("$/A/one.cs", "theirs"));
        using Client client = new(server);
        XElement operation = (await client.GetAsync()).Single(operation => operation.Attribute("titem")!.Value == "$/A/one.cs");
        Assert.Equal("true", operation.Attribute("cnflct")?.Value);
        Assert.Equal((theirs, false), (mine.Conflicts.Single().TheirVersion, mine.Conflicts.Single().IsNamespace));
        (int _, XElement told) = await client.AskAsync(Repository1, $"<QueryConflicts>{InMine}</QueryConflicts>");
        XElement conflict = told.Descendants(Types + "Conflict").Single();
        Assert.Equal((theirs.ToString((IFormatProvider?)null), "Edit", "2"), (conflict.Attribute("tver")!.Value, conflict.Attribute("bchg")?.Value, conflict.Attribute("tctyp")?.Value));
        XElement refused = await client.CheckInAsync("$/A/one.cs");
        Assert.Equal(("0", 1), (refused.Element(Types + "CheckInResult")!.Attribute("cset")!.Value, refused.Element(Types + "conflicts")!.Elements().Count()));
        Assert.Equal(theirs, server.Latest);
    }

    private static async Task History_and_changesets_come_in_parts()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"));
        int renamed = server.Commit(new StandInCheckIn("two") { Owner = @"CORP\cleo", PolicyOverride = "late" }, StandInChange.Rename("$/A/one.cs", "$/A/uno.cs"));
        int last = server.Commit("three", StandInChange.Put("$/A/uno.cs", "uno"));
        using Client client = new(server);
        Assert.Equal([last, renamed], await HistoryAsync("$/A/uno.cs", 2));
        Assert.Equal([last, renamed, renamed - 1], await HistoryAsync("$/A/uno.cs", 256));
        Assert.Equal([renamed], await HistoryAsync("$/A", 256, @"<user>CORP\cleo</user>"));

        (int _, XElement changeset) = await client.AskAsync(Repository4, $"<QueryChangesetExtended><changesetId>{renamed}</changesetId><includeChanges>true</includeChanges><generateDownloadUrls>true</generateDownloadUrls></QueryChangesetExtended>");
        Assert.Equal("late", changeset.Descendants(Types + "PolicyOverride").Single().Element(Types + "Comment")!.Value);
        Assert.Equal("Rename", changeset.Descendants(Types + "Change").Single().Attribute("type")!.Value);

        List<string> paths = [];
        string after = string.Empty;
        for (XElement[] page = await PageAsync(after); page.Length > 0; page = await PageAsync(after))
        {
            paths.AddRange(page.Select(change => change.Element(Types + "Item")!.Attribute("item")!.Value));
            after = $"<lastItem item=\"{paths[^1]}\"/>";
        }
        Assert.Equal(["$/A", "$/A/one.cs", "$/A/two.cs"], paths);

        async Task<IEnumerable<int>> HistoryAsync(string path, int most, string user = "")
        {
            (int _, XElement answer) = await client.AskAsync(Repository1, $"<QueryHistory><itemSpec item=\"{path}\" recurse=\"{(path == "$/A" ? "Full" : "None")}\"/><versionItem xsi:type=\"LatestVersionSpec\"/>{user}"
                + $"<maxCount>{most}</maxCount><includeFiles>true</includeFiles><generateDownloadUrls>false</generateDownloadUrls><slotMode>false</slotMode><sortAscending>false</sortAscending></QueryHistory>");
            return answer.Descendants(Types + "Changeset").Select(changeset => int.Parse(changeset.Attribute("cset")!.Value, null));
        }

        async Task<XElement[]> PageAsync(string from)
        {
            (int _, XElement answer) = await client.AskAsync(Repository4, $"<QueryChangesForChangeset><changesetId>{renamed - 1}</changesetId><generateDownloadUrls>false</generateDownloadUrls>"
                + $"<pageSize>2</pageSize>{from}<includeMergeSourceInfo>false</includeMergeSourceInfo></QueryChangesForChangeset>");
            return [.. answer.Descendants(Types + "Change")];
        }
    }

    private static async Task What_cannot_be_pended_is_a_failure()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        server.Refuse(new StandInFailure("PendChanges", "$/A/one.cs", "TheirOwnException", "no"));
        using Client client = new(server);
        (int status, XElement answer) = await client.AskAsync(Repository5, $"<PendChanges>{InMine}<changes>{Change("Edit", "$/A/one.cs")}{Change("Edit", "$/A/none.cs")}{Change("Lock", "$/A/one.cs", "lock=\"CheckOut\"")}</changes>"
            + $"<pendChangesOptions>0</pendChangesOptions><supportedFeatures>1919</supportedFeatures>{LongestPath}</PendChanges>");
        Assert.Equal(200, status);
        Assert.Equal(["TheirOwnException", "ItemNotFoundException"], answer.Element(Types + "failures")!.Elements().Select(failure => failure.Attribute("code")!.Value));
        Assert.Equal(("Lock", "CheckOut"), (mine.Pending.Single().Types, mine.Pending.Single().Lock));
        (int _, XElement sets) = await client.AskAsync(Repository5, "<QueryPendingSets><itemSpecs><ItemSpec item=\"$/\" recurse=\"Full\"/></itemSpecs>"
            + $"<generateDownloadUrls>true</generateDownloadUrls>{LongestPath}</QueryPendingSets>");
        Assert.Equal("$/A/one.cs", sets.Descendants(Types + "PendingChange").Single().Attribute("item")!.Value);
        (int _, XElement extended) = await client.AskAsync(Repository4, "<QueryItemsExtended><workspaceName>Mine</workspaceName><workspaceOwner>.</workspaceOwner><items><ItemSpec item=\"$/A/one.cs\"/></items>"
            + "<deletedState>NonDeleted</deletedState><itemType>Any</itemType><options>0</options></QueryItemsExtended>");
        Assert.Equal(("CheckOut", @"CORP\anna"), (extended.Descendants(Types + "ExtendedItem").Single().Attribute("lock")!.Value, extended.Descendants(Types + "ExtendedItem").Single().Attribute("lowner")!.Value));
    }

    private static async Task A_file_comes_in_ranges()
    {
        StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Pend(StandInChange.Put("$/A/one.cs", "mine"));
        using Client client = new(server);
        byte[] bytes = [.. Enumerable.Range(0, 1000).Select(number => (byte)(number * 7))];
        Assert.Equal(200, await client.UploadAsync("$/A/one.cs", bytes, 0, 600));
        Assert.Equal(200, await client.UploadAsync("$/A/one.cs", bytes, 0, 600));
        Assert.Equal("mine"u8, mine.Pending.Single().Uploaded!);
        Assert.Equal(200, await client.UploadAsync("$/A/one.cs", bytes, 600, 400));
        Assert.Equal(bytes, mine.Pending.Single().Uploaded);
        Assert.Equal(3, server.Uploads.Count);
        Assert.Equal(500, await client.UploadAsync("$/A/two.cs", bytes));
        Assert.True(server.Malformed.Count == 0, "A file with no change pending is refused as any other request, not as one no client sends");
        Assert.Equal(500, await client.UploadAsync("$/A/one.cs", bytes, charset: "utf-8"));
        await Assert.ThrowsAsync<Xunit.Sdk.FailException>(async () => await server.DisposeAsync());
    }

    private static async Task Every_question_is_answered_as_the_table_has_it()
    {
        const string InWorkspace = "<workspaceName>Mine</workspaceName><workspaceOwner>.</workspaceOwner><items><ItemSpec item=\"$/A\" recurse=\"Full\"/></items><deletedState>Any</deletedState><itemType>Any</itemType>";
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/src/one.cs", "one"), StandInChange.Put("$/A/two.cs", "two"), StandInChange.Put("$/A/old/three.cs", "three"));
        StandInWorkspace mine = Mine(server);
        mine.Pend(StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Delete("$/A/old"), StandInChange.Put("$/A/new.cs", "new"), StandInChange.Put("$/A/two.cs", "more"));
        server.AddWorkspace("Theirs", @"CORP\ben", "OTHER", ("$/A", "/work"), ("$/A/old", null)).Lock("$/A/two.cs", "Checkin");
        server.Commit("two", StandInChange.Put("$/A/new.cs", "theirs"));
        using Client client = new(server);
        await client.GetAsync();
        foreach ((string service, string request, string row, int rows) in new[]
        {
            (Repository1, "<GetRepositoryProperties/>", "GetRepositoryPropertiesResult", 1),
            (Repository4, "<GetServerSettings/>", "GetServerSettingsResult", 1),
            (Repository4, "<QueryWorkspaces><permissionsFilter>0</permissionsFilter></QueryWorkspaces>", "Workspace", 2),
            (Repository4, "<QueryWorkspaces><ownerName>.</ownerName><permissionsFilter>15</permissionsFilter></QueryWorkspaces>", "Workspace", 1),
            (Repository4, $"<QueryWorkspaceItems>{InWorkspace}<generateDownloadUrls>true</generateDownloadUrls><options>32</options></QueryWorkspaceItems>", "WorkspaceItem", 6),
            (Repository4, $"<QueryItemsExtended>{InWorkspace}<options>0</options></QueryItemsExtended>", "ExtendedItem", 8),
            (Repository5, $"<QueryPendingSets><generateDownloadUrls>true</generateDownloadUrls>{LongestPath}</QueryPendingSets>", "PendingChange", 5),
            (Repository1, $"<QueryConflicts>{InMine}</QueryConflicts>", "Conflict", 1),
            ("Location v3.0", "<QueryServices><serviceTypeFilters><ServiceTypeFilter ServiceType=\"*\"/></serviceTypeFilters><lastChangeId>-1</lastChangeId></QueryServices>", "ServiceDefinition", 17),
        })
        {
            (int status, XElement answer) = await client.AskAsync(service, request);
            XElement[] found = [.. answer.Descendants().Where(element => element.Name.LocalName == row)];
            Assert.True(status == 200 && found.Length == rows, $"{answer.Name.LocalName} told {found.Length} of {row}, not {rows}, with {status}: {string.Join(", ", found.Select(one => one.Attribute("item") ?? one.Attribute("titem")))}");
        }
        Assert.True(mine.Conflicts.Single().IsNamespace, "A file added where another was checked in is no conflict of names");
    }

    private static async Task A_token_signs_in_and_a_refused_one_is_counted()
    {
        await using StandInTfvc server = new(new() { SignIn = StandInSignIn.Token("secret") });
        using Client client = new(server);
        Assert.Equal(401, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
        Assert.Equal((0, 0), (server.LogOns, server.FailedLogOns));
        client.Authorization = Basic("wrong");
        Assert.Equal(401, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
        client.Authorization = Basic("secret");
        Assert.Equal(200, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
        Assert.Equal((2, 1), (server.LogOns, server.FailedLogOns));
        Assert.Equal([401, 401, 200], server.AskedOf("GetServerSettings").Select(asked => asked.Status));

        foreach (string given in new[] { "none!", "d2l0aG91dCBhIGNvbG9u", "" })
        {
            StandInTfvc strict = new(new() { SignIn = StandInSignIn.Token("secret") });
            using Client careless = new(strict);
            careless.Authorization = new("Basic", given);
            Assert.Equal(401, (await careless.AskAsync(Repository4, "<GetServerSettings/>")).Status);
            await Assert.ThrowsAsync<Xunit.Sdk.FailException>(async () => await strict.DisposeAsync());
        }

        static AuthenticationHeaderValue Basic(string token) => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"anyone:{token}")));
    }

    private static async Task An_account_signs_in_on_its_connection_alone()
    {
        await using StandInTfvc server = new(new() { SignIn = StandInSignIn.Account(@"CORP\anna", "NTLM") });
        foreach ((string user, int status) in new[] { ("ben", 401), ("anna", 200) })
        {
            using Client client = new(server);
            client.Authorization = new("NTLM", Convert.ToBase64String([.. "NTLMSSP\0"u8, 1, 0, 0, 0, 7, 0x82, 8, 0, .. new byte[16]]));
            Assert.Equal(401, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
            client.Authorization = new("NTLM", Convert.ToBase64String(Third("CORP", user)));
            Assert.Equal(status, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
            client.Authorization = null;
            Assert.Equal(status, (await client.AskAsync(Repository4, "<GetServerSettings/>")).Status);
        }
        Assert.Equal((2, 1, 2), (server.LogOns, server.FailedLogOns, server.Connections));

        static byte[] Third(string domain, string user)
        {
            byte[] message = [.. "NTLMSSP\0"u8, 3, 0, 0, 0, .. new byte[52], .. Encoding.Unicode.GetBytes(domain + user)];
            Place(28, domain.Length * 2, 64);
            Place(36, user.Length * 2, 64 + domain.Length * 2);
            return message;

            void Place(int at, int length, int offset)
            {
                BinaryPrimitives.WriteInt16LittleEndian(message.AsSpan(at), (short)length);
                BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(at + 4), offset);
            }
        }
    }

    private static async Task A_request_not_signed_in_is_refused_in_each_way()
    {
        foreach ((StandInRefusal refusal, int status, string header) in new[]
        {
            (StandInRefusal.Challenge, 401, "WWW-Authenticate"), (StandInRefusal.ChallengeWithPage, 401, "X-TFS-FedAuthRealm"), (StandInRefusal.Redirect, 302, "Location"),
            (StandInRefusal.PageAsNonAuthoritative, 203, "X-TFS-FedAuthIssuer"), (StandInRefusal.Page, 200, "X-TFS-FedAuthRedirect"),
        })
        {
            await using StandInTfvc server = new(new() { SignIn = StandInSignIn.Token("secret"), Refusal = refusal });
            using Client client = new(server);
            using HttpResponseMessage answer = await client.SendAsync(Repository4, "<GetServerSettings/>");
            Assert.Equal((status, true), ((int)answer.StatusCode, answer.Headers.Contains(header)));
        }
    }

    private static async Task An_answer_is_held_lost_replaced_or_given_more_headers()
    {
        await using StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"));
        StandInWorkspace mine = Mine(server);
        mine.Get();
        using Client client = new(server);
        using StandInHeldAnswer held = server.Hold("PendChanges");
        Task<XElement[]> pending = Waiting.Apart(() => client.PendAsync("Edit", "$/A/one.cs"));
        await Task.WhenAny(held.Reached, pending);
        Assert.True(mine.Pending.Count == 1 && !pending.IsCompleted, "A held answer was sent, or what it answers wasn't done");
        held.Dispose();
        Assert.Single(await pending);

        server.Drop("UndoPendingChanges", StandInDrop.Before);
        server.Drop("UndoPendingChanges", StandInDrop.After);
        foreach (int left in new[] { 1, 0 })
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.AskAsync(Repository5, $"<UndoPendingChanges>{InMine}<items><ItemSpec item=\"$/A/one.cs\"/></items>{LongestPath}</UndoPendingChanges>"));
            Assert.True(mine.Pending.Count == left, $"{mine.Pending.Count} changes are pending once an undo's connection was dropped, not {left}");
        }

        // .NET's client asks again by itself for a download whose kept connection is dropped: a client's own retry isn't in it.
        XElement item = (await client.ItemsAsync("$/A/one.cs", "None")).Single();
        server.Drop("Download", StandInDrop.Before);
        byte[] bytes = await client.DownloadAsync(item);
        Assert.Equal("one"u8, bytes);
        Assert.Equal(2, server.AskedOf("Download").Count);

        server.AnswerOnce("GetServerSettings", 429, headers: ("Retry-After", "5"));
        server.AddHeaders("GetServerSettings", ("Retry-After", "7"));
        using HttpResponseMessage busy = await client.SendAsync(Repository4, "<GetServerSettings/>");
        using HttpResponseMessage slowed = await client.SendAsync(Repository4, "<GetServerSettings/>");
        Assert.Equal((429, 5d, 200, 7d), ((int)busy.StatusCode, busy.Headers.RetryAfter!.Delta!.Value.TotalSeconds, (int)slowed.StatusCode, slowed.Headers.RetryAfter!.Delta!.Value.TotalSeconds));

        StandInTfvc strict = new();
        strict.AnswerOnce("GetServerSettings", 503);
        using Client careless = new(strict);
        Assert.Equal(503, (await careless.AskAsync(Repository4, "<GetServerSettings><all/></GetServerSettings>")).Status);
        strict.AnswerOnce("Upload", 503);
        Assert.Equal(503, await careless.UploadFormAsync("none"));
        Assert.Equal(2, strict.Malformed.Count);
        await Assert.ThrowsAsync<Xunit.Sdk.FailException>(async () => await strict.DisposeAsync());
    }

    private static async Task A_fault_names_its_exception_and_its_properties()
    {
        foreach (bool isCapital in new[] { false, true })
        {
            await using StandInTfvc server = new(new() { CapitalDetail = isCapital });
            using Client client = new(server);
            (int status, XElement fault) = await client.AskAsync(Repository4, "<QueryWorkspace><workspaceName>None</workspaceName><ownerName>.</ownerName></QueryWorkspace>");
            Assert.Equal((500, "WorkspaceNotFoundException"), (status, Named(fault)));
            Assert.True(fault.Element(isCapital ? Soap + "Detail" : "detail") is not null, "A fault's details came under the other name");
            server.FaultOnce("GetServerSettings", "ActionDeniedBySubscriberException", "no", ("SubCode", 1), ("AffectedBuildDefinitionNames", new[] { "Nightly" }));
            (int _, XElement denied) = await client.AskAsync(Repository4, "<GetServerSettings/>");
            Assert.Equal(["SubCode", "AffectedBuildDefinitionNames"], denied.Descendants("property").Select(property => property.Attribute("name")!.Value));
        }
    }

    private static string Conflicts(string item) => $"<QueryConflicts>{InMine}<items><ItemSpec item=\"{item}\"/></items></QueryConflicts>";

    private static string Holding(string update) =>
        $"<UpdateLocalVersion>{InMine}<updates><ServerItemLocalVersionUpdate xsi:type=\"ServerItemLocalVersionUpdate\" {update}/></updates>{LongestPath}</UpdateLocalVersion>";

    private static StandInWorkspace Mine(StandInTfvc server) => server.AddWorkspace("Mine", @"CORP\anna", "BOX", ("$/A", Work));

    /// <summary>The exception a fault names.</summary>
    private static string Named(XElement fault) => fault.Element(Soap + "Code")?.Element(Soap + "Subcode")?.Element(Soap + "Value")?.Value ?? string.Empty;

    private static string Change(string kind, string item, string more = "", string recursion = "None") =>
        $"<ChangeRequest req=\"{kind}\" {more}><item item=\"{item}\" recurse=\"{recursion}\"/></ChangeRequest>";

    [GeneratedRegex(@"\bPassenger\s*\.\s*Tfvc\b", RegexOptions.CultureInvariant)]
    private static partial Regex OfTheClient();

    /// <summary>A client that writes what a test says and reads what it needs of the answer.</summary>
    private sealed class Client(StandInTfvc server) : IDisposable
    {
        private readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.GZip, UseProxy = false });

        public AuthenticationHeaderValue? Authorization
        {
            set => http.DefaultRequestHeaders.Authorization = value;
        }

        public void Dispose() => http.Dispose();

        public Task<HttpResponseMessage> SendAsync(string service, string request)
        {
            string[] named = service.Split(' ');
            string path = named[0] == "Location" ? "Services/v3.0/LocationService.asmx" : $"VersionControl/{named[1]}/Repository.asmx";
            StringContent content = new("<?xml version=\"1.0\" ?><soap:Envelope xmlns:soap=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" "
                + $"xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><soap:Body xmlns=\"{(named[0] == "Location" ? Places : Types)}\">{request}</soap:Body></soap:Envelope>", Encoding.UTF8);
            content.Headers.ContentType = new("application/soap+xml") { CharSet = "utf-8" };
            return http.PostAsync($"{server.Collection}/{path}", content, TestContext.Current.CancellationToken);
        }

        /// <summary>What an answer's body holds, a response or a fault; an empty element where it holds no SOAP.</summary>
        public async Task<(int Status, XElement Answer)> AskAsync(string service, string request)
        {
            using HttpResponseMessage answer = await SendAsync(service, request);
            string text = await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return ((int)answer.StatusCode, answer.Content.Headers.ContentType?.MediaType == "application/soap+xml" ? XDocument.Parse(text).Descendants(Soap + "Body").Single().Elements().Single() : new XElement("none"));
        }

        public async Task<XElement[]> ItemsAsync(string path, string recursion, string version = "<version xsi:type=\"LatestVersionSpec\"/>")
        {
            (int status, XElement answer) = await AskAsync(Repository4, $"<QueryItems><items><ItemSpec item=\"{path}\" recurse=\"{recursion}\"/></items>{version}<deletedState>NonDeleted</deletedState><itemType>Any</itemType>"
                + "<generateDownloadUrls>true</generateDownloadUrls><options>0</options></QueryItems>");
            Assert.Equal(200, status);
            return [.. answer.Descendants(Types + "Item")];
        }

        public async Task<byte[]> DownloadAsync(XElement item)
        {
            using HttpResponseMessage answer = await http.GetAsync($"{server.Collection}/VersionControl/v1.0/item.ashx?{item.Attribute("durl")!.Value}", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            byte[] bytes = await answer.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
            return answer.Content.Headers.ContentType!.MediaType == "application/gzip" ? Unpacked(bytes) : bytes;
        }

        public async Task<XElement[]> PendAsync(string kind, string item, string more = "", string recursion = "None")
        {
            XElement answer = await PendAnyAsync(kind, item, more, recursion);
            Assert.True(!answer.Element(Types + "failures")!.HasElements, $"{kind} of {item} was refused: {answer}");
            return [.. answer.Descendants(Types + "GetOperation")];
        }

        /// <summary>Asks for a change that may be refused, and gives the whole answer.</summary>
        public async Task<XElement> PendAnyAsync(string kind, string item, string more = "", string recursion = "None")
        {
            (int status, XElement answer) = await AskAsync(Repository5, $"<PendChanges>{InMine}<changes>{Change(kind, item, more, recursion)}</changes><pendChangesOptions>0</pendChangesOptions><supportedFeatures>1919</supportedFeatures>{LongestPath}</PendChanges>");
            Assert.True(status == 200, $"{kind} of {item} was answered with {answer}");
            return answer;
        }

        public async Task<XElement[]> UndoAsync(string item, string recursion = "None")
        {
            (int status, XElement answer) = await AskAsync(Repository5, $"<UndoPendingChanges>{InMine}<items><ItemSpec item=\"{item}\" recurse=\"{recursion}\"/></items>{LongestPath}</UndoPendingChanges>");
            Assert.True(status == 200 && !answer.Element(Types + "failures")!.HasElements, $"The undo of {item} was refused: {answer}");
            return [.. answer.Descendants(Types + "GetOperation")];
        }

        public async Task<XElement[]> GetAsync(int options = 0)
        {
            (int status, XElement answer) = await AskAsync(Repository5, $"<Get>{InMine}<requests><GetRequest><VersionSpec xsi:type=\"LatestVersionSpec\"/></GetRequest></requests><maxResults>0</maxResults><options>{options}</options>{LongestPath}</Get>");
            Assert.Equal(200, status);
            return [.. answer.Descendants(Types + "GetOperation")];
        }

        /// <summary>Says each operation was done, as TEE does: by the item's path checked in, the version it came to, or for one
        /// gone that has none the one it had, and where it stands.</summary>
        public Task AcknowledgeAsync(IEnumerable<XElement> operations) => SayAsync([.. operations.Select(operation => (
            At(operation, "sitem") is { } source and not "/" ? source : At(operation, "titem")!,
            At(operation, "tlocal") is null && Whole(operation, "sver") == 0 ? Whole(operation, "lver") : Whole(operation, "sver"),
            At(operation, "tlocal")))]);

        /// <summary>Says which version of an item stands where, or that it stands nowhere.</summary>
        public async Task SayAsync(params (string Path, int Version, string? Local)[] held)
        {
            string updates = string.Concat(held.Select(one => $"<ServerItemLocalVersionUpdate xsi:type=\"ServerItemLocalVersionUpdate\" {(one.Local is null ? "" : $"tlocal=\"{one.Local}\" ")}lver=\"{one.Version}\" sitem=\"{one.Path}\"/>"));
            (int status, XElement answer) = await AskAsync(Repository5, $"<UpdateLocalVersion>{InMine}<updates>{updates}</updates>{LongestPath}</UpdateLocalVersion>");
            Assert.True(status == 200, $"The versions held were refused: {answer}");
        }

        /// <summary>Checks in what is named, or everything, said to be uploaded, where nothing is.</summary>
        public async Task<XElement> CheckInAsync(params string[] items)
        {
            string named = items.Length == 0 ? string.Empty : $"<serverItems>{string.Concat(items.Select(item => $"<string>{item}</string>"))}</serverItems>";
            (int status, XElement answer) = await AskAsync(Repository5, $"<CheckIn>{InMine}{named}<info date=\"0001-01-01T00:00:00\" cset=\"-1\" owner=\".\"><Comment>said</Comment><CheckinNote><Values><CheckinNoteFieldValue name=\"Reviewer\" val=\"Anna\"/></Values></CheckinNote>"
                + "<PolicyOverride><Comment>checked</Comment></PolicyOverride></info><checkinNotificationInfo><WorkItemInfo><CheckinNotificationWorkItemInfo>"
                + "<Id>7</Id><CheckinAction>Associate</CheckinAction></CheckinNotificationWorkItemInfo></WorkItemInfo></checkinNotificationInfo>"
                + $"<checkinOptions>{(items.Length == 0 ? 32 : 0)}</checkinOptions><deferCheckIn>false</deferCheckIn><checkInTicket>0</checkInTicket>{LongestPath}</CheckIn>");
            Assert.Equal(200, status);
            return answer;
        }

        /// <summary>Uploads a file, or a range of it, as TEE's form has it.</summary>
        public Task<int> UploadAsync(string item, byte[] bytes, int from = 0, int? length = null, string? charset = null)
        {
            byte[] part = bytes[from..(from + (length ?? bytes.Length - from))];
            string text = Field("item", item) + Field("wsname", "Mine") + Field("wsowner", ".") + Field("filelength", $"{bytes.Length}") + Field("hash", Convert.ToBase64String(MD5.HashData(bytes)))
                + Field("range", $"bytes={from}-{from + part.Length - 1}/{bytes.Length}\r\n");
            string type = "application/octet-stream" + (charset is null ? string.Empty : $"; charset={charset}");
            return UploadFormAsync([.. Encoding.UTF8.GetBytes($"{text}--edge\r\nContent-Disposition: form-data; name=\"content\"; filename=\"item\"\r\nContent-Type: {type}\r\nContent-Transfer-Encoding: binary\r\n\r\n"), .. part, .. "\r\n--edge--\r\n"u8]);
        }

        public Task<int> UploadFormAsync(string form) => UploadFormAsync(Encoding.ASCII.GetBytes(form));

        private async Task<int> UploadFormAsync(byte[] form)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, $"{server.Collection}/VersionControl/v1.0/upload.ashx") { Content = new ByteArrayContent(form) };
            request.Content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=edge");
            return await StatusAsync(request);
        }

        public async Task<int> StatusAsync(HttpRequestMessage request)
        {
            using HttpResponseMessage answer = await http.SendAsync(request, TestContext.Current.CancellationToken);
            return (int)answer.StatusCode;
        }

        private static byte[] Unpacked(byte[] packed)
        {
            using MemoryStream bytes = new();
            using (GZipStream gzip = new(new MemoryStream(packed), CompressionMode.Decompress))
            {
                gzip.CopyTo(bytes);
            }
            return bytes.ToArray();
        }
    }
}

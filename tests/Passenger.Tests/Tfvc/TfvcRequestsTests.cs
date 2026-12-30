using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>Passenger's requests held to those of Microsoft's own client (<see cref="MicrosoftExchanges"/>): its session is
/// gone through again with Passenger in its place, asked for the same by what each kept request says, and each request it
/// sends is to say the same, but for the differences named here. What Passenger doesn't ask goes as it was kept, so both
/// find the server as it was.</summary>
[Collection(Beside.Name)]
public sealed class TfvcRequestsTests
{
    /// <summary>What Microsoft's client asks and Passenger has no use for: whether a server is older than 2010, services it
    /// names at Connect, and the kinds of files a server merges.</summary>
    private static readonly string[] Unasked = ["GetRegistrationEntries", "QueryServices", "GetRepositoryProperties", "QueryFileTypes"];

    /// <summary>The number of a file whose content the server destroyed, for which Passenger asks no server.</summary>
    private const string Destroyed = "fid=1023&";

    /// <summary>What the two say otherwise, an element or an attribute of an operation's request or of any.</summary>
    private static readonly (string? Operation, string Name)[] Differences =
    [
        // Whether a file is a program or a link on Unix, which Passenger doesn't read yet.
        (null, "itemPropertyFilters"),
        // Every workspace, also one the person may only read.
        ("QueryWorkspaces", "permissionsFilter"),
        // A history is shown, and its files are asked for one at a time.
        ("QueryHistory", "generateDownloadUrls"),
        // The date none was chosen for, and a name a server writes for itself.
        ("CheckIn", "date"),
        ("CheckIn", "ownerdisp"),
    ];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Asked_for_the_same_as_microsofts_client_passenger_sends_the_same()
    {
        await using StandInTfvc company = MicrosoftExchanges.CompanyServer(MicrosoftExchanges.Work);
        await using StandInTfvc hosted = MicrosoftExchanges.HostedServer();
        using TfvcConnection toCompany = Connection(company);
        using TfvcConnection toHosted = Connection(hosted);
        using HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        Dictionary<bool, TfvcServer> servers = [];
        Dictionary<bool, int> gone = new() { [true] = 0, [false] = 0 };
        HashSet<(string? Operation, string Name)> differing = [];
        List<string> faults = [];
        int same = 0;
        foreach (MicrosoftExchange kept in MicrosoftExchanges.Kept)
        {
            StandInTfvc server = kept.IsHosted ? hosted : company;
            int at = gone[kept.IsHosted]++;
            if (Unasked.Contains(kept.Operation) || kept.Path.Contains(Destroyed, StringComparison.Ordinal))
            {
                using HttpRequestMessage request = MicrosoftExchanges.Request(kept, server);
                using HttpResponseMessage answer = await client.SendAsync(request, Cancel);
                continue;
            }
            // The parts of a large file are one call's, the first part's.
            if (server.Asked.Count == at)
            {
                try
                {
                    if (kept.Operation == "Connect")
                    {
                        servers[kept.IsHosted] = await TfvcServer.ConnectAsync(kept.IsHosted ? toHosted : toCompany, Cancel);
                    }
                    else
                    {
                        await AskAsync(servers[kept.IsHosted], kept);
                    }
                }
                catch (TfvcFailure refused) when (refused.Kind == TfvcFailureKind.Fault && !kept.WasTaken)
                {
                }
            }
            Assert.True(server.Asked.Count > at, $"Passenger sent nothing for {kept.Operation}, where Microsoft's client {kept.Call}");
            string was = Said(kept, differing);
            string now = Said(MicrosoftExchanges.Of(server, server.Asked[at], MicrosoftExchanges.Work, kept.Call, kept.By), differing);
            if (was == now)
            {
                same++;
            }
            else
            {
                faults.Add($"{kept.Operation}, where Microsoft's client {kept.Call}:\n{MicrosoftClientTests.Difference(was, now)}");
            }
        }
        Assert.True(faults.Count == 0, $"{faults.Count} requests say something else than Microsoft's client's, {same} the same:\n{string.Join("\n", faults)}");
        Assert.True(same > 50, $"Only {same} requests were compared, so little is held to Microsoft's client");
        Assert.True(differing.SetEquals(Differences), $"A difference is named that is none: {string.Join(", ", Differences.Except(differing))}");
    }

    private static TfvcConnection Connection(StandInTfvc server) =>
        new(server.Collection, TfvcCredentials.Token("not-a-real-token", DateTimeOffset.UnixEpoch), new TfvcSignIns(null), () => true, overHttp: false);

    /// <summary>Has Passenger ask what a kept request asks, by what that one says.</summary>
    private static async Task AskAsync(TfvcServer server, MicrosoftExchange kept)
    {
        if (kept.Operation == "Download")
        {
            await server.DownloadAsync(kept.Path.Split('?', 2)[1], Stream.Null, hash: null, Cancel);
            return;
        }
        if (kept.Operation == "Upload")
        {
            Dictionary<string, string> fields = Fields(kept.Form!);
            using MemoryStream content = new(MicrosoftExchanges.Written[fields["item"]["$/Passenger/".Length..]]);
            await server.UploadAsync(new WorkspaceName(fields["wsname"], fields["wsowner"]), fields["item"], content, Md5.Of(Convert.FromBase64String(fields["hash"])), Cancel);
            return;
        }
        XElement asked = Asked(kept.Sent!);
        ItemSpec[] items = [.. Rows(asked, "items").Select(Item)];
        ItemQuery query = new(items)
        {
            Deleted = Name(asked, "deletedState", DeletedState.NonDeleted),
            Type = Name(asked, "itemType", ItemType.Any),
            Downloads = Text(asked, "generateDownloadUrls") == "true",
        };
        WorkspaceName? named = Text(asked, "workspaceName") is { } name ? new WorkspaceName(name, Text(asked, "ownerName") ?? Text(asked, "workspaceOwner")!) : null;
        switch (kept.Operation)
        {
            case "GetServerSettings":
                await server.SettingsAsync(Cancel);
                break;
            case "QueryWorkspaces":
                await server.WorkspacesAsync(Text(asked, "ownerName"), Text(asked, "computer"), Cancel);
                break;
            case "QueryWorkspace":
                await server.WorkspaceAsync(named!, Cancel);
                break;
            case "QueryItems":
                await server.ItemsAsync(named, query, Version(Part(asked, "version"))!, (_, _) => ValueTask.CompletedTask, Cancel);
                break;
            case "QueryItemsExtended":
                await server.ItemStatesAsync(named!, query, (_, _) => ValueTask.CompletedTask, Cancel);
                break;
            case "QueryWorkspaceItems":
                await server.WorkspaceItemsAsync(named!, query, (_, _) => ValueTask.CompletedTask, Cancel);
                break;
            case "QueryChangesetExtended":
                await server.ChangesetAsync(Number(asked, "changesetId"), Text(asked, "includeChanges") == "true", query.Downloads, Cancel);
                break;
            case "QueryChangesForChangeset":
                await server.ChangesAsync(Number(asked, "changesetId"), query.Downloads, Number(asked, "pageSize"), Part(asked, "lastItem") is { } last ? Item(last) : null, Cancel);
                break;
            case "QueryHistory":
                HistoryQuery history = new(Item(Part(asked, "itemSpec")!))
                {
                    Version = Version(Part(asked, "versionItem"))!,
                    User = Text(asked, "user"),
                    From = Version(Part(asked, "versionFrom")),
                    To = Version(Part(asked, "versionTo")),
                    Most = Number(asked, "maxCount"),
                    Changes = Text(asked, "includeFiles") == "true",
                    ByPath = Text(asked, "slotMode") == "true",
                    OldestFirst = Text(asked, "sortAscending") == "true",
                };
                await server.HistoryAsync(named, history, Cancel);
                break;
            case "QueryConflicts":
                await server.ConflictsAsync(named!, Part(asked, "items") is null ? null : items, Cancel);
                break;
            case "QueryPendingSets":
                WorkspaceName? held = Text(asked, "queryWorkspaceName") is { } holding ? new WorkspaceName(holding, Text(asked, "ownerName")!) : null;
                await server.PendingAsync(null, held, [.. Rows(asked, "itemSpecs").Select(Item)], query.Downloads, (_, _) => ValueTask.CompletedTask, Cancel);
                break;
            case "Get":
                GetRequest[] requests = [.. Rows(asked, "requests").Select(request => new GetRequest(Part(request, "ItemSpec") is { } item ? Item(item) : null, Version(Part(request, "VersionSpec"))!))];
                await server.GetAsync(named!, requests, (GetOptions)Number(asked, "options"), (_, _) => ValueTask.CompletedTask, Cancel);
                break;
            case "UpdateLocalVersion":
                LocalVersionUpdate[] updates = [.. Rows(asked, "updates").Select(update => new LocalVersionUpdate(Said(update, "sitem")!, Count(Said(update, "itemid")!),
                    Said(update, "tlocal") is { } local ? LocalPaths.FromServer(local) : null, Count(Said(update, "lver")!)))];
                await server.HaveAsync(named!, updates, Cancel);
                break;
            case "PendChanges":
                await server.PendAsync(named!, [.. Rows(asked, "changes").Select(Change)], (PendChangesOptions)Number(asked, "pendChangesOptions"), _ => ValueTask.CompletedTask, Cancel);
                break;
            case "UndoPendingChanges":
                await server.UndoAsync(named!, items, _ => ValueTask.CompletedTask, Cancel);
                break;
            case "CheckIn":
                await server.CheckInAsync(named!, [.. Rows(asked, "serverItems").Select(item => item.Value)], Checkin(asked), Cancel);
                break;
            default:
                Assert.Fail($"Microsoft's client asks {kept.Operation}, which Passenger isn't asked here");
                break;
        }
    }

    private static CheckinInfo Checkin(XElement asked)
    {
        XElement info = Part(asked, "info")!;
        (string, IReadOnlyList<(string, string)>)? passed = Part(info, "PolicyOverride") is { } over
            ? (Text(over, "Comment")!, [.. Rows(over, "PolicyFailures").Select(failure => (Text(failure, "PolicyName")!, Text(failure, "Message")!))])
            : null;
        Assert.Empty(Rows(Part(asked, "checkinNotificationInfo")!, "WorkItemInfo"));
        return new CheckinInfo(Said(info, "owner")!, Text(info, "Comment")!)
        {
            Notes = Part(info, "CheckinNote") is { } note ? [.. Rows(note, "Values").Select(value => (Said(value, "name")!, Said(value, "val")!))] : [],
            PolicyOverride = passed,
            Flags = (CheckinFlags)Number(asked, "checkinOptions"),
        };
    }

    private static ChangeRequest Change(XElement change) => new(Enum.Parse<RequestType>(Said(change, "req")!), Item(Part(change, "item")!))
    {
        DeletionId = Count(Said(change, "did")!),
        Encoding = Count(Said(change, "enc")!),
        Type = Enum.Parse<ItemType>(Said(change, "type")!),
        Lock = Enum.Parse<LockLevel>(Said(change, "lock")!),
        Target = Said(change, "target") is { } target ? LocalPaths.FromServer(target) : null,
        TargetType = Enum.Parse<ItemType>(Said(change, "targettype")!),
        Version = Version(Part(change, "vspec")),
    };

    private static ItemSpec Item(XElement item) =>
        new(LocalPaths.FromServer(Said(item, "item")!), Enum.Parse<RecursionType>(Said(item, "recurse")!), Count(Said(item, "did")!));

    private static VersionSpec? Version(XElement? version) => version?.Attributes().Single(attribute => attribute.Name.LocalName == "type").Value switch
    {
        null => null,
        "LatestVersionSpec" => VersionSpec.Newest,
        "ChangesetVersionSpec" => new VersionSpec.Changeset(Count(Said(version, "cs")!)),
        string other => throw new InvalidOperationException($"A version of a kind this doesn't read: {other}"),
    };

    /// <summary>What a request says, a line a part, in the order it says it: an element's attributes by name, as their order
    /// says nothing. The differences named are left out, and those met noted.</summary>
    private static string Said(MicrosoftExchange exchange, HashSet<(string? Operation, string Name)> differing)
    {
        StringBuilder said = new();
        said.Append(CultureInfo.InvariantCulture, $"{exchange.Service} {exchange.Operation} {exchange.Method} {exchange.Path}\n");
        if (exchange.Headers.TryGetValue("Content-Type", out string? type))
        {
            said.Append(CultureInfo.InvariantCulture, $"Content-Type: {type}\n");
        }
        if (exchange.Sent is { } sent)
        {
            Add(Asked(sent), string.Empty);
        }
        return said.Append(exchange.Form).Append(exchange.File).ToString();

        void Add(XElement element, string indent)
        {
            if (Differs(element.Name.LocalName))
            {
                return;
            }
            IEnumerable<string> attributes = element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration && !Differs(attribute.Name.LocalName))
                .Select(attribute => $" {attribute.Name.LocalName}=\"{attribute.Value}\"").Order(StringComparer.Ordinal);
            said.Append(CultureInfo.InvariantCulture, $"{indent}{element.Name.LocalName}{string.Concat(attributes)}{(element.HasElements ? string.Empty : ": " + element.Value)}\n");
            foreach (XElement part in element.Elements())
            {
                Add(part, indent + "  ");
            }
        }

        bool Differs(string name)
        {
            (string?, string)[] named = [.. Differences.Where(difference => difference.Name == name && (difference.Operation is null || difference.Operation == exchange.Operation))];
            differing.UnionWith(named);
            return named.Length > 0;
        }
    }

    /// <summary>A form's fields but its file, by name.</summary>
    private static Dictionary<string, string> Fields(string form) => form.Split("--stand-in-boundary").Where(part => part.Contains("; name=", StringComparison.Ordinal) && !part.Contains("filename=", StringComparison.Ordinal))
        .ToDictionary(part => part.Split("name=\"", 2)[1].Split('"')[0], part => part.Split("\n\n", 2)[1].Trim('\n'), StringComparer.Ordinal);

    private static XElement Asked(string soap) => XDocument.Parse(soap, LoadOptions.PreserveWhitespace).Root!.Elements().Single(part => part.Name.LocalName == "Body").Elements().Single();

    private static XElement? Part(XElement holder, string name) => holder.Elements().SingleOrDefault(part => part.Name.LocalName == name);

    private static IEnumerable<XElement> Rows(XElement holder, string name) => Part(holder, name)?.Elements() ?? [];

    private static string? Text(XElement holder, string name) => Part(holder, name)?.Value;

    private static string? Said(XElement holder, string attribute) => holder.Attribute(attribute)?.Value;

    private static int Number(XElement holder, string name) => Count(Text(holder, name)!);

    private static int Count(string number) => int.Parse(number, CultureInfo.InvariantCulture);

    private static T Name<T>(XElement holder, string name, T otherwise)
        where T : struct, Enum => Text(holder, name) is { } said ? Enum.Parse<T>(said) : otherwise;
}

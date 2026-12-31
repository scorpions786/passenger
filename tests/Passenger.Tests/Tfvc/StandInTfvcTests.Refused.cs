using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Passenger.Tests.Tfvc;

/// <summary>What the stand-in lets no client get away with: a request a server or TEE's own form would not have, and one
/// whose answer TEE doesn't tell, which is kept as not modelled. Taken in silence, each would hide a client's fault.</summary>
public sealed partial class StandInTfvcTests
{
    private const string Soap12 = "http://www.w3.org/2003/05/soap-envelope", Soap12Type = "application/soap+xml; charset=utf-8", Settings = "<GetServerSettings/>";

    /// <summary>A whole request that differs from TEE's in one thing alone.</summary>
    [Fact]
    public Task A_request_in_another_form_fails_the_test() => Cases.EachAsync(
        new (string Name, string Method, string Version, string Type, string Body, string? Action)[]
        {
            ("SOAP 1.1", "POST", "v4.0", "text/xml; charset=utf-8", Envelope("http://schemas.xmlsoap.org/soap/envelope/", Settings), "\"x\""),
            ("SOAP 1.1's envelope alone", "POST", "v4.0", Soap12Type, Envelope("http://schemas.xmlsoap.org/soap/envelope/", Settings), null),
            ("SOAP 1.1's type alone", "POST", "v4.0", "text/xml; charset=utf-8", Envelope(Soap12, Settings), null),
            ("a SOAPAction header", "POST", "v4.0", Soap12Type, Envelope(Soap12, Settings), "\"x\""),
            ("a type without its charset", "POST", "v4.0", "application/soap+xml", Envelope(Soap12, Settings), null),
            ("another namespace", "POST", "v4.0", Soap12Type, Envelope(Soap12, Settings, "http://microsoft.com/webservices/"), null),
            ("no namespace", "POST", "v4.0", Soap12Type, Envelope(Soap12, Settings, string.Empty), null),
            ("an operation of a newer service", "POST", "v1.0", Soap12Type, Envelope(Soap12, Settings), null),
            ("a newer service's elements", "POST", "v4.0", Soap12Type, Envelope(Soap12, $"<UpdateLocalVersion>{InMine}<updates/>{LongestPath}</UpdateLocalVersion>"), null),
            ("an older service's elements", "POST", "v5.0", Soap12Type, Envelope(Soap12, $"<UpdateLocalVersion>{InMine}<updates/></UpdateLocalVersion>"), null),
            ("two operations", "POST", "v4.0", Soap12Type, Envelope(Soap12, Settings + Settings), null),
            ("no operation", "POST", "v4.0", Soap12Type, Envelope(Soap12, string.Empty), null),
            ("no XML", "POST", "v4.0", Soap12Type, "none", null),
            ("another method", "PUT", "v4.0", Soap12Type, Envelope(Soap12, Settings), null),
            ("a query", "POST", "v4.0?op=GetServerSettings", Soap12Type, Envelope(Soap12, Settings), null),
        },
        row => RefusedAsync(isMalformed: true, async (server, client) =>
        {
            string[] address = row.Version.Split('?');
            using HttpRequestMessage request = new(new HttpMethod(row.Method), $"{server.Collection}/VersionControl/{address[0]}/Repository.asmx{(address.Length == 2 ? "?" + address[1] : "")}")
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(row.Body)),
            };
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(row.Type);
            if (row.Action is { } action)
            {
                request.Headers.TryAddWithoutValidation("SOAPAction", action);
            }
            return await client.StatusAsync(request);
        }),
        row => row.Name);

    /// <summary>An upload that differs from TEE's form in one thing alone.</summary>
    [Fact]
    public Task An_upload_in_another_form_fails_the_test() => Cases.EachAsync(
        new (string Name, Func<string, string>[] Forms)[]
        {
            ("a field left out", [form => Without(form, "hash")]),
            ("fields out of their order", [form => Without(form, "item").Replace("--edge--", $"{Field("item", "$/A/one.cs")}--edge--", StringComparison.Ordinal)]),
            ("a field no server knows", [form => Field("more", "1") + form]),
            ("a field sent twice", [form => Field("item", "$/A/one.cs") + form]),
            ("a file by its own name", [form => form.Replace("filename=\"item\"", "filename=\"one.cs\"", StringComparison.Ordinal)]),
            ("a file sent as text", [form => form.Replace("application/octet-stream", "text/plain", StringComparison.Ordinal)]),
            ("a file said to be packed that isn't", [form => form.Replace("application/octet-stream", "application/gzip", StringComparison.Ordinal)]),
            ("a file in Base64", [form => form.Replace("Content-Transfer-Encoding: binary", "Content-Transfer-Encoding: base64", StringComparison.Ordinal)]),
            ("a part with a header of its own", [form => form.Replace("Content-Transfer-Encoding: binary", "Content-Range: bytes 0-3/4", StringComparison.Ordinal)]),
            ("a part with a header twice", [form => form.Replace("Content-Transfer-Encoding: binary", "Content-Type: application/octet-stream", StringComparison.Ordinal)]),
            ("a range not ended by a line's end", [form => form.Replace("bytes=0-3/4\r\n", "bytes=0-3/4", StringComparison.Ordinal)]),
            ("a range that ends one byte too late", [form => form.Replace("bytes=0-3/4", "bytes=0-4/5", StringComparison.Ordinal)]),
            ("a range past the bytes that came", [form => form.Replace("bytes=0-3/4", "bytes=2-5/6", StringComparison.Ordinal)]),
            ("another length", [form => form.Replace("\r\n\r\n4\r\n", "\r\n\r\n5\r\n", StringComparison.Ordinal)]),
            ("a length that is no number", [form => form.Replace("\r\n\r\n4\r\n", "\r\n\r\nfour\r\n", StringComparison.Ordinal)]),
            ("another hash", [form => form.Replace(HashOf("mine"), HashOf("other"), StringComparison.Ordinal)]),
            ("a hash in hexadecimal", [form => form.Replace(HashOf("mine"), Convert.ToHexString(MD5.HashData("mine"u8)), StringComparison.Ordinal)]),
            ("a form that ends in its last boundary", [form => form[..^4]]),
            ("a form that ends one byte into a line", [form => form[..^3]]),
            ("a form without an end", [form => form.Replace("--edge--", string.Empty, StringComparison.Ordinal)]),
            ("a second range of a file grown since", [form => InRanges(form, "0-1/4", "mi"), form => InRanges(form, "2-3/5", "ne")]),
            ("a second range with another hash", [form => InRanges(form, "0-1/4", "mi"), form => InRanges(form, "2-3/4", "ne").Replace(HashOf("mine"), HashOf("other"), StringComparison.Ordinal)]),
            ("a second range of another type", [form => InRanges(form, "0-1/4", "mi"), form => InRanges(form, "2-3/4", "ne").Replace("application/octet-stream", "application/gzip", StringComparison.Ordinal)]),
        },
        row => RefusedAsync(isMalformed: true, async (server, client) =>
        {
            server.Workspaces.Single().Pend(StandInChange.Put("$/A/one.cs", "before"));
            int status = 0;
            foreach (Func<string, string> change in row.Forms)
            {
                Assert.True(status is 0 or 200, $"The first part of {row.Name} was answered with {status}");
                status = await client.UploadFormAsync(change(Form("mine")));
            }
            Assert.Equal("before"u8, server.Workspaces.Single().Pending.Single().Uploaded!);
            return status;
        }),
        row => row.Name);

    /// <summary>A download whose address is not the one the server gave, which TEE keeps untouched.</summary>
    [Fact]
    public Task A_download_from_another_address_fails_the_test() => Cases.EachAsync(
        new (string Name, string Method, Func<string, string> Address)[]
        {
            ("sent as a form", "POST", address => address),
            ("no address", "GET", _ => string.Empty),
            ("no file", "GET", address => address.Replace("fid=", "file=", StringComparison.Ordinal)),
            ("a file by no number", "GET", address => address.Replace("fid=", "fid=x", StringComparison.Ordinal)),
            ("another file", "GET", address => address.Replace("fid=", "fid=1", StringComparison.Ordinal)),
            ("escaped once more", "GET", address => address.Replace("%", "%25", StringComparison.Ordinal)),
            ("escaped no more", "GET", Uri.UnescapeDataString),
            ("no signature", "GET", address => string.Join('&', address.Split('&').Where(part => !part.StartsWith("s=", StringComparison.Ordinal)))),
            ("no time", "GET", address => string.Join('&', address.Split('&').Where(part => !part.StartsWith("ts=", StringComparison.Ordinal)))),
            ("no collection", "GET", address => address[..address.LastIndexOf('&')]),
            ("a part twice", "GET", address => $"{address}&{address.Split('&')[0]}"),
            ("a part of its own", "GET", address => $"{address}&more=1"),
        },
        row => RefusedAsync(isMalformed: true, async (server, client) =>
        {
            // A signature with a plus: unescaped, a server reads that as a space.
            server.Commit("many", [.. Enumerable.Range(0, 16).Select(at => StandInChange.Put($"$/A/many/{at}.cs", $"{at}"))]);
            string address = (await client.ItemsAsync("$/A/many", "Full")).Select(item => At(item, "durl")).First(address => address?.Contains("%2B", StringComparison.Ordinal) == true)!;
            using HttpRequestMessage request = new(new HttpMethod(row.Method), $"{server.Collection}/VersionControl/v1.0/item.ashx?{row.Address(address)}");
            int status = await client.StatusAsync(request);
            Assert.Empty(server.Downloads);
            return status;
        }),
        row => row.Name);

    /// <summary>What a server would answer to is not known from TEE, or not had here, and must not pass for an answer.</summary>
    [Fact]
    public Task What_is_not_known_is_never_answered_as_if_it_were() => Cases.EachAsync(
        new (string Name, Action<StandInTfvc, StandInWorkspace> Before, string Request)[]
        {
            ("everything again with a deletion pending", (_, mine) => mine.Pend(StandInChange.Delete("$/A/one.cs")), GetWith(2)),
            ("a date that says no zone", (_, _) => { }, GetWith(0).Replace("\"LatestVersionSpec\"", "\"DateVersionSpec\" date=\"2020-01-01T02:00:00\"", StringComparison.Ordinal)),
            ("a check-in of a lock alone", (_, mine) => mine.Lock("$/A/one.cs", "CheckOut"), CheckInOf("$/A/one.cs")),
            ("a rename of a folder that a mapping is in", (_, mine) => mine.Folders = [.. mine.Folders, new StandInFolder("$/A/src/in", null)], Pend("Rename", "$/A/src", "target=\"$/A/lib\"")),
            ("everything again with an add moved by a changed mapping", (_, mine) => { mine.Pend(StandInChange.Put("$/A/new.cs", "new")); mine.Folders = [new StandInFolder("$/A", $@"{Work}\elsewhere")]; }, GetWith(0)),
            ("a rename into a file", (_, _) => { }, Pend("Rename", "$/A/src/in.cs", "target=\"$/A/one.cs/in.cs\"")),
            ("a rename right under the root, of a kind not said", (_, _) => { }, Pend("Rename", "$/A/one.cs", "target=\"$/one.cs\"")),
            ("a rename of many by a wildcard", (_, _) => { }, Pend("Rename", "$/A/*.cs", "target=\"$/A/src\"")),
            ("a rename with recursion", (_, _) => { }, Pend("Rename", "$/A/src", "target=\"$/A/lib\"", "Full")),
            ("a rename back in a folder still renamed", (_, mine) => mine.Pend(StandInChange.Rename("$/A/src", "$/A/lib"), StandInChange.Rename("$/A/lib/in.cs", "$/A/lib/out.cs")),
                Pend("Rename", "$/A/lib/out.cs", "target=\"$/A/src/in.cs\"")),
            ("an undo in a folder still pending its deletion", (_, mine) => { mine.Lock("$/A/src/in.cs", "CheckOut"); mine.Pend(StandInChange.Delete("$/A/src")); },
                $"<UndoPendingChanges>{InMine}<items><ItemSpec item=\"$/A/src/in.cs\"/></items>{LongestPath}</UndoPendingChanges>"),
            ("a pending change moved by a changed mapping", (_, mine) => { mine.Pend(StandInChange.Put("$/A/one.cs", "more")); mine.Folders = [new StandInFolder("$/A", $@"{Work}\elsewhere")]; }, GetWith(0)),
        },
        row => RefusedAsync(isMalformed: false, async (server, client) =>
        {
            row.Before(server, server.Workspaces.Single());
            return (await client.AskAsync(Repository5, row.Request)).Status;
        }),
        row => row.Name);

    /// <summary>What a test plans and no request ever meets is a test that checked something else than it says.</summary>
    [Fact]
    public Task What_was_planned_and_never_met_fails_the_test() => Cases.EachAsync(
        new (string Name, Action<StandInTfvc> Plan)[]
        {
            ("an answer", server => server.AnswerOnce("Get", 503)),
            ("a fault", server => server.FaultOnce("Get", "SomeException", "no")),
            ("a dropped connection", server => server.Drop("Get", StandInDrop.Before)),
            ("a held answer", server => server.Hold("Get").Dispose()),
            ("headers", server => server.AddHeaders("Get", ("Retry-After", "5"))),
            ("a refusal", server => server.Refuse(new StandInFailure("PendChanges", "$/A/one.cs", "SomeException", "no"))),
            ("something not modelled", server => server.Expect("Get")),
        },
        async row =>
        {
            StandInTfvc server = new();
            row.Plan(server);
            using Client client = new(server);
            Assert.Equal(200, (await client.AskAsync(Repository4, Settings)).Status);
            await Assert.ThrowsAsync<Xunit.Sdk.FailException>(async () => await server.DisposeAsync());
        },
        row => row.Name);

    /// <summary>Asks a server with files and a workspace that holds them, and checks that it refused, kept why, and fails the
    /// test for it.</summary>
    private static async Task RefusedAsync(bool isMalformed, Func<StandInTfvc, Client, Task<int>> ask)
    {
        StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/A/one.cs", "one"), StandInChange.Put("$/A/src/in.cs", "in"));
        Mine(server).Get();
        using Client client = new(server);
        int status = await ask(server, client);
        Assert.True(status == 500, $"It was answered with {status}, as if a server took it");
        Assert.True((isMalformed ? server.Malformed : server.NotModelled).Count > 0, $"It was kept as neither malformed nor not modelled as it should be: {string.Join("; ", server.Malformed.Concat(server.NotModelled))}");
        await Assert.ThrowsAsync<Xunit.Sdk.FailException>(async () => await server.DisposeAsync());
    }

    private static string Envelope(string soap, string body, string? space = null) =>
        $"<soap:Envelope xmlns:soap=\"{soap}\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><soap:Body xmlns=\"{space ?? Types.NamespaceName}\">{body}</soap:Body></soap:Envelope>";

    private static string GetWith(int options) =>
        $"<Get>{InMine}<requests><GetRequest><VersionSpec xsi:type=\"LatestVersionSpec\"/></GetRequest></requests><maxResults>0</maxResults><options>{options}</options>{LongestPath}</Get>";

    private static string CheckInOf(string item) =>
        $"<CheckIn>{InMine}<serverItems><string>{item}</string></serverItems><info cset=\"-1\"/><checkinOptions>0</checkinOptions><deferCheckIn>false</deferCheckIn><checkInTicket>0</checkInTicket>{LongestPath}</CheckIn>";

    private static string Pend(string kind, string item, string more, string recursion = "None") =>
        $"<PendChanges>{InMine}<changes>{Change(kind, item, more, recursion)}</changes><pendChangesOptions>0</pendChangesOptions><supportedFeatures>1919</supportedFeatures>{LongestPath}</PendChanges>";

    /// <summary>The form TEE uploads a file whole by, its bytes one a letter.</summary>
    private static string Form(string text) => Field("item", "$/A/one.cs") + Field("wsname", "Mine") + Field("wsowner", ".") + Field("filelength", $"{text.Length}") + Field("hash", HashOf(text))
        + Field("range", $"bytes=0-{text.Length - 1}/{text.Length}\r\n")
        + $"--edge\r\nContent-Disposition: form-data; name=\"content\"; filename=\"item\"\r\nContent-Type: application/octet-stream\r\nContent-Transfer-Encoding: binary\r\n\r\n{text}\r\n--edge--\r\n";

    private static string Field(string name, string text) =>
        $"--edge\r\nContent-Disposition: form-data; name=\"{name}\"\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\n\r\n{text}\r\n";

    private static string Without(string form, string field)
    {
        int at = form.IndexOf($"--edge\r\nContent-Disposition: form-data; name=\"{field}\"", StringComparison.Ordinal);
        return form.Remove(at, form.IndexOf("--edge", at + 1, StringComparison.Ordinal) - at);
    }

    private static string InRanges(string form, string range, string part) => form.Replace("bytes=0-3/4", $"bytes={range}", StringComparison.Ordinal).Replace("\r\n\r\nmine\r\n", $"\r\n\r\n{part}\r\n", StringComparison.Ordinal);

    private static string HashOf(string text) => Convert.ToBase64String(MD5.HashData(Encoding.ASCII.GetBytes(text)));
}

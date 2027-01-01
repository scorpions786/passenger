using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>A TFVC server (Azure DevOps Server, or Services when hosted) on a loopback port of its own, for tests of the
/// client: changesets, workspaces, pending changes and conflicts kept as a server keeps them, its behaviour read from
/// Microsoft's Team Explorer Everywhere (TEE, MIT) alone and never from Passenger's client, so that one misreading can't
/// hide in both. Every request, and every answer it gives, is held to <see cref="TfvcTable"/>. What TEE doesn't settle is
/// not invented: it answers a fault and is kept as not modelled. Disposed, it fails the test for a request or an answer
/// that was not as the table has it, for anything not modelled that the test didn't say it expects
/// (<see cref="Expect"/>), and for what the test planned or expected that never came.</summary>
public sealed partial class StandInTfvc : IAsyncDisposable
{
    private const string SoapType = "application/soap+xml; charset=utf-8";
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";

    private readonly Lock gate = new();
    private readonly StandInTfvcOptions options;
    private readonly StandInHttp http;
    private readonly TfvcTable table = TfvcTable.Shared;
    private readonly Dictionary<string, string> services;
    private readonly List<StandInAsked> asked = [];
    private readonly List<string> malformed = [];
    private readonly List<string> notModelled = [];
    private readonly List<string> expected = [];

    public StandInTfvc(StandInTfvcOptions? options = null)
    {
        this.options = options ?? new StandInTfvcOptions();
        signIn = this.options.SignIn;
        Refusal = this.options.Refusal;
        services = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [$"{CollectionPath}{LocationPath}"] = Location };
        foreach (ServiceDefinition definition in Offered())
        {
            if (definition.Service is { } service)
            {
                services[AddressOf(definition)] = service;
            }
        }
        items[nextItem] = new StandInItem(nextItem, isFolder: true);
        Write(items[nextItem], new StandInRevision(1, StandInPaths.Root, FolderEncoding) { Types = Added });
        Close(new StandInChangeset(1, ServerAccount, ServerAccount, Moment(1), null, []));
        http = new StandInHttp(AnswerAsync, keepAlive: true);
    }

    /// <summary>The address a client is given: a collection's, or an organization's when hosted.</summary>
    public Uri Collection => new($"{http.Root}{CollectionPath}");

    public Guid InstanceId => options.InstanceId;

    /// <summary>The connections clients have made to it.</summary>
    public int Connections => http.Connections;

    /// <summary>Every request in order, those refused and those that only sign in too.</summary>
    public IReadOnlyList<StandInAsked> Asked => Kept(asked);

    /// <summary>What was asked, or answered, not as the table has it.</summary>
    public IReadOnlyList<string> Malformed => Kept(malformed);

    /// <summary>What was asked that TEE doesn't settle, or the stand-in doesn't have.</summary>
    public IReadOnlyList<string> NotModelled => Kept(notModelled);

    private string CollectionPath => options.Hosted ? $"/{options.Organization}" : "/tfs/DefaultCollection";

    /// <summary>The requests since there were so many of them, in order: what was asked during what a test did in between.</summary>
    public IReadOnlyList<StandInAsked> AskedSince(int count) => [.. Asked.Skip(count)];

    /// <summary>The requests of one operation, in order.</summary>
    public IReadOnlyList<StandInAsked> AskedOf(string operation) => [.. Asked.Where(request => request.Operation == operation)];

    /// <summary>Says that the test means to ask for something not modelled, by the start of what is kept for it.</summary>
    public void Expect(string what)
    {
        lock (gate)
        {
            expected.Add(what);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await http.DisposeAsync();
        List<string> wrong;
        lock (gate)
        {
            wrong = [.. malformed.Select(problem => $"malformed: {problem}"),
                .. notModelled.Where(what => !expected.Exists(start => what.StartsWith(start, StringComparison.Ordinal))).Select(what => $"not modelled: {what}"), .. Unmet()];
        }
        if (http.Open > 0)
        {
            wrong.Add($"{http.Open} answers still under way, which nothing ended");
        }
        if (wrong.Count > 0)
        {
            Assert.Fail($"The TFVC stand-in was asked what a server would refuse, or what it doesn't model, or not what was planned, so the client is wrong or the test goes past what is known."
                + $" Disposed as a test fails, it hides that failure behind this one:\n{string.Join("\n", wrong)}");
        }
    }

    private IReadOnlyList<T> Kept<T>(List<T> list)
    {
        lock (gate)
        {
            return [.. list];
        }
    }

    private async Task AnswerAsync(StandInHttp.Exchange exchange)
    {
        string path = exchange.Path.Split('?')[0];
        string? service = services.GetValueOrDefault(path);
        XDocument? envelope = service is null || service is Download or Upload ? null : Read(exchange.Body);
        XElement? body = envelope?.Root?.Element(Soap + "Body");
        XElement? request = body?.Elements().FirstOrDefault();
        string operation = service is Download or Upload ? service : request?.Name.LocalName ?? string.Empty;
        StandInAsked entry = new(service ?? string.Empty, operation, request, exchange.Method, exchange.Path, exchange.Headers,
            exchange.Header("Authorization"), exchange.Connection) { Body = exchange.Body };
        lock (gate)
        {
            asked.Add(entry);
        }
        if (Away)
        {
            exchange.Stream.Close();
            return;
        }
        Reply? refusal = Unsigned(exchange);
        Planned? planned = refusal is { IsLogOn: false } ? null : TakePlanned(refusal is null ? operation : RefusedSignIn);
        if (refusal is null && planned is { Drops: StandInDrop.Before } or { Instead: not null })
        {
            // Not done, it is still a request a server would have to take.
            Look(exchange, service, envelope, request);
        }
        if (planned is { Drops: StandInDrop.Before })
        {
            exchange.Stream.Close();
            return;
        }
        Reply reply = refusal ?? planned?.Instead ?? Do(exchange, entry, service, envelope, request);
        if (planned?.Until is { } until)
        {
            planned.Reached.TrySetResult();
            await until.WaitAsync(exchange.Ending);
        }
        if (planned is { Drops: StandInDrop.After })
        {
            exchange.Stream.Close();
            return;
        }
        if (planned is { Drops: StandInDrop.Partway })
        {
            await exchange.Stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply.Status} Said\r\nContent-Type: {reply.Type}\r\nContent-Length: {reply.Body.Length}\r\n{reply.Headers}\r\n"));
            await exchange.Stream.WriteAsync(reply.Body.AsMemory(0, reply.Body.Length / 2));
            exchange.Stream.Close();
            return;
        }
        await SendAsync(exchange, entry, planned?.Headers is { } more ? reply with { Headers = reply.Headers + more } : reply);
    }

    private static XDocument? Read(byte[] body)
    {
        try
        {
            using MemoryStream stream = new(body);
            return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            // No XML: told as malformed where the request is taken, which a leg of a sign-in may not be.
            return null;
        }
    }

    /// <summary>What a request signed in for comes to.</summary>
    private Reply Do(StandInHttp.Exchange exchange, StandInAsked entry, string? service, XDocument? envelope, XElement? request)
    {
        lock (gate)
        {
            try
            {
                if (service is null)
                {
                    // A level the server doesn't have is the test's own doing, and no address of this server at all is not.
                    return Withheld(exchange.Path) ? new Reply(404, null, []) : throw new NotModelledException($"the address {exchange.Line}");
                }
                if (service == Download)
                {
                    return Downloaded(exchange);
                }
                if (service == Upload)
                {
                    return Uploaded(exchange);
                }
                IReadOnlyList<string> problems = Checked(exchange, service, envelope, request);
                if (problems.Count > 0 || request is null)
                {
                    return Fault("MalformedRequestException", string.Join("; ", problems));
                }
                XElement answer = Perform(service, entry.Operation, request);
                malformed.AddRange(table.Problems(service, entry.Operation, answer, answer: true).Select(problem => $"the stand-in's own answer: {problem}"));
                return Enveloped(200, answer, exchange);
            }
            catch (NotModelledException not)
            {
                notModelled.Add(not.Message);
                return Fault("NotModelledException", not.Message);
            }
            catch (Exception wrong) when (wrong is MalformedException or FormatException or OverflowException or InvalidDataException)
            {
                malformed.Add($"{entry.Operation}: {wrong.Message}");
                return service is Download or Upload ? FileFault("ArgumentException", wrong.Message) : Fault("ArgumentException", wrong.Message);
            }
            catch (RefusedException refused)
            {
                return service is Download or Upload ? FileFault(refused.Name, refused.Message) : Fault(refused.Name, refused.Message, refused.Properties);
            }
            catch (Exception own)
            {
                // Out of here it would only drop the connection, as a test may plan it, and say nothing.
                malformed.Add($"the stand-in itself failed at {entry.Operation}: {own}");
                return Fault("StandInFailedException", own.Message);
            }
        }
    }

    /// <summary>Holds a request that isn't done to its form alone.</summary>
    private void Look(StandInHttp.Exchange exchange, string? service, XDocument? envelope, XElement? request)
    {
        lock (gate)
        {
            try
            {
                switch (service)
                {
                    case null:
                        break;
                    case Download:
                        FileAsked(exchange);
                        break;
                    case Upload:
                        FormOf(exchange);
                        break;
                    default:
                        Checked(exchange, service, envelope, request);
                        break;
                }
            }
            catch (Exception wrong) when (wrong is MalformedException or FormatException)
            {
                malformed.Add($"{service}: {wrong.Message}");
            }
        }
    }

    /// <summary>Holds a request to the table, and keeps what is wrong with it.</summary>
    private IReadOnlyList<string> Checked(StandInHttp.Exchange exchange, string service, XDocument? envelope, XElement? request)
    {
        IReadOnlyList<string> problems = Problems(exchange, service, envelope, request);
        lock (gate)
        {
            malformed.AddRange(problems.Select(problem => $"{service}: {problem}"));
        }
        return problems;
    }

    /// <summary>What is wrong with a request before its operation is looked at: its head, its envelope, its elements.</summary>
    private IReadOnlyList<string> Problems(StandInHttp.Exchange exchange, string service, XDocument? envelope, XElement? request)
    {
        List<string> problems = [];
        if (exchange.Method != "POST")
        {
            problems.Add($"asked by {exchange.Method}");
        }
        if (exchange.Path.Contains('?', StringComparison.Ordinal))
        {
            problems.Add($"asked with a query, {exchange.Path}");
        }
        if (exchange.Header("SOAPAction") is not null)
        {
            problems.Add("a SOAPAction header, which SOAP 1.2 has none of");
        }
        if (!string.Equals(exchange.Header("Content-Type")?.Replace(" ", string.Empty, StringComparison.Ordinal), "application/soap+xml;charset=utf-8", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"the content type \"{exchange.Header("Content-Type")}\"");
        }
        if (envelope?.Root is not { } root || root.Name != Soap + "Envelope")
        {
            problems.Add("no SOAP 1.2 envelope");
            return problems;
        }
        XElement[] parts = [.. root.Elements()];
        XElement? body = parts.LastOrDefault();
        if (body?.Name != Soap + "Body" || parts.Length > 2 || parts.Length == 2 && parts[0].Name != Soap + "Header")
        {
            problems.Add("an envelope that holds more than a header and a body");
        }
        if (request is null || request.ElementsAfterSelf().Any())
        {
            problems.Add("a body without one operation");
            return problems;
        }
        problems.AddRange(table.Problems(service, request.Name.LocalName, request, answer: false));
        return problems;
    }

    private XElement Perform(string service, string operation, XElement asked) => (service, operation) switch
    {
        (Location, "Connect") => Connect(asked),
        (Location, "QueryServices") => QueryServices(asked),
        ("Repository v1.0", "GetRepositoryProperties") => GetRepositoryProperties(),
        ("Repository v1.0", "QueryHistory") => QueryHistory(asked),
        ("Repository v1.0", "QueryConflicts") => QueryConflicts(asked),
        ("Repository v1.0", "QueryFileTypes") => QueryFileTypes(),
        ("Repository v4.0", "GetServerSettings") => GetServerSettings(),
        ("Repository v4.0", "QueryWorkspaces") => QueryWorkspaces(asked),
        ("Repository v4.0", "QueryWorkspace") => QueryWorkspace(asked),
        ("Repository v4.0", "QueryWorkspaceItems") => QueryWorkspaceItems(asked),
        ("Repository v4.0", "QueryItems") => QueryItems(asked),
        ("Repository v4.0", "QueryItemsExtended") => QueryItemsExtended(asked),
        ("Repository v4.0", "QueryChangesetExtended") => QueryChangesetExtended(asked),
        ("Repository v4.0", "QueryChangesForChangeset") => QueryChangesForChangeset(asked),
        ("Repository v5.0", "QueryPendingSets") => QueryPendingSets(asked),
        ("Repository v5.0", "PendChanges") => PendChanges(asked),
        ("Repository v5.0", "UndoPendingChanges") => UndoPendingChanges(asked),
        ("Repository v5.0", "Get") => Get(asked),
        ("Repository v5.0", "UpdateLocalVersion") => UpdateLocalVersion(asked),
        ("Repository v5.0", "CheckIn") => CheckIn(asked),
        _ => throw new NotModelledException($"{service} {operation}"),
    };

    private Reply Enveloped(int status, XElement content, StandInHttp.Exchange exchange)
    {
        byte[] body = Bytes(content);
        if (options.Gzip && exchange.Header("Accept-Encoding")?.Contains("gzip", StringComparison.OrdinalIgnoreCase) == true)
        {
            return new Reply(status, SoapType, Packed(body), "Content-Encoding: gzip\r\n");
        }
        return new Reply(status, SoapType, body);
    }

    /// <summary>An answer's bytes, a text's line ends as they are: XElement.ToString makes them the system's.</summary>
    private static byte[] Bytes(XElement content)
    {
        using MemoryStream bytes = new();
        using (XmlTextWriter writer = new(bytes, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            new XDocument(new XElement(Soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "soap", Soap.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "xsi", TfvcTable.Instance.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
                new XElement(Soap + "Body", content))).Save(writer);
        }
        return bytes.ToArray();
    }

    /// <summary>A fault as TEE reads one: SOAP 1.2, HTTP 500, the exception's name alone as the subcode, its message as the
    /// reason, its properties in the detail.</summary>
    private Reply Fault(string name, string message, params (string Name, object Value)[] properties)
    {
        XElement detail = new(options.CapitalDetail ? Soap + "Detail" : "detail", new XAttribute("ExceptionMessage", message), new XAttribute("BaseExceptionName", $"System.{name}"));
        if (properties.Length > 0)
        {
            detail.Add(new XElement("ExceptionProperties", properties.Select(property =>
                new XElement("property", new XAttribute("name", property.Name), PropertyValue(new XElement("value"), property.Value)))));
        }
        return new Reply(500, SoapType, Bytes(new XElement(Soap + "Fault",
            new XElement(Soap + "Code", new XElement(Soap + "Value", "soap:Receiver"), new XElement(Soap + "Subcode", new XElement(Soap + "Value", name))),
            new XElement(Soap + "Reason", new XElement(Soap + "Text", new XAttribute(XNamespace.Xml + "lang", "en"), message)),
            detail)));
    }

    /// <summary>A property's value with the kind it says it is, its prefix as TEE compares it, letter for letter.</summary>
    private static XElement PropertyValue(XElement holder, object value)
    {
        (string kind, object content) = value switch
        {
            string text => ("xsd:string", (object)text),
            bool flag => ("xsd:boolean", flag ? "true" : "false"),
            int number => ("xsd:int", number.ToString(CultureInfo.InvariantCulture)),
            IEnumerable<string> texts => ("ArrayOfAnyType", texts.Select(text => PropertyValue(new XElement("anyType"), text)).ToArray()),
            _ => throw new InvalidOperationException($"TEE reads no property of the kind {value.GetType().Name}"),
        };
        holder.Add(new XAttribute(TfvcTable.Instance + "type", kind), content);
        return holder;
    }

    /// <summary>An error of a download or an upload, which are no SOAP: the exception's name in a header, its message the body.</summary>
    private static Reply FileFault(string name, string message) =>
        new(500, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message), $"X-VersionControl-Exception: {name}\r\n");

    private async Task SendAsync(StandInHttp.Exchange exchange, StandInAsked entry, Reply reply)
    {
        entry.Status = reply.Status;
        entry.Answer = new StandInAnswer(reply.Type, reply.Body, reply.Headers);
        if (options.Chunked && reply.Type is not ("application/gzip" or "application/octet-stream"))
        {
            await exchange.ReplyInChunksAsync(reply.Status, reply.Type, reply.Body, 700, reply.Headers);
            return;
        }
        await exchange.ReplyAsync(reply.Status, reply.Type, reply.Body, reply.Headers);
    }

    internal static byte[] Packed(byte[] bytes)
    {
        using MemoryStream packed = new();
        using (GZipStream gzip = new(packed, CompressionLevel.Fastest))
        {
            gzip.Write(bytes);
        }
        return packed.ToArray();
    }

    internal static byte[] Unpacked(byte[] packed)
    {
        using MemoryStream bytes = new();
        using (GZipStream gzip = new(new MemoryStream(packed), CompressionMode.Decompress))
        {
            gzip.CopyTo(bytes);
        }
        return bytes.ToArray();
    }

    /// <summary>One answer, its extra header lines each ending in CRLF.</summary>
    private sealed record Reply(int Status, string? Type, byte[] Body, string Headers = "")
    {
        /// <summary>Whether it refuses a whole logon, not a request that came without one or a leg of one.</summary>
        public bool IsLogOn { get; init; }
    }

    /// <summary>A request refused as the server refuses it, by the name of its exception.</summary>
    private sealed class RefusedException(string name, string message, params (string Name, object Value)[] properties) : Exception(message)
    {
        public string Name => name;

        public (string Name, object Value)[] Properties => properties;
    }

    /// <summary>Something asked that TEE doesn't settle, or that this server doesn't have.</summary>
    private sealed class NotModelledException(string what) : Exception(what);

    /// <summary>A request whose values no client of TEE's kind sends, though the table has its elements.</summary>
    private sealed class MalformedException(string what) : Exception(what);
}

/// <summary>What a <see cref="StandInTfvc"/> is like.</summary>
public sealed record StandInTfvcOptions
{
    /// <summary>Whether it answers as the hosted service: an organization's address, its services' addresses whole. A
    /// company's own server has them relative to its web application, /tfs.</summary>
    public bool Hosted { get; init; }

    /// <summary>The collection's own id, by which a client knows it again at any address: one for each server where a test
    /// has several.</summary>
    public Guid InstanceId { get; init; } = new("7a3e6c52-1d0b-4c0e-9f43-5f2d6f0b8e11");

    /// <summary>The hosted service's organization, the first part of its path.</summary>
    public string Organization { get; init; } = "fabrikam";

    /// <summary>Whether a company's server names its access points with the web application's directory, which a client must
    /// then take off.</summary>
    public bool AccessPointsHoldDirectory { get; init; }

    /// <summary>The service types it doesn't offer, as an older server doesn't: "ISCCProvider5.2".</summary>
    public IReadOnlyCollection<string> Without { get; init; } = [];

    /// <summary>Whether a fault's details come as soap:Detail, as SOAP 1.2 has them, not as detail, the one TEE reads.</summary>
    public bool CapitalDetail { get; init; }

    /// <summary>Whether the server lets a client check out without waiting for it.</summary>
    public bool AsynchronousCheckOut { get; init; }

    /// <summary>Whether answers but a file come in chunks, with no Content-Length.</summary>
    public bool Chunked { get; init; }

    /// <summary>Whether SOAP answers are packed for a client that takes gzip.</summary>
    public bool Gzip { get; init; }

    /// <summary>Whether files are downloaded packed.</summary>
    public bool GzipFiles { get; init; }

    /// <summary>The unique name of who is signed in, where the sign-in itself names nobody.</summary>
    public string User { get; init; } = @"CORP\anna";

    public string UserDisplay { get; init; } = "Anna Lind";

    public StandInSignIn SignIn { get; init; } = StandInSignIn.Anyone;

    public StandInRefusal Refusal { get; init; }
}

/// <summary>One request <see cref="StandInTfvc"/> was sent.</summary>
/// <param name="Service">The service and its version as the table names it, "Repository v5.0"; "Download" or "Upload" for a file.</param>
/// <param name="Operation">The operation's name; the service's for a file, empty where the body held none.</param>
/// <param name="Request">The operation's element, null for a file.</param>
/// <param name="Path">The address asked, its path and query.</param>
/// <param name="Connection">The number of the connection it came on, from one.</param>
public sealed record StandInAsked(string Service, string Operation, XElement? Request, string Method, string Path,
    IReadOnlyDictionary<string, string> Headers, string? Authorization, int Connection)
{
    /// <summary>The body as it came, byte for byte.</summary>
    public byte[] Body { get; init; } = [];

    /// <summary>The status it was answered with; 0 while it isn't, and when its connection was dropped instead.</summary>
    public int Status { get; internal set; }

    /// <summary>What it was answered with; null while it isn't, and when its connection was dropped instead.</summary>
    public StandInAnswer? Answer { get; internal set; }
}

/// <summary>An answer as it went: its type, its body, packed where it went packed, and its other header lines, each ending
/// in CRLF.</summary>
public sealed record StandInAnswer(string? Type, byte[] Body, string Headers);

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Passenger.Core;
using Passenger.Tests.Debugging.Helpers;

namespace Passenger.Tests.Tfvc;

/// <summary>What Microsoft's own client, Team Explorer Everywhere (TEE, MIT), sends a TFVC server and is answered, kept in
/// MicrosoftExchanges.xml: what Passenger's requests are held to. tools/tfvc-exchanges.py makes it by running TEE's source
/// against <see cref="StandInTfvc"/>, which begins each time with what is set up here. An exchange is kept the same in
/// every run: the server's address is <see cref="Address"/>, the workspace's folder <see cref="Work"/>, a body over
/// <see cref="Longest"/> its length and SHA-256, and packed bytes, which each packer makes its own way, are unpacked.</summary>
public static partial class MicrosoftExchanges
{
    /// <summary>Where the workspace's files are, as the wire has it, in the kept exchanges.</summary>
    public const string Work = @"U:\work";

    /// <summary>The server's address in the kept exchanges.</summary>
    private const string Address = "http://stand-in";

    private const int Longest = 16 * 1024;

    /// <summary>What stands for a file's bytes in a form uploaded, and for the numbers of packed ones in its range.</summary>
    private const string Content = "{content}", PackedRange = "bytes=0-{last}/{length}";

    /// <summary>What a form's parts are told apart by in the kept exchanges, which TEE makes anew for each.</summary>
    private const string Boundary = "stand-in-boundary";

    private const string FileName = "MicrosoftExchanges.xml";

    /// <summary>What a request carries that says nothing of the protocol: where and how long it is, and who asks.</summary>
    private static readonly string[] Unkept = ["Host", "Content-Length", "User-Agent"];

    private static readonly Lazy<IReadOnlyList<MicrosoftExchange>> Read = new(() =>
        [.. XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Tfvc", FileName)).Root!.Elements().Select(element => new MicrosoftExchange(element))]);

    /// <summary>Every exchange kept, in order.</summary>
    public static IReadOnlyList<MicrosoftExchange> Kept => Read.Value;

    /// <summary>The files the workspace's user writes, by their paths in it: one that packs well, one empty, and one of random
    /// bytes, which don't pack, over the 4 MiB TEE sends at once.</summary>
    public static IReadOnlyDictionary<string, byte[]> Written { get; } = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["src/Program.cs"] = "three\r\n"u8.ToArray(),
        ["src/Names.cs"] = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("public class Name;\r\n", 12))),
        ["docs/nothing.txt"] = [],
        ["data/large.bin"] = Large(),
    };

    /// <summary>A company's server with a history of more than one of TEE's pages, the user's workspace on a folder, and
    /// another person's with a file locked. MicrosoftClient.java names what is here.</summary>
    public static StandInTfvc CompanyServer(string work)
    {
        StandInTfvc server = new();
        server.Commit("one", StandInChange.Put("$/Passenger/src/Program.cs", "one\r\n"), StandInChange.Put("$/Passenger/src/logo.bin", [0, 1, 2, 255]),
            StandInChange.Put("$/Passenger/docs/Größe & mehr.txt", "Größe", 1252), StandInChange.Put("$/Passenger/docs/empty.txt", string.Empty),
            StandInChange.Put("$/Passenger/old.txt", "old"), StandInChange.Put("$/Shared/gone.txt", "gone"));
        server.Commit("two", StandInChange.Put("$/Passenger/src/Program.cs", "two\r\n"), StandInChange.Delete("$/Passenger/old.txt"));
        for (int line = 1; line <= 260; line++)
        {
            server.Commit(string.Create(CultureInfo.InvariantCulture, $"line {line}"), StandInChange.Put("$/Passenger/log.txt", string.Create(CultureInfo.InvariantCulture, $"line {line:000}")));
        }
        server.DestroyContent("$/Shared/gone.txt");
        server.AddWorkspace("Laptop", @"CORP\anna", "ANNAS-PC", ("$/Passenger", work));
        StandInWorkspace office = server.AddWorkspace("Office", @"CORP\ben", "BENS-PC", ("$/Passenger", @"U:\office"));
        office.Get();
        office.Lock("$/Passenger/src/logo.bin", "Checkin");
        AnswerRegistration(server);
        return server;
    }

    /// <summary>A hosted server that packs its answers and its files.</summary>
    public static StandInTfvc HostedServer()
    {
        StandInTfvc server = new(new() { Hosted = true, Chunked = true, Gzip = true, GzipFiles = true });
        server.Commit("one", StandInChange.Put("$/Passenger/src/Names.cs", Written["src/Names.cs"], 65001));
        AnswerRegistration(server);
        return server;
    }

    /// <summary>An exchange as it is kept.</summary>
    /// <param name="work">The workspace's folder on this computer.</param>
    /// <param name="call">What TEE was asked to do when it sent it.</param>
    /// <param name="by">The method of TEE's it was asked through.</param>
    public static MicrosoftExchange Of(StandInTfvc server, StandInAsked asked, string work, string call, string by)
    {
        string root = server.Collection.GetLeftPart(UriPartial.Authority);
        string wire = StandInTfvc.Wire(work);
        StandInAnswer answer = asked.Answer ?? throw new InvalidOperationException($"{asked.Operation} was not answered");
        Dictionary<string, string> told = new(StringComparer.OrdinalIgnoreCase);
        foreach (string[] header in answer.Headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(": ", 2)))
        {
            told[header[0]] = header[1];
        }
        if (answer.Type is { } type)
        {
            told["Content-Type"] = type;
        }
        bool isRegistration = asked.Service.Length == 0;
        Dictionary<string, string> sent = new(asked.Headers, StringComparer.OrdinalIgnoreCase);
        object[] body = asked.Operation == "Upload" ? Form(asked.Body) : asked.Method == "GET" ? [] : [new XElement("body", Bytes(asked.Body, isPacked: false))];
        return new MicrosoftExchange(new XElement("exchange", new XAttribute("server", server.Collection.AbsolutePath.StartsWith("/tfs/", StringComparison.Ordinal) ? "company" : "hosted"),
            new XAttribute("service", isRegistration ? "Registration v1.0" : asked.Service), new XAttribute("operation", isRegistration ? "GetRegistrationEntries" : asked.Operation),
            new XAttribute("call", call), new XAttribute("by", by),
            new XElement("request", new XAttribute("method", asked.Method), new XAttribute("path", asked.Path), Headers(sent), body),
            new XElement("answer", new XAttribute("status", asked.Status), Headers(told),
                new XElement("body", Bytes(answer.Body, told.GetValueOrDefault("Content-Encoding") == "gzip" || answer.Type == "application/gzip")))));

        object[] Bytes(byte[] bytes, bool isPacked) => Shown(isPacked ? StandInTfvc.Unpacked(bytes) : bytes, isPacked, text => text.Replace(root, Address, StringComparison.Ordinal).Replace(wire, Work, StringComparison.Ordinal));

        // A form is told apart from the file in it, whose numbers are its packer's own where it goes packed.
        object[] Form(byte[] form)
        {
            string boundary = sent["Content-Type"].Split("boundary=")[1];
            sent["Content-Type"] = sent["Content-Type"].Replace(boundary, Boundary, StringComparison.Ordinal);
            int start = form.AsSpan().IndexOf("name=\"content\""u8);
            start += form.AsSpan(start).IndexOf("\r\n\r\n"u8) + 4;
            int end = form.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes($"\r\n--{boundary}"));
            byte[] file = form[start..end];
            string text = Encoding.UTF8.GetString(form, 0, start) + Content + Encoding.UTF8.GetString(form, end, form.Length - end);
            bool isPacked = text.Contains("application/gzip", StringComparison.Ordinal);
            text = isPacked ? text.Replace(string.Create(CultureInfo.InvariantCulture, $"bytes=0-{file.Length - 1}/{file.Length}"), PackedRange, StringComparison.Ordinal) : text;
            text = text.Replace(boundary, Boundary, StringComparison.Ordinal).Replace(wire, Work, StringComparison.Ordinal);
            return [new XElement("form", new XCData(Lines(text))), new XElement("content", Bytes(file, isPacked))];
        }
    }

    /// <summary>A kept request to be sent as TEE sent it.</summary>
    public static HttpRequestMessage Request(MicrosoftExchange exchange, StandInTfvc server)
    {
        XElement kept = exchange.Element.Element("request")!;
        HttpRequestMessage request = new(new HttpMethod(kept.Attribute("method")!.Value), new Uri(server.Collection.GetLeftPart(UriPartial.Authority) + kept.Attribute("path")!.Value));
        byte[]? body = exchange.Sent is { } soap ? Encoding.UTF8.GetBytes(soap) : kept.Element("form") is { } form ? Filled(form.Value, kept.Element("content")!) : null;
        request.Content = body is null ? null : new ByteArrayContent(body);
        foreach ((string name, string value) in exchange.Headers)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(name, value) || request.Content!.Headers.TryAddWithoutValidation(name, value), $"The header {name} can't be sent");
        }
        return request;
    }

    /// <summary>Keeps the exchanges in the repository.</summary>
    public static void Write(IEnumerable<MicrosoftExchange> exchanges)
    {
        const string Said = """

            What Microsoft's TFVC client, Team Explorer Everywhere, sends and is answered: made by tools/tfvc-exchanges.py, which
            runs its source against the tests' stand-in server, and never written by hand. A line break between two tags is not in
            the exchange; a form's line breaks are CR LF there. MicrosoftExchanges.cs says what stands for what.

            """;
        using MemoryStream bytes = new();
        using (XmlWriter writer = XmlWriter.Create(bytes, Settings(isWhole: true)))
        {
            new XDocument(new XComment(Said), new XElement("exchanges", exchanges.Select(exchange => exchange.Element))).Save(writer);
        }
        AtomicFile.Write(Path.Combine(Debuggees.Root, "tests", "Passenger.Tests", "Tfvc", FileName), [.. bytes.ToArray(), (byte)'\n']);
    }

    /// <summary>An exchange as the file has it.</summary>
    internal static string Text(XElement exchange)
    {
        StringBuilder text = new();
        using (XmlWriter writer = XmlWriter.Create(text, Settings(isWhole: false)))
        {
            exchange.Save(writer);
        }
        return text.ToString();
    }

    private static XmlWriterSettings Settings(bool isWhole) =>
        new() { Indent = true, NewLineChars = "\n", NewLineHandling = NewLineHandling.Entitize, Encoding = new UTF8Encoding(false), OmitXmlDeclaration = !isWhole };

    /// <summary>TEE asks a server it doesn't know yet for its registration first, to tell one older than 2010, which names no
    /// location service there. Nothing else asks, so it is answered here and not by the stand-in.</summary>
    private static void AnswerRegistration(StandInTfvc server) => server.AnswerOnce(string.Empty, 200, "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
        + "<soap:Envelope xmlns:soap=\"http://www.w3.org/2003/05/soap-envelope\"><soap:Body>"
        + "<GetRegistrationEntriesResponse xmlns=\"http://schemas.microsoft.com/TeamFoundation/2005/06/Services/Registration/03\"><GetRegistrationEntriesResult>"
        + "<RegistrationEntry><Type>Framework</Type><ServiceInterfaces><ServiceInterface><Name>LocationService</Name><Url>/Services/v3.0/LocationService.asmx</Url></ServiceInterface></ServiceInterfaces></RegistrationEntry>"
        + "</GetRegistrationEntriesResult></GetRegistrationEntriesResponse></soap:Body></soap:Envelope>", "application/soap+xml; charset=utf-8");

    private static byte[] Large()
    {
        byte[] bytes = new byte[4 * 1024 * 1024 + 100_000];
        new Random(20200101).NextBytes(bytes);
        return bytes;
    }

    private static IEnumerable<XElement> Headers(IEnumerable<KeyValuePair<string, string>> headers) => headers
        .Where(header => !Unkept.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
        .OrderBy(header => header.Key, StringComparer.Ordinal)
        .Select(header => new XElement("header", new XAttribute("name", header.Key), header.Value));

    /// <summary>Bytes in the form that says most: SOAP on lines of its own, text, base64, or a long body's length and hash.</summary>
    private static object[] Shown(byte[] bytes, bool isPacked, Func<string, string> placed)
    {
        XAttribute[] packed = isPacked ? [new XAttribute("packed", "gzip")] : [];
        string text = Encoding.UTF8.GetString(bytes);
        bool isText = Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(bytes) && text.All(one => !char.IsControl(one) || one is '\r' or '\n' or '\t');
        text = isText ? placed(text) : text;
        if (bytes.Length > Longest)
        {
            // The hash of a long text is that of the text kept, or it would be another in each run.
            byte[] hashed = isText ? Encoding.UTF8.GetBytes(text) : bytes;
            return [.. packed, new XAttribute("length", hashed.Length), new XAttribute("sha256", Convert.ToHexStringLower(SHA256.HashData(hashed)))];
        }
        return !isText ? [.. packed, new XAttribute("encoding", "base64"), Convert.ToBase64String(bytes)]
            : text.StartsWith("<?xml", StringComparison.Ordinal) ? [.. packed, new XCData(Broken(text))]
            : [.. packed, text];
    }

    private static string Broken(string soap) => soap.Contains(">\n<", StringComparison.Ordinal) || soap.Contains('\r', StringComparison.Ordinal)
        ? throw new InvalidOperationException("SOAP with a line's end of its own between its tags can't be kept")
        : soap.Replace("><", ">\n<", StringComparison.Ordinal);

    private static string Lines(string form) => form.Replace("\r\n", string.Empty, StringComparison.Ordinal).AsSpan().IndexOfAny('\r', '\n') >= 0
        ? throw new InvalidOperationException("A form with a line's end that isn't CR LF can't be kept")
        : form.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>SOAP as it was sent or answered; null where it is a file's bytes, or too long to be kept.</summary>
    internal static string? Soap(XElement? body) => body?.Value.StartsWith("<?xml", StringComparison.Ordinal) == true ? body.Value.Replace(">\n<", "><", StringComparison.Ordinal) : null;

    /// <summary>A form with its file in it: packed again, or the part of the long file its range names.</summary>
    private static byte[] Filled(string form, XElement content)
    {
        Match range = Range().Match(form);
        byte[] file = content.Attribute("encoding") is not null ? Convert.FromBase64String(content.Value)
            : content.Attribute("length") is null ? Encoding.UTF8.GetBytes(content.Value)
            : Written.Values.Single(file => file.Length == Number(range.Groups["whole"]))[Number(range.Groups["from"])..(Number(range.Groups["to"]) + 1)];
        if (content.Attribute("packed") is not null)
        {
            file = StandInTfvc.Packed(file);
            form = form.Replace(PackedRange, string.Create(CultureInfo.InvariantCulture, $"bytes=0-{file.Length - 1}/{file.Length}"), StringComparison.Ordinal);
        }
        string[] around = form.Replace("\n", "\r\n", StringComparison.Ordinal).Split(Content);
        return [.. Encoding.UTF8.GetBytes(around[0]), .. file, .. Encoding.UTF8.GetBytes(around[1])];

        static int Number(Group group) => int.Parse(group.ValueSpan, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"bytes=(?<from>\d+)-(?<to>\d+)/(?<whole>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Range();
}

/// <summary>One request of Microsoft's client and its answer, as <see cref="MicrosoftExchanges"/> keeps them.</summary>
public sealed class MicrosoftExchange(XElement element)
{
    /// <summary>The element that holds it in the file.</summary>
    internal XElement Element => element;

    /// <summary>The service and its version as the table of requests names it, "Repository v5.0".</summary>
    public string Service => Said("service");

    public string Operation => Said("operation");

    /// <summary>What TEE was asked to do when it sent this, in plain words.</summary>
    public string Call => Said("call");

    /// <summary>The method of TEE's it was asked through.</summary>
    public string By => Said("by");

    /// <summary>Whether it went to the hosted server, not to the company's.</summary>
    public bool IsHosted => Said("server") == "hosted";

    public string Method => element.Element("request")!.Attribute("method")!.Value;

    /// <summary>Where the request went: its address's path and query.</summary>
    public string Path => element.Element("request")!.Attribute("path")!.Value;

    /// <summary>Whether it was answered, and not refused.</summary>
    public bool WasTaken => element.Element("answer")!.Attribute("status")!.Value == "200";

    /// <summary>The request's headers, but those that say only where it goes, how long it is and who asks.</summary>
    public IReadOnlyDictionary<string, string> Headers => element.Element("request")!.Elements("header").ToDictionary(header => header.Attribute("name")!.Value, header => header.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>The request's SOAP as it was sent; null for a file's.</summary>
    public string? Sent => MicrosoftExchanges.Soap(element.Element("request")!.Element("body"));

    /// <summary>The form a file is uploaded in, but for the file; null for any other request.</summary>
    public string? Form => element.Element("request")!.Element("form")?.Value;

    /// <summary>The file in that form as it is kept, whole or by its hash.</summary>
    public string? File => element.Element("request")!.Element("content") is { } content ? MicrosoftExchanges.Text(content) : null;

    /// <summary>The answer's SOAP, unpacked; null for a file's, and for one so long that only its hash is kept.</summary>
    public string? Answered => MicrosoftExchanges.Soap(element.Element("answer")!.Element("body"));

    /// <summary>The exchange as the file has it.</summary>
    public override string ToString() => MicrosoftExchanges.Text(element);

    private string Said(string name) => element.Attribute(name)!.Value;
}

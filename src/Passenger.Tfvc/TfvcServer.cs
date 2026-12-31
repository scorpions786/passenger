using System.Net;
using System.Net.Http.Headers;
using System.Xml;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Who a server takes a sign-in to be.</summary>
public sealed record TfvcIdentity(string Name, string Account, string Id);

/// <summary>A TFVC collection met: who it is and who is signed in to it, found with its services' addresses at
/// <see cref="ConnectAsync"/>, and what is asked of it. Each operation goes to the version of the service Microsoft's own
/// client asks it of (docs/tfvc-protocol.md).</summary>
public sealed partial class TfvcServer
{
    /// <summary>The header a refusal of a file names itself in.</summary>
    internal const string FileRefusal = "X-VersionControl-Exception";

    /// <summary>The longest path a request says this client takes, which is the longest a server has.</summary>
    private const int LongestPath = 399;

    /// <summary>The longest computer name a server keeps; a longer one is known by its beginning.</summary>
    private const int LongestComputer = 31;

    /// <summary>The most an answer handed on as it comes holds: far past any project's rows, short of never ending.</summary>
    private const long MostAnswer = 16L << 30;

    /// <summary>The most a refusal holds.</summary>
    private const long MostRefusal = 1L << 20;

    private const string Names = "http://schemas.microsoft.com/TeamFoundation/2005/06/VersionControl/ClientServices/03";

    private readonly TfvcConnection connection;
    private readonly TfvcAddresses addresses;

    private TfvcServer(TfvcConnection connection, ServerFound found, TfvcAddresses addresses)
    {
        this.connection = connection;
        this.addresses = addresses;
        InstanceId = found.InstanceId;
        Hosted = found.Hosted;
        User = found.User;
    }

    /// <summary>The collection's own id, the same whatever address reaches it.</summary>
    public Guid InstanceId { get; }

    /// <summary>Whether it is Azure DevOps Services', not a server of a company's own.</summary>
    public bool Hosted { get; }

    public TfvcIdentity User { get; }

    /// <summary>The server as a message names it.</summary>
    internal Words Shown => connection.Server;

    /// <summary>This machine's name as a server keeps it.</summary>
    public static string Computer => Environment.MachineName is { Length: > LongestComputer } name ? name[..LongestComputer] : Environment.MachineName;

    /// <summary>Signs in to a collection and finds its services, refusing one too old for them.</summary>
    public static async Task<TfvcServer> ConnectAsync(TfvcConnection connection, CancellationToken cancel)
    {
        ServerFound? found = null;
        await AskAsync(connection, new Uri(connection.Collection, "Services/v3.0/LocationService.asmx"), "http://microsoft.com/webservices/", "Connect", Asks.Reads,
            soap =>
            {
                soap.Number("connectOptions", ServerFound.WithServices);
                soap.Number("lastChangeId", -1);
                soap.Number("features", ServerFound.Features);
            },
            async soap => found = soap.Name == "ConnectResult" ? await ServerFound.ReadAsync(soap).ConfigureAwait(false) : found, SoapReader.MostHeld, cancel).ConfigureAwait(false);
        TfvcAddresses addresses = TfvcAddresses.Of(connection, found ?? throw NotUnderstood(connection, "Connect", SoapReader.Without("ConnectResult"), Asks.Reads));
        return new TfvcServer(connection, found, addresses);
    }

    /// <summary>Asks an operation of a service: its parameters written by <paramref name="writing"/>, and each part of its
    /// answer handed to <paramref name="taking"/> as it comes, <paramref name="most"/> bytes of it at most.</summary>
    private Task AskAsync(Uri service, string operation, Asks asks, Action<SoapWriter> writing, Func<SoapReader, ValueTask> taking, CancellationToken cancel, long most = SoapReader.MostHeld) =>
        AskAsync(connection, service, Names, operation, asks, writing, taking, most, cancel);

    private static async Task AskAsync(TfvcConnection connection, Uri service, string names, string operation, Asks asks, Action<SoapWriter> writing, Func<SoapReader, ValueTask> taking, long most,
        CancellationToken cancel)
    {
        ReadOnlyMemory<byte> body = SoapWriter.Request(names, operation, writing);
        using HttpResponseMessage answer = await connection.SendAsync(service, () => Request(service, body), asks, cancel).ConfigureAwait(false);
        using SoapReader soap = new(await connection.BodyAsync(answer, answer.StatusCode == HttpStatusCode.OK ? most : MostRefusal, asks, cancel).ConfigureAwait(false));
        try
        {
            await ReadAsync(soap, operation, taking).ConfigureAwait(false);
        }
        catch (Exception unread) when (soap.Own is null && unread is (XmlException or FormatException or InvalidDataException or EndOfStreamException or PastMostException))
        {
            throw NotUnderstood(connection, operation, unread switch
            {
                PastMostException past => SoapReader.TooLarge(past.Most),
                EndOfStreamException => SoapReader.Early(unread),
                InvalidDataException => new MalformedException(TfvcWords.NotPacked, unread),
                _ => unread,
            }, asks);
        }
        catch (Exception lost) when (soap.Own is null && lost is (IOException or HttpRequestException))
        {
            throw connection.Lost(lost, asks);
        }
    }

    private static HttpRequestMessage Request(Uri service, ReadOnlyMemory<byte> body)
    {
        HttpRequestMessage request = OutboundHttp.Request(HttpMethod.Post, service);
        request.Content = new ReadOnlyMemoryContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/soap+xml", "utf-8");
        return request;
    }

    /// <summary>Reads an envelope: its operation's answer, or the refusal in its place, which is thrown.</summary>
    private static async Task ReadAsync(SoapReader soap, string operation, Func<SoapReader, ValueTask> taking)
    {
        bool answered = false;
        SoapReader.Place envelope = await soap.RootAsync().ConfigureAwait(false);
        while (await soap.ChildAsync(envelope).ConfigureAwait(false))
        {
            SoapReader.Place body = soap.Here();
            bool holds = soap.Name == "Body";
            while (holds && await soap.ChildAsync(body).ConfigureAwait(false))
            {
                if (soap.Name == "Fault")
                {
                    throw await SoapFault.ReadAsync(soap).ConfigureAwait(false);
                }
                SoapReader.Place response = soap.Here();
                answered |= soap.Name == operation + "Response";
                while (answered && await soap.ChildAsync(response).ConfigureAwait(false))
                {
                    await taking(soap).ConfigureAwait(false);
                }
            }
        }
        if (!answered)
        {
            throw SoapReader.Without(operation + "Response");
        }
    }

    private static TfvcFailure NotUnderstood(TfvcConnection connection, string operation, Exception unread, Asks asks) =>
        new(TfvcFailureKind.NotUnderstood, TfvcWords.NotUnderstood(server: connection.Server, operation: Words.Code(operation), why: SystemFailures.Of(unread)), unread) { MayHaveRun = asks == Asks.Changes };
}

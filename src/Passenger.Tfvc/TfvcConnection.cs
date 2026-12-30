using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What a request of a collection does, for what may be done where its answer is lost: one that changes nothing is
/// asked again.</summary>
internal enum Asks
{
    Reads,
    Changes,
}

/// <summary>The requests made of one TFVC collection, by one sign-in: nothing goes before the folder is trusted, nor a sign-in
/// over plain http that could be read on the way, nor to any host but the collection's own and those its location service
/// names over https; a refused sign-in is sent no more (<see cref="TfvcSignIns"/>), and a server's asking to be left alone
/// is kept (<see cref="TfvcThrottle"/>).</summary>
public sealed partial class TfvcConnection : IDisposable
{
    /// <summary>What Microsoft's client waits: a server says nothing while it works a large request out.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Connecting = TimeSpan.FromSeconds(30);

    /// <summary>How many requests a server is asked at once, as Microsoft's client asks it.</summary>
    private const int Connections = 10;

    /// <summary>How often a request that changes nothing is sent to a server that asks to be left alone each time.</summary>
    private const int Tries = 5;

    private readonly TfvcCredentials credentials;
    private readonly TfvcSignIns signIns;
    private readonly Func<bool> trusted;
    private readonly bool overHttp;
    private readonly string? language;
    private readonly TfvcThrottle throttle;
    private volatile ImmutableHashSet<string> named = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>A connection to <paramref name="collection"/> (<c>https://dev.azure.com/contoso</c>), by the process's one
    /// <paramref name="signIns"/>: <paramref name="trusted"/> is asked of the folder before each request, <paramref name="overHttp"/>
    /// is the person's agreeing to a Windows sign-in over plain http, and <paramref name="language"/> the one refusals are
    /// asked for in (null the server's own).</summary>
    public TfvcConnection(Uri collection, TfvcCredentials credentials, TfvcSignIns signIns, Func<bool> trusted, bool overHttp = false, string? language = null, TimeProvider? clock = null)
    {
        // Without a name or password written in the address, which every message would show.
        Collection = WebAddress.Folder(new UriBuilder(collection) { UserName = string.Empty, Password = string.Empty }.Uri);
        this.credentials = credentials;
        Scope = credentials.Network is null ? Collection : new Uri(Collection.GetLeftPart(UriPartial.Authority));
        this.signIns = signIns;
        this.trusted = trusted;
        this.overHttp = overHttp;
        this.language = language;
        closed = ending.Token;
        throttle = new TfvcThrottle(clock ?? TimeProvider.System);
    }

    /// <summary>The collection's address, ending in a slash.</summary>
    public Uri Collection { get; }

    /// <summary>The server as a refusal names it.</summary>
    internal Words Server => Words.Verbatim(Collection.Authority);

    /// <summary>Lets the sign-in go to a host the collection's own location service names.</summary>
    internal void Name(Uri address)
    {
        if (address.Scheme == Uri.UriSchemeHttps)
        {
            named = named.Add(address.Authority);
        }
    }

    /// <summary>The answer to a request <paramref name="making"/> makes, made anew each time it is sent: one of the protocol's,
    /// a refusal in SOAP or of a file among them, for the caller to read and dispose. Anything else is thrown.</summary>
    internal async Task<HttpResponseMessage> SendAsync(Uri address, Func<HttpRequestMessage> making, Asks asks, CancellationToken cancel)
    {
        bool lostBefore = false;
        for (int tried = 1; ; tried++)
        {
            if (!await throttle.PassAsync(cancel).ConfigureAwait(false))
            {
                throw Busy();
            }
            HttpResponseMessage answer;
            try
            {
                answer = await SignedAsync(address, making, asks, cancel).ConfigureAwait(false);
            }
            catch (HttpRequestException failed)
            {
                if (WasSent(failed) && asks == Asks.Reads && !lostBefore && tried < Tries)
                {
                    lostBefore = true;
                    continue;
                }
                // A proxy's refusal is not passed on: its message holds the proxy's address, password and all.
                throw WasSent(failed) ? Lost(failed, asks)
                    : failed is { HttpRequestError: HttpRequestError.ProxyTunnelError, StatusCode: HttpStatusCode.ProxyAuthenticationRequired } ? new TfvcFailure(TfvcFailureKind.Unavailable, TfvcWords.ProxySignIn(Server))
                    : new TfvcFailure(TfvcFailureKind.Unavailable, TfvcWords.Unreached(Server, SystemFailures.Of(failed)), failed.HttpRequestError == HttpRequestError.ProxyTunnelError ? null : failed);
            }
            throttle.Heard(answer);
            if (Answers(answer))
            {
                return answer;
            }
            using (answer)
            {
                if (answer.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    throw Failure(answer, asks);
                }
                if (throttle.Left() == TimeSpan.Zero)
                {
                    throttle.Guess(TimeSpan.FromSeconds(1 << tried));
                }
                if (asks == Asks.Changes || tried >= Tries)
                {
                    throw Busy();
                }
            }
        }
    }

    /// <summary>An answer's body, unpacked, given up on once it falls silent or this connection is closed; the read past
    /// <paramref name="most"/> bytes of it throws <see cref="PastMostException"/>.</summary>
    internal async Task<Stream> BodyAsync(HttpResponseMessage answer, long most, Asks asks, CancellationToken cancel)
    {
        Stream body = Streams.Heeding(await answer.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false), Waits.Of(Silence),
            () => closed.IsCancellationRequested ? LostHere(asks) : Silent(asks), cancel, closed);
        return answer.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase) ? Streams.UnpackingWhole(body, most, Server) : Streams.Holding(body, most, Server);
    }

    /// <summary>An answer that broke off, or never came.</summary>
    internal TfvcFailure Lost(Exception failed, Asks asks) =>
        new(TfvcFailureKind.Lost, TfvcWords.Lost(Server, SystemFailures.Of(failed)), failed) { MayHaveRun = asks == Asks.Changes };

    /// <summary>An answer lost as this connection was closed.</summary>
    private TfvcFailure LostHere(Asks asks, Exception? ended = null) => Lost(new RefusedOperationException(TfvcWords.Closed, ended), asks);

    private static HttpClient Client(CredentialCache? signingIn) =>
        OutboundHttp.Client(Timeout.InfiniteTimeSpan, most: 1, followsRedirects: false, signingIn: signingIn, connecting: Waits.Of(Connecting), connections: Connections);

    /// <summary>A request sent once, ended as this connection is <paramref name="closing"/>.</summary>
    private async Task<HttpResponseMessage> OnceAsync(HttpClient client, Func<HttpRequestMessage> making, Asks asks, CancellationToken cancel, CancellationToken closing)
    {
        using HttpRequestMessage request = making();
        if (credentials.Network is not null)
        {
            // .NET sends one without a body again where its connection ends unanswered, three times, the password with each.
            request.Content ??= new ByteArrayContent([]);
        }
        request.Headers.Authorization = credentials.Header;
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        if (language is not null)
        {
            request.Headers.AcceptLanguage.ParseAdd(language);
        }
        using CancellationTokenSource heard = CancellationTokenSource.CreateLinkedTokenSource(cancel, closing);
        heard.CancelAfter(Waits.Of(Silence));
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, heard.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException lost) when (WasSent(lost) && credentials.Network is not null && AccountSignIn.WentWithPassword(request))
        {
            // Never sent again by itself: the logon may have been counted against the account.
            throw Lost(lost, asks);
        }
        catch (OperationCanceledException ended) when (!cancel.IsCancellationRequested)
        {
            // .NET says so where no connection was made in time; otherwise this connection was disposed under the request.
            throw closing.IsCancellationRequested ? LostHere(asks, ended)
                : heard.IsCancellationRequested ? Silent(asks)
                : ended.InnerException is TimeoutException ? new TfvcFailure(TfvcFailureKind.Unavailable, TfvcWords.Unconnected(Server, Durations.Words(Waits.Of(Connecting))))
                : LostHere(asks, ended);
        }
        catch (ObjectDisposedException)
        {
            throw Closed();
        }
    }

    /// <summary>What a request comes to that this connection, closed, doesn't send.</summary>
    private TfvcFailure Closed() => new(TfvcFailureKind.Unavailable, TfvcWords.Unreached(Server, TfvcWords.Closed));

    /// <summary>Whether a request that failed may have reached the server.</summary>
    private static bool WasSent(HttpRequestException failed) =>
        failed.HttpRequestError is not (HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError);

    private bool IsOwn(Uri address) => address.Authority.Equals(Collection.Authority, StringComparison.OrdinalIgnoreCase) && address.Scheme == Collection.Scheme;

    /// <summary>Refuses a request that would show the sign-in to somebody it is not for.</summary>
    private void Allow(Uri address)
    {
        if (!trusted())
        {
            throw new TfvcFailure(TfvcFailureKind.Untrusted, TfvcWords.Untrusted(Server));
        }
        if (!IsOwn(address) && !(credentials.Header is not null && address.Scheme == Uri.UriSchemeHttps && named.Contains(address.Authority)))
        {
            throw new TfvcFailure(TfvcFailureKind.Elsewhere, TfvcWords.NamesElsewhere(Server, Words.Verbatim(address.Authority)));
        }
        if (WebAddress.Secure(address))
        {
            return;
        }
        if (credentials.Header is not null)
        {
            throw new TfvcFailure(TfvcFailureKind.PlainHttp, TfvcWords.TokenOverHttp(Server));
        }
        if (!overHttp)
        {
            throw new TfvcFailure(TfvcFailureKind.PlainHttpUnagreed, TfvcWords.AccountOverHttp(Server));
        }
    }

    /// <summary>Whether an answer is the protocol's: what was asked for, or a refusal in SOAP or of a file.</summary>
    private static bool Answers(HttpResponseMessage answer) => answer.StatusCode switch
    {
        HttpStatusCode.OK => !IsPage(answer),
        HttpStatusCode.InternalServerError => answer.Headers.Contains(TfvcServer.FileRefusal) || answer.Content.Headers.ContentType?.MediaType is "application/soap+xml" or "text/xml",
        _ => false,
    };

    /// <summary>Whether an answer is a page, or what a proxy made of one.</summary>
    private static bool IsPage(HttpResponseMessage answer) => answer.StatusCode == HttpStatusCode.NonAuthoritativeInformation || HoldsPage(answer);

    private static bool HoldsPage(HttpResponseMessage answer) => answer.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml";

    /// <summary>An answer that is none of the protocol's, told for what it is.</summary>
    internal TfvcFailure Failure(HttpResponseMessage answer, Asks asks)
    {
        Uri asked = answer.RequestMessage?.RequestUri ?? Collection;
        string? told = answer.Headers.TryGetValues("X-TFS-ServiceError", out IEnumerable<string>? named) ? Uri.UnescapeDataString(string.Join(' ', named).Replace('+', ' ')) : null;
        string status = ((int)answer.StatusCode).ToString(CultureInfo.InvariantCulture);
        string said = told ?? answer.ReasonPhrase ?? string.Empty;
        Words why = Words.Verbatim($"{status} {said}".TrimEnd());
        return answer.StatusCode switch
        {
            HttpStatusCode.Forbidden => new TfvcFailure(TfvcFailureKind.Denied, told is null ? TfvcWords.Denied(Server) : TfvcWords.DeniedSaying(server: Server, said: Words.Verbatim(told))),
            HttpStatusCode.NotFound when asked.AbsolutePath.EndsWith(".asmx", StringComparison.OrdinalIgnoreCase) => new TfvcFailure(TfvcFailureKind.NoTfvc, TfvcWords.NoTfvc(Words.Verbatim(Collection.AbsoluteUri))),
            HttpStatusCode.ProxyAuthenticationRequired => new TfvcFailure(TfvcFailureKind.Unavailable, TfvcWords.ProxySignIn(Server)),
            >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => new TfvcFailure(TfvcFailureKind.Fault, TfvcWords.RefusedRequest(server: Server, status: why))
            {
                Fault = new TfvcFault(status, said, new Dictionary<string, object?>()),
            },
            >= HttpStatusCode.Ambiguous and < HttpStatusCode.BadRequest when answer.Headers.Location is { } location && Uri.TryCreate(asked, location, out Uri? on) =>
                new TfvcFailure(TfvcFailureKind.Elsewhere, TfvcWords.SendsOn(server: Server, other: Words.Verbatim(CollectionOf(on, asked)))),
            >= HttpStatusCode.OK and < HttpStatusCode.Ambiguous => new TfvcFailure(TfvcFailureKind.NotUnderstood, TfvcWords.AnsweredPage(Server)) { MayHaveRun = asks == Asks.Changes },
            _ => new TfvcFailure(TfvcFailureKind.Unavailable, TfvcWords.Unavailable(server: Server, status: why)) { MayHaveRun = asks == Asks.Changes },
        };
    }

    /// <summary>The address a request was sent on to as one to use in the collection's place: without the service's own path
    /// at its end, and without a query or a name, which may hold a secret.</summary>
    private string CollectionOf(Uri on, Uri asked)
    {
        string address = on.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        string service = asked.AbsolutePath.StartsWith(Collection.AbsolutePath, StringComparison.OrdinalIgnoreCase) ? asked.AbsolutePath[Collection.AbsolutePath.Length..] : string.Empty;
        return service.Length > 0 && address.EndsWith(service, StringComparison.OrdinalIgnoreCase) ? address[..^service.Length] : address;
    }

    private TfvcFailure Busy()
    {
        TimeSpan left = throttle.Left();
        if (throttle.IsGuess)
        {
            return new TfvcFailure(TfvcFailureKind.Busy, TfvcWords.BusyUntold(Server));
        }
        return new TfvcFailure(TfvcFailureKind.Busy, TfvcWords.Busy(Server, Durations.Words(left))) { Wait = left };
    }

    private TfvcFailure Silent(Asks asks) =>
        new(TfvcFailureKind.Lost, TfvcWords.Silent(Server, Durations.Words(Waits.Of(Silence)))) { MayHaveRun = asks == Asks.Changes };
}

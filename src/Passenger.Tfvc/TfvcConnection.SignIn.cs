using System.Collections.Concurrent;
using System.Net;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>How a connection's requests are signed in: at once where the server took the sign-in before, else one at a time
/// in the server's turn, so a refused one is sent once however many requests wait. An attempt begun is seen to its end
/// though its request is given up or the connection closed, as a password sent and not heard of again would only be sent
/// once more.</summary>
public sealed partial class TfvcConnection
{
    /// <summary>How long an attempt nobody waits for any more has to end.</summary>
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(30);

    private readonly HttpClient http = Client(null);

    /// <summary>The clients an account signed in with before the one in use, whose last answers may still be read.</summary>
    private readonly ConcurrentQueue<HttpClient> before = [];
    private readonly Lock gate = new();

    /// <summary>Asked once the connection is closed, for what still reads an answer, waits its turn or signs in.</summary>
    private readonly CancellationTokenSource ending = new();
    private readonly CancellationToken closed;
    private volatile Signed? signedIn;

    /// <summary>The client an attempt is under way through, which outlives the connection until the attempt has ended.</summary>
    private HttpClient? trying;

    /// <summary>When that attempt's request went (<see cref="HostSignIns.Moment"/>).</summary>
    private long went;

    /// <summary>What goes on to its end whoever stops waiting for it.</summary>
    private Task under = Task.CompletedTask;

    private bool disposed;

    /// <summary>Where what became of the sign-in holds: an account is one for its whole server, whichever collections are
    /// asked there, while a token is made for one.</summary>
    private Uri Scope { get; }

    /// <summary>Where a refusal of the sign-in may be kept: an account's for its server, or for this collection alone.</summary>
    private IEnumerable<Uri> Scopes => new[] { Scope, Collection }.Distinct();

    /// <summary>Lets a sign-in go again whose answer was lost, as only the person's own asking does: it may have been refused.</summary>
    public void SendAgain() => signIns.SendAgain(Scope, credentials.Who);

    /// <summary>Lets a refused sign-in go to the server again: the person's own asking.</summary>
    public async Task TryAgainAsync(CancellationToken cancel)
    {
        foreach (Uri told in Scopes)
        {
            await signIns.ForgetAsync(told, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Ends, never failing, once no sign-in is on its way: what a process waits for a little before it ends, so that
    /// a refusal is written down and the refused password not sent once more by the next.</summary>
    public async Task SettledAsync()
    {
        Task now;
        lock (gate)
        {
            now = under;
        }
        await now.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
        }
        ending.Cancel();
        lock (gate)
        {
            foreach (HttpClient? client in (HttpClient?[])[http, signedIn?.Client, .. before])
            {
                if (client != trying)
                {
                    client?.Dispose();
                }
            }
        }
        ending.Dispose();
    }

    private async Task<HttpResponseMessage> SignedAsync(Uri address, Func<HttpRequestMessage> making, Asks asks, CancellationToken cancel)
    {
        while (true)
        {
            // Asked again after each wait: what was trusted as it began may not be by now.
            Allow(address);
            if (closed.IsCancellationRequested)
            {
                throw Closed();
            }
            if (!IsOwn(address))
            {
                return await ElsewhereAsync(address, making, asks, cancel).ConfigureAwait(false);
            }
            if (Ready() is { } ready)
            {
                long sent = signIns.Moment();
                HttpResponseMessage answer = await OnceAsync(ready.Client, making, asks, cancel, closed).ConfigureAwait(false);
                if (!Refuses(answer))
                {
                    return answer;
                }
                bool withAccount = credentials.Network is null || AccountSignIn.Went(answer.RequestMessage);
                answer.Dispose();
                if (!withAccount)
                {
                    // Nothing of the account was refused, as with a ticket that ran out: it is signed in anew.
                    LetGo(ready);
                }
                else if (Refuse(ready, sent) && await SeenToAsync(KeepAsync(), asks, cancel).ConfigureAwait(false))
                {
                    throw Refused(Scope);
                }
                continue;
            }
            if (signIns.WhyUnsent(Scope, credentials.Who) is { } unsent)
            {
                throw unsent;
            }
            UnheardSignIn unheard = signIns.Unheard(Scope, credentials.Who);
            IDisposable turn = await TurnAsync(cancel).ConfigureAwait(false);
            if (Ready() is not null || !trusted())
            {
                turn.Dispose();
                continue;
            }
            return await SeenToAsync(SignInAsync(turn, unheard, making, asks, cancel), asks, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>What another host the collection's own location service names answers a token: its refusal says nothing of
    /// the collection's.</summary>
    private async Task<HttpResponseMessage> ElsewhereAsync(Uri address, Func<HttpRequestMessage> making, Asks asks, CancellationToken cancel)
    {
        if (Ready() is null && signIns.Refused(Scope, credentials.Who))
        {
            throw Refused(Scope);
        }
        HttpResponseMessage answer = await OnceAsync(http, making, asks, cancel, closed).ConfigureAwait(false);
        if (!Refuses(answer))
        {
            return answer;
        }
        answer.Dispose();
        throw new TfvcFailure(TfvcFailureKind.Denied, TfvcWords.RefusedElsewhere(other: Words.Verbatim(address.Authority), server: Server));
    }

    /// <summary>The client the server took the sign-in from, or null while it has not, or refused it since.</summary>
    private Signed? Ready() => signedIn is { } signed && signIns.Took(Scope, credentials.Who) == signed.Taking ? signed : null;

    /// <summary>Refuses the sign-in from now on where a refusal of it counts: the server took none that went later than
    /// <paramref name="sent"/>, by another client or once the person tried again. It does for one let go of meanwhile.</summary>
    private bool Refuse(Signed refused, long sent)
    {
        lock (gate)
        {
            return (signedIn is null || signedIn == refused) && signIns.Refuse(Scope, credentials.Who, refused.Taking, sent);
        }
    }

    private async Task<IDisposable> TurnAsync(CancellationToken cancel)
    {
        using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(cancel, closed);
        try
        {
            return await signIns.TurnAsync(Scope, either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw Closed();
        }
    }

    /// <summary>Sends a request with the sign-in for the first time, in the server's turn, which it ends. Nothing goes where
    /// an attempt came to no answer since <paramref name="unheard"/>, as the password may have been refused then.</summary>
    private async Task<HttpResponseMessage> SignInAsync(IDisposable turn, UnheardSignIn unheard, Func<HttpRequestMessage> making, Asks asks, CancellationToken cancel)
    {
        using (turn)
        {
            if (Scopes.FirstOrDefault(where => signIns.Refused(where, credentials.Who)) is { } refusing)
            {
                throw Refused(refusing);
            }
            if (signIns.Unheard(Scope, credentials.Who).Since(unheard, Server) is { } lost)
            {
                signIns.NotHeard(Scope, credentials.Who, lost, beside: true);
                throw lost;
            }
            using CancellationTokenSource settled = new();
            void Settle() => settled.CancelAfter(Waits.Of(Settling));
            using CancellationTokenRegistration left = cancel.Register(Settle);
            using CancellationTokenRegistration end = closed.Register(Settle);
            try
            {
                return credentials.Network is { } account ? await SignInAsync(account, making, asks, settled.Token, cancel).ConfigureAwait(false)
                    : Taken(http, await TriedAsync(Trying(http), making, asks, settled.Token).ConfigureAwait(false));
            }
            finally
            {
                Tried();
            }
        }
    }

    private async Task<HttpResponseMessage> SignInAsync(NetworkCredential account, Func<HttpRequestMessage> making, Asks asks, CancellationToken settled, CancellationToken cancel)
    {
        // Without the account: the server may ask nobody who they are.
        HttpResponseMessage first = await OnceAsync(http, making, asks, cancel, closed).ConfigureAwait(false);
        if (!Refuses(first))
        {
            return first;
        }
        string[] ways = AccountSignIn.Ways(first);
        first.Dispose();
        if (ways.Length == 0)
        {
            throw NoWay(TfvcWords.TakesNoAccount(Server));
        }
        AccountAnswer signing = await AccountSignIn.TryAsync(Collection, account, ways, held => Trying(Client(held)), client => TriedAsync(client, making, asks, settled), Refuses).ConfigureAwait(false);
        return signing is { Client: { } client, Answer: { } answer } ? Taken(client, answer)
            : signing.Refused ? throw RefusedNow()
            // Linux alone signs a named account in by NTLM through a package of its own.
            : throw NoWay(OperatingSystem.IsLinux() && ways.Contains("NTLM") && !credentials.IsOwn ? TfvcWords.NeedsNtlm(Server)
                : ways.Contains("Negotiate") ? TfvcWords.NoTicket(Server) : TfvcWords.NoNtlm(Server));
    }

    /// <summary>Why an account can't sign in, and that a token may, where one would be sent.</summary>
    private TfvcFailure NoWay(Words why) => new(TfvcFailureKind.NoWayToSignIn, WebAddress.Secure(Collection) ? TfvcWords.OrToken(why) : why);

    /// <summary>A request the sign-in goes with for the first time: one lost is never asked again by itself, as the password
    /// may have gone, and been refused; nor do those waiting ask for it then.</summary>
    private async Task<HttpResponseMessage> TriedAsync(HttpClient client, Func<HttpRequestMessage> making, Asks asks, CancellationToken settled)
    {
        try
        {
            return await OnceAsync(client, making, asks, settled, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failed) when (failed is OperationCanceledException or TfvcFailure { Kind: TfvcFailureKind.Lost } || failed is HttpRequestException cut && WasSent(cut))
        {
            TfvcFailure lost = failed as TfvcFailure ?? (failed is HttpRequestException ? Lost(failed, asks)
                : new TfvcFailure(TfvcFailureKind.Lost, TfvcWords.Silent(Server, Durations.Words(Waits.Of(Settling)))) { MayHaveRun = asks == Asks.Changes });
            signIns.NotHeard(Scope, credentials.Who, lost);
            throw lost;
        }
    }

    private HttpClient Trying(HttpClient client)
    {
        lock (gate)
        {
            trying = client;
            went = signIns.Moment();
            if (disposed)
            {
                client.Dispose();
            }
        }
        return client;
    }

    /// <summary>Lets go of what an attempt that ended kept from a connection closed since: what it began with, or what the
    /// server took just before that.</summary>
    private void Tried()
    {
        lock (gate)
        {
            trying = null;
            if (disposed)
            {
                http.Dispose();
                signedIn?.Client.Dispose();
            }
        }
    }

    /// <summary>The answer to a request that went with the sign-in, its client kept for the next where the server took it.
    /// One that is not the server's own word, as a gateway's, may stand in a refusal's place.</summary>
    private HttpResponseMessage Taken(HttpClient client, HttpResponseMessage answer)
    {
        if (Refuses(answer))
        {
            answer.Dispose();
            throw RefusedNow();
        }
        bool knows = Answers(answer) || (client != http && answer.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        if (!knows && answer.StatusCode is < HttpStatusCode.BadRequest or >= HttpStatusCode.InternalServerError)
        {
            signIns.NotHeard(Scope, credentials.Who, Failure(answer, Asks.Reads));
        }
        else
        {
            SendAgain();
        }
        lock (gate)
        {
            HostTaking? taking = knows ? signIns.Take(Scope, credentials.Who, Collection, went) : null;
            if (taking is not null && !disposed)
            {
                Keep(signedIn);
                signedIn = new Signed(client, taking);
            }
            else if (client != http)
            {
                client.Dispose();
            }
        }
        return answer;
    }

    private void LetGo(Signed ready)
    {
        lock (gate)
        {
            if (signedIn == ready)
            {
                Keep(ready);
                signedIn = null;
            }
        }
    }

    /// <summary>Keeps the client of a sign-in no longer in use until the connection is closed.</summary>
    private void Keep(Signed? earlier)
    {
        if (earlier is not null && earlier.Client != http)
        {
            before.Enqueue(earlier.Client);
        }
    }

    /// <summary>Records a refusal, in the server's turn. An account the server took this session from another collection may
    /// only have no part in this one.</summary>
    private TfvcFailure RefusedNow()
    {
        Uri where = signIns.Took(Scope, credentials.Who) is { } taking && !taking.By(Collection) ? Collection : Scope;
        signIns.Refuse(where, credentials.Who);
        signIns.Keep(where, credentials.Who);
        SendAgain();
        return Refused(where);
    }

    /// <summary>Writes a refusal down once no sign-in is on its way; whether it still stands, as the server may have taken
    /// that one.</summary>
    private async Task<bool> KeepAsync()
    {
        using IDisposable turn = await signIns.TurnAsync(Scope, CancellationToken.None).ConfigureAwait(false);
        signIns.Keep(Scope, credentials.Who);
        return signIns.Refused(Scope, credentials.Who);
    }

    /// <summary>What work comes to, which goes on to its end where its caller is cancelled or the connection closed; an
    /// answer nobody takes is let go of.</summary>
    private async Task<T> SeenToAsync<T>(Task<T> work, Asks asks, CancellationToken cancel)
    {
        lock (gate)
        {
            under = under.IsCompleted ? work : Task.WhenAll(under, work);
        }
        using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(cancel, closed);
        try
        {
            return await work.WaitAsync(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (either.IsCancellationRequested)
        {
            UnawaitedWork.Dismiss(LetGoAsync(work));
            cancel.ThrowIfCancellationRequested();
            throw LostHere(asks);
        }
    }

    private static async Task LetGoAsync<T>(Task<T> work)
    {
        if (await work.ConfigureAwait(false) is IDisposable left)
        {
            left.Dispose();
        }
    }

    /// <summary>The refusal as it is told, <paramref name="where"/> it holds: the whole server, or one of its collections.</summary>
    private TfvcFailure Refused(Uri where) => new(TfvcFailureKind.SignInRefused, credentials.Header is not null ? TfvcWords.TokenRefused(Server)
        : where != Scope ? TfvcWords.RefusedHere(server: Server, collection: Words.Verbatim(Collection.AbsoluteUri))
        : credentials.IsOwn ? TfvcWords.OwnAccountRefused(Server) : TfvcWords.AccountRefused(Server));

    /// <summary>Whether an answer refuses the sign-in: by its status, by sending on to the server's sign-in page, or by being
    /// that, each with the server's own headers, which a proxy's or a hotel's page does not carry.</summary>
    private static bool Refuses(HttpResponseMessage answer)
    {
        if (answer.StatusCode == HttpStatusCode.Unauthorized)
        {
            return true;
        }
        string[] own = [.. answer.Headers.Select(header => header.Key).Where(name => name.StartsWith("X-TFS-", StringComparison.OrdinalIgnoreCase))];
        bool signing = own.Any(name => name.StartsWith("X-TFS-FedAuth", StringComparison.OrdinalIgnoreCase));
        return (int)answer.StatusCode is >= 300 and < 400
            ? signing || (own.Length > 0 && answer.Headers.Location?.OriginalString.Contains("_signin", StringComparison.OrdinalIgnoreCase) == true)
            : (int)answer.StatusCode is >= 200 and < 300 && HoldsPage(answer) && (signing || own.Contains("X-TFS-ProcessId", StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>One sign-in the server took, told from another by the same client, and what stands for its taking it.</summary>
    private sealed class Signed(HttpClient client, HostTaking taking)
    {
        public HttpClient Client { get; } = client;

        public HostTaking Taking { get; } = taking;
    }
}

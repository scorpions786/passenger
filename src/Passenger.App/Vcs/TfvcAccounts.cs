using System.Globalization;
using Passenger.App.State;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.App.Vcs;

/// <summary>The TFVC servers the person signed in to, and the connections to them: only a server signed in to here is ever
/// asked, so an address a file names is sent nothing by itself. A token or password is in the system's credential store
/// alone, with the moment it was saved: the two tell one sign-in from another, and one read back without its own would
/// be sent again after a refusal. Asked on the window's thread, it reads and asks off it.</summary>
/// <param name="stateFolder">The state folder the servers are read from where <paramref name="document"/> gives none. Both
/// are asked for at each use: a window has its session, and this, before its state.</param>
/// <param name="document">The person's window's document; null in a Passenger nobody sees, which writes none and keeps a sign-in
/// made in it until it ends.</param>
public sealed class TfvcAccounts(Func<string> stateFolder, Func<StateDocument<TfvcServersState>?> document)
{
    /// <summary>The service the credential store keeps tokens and passwords under.</summary>
    public const string CredentialService = "Passenger TFVC";

    /// <summary>How the services name whoever signed in.</summary>
    internal const string Asker = ".";

    /// <summary>The servers as a sign-in made in a Passenger nobody sees left them.</summary>
    private TfvcServersState? held;

    /// <summary>What servers made of the sign-ins, one for the process as each refusal counts toward locking an account: the
    /// person's Passengers share them in the state folder, where a Passenger nobody sees reads them and writes only on a
    /// state of its own.</summary>
    public static TfvcSignIns SignIns { get; } =
        new(Path.Combine(StateStore.DefaultRoot, "tfvc", "sign-ins"), keeps: !PassengerApp.ShowsNoWindow || StateStore.NamedApart is not null);

    /// <summary>A sign-in was taken or forgotten, or a refused one may go again: what is connected to a server connects anew.
    /// Raised on the window's thread, for the whole process.</summary>
    public static event EventHandler? Changed;

    /// <summary>The servers signed in to; a Passenger nobody sees reads them each time, as the person's writes them.</summary>
    public async Task<TfvcServersState> ServersAsync()
    {
        UiThread.Check();
        if (document() is { } kept)
        {
            return await kept.ValueAsync();
        }
        string file = Path.Combine(stateFolder(), StateStore.TfvcServersFile);
        return held ?? await BackgroundWork.Run(() => StateDocument<TfvcServersState>.KeptUnwritten(file)) ?? new TfvcServersState();
    }

    /// <summary>A connection to a collection by the person's sign-in, for what is shown of <paramref name="folder"/>, which
    /// asks nothing while that is not trusted; null where they have not signed in there, or their token or password is no
    /// longer kept. It asks at the address they signed in at, and is the caller's to dispose and to make anew
    /// (<see cref="Changed"/>).</summary>
    /// <param name="id">The collection's own id, where it is known.</param>
    public async Task<TfvcConnection?> ConnectionAsync(string folder, Uri collection, Guid? id = null) =>
        (await ServersAsync()).Of(collection, id) is not (Uri address, TfvcKnownServer known) ? null
            : await BackgroundWork.Run(() => Kept(address, known) is { } credentials ? Connection(address, credentials, () => WorkspaceTrust.Trusts(folder), known.OverHttp) : null);

    /// <summary>Signs in to a collection once, as the person asks, and asks for their workspaces of this computer; then keeps
    /// how, and the <paramref name="secret"/> in the credential store in place of the sign-in before. A <see cref="TfvcFailure"/>
    /// of either is thrown, nothing kept.</summary>
    /// <param name="overHttp">Whether they agreed to a Windows sign-in going there over plain http.</param>
    public async Task<TfvcSignedIn> SignInAsync(Uri collection, TfvcSignInWay way, string account, string secret, bool overHttp, CancellationToken cancel)
    {
        Uri address = TfvcServersState.Address(collection);
        DateTimeOffset saved = DateTimeOffset.UtcNow;
        TfvcKnownServer known = await BackgroundWork.Run(async () =>
        {
            using TfvcConnection connection = Connection(address, Made(way, account, secret, saved), () => true, overHttp);
            TfvcServer server = await TfvcServer.ConnectAsync(connection, cancel).ConfigureAwait(false);
            List<WorkspaceInfo> here = await server.WorkspacesAsync(Asker, TfvcServer.Computer, cancel).ConfigureAwait(false);
            return new TfvcKnownServer
            {
                Way = way,
                Account = account,
                Chosen = saved,
                OverHttp = overHttp,
                Instance = server.InstanceId,
                User = server.User.Name is { Length: > 0 } name ? name : server.User.Account,
                Workspaces = Listed(here),
            }.Clamped();
        }, cancel);
        string? before = (await ServersAsync()).Of(address) is (Uri at, TfvcKnownServer was) ? SecretOf(at, was) : null;
        string? now = SecretOf(address, known);
        cancel.ThrowIfCancellationRequested();
        bool lasts = now is null || await BackgroundWork.Run(() => SystemCredentials.Store(CredentialService, now, $"{Moment(saved)}\n{secret}") && SystemCredentials.Kept, CancellationToken.None);
        // The system may have asked the person first, who left the sign-in meanwhile; one kept by this name before is replaced.
        if (cancel.IsCancellationRequested && now is not null && now != before)
        {
            await ForgetUnusedAsync(now, await ServersAsync());
            cancel.ThrowIfCancellationRequested();
        }
        await SetAsync(servers => servers.With(address, known), before);
        return new TfvcSignedIn(address, known, lasts);
    }

    /// <summary>Keeps the workspaces a server says it has of this computer, in place of those it listed at the sign-in: the
    /// sign-in is the same, so nothing connects anew.</summary>
    internal async Task ListedAsync(Uri collection, IReadOnlyList<WorkspaceInfo> here)
    {
        TfvcServersState servers = await ServersAsync();
        if (servers.Of(collection) is (Uri address, TfvcKnownServer known))
        {
            Keep(servers.With(address, (known with { Workspaces = Listed(here) }).Clamped()));
        }
    }

    private static IReadOnlyList<TfvcListedWorkspace> Listed(IReadOnlyList<WorkspaceInfo> here) =>
        [.. here.Select(w => new TfvcListedWorkspace(w.Name, w.Owner, w.OwnerShown, w.Computer, w.Local, [.. w.Folders.Select(f => f.Local).OfType<string>()]))];

    /// <summary>Forgets how the person signed in to a collection, and the token or password where no other uses it.</summary>
    public async Task ForgetAsync(Uri collection)
    {
        if ((await ServersAsync()).Of(collection) is (Uri address, TfvcKnownServer known))
        {
            await SetAsync(servers => servers.Without(address), SecretOf(address, known));
        }
    }

    /// <summary>Lets each server signed in to be asked again by a sign-in it refused, as the person asks; how many there are.</summary>
    public async Task<int> TryAgainAsync(CancellationToken cancel = default)
    {
        string[] servers = [.. (await ServersAsync()).Servers.Keys];
        await BackgroundWork.Run(async () =>
        {
            foreach (string server in servers)
            {
                // The person's own account stands for any: what a server refused is forgotten whole, and nothing is sent.
                using TfvcConnection any = Connection(new Uri(server), TfvcCredentials.Own(default), () => false, overHttp: false);
                await any.TryAgainAsync(cancel).ConfigureAwait(false);
            }
        }, cancel);
        Changed?.Invoke(this, EventArgs.Empty);
        return servers.Length;
    }

    /// <summary>Keeps the servers as changed, and forgets a secret (<paramref name="before"/>) none of them uses any more.</summary>
    private async Task SetAsync(Func<TfvcServersState, TfvcServersState> change, string? before)
    {
        TfvcServersState servers = change(await ServersAsync());
        Keep(servers);
        if (before is not null)
        {
            await ForgetUnusedAsync(before, servers);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static Task ForgetUnusedAsync(string secret, TfvcServersState servers) => servers.Servers.Any(server => SecretOf(new Uri(server.Key), server.Value) == secret) ? Task.CompletedTask
        : BackgroundWork.Run(() => SystemCredentials.Forget(CredentialService, secret), CancellationToken.None);

    private void Keep(TfvcServersState servers)
    {
        if (document() is { } kept)
        {
            kept.Set(servers);
        }
        else
        {
            held = servers;
        }
    }

    /// <summary>What the credential store keeps a server's secret by: a token by its collection, which it is made for, and a
    /// password by its account and the whole server, which counts its refusals; null where nothing is kept. In one case, as
    /// Windows' store and the servers tell none apart.</summary>
    internal static string? SecretOf(Uri address, TfvcKnownServer known) => known.Way switch
    {
        TfvcSignInWay.Token => address.AbsoluteUri.ToUpperInvariant(),
        TfvcSignInWay.Account => $"{known.Account} {address.Authority}".ToUpperInvariant(),
        _ => null,
    };

    private static TfvcCredentials? Kept(Uri address, TfvcKnownServer known)
    {
        if (SecretOf(address, known) is not { } name)
        {
            return TfvcCredentials.Own(known.Chosen);
        }
        return SystemCredentials.Read(CredentialService, name)?.Split('\n', 2) is [{ } moment, { } secret]
            && DateTimeOffset.TryParseExact(moment, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset saved)
                ? Made(known.Way, known.Account, secret, saved) : null;
    }

    private static TfvcCredentials Made(TfvcSignInWay way, string account, string secret, DateTimeOffset saved)
    {
        Containers.ContainerSecrets.Mark(secret);
        return way switch
        {
            TfvcSignInWay.Token => TfvcCredentials.Token(secret, saved),
            TfvcSignInWay.Account => TfvcCredentials.Account(account, secret, saved),
            _ => TfvcCredentials.Own(saved),
        };
    }

    private static string Moment(DateTimeOffset saved) => saved.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>A connection whose server is asked to say why it refuses in the language Passenger is read in.</summary>
    private static TfvcConnection Connection(Uri address, TfvcCredentials credentials, Func<bool> trusted, bool overHttp) =>
        new(address, credentials, SignIns, trusted, overHttp, UiLanguage.InForce.Letters.Name is { Length: > 0 } language ? language : null);
}

/// <summary>A sign-in to a TFVC server that was taken: the collection's address and the server as kept, and whether its token
/// or password outlasts this session (<paramref name="Lasts"/>).</summary>
public sealed record TfvcSignedIn(Uri Collection, TfvcKnownServer Server, bool Lasts);

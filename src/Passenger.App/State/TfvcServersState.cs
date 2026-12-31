using System.Text.Json.Nodes;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.App.State;

/// <summary>What the person signs in to a TFVC server by: a personal access token, a Windows account's name and password,
/// or the account they are signed in to this computer with; none for a way this build doesn't know.</summary>
public enum TfvcSignInWay
{
    None,
    Token,
    Account,
    Own,
}

/// <summary>The TFVC servers the person signed in to, in the store's tfvcServers.json, each by its collection's address
/// (<see cref="Address"/>): the only ones Passenger asks, whichever a workspace names. No secret is in it
/// (<see cref="Vcs.TfvcAccounts"/>).</summary>
public sealed record TfvcServersState : IStateDocument<TfvcServersState>
{
    public IReadOnlyDictionary<string, TfvcKnownServer> Servers { get; init; } = new Dictionary<string, TfvcKnownServer>();

    public static IReadOnlyList<Action<JsonObject>> Upgrades { get; } = [StateStore.Unversioned];

    public TfvcServersState Clamped() => this with
    {
        Servers = (Servers ?? new Dictionary<string, TfvcKnownServer>())
            .Where(server => server.Value is { Way: TfvcSignInWay.Token or TfvcSignInWay.Account or TfvcSignInWay.Own })
            .Select(server => (Address: WebAddress.Of(server.Key), Known: server.Value.Clamped()))
            .Where(server => server.Address is not null && server.Known is not { Way: TfvcSignInWay.Account, Account.Length: 0 })
            .Select(server => (Address(server.Address!).AbsoluteUri, server.Known))
            .DistinctBy(server => server.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(server => server.AbsoluteUri, server => server.Known),
    };

    /// <summary>A collection's address as it is kept: where it is alone, ending in a slash, with no name or password
    /// written in it.</summary>
    public static Uri Address(Uri collection) =>
        WebAddress.Folder(new Uri(collection.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)));

    /// <summary>The server of a collection and the address the person signed in to it at, or null where they have not: found
    /// by the collection's own <paramref name="id"/> where that is known, as one is reached at several addresses.</summary>
    public (Uri Address, TfvcKnownServer Server)? Of(Uri collection, Guid? id = null)
    {
        string address = Address(collection).AbsoluteUri;
        return Servers.Where(server => server.Value.Instance == id || server.Key.Equals(address, StringComparison.OrdinalIgnoreCase))
            .OrderBy(server => server.Value.Instance != id)
            .Select(server => ((Uri, TfvcKnownServer)?)(new Uri(server.Key), server.Value)).FirstOrDefault();
    }

    /// <summary>A workspace as it was found, by the address its server was signed in to at and with the collection's own id,
    /// so one found twice is known as one.</summary>
    public KnownWorkspace Known(KnownWorkspace found) => Of(found.Collection, found.Id) is not (Uri address, TfvcKnownServer server) ? found
        : found with { Collection = address, Id = found.Id ?? (server.Instance == Guid.Empty ? null : server.Instance) };

    /// <summary>These with a collection's server as it was signed in to. The person's own account is one for all of a server's
    /// collections, as a password is, so a refusal of it by one is known of the others: each has it as last chosen.</summary>
    public TfvcServersState With(Uri collection, TfvcKnownServer server) => this with
    {
        Servers = new Dictionary<string, TfvcKnownServer>(Without(collection).Servers.Select(other =>
            server.Way == TfvcSignInWay.Own && other.Value.Way == TfvcSignInWay.Own && IsOn(other.Key, collection) ? new(other.Key, other.Value with { Chosen = server.Chosen }) : other))
        {
            [Address(collection).AbsoluteUri] = server,
        },
    };

    public TfvcServersState Without(Uri collection)
    {
        string address = Address(collection).AbsoluteUri;
        return this with { Servers = Servers.Where(server => !server.Key.Equals(address, StringComparison.OrdinalIgnoreCase)).ToDictionary() };
    }

    /// <summary>Whether the person agreed that their Windows sign-in goes to a server over plain http, for any collection of its.</summary>
    public bool AgreedOverHttp(Uri collection) => Servers.Any(server => server.Value.OverHttp && IsOn(server.Key, collection));

    private static bool IsOn(string address, Uri collection) =>
        new Uri(address).GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) == collection.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    /// <summary>The workspaces the servers listed for this computer, so a folder's is found where no other program wrote it
    /// down (<see cref="KnownWorkspaces"/>).</summary>
    public IReadOnlyList<KnownWorkspace> Workspaces() => [.. Servers.SelectMany(server => server.Value.Workspaces
        .Where(workspace => workspace.Computer.Equals(TfvcServer.Computer, StringComparison.OrdinalIgnoreCase))
        .Select(workspace => new KnownWorkspace(new Uri(server.Key), server.Value.Instance == Guid.Empty ? null : server.Value.Instance,
            new WorkspaceName(workspace.Name, workspace.Owner), workspace.OwnerShown, workspace.Computer, workspace.Local, workspace.Folders)))];
}

/// <summary>A TFVC server as the person last signed in to it, and what it said of itself then.</summary>
public sealed record TfvcKnownServer
{
    public TfvcSignInWay Way { get; init; }

    /// <summary>The Windows account's name as typed; empty for another way.</summary>
    public string Account { get; init; } = string.Empty;

    /// <summary>When the person chose to sign in by their own account, which tells that from an earlier one the server refused;
    /// a token or password has its moment beside it in the credential store.</summary>
    public DateTimeOffset Chosen { get; init; }

    /// <summary>Whether the person agreed to their Windows sign-in going there over plain http, which no token does.</summary>
    public bool OverHttp { get; init; }

    /// <summary>The collection's own id, the same whatever address reaches it.</summary>
    public Guid Instance { get; init; }

    /// <summary>Who the server took the sign-in to be, as a person reads it.</summary>
    public string User { get; init; } = string.Empty;

    /// <summary>The person's workspaces of this computer, as the server listed them at the sign-in.</summary>
    public IReadOnlyList<TfvcListedWorkspace> Workspaces { get; init; } = [];

    public TfvcKnownServer Clamped() => this with
    {
        Account = Way == TfvcSignInWay.Account ? Account?.Trim() ?? string.Empty : string.Empty,
        Chosen = Way == TfvcSignInWay.Own ? Chosen : default,
        OverHttp = OverHttp && Way != TfvcSignInWay.Token,
        User = User ?? string.Empty,
        Workspaces = [.. (Workspaces ?? []).Where(w => w is { Name.Length: > 0, Owner.Length: > 0, Computer.Length: > 0 }).Select(w => w with
        {
            OwnerShown = w.OwnerShown is { Length: > 0 } shown ? shown : w.Owner,
            Folders = [.. (w.Folders ?? []).Where(f => f is { Length: > 0 } && Path.IsPathFullyQualified(f)).Distinct(PathNames.Comparer)],
        })],
    };
}

/// <summary>A workspace as its server listed it: its owner as requests name them and as a person reads it, whether this
/// computer keeps what it has (<paramref name="Local"/>), and the folders mapped here.</summary>
public sealed record TfvcListedWorkspace(string Name, string Owner, string OwnerShown, string Computer, bool Local, IReadOnlyList<string> Folders);

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What signs in to a TFVC server: a personal access token, a Windows account, or the person's own. Told apart by
/// kind, account and when it was saved (<see cref="Who"/>), so one saved again after a refusal is tried again; nothing here
/// says the secret.</summary>
public sealed class TfvcCredentials
{
    private readonly AuthenticationHeaderValue? token;
    private readonly NetworkCredential? account;

    private TfvcCredentials(string who, AuthenticationHeaderValue? token, NetworkCredential? account)
    {
        Who = who;
        this.token = token;
        this.account = account;
    }

    /// <summary>The account the person is signed in to this machine or its domain with, as they chose it at a moment.</summary>
    public static TfvcCredentials Own(DateTimeOffset chosen) => new($"own\n{Moment(chosen)}", null, CredentialCache.DefaultNetworkCredentials);

    /// <summary>A personal access token, as saved at a moment.</summary>
    public static TfvcCredentials Token(string token, DateTimeOffset saved) => new($"token\n{Moment(saved)}",
        new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token))), null);

    /// <summary>A Windows account by name (<c>DOMAIN\jane</c>, <c>jane@example.com</c>) and password, as saved at a moment:
    /// the same one however its name's case is typed, as the servers tell none apart.</summary>
    public static TfvcCredentials Account(string name, string password, DateTimeOffset saved)
    {
        int domain = name.IndexOf('\\', StringComparison.Ordinal);
        return new TfvcCredentials($"account\n{name.ToUpperInvariant()}\n{Moment(saved)}", null,
            domain < 0 ? new NetworkCredential(name, password) : new NetworkCredential(name[(domain + 1)..], password, name[..domain]));
    }

    /// <summary>Which credentials these are, with nothing secret in it.</summary>
    internal string Who { get; }

    /// <summary>Whether these are the person's own account.</summary>
    internal bool IsOwn => account == CredentialCache.DefaultNetworkCredentials;

    /// <summary>The token as a request carries it, or null for an account.</summary>
    internal AuthenticationHeaderValue? Header => token;

    /// <summary>The account, or null for a token.</summary>
    internal NetworkCredential? Network => account;

    private static string Moment(DateTimeOffset saved) => saved.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

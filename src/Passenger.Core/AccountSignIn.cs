using System.Net;
using System.Net.Http.Headers;

namespace Passenger.Core;

/// <summary>What an account came to at a host: the client it signed in with, kept for what is asked of the host next, and
/// the host's answer; or neither, and whether the host refused the account (<see cref="Refused"/>) or was never sent it, as
/// where this machine has no Kerberos ticket or lacks what NTLM needs.</summary>
public sealed record AccountAnswer(HttpClient? Client, HttpResponseMessage? Answer, bool Refused);

/// <summary>An account signed in to a host by Negotiate or NTLM. The account is held for the host's own address alone,
/// wherever it sends a request on to, and one sign-in never sends a wrong password twice.</summary>
public static class AccountSignIn
{
    /// <summary>How far the last request of a sign-in went, as its Authorization says.</summary>
    private enum Sent
    {
        Nothing,

        /// <summary>A ticket another machine gave for the account, its password right by that.</summary>
        Ticket,

        /// <summary>NTLM's third message, which a host counts as a logon.</summary>
        Password,
    }

    /// <summary>The ways an account signs in, in the order they are tried.</summary>
    private static readonly string[] Known = ["Negotiate", "NTLM"];

    /// <summary>The ways an account may sign in that an answer asks for (its WWW-Authenticate).</summary>
    public static string[] Ways(HttpResponseMessage response) =>
        [.. Known.Where(way => response.Headers.WwwAuthenticate.Any(asked => asked.Scheme.Equals(way, StringComparison.OrdinalIgnoreCase)))];

    /// <summary>Whether a request went with the account, by a ticket or a password.</summary>
    public static bool Went(HttpRequestMessage? request) => Of(request?.Headers.Authorization) != Sent.Nothing;

    /// <summary>Whether a request went with the account's password, which a host counts as a logon.</summary>
    public static bool WentWithPassword(HttpRequestMessage request) => Of(request.Headers.Authorization) == Sent.Password;

    /// <summary>What <paramref name="send"/> is answered through a client <paramref name="making"/> gives, holding the account
    /// for <paramref name="host"/> by each of <paramref name="ways"/> in turn, until an answer is none
    /// <paramref name="refuses"/> says is a refusal; the next way is tried only where no password went by the one before.</summary>
    public static async Task<AccountAnswer> TryAsync(Uri host, NetworkCredential account, IReadOnlyList<string> ways, Func<CredentialCache, HttpClient> making,
        Func<HttpClient, Task<HttpResponseMessage>> send, Func<HttpResponseMessage, bool> refuses)
    {
        bool refused = false;
        // Windows' own Negotiate goes on to NTLM; elsewhere each is asked for by itself.
        foreach (string[] tried in OperatingSystem.IsWindows() && ways.Count > 0 ? [[.. ways]] : ways.Select(way => new[] { way }))
        {
            CredentialCache held = new();
            foreach (string way in tried)
            {
                held.Add(new Uri(host.GetLeftPart(UriPartial.Authority)), way, account);
            }
            HttpClient? client = making(held);
            try
            {
                HttpResponseMessage answered = await send(client).ConfigureAwait(false);
                if (!refuses(answered))
                {
                    AccountAnswer signed = new(client, answered, Refused: false);
                    client = null;
                    return signed;
                }
                Sent sent = Of(answered.RequestMessage?.Headers.Authorization);
                answered.Dispose();
                refused |= sent != Sent.Nothing;
                if (sent == Sent.Password)
                {
                    break;
                }
            }
            finally
            {
                client?.Dispose();
            }
        }
        return new AccountAnswer(null, null, refused);
    }

    /// <summary>Read from NTLM's own messages, alone or inside Negotiate's: its first asks for a challenge and names nobody.</summary>
    private static Sent Of(AuthenticationHeaderValue? authorization)
    {
        if (authorization?.Parameter is not { Length: > 0 } token)
        {
            return Sent.Nothing;
        }
        byte[] message = new byte[token.Length];
        if (!Convert.TryFromBase64String(token, message, out int length))
        {
            return Sent.Password;
        }
        ReadOnlySpan<byte> read = message.AsSpan(0, length);
        ReadOnlySpan<byte> mark = "NTLMSSP\0"u8;
        int at = read.IndexOf(mark);
        return at < 0 ? Sent.Ticket : at + mark.Length < read.Length && read[at + mark.Length] == 1 ? Sent.Nothing : Sent.Password;
    }
}

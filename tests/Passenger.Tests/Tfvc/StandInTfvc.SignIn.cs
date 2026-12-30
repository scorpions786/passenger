using System.Buffers.Binary;
using System.Text;

namespace Passenger.Tests.Tfvc;

/// <summary>Signing in, and how a request that isn't signed in is answered.</summary>
public sealed partial class StandInTfvc
{
    private const string SignInPage = "/_signin";

    private readonly HashSet<int> signed = [];
    private StandInSignIn signIn;
    private int logOns;
    private int failedLogOns;

    /// <summary>Who may ask; changed, every connection signed in so far is so no more.</summary>
    public StandInSignIn SignIn
    {
        get
        {
            lock (gate)
            {
                return signIn;
            }
        }
        set
        {
            lock (gate)
            {
                signIn = value;
                signed.Clear();
            }
        }
    }

    /// <summary>How a request not signed in, or refused, is answered.</summary>
    public StandInRefusal Refusal { get; set; }

    /// <summary>Every complete logon tried, as an account's lock counts them: a Basic header, or NTLM's third message.</summary>
    public int LogOns => Volatile.Read(ref logOns);

    /// <summary>The logons tried that were refused.</summary>
    public int FailedLogOns => Volatile.Read(ref failedLogOns);

    /// <summary>The unique name of who asks, as the server knows them.</summary>
    private string SignedInUser => signIn.Person ?? options.User;

    /// <summary>The answer to a request that isn't signed in; null when it is.</summary>
    private Reply? Unsigned(StandInHttp.Exchange exchange)
    {
        if (exchange.Path.StartsWith(SignInPage, StringComparison.Ordinal))
        {
            return new Reply(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(PageText));
        }
        lock (gate)
        {
            string[] given = exchange.Header("Authorization")?.Split(' ', 2) ?? [];
            if (given is ["Basic", ..])
            {
                logOns++;
                string[] named = Encoding.UTF8.GetString(Token(given[^1])).Split(':', 2);
                if (named.Length != 2)
                {
                    malformed.Add("an Authorization header of the kind Basic that is no Base64 of a name, a colon and a password");
                    return Failed();
                }
                return signIn.IsAnyone || signIn.Secret == named[1] ? null : Failed();
            }
            if (given is [{ } way, { } token] && signIn.Person is not null && signIn.Ways.Contains(way, StringComparer.Ordinal))
            {
                return Ntlm(way, Token(token), exchange.Connection);
            }
            return signIn.IsAnyone || signed.Contains(exchange.Connection) ? null : Refused();
        }
    }

    /// <summary>A leg of NTLM: its first message gets the challenge, its third is a logon. The password can't be held to
    /// anything, as only its answer to the challenge comes: a logon is refused by its name.</summary>
    private Reply? Ntlm(string way, byte[] message, int connection)
    {
        int at = message.AsSpan().IndexOf("NTLMSSP\0"u8);
        byte[] ntlm = at < 0 ? [] : message[at..];
        if (ntlm.Length > 16 && ntlm[8] == 1)
        {
            return new Reply(401, null, [], $"WWW-Authenticate: {way} {Convert.ToBase64String(at > 0 ? Wrapped(Challenge(ntlm)) : Challenge(ntlm))}\r\n");
        }
        if (at < 0 && message.Length > 0)
        {
            // Another way of Negotiate's, Kerberos, which this server hasn't.
            return Refused();
        }
        if (ntlm.Length < 64 || ntlm[8] != 3 || !Holds(ntlm, 28) || !Holds(ntlm, 36))
        {
            malformed.Add($"an Authorization header of the kind {way} that is no message a client sends in NTLM");
            return Refused();
        }
        logOns++;
        if (!string.Equals($@"{Field(ntlm, 28)}\{Field(ntlm, 36)}", signIn.Person, StringComparison.OrdinalIgnoreCase))
        {
            return Failed();
        }
        signed.Add(connection);
        return null;
    }

    /// <summary>What a header holds in Base64; empty where it is none.</summary>
    private static byte[] Token(string text)
    {
        byte[] bytes = new byte[text.Length];
        return Convert.TryFromBase64String(text, bytes, out int length) ? bytes[..length] : [];
    }

    private Reply Failed()
    {
        failedLogOns++;
        return Refused() with { IsLogOn = true };
    }

    private Reply Refused()
    {
        string page = $"{http.Root}{SignInPage}";
        string realm = Uri.EscapeDataString(Collection.AbsoluteUri);
        string federated = $"X-TFS-FedAuthRealm: {realm}\r\nX-TFS-FedAuthIssuer: {Uri.EscapeDataString(page)}\r\nX-TFS-FedAuthRedirect: {page}?realm={realm}\r\n";
        string ways = string.Concat(signIn.Ways.Select(way => $"WWW-Authenticate: {way}\r\n"));
        byte[] html = Encoding.UTF8.GetBytes(PageText);
        return Refusal switch
        {
            StandInRefusal.Challenge => new Reply(401, "text/html; charset=utf-8", html, ways),
            StandInRefusal.ChallengeWithPage => new Reply(401, "text/html; charset=utf-8", html, ways + federated),
            StandInRefusal.Redirect => new Reply(302, "text/html; charset=utf-8", html, $"Location: {page}?realm={realm}\r\n{federated}"),
            StandInRefusal.PageAsNonAuthoritative => new Reply(203, "text/html; charset=utf-8", html, federated),
            _ => new Reply(200, "text/html; charset=utf-8", html, federated),
        };
    }

    private static string PageText => "<!DOCTYPE html><html><head><title>Sign in</title></head><body><form method=\"post\"><input name=\"login\"></form></body></html>";

    /// <summary>Whether a message is long enough for the text whose length and offset stand at a place.</summary>
    private static bool Holds(byte[] message, int at) => BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(at + 4)) + (long)BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(at)) <= message.Length;

    /// <summary>One of an NTLM message's texts, by where its length and offset stand.</summary>
    private static string Field(byte[] message, int at) =>
        Encoding.Unicode.GetString(message, (int)BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(at + 4)), BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(at)));

    /// <summary>A challenge in Negotiate's own answer (RFC 4178's NegTokenResp): the sign-in goes on, by NTLM.</summary>
    private static byte[] Wrapped(byte[] challenge)
    {
        byte[] goesOn = [0xA0, 3, 0x0A, 1, 1];
        byte[] byNtlm = [0xA1, 12, 6, 10, 0x2B, 6, 1, 4, 1, 0x82, 0x37, 2, 2, 10];
        return Part(0xA1, Part(0x30, [.. goesOn, .. byNtlm, .. Part(0xA2, Part(4, challenge))]));

        static byte[] Part(byte tag, byte[] holds) => holds.Length < 128 ? [tag, (byte)holds.Length, .. holds] : [tag, 0x82, (byte)(holds.Length >> 8), (byte)holds.Length, .. holds];
    }

    /// <summary>NTLM's second message for a first: what it asked for granted, with a challenge and the names of a server.</summary>
    private static byte[] Challenge(byte[] first)
    {
        const int Head = 56;
        byte[] target = Encoding.Unicode.GetBytes("CORP");
        byte[] server = Encoding.Unicode.GetBytes("TFS");
        byte[] info = [2, 0, (byte)target.Length, 0, .. target, 1, 0, (byte)server.Length, 0, .. server, 0, 0, 0, 0];
        byte[] message = new byte[Head + target.Length + info.Length];
        "NTLMSSP\0"u8.CopyTo(message);
        Span<byte> head = message;
        BinaryPrimitives.WriteInt32LittleEndian(head[8..], 2);
        Place(head[12..], target.Length, Head);
        // The client's flags, with a server's names as the target.
        BinaryPrimitives.WriteUInt32LittleEndian(head[20..], BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(12)) | 0x00820004);
        "passenge"u8.CopyTo(head[24..]);
        Place(head[40..], info.Length, Head + target.Length);
        "\x0A\0\x61\x4A\0\0\0\x0F"u8.CopyTo(head[48..]);
        target.CopyTo(head[Head..]);
        info.CopyTo(head[(Head + target.Length)..]);
        return message;

        static void Place(Span<byte> field, int length, int offset)
        {
            BinaryPrimitives.WriteInt16LittleEndian(field, (short)length);
            BinaryPrimitives.WriteInt16LittleEndian(field[2..], (short)length);
            BinaryPrimitives.WriteInt32LittleEndian(field[4..], offset);
        }
    }
}

/// <summary>Who a <see cref="StandInTfvc"/> lets ask, and how they sign in.</summary>
public sealed record StandInSignIn
{
    private StandInSignIn()
    {
    }

    /// <summary>Everyone, signed in or not.</summary>
    public static StandInSignIn Anyone { get; } = new();

    internal bool IsAnyone => Secret is null && Person is null;

    internal string? Secret { get; private init; }

    internal string? Person { get; private init; }

    /// <summary>What a refusal says one may sign in by: each a WWW-Authenticate of its own.</summary>
    internal IReadOnlyList<string> Ways { get; private init; } = [];

    /// <summary>A personal access token, taken over Basic with any user name.</summary>
    public static StandInSignIn Token(string token) => new() { Secret = token, Ways = ["Basic realm=\"tfs\""] };

    /// <summary>An account, "CORP\anna", over NTLM on a connection kept alive: by the ways given, else Negotiate and NTLM.</summary>
    public static StandInSignIn Account(string domainAndUser, params string[] ways)
    {
        if (ways.Except(["Negotiate", "NTLM"], StringComparer.Ordinal).Any())
        {
            throw new ArgumentException($"An account signs in by Negotiate or NTLM, not {string.Join(", ", ways)}", nameof(ways));
        }
        return new() { Person = domainAndUser, Ways = ways is [] ? ["Negotiate", "NTLM"] : ways };
    }
}

/// <summary>How a <see cref="StandInTfvc"/> answers a request that isn't signed in.</summary>
public enum StandInRefusal
{
    /// <summary>401 with the ways to sign in.</summary>
    Challenge,

    /// <summary>401 with the ways, and the headers that name the page to sign in on.</summary>
    ChallengeWithPage,

    /// <summary>302 to the page, with the same headers.</summary>
    Redirect,

    /// <summary>203 with the page itself, as if it were the answer, and the same headers.</summary>
    PageAsNonAuthoritative,

    /// <summary>200 with the page itself and the same headers.</summary>
    Page,
}

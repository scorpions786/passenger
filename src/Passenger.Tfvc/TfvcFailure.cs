using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What kept a TFVC server from doing what it was asked, for what the window does about it.</summary>
public enum TfvcFailureKind
{
    /// <summary>The folder is not trusted, so nothing was asked.</summary>
    Untrusted,

    /// <summary>The sign-in is one Passenger never sends over plain http.</summary>
    PlainHttp,

    /// <summary>An account goes over plain http only once the person agreed to it for this server.</summary>
    PlainHttpUnagreed,

    /// <summary>The server refused the sign-in, now or before, and it is sent no more until the person changes it or asks
    /// again; or there is none.</summary>
    SignInRefused,

    /// <summary>This machine can make none of the sign-ins the server takes.</summary>
    NoWayToSignIn,

    /// <summary>The account is known and may not do this.</summary>
    Denied,

    /// <summary>There is no TFVC at the address.</summary>
    NoTfvc,

    /// <summary>The server is older than the services Passenger speaks.</summary>
    TooOld,

    /// <summary>The server names another address, where the sign-in does not go.</summary>
    Elsewhere,

    /// <summary>The server could not be reached, or is not up.</summary>
    Unavailable,

    /// <summary>The server asks for a longer wait than is waited.</summary>
    Busy,

    /// <summary>The answer broke off, or none came.</summary>
    Lost,

    /// <summary>The server refused the request itself (<see cref="TfvcFailure.Fault"/>).</summary>
    Fault,

    /// <summary>The answer is none Passenger reads.</summary>
    NotUnderstood,

    /// <summary>What was asked holds a character no request can carry.</summary>
    Unwritable,

    /// <summary>A file came otherwise than the server's checksum of it.</summary>
    Damaged,

    /// <summary>The content was destroyed at the server, which has the version still and nothing to bring for it.</summary>
    Destroyed,

    /// <summary>What was asked for by the last reading of a workspace is no longer so: it is to be read again.</summary>
    Outdated,
}

/// <summary>A refusal in a server's own words: its exception's name (<see cref="Code"/>), which tells one from another
/// whatever language the message is in, and what it says beside (a gated check-in's shelveset and builds), by name.</summary>
public sealed record TfvcFault(string Code, string Message, IReadOnlyDictionary<string, object?> Properties);

/// <summary>What a TFVC server was asked and did not do, why said in each reader's language.</summary>
public sealed class TfvcFailure(TfvcFailureKind kind, Words why, Exception? inner = null) : Exception(null, inner), IWordedFailure
{
    public TfvcFailureKind Kind { get; } = kind;

    /// <summary>Why, and where <see cref="MayHaveRun"/> that too.</summary>
    public Words Why => MayHaveRun ? TfvcWords.MayBeDone(why) : why;

    public override string Message => Why.English;

    /// <summary>The server's own refusal, where it gave one.</summary>
    public TfvcFault? Fault { get; init; }

    /// <summary>Whether the server has no such workspace: renamed or deleted since it was found.</summary>
    public bool NoWorkspace => Fault?.Code == "WorkspaceNotFoundException";

    /// <summary>How long the server asks to be left alone.</summary>
    public TimeSpan? Wait { get; init; }

    /// <summary>Whether what would change something may have been done for all that, as where only the answer was lost: ask
    /// the server how things stand before asking it again.</summary>
    public bool MayHaveRun { get; init; }

    /// <summary>The same for a request that was never sent for it, so nothing of that may be done.</summary>
    internal TfvcFailure Unsent() => new(Kind, why, InnerException) { Fault = Fault, Wait = Wait };
}

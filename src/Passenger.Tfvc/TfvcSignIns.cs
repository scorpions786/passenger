using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What TFVC servers made of the sign-ins sent them, one for the process: a refused one is kept in
/// <paramref name="folder"/> too, a file per server, so no other Passenger and no later start sends a password the server
/// has refused, which a domain counts toward locking the account out. A file names nobody: its lines are hashes and
/// moments. Kept in memory alone where the folder is null or takes no writes, or without <paramref name="keeps"/>, which
/// reads what others keep there and writes nothing.</summary>
public sealed class TfvcSignIns(string? folder, bool keeps = true)
{
    /// <summary>How many digits of its hash stand for a sign-in in a file.</summary>
    private const int Digits = 32;

    /// <summary>What the file beside a server's ends in that holds each sign-in's last attempt whose outcome never came.</summary>
    private const string Lost = ".lost";

    private readonly HostSignIns held = new();

    /// <summary>The refusals a file holds, which the file then has the say of: a line gone from it was forgotten by another Passenger.</summary>
    private readonly ConcurrentDictionary<(string Server, string Who), bool> kept = [];

    /// <summary>What a server's file held as a person's trying again overruled it and it could not be deleted; null until it
    /// is read, where it could not be then either.</summary>
    private readonly ConcurrentDictionary<string, string?> overruled = [];

    /// <summary>How each sign-in's last attempt ended whose outcome never came: it may have been refused, so none goes again
    /// but as the person asks (<see cref="SendAgain"/>), whichever connection sent it.</summary>
    private readonly ConcurrentDictionary<(string Server, string Who), TfvcFailure> unheard = [];

    /// <summary>Forgets what a server refused, so its sign-in is tried again.</summary>
    internal async Task ForgetAsync(Uri server, CancellationToken cancel)
    {
        using IDisposable turn = await TurnAsync(server, cancel).ConfigureAwait(false);
        held.Forget(server);
        foreach ((string Server, string Who) written in kept.Keys.Where(written => written.Server == server.AbsoluteUri))
        {
            kept.TryRemove(written, out _);
        }
        foreach ((string Server, string Who) lost in unheard.Keys.Where(lost => lost.Server == server.AbsoluteUri))
        {
            unheard.TryRemove(lost, out _);
        }
        if (FileOf(server) is not { } file)
        {
            return;
        }
        if (!keeps)
        {
            overruled[server.AbsoluteUri] = Tried(() => Read(file));
            return;
        }
        try
        {
            File.Delete(file);
            overruled.TryRemove(server.AbsoluteUri, out _);
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            overruled[server.AbsoluteUri] = Tried(() => Read(file));
            PassengerLog.Write($"TFVC: what was refused could not be removed, so other Passengers still take it as refused ({refused.Message})");
        }
    }

    /// <summary>What stands for the server's taking them this session (<see cref="HostSignIns.Took"/>), or null.</summary>
    internal HostTaking? Took(Uri server, string who) => held.Took(server, who);

    internal HostTaking Take(Uri server, string who, Uri collection, long sent) => held.Take(server, who, collection, sent);

    /// <summary>Lets a sign-in whose last attempt's outcome never came go again.</summary>
    internal void SendAgain(Uri server, string who) => unheard.TryRemove((server.AbsoluteUri, who), out _);

    /// <summary>A number for a request about to go with a sign-in (<see cref="HostSignIns.Moment"/>).</summary>
    internal long Moment() => held.Moment();

    /// <summary>Why a sign-in doesn't go now, as its last attempt's outcome never came; null where it may.</summary>
    internal TfvcFailure? WhyUnsent(Uri server, string who) => unheard.GetValueOrDefault((server.AbsoluteUri, who))?.Unsent();

    /// <summary>The last attempts whose outcome never came: one that is new once a request has its turn ended so while that
    /// waited, and the password may have been refused.</summary>
    internal UnheardSignIn Unheard(Uri server, string who) => new(unheard.GetValueOrDefault((server.AbsoluteUri, who)),
        FileOf(server, Lost) is { } file ? Tried(() => Read(file))?.Split('\n').FirstOrDefault(line => IsOf(line, who)) : null);

    /// <summary>Notes an attempt whose outcome never came, for every Passenger unless it was another's (<paramref name="beside"/>),
    /// in the server's turn. It is no refusal: the sign-in may be right.</summary>
    internal void NotHeard(Uri server, string who, TfvcFailure ended, bool beside = false)
    {
        unheard[(server.AbsoluteUri, who)] = ended;
        if (!beside && keeps && FileOf(server, Lost) is { } file)
        {
            Tried(() =>
            {
                AtomicFile.Write(file, Encoding.UTF8.GetBytes(string.Join('\n', (Read(file) ?? string.Empty).Split('\n').Where(line => !IsOf(line, who)).Prepend(Line(who)))));
                return true;
            });
        }
    }

    /// <summary>Whether the server refused them, this session or before, as this Passenger or another was told.</summary>
    internal bool Refused(Uri server, string who)
    {
        bool? told = FileOf(server) is { } file ? Tried(() => Said(server, file)?.Any(line => IsOf(line, who))) : null;
        if (told == false && kept.TryRemove((server.AbsoluteUri, who), out _))
        {
            held.Forget(server);
        }
        return told == true || held.Refused(server, who);
    }

    /// <summary>Refuses them from now on in this Passenger; <see cref="Keep"/> tells the others.</summary>
    internal void Refuse(Uri server, string who) => held.Refuse(server, who);

    /// <summary>As <see cref="Refuse(Uri, string)"/>, where what they went by still stands (<see cref="HostSignIns.Refuse(Uri, string, HostTaking, long)"/>).</summary>
    internal bool Refuse(Uri server, string who, HostTaking taking, long sent) => held.Refuse(server, who, taking, sent);

    /// <summary>Writes a refusal down where it still stands, in the server's turn.</summary>
    internal void Keep(Uri server, string who)
    {
        if (keeps && held.Refused(server, who) && FileOf(server) is { } file && Tried(() =>
            {
                // Before the new line, which is overruled by nobody: another Passenger may have overruled an older one.
                Overrule(server, Read(file));
                using FileStream appended = new(file, FileMode.Append, FileAccess.Write, FileShare.Read);
                appended.Write(Encoding.UTF8.GetBytes(Line(who) + "\n"));
                appended.Flush(flushToDisk: true);
                return true;
            }))
        {
            kept[(server.AbsoluteUri, who)] = true;
        }
    }

    /// <summary>The server's turn to sign in, once the request before has, in this Passenger and every other; held until disposed.</summary>
    internal async Task<IDisposable> TurnAsync(Uri server, CancellationToken cancel)
    {
        SemaphoreSlim turn = await held.TurnAsync(server, cancel).ConfigureAwait(false);
        try
        {
            return new Turn(turn, await LockAsync(server, cancel).ConfigureAwait(false));
        }
        catch
        {
            turn.Release();
            throw;
        }
    }

    private async Task<FileStream?> LockAsync(Uri server, CancellationToken cancel)
    {
        if (!keeps || FileOf(server) is not { } file)
        {
            return null;
        }
        try
        {
            return await LockFiles.HoldAsync(file, cancel).ConfigureAwait(false);
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            Unkept(refused);
            return null;
        }
    }

    private string? FileOf(Uri server, string extension = ".txt") =>
        folder is null ? null : Path.Combine(folder, $"{FileNames.Safe(server.Authority)}-{FileNames.Hash(server.AbsoluteUri, 12)}{extension}");

    private static string Hash(string who) => FileNames.Hash(who, Digits);

    private static string Line(string who) => $"{Hash(who)} {DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)}";

    private static bool IsOf(string line, string who) => line.StartsWith(Hash(who), StringComparison.Ordinal);

    /// <summary>The refusals a server's file holds, but for those overruled in it; one made anew begins otherwise, as each
    /// line has its moment. Null where its folder is away, which tells nothing.</summary>
    private string[]? Said(Uri server, string file)
    {
        if (Read(file) is not { } holds)
        {
            return null;
        }
        Overrule(server, holds);
        string past = overruled.GetValueOrDefault(server.AbsoluteUri) ?? string.Empty;
        return (holds.StartsWith(past, StringComparison.Ordinal) ? holds[past.Length..] : holds).Split('\n');
    }

    /// <summary>Notes what a file holds as what the person overruled, where it could not be read as they did.</summary>
    private void Overrule(Uri server, string? holds)
    {
        if (holds is not null && overruled.TryGetValue(server.AbsoluteUri, out string? known) && known is null)
        {
            overruled[server.AbsoluteUri] = holds;
        }
    }

    /// <summary>What a file holds, empty where there is none and null where its folder is away. Another Passenger may write
    /// or delete it meanwhile, which Windows refuses beside a plain read.</summary>
    private static string? Read(string file)
    {
        if (!File.Exists(file))
        {
            return Directory.Exists(Path.GetDirectoryName(file)) ? string.Empty : null;
        }
        try
        {
            using FileStream read = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader text = new(read, Encoding.UTF8);
            return text.ReadToEnd();
        }
        catch (Exception gone) when (gone is FileNotFoundException or DirectoryNotFoundException)
        {
            return string.Empty;
        }
    }

    private static T? Tried<T>(Func<T> does)
    {
        try
        {
            return does();
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            Unkept(refused);
            return default;
        }
    }

    private static void Unkept(Exception refused) => PassengerLog.Write($"TFVC: refused sign-ins are remembered only until Passenger ends ({refused.Message})");

    private sealed class Turn(SemaphoreSlim turn, FileStream? file) : IDisposable
    {
        public void Dispose()
        {
            file?.Dispose();
            turn.Release();
        }
    }
}

/// <summary>The last attempts at a sign-in whose outcome never came: how this Passenger's <paramref name="Own"/> ended, and
/// the <paramref name="Line"/> any Passenger's left; each null where there was none.</summary>
internal sealed record UnheardSignIn(TfvcFailure? Own, string? Line)
{
    /// <summary>What a request that waited since <paramref name="before"/> comes to, or null where it may go.</summary>
    public TfvcFailure? Since(UnheardSignIn before, Words server) =>
        Own is not null && Own != before.Own ? Own.Unsent()
        : Line is not null && Line != before.Line ? new TfvcFailure(TfvcFailureKind.Lost, TfvcWords.LostBeside(server)) : null;
}

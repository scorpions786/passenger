using System.Collections.Concurrent;

namespace Passenger.Core;

/// <summary>What hosts made of the credentials and accounts sent them this session, shared by every client of a host: what
/// one refused is never sent it again until the person asks for that (<see cref="Forget"/>), as a domain counts each failed
/// logon toward locking the account out; and a host's sign-ins go one request at a time (<see cref="TurnAsync"/>), so many
/// asked at once cost it one failed logon, not one each.</summary>
public sealed class HostSignIns
{
    /// <summary>Who the person's own account is among those a host is sent; no user name holds a NUL.</summary>
    public const string OwnAccount = "\0own";

    private readonly Lock gate = new();
    private readonly Dictionary<string, long> refusals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostTaking> taken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> turns = new(StringComparer.Ordinal);
    private long moments;

    /// <summary>Forgets what every host refused and took, so each tries its credentials again.</summary>
    public void Forget()
    {
        lock (gate)
        {
            refusals.Clear();
            taken.Clear();
        }
    }

    /// <summary>Forgets what one host refused; what it took stands, as nothing it refused is among that.</summary>
    public void Forget(Uri host)
    {
        lock (gate)
        {
            foreach (string key in refusals.Keys.Where(key => key.StartsWith(Key(host, string.Empty), StringComparison.Ordinal)).ToList())
            {
                refusals.Remove(key);
            }
        }
    }

    /// <summary>Whether the host refused them this session.</summary>
    public bool Refused(Uri host, string who)
    {
        lock (gate)
        {
            return refusals.ContainsKey(Key(host, who));
        }
    }

    /// <summary>A number for a request about to go, by which a refusal is told from a taking of one that went before it or
    /// after, however late either's answer comes.</summary>
    public long Moment() => Interlocked.Increment(ref moments);

    public void Refuse(Uri host, string who) => Refuse(Key(host, who), Moment());

    /// <summary>Refuses them for a request that went by <paramref name="taking"/> at the moment <paramref name="sent"/>;
    /// false where the host refused them since, or took them from a request that went later.</summary>
    public bool Refuse(Uri host, string who, HostTaking taking, long sent)
    {
        lock (gate)
        {
            if (taken.GetValueOrDefault(Key(host, who)) != taking || taking.Sent > sent)
            {
                return false;
            }
            Refuse(Key(host, who), sent);
            return true;
        }
    }

    private void Refuse(string key, long sent)
    {
        lock (gate)
        {
            refusals[key] = sent;
            taken.Remove(key);
        }
    }

    /// <summary>What stands for the host's taking them this session, so they go without waiting a turn, or null where it has
    /// not: another once it refused them and took them again, which tells a refusal of the first from one that counts.</summary>
    public HostTaking? Took(Uri host, string who)
    {
        lock (gate)
        {
            return taken.GetValueOrDefault(Key(host, who));
        }
    }

    /// <summary>Notes that the host took them, or a <paramref name="part"/> of it did, giving what <see cref="Took"/> gives
    /// from then on. Told when the request went (<see cref="Moment"/>), a refusal of one before it goes, and one after it
    /// stands, the taking then being none; not told, a refusal stands.</summary>
    public HostTaking Take(Uri host, string who, Uri? part = null, long? sent = null)
    {
        lock (gate)
        {
            string key = Key(host, who);
            if (sent is { } went && refusals.TryGetValue(key, out long refused))
            {
                if (refused > went)
                {
                    return new HostTaking();
                }
                refusals.Remove(key);
            }
            if (!taken.TryGetValue(key, out HostTaking? taking))
            {
                taking = taken[key] = new HostTaking();
            }
            taking.Add(part ?? host, sent ?? 0);
            return taking;
        }
    }

    /// <summary>The host's turn to sign in, once the request before has; the caller releases it.</summary>
    public async Task<SemaphoreSlim> TurnAsync(Uri host, CancellationToken cancel)
    {
        SemaphoreSlim turn = turns.GetOrAdd(host.AbsoluteUri, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancel).ConfigureAwait(false);
        return turn;
    }

    private static string Key(Uri host, string who) => $"{host.AbsoluteUri}\n{who}";
}

/// <summary>A host's taking of a sign-in, and which parts of it took that themselves, as one that did refuses it later for
/// no want of a part in it.</summary>
public sealed class HostTaking
{
    private readonly ConcurrentDictionary<string, bool> parts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When the last request it was told of went (<see cref="HostSignIns.Moment"/>).</summary>
    internal long Sent { get; private set; }

    public bool By(Uri part) => parts.ContainsKey(part.AbsoluteUri);

    internal void Add(Uri part, long sent)
    {
        parts[part.AbsoluteUri] = true;
        Sent = Math.Max(Sent, sent);
    }
}

using System.Security.Cryptography;
using System.Text;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>The last reading of each workspace and folder opened in it, kept on this machine for the next start, which may be
/// offline: what the workspace has in one file, written only when that changed, and the rest, small, in another that says
/// which of the first it goes with. Reads and writes the disk, so never on the window's thread.</summary>
public sealed class KeptReadings(string folder, Action<string>? log = null)
{
    private const string OfItems = ".items";
    private const string OfRest = ".pending";

    /// <summary>How the files begin, their form's number last: another form is not read.</summary>
    private const long Form = 0x01_0000_4356_4654;

    private static readonly UsedLimits Limits = new(UnusedFor: TimeSpan.FromDays(30), InUse: TimeSpan.FromDays(1), MostBytes: 1L << 30, Abandoned: TimeSpan.FromHours(1));

    private readonly UsedCache cache = new(folder, UsedEntries.Files(1, OfItems, OfRest), Limits, log);
    private int pruned;

    /// <summary>The last reading kept of a workspace of a collection, for a folder of this machine; null where there is none,
    /// or none this version reads.</summary>
    public WorkspaceReading? Read(Guid collection, WorkspaceName workspace, string opened)
    {
        string file = FileOf(collection, workspace, opened);
        try
        {
            using BinaryReader rest = Reading(file + OfRest);
            using BinaryReader held = Reading(file + OfItems);
            WorkspaceReading? kept = rest.ReadInt64() == Form && held.ReadInt64() == Form ? Read(rest, HeldItems.Read(held)) : null;
            cache.Touch(file + OfRest);
            cache.Touch(file + OfItems);
            return kept;
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    public void Keep(Guid collection, string opened, WorkspaceReading reading)
    {
        string file = FileOf(collection, reading.Name, opened);
        try
        {
            if (StampOf(file + OfItems) != reading.Items.Stamp)
            {
                Write(file + OfItems, reading.Items.Write);
            }
            Write(file + OfRest, to => Write(to, reading));
            if (Interlocked.Exchange(ref pruned, 1) == 0)
            {
                cache.Prune(DateTime.UtcNow);
            }
        }
        catch (Exception unkept) when (unkept is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"The workspace's state could not be kept: {unkept.Message}");
        }
    }

    /// <summary>Forgets a workspace the server no longer has.</summary>
    public void Forget(Guid collection, WorkspaceName workspace, string opened)
    {
        string file = FileOf(collection, workspace, opened);
        cache.Remove(file + OfRest);
        cache.Remove(file + OfItems);
    }

    private string FileOf(Guid collection, WorkspaceName workspace, string opened) => Path.Join(cache.Folder,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{collection:N}\n{workspace.Name.ToUpperInvariant()}\n{workspace.Owner.ToUpperInvariant()}\n{opened}")))[..32]);

    private static BinaryReader Reading(string file) => new(new BufferedStream(TfvcContents.Reading(file)), Encoding.UTF8);

    private static Guid StampOf(string file)
    {
        try
        {
            using BinaryReader from = Reading(file);
            return from.ReadInt64() == Form ? new Guid(from.ReadBytes(16)) : Guid.Empty;
        }
        catch (Exception none) when (none is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Guid.Empty;
        }
    }

    private void Write(string file, Action<BinaryWriter> writing) => cache.Write(file, stream =>
    {
        using BinaryWriter to = new(new BufferedStream(stream), Encoding.UTF8, leaveOpen: true);
        to.Write(Form);
        writing(to);
        to.Flush();
    });

    private static void Write(BinaryWriter to, WorkspaceReading reading)
    {
        to.Write(reading.Items.Stamp.ToByteArray());
        to.Write(reading.Name.Name);
        to.Write(reading.Name.Owner);
        to.Write(reading.OwnerShown);
        to.Write(reading.Local);
        to.Write(reading.ReadAt.UtcTicks);
        to.Write(reading.Folders.Count);
        foreach (WorkingFolder folder in reading.Folders)
        {
            to.Write(folder.ServerItem);
            to.Write(folder.Local ?? string.Empty);
            to.Write((byte)folder.Type);
            to.Write((byte)folder.Depth);
        }
        to.Write(reading.Pending.Count);
        foreach (PendingItem change in reading.Pending)
        {
            to.Write(change.Item);
            to.Write(change.Source ?? string.Empty);
            to.Write((byte)change.Type);
            to.Write((int)change.Change);
            to.Write((byte)change.Lock);
            to.Write(change.Version);
            Md5 hash = change.Hash ?? default;
            to.Write((ReadOnlySpan<byte>)hash);
            to.Write(change.Length);
        }
    }

    private static WorkspaceReading? Read(BinaryReader from, HeldItems items)
    {
        if (new Guid(from.ReadBytes(16)) != items.Stamp)
        {
            return null;
        }
        WorkspaceName name = new(from.ReadString(), from.ReadString());
        (string shown, bool local, DateTimeOffset readAt) = (from.ReadString(), from.ReadBoolean(), new DateTimeOffset(from.ReadInt64(), TimeSpan.Zero));
        List<WorkingFolder> folders = [];
        for (int left = from.ReadInt32(); left > 0; left--)
        {
            folders.Add(new WorkingFolder(from.ReadString(), Said(from), (WorkingFolderType)from.ReadByte(), (RecursionType)from.ReadByte()));
        }
        List<PendingItem> pending = [];
        for (int left = from.ReadInt32(); left > 0; left--)
        {
            pending.Add(new PendingItem(from.ReadString(), Said(from), (ItemType)from.ReadByte(), (ChangeKinds)from.ReadInt32(), (LockLevel)from.ReadByte(), from.ReadInt32(), HashOf(from), from.ReadInt64()));
        }
        return new WorkspaceReading(name, shown, local, folders, new Mappings(folders), items, pending, readAt) { ItemsKept = true };
    }

    private static string? Said(BinaryReader from) => from.ReadString() is { Length: > 0 } said ? said : null;

    private static Md5? HashOf(BinaryReader from)
    {
        byte[] bytes = from.ReadBytes(Md5.Length);
        return bytes.Length < Md5.Length ? throw new EndOfStreamException() : Md5.Of(bytes) is var hash && hash == default ? null : hash;
    }
}

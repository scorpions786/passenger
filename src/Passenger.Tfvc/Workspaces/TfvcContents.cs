using System.Buffers;
using System.Security.Cryptography;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>Contents of TFVC servers' files kept on this machine by their collection and MD5, whichever file, version or
/// workspace they were asked for: each is brought once, however many ask at once, and never kept unless its hash says it is
/// whole. Any window's thread may ask, and a download goes on when who asked first stops waiting.</summary>
public sealed class TfvcContents(string folder, Action<string>? log = null)
{
    private const string Extension = ".content";

    private static readonly UsedLimits Limits = new(UnusedFor: TimeSpan.FromDays(30), InUse: TimeSpan.FromDays(1), MostBytes: 1L << 30, Abandoned: TimeSpan.FromHours(1));

    private readonly UsedCache cache = new(folder, UsedEntries.Files(3, Extension), Limits, log);
    private readonly SharedWork<string, bool> brought = new(unheld: true);
    private int downloads;
    private int pruned;

    /// <summary>How many contents were asked of a server so far.</summary>
    public int Downloads => Volatile.Read(ref downloads);

    /// <summary>A content kept here, or null.</summary>
    public Stream? Open(Guid collection, Md5 hash)
    {
        string kept = FileOf(collection, hash);
        try
        {
            FileStream content = Reading(kept);
            cache.Touch(kept);
            return content;
        }
        catch (Exception missing) when (missing is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A content by the address a query gave for it: from here, else brought and kept. One the server names no hash
    /// for can't be known again, so it is its asker's alone and gone once closed.</summary>
    public async Task<Stream> BringAsync(TfvcServer server, string download, Md5? hash, CancellationToken cancel)
    {
        if (hash is not { } known)
        {
            return await BringAloneAsync(server, download, cancel).ConfigureAwait(false);
        }
        if (Open(server.InstanceId, known) is { } here)
        {
            return here;
        }
        string kept = FileOf(server.InstanceId, known);
        while (true)
        {
            bool begun = false;
            Task<bool> bringing = brought.Take(kept, () =>
            {
                begun = true;
                return KeepAsync(server, download, known, kept);
            });
            try
            {
                await bringing.WaitAsync(cancel).ConfigureAwait(false);
                return Reading(kept);
            }
            catch (TfvcFailure) when (!Volatile.Read(ref begun))
            {
                // Another's failed, through a connection that may have been closed since: this one's own is asked.
            }
        }
    }

    private async Task<bool> KeepAsync(TfvcServer server, string download, Md5 hash, string kept)
    {
        await cache.WriteAsync(kept, async stream =>
        {
            Interlocked.Increment(ref downloads);
            await server.DownloadAsync(download, stream, hash, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (Interlocked.Exchange(ref pruned, 1) == 0)
        {
            cache.Prune(DateTime.UtcNow, kept);
        }
        return true;
    }

    private async Task<Stream> BringAloneAsync(TfvcServer server, string download, CancellationToken cancel)
    {
        Directory.CreateDirectory(cache.Folder);
        FileStream content = new(Path.Join(cache.Folder, Guid.NewGuid().ToString("N") + AtomicFile.Temporary),
            new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose });
        try
        {
            Interlocked.Increment(ref downloads);
            await server.DownloadAsync(download, content, null, cancel).ConfigureAwait(false);
            content.Position = 0;
            return content;
        }
        catch
        {
            await content.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A file opened as one another program may be writing or removing.</summary>
    internal static FileStream Reading(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);

    /// <summary>What a file holds from its beginning, which it is left at, copied <paramref name="into"/> another where there is one.</summary>
    internal static Md5 HashOf(FileStream file, Stream? into = null)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            using IncrementalHash made = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            file.Position = 0;
            while (file.Read(chunk) is > 0 and int got)
            {
                made.AppendData(chunk, 0, got);
                into?.Write(chunk, 0, got);
            }
            file.Position = 0;
            return Md5.Of(made.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private string FileOf(Guid collection, Md5 hash)
    {
        string name = Convert.ToHexStringLower(hash);
        return Path.Join(cache.Folder, collection.ToString("N"), name[..2], name + Extension);
    }
}

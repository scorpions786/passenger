using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Passenger.Core;

namespace Passenger.Tfvc;

public sealed partial class TfvcServer
{
    private const string Packed = "application/gzip";
    private const string Plain = "application/octet-stream";

    private const int Chunk = 81920;

    /// <summary>How much of a file one request carries: what Microsoft's client sends at once.</summary>
    private const int Part = 4 << 20;

    /// <summary>The largest file packed before it goes, which is done in memory.</summary>
    private const int MostPacked = 16 << 20;

    /// <summary>How often a file whose answer broke off is brought from its beginning.</summary>
    private const int Tries = 3;

    /// <summary>How much of a refusal's words is read.</summary>
    private const int LongestRefusal = 8192;

    /// <summary>Brings a version's content by what a query or a Get gave for it, written to <paramref name="into"/> as it
    /// comes, and refused where it isn't what its hash says; an answer that breaks off is asked for again where the stream
    /// can go back. Gives its length.</summary>
    public async Task<long> DownloadAsync(string download, Stream into, Md5? hash, CancellationToken cancel)
    {
        if (DestroyedFile().IsMatch(download))
        {
            throw new TfvcFailure(TfvcFailureKind.Destroyed, TfvcWords.Destroyed(connection.Server));
        }
        // The server's text, partly escaped by it: what is left is escaped, and nothing twice.
        Uri address = new($"{addresses.Download.AbsoluteUri}?{download.Replace("#", "%23", StringComparison.Ordinal)}");
        long from = into.CanSeek ? into.Position : 0;
        for (int tried = 1; ; tried++)
        {
            using HttpResponseMessage answer = await connection.SendAsync(address, () => OutboundHttp.Request(HttpMethod.Get, address), Asks.Reads, cancel).ConfigureAwait(false);
            await TakenAsync(answer, cancel).ConfigureAwait(false);
            try
            {
                return await WrittenAsync(answer, into, hash, cancel).ConfigureAwait(false);
            }
            catch (TfvcFailure lost) when (lost.Kind == TfvcFailureKind.Lost && into.CanSeek && tried < Tries)
            {
                into.SetLength(from);
                into.Position = from;
            }
        }
    }

    /// <summary>Sends the server a pending change's new content, in parts where it is large, packed where that is smaller.
    /// The change is checked in with it later (<see cref="CheckInAsync"/>), so sending it twice changes nothing.
    /// <paramref name="content"/> goes from its beginning to its end, and must be able to go back; what a read of it throws
    /// is thrown as it is.</summary>
    public async Task UploadAsync(WorkspaceName workspace, string serverItem, Stream content, Md5 hash, CancellationToken cancel)
    {
        long whole = content.Length;
        using MemoryStream? packed = await PackedAsync(content, cancel).ConfigureAwait(false);
        Stream sent = packed ?? content;
        long at = 0;
        ExceptionDispatchInfo? unread = null;
        do
        {
            (long from, long length) = (at, Math.Min(Part, sent.Length - at));
            HttpRequestMessage Making()
            {
                // Sent again only for what the network did, never for a file this machine can't read.
                unread?.Throw();
                HttpRequestMessage request = OutboundHttp.Request(HttpMethod.Post, addresses.Upload);
                request.Content = new UploadContent(
                [
                    ("item", serverItem),
                    ("wsname", workspace.Name),
                    ("wsowner", workspace.Owner),
                    ("filelength", whole.ToString(CultureInfo.InvariantCulture)),
                    ("hash", hash.ToString()),
                    // Without a line break of its own at its end, a server fails to read it.
                    ("range", string.Create(CultureInfo.InvariantCulture, $"bytes={from}-{from + length - 1}/{sent.Length}\r\n")),
                ], packed is null ? Plain : Packed, sent, serverItem, from, length, failed => unread = ExceptionDispatchInfo.Capture(failed));
                return request;
            }
            try
            {
                using HttpResponseMessage answer = await connection.SendAsync(addresses.Upload, Making, Asks.Reads, cancel).ConfigureAwait(false);
                await TakenAsync(answer, cancel).ConfigureAwait(false);
            }
            catch (TfvcFailure) when (unread is not null)
            {
                unread.Throw();
            }
            at += length;
        }
        while (at < sent.Length);
    }

    private async Task<long> WrittenAsync(HttpResponseMessage answer, Stream into, Md5? hash, CancellationToken cancel)
    {
        HttpContentHeaders headers = answer.Content.Headers;
        string? type = headers.ContentType?.MediaType;
        if (headers.ContentEncoding.Count > 1 || headers.ContentEncoding.Any(encoding => !encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase) && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            throw NotAFile("Content-Encoding", string.Join(", ", headers.ContentEncoding));
        }
        byte[] chunk = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            using IncrementalHash made = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            Stream body = await connection.BodyAsync(answer, MostAnswer, Asks.Reads, cancel).ConfigureAwait(false);
            await using Stream content = type == Packed ? Streams.UnpackingWhole(body, MostAnswer, connection.Server) : body;
            long length = 0;
            while (await ReadAsync(content, chunk, cancel).ConfigureAwait(false) is > 0 and int got)
            {
                if (type is not (Packed or Plain))
                {
                    throw NotAFile("Content-Type", type ?? string.Empty);
                }
                made.AppendData(chunk, 0, got);
                await into.WriteAsync(chunk.AsMemory(0, got), cancel).ConfigureAwait(false);
                length += got;
            }
            return hash is null || Md5.Of(made.GetHashAndReset()) == hash ? length
                : throw Damaged();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>A read of what the server sends, its breaking off told from a disk's refusal of what is written.</summary>
    private async ValueTask<int> ReadAsync(Stream content, byte[] chunk, CancellationToken cancel)
    {
        try
        {
            return await content.ReadAsync(chunk, cancel).ConfigureAwait(false);
        }
        catch (PastMostException past)
        {
            throw NotUnderstood(connection, "Download", SoapReader.TooLarge(past.Most), Asks.Reads);
        }
        catch (InvalidDataException damaged)
        {
            throw Damaged(damaged);
        }
        catch (Exception lost) when (lost is IOException or HttpRequestException)
        {
            throw connection.Lost(lost is EndOfStreamException ? SoapReader.Early(lost) : lost, Asks.Reads);
        }
    }

    private TfvcFailure Damaged(Exception? unread = null) => new(TfvcFailureKind.Damaged, TfvcWords.Damaged(connection.Server), unread);

    /// <summary>What says it is a file's bytes and is not, by one of its headers.</summary>
    private TfvcFailure NotAFile(string header, string value) =>
        NotUnderstood(connection, "Download", new MalformedException(TfvcWords.Unexpected(name: Words.Code(header), value: Words.Verbatim(value))), Asks.Reads);

    /// <summary>The number of a file a server has destroyed, in what its content would be brought by.</summary>
    [GeneratedRegex("(?:^|&)fid=1023(?:&|$)", RegexOptions.CultureInvariant)]
    private static partial Regex DestroyedFile();

    /// <summary>Throws a file's refusal: its exception's name in a header, its words the body, the first of them where it is
    /// long, and none where it breaks off.</summary>
    private async Task TakenAsync(HttpResponseMessage answer, CancellationToken cancel)
    {
        if (answer.StatusCode == HttpStatusCode.OK)
        {
            return;
        }
        if (!answer.Headers.TryGetValues(FileRefusal, out IEnumerable<string>? named))
        {
            throw connection.Failure(answer, Asks.Reads);
        }
        byte[] said = new byte[LongestRefusal];
        int length = 0;
        try
        {
            Stream body = await connection.BodyAsync(answer, MostRefusal, Asks.Reads, cancel).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                length = await body.ReadAtLeastAsync(said, said.Length, throwOnEndOfStream: false, cancel).ConfigureAwait(false);
            }
        }
        catch (Exception lost) when (lost is IOException or InvalidDataException or HttpRequestException)
        {
            PassengerLog.Write($"TFVC: the words of a file's refusal could not be read ({lost.Message})");
        }
        throw SoapFault.Of(new TfvcFault(string.Join(' ', named), Encoding.UTF8.GetString(said, 0, length).Trim(), new Dictionary<string, object?>()));
    }

    private static async Task<MemoryStream?> PackedAsync(Stream content, CancellationToken cancel)
    {
        if (content.Length is 0 or > MostPacked)
        {
            return null;
        }
        MemoryStream packed = new();
        content.Position = 0;
        GZipStream packing = new(packed, CompressionLevel.Optimal, leaveOpen: true);
        await using (packing.ConfigureAwait(false))
        {
            await content.CopyToAsync(packing, cancel).ConfigureAwait(false);
        }
        return packed.Length <= content.Length ? packed : null;
    }

    /// <summary>A part of a file as a form, the way Microsoft's client writes one: its fields, then the bytes, always under
    /// the name <c>item</c>. Written anew each time it is asked for, as a sign-in sends a request more than once.</summary>
    private sealed class UploadContent : HttpContent
    {
        private readonly byte[] before;
        private readonly byte[] after;
        private readonly Stream content;
        private readonly string item;
        private readonly long from;
        private readonly long length;
        private readonly Action<Exception> unread;

        /// <summary><paramref name="unread"/> is told what a read of <paramref name="content"/> throws, which .NET would tell
        /// as the connection's failure.</summary>
        public UploadContent(IReadOnlyList<(string Name, string Value)> fields, string type, Stream content, string item, long from, long length, Action<Exception> unread)
        {
            string boundary = $"----------------{Guid.NewGuid():N}";
            StringBuilder head = new();
            foreach ((string name, string value) in fields)
            {
                head.Append(CultureInfo.InvariantCulture, $"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\n\r\n{value}\r\n");
            }
            head.Append(CultureInfo.InvariantCulture, $"--{boundary}\r\nContent-Disposition: form-data; name=\"content\"; filename=\"item\"\r\nContent-Type: {type}\r\nContent-Transfer-Encoding: binary\r\n\r\n");
            before = Encoding.UTF8.GetBytes(head.ToString());
            after = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
            (this.content, this.item, this.from, this.length, this.unread) = (content, item, from, length, unread);
            Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        }

        protected override bool TryComputeLength(out long whole)
        {
            whole = before.Length + length + after.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(before, cancellationToken).ConfigureAwait(false);
            byte[] chunk = ArrayPool<byte>.Shared.Rent(Chunk);
            try
            {
                for (long left = length; left > 0;)
                {
                    int got = await ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, left)), from + length - left, cancellationToken).ConfigureAwait(false);
                    await stream.WriteAsync(chunk.AsMemory(0, got), cancellationToken).ConfigureAwait(false);
                    left -= got;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
            await stream.WriteAsync(after, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask<int> ReadAsync(Memory<byte> chunk, long at, CancellationToken cancel)
        {
            try
            {
                content.Position = at;
                return await content.ReadAsync(chunk, cancel).ConfigureAwait(false) is > 0 and int got ? got
                    : throw new DiskRefusedException(TfvcWords.ChangedWhileSent(Words.Verbatim(item)));
            }
            catch (Exception failed) when (failed is not OperationCanceledException)
            {
                unread(failed);
                throw;
            }
        }
    }
}

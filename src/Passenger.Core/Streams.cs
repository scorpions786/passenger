using System.Buffers;
using System.IO.Compression;

namespace Passenger.Core;

/// <summary>A stream read whole but never past the most its reader takes, however long it says it is or runs on: a file, a
/// zip's entry or an answer read a chunk at a time, given up the moment it would hold more. A packed stream from outside
/// Passenger is unpacked only here (<see cref="Unpacking"/>, a zip's entries through <see cref="ZipEntries"/>), held so to
/// the most its reader takes however few bytes it is packed in.</summary>
public static partial class Streams
{
    private const int Chunk = 81920;

    /// <summary>Its bytes to its end, or null where it holds more than <paramref name="most"/>.</summary>
    public static byte[]? Bounded(Stream stream, long most)
    {
        using MemoryStream read = new();
        byte[] chunk = new byte[Chunk];
        int got;
        while ((got = stream.Read(chunk)) > 0)
        {
            if (read.Length + got > most)
            {
                return null;
            }
            read.Write(chunk, 0, got);
        }
        return read.ToArray();
    }

    /// <summary>As <see cref="Bounded"/>, read without holding a thread while it waits.</summary>
    public static async Task<byte[]?> BoundedAsync(Stream stream, long most, CancellationToken cancel)
    {
        using MemoryStream read = new();
        byte[] chunk = new byte[Chunk];
        int got;
        while ((got = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false)) > 0)
        {
            if (read.Length + got > most)
            {
                return null;
            }
            read.Write(chunk, 0, got);
        }
        return read.ToArray();
    }

    /// <summary><paramref name="packed"/> unpacked as it is read, only forward, and disposed with it: the read that would take
    /// it past <paramref name="most"/> bytes throws <see cref="PastMostException"/> naming it <paramref name="named"/>, having
    /// unpacked at most one byte more.</summary>
    public static Stream Unpacking(Stream packed, Packing packing, long most, Words named) => Holding(packing switch
    {
        Packing.Deflate => new DeflateStream(packed, CompressionMode.Decompress),
        _ => new GZipStream(packed, CompressionMode.Decompress),
    }, most, named);

    /// <summary>A gzipped stream as <see cref="Unpacking"/> gives one, for what doesn't say itself where it ends (a file): one
    /// that stops before its end throws <see cref="EndOfStreamException"/>, where .NET's stream takes that for the end, and
    /// one that is damaged <see cref="InvalidDataException"/>.</summary>
    public static Stream UnpackingWhole(Stream packed, long most, Words named) => Holding(new Gunzipped(packed), most, named);

    /// <summary><paramref name="stream"/> held to <paramref name="most"/> bytes as <see cref="Unpacking"/> holds one.</summary>
    public static Stream Holding(Stream stream, long most, Words named) => new Held(stream, most, named);

    /// <summary><paramref name="stream"/> held to <paramref name="most"/> bytes from one <see cref="IHeldParts.Anew"/> of
    /// <paramref name="parts"/> to the next: for a reader that takes a part of any number at a time and holds each whole.</summary>
    public static Stream HoldingEach(Stream stream, long most, Words named, out IHeldParts parts)
    {
        Held held = new(stream, most, named);
        parts = held;
        return held;
    }

    /// <summary><paramref name="stream"/> given up on once a read has waited <paramref name="silence"/> for its next bytes,
    /// or once <paramref name="ended"/> is asked, throwing what <paramref name="past"/> makes, or once <paramref name="cancel"/>
    /// is: what a reader that takes no token of its own (an XML reader) is read through. Only asynchronous reads are held to
    /// it.</summary>
    public static Stream Heeding(Stream stream, TimeSpan silence, Func<Exception> past, CancellationToken cancel, CancellationToken ended = default) =>
        new Heeded(stream, silence, past, cancel, ended);

    /// <summary>A stream read through another, only forward, and disposed with it.</summary>
    private abstract class Through(Stream inner) : Stream
    {
        protected Stream Inner { get; } = inner;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await Inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Asks the inner stream at each read for no more than one byte past the most, so it unpacks no further than that
    /// before the read throws.</summary>
    private sealed class Held(Stream inner, long most, Words named) : Through(inner), IHeldParts
    {
        private long given;
        private long before;

        public long Whole => before + given;

        public bool Ended { get; private set; }

        public void Anew()
        {
            before += given;
            given = 0;
        }

        public override int Read(Span<byte> buffer) => Given(Inner.Read(buffer[..Asked(buffer.Length)]));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Given(await Inner.ReadAsync(buffer[..Asked(buffer.Length)], cancellationToken).ConfigureAwait(false));

        /// <summary>How much of a read's room is asked of the inner stream: up to one byte past the most, which tells a stream
        /// that ends there from one that runs on.</summary>
        private int Asked(int room) => most - given < room ? (int)(most - given) + 1 : room;

        private int Given(int got)
        {
            Ended |= got == 0;
            given += got;
            return given > most ? throw new PastMostException(named, most) : got;
        }
    }

    private sealed class Gunzipped(Stream packed) : Through(packed)
    {
        /// <summary>What a part packed by gzip begins with.</summary>
        private const byte Begins = 0x1F;

        private readonly GZipDecoder decoder = new();
        private readonly byte[] held = new byte[Chunk];
        private int from;
        private int to;
        private bool within;
        private bool parted;
        private bool holdsMore;
        private bool over;

        public override int Read(Span<byte> buffer)
        {
            while (true)
            {
                if (Unpacked(buffer) is { } got)
                {
                    return got;
                }
                Take(Inner.Read(held));
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (Unpacked(buffer.Span) is { } got)
                {
                    return got;
                }
                Take(await Inner.ReadAsync(held, cancellationToken).ConfigureAwait(false));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                decoder.Dispose();
            }
            base.Dispose(disposing);
        }

        private void Take(int read)
        {
            if (read == 0 && within)
            {
                throw new EndOfStreamException();
            }
            over = read == 0;
            (from, to) = (0, read);
        }

        /// <summary>What comes of the bytes held; null where that is nothing and more are needed.</summary>
        private int? Unpacked(Span<byte> buffer)
        {
            while (!over && !buffer.IsEmpty)
            {
                if (from == to && !holdsMore)
                {
                    return null;
                }
                if (!within)
                {
                    // Parts may follow one another; anything else behind one, as zeros a tape was filled with, is none of it.
                    over = parted && held[from] != Begins;
                    if (over)
                    {
                        break;
                    }
                    decoder.Reset();
                }
                OperationStatus status = decoder.Decompress(held.AsSpan(from, to - from), buffer, out int read, out int written);
                if (status == OperationStatus.InvalidData)
                {
                    throw new InvalidDataException();
                }
                from += read;
                within = status != OperationStatus.Done;
                parted |= !within;
                holdsMore = status == OperationStatus.DestinationTooSmall;
                if (written > 0)
                {
                    return written;
                }
            }
            return 0;
        }
    }

    private sealed class Heeded(Stream inner, TimeSpan silence, Func<Exception> past, CancellationToken cancel, CancellationToken ended) : Through(inner)
    {
        private readonly CancellationTokenSource heard = CancellationTokenSource.CreateLinkedTokenSource(cancel, ended);

        public override int Read(Span<byte> buffer) => Inner.Read(buffer);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            heard.CancelAfter(silence);
            try
            {
                int got = await Inner.ReadAsync(buffer, heard.Token).ConfigureAwait(false);
                heard.CancelAfter(Timeout.InfiniteTimeSpan);
                return got;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw past();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                heard.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>What a stream held a part at a time (<see cref="Streams.HoldingEach"/>) has given its reader.</summary>
public interface IHeldParts
{
    /// <summary>How many bytes it has given, every part's together.</summary>
    long Whole { get; }

    /// <summary>Whether it was read to its end.</summary>
    bool Ended { get; }

    /// <summary>Begins the next part.</summary>
    void Anew();
}

/// <summary>How a stream from outside Passenger is packed: deflate's raw blocks (a PDB's embedded source), or gzip's frame
/// around them (an answer sent gzipped).</summary>
public enum Packing
{
    Deflate,
    GZip,
}

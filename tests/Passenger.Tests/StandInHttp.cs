using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Passenger.Tests;

/// <summary>An HTTP/1.1 server on a loopback port of its own, for a test that must reach no real host: each request is read
/// whole (its head however long, then the body, by its Content-Length or in chunks) and handed to the test's handler,
/// which answers it. A connection takes one request and closes, unless the server keeps connections alive, when it takes
/// each one the client sends until the client closes. Disposed, it stops listening, cancels the answers under way and
/// waits for them: on the UI thread with the window's loop running, or awaited (<see cref="DisposeAsync"/>).</summary>
public sealed class StandInHttp : IDisposable, IAsyncDisposable
{
    /// <summary>The longest its end waits for the answers under way to stop.</summary>
    private static readonly TimeSpan Stopping = TimeSpan.FromSeconds(10);

    private static readonly byte[] HeadEnd = "\r\n\r\n"u8.ToArray();
    private static readonly byte[] LineEnd = "\r\n"u8.ToArray();

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource end = new();
    private readonly Func<Exchange, Task> handler;
    private readonly bool keepAlive;
    private readonly Task accepting;
    private int connections;
    private int open;

    public StandInHttp(Func<Exchange, Task> handler, bool keepAlive = false)
    {
        this.handler = handler;
        this.keepAlive = keepAlive;
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Root = $"http://127.0.0.1:{Port}";
        accepting = Waiting.Apart(() => AcceptAsync());
    }

    public int Port { get; }

    /// <summary>Its address, with no slash after the port.</summary>
    public string Root { get; }

    /// <summary>The connections clients have made to it.</summary>
    public int Connections => Volatile.Read(ref connections);

    /// <summary>The connections still open.</summary>
    public int Open => Volatile.Read(ref open);

    public void Dispose()
    {
        end.Cancel();
        listener.Stop();
        bool stopped = Ui.Pumped(() => accepting.IsCompleted, Stopping, scaled: false);
        end.Dispose();
        if (stopped && accepting.IsCompleted)
        {
            // An answer that failed fails the test.
            accepting.GetAwaiter().GetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        end.Cancel();
        listener.Stop();
        bool stopped = await Waiting.Within(accepting, Stopping, scaled: false);
        end.Dispose();
        if (stopped)
        {
            await accepting;
        }
    }

    /// <summary>A status's reason phrase, the one table every answer takes it from.</summary>
    public static string Reason(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        203 => "Non-Authoritative Information",
        302 => "Found",
        307 => "Temporary Redirect",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        407 => "Proxy Authentication Required",
        413 => "Content Too Large",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Status",
    };

    private async Task AcceptAsync()
    {
        List<Task> answering = [];
        try
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(end.Token);
                int connection = Interlocked.Increment(ref connections);
                Interlocked.Increment(ref open);
                answering.Add(Waiting.Apart(() => ServeAsync(client, connection)));
            }
        }
        catch (Exception stopped) when (stopped is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Disposed, before the loop first listened too, as a test that skips at once has it.
        }
        await Task.WhenAll(answering);
    }

    private async Task ServeAsync(TcpClient client, int connection)
    {
        try
        {
            using (client)
            {
                // Else a body written after its head waits for the client to have acknowledged that, 40 ms on a kept connection.
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                List<byte> read = [];
                do
                {
                    if (await RequestAsync(stream, read, connection) is not { } exchange)
                    {
                        return;
                    }
                    await handler(exchange);
                }
                while (keepAlive);
            }
        }
        catch (Exception gone) when (gone is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The client or the stand-in went first.
        }
        finally
        {
            Interlocked.Decrement(ref open);
        }
    }

    /// <summary>The next request on a connection, from what was read past the last one and what comes; null once the client
    /// closes before a whole head.</summary>
    private async Task<Exchange?> RequestAsync(NetworkStream stream, List<byte> read, int connection)
    {
        byte[] buffer = new byte[16 * 1024];
        int headEnd;
        while ((headEnd = IndexOf(read, HeadEnd)) < 0)
        {
            if (!await MoreAsync(stream, read, buffer))
            {
                return null;
            }
            // A TLS handshake's record (a client trying HTTPS first, as the SDK's registry client does) is closed at once.
            if (read is [0x16, 0x03, ..])
            {
                return null;
            }
        }
        string head = Encoding.ASCII.GetString([.. read.Take(headEnd + HeadEnd.Length)]);
        read.RemoveRange(0, headEnd + HeadEnd.Length);
        string[] lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
        }
        byte[]? body = headers.TryGetValue("Transfer-Encoding", out string? encoding) && encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase)
            ? await ChunksAsync(stream, read, buffer)
            : await TakeAsync(stream, read, buffer, headers.TryGetValue("Content-Length", out string? given) ? int.Parse(given, CultureInfo.InvariantCulture) : 0);
        if (body is null)
        {
            return null;
        }
        string[] request = lines[0].Split(' ');
        return new Exchange(connection, request[0], request[1], head, headers, body, stream, keepAlive, end.Token);
    }

    /// <summary>The body of a request sent in chunks; null once the client closes before its last. Trailers are read past.</summary>
    private async Task<byte[]?> ChunksAsync(NetworkStream stream, List<byte> read, byte[] buffer)
    {
        List<byte> body = [];
        while (await LineAsync(stream, read, buffer) is { } size)
        {
            int length = int.Parse(size.Split(';')[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (length == 0)
            {
                while (await LineAsync(stream, read, buffer) is { } trailer)
                {
                    if (trailer.Length == 0)
                    {
                        return [.. body];
                    }
                }
                return null;
            }
            if (await TakeAsync(stream, read, buffer, length) is not { } chunk || await LineAsync(stream, read, buffer) is null)
            {
                return null;
            }
            body.AddRange(chunk);
        }
        return null;
    }

    /// <summary>The next line, without its end; null once the client closes before it.</summary>
    private async Task<string?> LineAsync(NetworkStream stream, List<byte> read, byte[] buffer)
    {
        int length;
        while ((length = IndexOf(read, LineEnd)) < 0)
        {
            if (!await MoreAsync(stream, read, buffer))
            {
                return null;
            }
        }
        return await TakeAsync(stream, read, buffer, length + LineEnd.Length) is { } line ? Encoding.ASCII.GetString(line, 0, length) : null;
    }

    /// <summary>The next bytes, this many; null once the client closes before them.</summary>
    private async Task<byte[]?> TakeAsync(NetworkStream stream, List<byte> read, byte[] buffer, int length)
    {
        while (read.Count < length)
        {
            if (!await MoreAsync(stream, read, buffer))
            {
                return null;
            }
        }
        byte[] taken = [.. read.Take(length)];
        read.RemoveRange(0, length);
        return taken;
    }

    private async Task<bool> MoreAsync(NetworkStream stream, List<byte> read, byte[] buffer)
    {
        int more = await stream.ReadAsync(buffer, end.Token);
        read.AddRange(buffer.AsSpan(0, more));
        return more > 0;
    }

    private static int IndexOf(List<byte> read, byte[] wanted)
    {
        for (int at = 0; at <= read.Count - wanted.Length; at++)
        {
            int matched = 0;
            while (matched < wanted.Length && read[at + matched] == wanted[matched])
            {
                matched++;
            }
            if (matched == wanted.Length)
            {
                return at;
            }
        }
        return -1;
    }

    /// <summary>One request and the connection it came on, for the handler to answer.</summary>
    public sealed class Exchange
    {
        private readonly bool keepAlive;

        internal Exchange(int connection, string method, string path, string head, IReadOnlyDictionary<string, string> headers, byte[] body,
            NetworkStream stream, bool keepAlive, CancellationToken ending)
        {
            Connection = connection;
            Method = method;
            Path = path;
            Head = head;
            Headers = headers;
            Body = body;
            Stream = stream;
            this.keepAlive = keepAlive;
            Ending = ending;
        }

        /// <summary>The connection's number, from one, in the order clients made them.</summary>
        public int Connection { get; }

        public string Method { get; }

        /// <summary>The request's target as sent: its path and query.</summary>
        public string Path { get; }

        /// <summary>The request's method and target.</summary>
        public string Line => $"{Method} {Path}";

        /// <summary>The head as it came, its request line first and the blank line after it.</summary>
        public string Head { get; }

        public IReadOnlyDictionary<string, string> Headers { get; }

        public byte[] Body { get; }

        /// <summary>The connection, for an answer the handler sends in parts.</summary>
        public NetworkStream Stream { get; }

        /// <summary>Cancelled as the stand-in is disposed.</summary>
        public CancellationToken Ending { get; }

        public string? Header(string name) => Headers.TryGetValue(name, out string? value) ? value : null;

        /// <summary>An answer whole: its head (no Content-Type when there is no type; the extra header lines given, each ending
        /// in CRLF) and its body.</summary>
        public async Task ReplyAsync(int status, string? type, byte[] body, string headers = "")
        {
            await HeadAsync(status, type, body.Length, headers);
            await Stream.WriteAsync(body, Ending);
        }

        public Task ReplyAsync(int status, string? type, string body, string headers = "") => ReplyAsync(status, type, Encoding.UTF8.GetBytes(body), headers);

        /// <summary>An answer's head alone, for a body the handler writes itself.</summary>
        public async Task HeadAsync(int status, string? type, long length, string headers = "") =>
            await Stream.WriteAsync(HeadOf(status, type, $"Content-Length: {length}\r\n{headers}"), Ending);

        /// <summary>An answer whole, in chunks of a size, for a client that must read one without a Content-Length.</summary>
        public async Task ReplyInChunksAsync(int status, string? type, byte[] body, int chunk, string headers = "")
        {
            // The first chunk goes with the head, as a server sends it: a client may look for it without waiting.
            byte[] head = HeadOf(status, type, $"Transfer-Encoding: chunked\r\n{headers}");
            foreach (byte[] part in body.Chunk(chunk))
            {
                await Stream.WriteAsync((byte[])[.. head, .. Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{part.Length:x}\r\n")), .. part, .. LineEnd], Ending);
                head = [];
            }
            await Stream.WriteAsync((byte[])[.. head, .. "0\r\n\r\n"u8], Ending);
        }

        /// <summary>No answer: the request held until the client gives up and closes, or the stand-in goes.</summary>
        public async Task UntilClosedAsync()
        {
            byte[] buffer = new byte[4096];
            while (await Stream.ReadAsync(buffer, Ending) > 0)
            {
            }
        }

        private byte[] HeadOf(int status, string? type, string headers) => Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {Reason(status)}\r\n"
            + (type is null ? string.Empty : $"Content-Type: {type}\r\n") + headers + (keepAlive ? string.Empty : "Connection: close\r\n") + "\r\n");
    }
}

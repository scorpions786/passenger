using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Passenger.Tests.Tfvc;

/// <summary>Downloading and uploading files.</summary>
public sealed partial class StandInTfvc
{
    private const string PackedType = "application/gzip", PlainType = "application/octet-stream";

    /// <summary>An upload's fields in TEE's order; the file itself comes last.</summary>
    private static readonly string[] Fields = ["item", "wsname", "wsowner", "filelength", "hash", "range", "content"];

    /// <summary>What TEE heads each part with. The last says how it is packed for the way, which is not at all.</summary>
    private static readonly string[] PartHeaders = ["Content-Disposition", "Content-Type", "Content-Transfer-Encoding"];

    private readonly Dictionary<StandInPend, (Sent First, List<byte> Bytes)> arriving = [];
    private readonly List<StandInUpload> uploads = [];
    private readonly List<StandInDownload> downloads = [];

    /// <summary>Each upload taken, a range of a file each, in order.</summary>
    public IReadOnlyList<StandInUpload> Uploads => Kept(uploads);

    /// <summary>Each file downloaded, in order.</summary>
    public IReadOnlyList<StandInDownload> Downloads => Kept(downloads);

    private Reply Downloaded(StandInHttp.Exchange exchange)
    {
        int file = FileAsked(exchange);
        if (file == DestroyedFile || !contents.TryGetValue(file, out StandInContent? content))
        {
            throw new RefusedException("DestroyedContentUnavailableException", $"The content of file {file} is gone");
        }
        downloads.Add(new StandInDownload(file, content.Bytes.Length));
        // An empty file isn't packed: packed, it would no longer be empty.
        return options.GzipFiles && content.Bytes.Length > 0 ? new Reply(200, PackedType, Packed(content.Bytes)) : new Reply(200, PlainType, content.Bytes);
    }

    /// <summary>The file a download asks for, its address held to the one the server gave, which TEE keeps untouched: escaped
    /// once more, or no more, the signature doesn't hold.</summary>
    private int FileAsked(StandInHttp.Exchange exchange)
    {
        if (exchange.Method != "GET")
        {
            throw new MalformedException($"a download asked by {exchange.Method}");
        }
        string[] query = exchange.Path.Split('?', 2);
        IReadOnlyList<(string Name, string Value)> given = Read(query.Length == 2 ? query[1] : string.Empty);
        if (!int.TryParse(given.FirstOrDefault(part => part.Name == "fid").Value, NumberStyles.None, CultureInfo.InvariantCulture, out int file))
        {
            throw new MalformedException($"the download address {exchange.Path}, which names no file");
        }
        if (!given.SequenceEqual(Read(DownloadUrl(file))))
        {
            throw new MalformedException($"the download address {exchange.Path}, not as the server gave it");
        }
        return file;
    }

    /// <summary>A query's parts as a server reads them, a plus being a space.</summary>
    private static IReadOnlyList<(string Name, string Value)> Read(string query) => [.. query.Split('&').Select(part => part.Split('=', 2))
        .Select(part => (part[0], part.Length == 2 ? Uri.UnescapeDataString(part[1].Replace('+', ' ')) : string.Empty))];

    private Reply Uploaded(StandInHttp.Exchange exchange)
    {
        Sent sent = FormOf(exchange);
        StandInWorkspace workspace = Workspace(sent.Workspace, sent.Owner);
        StandInPend pend = workspace.Pends.Find(pend => StandInPaths.Same(pend.Target, sent.Item) && (pend.Types & Edited) != 0)
            ?? throw new RefusedException("ItemNotCheckedOutException", $"{sent.Item} has no change pending that needs its content");
        (Sent First, List<byte> Bytes) arrived = sent.From > 0 && arriving.TryGetValue(pend, out (Sent First, List<byte> Bytes) before) ? before : (sent, []);
        if (sent.From > arrived.Bytes.Count || !sent.IsOfTheSame(arrived.First))
        {
            throw new MalformedException($"bytes from {sent.From} of {sent.Item}, of which {arrived.Bytes.Count} came, or of another file than those");
        }
        // A range sent again, its answer lost, takes its own place: the last one too, after which the file was whole.
        arrived.Bytes.RemoveRange((int)sent.From, arrived.Bytes.Count - (int)sent.From);
        arrived.Bytes.AddRange(sent.Bytes);
        arriving[pend] = arrived;
        if (arrived.Bytes.Count == sent.Whole)
        {
            pend.Uploaded = Whole([.. arrived.Bytes], sent);
        }
        uploads.Add(new StandInUpload(pend.Target, workspace.Name, sent.From, sent.To, sent.Whole, sent.IsPacked));
        return new Reply(200, null, []);
    }

    private StandInContent Whole(byte[] arrived, Sent sent)
    {
        byte[] bytes = sent.IsPacked ? Unpacked(arrived) : arrived;
        return bytes.LongLength == sent.Length && Convert.ToBase64String(MD5.HashData(bytes)) == sent.Hash
            ? NewContent(bytes)
            : throw new MalformedException($"{sent.Item} arrived with {bytes.Length} bytes and another MD5 than was said of its {sent.Length}");
    }

    /// <summary>What an upload says, each field held to the form TEE writes it in.</summary>
    private static Sent FormOf(StandInHttp.Exchange exchange)
    {
        Part[] parts = Parts(exchange);
        if (!parts.Select(part => part.Name).SequenceEqual(Fields, StringComparer.Ordinal))
        {
            throw new MalformedException($"an upload of {string.Join(", ", parts.Select(part => part.Name))}, not of {string.Join(", ", Fields)}");
        }
        string item = parts[0].Text;
        if (!StandInPaths.IsServer(item) || !StandInPaths.Written(item) || StandInPaths.IsPattern(item))
        {
            throw new MalformedException($"an upload of \"{item}\", which is no server path");
        }
        Match range = Range().Match(parts[5].Text);
        if (!range.Success || !long.TryParse(parts[3].Text, NumberStyles.None, CultureInfo.InvariantCulture, out long length) || Convert.FromBase64String(parts[4].Text).Length != MD5.HashSizeInBytes)
        {
            throw new MalformedException($"an upload of the length \"{parts[3].Text}\", the hash \"{parts[4].Text}\" and the range \"{parts[5].Text}\", which TEE ends with a line's end");
        }
        Sent sent = new(item, parts[1].Text, parts[2].Text, length, parts[4].Text, Place("from"), Place("to"), Place("whole"), parts[6].Type == PackedType, parts[6].Bytes);
        return sent.To - sent.From + 1 == sent.Bytes.Length && sent.To < sent.Whole
            ? sent
            : throw new MalformedException($"{sent.Bytes.Length} bytes sent as {sent.From} to {sent.To} of {sent.Whole}");

        long Place(string name) => long.Parse(range.Groups[name].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>The parts of a form as TEE writes them: names in quotes, texts in UTF-8, the file without a charset, for
    /// which TEE says the server fails.</summary>
    private static Part[] Parts(StandInHttp.Exchange exchange)
    {
        Match boundary = Boundary().Match(exchange.Header("Content-Type") ?? string.Empty);
        if (exchange.Method != "POST" || !boundary.Success)
        {
            throw new MalformedException($"an upload by {exchange.Method} of the type \"{exchange.Header("Content-Type")}\"");
        }
        byte[] line = Encoding.ASCII.GetBytes($"\r\n--{boundary.Groups["text"].Value}");
        // The first boundary has no line before it: one put there reads as the others do.
        ReadOnlySpan<byte> left = [.. "\r\n"u8, .. exchange.Body];
        List<Part> parts = [];
        int at = left.IndexOf(line);
        for (left = left[(at == 0 ? line.Length : left.Length)..]; left.StartsWith("\r\n"u8); left = left[(at + line.Length)..])
        {
            left = left[2..];
            at = left.IndexOf(line);
            if (at < 0)
            {
                break;
            }
            parts.Add(OnePart(left[..at]));
        }
        return left is [(byte)'-', (byte)'-'] or [(byte)'-', (byte)'-', (byte)'\r', (byte)'\n'] ? [.. parts] : throw new MalformedException("an upload whose form doesn't end, or goes on past its end");
    }

    private static Part OnePart(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf("\r\n\r\n"u8);
        string head = Encoding.ASCII.GetString(bytes[..Math.Max(end, 0)]);
        string[][] lines = [.. head.Split("\r\n").Select(line => line.Split(": ", 2))];
        string? Header(string name) => lines.SingleOrDefault(line => line[0].Equals(name, StringComparison.OrdinalIgnoreCase))?[^1];
        bool isKnown = lines.All(line => line.Length == 2 && PartHeaders.Contains(line[0], StringComparer.OrdinalIgnoreCase)) && lines.DistinctBy(line => line[0], StringComparer.OrdinalIgnoreCase).Count() == lines.Length;
        Match disposition = Disposition().Match(isKnown ? Header(PartHeaders[0]) ?? string.Empty : string.Empty);
        bool isFile = disposition.Groups["file"].Success;
        string type = isKnown ? Header(PartHeaders[1]) ?? string.Empty : string.Empty;
        if (!disposition.Success || isFile != (disposition.Groups["name"].Value == Fields[^1])
            || (isFile ? type is not (PackedType or PlainType) : !type.Equals("text/plain; charset=utf-8", StringComparison.OrdinalIgnoreCase))
            || (Header(PartHeaders[2]) ?? (isFile ? "binary" : "8bit")) != (isFile ? "binary" : "8bit"))
        {
            throw new MalformedException($"a part of an upload headed {head}");
        }
        return new Part(disposition.Groups["name"].Value, type, bytes[(end + 4)..].ToArray());
    }

    [GeneratedRegex(@"^bytes=(?<from>\d+)-(?<to>-1|\d+)/(?<whole>\d+)\r\n\z", RegexOptions.CultureInvariant)]
    private static partial Regex Range();

    [GeneratedRegex(@"^multipart/form-data; *boundary=""?(?<text>[^""\s;]+)""?$", RegexOptions.CultureInvariant)]
    private static partial Regex Boundary();

    [GeneratedRegex(@"^form-data; name=""(?<name>\w+)""(?<file>; filename=""item"")?$", RegexOptions.CultureInvariant)]
    private static partial Regex Disposition();

    private sealed record Part(string Name, string Type, byte[] Bytes)
    {
        public string Text => Encoding.UTF8.GetString(Bytes);
    }

    /// <summary>One range of a file as its form says it.</summary>
    /// <param name="Length">The file's, unpacked, as its hash is of its bytes unpacked.</param>
    private sealed record Sent(string Item, string Workspace, string Owner, long Length, string Hash, long From, long To, long Whole, bool IsPacked, byte[] Bytes)
    {
        public bool IsOfTheSame(Sent other) => (Length, Hash, Whole, IsPacked) == (other.Length, other.Hash, other.Whole, other.IsPacked);
    }
}

/// <summary>One range of a file uploaded.</summary>
/// <param name="From">Its first byte's place among those sent, packed where the file is.</param>
/// <param name="Whole">How many are sent for the file.</param>
public sealed record StandInUpload(string ServerPath, string Workspace, long From, long To, long Whole, bool IsPacked);

/// <summary>One file downloaded, by its number in the address the server gave, and its bytes unpacked.</summary>
public sealed record StandInDownload(int File, long Length);

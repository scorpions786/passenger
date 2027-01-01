using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Passenger.Tfvc;

/// <summary>A line of a workspace's journal: what is about to be done to its files, and what became of it. Each is written
/// whole behind a checksum of its own, so one a crash cut short is told from one that says something.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "k")]
[JsonDerivedType(typeof(BegunLine), "journal")]
[JsonDerivedType(typeof(StageLine), "stage")]
[JsonDerivedType(typeof(ClaimLine), "claim")]
[JsonDerivedType(typeof(LandedLine), "landed")]
[JsonDerivedType(typeof(DoneLine), "done")]
[JsonDerivedType(typeof(EditLine), "edit")]
[JsonDerivedType(typeof(FreeLine), "free")]
internal abstract record JournalLine;

/// <summary>The journal's first line. Its <paramref name="Log"/> is another wherever it was begun anew, so a reader knows to read it from its start.</summary>
internal sealed record BegunLine(int Form, string Log, Guid Collection, string Workspace, string Owner) : JournalLine;

/// <summary>A line of one batch of files.</summary>
internal abstract record BatchLine(string Id) : JournalLine;

/// <summary>A batch is to be brought: the files it may make and the rows it may lower. It claims nothing yet.</summary>
/// <param name="Tops">All the workspace maps, looked through where a home is no longer where it was.</param>
internal sealed record StageLine(string Id, ImmutableArray<string> Tops, ImmutableArray<JournalHome> Homes, ImmutableArray<JournalPath> Paths, ImmutableArray<JournalRow> Rows) : BatchLine(Id);

/// <summary>Its files are about to be changed, but those of the units left. After its last line it takes the batch up again,
/// where the disk turns out to have lost what it did.</summary>
internal sealed record ClaimLine(string Id, ImmutableArray<int> Left, ImmutableArray<JournalBrought> Brought) : BatchLine(Id);

/// <summary>Each unit is in its places, or left as it was, or back. Its paths are claimed no more.</summary>
internal sealed record LandedLine(string Id, ImmutableArray<int> Backs) : BatchLine(Id);

/// <summary>The server knows of it, and nothing of it is left but the files named.</summary>
internal sealed record DoneLine(string Id, ImmutableArray<JournalLitter> Litter) : BatchLine(Id);

/// <summary>Files the person checked out, theirs until they are freed: no batch touches them.</summary>
internal sealed record EditLine(ImmutableArray<EditedPath> Paths) : JournalLine;

internal sealed record FreeLine(ImmutableArray<string> Paths) : JournalLine;

/// <summary>A folder that holds a batch's own files, and which folder it is, as another disk may come to stand there.</summary>
internal readonly record struct JournalHome(string At, ulong Device, ulong File);

/// <summary>A file as its folder tells it from itself changed and from another with the same bytes, without reading it.</summary>
/// <param name="File">Its number on its disk; 0 where that gives none.</param>
internal readonly record struct JournalStamp(ulong File, long Length, DateTime Written);

/// <summary>A path of a batch, as it stands and as it is to be.</summary>
/// <param name="Home">Which of the batch's homes its own files lie in.</param>
internal sealed record JournalPath(string At, int Unit, int Home)
{
    /// <summary>How it was spelled, its name or a folder's above it, where only that changes: the disk takes both for one.</summary>
    public string? Was { get; init; }

    /// <summary>Whether it is its own name that changes so.</summary>
    public bool IsNamedAnew => Was is { } was && !Path.GetFileName(was.AsSpan()).SequenceEqual(Path.GetFileName(At.AsSpan()));

    /// <summary>The file that is to go from it.</summary>
    public JournalBefore? Before { get; init; }

    /// <summary>The very file that stood there as its batch was staged.</summary>
    public JournalStamp? Had { get; init; }

    /// <summary>When that file came (<see cref="FileIdentity.BornAt"/>): a disk may give its number to another once it is gone,
    /// as to a copy put back.</summary>
    public DateTime? Born { get; init; }

    /// <summary>The file that is to stand there.</summary>
    public JournalAfter? After { get; init; }

    /// <summary>Whether that file stands there already, so nothing is brought: it is only marked, looked at and told.</summary>
    public bool Stands { get; init; }

    /// <summary>A folder's: whether it is to be there, or to go once it is empty.</summary>
    public bool? Folder { get; init; }
}

/// <param name="IsServers">Whether the server has these bytes, so that they needn't be kept.</param>
internal sealed record JournalBefore(Md5 Hash, bool IsServers);

/// <param name="Hash">Null where the server gave none: what was brought then tells it.</param>
/// <param name="Executable">Whether it may be run, where the server says so.</param>
/// <param name="Written">When it was checked in, for a workspace whose files have that moment.</param>
internal sealed record JournalAfter(Md5? Hash, bool ReadOnly, bool? Executable = null, DateTimeOffset? Written = null);

/// <summary>An item the workspace has, or is to have.</summary>
/// <param name="Lowers">Whether the server is told first that it isn't here.</param>
internal sealed record JournalRow(int ItemId, JournalHad? From, JournalHad? To, bool Lowers = false);

/// <summary>A version of an item at one of the batch's paths.</summary>
/// <param name="Told">The path as the workspace names it, where a link makes that another than the disk does.</param>
internal sealed record JournalHad(string Item, int Path, int Version, string? Told = null);

/// <summary>A file brought for a path, as its batch leaves it.</summary>
/// <param name="Hash">What it holds, where the server didn't say.</param>
internal readonly record struct JournalBrought(int Path, JournalStamp File, Md5? Hash = null);

internal readonly record struct JournalLitter(int Path, LandingName Name);

/// <summary>A file the person checked out, with the version and bytes it was made from.</summary>
public sealed record EditedPath(string At, string Item, int ItemId, int Version, Md5? Hash);

/// <summary>A line's form on the disk: sixteen digits of its own SHA-256, a space, and JSON.</summary>
internal static class JournalText
{
    /// <summary>The form of journal written here; another's is left alone.</summary>
    public const int Form = 1;

    private const int Digits = 16;
    private const byte End = (byte)'\n';

    /// <summary>Paths stay as they are written, whatever their script.</summary>
    private static readonly JournalJson Json = new(new JsonSerializerOptions(JournalJson.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static byte[] Written(JournalLine line)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(line, Json.JournalLine);
        byte[] written = new byte[Digits + 1 + json.Length + 1];
        Sum(json, written);
        written[Digits] = (byte)' ';
        json.CopyTo(written, Digits + 1);
        written[^1] = End;
        return written;
    }

    /// <summary>Reads the whole lines <paramref name="bytes"/> begins with, and answers how many bytes they are: what comes
    /// after was cut short. Throws <see cref="JsonException"/> at a whole line that isn't understood, and
    /// <see cref="InvalidDataException"/> where a broken one has a whole one after it.</summary>
    public static int Read(ReadOnlySpan<byte> bytes, Action<JournalLine> take)
    {
        int at = 0;
        while (bytes[at..].IndexOf(End) is >= 0 and int length && IsWhole(bytes.Slice(at, length)))
        {
            take(JsonSerializer.Deserialize(bytes.Slice(at, length)[(Digits + 1)..], Json.JournalLine) ?? throw new JsonException());
            at += length + 1;
        }
        for (ReadOnlySpan<byte> rest = bytes[at..]; rest.IndexOf(End) is >= 0 and int length; rest = rest[(length + 1)..])
        {
            if (IsWhole(rest[..length]))
            {
                throw new InvalidDataException();
            }
        }
        return at;
    }

    private static bool IsWhole(ReadOnlySpan<byte> line)
    {
        Span<byte> sum = stackalloc byte[Digits];
        if (line.Length <= Digits || line[Digits] != ' ')
        {
            return false;
        }
        Sum(line[(Digits + 1)..], sum);
        return sum.SequenceEqual(line[..Digits]);
    }

    private static void Sum(ReadOnlySpan<byte> json, Span<byte> digits)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(json, hash);
        Convert.TryToHexStringLower(hash[..(Digits / 2)], digits, out _);
    }
}

/// <summary>What the journal's lines hold, none of it passed over where it is unknown: a newer Passenger wrote it.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, UseStringEnumConverter = true, Converters = [typeof(Md5Json)])]
[JsonSerializable(typeof(JournalLine))]
internal sealed partial class JournalJson : JsonSerializerContext;

/// <summary>A hash as requests carry it.</summary>
internal sealed class Md5Json : JsonConverter<Md5>
{
    public override Md5 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Md5.Read(reader.GetString()) ?? throw new JsonException();

    public override void Write(Utf8JsonWriter writer, Md5 value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

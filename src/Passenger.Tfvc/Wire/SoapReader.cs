using System.Globalization;
using System.Text;
using System.Xml;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>An answer read as it comes, never held whole: a Get of a large project is a quarter of a million rows. What is
/// not known is passed over, as Microsoft's client does; a value that is not as its name has it is refused
/// (<see cref="MalformedException"/>), never guessed.</summary>
internal sealed class SoapReader : IDisposable
{
    /// <summary>How much of a value a refusal shows.</summary>
    private const int LongestShown = 40;

    /// <summary>How deep an answer nests at most: far past any of the protocol's, short of where a reader of its own kind
    /// within it runs out of stack.</summary>
    private const int Deepest = 128;

    /// <summary>The most one value holds, in memory whole: many times the longest comment.</summary>
    private const int LongestValue = 16 << 20;

    /// <summary>The most a list given back whole holds, a changeset of a quarter of a million changes among them.</summary>
    public const long MostHeld = 512L << 20;

    private static readonly XmlReaderSettings Settings = new()
    {
        Async = true,
        CloseInput = true,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        // A comment kept since before XML was checked may hold a character XML has no place for, written by its number.
        CheckCharacters = false,
    };

    private readonly XmlReader xml;
    private readonly IHeldParts parts;

    public SoapReader(Stream body)
    {
        XmlReaderSettings own = Settings.Clone();
        own.NameTable = new FewNames();
        xml = XmlReader.Create(Streams.HoldingEach(body, LongestValue, Words.Code("XML"), out parts), own);
    }

    /// <summary>What the caller the rows are handed to threw, which says nothing of the answer.</summary>
    public Exception? Own { get; private set; }

    /// <summary>The name of the element or attribute the reader is at, without its prefix.</summary>
    public string Name => xml.LocalName;

    /// <summary>The value of the attribute the reader is at.</summary>
    public string Text => xml.Value;

    /// <summary>The element the reader is at, for <see cref="ChildAsync"/>, taken before its attributes are read.</summary>
    public Place Here() => new(xml.Depth, xml.IsEmptyElement);

    /// <summary>Goes to the document's one element.</summary>
    public async ValueTask<Place> RootAsync()
    {
        while (await ReadAsync().ConfigureAwait(false))
        {
            if (xml.NodeType == XmlNodeType.Element)
            {
                return Here();
            }
        }
        throw Early();
    }

    /// <summary>Goes to an element's next attribute, but for those that only say what a name means; false past the last,
    /// back at the element.</summary>
    public bool NextAttribute()
    {
        while (xml.MoveToNextAttribute())
        {
            if (xml.NamespaceURI.Length == 0)
            {
                return true;
            }
        }
        xml.MoveToElement();
        return false;
    }

    /// <summary>Goes to the next element right within <paramref name="parent"/>, past whatever is left of the one before;
    /// false at the parent's end.</summary>
    public async ValueTask<bool> ChildAsync(Place parent)
    {
        if (parent.Empty)
        {
            return false;
        }
        // Asked again once its end was reached (a list passed over whole), it is still at its end.
        while (!(xml.NodeType == XmlNodeType.EndElement && xml.Depth == parent.Depth))
        {
            await NextAsync().ConfigureAwait(false);
            if (xml.NodeType == XmlNodeType.Element && xml.Depth == parent.Depth + 1)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Hands each element of a name right within the one the reader is at to <paramref name="row"/>, in turn.</summary>
    public async ValueTask EachAsync(string name, Func<SoapReader, ValueTask> row)
    {
        Place here = Here();
        while (await ChildAsync(here).ConfigureAwait(false))
        {
            if (Name == name)
            {
                await row(this).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Hands a row to the caller, with where among the lists it stands.</summary>
    public async ValueTask HandAsync<TOf, T>(Func<TOf, T, ValueTask> row, TOf of, T one)
    {
        try
        {
            await row(of, one).ConfigureAwait(false);
        }
        catch (Exception own)
        {
            Own = own;
            throw;
        }
    }

    public async ValueTask<List<T>> ListAsync<T>(string name, Func<SoapReader, ValueTask<T>> row)
    {
        List<T> rows = [];
        long before = parts.Whole;
        await EachAsync(name, async soap =>
        {
            rows.Add(await row(soap).ConfigureAwait(false));
            if (parts.Whole - before > MostHeld)
            {
                throw TooLarge(MostHeld);
            }
        }).ConfigureAwait(false);
        return rows;
    }

    public ValueTask<List<T>> ListAsync<T>(string name, Func<SoapReader, T> row) => ListAsync(name, soap => ValueTask.FromResult(row(soap)));

    /// <summary>The words of the element the reader is at, spaces and all; empty where it has none.</summary>
    public async ValueTask<string> TextAsync()
    {
        Place here = Here();
        if (here.Empty)
        {
            return string.Empty;
        }
        string only = string.Empty;
        StringBuilder? more = null;
        while (true)
        {
            await NextAsync().ConfigureAwait(false);
            switch (xml.NodeType)
            {
                case XmlNodeType.EndElement when xml.Depth == here.Depth:
                    return more?.ToString() ?? only;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                    string part = await xml.GetValueAsync().ConfigureAwait(false);
                    if (only.Length == 0 && more is null)
                    {
                        only = part;
                    }
                    else
                    {
                        more = (more ?? new StringBuilder(only)).Append(part);
                        if (more.Length > LongestValue)
                        {
                            throw TooLarge(LongestValue);
                        }
                    }
                    break;
            }
        }
    }

    public async ValueTask<int> NumberAsync() => Number(await TextAsync().ConfigureAwait(false));

    public async ValueTask<bool> FlagAsync() => Flag(await TextAsync().ConfigureAwait(false));

    public async ValueTask<Md5?> HashAsync() => Hash(await TextAsync().ConfigureAwait(false));

    /// <summary>The attribute's value as a number.</summary>
    public int Number() => Number(Text);

    public long Long() => long.TryParse(Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value) ? value : throw Unexpected(Text);

    public bool Flag() => Flag(Text);

    public Guid Id() => Guid.TryParse(Text, out Guid value) ? value : throw Unexpected(Text);

    public Md5? Hash() => Hash(Text);

    /// <summary>The attribute's value as a path on this machine.</summary>
    public string? Local() => Text is { Length: > 0 } path ? LocalPaths.FromServer(path) : null;

    public T Named<T>()
        where T : struct, Enum => WireNames<T>.Find(Text, out T value) ? value : throw Unexpected(Text);

    /// <summary>A change by its bits, those Passenger has no name for refused, as what they say of the item isn't known.</summary>
    public ChangeKinds Bits()
    {
        int bits = Number();
        return (bits & ~(((int)ChangeKinds.Property << 1) - 1)) == 0 ? (ChangeKinds)bits : throw Unexpected(Text);
    }

    /// <summary>A change by its names, for a server that writes no bits.</summary>
    public ChangeKinds Kinds()
    {
        ChangeKinds kinds = ChangeKinds.None;
        ReadOnlySpan<char> names = Text;
        foreach (Range name in names.Split(' '))
        {
            if (!names[name].IsEmpty)
            {
                kinds |= WireNames<ChangeKinds>.Find(names[name].ToString(), out ChangeKinds kind) ? kind : throw Unexpected(Text);
            }
        }
        return kinds;
    }

    public DateTimeOffset Moment() => Moment(Text);

    /// <summary>A moment, in UTC where it names no zone; .NET's first moment, which a server writes for none, in any.</summary>
    public DateTimeOffset Moment(string text) =>
        text.StartsWith("0001-01-01", StringComparison.Ordinal) ? DateTimeOffset.MinValue
            : DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowLeadingWhite | DateTimeStyles.AllowTrailingWhite,
                out DateTimeOffset value) ? value : throw Unexpected(text);

    /// <summary>The value the element the reader is at says it is of (<c>xsi:type</c>): a number, a flag, a list, else its
    /// words.</summary>
    public async ValueTask<object?> AnyAsync()
    {
        Place here = Here();
        string type = xml.GetAttribute("type", SoapWriter.Instance) ?? string.Empty;
        switch (type[(type.IndexOf(':', StringComparison.Ordinal) + 1)..])
        {
            case "int":
                return await NumberAsync().ConfigureAwait(false);
            case "boolean":
                return await FlagAsync().ConfigureAwait(false);
            case "ArrayOfAnyType":
                List<object?> items = [];
                while (await ChildAsync(here).ConfigureAwait(false))
                {
                    items.Add(await AnyAsync().ConfigureAwait(false));
                }
                return items;
            default:
                return await TextAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() => xml.Dispose();

    /// <summary>A value that is not as its name has it.</summary>
    public MalformedException Unexpected(string value) => new(TfvcWords.Unexpected(Words.Code(Name), Words.Verbatim(TextCuts.To(value, LongestShown))));

    /// <summary>An answer without what it is asked for.</summary>
    public static MalformedException Without(string name) => new(TfvcWords.Without(Words.Code(name)));

    /// <summary>An answer, or a value in it, past the most that is held.</summary>
    public static MalformedException TooLarge(long most) => new(most == LongestValue ? TfvcWords.ValueTooLarge(Sizes.Words(most)) : TfvcWords.TooLarge(Sizes.Words(most)));

    /// <summary>An answer that stops before its end.</summary>
    public static MalformedException Early(Exception? unread = null) => new(TfvcWords.EndsEarly, unread);

    private int Number(string text) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : throw Unexpected(text);

    private bool Flag(string text) => text switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => throw Unexpected(text),
    };

    private Md5? Hash(string text) => text.Length == 0 ? null : Md5.Read(text) ?? throw Unexpected(text);

    private async ValueTask NextAsync()
    {
        parts.Anew();
        if (!await ReadAsync().ConfigureAwait(false))
        {
            throw Early();
        }
        if (xml.Depth > Deepest)
        {
            throw new MalformedException(TfvcWords.TooDeep);
        }
    }

    /// <summary>Reads on, an answer that ended told from one that is no XML.</summary>
    private async ValueTask<bool> ReadAsync()
    {
        try
        {
            return await xml.ReadAsync().ConfigureAwait(false);
        }
        catch (XmlException unread) when (parts.Ended)
        {
            throw Early(unread);
        }
    }

    /// <summary>The names of an answer, which a reader keeps each of: far more than the protocol's, short of an answer that
    /// makes up new ones without end.</summary>
    private sealed class FewNames : NameTable
    {
        private const int Most = 1 << 18;

        /// <summary>What a name costs beside its characters.</summary>
        private const int Each = 32;

        private int held;

        public override string Add(string key) => Get(key) ?? base.Add(Counted(key.Length, key));

        public override string Add(char[] key, int start, int len) => Get(key, start, len) ?? base.Add(Counted(len, key), start, len);

        private T Counted<T>(int length, T key)
        {
            held += length + Each;
            return held <= Most ? key : throw new MalformedException(TfvcWords.TooManyNames);
        }
    }

    /// <summary>An element, as the reader came to it.</summary>
    internal readonly record struct Place(int Depth, bool Empty);
}

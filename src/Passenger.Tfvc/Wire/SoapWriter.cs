using System.Globalization;
using System.Text;
using System.Xml;
using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A SOAP 1.2 request's body, each part named and in the order Microsoft's client writes it (its tests hold it to
/// that, tests/Passenger.Tests/Tfvc/TfvcRequests.json), what is null left out. Line breaks are written so that a comment
/// keeps them, which XML alone would even out.</summary>
internal sealed class SoapWriter
{
    public const string Envelope = "http://www.w3.org/2003/05/soap-envelope";
    public const string Instance = "http://www.w3.org/2001/XMLSchema-instance";
    private const string Schema = "http://www.w3.org/2001/XMLSchema";

    /// <summary>How much of a value that can't be sent is shown, and how much of it before the character that keeps it.</summary>
    private const int LongestShown = 80;
    private const int ShownBefore = 60;

    private static readonly XmlWriterSettings Settings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        NewLineHandling = NewLineHandling.Entitize,
        CloseOutput = false,
    };

    private readonly XmlWriter xml;

    private SoapWriter(XmlWriter xml)
    {
        this.xml = xml;
    }

    /// <summary>An operation's request whole, its parameters written by <paramref name="writing"/>.</summary>
    public static ReadOnlyMemory<byte> Request(string names, string operation, Action<SoapWriter> writing)
    {
        MemoryStream body = new();
        using (XmlWriter xml = XmlWriter.Create(body, Settings))
        {
            xml.WriteStartElement("soap", "Envelope", Envelope);
            xml.WriteAttributeString("xmlns", "xsi", null, Instance);
            xml.WriteAttributeString("xmlns", "xsd", null, Schema);
            xml.WriteStartElement("soap", "Body", Envelope);
            xml.WriteStartElement(operation, names);
            writing(new SoapWriter(xml));
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return body.GetBuffer().AsMemory(0, (int)body.Length);
    }

    public void Text(string name, string? value)
    {
        if (value is not null)
        {
            Begin(name);
            try
            {
                xml.WriteString(value);
            }
            catch (ArgumentException refused)
            {
                throw Unwritable(value, refused);
            }
            End();
        }
    }

    public void Number(string name, int value) => Text(name, value.ToString(CultureInfo.InvariantCulture));

    public void Flag(string name, bool value) => Text(name, value ? "true" : "false");

    /// <summary>An element for each of a list's items within one for the list, written though it holds none.</summary>
    public void Each<T>(string name, IEnumerable<T> items, Action<T> writing)
    {
        Begin(name);
        foreach (T item in items)
        {
            writing(item);
        }
        End();
    }

    public void Begin(string name) => xml.WriteStartElement(name);

    public void End() => xml.WriteEndElement();

    public void Attribute(string name, string? value)
    {
        if (value is null)
        {
            return;
        }
        try
        {
            xml.WriteAttributeString(name, value);
        }
        catch (ArgumentException refused)
        {
            throw Unwritable(value, refused);
        }
    }

    public void Attribute(string name, int value) => Attribute(name, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>Which of several kinds the element begun is, where the request takes any of them.</summary>
    public void Kind(string type) => xml.WriteAttributeString("xsi", "type", Instance, type);

    public void Item(string name, ItemSpec? item)
    {
        if (item is not null)
        {
            Begin(name);
            Attribute("item", PathOf(item.Item));
            Attribute("recurse", WireNames<RecursionType>.Of(item.Recursion));
            Attribute("did", item.DeletionId);
            End();
        }
    }

    public void Items(string name, IEnumerable<ItemSpec> items) => Each(name, items, item => Item("ItemSpec", item));

    public void Version(string name, VersionSpec? version)
    {
        if (version is null)
        {
            return;
        }
        Begin(name);
        switch (version)
        {
            case VersionSpec.Changeset changeset:
                Kind("ChangesetVersionSpec");
                Attribute("cs", changeset.Number);
                break;
            case VersionSpec.Date date:
                Kind("DateVersionSpec");
                Attribute("date", date.Moment.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                break;
            case VersionSpec.Label label:
                Kind("LabelVersionSpec");
                Attribute("label", label.Name);
                Attribute("scope", label.Scope);
                break;
            case VersionSpec.Workspace workspace:
                Kind("WorkspaceVersionSpec");
                Attribute("name", workspace.Name);
                Attribute("owner", workspace.Owner);
                break;
            default:
                Kind("LatestVersionSpec");
                break;
        }
        End();
    }

    /// <summary>The writer's own refusal of a character XML has no place for.</summary>
    private static TfvcFailure Unwritable(string value, ArgumentException refused)
    {
        int at = Enumerable.Range(0, value.Length).First(place => !HasPlace(value, place));
        string cut = TextCuts.Around(value, at, LongestShown, ShownBefore).Text;
        // A line break would tear the sentence apart, and what can't be sent can hardly be shown.
        string shown = string.Concat(cut.EnumerateRunes().Select(rune => Rune.IsWhiteSpace(rune) ? " " : Rune.IsControl(rune) ? "\uFFFD" : rune.ToString()));
        return new TfvcFailure(TfvcFailureKind.Unwritable, TfvcWords.Unwritable(text: Words.Verbatim(shown), character: Words.Code(string.Create(CultureInfo.InvariantCulture, $"U+{(int)value[at]:X4}"))), refused);
    }

    private static bool HasPlace(string text, int at) => XmlConvert.IsXmlChar(text[at])
        || (at + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[at + 1], text[at]))
        || (at > 0 && XmlConvert.IsXmlSurrogatePair(text[at], text[at - 1]));

    /// <summary>A server's path as it is; one on this machine as servers take it.</summary>
    public static string PathOf(string path) => path.StartsWith("$/", StringComparison.Ordinal) ? path : LocalPaths.ToServer(path);
}

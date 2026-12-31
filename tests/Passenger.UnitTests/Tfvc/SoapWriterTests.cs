using System.Text;
using System.Xml.Linq;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>What a TFVC request says in SOAP (<see cref="SoapWriter"/>), read back as a server reads it.</summary>
public class SoapWriterTests
{
    private static readonly XNamespace Names = "http://example.com/names";
    private static readonly XNamespace Instance = SoapWriter.Instance;

    [Fact]
    public void A_request_is_its_operation_in_an_envelope_with_what_is_null_left_out()
    {
        XElement asked = Asked(soap =>
        {
            soap.Text("workspaceName", "WORK");
            soap.Text("ownerName", null);
            soap.Item("item", null);
            soap.Version("version", null);
            soap.Number("most", -1);
            soap.Flag("downloads", true);
            soap.Each("items", Array.Empty<string>(), _ => { });
        });

        Assert.Equal(["workspaceName=WORK", "most=-1", "downloads=true", "items="], asked.Elements().Select(part => $"{part.Name.LocalName}={part.Value}"));
        Assert.All(asked.DescendantsAndSelf(), part => Assert.Equal(Names, part.Name.Namespace));
    }

    [Fact]
    public void A_comments_line_breaks_and_spaces_are_kept_as_written()
    {
        const string comment = "  Fixes the build\r\n\r\n<T> & \"quotes\"\n\tlast\r ";

        // Read as a server's parser reads it, which evens out line breaks not written by their number.
        Assert.Equal(comment, Asked(soap => soap.Text("Comment", comment)).Element(Names + "Comment")!.Value);
        Assert.Equal(comment, Asked(soap =>
        {
            soap.Begin("note");
            soap.Attribute("val", comment);
            soap.End();
        }).Element(Names + "note")!.Attribute("val")!.Value);
    }

    [Fact]
    public void A_character_no_request_can_carry_is_refused_before_anything_is_sent_showing_it_and_what_holds_it() => Cases.Each<(string Name, Action<SoapWriter> Writing, string Shown, string Character)>(
    [
        ("a comment of two lines", soap => soap.Text("Comment", "Fixes 😀\na\u0001b"), "Fixes 😀 a�b", "U+0001"),
        ("half an emoji in a path", soap =>
        {
            soap.Begin("ItemSpec");
            soap.Attribute("item", "$/Shop/a\uD800.cs");
            soap.End();
        }, "$/Shop/a�.cs", "U+D800"),
        ("far into a long text", soap => soap.Text("Comment", new string('x', 500) + "\u0002" + new string('y', 500)), $"…{new string('x', 60)}�{new string('y', 19)}…", "U+0002"),
    ], row =>
    {
        TfvcFailure refused = Assert.Throws<TfvcFailure>(() => Asked(row.Writing));

        Assert.Equal((TfvcFailureKind.Unwritable, false), (refused.Kind, refused.MayHaveRun));
        Assert.Equal(TfvcWords.Unwritable(text: Words.Verbatim(row.Shown), character: Words.Code(row.Character)).English, refused.Why.English);
    }, row => row.Name);

    [Fact]
    public void A_version_names_its_kind_and_what_tells_it() => Cases.Each<(VersionSpec Version, string Written)>(
    [
        (VersionSpec.Newest, "LatestVersionSpec"),
        (new VersionSpec.Changeset(1234), "ChangesetVersionSpec cs=1234"),
        (new VersionSpec.Date(new DateTimeOffset(2026, 3, 29, 2, 30, 0, 250, TimeSpan.FromHours(2))), "DateVersionSpec date=2026-03-29T00:30:00.250Z"),
        (new VersionSpec.Label("v1", "$/Shop"), "LabelVersionSpec label=v1 scope=$/Shop"),
        (new VersionSpec.Label("v1", null), "LabelVersionSpec label=v1"),
        (new VersionSpec.Workspace("WORK", "jane"), "WorkspaceVersionSpec name=WORK owner=jane"),
    ], row =>
    {
        XElement version = Asked(soap => soap.Version("version", row.Version)).Element(Names + "version")!;

        Assert.Equal(row.Written, string.Join(' ', version.Attributes().Select(part => part.Name == Instance + "type" ? part.Value : $"{part.Name.LocalName}={part.Value}")));
    });

    [Fact]
    public void An_item_is_named_as_the_server_has_it_or_as_servers_take_this_machines_paths()
    {
        string local = OperatingSystem.IsWindows() ? @"C:\work\a b.cs" : "/work/a b.cs";
        XElement items = Asked(soap => soap.Items("items", [new ItemSpec("$/Shop/a.cs", RecursionType.Full), new ItemSpec(local, DeletionId: 7)])).Element(Names + "items")!;

        Assert.Equal(["ItemSpec item=$/Shop/a.cs recurse=Full did=0", $"ItemSpec item={(OperatingSystem.IsWindows() ? local : @"U:\work\a b.cs")} recurse=None did=7"],
            items.Elements().Select(item => $"{item.Name.LocalName} {string.Join(' ', item.Attributes().Select(part => $"{part.Name}={part.Value}"))}"));
    }

    /// <summary>The operation's element of a request, its envelope checked on the way.</summary>
    private static XElement Asked(Action<SoapWriter> writing)
    {
        XElement envelope = XDocument.Parse(Encoding.UTF8.GetString(SoapWriter.Request(Names.NamespaceName, "Ask", writing).Span), LoadOptions.PreserveWhitespace).Root!;
        XNamespace soap = SoapWriter.Envelope;
        Assert.Equal(soap + "Envelope", envelope.Name);
        XElement body = Assert.Single(envelope.Elements());
        Assert.Equal(soap + "Body", body.Name);
        XElement asked = Assert.Single(body.Elements());
        Assert.Equal(Names + "Ask", asked.Name);
        return asked;
    }
}

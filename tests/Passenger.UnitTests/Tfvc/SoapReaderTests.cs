using System.Text;
using System.Xml;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>What is read of a TFVC server's answers (<see cref="SoapReader"/> and the rows it reads).</summary>
public class SoapReaderTests
{
    private const string Hash = "1B2M2Y8AsgTpgAmY7PhCfg==";

    [Fact]
    public async Task What_is_not_known_is_passed_over_and_the_rest_read()
    {
        using SoapReader soap = Reader("""
            <?xml version="1.0"?>
            <!-- a proxy's -->
            <Answer xmlns="http://example.com/names">
              <Unknown a="1"><Row n="9"/>words</Unknown>
              <Rows><Row n="1"><Deep><Row n="8"/></Deep></Row><Other/><Row n="2"/></Rows>
              <Rows/>
              <Last>3</Last>
            </Answer>
            """);
        List<string> read = [];

        SoapReader.Place answer = await soap.RootAsync();
        while (await soap.ChildAsync(answer))
        {
            if (soap.Name == "Rows")
            {
                List<int> rows = await soap.ListAsync("Row", row => row.NextAttribute() ? row.Number() : 0);
                read.Add($"Rows {string.Join(',', rows)}");
            }
            else
            {
                read.Add(soap.Name == "Last" ? $"Last {await soap.NumberAsync()}" : soap.Name);
            }
        }

        Assert.Equal(["Unknown", "Rows 1,2", "Rows ", "Last 3"], read);
    }

    [Fact]
    public Task Words_are_read_whole_however_they_are_written() => Cases.EachAsync<(string Xml, string Words)>(
    [
        ("<Comment/>", ""),
        ("<Comment></Comment>", ""),
        ("<Comment>  a &lt;b&gt;&#xD;\n c </Comment>", "  a <b>\r\n c "),
        ("<Comment>a<![CDATA[<b>]]>c</Comment>", "a<b>c"),
        ("<Comment>\n\n</Comment>", "\n\n"),
        // Kept since before a server checked what it was sent.
        ("<Comment>a&#x1;b</Comment>", "a\u0001b"),
    ], async row =>
    {
        using SoapReader soap = Reader(row.Xml);
        await soap.RootAsync();

        Assert.Equal(row.Words, await soap.TextAsync());
    });

    [Fact]
    public Task An_answer_that_is_not_as_it_should_be_is_refused_never_guessed() => Cases.EachAsync<string>(
    [
        "<Item type=\"Symlink\"/>",
        "<Item cs=\"12x\"/>",
        "<Item cs=\"99999999999\"/>",
        "<Item len=\"1.5\"/>",
        "<Item hash=\"AAAA\"/>",
        "<Item date=\"yesterday\"/>",
        "<Item date=\"01/02/2026 03:04:05\"/>",
        "<Item date=\"2026-01-02\"/>",
        "<Item ct=\"1073741824\"/>",
    ], async xml =>
    {
        using SoapReader soap = Reader(xml);
        await soap.RootAsync();

        Assert.Throws<MalformedException>(() => VersionedItem.Read(soap));
    });

    [Fact]
    public async Task A_flag_that_is_none_is_refused()
    {
        using SoapReader soap = Reader("<GetOperation il=\"yes\"/>");
        await soap.RootAsync();

        await Assert.ThrowsAsync<MalformedException>(async () => await GetOperation.ReadAsync(soap));
    }

    /// <summary>What reads within itself would run out of stack, which ends Passenger, and one value without end would fill
    /// its memory: both are refused as an answer that can't be read, where many long values in turn are read.</summary>
    [Fact]
    public Task An_answer_that_nests_or_goes_on_without_end_is_refused() => Cases.EachAsync<(string Name, Func<Stream> Answer, Func<SoapReader, Task> Read, Type? Refusal)>(
    [
        ("lists in lists", () => Nested("<v xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" i:type=\"ArrayOfAnyType\">", "<anyType xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" i:type=\"ArrayOfAnyType\">"),
            async soap => await soap.AnyAsync(), typeof(MalformedException)),
        ("reasons in reasons", () => Nested("<Fault><Code>", "<Subcode>"), async soap => await SoapFault.ReadAsync(soap), typeof(MalformedException)),
        ("words without end", () => new Endless("<Comment>"u8.ToArray()), async soap => await soap.TextAsync(), typeof(PastMostException)),
        ("long words in turn", () => new MemoryStream(Encoding.UTF8.GetBytes($"<Rows>{string.Concat(Enumerable.Repeat($"<Row>{new string('x', 1 << 20)}</Row>", 20))}</Rows>")),
            async soap => Assert.Equal(20, (await soap.ListAsync("Row", row => row.TextAsync())).Count), null),
        ("names without end", () => new MemoryStream(Encoding.UTF8.GetBytes($"<Rows>{string.Concat(Enumerable.Range(0, 10_000).Select(row => $"<Row{row}/>"))}</Rows>")),
            async soap => await soap.ListAsync("Row", row => row.Name), typeof(MalformedException)),
    ], async row =>
    {
        using SoapReader soap = new(row.Answer());
        await soap.RootAsync();

        Assert.Equal(row.Refusal, (await Record.ExceptionAsync(() => row.Read(soap)))?.GetType());
    }, row => row.Name);

    [Fact]
    public Task An_answer_cut_short_or_naming_a_document_type_is_refused() => Cases.EachAsync<string>(
    [
        "",
        "<Answer><Rows><Row/>",
        "<!DOCTYPE Answer [<!ENTITY a SYSTEM \"file:///etc/passwd\">]><Answer>&a;</Answer>",
    ], async xml =>
    {
        using SoapReader soap = Reader(xml);

        Exception refused = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            SoapReader.Place answer = await soap.RootAsync();
            while (await soap.ChildAsync(answer))
            {
            }
        });
        Assert.True(refused is XmlException or MalformedException, $"It was refused with {refused.GetType()}, which nothing takes for an answer that can't be read");
    });

    [Fact]
    public async Task An_answer_that_ends_early_is_told_as_that_and_not_as_no_XML()
    {
        using SoapReader soap = Reader("<Answer><Rows><Row n=\"1");
        SoapReader.Place answer = await soap.RootAsync();

        await Assert.ThrowsAsync<MalformedException>(async () =>
        {
            while (await soap.ChildAsync(answer))
            {
            }
        });
    }

    [Fact]
    public async Task A_conflict_is_read_with_what_settles_it()
    {
        ConflictInfo read = await RowAsync($"""
            <Conflict yver="4" yctype="Edit" ytype="File" yenc="1252" ysitem="$/Shop/b.cs" ysitemsrc="$/Shop/a.cs" bver="4" benc="1252" bhash="{Hash}"
                tver="7" tctype="Edit" tenc="65001" thash="{Hash}" isnamecflict="true" copt="5"/>
            """, soap => ValueTask.FromResult(ConflictInfo.Read(soap)));

        Assert.Equal(("$/Shop/b.cs", "$/Shop/a.cs", ItemType.File), (read.YourServerItem, read.YourSourceItem, read.YourType));
        Assert.Equal((1252, 1252, 65001), (read.YourEncoding, read.BaseEncoding, read.TheirEncoding));
        Assert.Equal((Hash, Hash), (read.BaseHash?.ToString(), read.TheirHash?.ToString()));
        Assert.Equal((true, ConflictOptions.NoAutoMerge | ConflictOptions.ChangeIsThere), (read.OverName, read.Options));
    }

    [Fact]
    public async Task What_a_workspace_is_to_do_is_read_with_its_change_by_its_bits()
    {
        GetOperation read = await RowAsync($"""
            <GetOperation type="File" itemid="12" slocal="{Local("a.cs")}" tlocal="{Local("b.cs")}" titem="$/Shop/b.cs" sitem="/" sver="7" lver="5"
                chg="Edit Rename" chgEx="2058" lock="CheckOut" il="false" pcid="3" cnflct="true" cnflctchg="Delete" durl="sfid=1&amp;s=x" enc="65001"
                vsd="2026-01-02T03:04:05.67Z" newthing="?"><HashValue>{Hash}</HashValue></GetOperation>
            """, GetOperation.ReadAsync);

        Assert.Equal((ItemType.File, 12, Path("a.cs"), Path("b.cs")), (read.Type, read.ItemId, read.SourceLocal, read.TargetLocal));
        Assert.Equal(("$/Shop/b.cs", "$/Shop/b.cs"), (read.TargetServerItem, read.SourceServerItem));
        Assert.Equal((7, 5, 3), (read.ServerVersion, read.LocalVersion, read.PendingChangeId));
        Assert.Equal(ChangeKinds.Edit | ChangeKinds.Rename | ChangeKinds.TargetRename, read.Change);
        Assert.Equal((true, ChangeKinds.Delete, false, LockLevel.CheckOut), (read.Conflict, read.ConflictingChange, read.Newest, read.Lock));
        Assert.Equal(("sfid=1&s=x", 65001, Hash), (read.Download, read.Encoding, read.Hash?.ToString()));
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, 670, TimeSpan.Zero), read.VersionDate);
    }

    [Fact]
    public async Task What_a_server_leaves_out_of_an_operation_is_what_Microsofts_client_takes_it_for()
    {
        GetOperation read = await RowAsync("<GetOperation titem=\"$/Shop\"/>", GetOperation.ReadAsync);

        Assert.Equal((ItemType.Any, 0, 0, -2, FileEncodings.Unchanged, true), (read.Type, read.ServerVersion, read.LocalVersion, read.RevertToVersion, read.Encoding, read.Newest));
        Assert.True(read is { SourceLocal: null, TargetLocal: null, SourceServerItem: null, Download: null, Hash: null, Conflict: false, Change: ChangeKinds.None });
    }

    [Fact]
    public async Task A_workspace_is_read_with_its_folders()
    {
        WorkspaceInfo read = await RowAsync($"""
            <Workspace computer="DESK" islocal="false" name="WORK" owner="jane" ownerdisp="Jane" permissions="15"><Comment>mine</Comment>
              <Folders><WorkingFolder local="{Local("shop")}" item="$/Shop"/><WorkingFolder item="$/Shop/obj" type="Cloak"/><WorkingFolder local="{Local("docs")}" item="$/Docs" depth="1"/></Folders>
              <LastAccessDate>0001-01-01T00:00:00</LastAccessDate><Options>1</Options></Workspace>
            """, WorkspaceInfo.ReadAsync);

        Assert.Equal(("WORK", "jane", "Jane", "DESK", false, 15, "mine", 1), (read.Name, read.Owner, read.OwnerShown, read.Computer, read.Local, read.Permissions, read.Comment, read.Options));
        Assert.Equal(DateTimeOffset.MinValue, read.LastUsed);
        Assert.Equal(
        [
            new WorkingFolder("$/Shop", Path("shop"), WorkingFolderType.Map, RecursionType.Full),
            new WorkingFolder("$/Shop/obj", null, WorkingFolderType.Cloak, RecursionType.Full),
            new WorkingFolder("$/Docs", Path("docs"), WorkingFolderType.Map, RecursionType.OneLevel),
        ], read.Folders);
    }

    [Fact]
    public async Task A_changeset_is_read_with_its_notes_and_changes()
    {
        ChangesetInfo read = await RowAsync($"""
            <Changeset cmtr="build" cmtrdisp="Build" date="2026-01-02T03:04:05Z" cset="42" owner="jane" ownerdisp="Jane"><Comment>line one&#xD;
            two</Comment><CheckinNote><Values><CheckinNoteFieldValue name="Code Reviewer" val="Sam"/></Values></CheckinNote>
              <Changes><Change type="Edit" typeEx="2"><Item cs="42" item="$/Shop/a.cs" type="File" hash="{Hash}" len="0"/><MergeSources/></Change><Change type="Add Edit"><Item item="$/Shop/b.cs"/></Change></Changes></Changeset>
            """, ChangesetInfo.ReadAsync);

        Assert.Equal((42, "jane", "Jane", "build", "Build", "line one\r\ntwo"), (read.Number, read.Owner, read.OwnerShown, read.Committer, read.CommitterShown, read.Comment.Replace("\r\n            ", "\r\n", StringComparison.Ordinal)));
        Assert.Equal([("Code Reviewer", "Sam")], read.Notes);
        Assert.Equal([(ChangeKinds.Edit, "$/Shop/a.cs"), (ChangeKinds.Add | ChangeKinds.Edit, "$/Shop/b.cs")], read.Changes.Select(change => (change.Kinds, change.Item.ServerItem)));
    }

    [Fact]
    public Task A_refusal_says_the_servers_exception_its_words_and_what_it_says_beside() => Cases.EachAsync<string>(["soap:Detail", "detail"], async detail =>
    {
        using SoapReader soap = Reader($"""
            <soap:Fault xmlns:soap="{SoapWriter.Envelope}" xmlns:xsi="{SoapWriter.Instance}" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <soap:Code><soap:Value>soap:Receiver</soap:Value><soap:Subcode><soap:Value>e:ActionDeniedBySubscriberException</soap:Value></soap:Subcode></soap:Code>
              <soap:Reason><soap:Text xml:lang="en">TF1: gated</soap:Text></soap:Reason>
              <{detail}><ExceptionProperties xmlns="http://example.com/names">
                <property name="SubscriberType"><value xsi:type="xsd:string">Build</value></property>
                <property name="StatusCode"><value xsi:type="xsd:int">1</value></property>
                <property name="Builds"><value xsi:type="ArrayOfAnyType"><anyType xsi:type="xsd:string">Nightly</anyType></value></property>
              </ExceptionProperties></{detail}>
            </soap:Fault>
            """);
        await soap.RootAsync();

        TfvcFailure refused = await SoapFault.ReadAsync(soap);

        Assert.Equal((TfvcFailureKind.Fault, "TF1: gated", "ActionDeniedBySubscriberException"), (refused.Kind, refused.Why.English, refused.Fault?.Code));
        Assert.Equal("Build", refused.Fault!.Properties["SubscriberType"]);
        Assert.Equal(1, refused.Fault.Properties["StatusCode"]);
        Assert.Equal(["Nightly"], Assert.IsType<List<object?>>(refused.Fault.Properties["Builds"]));
    });

    /// <summary>A Get of a large project answers with a row a file, a quarter of a million of them, so a row late in an
    /// answer costs what one early in it does: nothing is kept of those before, or gone through again.</summary>
    [Fact]
    public async Task A_long_answers_rows_cost_no_more_than_a_short_ones()
    {
        await ReadAllAsync(10);
        long first = await ReadAllAsync(100);
        long middle = await ReadAllAsync(1100);
        long last = await ReadAllAsync(11_100);

        (long early, long late) = ((middle - first) / 1000, (last - middle) / 10_000);
        Assert.True(late < early * 5 / 4, $"A row of a long answer costs {late} bytes to read where a short one's costs {early}: a large project's Get would take more with every file");

        static async Task<long> ReadAllAsync(int rows)
        {
            using SoapReader soap = Reader($"<Rows>{string.Concat(Enumerable.Range(0, rows).Select(row => $"""
                <GetOperation type="File" itemid="{row}" slocal="{Local("a.cs")}" tlocal="{Local("a.cs")}" titem="$/Shop/src/a{row}.cs" sitem="$/Shop/src/a{row}.cs" sver="7" lver="5" chgEx="0" il="true" durl="sfid={row}" enc="65001"><HashValue>{Hash}</HashValue></GetOperation>
                """))}</Rows>");
            int read = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            await soap.RootAsync();
            await soap.EachAsync("GetOperation", async row =>
            {
                read += (await GetOperation.ReadAsync(row)).ItemId >= 0 ? 1 : 0;
            });
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(rows, read);
            return allocated;
        }
    }

    private static MemoryStream Nested(string first, string within) => new(Encoding.UTF8.GetBytes(first + string.Concat(Enumerable.Repeat(within, 100_000))));

    /// <summary>A beginning, and then words that never end.</summary>
    private sealed class Endless(byte[] beginning) : MemoryStream(beginning)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int got = await base.ReadAsync(buffer, cancellationToken);
            if (got == 0)
            {
                buffer.Span.Fill((byte)'x');
            }
            return got == 0 ? buffer.Length : got;
        }
    }

    private static async Task<T> RowAsync<T>(string xml, Func<SoapReader, ValueTask<T>> read)
    {
        using SoapReader soap = Reader(xml);
        await soap.RootAsync();
        return await read(soap);
    }

    private static SoapReader Reader(string xml) => new(new MemoryStream(Encoding.UTF8.GetBytes(xml.TrimStart())));

    /// <summary>A path on this machine, and as a server writes it.</summary>
    private static string Path(string name) => OperatingSystem.IsWindows() ? $@"C:\work\{name}" : $"/work/{name}";

    private static string Local(string name) => OperatingSystem.IsWindows() ? Path(name) : $@"U:\work\{name}";
}

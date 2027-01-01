using System.Collections.Immutable;
using System.Text;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>The journal says to every Passenger what was written to it, whatever a crash left of its last line, and lets
/// nobody go on where a line can't be read.</summary>
public sealed class JournalTests : IDisposable
{
    private readonly string root = PathNames.Canonical(Directory.CreateTempSubdirectory("passenger-unit-").FullName);

    private string Journal => Path.Join(root, "workspace", "journal");

    public void Dispose() => Directory.Delete(root, recursive: true);

    private JournalFile Open() => new(Path.Join(root, "workspace"), new Guid("8f0f3a52-5d3e-4a7e-9a58-0d6a5f2f2a11"), new WorkspaceName("shop", "jane"));

    private string At(string name) => Path.Join(root, name);

    /// <summary>The version the journal tells of a file: 0 where it says there is none, null where it says nothing.</summary>
    /// <param name="since">Batches done only after the server was last read.</param>
    private int? Told(JournalState state, string name, params string[] since) =>
        state.Tells(At(name), state.Batches.Where(batch => batch.Last == LandingLine.Done).Select(batch => batch.Id).Except(since).ToHashSet()) is { } told ? told.At?.Version ?? 0 : null;

    private static Md5 Hash(byte of) => Md5.Of([.. Enumerable.Repeat(of, Md5.Length)]);

    private StageLine Stage(string id, params ReadOnlySpan<string> names)
    {
        List<JournalPath> paths = [];
        List<JournalRow> rows = [];
        foreach (string name in names)
        {
            rows.Add(new JournalRow(paths.Count + 7, new($"$/Shop/{name}", paths.Count, 3), new($"$/Shop/{name}", paths.Count, 5)));
            paths.Add(new JournalPath(At(name), paths.Count, 0) { Before = new(Hash(1), true), After = new(paths.Count == 0 ? null : Hash(2), true, Written: DateTimeOffset.UnixEpoch) });
        }
        return new StageLine(id, [root], [new JournalHome(root, 1, ulong.MaxValue)], [.. paths], [.. rows]);
    }

    /// <summary>Every kind of line, in the order an operation and a check-out beside it write them.</summary>
    private ImmutableArray<JournalLine> Every() =>
    [
        Stage("one", "a b.cs", "日本語.cs", "😀.cs"),
        new ClaimLine("one", [2], [new(0, new(12, 100, DateTime.UnixEpoch), Hash(9)), new(1, new(13, 200, DateTime.UnixEpoch))]),
        new EditLine([new EditedPath(At("x.cs"), "$/Shop/x.cs", 9, 4, Hash(4)), new EditedPath(At("y.cs"), "$/Shop/y.cs", 10, 4, null)]),
        new LandedLine("one", []),
        new FreeLine([At("x.cs")]),
        new DoneLine("one", [new(1, LandingName.Aside)]),
        Stage("two", "b.cs"),
    ];

    [Fact]
    public void What_one_writes_every_other_reads()
    {
        (JournalFile writer, JournalFile reader) = (Open(), Open());
        Assert.Null(reader.Read().Begun);
        Assert.False(Directory.Exists(Path.Join(root, "workspace")), "Reading a journal that isn't there made one");
        foreach (JournalLine line in Every())
        {
            JournalState written = writer.Write(_ => line);
            Assert.Equal(Told(written), Told(reader.Read()));
            Assert.Equal(Told(written), Told(Open().Read()));
        }

        JournalState state = reader.Read();
        JournalBatch one = state.Batch("one")!;
        Assert.Equal([(12UL, Hash(9)), (13UL, null)], one.Brought.Select(brought => (brought.File.File, brought.Hash)));
        Assert.Equal([false, false, true], one.Backs);
        Assert.Equal(At("日本語.cs"), one.Paths[1].At);
        Assert.Equal(["one", "two"], state.Open.Select(batch => batch.Id));
        Assert.Equal(At("y.cs"), Assert.Single(state.Edits).Key);
        Assert.Equal([new LandingPath(0, true, true), new LandingPath(1, true, true), new LandingPath(2, true, true)], one.Shape.Paths);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Journal));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(Journal)!));
        }
    }

    [Fact]
    public void A_batch_claims_its_paths_from_its_claim_until_it_landed()
    {
        JournalFile journal = Open();
        Assert.Null(journal.Write(_ => Stage("one", "a.cs", "b.cs")).ClaimOf(At("a.cs")));
        JournalState claimed = journal.Write(_ => new ClaimLine("one", [1], []));
        Assert.Equal(("one", null), (claimed.ClaimOf(At("a.cs"))?.Id, claimed.ClaimOf(At("b.cs"))));
        Assert.Null(Told(claimed, "a.cs"));
        JournalState landed = journal.Write(_ => new LandedLine("one", [1]));
        Assert.Null(landed.ClaimOf(At("a.cs")));
        Assert.Equal((5, 3), (Told(landed, "a.cs"), Told(landed, "b.cs")));
        JournalState done = journal.Write(_ => new DoneLine("one", []));
        Assert.Equal((5, 5), (Told(done, "a.cs"), Told(done, "a.cs", "one")));
        Assert.Empty(journal.Read().Open);

        // One that did nothing says nothing once it is over.
        Assert.Equal(3, Told(journal.Write(_ => Stage("none", "a.cs")), "a.cs"));
        done = journal.Write(_ => new DoneLine("none", []));
        Assert.Equal((5, 3), (Told(done, "a.cs"), Told(done, "a.cs", "none")));

        // Taken up again for one of its units, it says nothing more of the others, whoever reads it.
        journal.Write(_ => Stage("two", "a.cs", "b.cs"));
        foreach (JournalLine line in (JournalLine[])[new ClaimLine("two", [], []), new LandedLine("two", []), new DoneLine("two", []), new ClaimLine("two", [0], [])])
        {
            journal.Write(_ => line);
        }
        JournalBatch again = journal.Read().Batch("two")!;
        Assert.Equal([1], again.Stage.Rows.Select(again.UnitOf).Distinct());
        Assert.Equal(Told(journal.Read()), Told(Open().Read()));
        landed = journal.Write(_ => new LandedLine("two", []));
        Assert.Equal((null, 5), (Told(landed, "a.cs"), Told(landed, "b.cs")));
        journal.Write(_ => new DoneLine("two", []));
        Assert.Empty(journal.Read().Open);
    }

    /// <summary>A batch left version 3, which was 2, and who checks the file out read another of the server. What it holds
    /// decides; where nobody knows that, the lower, as a later check-in would undo what is between the two unseen.</summary>
    [Fact]
    public void A_file_checked_out_is_at_the_version_its_text_is_of()
    {
        Md5 its = Hash(3), before = Hash(2), theirs = Hash(4), unknown = Hash(9);
        JournalHad at = new("$/Shop/a.cs", 0, 3);
        Cases.Each<(string Named, bool IsOver, EditedPath Read, Md5? Holds, bool IsReadings)>(
        [
            ("over, and read before it", true, Read(2), its, false),
            ("over, and read before it, higher", true, Read(4), its, false),
            ("over, and brought since", true, Read(4, theirs), theirs, true),
            ("over, and what was is brought again", true, Read(2), before, true),
            ("over, and changed by nobody knows whom", true, Read(4, theirs), unknown, false),
            ("over, and changed, by a lower reading", true, Read(2), unknown, true),
            ("over, and not there", true, Read(4), null, false),
            ("over, and another item", true, Read(4) with { ItemId = 8 }, unknown, true),
            ("under way, and read before it", false, Read(2), its, false),
            ("under way, and changed since", false, Read(2), unknown, false),
            ("under way, and what was is brought again", false, Read(2), before, true),
            ("under way, and brought since", false, Read(4, theirs), theirs, true),
            ("under way, and changed by nobody knows whom", false, Read(4, theirs), unknown, false),
            ("under way, and a lower one brought since", false, Read(1), unknown, true),
        ], one => Assert.Equal(one.IsReadings, new JournalTold(7, at, its, [(7, 2, before)]) { IsOver = one.IsOver }.IsOlderThan(one.Read, one.Holds)));
        JournalTold gone = new(7, null, null, [(7, 2, before)]);
        Assert.Equal((true, false, true), (gone.IsOlderThan(Read(4), unknown), gone.IsOlderThan(Read(2), unknown), (gone with { IsOver = true }).IsOlderThan(Read(2), unknown)));

        EditedPath Read(int version, Md5? hash = null) => new(At("a.cs"), at.Item, 7, version, hash);
    }

    /// <summary>A crash, or a full disk, leaves any beginning of the last line: what was written before it holds, and the next line follows that.</summary>
    [Fact]
    public void A_line_cut_short_anywhere_is_as_if_it_never_was()
    {
        JournalFile journal = Open();
        foreach (JournalLine line in Every()[..4])
        {
            journal.Write(_ => line);
        }
        byte[] whole = File.ReadAllBytes(Journal);
        int[] ends = [.. whole.Index().Where(one => one.Item == '\n').Select(one => one.Index + 1)];
        string[] told = new string[ends.Length + 1];
        for (int cut = 0; cut <= whole.Length; cut += cut > ends[0] && cut < ends[^2] ? 37 : 1)
        {
            File.WriteAllBytes(Journal, whole[..cut]);
            int lines = ends.Count(end => end <= cut);
            JournalState read = Open().Read();
            Assert.Equal(told[lines] ??= Told(read), Told(read));
        }
        Assert.Equal(ends.Length + 1, told.Distinct().Count());

        File.WriteAllBytes(Journal, [.. whole[..(ends[^2] + 40)], .. new byte[100], (byte)'\n', .. new byte[30]]);
        LandedLine landed = new("one", [0]);
        Assert.Equal(LandingLine.Landed, Open().Write(_ => landed).Batch("one")?.Last);
        Assert.Equal([.. whole[..ends[^2]], .. JournalText.Written(landed)], File.ReadAllBytes(Journal));
        Assert.Equal(LandingLine.Landed, journal.Read().Batch("one")?.Last);
    }

    [Fact]
    public void Where_a_line_cannot_be_read_nobody_goes_on()
    {
        foreach (JournalLine line in Every())
        {
            Open().Write(_ => line);
        }
        byte[] whole = File.ReadAllBytes(Journal);
        void Refused(byte[] journal, TfvcJournalFailureKind why)
        {
            File.WriteAllBytes(Journal, journal);
            Assert.Equal(why, Assert.Throws<TfvcJournalFailure>(() => Open().Read()).Kind);
            Assert.Equal(why, Assert.Throws<TfvcJournalFailure>(() => Open().Write(_ => new FreeLine([]))).Kind);
            Assert.Equal(journal, File.ReadAllBytes(Journal));
        }
        byte[] changed = [.. whole];
        changed[whole.AsSpan().IndexOf("claim"u8)] ^= 1;
        Refused(changed, TfvcJournalFailureKind.Damaged);
        int second = whole.AsSpan().IndexOf((byte)'\n') + 1;
        Refused([.. whole[second..]], TfvcJournalFailureKind.Damaged);
        Refused([.. whole, .. whole[second..]], TfvcJournalFailureKind.Damaged);
        foreach (string unknown in (ReadOnlySpan<string>)["""{"k":"rename","id":"one"}""", """{"k":"free","paths":[],"why":"x"}""", """{"k":"free","paths":[3]}"""])
        {
            Refused([.. whole, .. Encoding.ASCII.GetBytes($"{FileNames.Hash(unknown, 16)} {unknown}\n")], TfvcJournalFailureKind.Newer);
        }
        string newer = $$"""{"k":"journal","form":2,"log":"{{new string('0', 16)}}","workspace":"shop","owner":"jane"}""";
        Refused(Encoding.ASCII.GetBytes($"{FileNames.Hash(newer, 16)} {newer}\n"), TfvcJournalFailureKind.Newer);
        Assert.Throws<InvalidDataException>(() => JournalState.Empty.With(new FreeLine([])));
    }

    /// <summary>A journal of ever more batches keeps to a size, loses nothing that is still open, and is read on by those who
    /// knew it before.</summary>
    [Fact]
    public void A_journal_mostly_over_is_begun_anew_with_what_is_still_open()
    {
        (JournalFile journal, JournalFile other) = (Open(), Open());
        foreach (JournalLine line in Every())
        {
            journal.Write(_ => line);
        }
        string[] many = [.. Enumerable.Range(0, 300).Select(at => $"folder/file{at}.cs")];
        long most = 0;
        for (int batch = 0; batch < 40; batch++)
        {
            string id = $"batch{batch}";
            journal.Write(_ => Stage(id, many));
            other.Read();
            journal.Write(_ => new ClaimLine(id, [], []));
            journal.Write(_ => new LandedLine(id, []));
            string before = Told(journal.Write(_ => new DoneLine(id, [])));
            journal.Tidy();
            Assert.Equal(before, Told(journal.Read()));
            Assert.Equal(before, Told(other.Read()));
            most = Math.Max(most, new FileInfo(Journal).Length);
        }
        Assert.Equal(["one", "two"], other.Read().Open.Select(batch => batch.Id));
        Assert.InRange(most, 1, 5 << 20);
    }

    [Fact]
    public void A_journal_somebody_else_holds_is_waited_for()
    {
        JournalFile journal = Open();
        journal.Write(_ => Stage("one", "a.cs"));
        using (FileStream held = LockFiles.Hold(Journal, TimeSpan.Zero))
        {
            Assert.True(LockFiles.HeldElsewhere(Assert.ThrowsAny<IOException>(() => LockFiles.Hold(Journal, TimeSpan.Zero))));
        }
        Assert.NotNull(journal.Read().Batch("one"));
    }

    /// <summary>What a state says, without the journal's own name.</summary>
    private static string Told(JournalState state) => $"{state.Begun is not null}\n" + string.Concat(state.Lines.Select(line => Encoding.UTF8.GetString(JournalText.Written(line))));
}

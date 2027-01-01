using System.Text;
using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>Operations on a workspace stopped at any step, as a process that ends there stops them, by turns with another
/// Passenger's and with a program that knows nothing of either: whatever the order, no text is lost that neither the server
/// nor the kept files have, the server never takes the workspace to have a newer version than is there, and the next
/// operation leaves nothing of the earlier ones behind.</summary>
[Collection(Beside.Name)]
public sealed class LandingStopsTests(ITestOutputHelper output)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static StandInChange Rename(string from, string to) => StandInChange.Rename("$/Shop/" + from, "$/Shop/" + to);

    private static StandInChange Delete(string path) => StandInChange.Delete("$/Shop/" + path);

    /// <summary>The process ends: nothing of it runs on.</summary>
    internal sealed class Stopped : Exception;

    /// <summary>Asks before each step what comes of it, which is the step's own doing where nothing else is said.</summary>
    internal sealed class Hands(ILandingHands inner, Func<LandingRun, LandingStep, Func<ValueTask<LandingAnswer>>, ValueTask<LandingAnswer>> does) : ILandingHands
    {
        private bool isStopped;

        public async ValueTask<LandingAnswer> DoAsync(LandingRun run, LandingStep step)
        {
            try
            {
                return isStopped ? throw new Stopped() : await does(run, step, () => inner.DoAsync(run, step));
            }
            catch (Stopped)
            {
                isStopped = true;
                throw;
            }
        }
    }

    private static StandInChange[] All { get; } =
    [
        Put("a", "a2"), Delete("b"), Rename("c", "n/c"), Put("new", "n1"), Rename("s1", "t"), Rename("s2", "s1"), Rename("t", "s2"),
        Delete("p"), Put("p", "was a folder"), Delete("q"), Put("q/z", "was a file"),
    ];

    private static LandingRig Rig() => new(Put("a", "a1"), Put("b", "b1"), Put("c", "c1"), Put("s1", "s1"), Put("s2", "s2"), Put("p/x", "x1"), Put("p/o/y", "y1"), Put("q", "q1"));

    /// <summary>Up and down again, each with one more step done before the process ends than the last time.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_operation_stopped_at_any_step_is_settled_by_the_next(bool up)
    {
        int steps = 0;
        for (bool isStopped = true; isStopped; steps++)
        {
            int stop = steps;
            isStopped = false;
            await using LandingRig rig = Rig();
            int before = rig.Server.Latest;
            int after = rig.Server.Commit("All", All);
            if (!up)
            {
                await rig.LandAsync(after);
            }
            TfvcServer server = await rig.ConnectAsync();
            int step = 0;
            LandingRun? last = null;
            WorkspaceOperations stopped = await rig.OpenAsync(server: server);
            stopped.Through = hands => new Hands(hands, (run, _, act) =>
            {
                last = run;
                isStopped |= step++ == stop;
                return isStopped ? throw new Stopped() : act();
            });
            try
            {
                await rig.GetAsync(stopped, server, up ? after : before);
            }
            catch (Stopped)
            {
            }
            WorkspaceOperations next = await rig.OpenAsync(server: server);
            await using (await next.BeginAsync(Cancel))
            {
                Assert.True(!rig.JournalOf().Open.Any(), $"Stopped at step {stop}, {last?.Phase} {last?.At}, the next operation leaves something open");
            }
            string[] own = Own(rig);
            Assert.True(own.Length == 0, $"Stopped at step {stop}, {last?.Phase} {last?.At}, the next operation leaves {string.Join(", ", own)}");
            try
            {
                rig.CheckFiles();
                await rig.LandAsync(up ? after : before);
            }
            catch (Exception wrong)
            {
                throw new InvalidOperationException($"Stopped at step {stop}, {last?.Phase} {last?.At}", wrong);
            }
            Assert.Empty(rig.Kept);
        }
        output.WriteLine($"{steps} steps");
        Assert.True(steps > 50, $"Only {steps} steps were stopped at");
    }

    /// <summary>A program that opened the file before it was replaced writes into it after any step: as long as nothing came
    /// in its place, the file stands there as written and the item is left; later, what was written is kept, unless the file
    /// was deleted before, when Linux and macOS let a program write into nothing.</summary>
    [Fact]
    public async Task What_a_program_writes_into_a_file_it_has_open_is_never_lost()
    {
        bool isOver = false;
        List<string> ends = [];
        for (int at = 0; !isOver; at++)
        {
            await using LandingRig rig = new(Put("a", "a1"));
            int after = rig.Server.Commit("All", Put("a", "a2"));
            TfvcServer server = await rig.ConnectAsync();
            string path = rig.PathOf("$/Shop/a");
            File.SetAttributes(path, FileAttributes.Normal);
            await using FileStream open = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            FileNumber? number = FileIdentity.At(path);
            (int step, LandingPhase? phase, bool isThere) = (0, null, false);
            WorkspaceOperations operations = await rig.OpenAsync(server: server);
            operations.MostWaiting = TimeSpan.Zero;
            operations.Through = hands => new Hands(hands, (run, _, act) =>
            {
                if (step++ == at)
                {
                    phase = run.Phase;
                    isThere = Directory.GetFiles(rig.Folder).Any(file => FileIdentity.At(file) == number);
                    open.SetLength(0);
                    open.Write("a person's"u8);
                }
                return act();
            });
            LandingReport report = await rig.GetAsync(operations, server, after);
            isOver = phase is null;
            // Windows deletes no file that is open to be written: the next operation does, once it is closed.
            open.Dispose();
            await (await operations.BeginAsync(Cancel)).DisposeAsync();
            bool isLeft = phase <= LandingPhase.Proving;
            Assert.Null(report.Ended);
            Assert.Equal(isLeft ? "a person's" : "a2", File.ReadAllText(path));
            Assert.Equal(isLeft ? [LeftWhy.EditedHere] : [], report.Left.Select(left => left.Why));
            Assert.Equal(!isLeft && isThere ? ["a person's"] : [], rig.Kept);
            rig.CheckSettled();
            ends.Add(isLeft ? "left" : isThere ? "kept" : "gone");
        }
        Assert.Equal(OperatingSystem.IsWindows() ? ["left", "kept"] : ["left", "kept", "gone"], ends.Distinct());
    }

    private static string[] Own(LandingRig rig) => [.. Directory.GetFiles(rig.Folder, "*" + AtomicFile.Saving, SearchOption.AllDirectories)];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Nothing_is_lost_whatever_comes_between(int seed)
    {
        Random random = new(seed);
        for (int round = 0; round < 25; round++)
        {
            await using LandingRig rig = Rig();
            List<int> versions = [rig.Server.Latest, rig.Server.Commit("All", All), rig.Server.Commit("Then", Put("a", "a3"), Put("p", "p3"), Rename("new", "b"), Put("s1", "s3"), Delete("q"))];
            OtherProgram other = new(rig, random);
            TfvcServer server = await rig.ConnectAsync();
            WorkspaceOperations[] passengers = [await rig.OpenAsync(server: server), await rig.OpenAsync(server: server)];
            List<string> told = [];
            int acts = random.Next(3, 15);
            foreach (WorkspaceOperations passenger in passengers)
            {
                passenger.MostFiles = random.Next(1, 12);
                passenger.MostWaiting = TimeSpan.Zero;
                passenger.Through = hands => new Hands(hands, async (run, step, act) =>
                {
                    if (random.Next(acts) == 0)
                    {
                        told.Add(other.Act(((LandingBatch)hands).Stage.Paths[step.Path].At));
                    }
                    switch (random.Next(60))
                    {
                        case 0:
                            told.Add($"stopped at {run.Phase} {run.At}");
                            throw new Stopped();
                        case 1 when step.Verb is LandingVerb.Move or LandingVerb.Delete:
                            told.Add($"refused at {run.Phase} {run.At}");
                            return new LandingAnswer(LandingSaid.Refused);
                        case < 10 when step.Verb is LandingVerb.Tell or LandingVerb.Lower:
                            await act();
                            told.Add($"no answer at {run.Phase}");
                            return new LandingAnswer(LandingSaid.Lost);
                        default:
                            told.Add($"{run.Phase} {run.At} {step.Name}");
                            return await act();
                    }
                });
            }
            for (int get = random.Next(1, 6); get > 0; get--)
            {
                try
                {
                    await rig.GetAsync(passengers[random.Next(2)], server, versions[random.Next(versions.Count)]);
                }
                catch (Stopped)
                {
                }
            }
            other.Dispose();
            string Story(string what) => $"Seed {seed}, round {round}: {what}\n{string.Join('\n', told)}\n{string.Join('\n', rig.Shown())}";
            WorkspaceOperations next = await rig.OpenAsync(server: server);
            await (await next.BeginAsync(Cancel)).DisposeAsync();
            Assert.True(!rig.JournalOf().Open.Any() && Own(rig).Length == 0, Story("something is left open"));
            string? lost = other.Lost();
            Assert.True(lost is null, Story($"lost is {lost}"));
            string? above = Above(rig, other);
            Assert.True(above is null, Story($"the server takes the workspace to have a newer version than is there: {above}"));
        }
    }

    /// <summary>A file whose version at the server is newer than what stands there was made from.</summary>
    private static string? Above(LandingRig rig, OtherProgram other)
    {
        foreach (StandInHeld held in rig.Workspace.Held)
        {
            string path = StandInPaths.Native(held.Local!);
            if (!File.Exists(path))
            {
                continue;
            }
            string text = File.ReadAllText(path);
            string has = Encoding.UTF8.GetString(rig.Server.Content(held.ServerPath, held.Version) ?? []);
            string from = other.MadeFrom(text) ?? text;
            // Every text checked in says its item by its first letter and its version by its number.
            if (from != has && from[0] == has[0] && string.CompareOrdinal(has, from) > 0)
            {
                return $"{held.ServerPath} at {held.Version} ({has}) where {text} stands, made from {from}";
            }
        }
        return null;
    }

    /// <summary>A program that writes and deletes files as it likes, one act at a time, and remembers what it wrote.</summary>
    private sealed class OtherProgram(LandingRig rig, Random random) : IDisposable
    {
        private static readonly string[] Names = ["a", "b", "c", "n/c", "new", "s1", "s2", "p", "p/x", "p/o/y", "q", "q/z"];

        private readonly Dictionary<string, string?> written = [];
        private readonly HashSet<string> there = [];
        private FileStream? open;
        private FileNumber? number;

        public string? MadeFrom(string text) => written.GetValueOrDefault(text);

        /// <param name="at">What is being replaced, which it is after as often as not.</param>
        public string Act(string at)
        {
            string path = random.Next(2) == 0 ? at : rig.PathOf("$/Shop/" + Names[random.Next(Names.Length)]);
            string? name = PathNames.Relative(path, rig.Folder);
            switch (open is not null && random.Next(2) == 0 ? 2 : random.Next(5))
            {
                case 0 when File.Exists(path):
                    Forget(File.ReadAllText(path));
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    return $"  another program deletes {name}";
                case 1 when open is null && File.Exists(path):
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                    open = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                    number = FileIdentity.At(path);
                    return $"  another program opens {name}";
                case 2 when open is { } held:
                    string? now = Directory.GetFiles(rig.Folder, "*", SearchOption.AllDirectories).FirstOrDefault(file => FileIdentity.At(file) == number);
                    string was = new StreamReader(held).ReadToEnd();
                    string text = Text(was);
                    held.SetLength(0);
                    held.Write(Encoding.UTF8.GetBytes(text));
                    held.Dispose();
                    open = null;
                    if (now is not null)
                    {
                        Forget(was);
                        there.Add(text);
                    }
                    return $"  another program writes {text} into what it opened, now {now ?? "gone"}";
                case 3 when Directory.Exists(Path.GetDirectoryName(path)) && !Directory.Exists(path):
                    string? had = File.Exists(path) ? File.ReadAllText(path) : null;
                    string made = Text(had);
                    Forget(had);
                    LandingRig.Write(path, made);
                    there.Add(made);
                    return $"  another program writes {made} to {name}, {had} before";
                default:
                    return "  another program does nothing";
            }
        }

        private string Text(string? from)
        {
            string text = $"edit {written.Count} {new string('.', written.Count)}";
            written.Add(text, from is null ? null : MadeFrom(from) ?? (written.ContainsKey(from) ? null : from));
            return text;
        }

        private void Forget(string? text)
        {
            if (text is not null)
            {
                there.Remove(text);
            }
        }

        /// <summary>A text it wrote that is nowhere, though it took none of them away itself.</summary>
        public string? Lost()
        {
            Dispose();
            return there.Except(Directory.GetFiles(rig.Folder, "*", SearchOption.AllDirectories).Select(File.ReadAllText)).Except(rig.Kept).FirstOrDefault();
        }

        public void Dispose() => open?.Dispose();
    }
}

using Passenger.Core;
using Passenger.Tfvc;

namespace Passenger.Tests.Tfvc;

/// <summary>A workspace brought from any version to any other by Passenger's own engine, against a server of its own
/// (<see cref="StandInTfvc"/>): the files are then what the server takes them for, whatever it was asked in between.</summary>
[Collection(Beside.Name)]
public sealed class LandingServerTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StandInChange Put(string path, string text) => StandInChange.Put("$/Shop/" + path, text);

    private static StandInChange Rename(string from, string to) => StandInChange.Rename("$/Shop/" + from, "$/Shop/" + to);

    private static StandInChange Delete(string path) => StandInChange.Delete("$/Shop/" + path);

    /// <summary>Each from what was there and back again.</summary>
    [Fact]
    public Task Any_change_checked_in_is_brought_and_taken_back() => Cases.EachAsync<(string Named, StandInChange[] Changes)>(
    [
        ("a file changed", [Put("a", "a2")]),
        ("a file added", [Put("n/m/c", "c")]),
        ("a file deleted", [Delete("a")]),
        ("a file renamed", [Rename("a", "z/a")]),
        ("a file renamed and changed", [Rename("a", "z/a"), Put("z/a", "a2")]),
        ("two that swap", [Rename("a", "t"), Rename("b", "a"), Rename("t", "b")]),
        ("a chain", [Rename("b", "c"), Rename("a", "b")]),
        ("one deleted and another in its place", [Delete("a"), Put("a", "new")]),
        ("a folder renamed", [Rename("d", "e")]),
        ("a folder deleted", [Delete("d")]),
        ("a folder that becomes a file", [Delete("d"), Put("d", "file")]),
        ("a file that becomes a folder", [Delete("a"), Put("a/b/c", "below")]),
        ("a file moved below its own name", [Rename("a", "t"), Rename("t", "a/a")]),
    ], async one =>
    {
        await using LandingRig rig = new(Put("a", "a1"), Put("b", "b1"), Put("d/x", "x1"), Put("d/s/y", "y1"));
        int before = rig.Server.Latest;
        int after = rig.Server.Commit(one.Named, one.Changes);
        await rig.LandAsync(after);
        await rig.LandAsync(before);
        await rig.LandAsync(after);
        Assert.Empty(rig.Kept);
    });

    [Fact]
    public async Task Any_version_is_reached_from_any_other()
    {
        Random random = new(4711);
        await using LandingRig rig = new(Put("a", "0"), Put("b", "1"), Put("c/d", "2"));
        List<int> versions = [rig.Server.Latest];
        for (int commit = 0; commit < 12; commit++)
        {
            HashSet<string> files = [.. rig.Server.Items().Where(path => path.Length > TfvcRig.Project.Length && rig.Server.Content(path) is not null).Select(path => path[(TfvcRig.Project.Length + 1)..])];
            List<StandInChange> changes = [];
            for (int change = random.Next(1, 5); change > 0 && files.Count > 1; change--)
            {
                string file = files.ElementAt(random.Next(files.Count));
                string name = string.Join('/', Enumerable.Range(0, random.Next(1, 4)).Select(_ => "abcd"[random.Next(4)]));
                bool isFree = !files.Any(other => PathNames.Same(other, name) || other.StartsWith(name + "/", StringComparison.Ordinal) || name.StartsWith(other + "/", StringComparison.Ordinal));
                switch (random.Next(4))
                {
                    case 0:
                        changes.Add(Put(file, $"{commit} {change}"));
                        break;
                    case 1:
                        changes.Add(Delete(file));
                        files.Remove(file);
                        break;
                    case 2 when isFree && !rig.Server.Items().Contains("$/Shop/" + name):
                        changes.Add(Rename(file, name));
                        files.Remove(file);
                        files.Add(name);
                        break;
                    case 3 when isFree && !rig.Server.Items().Contains("$/Shop/" + name):
                        changes.Add(Put(name, $"{commit} {change} new"));
                        files.Add(name);
                        break;
                }
            }
            if (changes.Count > 0)
            {
                versions.Add(rig.Server.Commit($"{commit}", [.. changes]));
            }
        }
        for (int get = 0; get < 30; get++)
        {
            await rig.LandAsync(versions[random.Next(versions.Count)]);
        }
        Assert.Empty(rig.Kept);
    }

    /// <summary>A Get's own request and the workspace's reading are its caller's.</summary>
    [Fact]
    public async Task The_server_is_asked_once_a_batch_and_twice_more_where_a_version_goes_down()
    {
        await using LandingRig rig = new([.. Enumerable.Range(0, 30).Select(file => Put($"f{file}", "1"))]);
        int before = rig.Server.Latest;
        int after = rig.Server.Commit("All", [.. Enumerable.Range(0, 30).Select(file => Put($"f{file}", "2"))]);
        TfvcServer server = await rig.ConnectAsync();
        WorkspaceOperations operations = await rig.OpenAsync(server: server);
        operations.MostFiles = 10;

        async Task<string[]> Asked(int version)
        {
            int asked = rig.Server.Asked.Count;
            Assert.Equal(30, (await rig.GetAsync(operations, server, version)).Landed.Count);
            return [.. rig.Server.AskedSince(asked).Select(one => one.Operation).Where(operation => operation is "UpdateLocalVersion" or "QueryWorkspaceItems").Skip(1)];
        }
        Assert.Equal(["UpdateLocalVersion", "UpdateLocalVersion", "UpdateLocalVersion"], await Asked(after));
        Assert.Equal(Enumerable.Repeat<string[]>(["UpdateLocalVersion", "QueryWorkspaceItems", "UpdateLocalVersion"], 3).SelectMany(one => one), await Asked(before));
        rig.CheckAt(before);
    }
}

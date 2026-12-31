using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>TFVC's own values: hashes, and paths on this machine as its servers take them.</summary>
public class TfvcValuesTests
{
    [Fact]
    public void A_hash_is_read_as_a_server_writes_it_and_written_as_it_was_read() => Cases.Each<(string Text, bool Read)>(
    [
        ("1B2M2Y8AsgTpgAmY7PhCfg==", true),
        ("AAAAAAAAAAAAAAAAAAAAAA==", true),
        ("AAAAAAAAAAAAAAAAAAAAAAA=", false),
        ("AAAA", false),
        ("no hash", false),
    ], row => Assert.Equal(row.Read ? row.Text : null, Md5.Read(row.Text)?.ToString()));

    [Fact]
    public void Hashes_are_one_where_all_their_bytes_are()
    {
        byte[] bytes = [.. Enumerable.Range(0, Md5.Length).Select(at => (byte)at)];
        Md5 hash = Md5.Of(bytes);
        bytes[^1]++;

        Assert.True(hash == Md5.Read(hash.ToString()) && hash.GetHashCode() == Md5.Read(hash.ToString())!.Value.GetHashCode());
        Assert.True(hash != Md5.Of(bytes), "Two hashes that differ in their last byte are one");
    }

    [Fact]
    public void A_path_on_this_machine_comes_back_from_the_server_as_it_went()
    {
        string path = OperatingSystem.IsWindows() ? @"C:\Users\jane\a b.cs" : "/home/jane/a b.cs";
        string sent = LocalPaths.ToServer(path);

        Assert.Equal(OperatingSystem.IsWindows() ? path : @"U:\home\jane\a b.cs", sent);
        Assert.Equal(path, LocalPaths.FromServer(sent));
        // Another computer's, which a server names for a workspace there, is none of this machine's.
        Assert.Equal(@"D:\work\a.cs", LocalPaths.FromServer(@"D:\work\a.cs"));
    }
}

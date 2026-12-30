using System.Text;
using Passenger.Tfvc;

namespace Passenger.UnitTests.Tfvc;

/// <summary>Where a TFVC server's services are found (<see cref="TfvcAddresses"/>), by the address it was reached at and
/// what its location service says of itself.</summary>
public class TfvcAddressesTests
{
    private const string First = "b2b178f5-bef9-460d-a5cf-35bcc0281cc4";
    private const string Enough = "96793c43-c34d-4aad-8b2f-218ef3b46b8a";

    /// <summary>The services every server names, each id with what its path ends in.</summary>
    private static readonly (string Id, string Path)[] Services =
    [
        (First, "VersionControl/v1.0/Repository.asmx"),
        ("fa9fcc37-f9bd-496f-a1b8-ce351f6bfe8a", "VersionControl/v4.0/Repository.asmx"),
        ("a25d0656-da63-4f51-9da9-800fff229d1a", "VersionControl/v5.0/Repository.asmx"),
        (Enough, "VersionControl/v5.0/Repository.asmx"),
        ("29b91065-1314-41d5-ab70-0bfa9896a51d", "VersionControl/v1.0/item.ashx"),
        ("1c04c122-7ad1-4f02-87ba-979b9d278bee", "VersionControl/v1.0/upload.ashx"),
    ];

    [Fact]
    public Task A_service_is_where_the_server_reached_has_it() => Cases.EachAsync<(string Reached, string Folder, bool Without, int Relative, string[] Points, string Address)>(
    [
        ("https://dev.azure.com/contoso", "/", false, 0, ["https://dev.azure.com/contoso/"], "https://dev.azure.com/contoso/VersionControl/v1.0/Repository.asmx"),
        ("http://tfs:8080/tfs/Shop", "/tfs/Shop/", false, 0, ["http://tfs:8080/tfs/Shop/"], "http://tfs:8080/tfs/Shop/VersionControl/v1.0/Repository.asmx"),
        ("http://tfs:8080/tfs/Shop", "/tfs/Shop/", true, 0, ["http://tfs:8080"], "http://tfs:8080/tfs/Shop/VersionControl/v1.0/Repository.asmx"),
        // Named by an address of its own that is not the one that reaches it.
        ("https://tfs.example.com/tfs/Shop", "/tfs/Shop", false, 0, ["http://inside:8080/tfs/Shop"], "https://tfs.example.com/tfs/Shop/VersionControl/v1.0/Repository.asmx"),
        // The nearest of two, at a path's own end: neither /tf nor /tfs/Sh is a folder of it.
        ("http://tfs/tfs/Shop", "", false, 2, ["http://tfs/tfs/Sh", "http://tfs", "http://tfs/tfs/"], "http://tfs/tfs/VersionControl/v1.0/Repository.asmx"),
        ("http://tfs:8080/tfs/My%20Shop", "/tfs/My Shop", false, 0, ["http://tfs:8080/tfs/My%20Shop"], "http://tfs:8080/tfs/My%20Shop/VersionControl/v1.0/Repository.asmx"),
        ("http://tfs:8080/tfs/Shop", "/tfs/Shop", false, 4, ["http://tfs:8080/tfs/Shop"], "http://tfs:8080/VersionControl/v1.0/Repository.asmx"),
    ], async row =>
    {
        ServerFound found = await FoundAsync(row.Folder, row.Without, row.Relative, row.Points);
        using TfvcConnection connection = Connection(row.Reached);

        Assert.Equal(row.Address, TfvcAddresses.Of(connection, found).First.AbsoluteUri);
    }, row => $"{row.Reached} by {string.Join(", ", row.Points)} ({row.Relative})");

    [Fact]
    public async Task A_service_with_an_address_of_its_own_is_there()
    {
        ServerFound found = await FoundAsync("/", without: false, relative: 3, ["https://dev.azure.com/contoso/"], "https://files.example.com/item");
        using TfvcConnection connection = Connection("https://dev.azure.com/contoso");

        Assert.Equal("https://files.example.com/item", TfvcAddresses.Of(connection, found).Download.AbsoluteUri);
    }

    [Fact]
    public Task A_server_with_no_TFVC_or_one_too_old_is_told_apart() => Cases.EachAsync<(string Missing, TfvcFailureKind Kind)>(
    [
        (First, TfvcFailureKind.NoTfvc),
        (Enough, TfvcFailureKind.TooOld),
        ("1c04c122-7ad1-4f02-87ba-979b9d278bee", TfvcFailureKind.NotUnderstood),
    ], async row =>
    {
        ServerFound found = await FoundAsync("/", without: false, relative: 0, ["https://dev.azure.com/contoso/"], missing: row.Missing);
        using TfvcConnection connection = Connection("https://dev.azure.com/contoso");

        Assert.Equal(row.Kind, Assert.Throws<TfvcFailure>(() => TfvcAddresses.Of(connection, found)).Kind);
    });

    private static TfvcConnection Connection(string collection) =>
        new(new Uri(collection), TfvcCredentials.Token("not-a-token", DateTimeOffset.UnixEpoch), new TfvcSignIns(null), () => true);

    private static async Task<ServerFound> FoundAsync(string folder, bool without, int relative, string[] points, string? own = null, string? missing = null)
    {
        string services = string.Concat(Services.Where(service => service.Id != missing).Select(service =>
            $"<ServiceDefinition identifier=\"{service.Id}\" relativeToSetting=\"{relative}\" relativePath=\"{(relative == 3 ? "" : "/" + service.Path)}\">"
            + $"<LocationMappings>{(own is null ? "" : $"<LocationMapping accessMappingMoniker=\"at0\" location=\"{own}\"/>")}</LocationMappings></ServiceDefinition>"));
        string mappings = string.Concat(points.Select((point, at) => $"<AccessMapping Moniker=\"at{at}\" AccessPoint=\"{point}\"/>"));
        string xml = $"""
            <ConnectResult InstanceId="11111111-2222-3333-4444-555555555555" WebApplicationRelativeDirectory="{folder}" ServerCapabilities="1">
              <AuthenticatedUser DisplayName="Jane" UniqueName="jane@example.com" TeamFoundationId="7"/>
              <LocationServiceData DefaultAccessMappingMoniker="at0" AccessPointsDoNotIncludeWebAppRelativeDirectory="{(without ? "true" : "false")}">
                <ServiceDefinitions>{services}</ServiceDefinitions><AccessMappings>{mappings}</AccessMappings>
              </LocationServiceData>
            </ConnectResult>
            """;
        using SoapReader soap = new(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
        await soap.RootAsync();
        ServerFound found = await ServerFound.ReadAsync(soap);
        Assert.Equal((new Guid("11111111-2222-3333-4444-555555555555"), true, new TfvcIdentity("Jane", "jane@example.com", "7")), (found.InstanceId, found.Hosted, found.User));
        return found;
    }
}

using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What a collection says of itself as it is met: its id, who is signed in, and its services with where each is,
/// by the addresses the server is reached at (its access mappings).</summary>
internal sealed class ServerFound
{
    /// <summary>What asks for the services beside the rest.</summary>
    public const int WithServices = 1;

    /// <summary>What this client knows of the location service: that people have properties.</summary>
    public const int Features = 1;

    private const int HostedServer = 1;

    public Guid InstanceId { get; private set; }

    public bool Hosted { get; private set; }

    public TfvcIdentity User { get; private set; } = new(string.Empty, string.Empty, string.Empty);

    /// <summary>The collection's own folder on its server (<c>/tfs/DefaultCollection</c>).</summary>
    public string Folder { get; private set; } = string.Empty;

    public string DefaultMapping { get; private set; } = string.Empty;

    /// <summary>Whether the addresses are without <see cref="Folder"/>, rather than with it.</summary>
    public bool WithoutFolder { get; private set; }

    public IReadOnlyList<Mapping> Mappings { get; private set; } = [];

    public IReadOnlyList<Service> Services { get; private set; } = [];

    /// <summary>An address the server is reached at.</summary>
    public sealed record Mapping(string Moniker, string AccessPoint);

    /// <summary>A service, and where it is: below what <see cref="RelativeTo"/> says of the address the server is reached at,
    /// or at an address of its own for each.</summary>
    public sealed record Service(Guid Id, int RelativeTo, string Path, IReadOnlyList<(string Moniker, string Location)> Locations);

    public static async ValueTask<ServerFound> ReadAsync(SoapReader soap)
    {
        ServerFound found = new();
        SoapReader.Place here = soap.Here();
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "InstanceId":
                    found.InstanceId = soap.Id();
                    break;
                case "WebApplicationRelativeDirectory":
                    found.Folder = soap.Text;
                    break;
                case "ServerCapabilities":
                    found.Hosted = (soap.Number() & HostedServer) != 0;
                    break;
            }
        }
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "AuthenticatedUser")
            {
                found.User = Identity(soap);
            }
            else if (soap.Name == "LocationServiceData")
            {
                await found.LocationsAsync(soap).ConfigureAwait(false);
            }
        }
        return found;
    }

    private static TfvcIdentity Identity(SoapReader soap)
    {
        TfvcIdentity user = new(string.Empty, string.Empty, string.Empty);
        while (soap.NextAttribute())
        {
            user = soap.Name switch
            {
                "DisplayName" => user with { Name = soap.Text },
                "UniqueName" => user with { Account = soap.Text },
                "TeamFoundationId" => user with { Id = soap.Text },
                _ => user,
            };
        }
        return user;
    }

    private async ValueTask LocationsAsync(SoapReader soap)
    {
        SoapReader.Place here = soap.Here();
        while (soap.NextAttribute())
        {
            if (soap.Name == "DefaultAccessMappingMoniker")
            {
                DefaultMapping = soap.Text;
            }
            else if (soap.Name == "AccessPointsDoNotIncludeWebAppRelativeDirectory")
            {
                WithoutFolder = soap.Flag();
            }
        }
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "ServiceDefinitions")
            {
                Services = await soap.ListAsync("ServiceDefinition", ServiceAsync).ConfigureAwait(false);
            }
            else if (soap.Name == "AccessMappings")
            {
                Mappings = await soap.ListAsync("AccessMapping", MappingOf).ConfigureAwait(false);
            }
        }
    }

    private static Mapping MappingOf(SoapReader soap)
    {
        (string moniker, string point) = Two(soap, "Moniker", "AccessPoint");
        return new Mapping(moniker, point);
    }

    private static async ValueTask<Service> ServiceAsync(SoapReader soap)
    {
        SoapReader.Place here = soap.Here();
        (Guid id, int relativeTo, string path) = (Guid.Empty, 0, string.Empty);
        while (soap.NextAttribute())
        {
            switch (soap.Name)
            {
                case "identifier":
                    id = soap.Id();
                    break;
                case "relativeToSetting":
                    relativeTo = soap.Number();
                    break;
                case "relativePath":
                    path = soap.Text;
                    break;
            }
        }
        List<(string, string)> locations = [];
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "LocationMappings")
            {
                locations = await soap.ListAsync("LocationMapping", mapping => Two(mapping, "accessMappingMoniker", "location")).ConfigureAwait(false);
            }
        }
        return new Service(id, relativeTo, path, locations);
    }

    private static (string First, string Second) Two(SoapReader soap, string first, string second)
    {
        (string one, string two) = (string.Empty, string.Empty);
        while (soap.NextAttribute())
        {
            one = soap.Name == first ? soap.Text : one;
            two = soap.Name == second ? soap.Text : two;
        }
        return (one, two);
    }
}

/// <summary>Where a collection's TFVC services are, by the address it was reached at: a server names itself by addresses
/// that may not reach it from here (a company's own behind a public one), so the one asked comes first, as in Microsoft's
/// client (its LocationService and LocationCacheManager).</summary>
internal sealed record TfvcAddresses(Uri First, Uri Fourth, Uri Fifth, Uri Download, Uri Upload)
{
    private static readonly Guid FirstVersion = new("b2b178f5-bef9-460d-a5cf-35bcc0281cc4");
    private static readonly Guid FourthVersion = new("fa9fcc37-f9bd-496f-a1b8-ce351f6bfe8a");
    private static readonly Guid FifthVersion = new("a25d0656-da63-4f51-9da9-800fff229d1a");

    /// <summary>What a server names once it does all that is asked here (ISCCProvider5.2): no address of its own.</summary>
    private static readonly Guid Enough = new("96793c43-c34d-4aad-8b2f-218ef3b46b8a");
    private static readonly Guid Downloads = new("29b91065-1314-41d5-ab70-0bfa9896a51d");
    private static readonly Guid Uploads = new("1c04c122-7ad1-4f02-87ba-979b9d278bee");

    /// <summary>What a service's place is below (its <c>relativeToSetting</c>); below the collection's folder where none of these.</summary>
    private const int Host = 1;
    private const int AccessPoint = 2;
    private const int OwnAddress = 3;
    private const int HostAndPort = 4;

    private static readonly char[] Slashes = ['/', '\\'];

    public static TfvcAddresses Of(TfvcConnection connection, ServerFound found)
    {
        Dictionary<Guid, ServerFound.Service> services = [];
        foreach (ServerFound.Service service in found.Services)
        {
            services.TryAdd(service.Id, service);
        }
        if (!services.ContainsKey(FirstVersion))
        {
            throw new TfvcFailure(TfvcFailureKind.NoTfvc, TfvcWords.NoTfvc(Words.Verbatim(connection.Collection.AbsoluteUri)));
        }
        if (!services.ContainsKey(Enough))
        {
            throw new TfvcFailure(TfvcFailureKind.TooOld, TfvcWords.TooOld(connection.Server));
        }
        List<ServerFound.Mapping> mappings = Mappings(connection.Collection, found);
        return new TfvcAddresses(Address(FirstVersion), Address(FourthVersion), Address(FifthVersion), Address(Downloads), Address(Uploads));

        Uri Address(Guid id)
        {
            Uri? address = services.TryGetValue(id, out ServerFound.Service? service)
                ? mappings.Select(mapping => At(service, mapping, found.Folder)).FirstOrDefault(at => at is not null) ?? WebAddress.Of(service.Locations.FirstOrDefault().Location)
                : null;
            if (address is null)
            {
                throw new TfvcFailure(TfvcFailureKind.NotUnderstood, TfvcWords.NoAddress(connection.Server));
            }
            connection.Name(address);
            return address;
        }
    }

    /// <summary>The server's addresses in the order they are tried: the one it was reached at, then its own choice.</summary>
    private static List<ServerFound.Mapping> Mappings(Uri collection, ServerFound found)
    {
        List<ServerFound.Mapping> mappings = [.. found.Mappings.Select(mapping => found.WithoutFolder ? mapping : mapping with { AccessPoint = Without(mapping.AccessPoint, found.Folder) })];
        string reached = collection.AbsoluteUri;
        ServerFound.Mapping own = mappings.Where(mapping => mapping.AccessPoint.Length > 0 && reached.StartsWith(mapping.AccessPoint.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            .MaxBy(mapping => mapping.AccessPoint.Length) ?? new ServerFound.Mapping(string.Empty, Without(reached, found.Folder));
        return [own, .. mappings.Where(mapping => mapping != own && mapping.Moniker == found.DefaultMapping)];
    }

    /// <summary>Where a service is by one of its server's addresses, or null where it has none there.</summary>
    private static Uri? At(ServerFound.Service service, ServerFound.Mapping mapping, string folder)
    {
        if (service.RelativeTo == OwnAddress)
        {
            return WebAddress.Of(service.Locations.FirstOrDefault(location => location.Moniker == mapping.Moniker).Location);
        }
        if (WebAddress.Of(mapping.AccessPoint) is not { } point)
        {
            return null;
        }
        string below = service.RelativeTo switch
        {
            Host => $"{point.Scheme}://{point.Host}",
            HostAndPort => $"{point.Scheme}://{point.Authority}",
            AccessPoint => mapping.AccessPoint,
            _ => Below(mapping.AccessPoint, folder),
        };
        return WebAddress.Of(Below(below, service.Path));
    }

    private static string Below(string address, string path) => path.Length == 0 ? address : $"{address.TrimEnd(Slashes)}/{path.TrimStart(Slashes)}";

    /// <summary>An address without the collection's folder at its end.</summary>
    private static string Without(string address, string folder)
    {
        (string whole, string end) = (Uri.UnescapeDataString(address.TrimEnd('/')), Uri.UnescapeDataString(folder.TrimEnd('/')));
        return end.Length > 0 && whole.EndsWith(end, StringComparison.OrdinalIgnoreCase) ? whole[..^end.Length] : address;
    }
}

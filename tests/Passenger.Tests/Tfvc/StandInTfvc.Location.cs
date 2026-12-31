using System.Xml.Linq;

namespace Passenger.Tests.Tfvc;

/// <summary>The location service: who is signed in, and where the server's services are.</summary>
public sealed partial class StandInTfvc
{
    /// <summary>TEE's ServerCapabilities: the server is Microsoft's own.</summary>
    private const int HostedServer = 1;

    private const string Location = "Location v3.0";
    private const string Download = "Download";
    private const string Upload = "Upload";
    private const string LocationPath = "/Services/v3.0/LocationService.asmx";
    private const string AboveCollections = "/TeamFoundation/Administration";
    private const string AccessMoniker = "PublicAccessMapping";

    /// <summary>RelativeToSetting in TEE: 0, the web application's directory at the access point, and 3, an address whole.</summary>
    private const int Context = 0, FullyQualified = 3;

    /// <summary>Every service with TEE's identifiers for it. The files' addresses are the server's own to choose: TEE reads
    /// them here and nowhere names them. Those with nothing to answer are told of because TEE looks for them: the location
    /// service above the collections shows a server of 2010 or later, and a check-in readies the work items' services.</summary>
    private static readonly ServiceDefinition[] Definitions =
    [
        new("LocationService", "bf9cf1d0-24ac-4d35-aeca-6cd18c69c1fe", "Framework", LocationPath, Location),
        new("LocationService", "8d299418-9467-402b-a171-9165e2f703e2", "Framework", AboveCollections + "/v3.0/LocationService.asmx", null),
        new("ISCCProvider", "b2b178f5-bef9-460d-a5cf-35bcc0281cc4", "VersionControl", "/VersionControl/v1.0/Repository.asmx", "Repository v1.0"),
        new("ISCCProvider3", "ec9b0153-ee54-450e-b6e0-664ecb033c99", "VersionControl", "/VersionControl/v3.0/Repository.asmx", "Repository v3.0"),
        new("ISCCProvider4", "fa9fcc37-f9bd-496f-a1b8-ce351f6bfe8a", "VersionControl", "/VersionControl/v4.0/Repository.asmx", "Repository v4.0"),
        new("ISCCProvider4.1", "c8926592-e3d0-4f4f-bbe5-9f52edf5103e", "VersionControl", "/VersionControl/v4.0/Repository.asmx", "Repository v4.0"),
        new("ISCCProvider4.2", "ceee60a4-39fd-4013-8b33-5dc5ba4a6bd9", "VersionControl", "/VersionControl/v4.0/Repository.asmx", "Repository v4.0"),
        new("ISCCProvider4.3", "71900729-7be6-45ca-923d-3b00aa97dae8", "VersionControl", "/VersionControl/v4.0/Repository.asmx", "Repository v4.0"),
        new("ISCCProvider5", "a25d0656-da63-4f51-9da9-800fff229d1a", "VersionControl", "/VersionControl/v5.0/Repository.asmx", "Repository v5.0"),
        new("ISCCProvider5.1", "54eb89eb-36d1-46ad-85c1-84eb5e8c7de7", "VersionControl", "/VersionControl/v5.0/Repository.asmx", "Repository v5.0"),
        new("ISCCProvider5.2", "96793c43-c34d-4aad-8b2f-218ef3b46b8a", "VersionControl", "/VersionControl/v5.0/Repository.asmx", "Repository v5.0"),
        new(Download, "29b91065-1314-41d5-ab70-0bfa9896a51d", "VersionControl", "/VersionControl/v1.0/item.ashx", Download),
        new(Upload, "1c04c122-7ad1-4f02-87ba-979b9d278bee", "VersionControl", "/VersionControl/v1.0/upload.ashx", Upload),
        new("WorkitemService", "179b6a0b-a5be-43fc-879f-cfa2a43cd3d8", "WorkItemTracking", "/WorkItemTracking/v1.0/ClientService.asmx", null),
        new("WorkitemService3", "ca87fa49-58c9-4089-8535-1299fa60eebc", "WorkItemTracking", "/WorkItemTracking/v3.0/ClientService.asmx", null),
        new("WorkitemService5", "4c5eb288-4c0a-4888-bb1b-742a4b5b706e", "WorkItemTracking", "/WorkItemTracking/v5.0/ClientService.asmx", null),
        new("WorkitemService8", "1cc519db-7813-49eb-8db5-04003dd776e8", "WorkItemTracking", "/WorkItemTracking/v8.0/ClientService.asmx", null),
    ];

    private int lastChange = 4711;

    /// <summary>The number of the services' last change, which a client that keeps them sends to hear only of a newer one.</summary>
    public int LastChangeId
    {
        get => Volatile.Read(ref lastChange);
        set => Volatile.Write(ref lastChange, value);
    }

    private string WebDirectory => options.Hosted ? "/" : "/tfs";

    private IEnumerable<ServiceDefinition> Offered() => Definitions.Where(definition => !options.Without.Contains(definition.Type, StringComparer.Ordinal));

    /// <summary>Whether an address is of a service this server was told to leave out.</summary>
    private bool Withheld(string path) =>
        Definitions.Any(definition => path.Split('?')[0].Equals(AddressOf(definition), StringComparison.OrdinalIgnoreCase));

    /// <summary>A service's path on the server: under the collection's, or the web application's for the one above collections.</summary>
    private string AddressOf(ServiceDefinition definition) => (definition.Path.StartsWith(AboveCollections, StringComparison.Ordinal) ? WebDirectory.TrimEnd('/') : CollectionPath) + definition.Path;

    private XElement Connect(XElement asked)
    {
        const int IncludeServices = 1;
        int wanted = Int(asked, "connectOptions");
        if ((wanted & ~IncludeServices) != 0)
        {
            throw new NotModelledException($"Connect with the options {wanted}");
        }
        XElement user = Row("TeamFoundationIdentity", ("DisplayName", options.UserDisplay), ("IsContainer", false), ("IsActive", true),
            ("TeamFoundationId", "3f1e0c5a-6f4b-4f8e-8d0b-2b9a7c1d5e60"), ("UniqueName", SignedInUser), ("UniqueUserId", 0),
            ("Descriptor", Row("IdentityDescriptor", ("identityType", "System.Security.Principal.WindowsIdentity"), ("identifier", "S-1-5-21-1004336348-1177238915-682003330-512"))),
            ("Attributes", Array.Empty<XElement>()));
        return table.Answer(Location, "Connect", ("ConnectResult", Row("ConnectionData", ("InstanceId", InstanceId.ToString("D")),
            ("CatalogResourceId", "2b0c5e9e-6d53-4a3e-8b2a-0f2f1f3a9d10"), ("WebApplicationRelativeDirectory", WebDirectory), ("ServerCapabilities", options.Hosted ? HostedServer : 0),
            ("AuthenticatedUser", user), ("AuthorizedUser", user),
            ("LocationServiceData", ServiceData(Int(asked, "lastChangeId"), (wanted & IncludeServices) != 0 ? Offered() : null)))));

        XElement Row(string type, params (string Name, object? Value)[] members) => table.Row(table.Namespace(Location), type, members);
    }

    private XElement QueryServices(XElement asked)
    {
        (string? Type, string? Identifier)[] filters = [.. Rows(asked, "serviceTypeFilters").Select(filter => (At(filter, "ServiceType"), At(filter, "Identifier")))];
        IEnumerable<ServiceDefinition> found = Offered().Where(definition => filters.Any(filter => filter.Type == "*"
            || string.Equals(filter.Type, definition.Type, StringComparison.OrdinalIgnoreCase)
            && (Guid.TryParse(filter.Identifier, out Guid identifier) ? identifier == Guid.Empty || identifier == new Guid(definition.Identifier) : filter.Identifier is null)));
        return table.Answer(Location, "QueryServices", ("QueryServicesResult", ServiceData(Int(asked, "lastChangeId"), found)));
    }

    /// <summary>The services a client asked for: none where what it kept is still fresh, though how to reach them is always
    /// told, since TEE takes that from every answer.</summary>
    private XElement ServiceData(int known, IEnumerable<ServiceDefinition>? wanted)
    {
        XNamespace space = table.Namespace(Location);
        bool fresh = known == LastChangeId;
        string accessPoint = options.Hosted ? http.Root + "/" : options.AccessPointsHoldDirectory ? http.Root + "/tfs" : http.Root + "/";
        return table.Row(space, "LocationServiceData", ("DefaultAccessMappingMoniker", AccessMoniker), ("LastChangeId", LastChangeId), ("ClientCacheFresh", fresh),
            ("AccessPointsDoNotIncludeWebAppRelativeDirectory", !options.AccessPointsHoldDirectory),
            ("ServiceDefinitions", fresh ? null : wanted?.Select(Defined)),
            ("AccessMappings", new[] { table.Row(space, "AccessMapping", ("DisplayName", "Public Access Mapping"), ("Moniker", AccessMoniker), ("AccessPoint", accessPoint)) }));

        XElement Defined(ServiceDefinition definition)
        {
            string path = AddressOf(definition);
            return table.Row(space, "ServiceDefinition", ("serviceType", definition.Type), ("identifier", definition.Identifier), ("displayName", definition.Type),
                ("relativeToSetting", options.Hosted ? FullyQualified : Context), ("relativePath", options.Hosted ? null : path[WebDirectory.Length..]), ("toolId", definition.Tool),
                ("LocationMappings", options.Hosted
                    ? new[] { table.Row(space, "LocationMapping", ("accessMappingMoniker", AccessMoniker), ("location", http.Root + path)) }
                    : []));
        }
    }

    /// <summary>One service the server offers.</summary>
    /// <param name="Path">Its address, from the collection's, or from the web application's for one above the collections.</param>
    /// <param name="Service">What answers there, as the table names it; null where nothing does.</param>
    private sealed record ServiceDefinition(string Type, string Identifier, string Tool, string Path, string? Service);
}

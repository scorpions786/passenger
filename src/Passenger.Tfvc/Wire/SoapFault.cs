using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>A refusal in SOAP: the server's exception named in its code's subcode, its words, and what it says beside, in a
/// detail some servers name with SOAP's prefix and some without.</summary>
internal static class SoapFault
{
    public static async ValueTask<TfvcFailure> ReadAsync(SoapReader soap)
    {
        (string code, string message) = (string.Empty, string.Empty);
        Dictionary<string, object?> properties = new(StringComparer.Ordinal);
        SoapReader.Place fault = soap.Here();
        while (await soap.ChildAsync(fault).ConfigureAwait(false))
        {
            switch (soap.Name)
            {
                case "Code":
                    code = await CodeAsync(soap).ConfigureAwait(false);
                    break;
                case "Reason":
                    SoapReader.Place reason = soap.Here();
                    while (await soap.ChildAsync(reason).ConfigureAwait(false))
                    {
                        message = message.Length == 0 && soap.Name == "Text" ? await soap.TextAsync().ConfigureAwait(false) : message;
                    }
                    break;
                case "Detail" or "detail":
                    await soap.EachAsync("ExceptionProperties", detail => detail.EachAsync("property", property => PropertyAsync(property, properties))).ConfigureAwait(false);
                    break;
            }
        }
        return Of(new TfvcFault(code, message, properties));
    }

    /// <summary>A refusal as a failure, in the server's words, which come in the language it was asked in.</summary>
    [VerbatimWords("a server's own words for its refusal")]
    public static TfvcFailure Of(TfvcFault fault) =>
        new(TfvcFailureKind.Fault, Words.Verbatim(fault.Message.Length > 0 ? fault.Message : fault.Code)) { Fault = fault };

    /// <summary>The innermost code's name, without its prefix: the outer ones only say whose fault it is.</summary>
    private static async ValueTask<string> CodeAsync(SoapReader soap)
    {
        string code = string.Empty;
        SoapReader.Place here = soap.Here();
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "Value")
            {
                string value = (await soap.TextAsync().ConfigureAwait(false)).Trim();
                code = value[(value.LastIndexOf(':') + 1)..];
            }
            else if (soap.Name == "Subcode" && await CodeAsync(soap).ConfigureAwait(false) is { Length: > 0 } inner)
            {
                code = inner;
            }
        }
        return code;
    }

    private static async ValueTask PropertyAsync(SoapReader soap, Dictionary<string, object?> properties)
    {
        SoapReader.Place here = soap.Here();
        string name = string.Empty;
        while (soap.NextAttribute())
        {
            name = soap.Name == "name" ? soap.Text : name;
        }
        while (await soap.ChildAsync(here).ConfigureAwait(false))
        {
            if (soap.Name == "value")
            {
                properties[name] = await soap.AnyAsync().ConfigureAwait(false);
            }
        }
    }
}

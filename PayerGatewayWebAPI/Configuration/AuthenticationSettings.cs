namespace PayerGatewayWebAPI.Configuration;

/// <summary>
/// On / off switch for the security of calls INTO the gateway (appsettings "Authentication").
///   Enabled = true  : every endpoint (except /health and "/") needs an Azure Entra ID bearer token, checked with the
///                     "AzureAd" section.
///   Enabled = false : no token check at all (the "AzureAd" section is not read). For use until the client has
///                     registered the applications in Entra ID. Keep the gateway on the internal network while it is off.
/// The token the gateway sends to the FHIR API has its own switch: FhirApiToken:Enabled.
/// Read once at startup: restart the gateway after changing it.
/// </summary>
public class AuthenticationSettings
{
    /// <summary>Name of the appsettings section.</summary>
    public const string SectionName = "Authentication";

    /// <summary>True: Azure Entra ID bearer token required. Default false (no security).</summary>
    public bool Enabled { get; set; } = false;
}

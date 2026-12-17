namespace PayerGatewayWebAPI.Configuration;

/// <summary>
/// How the gateway gets its Azure Entra ID access token for the FHIR API (appsettings "FhirApiToken").
/// Client credentials flow (MSAL ConfidentialClientApplication): the gateway signs in as an application with its own
/// app registration (ClientId + ClientSecret) and asks for a token for the FHIR API (Scope). No user is involved.
/// The FHIR API checks the token with its own "AzureAd" section.
/// Enabled = false: no token is requested or sent (the FHIR API runs with Authentication:Enabled = false).
/// Enabled = true : all other values are required; FhirApiTokenProvider stops with a clear message when one is empty.
/// Turn it on together with Authentication:Enabled in the FHIR API.
/// </summary>
public class FhirApiTokenSettings
{
    /// <summary>Name of the appsettings section.</summary>
    public const string SectionName = "FhirApiToken";

    /// <summary>True: send an Entra ID access token to the FHIR API. Default false (no token).</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Entra ID sign-in address. Default: https://login.microsoftonline.com/ (Azure public cloud).</summary>
    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    /// <summary>Tenant (directory) id of the client's Entra ID.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Application (client) id of the gateway's app registration (the app that calls the FHIR API).</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Client secret of the gateway's app registration. Keep it only in the encrypted settings file.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// Token scope of the FHIR API: its Application ID URI followed by "/.default",
    /// e.g. api://{FHIR API client id}/.default (the client credentials flow only accepts ".default").
    /// </summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>Authority used by MSAL: {Instance}{TenantId}, e.g. https://login.microsoftonline.com/{tenant}.</summary>
    public string GetAuthority()
    {
        return Instance.TrimEnd('/') + "/" + TenantId.Trim();
    }
}

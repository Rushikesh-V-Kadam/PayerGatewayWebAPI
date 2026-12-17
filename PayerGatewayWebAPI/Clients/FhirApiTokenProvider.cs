using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;
using PayerGatewayWebAPI.Configuration;
using PayerGatewayWebAPI.Exceptions;

namespace PayerGatewayWebAPI.Clients;

/// <summary>
/// Gets the Azure Entra ID access token that FhirApiClient sends to the FHIR API ("Authorization: Bearer ...").
/// Client credentials flow with MSAL (IConfidentialClientApplication.AcquireTokenForClient), settings "FhirApiToken".
/// One instance for the app: MSAL keeps the token in its memory cache and returns the cached token until shortly
/// before it expires, so Entra ID is not called for every FHIR request.
/// Any failure (missing setting, wrong secret, Entra ID not reachable) becomes a FhirApiException (HTTP 502),
/// because without the token the FHIR API cannot be called.
/// </summary>
public class FhirApiTokenProvider
{
    private readonly FhirApiTokenSettings _settings;
    private readonly ILogger<FhirApiTokenProvider> _logger;
    private readonly object _createLock = new object();
    private IConfidentialClientApplication? _application;

    /// <summary>Created by dependency injection.</summary>
    public FhirApiTokenProvider(IOptions<FhirApiTokenSettings> settings, ILogger<FhirApiTokenProvider> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>True when FhirApiToken:Enabled is on, i.e. FHIR API calls must carry a token.</summary>
    public bool IsEnabled()
    {
        return _settings.Enabled;
    }

    /// <summary>Returns a valid access token for the FHIR API (from MSAL's cache, or a new one from Entra ID).</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        IConfidentialClientApplication application = GetApplication();
        string[] scopes = new string[] { _settings.Scope.Trim() };
        try
        {
            AuthenticationResult result = await application.AcquireTokenForClient(scopes).ExecuteAsync(ct);
            return result.AccessToken;
        }
        catch (MsalServiceException ex)
        {
            // Entra ID refused the request: wrong tenant, client id, secret or scope, or the app has no permission
            _logger.LogError(ex, "Entra ID refused the FHIR API token request (error code {ErrorCode}).", ex.ErrorCode);
            throw new FhirApiException("The gateway could not get an access token for the FHIR API from Azure Entra ID ("
                + ex.ErrorCode + "). Check the FhirApiToken settings (TenantId, ClientId, ClientSecret, Scope).", ex);
        }
        catch (MsalClientException ex)
        {
            // MSAL could not send the request (configuration or network problem)
            _logger.LogError(ex, "The FHIR API token request could not be sent (error code {ErrorCode}).", ex.ErrorCode);
            throw new FhirApiException("The gateway could not get an access token for the FHIR API: " + ex.Message, ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Azure Entra ID could not be reached for the FHIR API token.");
            throw new FhirApiException("Azure Entra ID could not be reached for the FHIR API access token: " + ex.Message, ex);
        }
    }

    /// <summary>Creates the MSAL application once (first call), after checking that every setting is filled in.</summary>
    private IConfidentialClientApplication GetApplication()
    {
        lock (_createLock)
        {
            if (_application != null)
            {
                return _application;
            }

            List<string> missing = new List<string>();
            if (string.IsNullOrWhiteSpace(_settings.Instance))
            {
                missing.Add(FhirApiTokenSettings.SectionName + ":Instance");
            }
            if (string.IsNullOrWhiteSpace(_settings.TenantId))
            {
                missing.Add(FhirApiTokenSettings.SectionName + ":TenantId");
            }
            if (string.IsNullOrWhiteSpace(_settings.ClientId))
            {
                missing.Add(FhirApiTokenSettings.SectionName + ":ClientId");
            }
            if (string.IsNullOrWhiteSpace(_settings.ClientSecret))
            {
                missing.Add(FhirApiTokenSettings.SectionName + ":ClientSecret");
            }
            if (string.IsNullOrWhiteSpace(_settings.Scope))
            {
                missing.Add(FhirApiTokenSettings.SectionName + ":Scope");
            }
            if (missing.Count > 0)
            {
                throw new FhirApiException("The FHIR API needs an Azure Entra ID access token, but these settings are empty: "
                    + string.Join(", ", missing) + ".");
            }

            try
            {
                _application = ConfidentialClientApplicationBuilder
                    .Create(_settings.ClientId.Trim())
                    .WithClientSecret(_settings.ClientSecret)
                    .WithAuthority(_settings.GetAuthority())
                    .Build();
            }
            catch (ArgumentException ex)
            {
                // e.g. Instance or TenantId does not form a valid authority URL
                throw new FhirApiException("The FhirApiToken settings are not valid (authority " + _settings.GetAuthority()
                    + "): " + ex.Message, ex);
            }
            return _application;
        }
    }
}

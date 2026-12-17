using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Identity.Web;
using Microsoft.OpenApi;
using PayerGatewayWebAPI.Clients;
using PayerGatewayWebAPI.Configuration;
using PayerGatewayWebAPI.Constants;
using PayerGatewayWebAPI.Helpers;
using PayerGatewayWebAPI.Middleware;
using PayerGatewayWebAPI.Repositories.Database;
using PayerGatewayWebAPI.Repositories.Interfaces;
using PayerGatewayWebAPI.Services.Cdex;
using PayerGatewayWebAPI.Services.Crd;
using PayerGatewayWebAPI.Services.Pas;
using PayerGatewayWebAPI.Services.Payers;
using Swashbuckle.AspNetCore.SwaggerGen;
using Swashbuckle.AspNetCore.SwaggerUI;

namespace PayerGatewayWebAPI;

/// <summary>
/// Wires the application together. Every class has its own file and comments; this class only registers them.
///
///   STEP 0  Payers   GET  /payers/{insurancePlanId}, POST /payers/{insurancePlanId}/discover
///   STEP 1  CRD      POST /crd/order-sign
///   STEP 2  DTR      not in the gateway for now: order-sign passes the payer's DTR link to the EHR as received
///   STEP 3  PAS      POST /pas/requests, PUT / cancel / GET / inquire (no Subscription: the client EHR's job inquires)
///   STEP 4  CDex     GET  /cdex/requests/{requestId}/information-requests, POST .../attachments (no payer push)
///
/// Authentication (Azure Entra ID), with on / off switches until the client registers the apps in Entra ID:
///   - Authentication:Enabled = true: calls INTO the gateway need "Authorization: Bearer {token}" issued by Entra ID for
///     this API (section "AzureAd", checked by Microsoft.Identity.Web). Public without a token: /health, "/" and Swagger UI.
///   - FhirApiToken:Enabled = true: calls FROM the gateway to the FHIR API carry the gateway's own token
///     (client credentials, section "FhirApiToken").
///   - calls to payers and to the EHR data API are unchanged (no Entra ID token is sent to them).
/// </summary>
public class Startup
{
    private readonly IConfiguration _configuration;
    private readonly AuthenticationSettings _authentication;

    /// <summary>Receives appsettings.json (and environment overrides) and reads the security switch once.</summary>
    public Startup(IConfiguration configuration)
    {
        _configuration = configuration;
        AuthenticationSettings? authentication = configuration.GetSection(AuthenticationSettings.SectionName).Get<AuthenticationSettings>();
        if (authentication == null)
        {
            authentication = new AuthenticationSettings();   // section missing: security off
        }
        _authentication = authentication;
    }

    /// <summary>Registers settings, clients, storage, workflow services, MVC, error handling and Swagger.</summary>
    public void ConfigureServices(IServiceCollection services)
    {
        // ------------------------------------------------------------ 1. settings (appsettings.json sections)
        services.Configure<FhirApiSettings>(_configuration.GetSection(FhirApiSettings.SectionName));
        services.Configure<EhrSettings>(_configuration.GetSection(EhrSettings.SectionName));
        services.Configure<WorkflowSettings>(_configuration.GetSection(WorkflowSettings.SectionName));
        services.Configure<FhirApiTokenSettings>(_configuration.GetSection(FhirApiTokenSettings.SectionName));

        // ------------------------------------------------------------ 1b. authentication: Azure Entra ID bearer tokens
        // Validates the "Authorization: Bearer ..." token of each call against the "AzureAd" section (Instance, TenantId,
        // ClientId, Audience). AllowWebApiToBeAuthorizedByACL = true: tokens of applications (client credentials flow) are
        // accepted without an app role. Only when Authentication:Enabled is true; then every controller needs a valid
        // token (Configure below), except WellKnownController ([AllowAnonymous]).
        if (_authentication.Enabled)
        {
            services
                .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddMicrosoftIdentityWebApi(_configuration.GetSection("AzureAd"));
        }
        // No scope or role rules yet: a valid token is enough.
        services.AddAuthorization();

        // ------------------------------------------------------------ 2. HTTP (one factory; each client sets its own timeout per call)
        // HttpClient has a built-in limit of 100 seconds. It is switched off here (ConfigureHttpClient), because every
        // call already has its own limit from the settings (payer timeouts, FhirApi:TimeoutSeconds, Ehr:TimeoutSeconds).
        services.AddHttpClient(Microsoft.Extensions.Options.Options.DefaultName, ConfigureHttpClient);

        // ------------------------------------------------------------ 3. clients and payers (one instance for the app)
        // FhirApiTokenProvider: one instance, so MSAL's token cache is shared by every FHIR API call
        services.AddSingleton<FhirApiTokenProvider>();
        services.AddSingleton<FhirApiClient>();
        services.AddSingleton<EhrDataClient>();
        services.AddSingleton<PayerRegistry>();
        services.AddSingleton<PayerClient>();

        // ------------------------------------------------------------ 4. storage: the EHR database (through the EHR data API)
        // The gateway has no database connection of its own. Every table (PA_*) and the payer configuration are kept
        // in the EHR's Oracle database; the EHR team's Web API reads and saves the rows (docs/EHR-Data-API.md).
        // Folders: Repositories\Interfaces (what the services use), Repositories\Database (EHR data API).
        // The payer configuration is one payer by insurance plan id (GET payers/{insurancePlanId}, table PA_PAYER).
        services.AddSingleton<IPayerRepository, EhrApiPayerRepository>();
        services.AddSingleton<IPriorAuthRepository, EhrApiPriorAuthRepository>();
        services.AddSingleton<ICdexTaskRepository, EhrApiCdexTaskRepository>();

        // ------------------------------------------------------------ 5. workflow services (one instance per request)
        services.AddScoped<CdsHookBuilder>();
        services.AddScoped<CrdService>();
        services.AddScoped<PasBundleBuilder>();
        services.AddScoped<FacilityResolver>();
        services.AddScoped<PasService>();
        services.AddScoped<CdexService>();
        // No background job: the client EHR decides when to check pended requests. For each pended request in
        // PA_PRIOR_AUTH it calls POST /pas/requests/{requestId}/inquire (latest decision) and
        // GET /cdex/requests/{requestId}/information-requests?refresh=true (payer requests for documents).

        // ------------------------------------------------------------ 6. MVC controllers, validation errors, exceptions
        services.AddControllers(ConfigureMvc);
        services.Configure<ApiBehaviorOptions>(ConfigureApiBehavior);
        services.AddExceptionHandler<ApiExceptionHandler>();
        services.AddProblemDetails();

        // No browser app calls the gateway with scripts (the DTR launch link is a normal page open). Restrict origins in production.
        services.AddCors(ConfigureCors);

        // ------------------------------------------------------------ 7. Swagger
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(ConfigureSwagger);
        if (_authentication.Enabled)
        {
            // "Authorize" button in Swagger UI, only when security is on
            services.AddSwaggerGen(AddSwaggerBearerToken);
        }
    }

    /// <summary>The request pipeline: errors first, then Swagger, CORS, the token check and the controllers.</summary>
    public void Configure(WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseSwagger();
        app.UseSwaggerUI(ConfigureSwaggerUi);
        app.UseCors();
        if (_authentication.Enabled)
        {
            app.UseAuthentication();   // reads and checks the bearer token
            app.UseAuthorization();    // 401 when the token is missing or not valid
            // every controller needs a token, except the ones marked [AllowAnonymous] (/health, "/")
            app.MapControllers().RequireAuthorization();
            app.Logger.LogInformation("Authentication is ON: Azure Entra ID bearer token required.");
        }
        else
        {
            app.MapControllers();
            app.Logger.LogWarning("Authentication is OFF (Authentication:Enabled = false): no token is checked. Turn it on once the Entra ID apps are registered.");
        }
    }

    // ================================================================== option methods (named methods instead of lambdas)

    /// <summary>
    /// Removes HttpClient's own 100 second limit. PayerClient, FhirApiClient and EhrDataClient stop each call
    /// themselves after the configured number of seconds, so a configured timeout above 100 seconds works too.
    /// </summary>
    private static void ConfigureHttpClient(HttpClient client)
    {
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>Accepts "application/fhir+json" request bodies.</summary>
    private static void ConfigureMvc(MvcOptions options)
    {
        // Only [Required] fields are required (services check the rest and return clear messages)
        options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;

        foreach (IInputFormatter formatter in options.InputFormatters)
        {
            SystemTextJsonInputFormatter? json = formatter as SystemTextJsonInputFormatter;
            if (json != null)
            {
                json.SupportedMediaTypes.Add(ApiHeaders.FhirJson);
            }
        }
    }

    /// <summary>Invalid request bodies (wrong JSON, missing required fields) return our ApiError format with 400.</summary>
    private static void ConfigureApiBehavior(ApiBehaviorOptions options)
    {
        options.InvalidModelStateResponseFactory = ModelValidationResponse.Create;
    }

    /// <summary>Allows any origin (the DTR app is a browser app). Restrict in production.</summary>
    private static void ConfigureCors(CorsOptions options)
    {
        CorsPolicyBuilder policy = new CorsPolicyBuilder();
        policy.AllowAnyOrigin();
        policy.AllowAnyHeader();
        policy.AllowAnyMethod();
        options.AddDefaultPolicy(policy.Build());
    }

    /// <summary>Swagger document: title and XML comments (descriptions + examples).</summary>
    private static void ConfigureSwagger(SwaggerGenOptions options)
    {
        OpenApiInfo info = new OpenApiInfo();
        info.Title = "Payer Gateway Web API";
        info.Version = "v1";
        // Swagger shows the description as Markdown
        info.Description =
            "Prior authorization between the EHR and the payers.\n\n" +
            "**Steps**\n" +
            "1. **CRD** - `POST /crd/order-sign`: does the order need prior authorization or documentation?\n" +
            "2. **DTR** - when documentation is needed, open the link from order-sign; the payer's app collects the answers.\n" +
            "3. **PAS** - `POST /pas/requests`: send the prior authorization request. For a pended request, call `inquire` later.\n" +
            "4. **CDex** - when the payer asks for more, send the documents with `attachments`.\n\n" +
            "Every request names the payer with `insurancePlanId`. All data is saved in the EHR database.\n\n" +
            "**Authentication**: switched by `Authentication:Enabled`. When on: Azure Entra ID bearer token; click **Authorize** " +
            "and paste an access token for this API (only the token, without the word Bearer). `/health` never needs a token.\n\n" +
            "Errors always look like `{ \"error\": \"...\", \"details\": [ ... ], \"traceId\": \"...\" }`.";
        options.SwaggerDoc("v1", info);

        string xmlFile = Path.Combine(AppContext.BaseDirectory, "PayerGatewayWebAPI.xml");
        if (File.Exists(xmlFile))
        {
            options.IncludeXmlComments(xmlFile, true);
        }

        // non-nullable properties are shown as required
        options.SupportNonNullableReferenceTypes();
    }

    /// <summary>"Authorize" button in Swagger UI: sends the pasted token as "Authorization: Bearer &lt;token&gt;".</summary>
    private static void AddSwaggerBearerToken(SwaggerGenOptions options)
    {
        OpenApiSecurityScheme scheme = new OpenApiSecurityScheme();
        scheme.Type = SecuritySchemeType.Http;
        scheme.Scheme = "bearer";
        scheme.BearerFormat = "JWT";
        scheme.In = ParameterLocation.Header;
        scheme.Description = "Azure Entra ID access token for the Payer Gateway. Paste only the token (without \"Bearer \").";
        options.AddSecurityDefinition(BearerSchemeName, scheme);
        options.AddSecurityRequirement(CreateBearerRequirement);
    }

    /// <summary>Name of the bearer token security scheme in the Swagger document.</summary>
    private const string BearerSchemeName = "Bearer";

    /// <summary>Every operation lists the bearer token (endpoints with [AllowAnonymous] simply ignore it).</summary>
    private static OpenApiSecurityRequirement CreateBearerRequirement(OpenApiDocument document)
    {
        OpenApiSecurityRequirement requirement = new OpenApiSecurityRequirement();
        requirement.Add(new OpenApiSecuritySchemeReference(BearerSchemeName, document), new List<string>());
        return requirement;
    }

    /// <summary>Swagger UI options: page title, request duration and the Schema tab opened first.</summary>
    private static void ConfigureSwaggerUi(SwaggerUIOptions options)
    {
        options.DocumentTitle = "Payer Gateway Web API";
        options.DisplayRequestDuration();

        // open the "Schema" tab first, so each property is shown with its description, required mark and default
        options.DefaultModelRendering(ModelRendering.Model);
        // show the properties of the body already expanded
        options.DefaultModelExpandDepth(2);
    }
}

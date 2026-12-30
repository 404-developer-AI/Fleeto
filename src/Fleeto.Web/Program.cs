using System.Threading.RateLimiting;
using Fleeto.Core.Domain;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure;
using Fleeto.Infrastructure.Hosting;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Performance;
using Fleeto.Web;
using Fleeto.Web.Account;
using Fleeto.Web.Api;
using Fleeto.Web.Components;
using Fleeto.Web.Performance;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

// Logging: console for containers, plus a rolling file (logs/fleeto-web-<date>.log). Never log secrets.
builder.Logging.AddSimpleConsole(options => options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss ");
builder.Logging.AddFile(options =>
{
    options.LogDirectory = Path.Combine(builder.Environment.ContentRootPath, "logs");
    options.FileName = "fleeto-web-";
    options.Extension = "log";
    options.FileSizeLimit = 10 * 1024 * 1024;
    options.RetainedFileCountLimit = 14;
});

// Container: plain HTTP on Web:HttpPort behind Caddy. Development: the URLs from launchSettings (https://localhost:7100).
var httpPort = builder.Configuration.GetValue("Web:HttpPort", 0);
if (httpPort > 0)
{
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenAnyIP(httpPort);
        WebRequestLimits.Configure(options);
    });
}
else
{
    builder.WebHost.ConfigureKestrel(WebRequestLimits.Configure);
}

// Antiforgery tokens and authentication cookies are protected with these keys, so they must survive restarts. The directory is
// a volume only the web container mounts, and every key in it is sealed with the root key (0.6.0).
var keysDirectory = Environment.ExpandEnvironmentVariables(builder.Configuration["DataProtection:KeysDirectory"] ?? "/app/keys");
Directory.CreateDirectory(keysDirectory);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
    .SetApplicationName("Fleeto.Web")
    .ProtectKeysWithRootKey();

builder.Services.AddFleetoInfrastructure(builder.Configuration, FleetoComponent.Web);

builder.Services.AddIdentity<ApplicationUser, ApplicationRole>(WebServiceRegistration.ConfigureIdentity)
    .AddFleetoIdentityStores();

// A changed security stamp (password, roles, two-factor reset, deletion) ends other sessions within five minutes.
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromMinutes(5);
    // The refreshed principal is built from the user store, which does not know how this session signed in (0.5.0).
    options.OnRefreshingPrincipal = context =>
    {
        TwoFactorGate.CarryOverSecondFactor(context.CurrentPrincipal, context.NewPrincipal);
        SignInSession.CarryOver(context.CurrentPrincipal, context.NewPrincipal);
        return Task.CompletedTask;
    };
});

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/account/login";
    options.LogoutPath = "/api/account/logout";
    options.AccessDeniedPath = "/access-denied";
    options.ExpireTimeSpan = TimeSpan.FromHours(12);
    options.SlidingExpiration = true;
    // __Host- prefix: Secure, path /, no domain attribute, so no other host can set or read it.
    options.Cookie.Name = "__Host-fleeto-auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    // Lax rather than Strict: links in alert emails must open the page for a signed-in user. Lax still withholds the
    // cookie from cross-site posts, frames and WebSocket handshakes; every form post also carries an antiforgery token.
    options.Cookie.SameSite = SameSiteMode.Lax;
    SignInSession.Configure(options);
});

builder.Services.Configure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme,
    WebServiceRegistration.ConfigureTwoFactorTicketCookie);

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "__Host-fleeto-af";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
});

builder.Services.AddAuthorizationBuilder().AddFleetoPolicies();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        await context.HttpContext.Response.WriteAsync("Too many attempts from this address. Wait a few minutes, then try again.", cancellationToken);
    };

    // Credential stuffing and password spraying: lockout protects one account, this protects the endpoint.
    options.AddPolicy(AccountEndpoints.AuthRateLimitPolicy, AuthRateLimit.Partition);

    // The agent download is anonymous and large; a generous limit that still stops someone from draining bandwidth.
    options.AddPolicy(AccountEndpoints.DownloadRateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
        EndpointExtensions.ClientPartitionKey(context),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));

    // Two small files per agent download, so they never use up the limit of the downloads themselves.
    options.AddPolicy(AccountEndpoints.ManifestRateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
        EndpointExtensions.ClientPartitionKey(context),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));

    // Claims of Fleeto Connect (0.8.0): one per opened web interface; enough for a team behind one address, too few to guess a secret.
    options.AddPolicy(ConnectEndpoints.ClaimRateLimitPolicy, ConnectEndpoints.ClaimLimit);
});

// After AddRateLimiter: API rejections are answered as problem details, everything else as above.
builder.Services.AddFleetoPublicApi(builder.Configuration);

builder.Services.AddHttpContextAccessor();
builder.Services.AddMudServices();
// After MudBlazor: the dialog service that leaves an open dialog out of the measured interaction (0.7.0).
builder.Services.AddScoped<MudBlazor.IDialogService, PerfDialogService>();
builder.Services.AddRazorComponents().AddInteractiveServerComponents()
    .AddHubOptions(options => options.MaximumReceiveMessageSize = CircuitLimits.MaxReceiveMessageBytes);
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
builder.Services.AddFleetoWebServices();

var app = builder.Build();

// Fail at start, with a clear message, when the root key or the database password is missing, rather than on the first page.
try
{
    app.Services.GetRequiredService<ISecretProtector>();
    app.Services.GetRequiredService<Fleeto.Infrastructure.Security.WebKey>();
    app.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
    KeyRingProtection.RetireUnencryptedKeys(app.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.KeyManagement.IKeyManager>(),
        new DirectoryInfo(keysDirectory), app.Logger);
}
catch (Exception ex)
{
    app.Logger.LogCritical(ex, "fleeto-web cannot start: {Message}", ex.Message);
    throw;
}

app.Logger.LogInformation("fleeto-web {Version} starting", FleetoVersion.Current);
app.Services.GetRequiredService<PerfRecorder>().UseConnections(() => PerfCircuitHandler.Open);

if (app.Configuration.GetValue<bool>("ReverseProxy:Enabled"))
{
    // Caddy reaches the container from the gateway address of the instance's edge network: trust exactly that address.
    app.UseForwardedHeaders(ReverseProxyHeaders.Options(app.Configuration));
}

// The security monitor (0.7.0): a blocked address is refused before anything else, by the caller's address, not the proxy's.
app.UseMiddleware<IpBlockMiddleware>();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

if (!app.Configuration.GetValue<bool>("ReverseProxy:Enabled"))
{
    app.UseHttpsRedirection();
}

app.UseFleetoSecurityHeaders();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseFleetoPublicApiProblems();
app.UseRouting();
// After routing, so a real route is never judged by its path; before the measurements, so a probe is not measured as a page.
app.UseMiddleware<ScannerDetectionMiddleware>();
// Right after routing, so the route template is known and refused requests are measured too (0.7.0).
app.UseMiddleware<PerfHttpMiddleware>();
// Before the limiter: a sign-in form another web site posts must not use up the attempts of the visitor's address.
app.UseMiddleware<CrossSiteSignInMiddleware>();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
// Before the hub: only the instance's own web address may open a Blazor circuit (a SameSite=Lax cookie does not separate
// hosts of one registrable domain), like the remote relay's Origin check.
app.UseMiddleware<BlazorHubOriginMiddleware>();
app.UseMiddleware<TwoFactorEnforcementMiddleware>();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapAccountEndpoints();
app.MapEntraSignInEndpoints();
app.MapOperationalEndpoints();
app.MapConnectEndpoints();
app.MapStatusPreviewEndpoints();
app.MapFleetoPublicApi();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .WithCircuitMessageLimit();

app.Run();

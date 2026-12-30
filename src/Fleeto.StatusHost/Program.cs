using System.Net;
using System.Reflection;
using System.Threading.RateLimiting;
using Fleeto.StatusHost;
using Fleeto.StatusPages;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = 0;
    kestrel.Limits.MaxConcurrentConnections = 5000;
});

// The framework logs every request with its full address, also a refused one. The address of a client page is a secret, and a caller would
// decide how much is written; who asked for what is in the access log, without the address.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var options = builder.Configuration.GetSection("StatusHost").Get<StatusHostOptions>() ?? new StatusHostOptions();
if (options.Fqdn.Length == 0)
{
    throw new InvalidOperationException("StatusHost:Fqdn is not set.");
}

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<InstanceRegistry>();
builder.Services.AddSingleton(new TargetProbe(MeasureLoop.Allowed(options.OwnAddresses), "status-monitor/1.0"));
builder.Services.AddSingleton<AccessLog>();
builder.Services.AddSingleton<MessageSlots>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AccessLog>());
builder.Services.AddHostedService<RefreshLoop>();
builder.Services.AddHostedService<MeasureLoop>();
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Per address, an IPv6 address with its /64. A page refreshes itself once a minute; an office behind one address still fits.
    limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(
        Network(context.Connection.RemoteIpAddress),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

// Read the instances before the port opens: a wrong file stops the start instead of showing half of the pages.
var instances = app.Services.GetRequiredService<InstanceRegistry>();
var access = app.Services.GetRequiredService<AccessLog>();
var slots = app.Services.GetRequiredService<MessageSlots>();
var time = app.Services.GetRequiredService<TimeProvider>();
var version = typeof(StatusHostOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

if (IPAddress.TryParse(options.TrustedProxy, out var proxy))
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1 };
    forwarded.KnownProxies.Clear();
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Add(proxy);
    app.UseForwardedHeaders(forwarded);
}

app.UseRateLimiter();
app.Run(async context =>
{
    var request = context.Request;
    var host = request.Host.Host.ToLowerInvariant();
    if (request.Path == "/health" && context.Connection.RemoteIpAddress is { } local && IPAddress.IsLoopback(local))
    {
        await context.Response.WriteAsync("ok");
        return;
    }

    if (host == options.Fqdn && request.Path == StatusProtocol.MessagePath && HttpMethods.IsPost(request.Method))
    {
        await MessageAsync(context);
        return;
    }

    Serve(context, host, out var pageId, out var body);
    access.Write(context.Connection.RemoteIpAddress, pageId, context.Response.StatusCode);
    if (body is not null && !HttpMethods.IsHead(request.Method))
    {
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }
});
app.Run();

// Every address that is not a page gets the same bare 404, so an address cannot be told apart by its answer.
void Serve(HttpContext context, string host, out Guid? pageId, out byte[]? body)
{
    pageId = null;
    body = null;
    var response = context.Response;
    response.StatusCode = StatusCodes.Status404NotFound;
    response.Headers.XContentTypeOptions = "nosniff";
    response.Headers["Referrer-Policy"] = "no-referrer";
    response.Headers["X-Robots-Tag"] = "noindex";
    response.Headers.CacheControl = "no-store";
    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
    {
        return;
    }

    var path = (context.Request.Path.Value ?? "/")[1..];
    var logo = path == "logo" || path.EndsWith("/logo", StringComparison.Ordinal);
    if (logo)
    {
        path = path == "logo" ? "" : path[..^"/logo".Length];
    }

    if (instances.ByDomain(host)?.Find(host, path) is not { } page || (logo && page.Logo is null))
    {
        return;
    }

    pageId = page.Id;
    body = logo ? page.Logo : page.Html;
    response.StatusCode = StatusCodes.Status200OK;
    response.ContentType = logo ? page.LogoType : "text/html; charset=utf-8";
    response.ContentLength = body!.Length;
    response.Headers.ContentSecurityPolicy = logo ? "default-src 'none'" : page.ContentSecurityPolicy;
    response.Headers.CacheControl = logo ? "private, max-age=3600" : "no-store";
}

async Task MessageAsync(HttpContext context)
{
    // The body is read only for an instance that is linked here, and never beyond its limit.
    if (!Guid.TryParse(context.Request.Headers[StatusProtocol.InstanceHeader], out var id) || instances.ById(id) is not { } instance)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var signature = new byte[64];
    if (!Convert.TryFromBase64String(context.Request.Headers[StatusProtocol.SignatureHeader].ToString(), signature, out var length) || length != 64)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    Accepted accepted;
    var sender = Network(context.Connection.RemoteIpAddress);
    using (var slot = slots.TryTake(id, sender))
    {
        if (slot is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (await ReadAsync(context) is not { } body)
        {
            return;
        }

        accepted = instance.Accept(body, signature, version);
        if (accepted.Answer is not null)
        {
            slots.Accepted(id, sender);
        }
    }

    context.Response.StatusCode = accepted.StatusCode;
    if (accepted.Answer is { } answer)
    {
        context.Response.ContentType = "application/json";
        await context.Response.Body.WriteAsync(StatusProtocol.Serialize(answer), context.RequestAborted);
        return;
    }

    app.Logger.LogWarning("A message of instance {InstanceId} was refused: {Reason}", id, accepted.Reason);
    await context.Response.WriteAsync(accepted.Reason ?? "", context.RequestAborted);
}

// The whole body, or null when it is too large or did not arrive in time; the answer is set then.
async Task<byte[]?> ReadAsync(HttpContext context)
{
    if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
    {
        limit.MaxRequestBodySize = StatusProtocol.MaxMessageBytes;
    }

    using var deadline = new CancellationTokenSource(MessageSlots.ReadLimit, time);
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, context.RequestAborted);
    using var body = new MemoryStream();
    try
    {
        await context.Request.Body.CopyToAsync(body, stop.Token);
        return body.ToArray();
    }
    catch (BadHttpRequestException ex)
    {
        context.Response.StatusCode = ex.StatusCode;
        return null;
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
    {
        context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
        return null;
    }
}

static string Network(IPAddress? address)
{
    if (address is null)
    {
        return "";
    }

    var bytes = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes();
    return Convert.ToHexString(bytes.AsSpan(0, bytes.Length == 16 ? 8 : 4));
}

/// <summary>For the tests.</summary>
public partial class Program;

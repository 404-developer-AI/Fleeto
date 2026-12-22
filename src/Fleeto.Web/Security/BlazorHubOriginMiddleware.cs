using Fleeto.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Security;

/// <summary>
/// Refuses a handshake to the Blazor hub (<c>/_blazor</c>) whose Origin is not the instance's own web address, and one
/// that carries no Origin. The session cookie is <c>SameSite=Lax</c>, which separates sites (registrable domains) but not
/// two hosts of one site, so without this check a page on a sibling host — for example a compromised status host under the
/// customer's domain — could open a circuit in a signed-in user's browser and act as that user, within the roles and
/// groups of that user. The gateway's remote relay already guards its WebSocket this way
/// (<c>RemoteRelay.OriginAllowed</c>); this is its equivalent for the hub. It runs before the hub is reached, so a refused
/// handshake never starts a circuit. A browser always sends Origin on a WebSocket handshake and a POST, so a missing Origin is
/// refused there too. It sends none on a plain GET to the own address, which a page needs before it opens its connection.
/// </summary>
public sealed class BlazorHubOriginMiddleware
{
    private readonly RequestDelegate _next;

    public BlazorHubOriginMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IFleetoDbContextFactory dbFactory)
    {
        if (!context.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        await using var db = dbFactory.CreateSystem();
        var webBaseUrl = await db.InstanceSettings.AsNoTracking()
            .Select(i => i.WebBaseUrl)
            .SingleOrDefaultAsync(context.RequestAborted);

        // Fail closed: before an instance is configured, or when the Origin does not match, the hub is not opened.
        if (webBaseUrl is null || !Allowed(context.Request, webBaseUrl))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Open Fleeto from its own web address.", context.RequestAborted);
            return;
        }

        await _next(context);
    }

    private static bool Allowed(HttpRequest request, string webBaseUrl)
    {
        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0)
        {
            return OriginAllowed(origin, webBaseUrl);
        }

        // Over HTTP/2 a WebSocket handshake is a CONNECT, over HTTP/1.1 a GET with Upgrade.
        return HttpMethods.IsGet(request.Method) && !request.Headers.ContainsKey("Upgrade") &&
               request.Headers["Sec-Fetch-Site"].ToString() is "" or "same-origin";
    }

    /// <summary>
    /// True when <paramref name="origin"/> is an absolute URL with the same scheme, host and port as the instance's web
    /// base URL. Mirrors <c>RemoteRelay.OriginAllowed</c> in the gateway; an empty or malformed Origin is not allowed.
    /// </summary>
    internal static bool OriginAllowed(string origin, string webBaseUrl)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var given) ||
            !Uri.TryCreate(webBaseUrl, UriKind.Absolute, out var expected))
        {
            return false;
        }

        return string.Equals(given.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(given.Host, expected.Host, StringComparison.OrdinalIgnoreCase) && given.Port == expected.Port;
    }
}

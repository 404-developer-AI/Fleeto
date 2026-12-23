using System.Threading.RateLimiting;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Account;
using Microsoft.AspNetCore.RateLimiting;

namespace Fleeto.Web.Security;

/// <summary>
/// The limit on sign-in attempts per address (<see cref="AccountEndpoints.AuthRateLimitPolicy"/>). Lockout protects one account, this
/// protects the endpoint against credential stuffing and password spraying.
/// <para>
/// The way back from Microsoft is a GET that any web page can make the browser of a visitor send, so it never counts for the sign-in
/// forms: it has a limit of its own, and one for requests without the cookie of a started sign-in, which lead nowhere. That cookie is
/// SameSite=Lax, so an image on another page never carries it.
/// </para>
/// </summary>
public static class AuthRateLimit
{
    public const int Attempts = 10;
    public const int CallbacksWithoutSignIn = 60;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    public static RateLimitPartition<string> Partition(HttpContext context)
    {
        var address = EndpointExtensions.ClientPartitionKey(context);
        if (!context.Request.Path.Equals(EntraSignIn.CallbackPath, StringComparison.OrdinalIgnoreCase))
        {
            return Limit(address, Attempts);
        }

        return context.Request.Cookies.ContainsKey(EntraSignInEndpoints.CookieName)
            ? Limit("callback " + address, Attempts)
            : Limit("callback without sign-in " + address, CallbacksWithoutSignIn);
    }

    private static RateLimitPartition<string> Limit(string key, int permits) => RateLimitPartition.GetFixedWindowLimiter(key,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = Window, QueueLimit = 0 });
}

/// <summary>
/// Refuses a sign-in form that a page of another web site posts, before the limiter counts it: the antiforgery check would refuse it as
/// well, but only after it used up an attempt of the visitor's address, so such a page could keep everybody at that address out.
/// </summary>
public sealed class CrossSiteSignInMiddleware
{
    private readonly RequestDelegate _next;

    public CrossSiteSignInMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (!HttpMethods.IsPost(request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName != AccountEndpoints.AuthRateLimitPolicy ||
            !(string.Equals(site, "cross-site", StringComparison.OrdinalIgnoreCase) ||
              SecuritySignal.IsForeignOrigin(site, request.Headers.Origin.ToString(), request.Host.Host)))
        {
            return _next(context);
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync("This form was sent by another web site. Open the sign-in page of Fleeto and sign in there.",
            context.RequestAborted);
    }
}
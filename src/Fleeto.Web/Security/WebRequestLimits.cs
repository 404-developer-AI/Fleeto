using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Fleeto.Web.Security;

/// <summary>
/// How much a request may make web read. The forms of web are small and read into memory before anything about the caller is known, also
/// on pages without a sign-in, so the default of Kestrel (30 MB) would let anybody fill the memory. Files travel over the Blazor
/// connection, which has its own limit per message (<see cref="CircuitLimits"/>).
/// </summary>
public static class WebRequestLimits
{
    /// <summary>For every request. An endpoint that needs more says so itself, with a reason.</summary>
    public const long MaxBodyBytes = 64 * 1024;

    public static void Configure(KestrelServerOptions options)
    {
        options.AddServerHeader = false;
        options.Limits.MaxRequestBodySize = MaxBodyBytes;
    }

    /// <summary>Without WebSockets a browser posts the messages of its Blazor connection, so those keep the limit of a message.</summary>
    public static RazorComponentsEndpointConventionBuilder WithCircuitMessageLimit(this RazorComponentsEndpointConventionBuilder pages)
    {
        pages.Add(endpoint =>
        {
            if (endpoint is RouteEndpointBuilder { RoutePattern.RawText: { } route } && route.Trim('/') == "_blazor")
            {
                endpoint.Metadata.Add(new RequestSizeLimitAttribute(CircuitLimits.MaxReceiveMessageBytes));
            }
        });
        return pages;
    }
}

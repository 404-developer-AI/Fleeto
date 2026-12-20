using Fleeto.Core.Domain;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace Fleeto.Web.Account;

/// <summary>
/// The preview of a status page (0.9.0), also of a draft: the very page a visitor gets, in a tab of its own for a signed-in user. It carries
/// the content security policy of the status host, so nothing written on a page can do more here than it could there.
/// </summary>
public static class StatusPreviewEndpoints
{
    public static IEndpointRouteBuilder MapStatusPreviewEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/status-pages/{id:guid}/preview", async (Guid id, HttpContext http, StatusPageService pages, CancellationToken cancellationToken) =>
        {
            if (await CallerOf(http, cancellationToken) is not { } caller || await pages.PreviewAsync(caller, id, cancellationToken) is not { } preview)
            {
                return Results.NotFound();
            }

            http.Response.Headers.ContentSecurityPolicy = Policy(preview.Page.StyleHash);
            return Results.Content(preview.Page.Html, "text/html; charset=utf-8");
        }).RequireAuthorization(FleetoPolicies.PermissionPrefix + Permissions.StatusPagesView);

        app.MapGet("/status-pages/{id:guid}/preview/logo", async (Guid id, HttpContext http, StatusPageService pages, CancellationToken cancellationToken) =>
        {
            if (await CallerOf(http, cancellationToken) is not { } caller || await pages.PreviewAsync(caller, id, cancellationToken) is not { Logo: { } logo })
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(Convert.FromBase64String(logo), "image/png");
        }).RequireAuthorization(FleetoPolicies.PermissionPrefix + Permissions.StatusPagesView);

        return app;
    }

    internal static string Policy(string styleHash) =>
        $"default-src 'none'; style-src '{styleHash}'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    /// <summary>The caller of this request by the same rules as a page: the sign-in of the request, then roles and groups from the database.</summary>
    private static Task<Caller?> CallerOf(HttpContext http, CancellationToken cancellationToken)
    {
        var provider = (IHostEnvironmentAuthenticationStateProvider)http.RequestServices.GetRequiredService<AuthenticationStateProvider>();
        provider.SetAuthenticationState(Task.FromResult(new AuthenticationState(http.User)));
        return http.RequestServices.GetRequiredService<CurrentUser>().TryGetAsync(cancellationToken);
    }
}

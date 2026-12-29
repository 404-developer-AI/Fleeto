using Fleeto.Core.Domain;
using System.Security.Claims;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Settings;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Account;

/// <summary>
/// Sign-in, two-factor, sign-out and first-admin setup as plain HTML form posts. Form posts rather than Blazor calls,
/// because only an HTTP response can set or clear the authentication cookie, and because the rate limiter and the real
/// client IP apply to HTTP requests, not to circuit messages.
/// </summary>
public static class AccountEndpoints
{
    public const string AuthRateLimitPolicy = "auth";
    public const string DownloadRateLimitPolicy = "agent-download";

    /// <summary>The release manifest and its install signature: two small files that go with every download of an agent.</summary>
    public const string ManifestRateLimitPolicy = "agent-manifest";

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/account/login", LoginAsync)
            .AllowAnonymous().RequireRateLimiting(AuthRateLimitPolicy).ValidateAntiforgery("/account/login?error=expired").WithAnonymousPrincipal();

        app.MapPost("/api/account/two-factor", TwoFactorAsync)
            .AllowAnonymous().RequireRateLimiting(AuthRateLimitPolicy).ValidateAntiforgery("/account/login?error=twofactorexpired").WithAnonymousPrincipal();

        app.MapPost("/api/account/logout", LogoutAsync)
            .AllowAnonymous().RequireRateLimiting(AuthRateLimitPolicy).ValidateAntiforgery("/");

        app.MapPost("/api/account/setup-2fa", SetupTwoFactorAsync)
            .RequireAuthorization().RequireRateLimiting(AuthRateLimitPolicy).ValidateAntiforgery("/account/setup-2fa?error=expired");

        app.MapPost("/api/setup", SetupFirstAdminAsync)
            .AllowAnonymous().RequireRateLimiting(AuthRateLimitPolicy).ValidateAntiforgery("/setup?error=expired").WithAnonymousPrincipal();

        return app;
    }

    private static async Task<IResult> LoginAsync(HttpContext context, SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users,
        IAuditLog audit, FailedAttemptAudit failures, TimeProvider time, SignInSecurity security, SignInGate gate, PasswordCheckLimit checks,
        IPasswordHasher<ApplicationUser> hasher, FleetoDbContext db)
    {
        var userAgent = SignInSecurity.UserAgent(context);
        var form = await context.Request.ReadFormAsync();
        var email = form["Email"].ToString().Trim();
        var password = form["Password"].ToString();
        var returnUrl = EndpointExtensions.SafeReturnUrl(form["ReturnUrl"].ToString());
        var returnQuery = returnUrl == "/" ? string.Empty : "&returnUrl=" + Uri.EscapeDataString(returnUrl);

        if (email.Length is 0 or > 320 || password.Length is 0 or > AccountService.MaximumPasswordLength)
        {
            return Results.Redirect("/account/login?error=invalid" + returnQuery);
        }

        if (!checks.TryCount(context.Connection.RemoteIpAddress))
        {
            security.RateLimited(context);
            return Results.Text("Too many attempts from this network. Wait a few minutes, then try again.",
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        var user = await users.FindByEmailAsync(email);
        // One attempt at a time per account, each on the count the previous one left, so a burst cannot outrun the lockout. An address without a
        // password waits its turn in the same way, or a burst would tell which addresses have one. A linked user gets the gate of the address:
        // attempts here must not hold up the authenticator codes of that user.
        using var turn = await gate.EnterAsync(user is { IsLinkedToEntra: false } ? user.Id : gate.KeyOf(users.NormalizeEmail(email)),
            context.RequestAborted);
        // After the turn of the account, so attempts on one account never hold the places of the others. Every way through takes a place, so
        // a busy moment does not tell which addresses have an account either. It ends with the password check; disposing it twice is fine.
        using var check = await checks.EnterAsync(context.RequestAborted);
        if (check is null)
        {
            return Results.Redirect("/account/login?error=busy" + returnQuery);
        }

        if (turn is null)
        {
            CheckNothing(hasher, password);
            check.Dispose();
            security.Failed(context);
            var refused = new { Route = "password", Reason = "too many attempts at once", UserAgent = userAgent };
            await (user is null
                ? failures.WriteForUnknownAsync("password", UnknownRecord(email, context, refused))
                : failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context, refused)));
            return Results.Redirect("/account/login?error=invalid" + returnQuery);
        }

        if (user is not null)
        {
            await db.Entry(user).ReloadAsync(context.RequestAborted);
        }

        if (user is { IsLinkedToEntra: true })
        {
            // A linked user has no password at all (0.5.0); the answer stays the same as for a wrong password, so the form
            // does not say which accounts sign in with Microsoft. The button for that is on the page.
            CheckNothing(hasher, password);
            check.Dispose();
            security.Failed(context);
            await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context,
                new { Route = "password", Reason = "the account signs in with Microsoft Entra ID", UserAgent = userAgent }));
            return Results.Redirect("/account/login?error=invalid" + returnQuery);
        }

        if (user is not null)
        {
            // lockoutOnFailure: repeated wrong passwords lock the account (5 attempts, 15 minutes).
            var wasLockedOut = await users.IsLockedOutAsync(user);
            var result = await signIn.PasswordSignInAsync(user, password, isPersistent: false, lockoutOnFailure: true);
            if (!result.Succeeded && !result.RequiresTwoFactor && (wasLockedOut || user.PasswordHash is null))
            {
                // Identity did not look at the password.
                CheckNothing(hasher, password);
            }

            check.Dispose();
            if (result.Succeeded)
            {
                // Succeeded means the account has no two-factor authentication yet: the session is restricted to the setup
                // page until it is done (TwoFactorEnforcementMiddleware). It gets a key of its own: whoever signed in earlier with
                // this password may have noted the previous one.
                if (!await AccountService.StartTwoFactorSetupAsync(users, user))
                {
                    await signIn.SignOutAsync();
                    return Results.Redirect("/account/login?error=expired" + returnQuery);
                }

                // The new key came with a new security stamp; this cookie carries it and replaces the one of PasswordSignInAsync.
                await signIn.SignInWithClaimsAsync(user, isPersistent: false, [new Claim("amr", "pwd")]);
                await RecordLoginAsync(users, user, time);
                await security.SucceededAsync(user.Id, context);
                await audit.WriteAsync(UserRecord(AuditActions.LoginSucceeded, user, context,
                    new { Route = "password", TwoFactor = "not set up", UserAgent = userAgent }));
                return Results.Redirect("/account/setup-2fa");
            }

            if (result.RequiresTwoFactor)
            {
                await TwoFactorTicket.IssueAsync(context, user);
                return Results.Redirect("/account/two-factor" + (returnUrl == "/" ? string.Empty : "?returnUrl=" + Uri.EscapeDataString(returnUrl)));
            }

            security.Failed(context);
            await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context,
                new { Route = "password", Reason = result.IsLockedOut ? "locked out" : result.IsNotAllowed ? "not allowed" : "wrong password", UserAgent = userAgent }));
            if (result.IsLockedOut && !wasLockedOut)
            {
                await audit.WriteAsync(UserRecord(AuditActions.LockedOut, user, context, new { Route = "password" }));
            }
        }
        else
        {
            CheckNothing(hasher, password);
            check.Dispose();
            security.Failed(context);
            await failures.WriteForUnknownAsync("password",
                UnknownRecord(email, context, new { Route = "password", Reason = "unknown email address", UserAgent = userAgent }));
        }

        // The same answer for an unknown address, a wrong password and a locked account, so the form does not reveal which accounts
        // exist. The message on the page tells everybody about the lockout.
        return Results.Redirect("/account/login?error=invalid" + returnQuery);
    }

    private static AuditRecord UnknownRecord(string email, HttpContext context, object details) => new(AuditActions.LoginFailed, "User", "unknown", null,
        AuditActorType.User, "unknown", SafeText.Cut(email, 200), details, context.RemoteIp());

    /// <summary>Takes the time of a password check where there is no password to check (<see cref="Argon2idPasswordHasher.NoAccountHash"/>).</summary>
    private static void CheckNothing(IPasswordHasher<ApplicationUser> hasher, string password) =>
        hasher.VerifyHashedPassword(new ApplicationUser(), Argon2idPasswordHasher.NoAccountHash, password);

    private static async Task<IResult> TwoFactorAsync(HttpContext context, SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users,
        IAuditLog audit, FailedAttemptAudit failures, TimeProvider time, SignInSecurity security, SignInGate gate, FleetoDbContext db)
    {
        var userAgent = SignInSecurity.UserAgent(context);
        var form = await context.Request.ReadFormAsync();
        var code = AccountService.NormalizeCode(form["Code"].ToString());
        var isRecoveryCode = form["IsRecoveryCode"].ToString() is "true" or "on";
        var returnUrl = EndpointExtensions.SafeReturnUrl(form["ReturnUrl"].ToString());

        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null)
        {
            return Results.Redirect("/account/login?error=twofactorexpired");
        }

        if (code.Length is 0 or > 64)
        {
            return Results.Redirect("/account/two-factor?error=invalid");
        }

        // Which way the first factor came in (0.5.0): the Entra ID sign-in puts it on the two-factor identity.
        var ticket = (await context.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Principal;
        var route = ticket?.FindFirst(ClaimTypes.AuthenticationMethod)?.Value == EntraSignInEndpoints.EntraRoute
            ? EntraSignInEndpoints.EntraRoute
            : "password";

        // One attempt at a time per account, as for the password.
        using var turn = await gate.EnterAsync(user.Id, context.RequestAborted);
        if (turn is null)
        {
            security.Failed(context);
            await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context,
                new { Route = route, Reason = "too many attempts at once", UserAgent = userAgent }));
            return Results.Redirect("/account/two-factor?error=invalid");
        }

        await db.Entry(user).ReloadAsync(context.RequestAborted);
        if (!TwoFactorTicket.IsCurrent(ticket, user))
        {
            // An admin changed the account after the first factor (a new password, a link or an unlink): that factor no longer counts.
            await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
            await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context,
                new { Route = route, Reason = "the account changed after the first factor", UserAgent = userAgent }));
            return Results.Redirect("/account/login?error=twofactorexpired");
        }

        if (!isRecoveryCode && await UsedTotpCodes.ContainsAsync(users, user, code, time.GetUtcNow()))
        {
            await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context,
                new { Route = route, Reason = "the two-factor code was already used", UserAgent = userAgent }));
            return Results.Redirect("/account/two-factor?error=used");
        }

        var wasLockedOut = await users.IsLockedOutAsync(user);
        var result = isRecoveryCode
            ? await signIn.TwoFactorRecoveryCodeSignInAsync(code)
            : await signIn.TwoFactorAuthenticatorSignInAsync(code, isPersistent: false, rememberClient: false);

        if (result.Succeeded)
        {
            if (!isRecoveryCode)
            {
                await UsedTotpCodes.AddAsync(users, user, code, time.GetUtcNow());
            }

            await RecordLoginAsync(users, user, time);
            await security.SucceededAsync(user.Id, context);
            await audit.WriteAsync(UserRecord(AuditActions.LoginSucceeded, user, context,
                new { Route = route, TwoFactor = isRecoveryCode ? "recovery code" : "authenticator app", UserAgent = userAgent }));
            return Results.Redirect(returnUrl);
        }

        security.Failed(context);
        await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context,
            new { Route = route, Reason = result.IsLockedOut ? "locked out" : isRecoveryCode ? "wrong recovery code" : "wrong two-factor code",
                UserAgent = userAgent }));
        if (result.IsLockedOut && !wasLockedOut)
        {
            await audit.WriteAsync(UserRecord(AuditActions.LockedOut, user, context, new { Route = route }));
        }

        return result.IsLockedOut ? Results.Redirect("/account/login?error=lockedout") : Results.Redirect("/account/two-factor?error=invalid");
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users,
        IAuditLog audit, IFleetoDbContextFactory dbFactory, INotificationBus bus, TimeProvider time, ILoggerFactory loggers)
    {
        if (context.User.Identity?.IsAuthenticated == true && await users.GetUserAsync(context.User) is { } user)
        {
            // Every tab of this browser and every copy of its cookie, not only the cookie of this response. Not with the request: a browser that
            // closes right after the click still signs out.
            if (SignInSession.IdOf(context.User) is { } sessionId)
            {
                await SignInSession.EndAsync(dbFactory, user.Id, sessionId, time.GetUtcNow().UtcDateTime, CancellationToken.None);
                await AccessChanges.PublishAsync(bus, loggers.CreateLogger("Fleeto.Web.Account.Logout"), [user.Id], CancellationToken.None);
            }

            await audit.WriteAsync(UserRecord(AuditActions.Logout, user, context));
        }

        await signIn.SignOutAsync();
        return Results.Redirect("/account/login?signedout=1");
    }

    private static async Task<IResult> SetupTwoFactorAsync(HttpContext context, SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users,
        IAuditLog audit, FailedAttemptAudit failures, SignInSecurity security, IDataProtectionProvider protection, SettingsStore settings, TimeProvider time)
    {
        // Only a session with the user's current security stamp may enrol an authenticator: a cookie from before an admin reset
        // two-factor authentication (or set a password) is still accepted by the cookie handler for up to five minutes, and
        // RefreshSignInAsync below would otherwise re-issue it with the new stamp, so it would survive the reset.
        var user = await signIn.ValidateSecurityStampAsync(context.User);
        if (user is null)
        {
            await signIn.SignOutAsync();
            return Results.Redirect("/account/login");
        }

        var form = await context.Request.ReadFormAsync();
        var fromSetup = form["Setup"].ToString() == "1";
        var setupQuery = fromSetup ? "setup=1" : string.Empty;
        if (await users.GetTwoFactorEnabledAsync(user))
        {
            return Results.Redirect("/");
        }

        if (AuthenticatorSetup.NeedsNewSignIn(context, protection, context.User, user))
        {
            return Results.Redirect("/account/setup-2fa");
        }

        // A linked user without an authenticator proves with a code of an admin that it is the person: web cannot check the token of Microsoft.
        if (AuthenticatorSetupCode.IsNeeded(user, await settings.GetAsync<EntraSignInSettings>(SettingKeys.EntraSignIn, context.RequestAborted)) &&
            !await AuthenticatorSetupCode.IsValidAsync(users, user, form["SetupCode"].ToString(), time.GetUtcNow()))
        {
            security.Failed(context, SecuritySignalKind.TwoFactorSetupFailed);
            await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context,
                new { Reason = "wrong or expired setup code during two-factor setup" }));
            return Results.Redirect("/account/setup-2fa?error=setupcode");
        }

        var code = AccountService.NormalizeCode(form["Code"].ToString());
        var valid = code.Length is > 0 and <= 10 &&
                    await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, code);
        if (!valid)
        {
            security.Failed(context, SecuritySignalKind.TwoFactorSetupFailed);
            await failures.WriteForAccountAsync(UserRecord(AuditActions.LoginFailed, user, context, new { Reason = "wrong code during two-factor setup" }));
            return Results.Redirect("/account/setup-2fa?error=invalid" + (fromSetup ? "&" + setupQuery : string.Empty));
        }

        // First, so a setup that stops halfway never leaves a code that works again after a reset.
        await AuthenticatorSetupCode.RemoveAsync(users, user);
        await users.SetTwoFactorEnabledAsync(user, true);
        AuthenticatorSetup.Done(context);
        await UsedTotpCodes.AddAsync(users, user, code, time.GetUtcNow());
        // The recovery codes are generated and shown once by the next page, so they never travel in a URL or cookie.
        await users.SetAuthenticationTokenAsync(user, AccountService.MarkerProvider, AccountService.RecoveryCodesPendingToken, "1");
        await audit.WriteAsync(UserRecord(AuditActions.TwoFactorEnabled, user, context));

        // Enabling two-factor changed the security stamp; re-issue the cookie so this session survives validation.
        await signIn.RefreshSignInAsync(user);
        return Results.Redirect("/account/recovery-codes" + (fromSetup ? "?" + setupQuery : string.Empty));
    }

    private static async Task<IResult> SetupFirstAdminAsync(HttpContext context, SetupService setup, SignInManager<ApplicationUser> signIn,
        ILoggerFactory loggerFactory, SignInSecurity security)
    {
        var form = await context.Request.ReadFormAsync();
        var token = form["Token"].ToString();
        var tokenQuery = "token=" + Uri.EscapeDataString(token.Length > 200 ? string.Empty : token);

        SetupResult result;
        try
        {
            result = await setup.CompleteAsync(token, form["DisplayName"], form["Email"], form["Password"], form["ConfirmPassword"],
                context.RemoteIp(), context.RequestAborted);
        }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger("Fleeto.Web.Account.Setup").LogError(ex, "First-admin setup failed");
            return Results.Redirect("/setup?error=failed&" + tokenQuery);
        }

        if (result.State == SetupTokenState.AdminExists)
        {
            return Results.Redirect("/setup");
        }

        if (result.State != SetupTokenState.Valid)
        {
            // An unknown, expired or used setup link: guessing one is the way to take over a fresh instance (0.7.0).
            security.Failed(context, SecuritySignalKind.SetupTokenInvalid);
            return Results.Redirect("/setup?error=" + result.State.ToString().ToLowerInvariant() + "&" + tokenQuery);
        }

        if (!result.Success)
        {
            return Results.Redirect("/setup?problem=" + result.Problem.ToString().ToLowerInvariant() + "&" + tokenQuery);
        }

        await signIn.SignInAsync(result.User!, isPersistent: false);
        return Results.Redirect("/account/setup-2fa?setup=1");
    }

    private static async Task RecordLoginAsync(UserManager<ApplicationUser> users, ApplicationUser user, TimeProvider time)
    {
        user.LastLoginAt = time.GetUtcNow().UtcDateTime;
        await users.UpdateAsync(user);
    }

    private static AuditRecord UserRecord(string action, ApplicationUser user, HttpContext context, object? details = null) =>
        new(action, "User", user.Id.ToString(), null, AuditActorType.User, user.Id.ToString(),
            string.IsNullOrEmpty(user.DisplayName) ? user.Email ?? string.Empty : user.DisplayName, details, context.RemoteIp());
}

/// <summary>Anonymous operational endpoints: health and the agent download.</summary>
public static class OperationalEndpoints
{
    public static IEndpointRouteBuilder MapOperationalEndpoints(this IEndpointRouteBuilder app)
    {
        // Verifies the database connection: an app that cannot reach PostgreSQL is not healthy, whatever Kestrel says.
        app.MapGet("/health", async (IFleetoDbContextFactory dbFactory) =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await using var db = dbFactory.CreateSystem();
                if (await db.Database.CanConnectAsync(timeout.Token))
                {
                    return Results.Ok(new { status = "healthy" });
                }
            }
            catch (Exception)
            {
                // Anonymous endpoint: no detail beyond healthy or unhealthy.
            }

            return Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        // The agent of one platform, for the install command of a site (Windows and Linux, amd64 and arm64).
        app.MapGet("/agent/download/{platform}", (string platform, IConfiguration configuration, IWebHostEnvironment environment) =>
        {
            if (!InstallCommand.Platforms.Contains(platform, StringComparer.Ordinal))
            {
                return NotAvailable();
            }

            var configured = configuration["Agent:BinariesDirectory"];
            if (string.IsNullOrWhiteSpace(configured))
            {
                return NotAvailable();
            }

            var windows = platform.StartsWith("windows-", StringComparison.Ordinal);
            var fileName = windows ? "fleeto-agent.exe" : "fleeto-agent";
            var directory = Path.GetFullPath(Path.IsPathRooted(configured) ? configured : Path.Combine(environment.ContentRootPath, configured));
            // The image lays binaries out per platform (windows-amd64/); a flat directory works as well for a development build.
            var path = new[] { Path.Combine(directory, platform, fileName), Path.Combine(directory, fileName) }
                .FirstOrDefault(File.Exists);
            if (path is null)
            {
                return NotAvailable();
            }

            var contentType = windows ? "application/vnd.microsoft.portable-executable" : "application/octet-stream";
            return Results.File(path, contentType, fileName, enableRangeProcessing: true);
        }).AllowAnonymous().RequireRateLimiting(AccountEndpoints.DownloadRateLimitPolicy);

        // What an install command checks that agent with: the manifest of the release and its signature by the install key. install.sh places
        // both files; they are public, and web adds nothing to their trust.
        foreach (var name in (string[])["manifest.json", "manifest.json.installsig"])
        {
            app.MapGet("/agent/download/" + name, (IConfiguration configuration, IWebHostEnvironment environment) =>
            {
                var configured = configuration["Release:Directory"];
                var path = string.IsNullOrWhiteSpace(configured)
                    ? null
                    : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configured, name));
                return path is not null && File.Exists(path)
                    ? Results.File(path, name.EndsWith(".json", StringComparison.Ordinal) ? "application/json" : "text/plain")
                    : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
                        detail: "The signed list of programs of this release is not available on this server.");
            }).AllowAnonymous().RequireRateLimiting(AccountEndpoints.ManifestRateLimitPolicy);
        }

        return app;

        static IResult NotAvailable() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
            detail: "The agent binary is not available on this server.");
    }
}

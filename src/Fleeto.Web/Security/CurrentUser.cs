using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Security;

/// <summary>
/// Resolves the <see cref="Caller"/> for the current circuit or request. Roles, lockout and two-factor state are read
/// from the database (cached for a few seconds), so a demoted, locked or deleted user cannot keep acting through an
/// open circuit on the strength of an old cookie.
/// </summary>
public sealed class CurrentUser
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(5);

    private readonly AuthenticationStateProvider _authenticationStateProvider;
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly TimeProvider _time;
    private Caller? _cached;
    private DateTimeOffset _cachedAt;

    public CurrentUser(AuthenticationStateProvider authenticationStateProvider, IFleetoDbContextFactory dbFactory,
        IHttpContextAccessor httpContextAccessor, TimeProvider time)
    {
        _authenticationStateProvider = authenticationStateProvider;
        _dbFactory = dbFactory;
        _httpContextAccessor = httpContextAccessor;
        _time = time;
    }

    /// <summary>
    /// Remote IP address of the browser, captured when the circuit starts (the HTTP context is not available inside a
    /// circuit afterwards).
    /// </summary>
    public string? IpAddress { get; set; }

    /// <summary>Forgets the caller, so the next call reads its rights from the database.</summary>
    public void Refresh() => _cached = null;

    /// <summary>The caller, or an <see cref="AccessDeniedException"/> when nobody usable is signed in.</summary>
    public async Task<Caller> GetAsync(CancellationToken cancellationToken = default)
    {
        var caller = await TryGetAsync(cancellationToken);
        return caller ?? throw new AccessDeniedException();
    }

    /// <summary>
    /// The caller, or null when not signed in, the account no longer exists, has no role, or has not completed
    /// two-factor setup. A lockout only stops new sign-ins: anybody who knows an email address can cause one, so it never ends a session.
    /// </summary>
    public async Task<Caller?> TryGetAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        if (_cached is not null && now - _cachedAt < CacheLifetime)
        {
            return _cached;
        }

        var state = await _authenticationStateProvider.GetAuthenticationStateAsync();
        if (!TwoFactorGate.TryGetUserId(state.User, out var userId))
        {
            return null;
        }

        var sessionId = SignInSession.IdOf(state.User);
        await using var db = _dbFactory.CreateSystem();
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.Id, u.DisplayName, u.Email, u.TwoFactorEnabled, u.EntraObjectId, u.SecurityStamp,
                SignedOut = sessionId != null && db.EndedSignInSessions.Any(s => s.SessionId == sessionId)
            })
            .FirstOrDefaultAsync(cancellationToken);
        // Two factors by the same rule as TwoFactorGate: a user that signed in through Entra ID with a second factor from
        // Microsoft has no local authenticator, and must not be turned away by every page after the gate let it in.
        // The security stamp is compared on the same row: a session from before a reset of two-factor authentication, a password
        // set by an admin or unlinking from Entra ID is refused at once, not after the five minutes of the cookie validation. So is a
        // session that was signed out in another tab.
        if (user is null || user.SignedOut || !TwoFactorGate.HasCurrentStamp(state.User, user.SecurityStamp) ||
            !TwoFactorGate.HasSecondFactor(user.TwoFactorEnabled, user.EntraObjectId, TwoFactorGate.HasMicrosoftSecondFactor(state.User)))
        {
            _cached = null;
            return null;
        }

        var (roles, granted) = await UserPermissions.LoadAsync(db, user.Id, cancellationToken);
        if (roles.Count == 0)
        {
            _cached = null;
            return null;
        }

        IpAddress ??= _httpContextAccessor.HttpContext?.RemoteIp();

        // An admin sees everything; anyone else what its groups give (0.6.0), resolved again with every refresh of the cache, so a
        // new client, site or endpoint and a change to a group count within seconds.
        IClientScope scope = roles.Contains(FleetoRoles.Admin)
            ? SystemClientScope.Instance
            : await UserAccessResolver.ResolveAsync(db, user.Id, cancellationToken);
        _cached = new Caller(user.Id, string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email ?? string.Empty : user.DisplayName,
            user.Email ?? string.Empty, roles, scope, IpAddress, Granted: granted, SecurityStamp: user.SecurityStamp,
            SignInSessionId: sessionId);
        _cachedAt = now;
        return _cached;
    }
}

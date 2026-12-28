using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Handlers;
using Microsoft.EntityFrameworkCore;
using RemoteSessionKind = Fleeto.Core.Entities.RemoteSessionKind;

namespace Fleeto.Signer.Tests;

/// <summary>
/// Guarantees the signer's remote session rules (0.3.0): a token is signed for exactly one participant, endpoint and instance, carries the
/// browser key and the policy's idle timeout, and is valid for 60 seconds; a read-only, locked-out, unknown or two-factor-less user, an
/// agent-only endpoint, an expired license, an old request, a request for another client and an invalid browser key are refused and recorded
/// on the participant; a participant that web gave up on is never signed.
/// </summary>
[Collection(SignerCollection.Name)]
public sealed class RemoteSessionTokenTests
{
    private readonly SignerFixture _fixture;

    public RemoteSessionTokenTests(SignerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(Endpoint Endpoint, Guid TechnicianId)> ScopeAsync(EndpointTier tier = EndpointTier.Managed, int idleMinutes = 45,
        EndpointClass endpointClass = EndpointClass.Server, Action<Policy>? configure = null, string agentVersion = RemoteSessionRules.MinimumAgentVersion)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, tier, "SRV-REMOTE", endpointClass);
        var technician = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, displayName: "Tess Tech");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.AgentVersion, agentVersion));
        var policy = new Policy
        {
            Id = Guid.NewGuid(), ClientId = client.Id, Name = "Remote " + Guid.NewGuid().ToString("N")[..6], RemoteIdleTimeoutMinutes = idleMinutes,
            CreatedAt = _fixture.Now, UpdatedAt = _fixture.Now
        };
        configure?.Invoke(policy);
        db.Policies.Add(policy);
        db.SitePolicies.Add(new SitePolicy { SiteId = site.Id, ClientId = client.Id, PolicyId = policy.Id, CreatedAt = _fixture.Now });
        await db.SaveChangesAsync();
        return (endpoint, technician.Id);
    }

    private async Task<RemoteSessionParticipant> CreateParticipantAsync(Endpoint endpoint, Guid userId, byte[]? browserKey = null, DateTime? createdAt = null,
        RemoteParticipantState state = RemoteParticipantState.Requested, RemoteSessionKind kind = RemoteSessionKind.RemoteBackground,
        AgentComponent component = AgentComponent.Watchdog, int? windowsSessionId = null)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var session = new RemoteSession
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Kind = kind,
            Component = component, WindowsSessionId = windowsSessionId, StartedByUserId = userId, StartedByName = "Tess Tech", CreatedAt = createdAt ?? _fixture.Now
        };
        var participant = new RemoteSessionParticipant
        {
            Id = Guid.NewGuid(), SessionId = session.Id, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, UserId = userId, UserName = "Tess Tech",
            BrowserPublicKey = browserKey ?? RandomNumberGenerator.GetBytes(32), State = state, CreatedAt = createdAt ?? _fixture.Now
        };
        db.RemoteSessions.Add(session);
        db.RemoteSessionParticipants.Add(participant);
        await db.SaveChangesAsync();
        return participant;
    }

    private async Task<(SigningRequest Request, RemoteSessionParticipant Participant)> SignAsync(RemoteSessionParticipant participant, Guid? clientId = null,
        byte[]? payload = null)
    {
        // The request carries what web asked for, as RemoteSessionService writes it.
        if (payload is null)
        {
            await using var rows = _fixture.Database.DbFactory.CreateSystem();
            var session = await rows.RemoteSessions.AsNoTracking().SingleAsync(s => s.Id == participant.SessionId);
            payload = RemoteSessionBinding.Of(session, participant).ToPayload();
        }

        var request = await _fixture.ProcessAsync(SigningRequestKind.RemoteSessionToken, clientId ?? participant.ClientId, participant.Id, payload,
            "web:198.51.100.40");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return (request, await db.RemoteSessionParticipants.AsNoTracking().SingleAsync(p => p.Id == participant.Id));
    }

    [Fact]
    public async Task A_token_is_signed_for_one_participant_endpoint_and_browser_key()
    {
        var (endpoint, technicianId) = await ScopeAsync(idleMinutes: 45);
        var participant = await CreateParticipantAsync(endpoint, technicianId);

        var (request, signed) = await SignAsync(participant);

        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.Equal(RemoteParticipantState.Signed, signed.State);
        Assert.True(Ed25519.Verify(_fixture.KeyRing.SigningPublicKey, SignatureContexts.RemoteSession, signed.TokenPayload, signed.TokenSignature!));
        Assert.Equal(_fixture.KeyRing.SigningKeyId, signed.SigningKeyId);
        var token = RemoteSessionToken.Parser.ParseFrom(signed.TokenPayload);
        Assert.Equal(participant.Id.ToString("D"), token.ParticipantId);
        Assert.Equal(participant.SessionId.ToString("D"), token.SessionId);
        Assert.Equal(endpoint.Id.ToString("D"), token.EndpointId);
        Assert.Equal(_fixture.KeyRing.InstanceId.ToString("D"), token.InstanceId);
        Assert.Equal(Component.Watchdog, token.Component);
        Assert.Equal(Protocol.Agent.V1.RemoteSessionKind.RemoteBackground, token.Kind);
        Assert.Equal(participant.BrowserPublicKey, token.BrowserPublicKey.ToByteArray());
        Assert.Equal(45u * 60, token.IdleTimeoutSeconds);
        Assert.Equal((ulong)RemoteSessionRules.DefaultMaxFileBytes, token.MaxFileBytes);
        Assert.Equal(_fixture.Now + RemoteSessionRules.TokenValidity, token.ValidUntil.ToDateTime(), TimeSpan.FromSeconds(1));
        Assert.Equal(signed.ValidUntil!.Value, token.ValidUntil.ToDateTime(), TimeSpan.FromSeconds(1));

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.RemoteSessionSigned && a.TargetId == participant.SessionId.ToString()));
    }

    [Fact]
    public async Task Refused_for_an_agent_only_endpoint_and_after_the_license_grace_period()
    {
        var (agentOnly, technicianId) = await ScopeAsync(EndpointTier.AgentOnly);
        var (request, refused) = await SignAsync(await CreateParticipantAsync(agentOnly, technicianId));
        Assert.Equal(SigningRequestState.Refused, request.State);
        Assert.Equal(RemoteParticipantState.Refused, refused.State);
        Assert.Equal(RemoteSessionTokenHandler.NotManagedReason, refused.EndReason);
        Assert.Null(refused.TokenSignature);

        var (managed, managedTechnician) = await ScopeAsync();
        await _fixture.Database.LoadTestLicenseAsync(1000, _fixture.Now.AddDays(-30));
        try
        {
            var (_, expired) = await SignAsync(await CreateParticipantAsync(managed, managedTechnician));
            Assert.Equal(RemoteSessionTokenHandler.NotManagedReason, expired.EndReason);
        }
        finally
        {
            await _fixture.Database.LoadTestLicenseAsync(1000);
        }
    }

    [Fact]
    public async Task Refused_for_a_read_only_unknown_or_two_factor_less_user_but_not_for_a_locked_out_one()
    {
        var (endpoint, _) = await ScopeAsync();
        var readOnly = await _fixture.Database.CreateUserAsync(FleetoRoles.ReadOnly);
        var locked = await _fixture.Database.CreateUserAsync(FleetoRoles.Admin, lockoutEnd: _fixture.Database.Time.GetUtcNow().AddDays(1));
        var withoutTwoFactor = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, twoFactor: false);

        foreach (var userId in new[] { readOnly.Id, withoutTwoFactor.Id, Guid.NewGuid() })
        {
            var (_, refused) = await SignAsync(await CreateParticipantAsync(endpoint, userId));
            Assert.Equal(RemoteParticipantState.Refused, refused.State);
            Assert.Equal(RemoteSessionTokenHandler.UserReason, refused.EndReason);
        }

        // A lockout, which anybody who knows the email address can cause, only stops new sign-ins.
        var (_, signed) = await SignAsync(await CreateParticipantAsync(endpoint, locked.Id));
        Assert.Equal(RemoteParticipantState.Signed, signed.State);
    }

    [Fact]
    public async Task A_user_linked_to_Entra_ID_counts_as_having_two_factors()
    {
        // A user that signs in with Microsoft has no local authenticator: its second factor comes from Microsoft, and web lets
        // such a session in only with one (0.5.0). Found on v0.5.0-alpha.5, where such an admin could open no page at all.
        var (endpoint, _) = await ScopeAsync();
        var linked = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, twoFactor: false);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Users.Where(u => u.Id == linked.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraObjectId, Guid.NewGuid()));
        }

        var (request, signed) = await SignAsync(await CreateParticipantAsync(endpoint, linked.Id));

        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.Equal(RemoteParticipantState.Signed, signed.State);
    }

    [Fact]
    public async Task Refused_for_an_old_request_an_invalid_browser_key_or_another_client()
    {
        var (endpoint, technicianId) = await ScopeAsync();

        var (_, old) = await SignAsync(await CreateParticipantAsync(endpoint, technicianId, createdAt: _fixture.Now.AddMinutes(-2)));
        Assert.Equal(RemoteSessionTokenHandler.TooOldReason, old.EndReason);

        var (_, zeroKey) = await SignAsync(await CreateParticipantAsync(endpoint, technicianId, browserKey: new byte[32]));
        Assert.Equal(RemoteSessionTokenHandler.BrowserKeyReason, zeroKey.EndReason);

        // A request that names another client never touches the participant.
        var other = await _fixture.Database.CreateClientAsync();
        var participant = await CreateParticipantAsync(endpoint, technicianId);
        var (request, untouched) = await SignAsync(participant, other.Id);
        Assert.Equal(SigningRequestState.Refused, request.State);
        Assert.Equal(RemoteSessionTokenHandler.MissingReason, request.RefusalReason);
        Assert.Equal(RemoteParticipantState.Requested, untouched.State);
        Assert.Null(untouched.TokenSignature);
    }

    [Fact]
    public async Task A_participant_web_gave_up_on_is_not_signed()
    {
        var (endpoint, technicianId) = await ScopeAsync();
        var (request, failed) = await SignAsync(await CreateParticipantAsync(endpoint, technicianId, state: RemoteParticipantState.Failed));

        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.Equal(RemoteParticipantState.Failed, failed.State);
        Assert.Null(failed.TokenSignature);
    }

    [Fact]
    public async Task A_remote_control_token_is_for_the_agent_and_names_the_windows_session()
    {
        var (endpoint, technicianId) = await ScopeAsync();
        var participant = await CreateParticipantAsync(endpoint, technicianId, kind: RemoteSessionKind.RemoteControl, component: AgentComponent.Agent,
            windowsSessionId: 3);

        var (request, signed) = await SignAsync(participant);

        Assert.Equal(SigningRequestState.Completed, request.State);
        var token = RemoteSessionToken.Parser.ParseFrom(signed.TokenPayload);
        Assert.Equal(Component.Agent, token.Component);
        Assert.Equal(Protocol.Agent.V1.RemoteSessionKind.RemoteControl, token.Kind);
        Assert.Equal(3u, token.WindowsSessionId);
    }

    [Fact]
    public async Task A_token_is_not_signed_when_the_rows_differ_from_what_web_asked_for()
    {
        var (endpoint, technicianId) = await ScopeAsync();
        var participant = await CreateParticipantAsync(endpoint, technicianId);
        await using var rows = _fixture.Database.DbFactory.CreateSystem();
        var session = await rows.RemoteSessions.AsNoTracking().SingleAsync(s => s.Id == participant.SessionId);
        // Another browser key than the one in the rows: as if a container had put its own key there after web asked.
        var forged = RemoteSessionBinding.Of(session, participant) with { BrowserPublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()) };

        var (request, refused) = await SignAsync(participant, payload: forged.ToPayload());
        Assert.Equal(SigningRequestState.Refused, request.State);
        Assert.Equal(RemoteSessionTokenHandler.BindingReason, refused.EndReason);
        Assert.Null(refused.TokenSignature);

        var (_, empty) = await SignAsync(await CreateParticipantAsync(endpoint, technicianId), payload: []);
        Assert.Equal(RemoteSessionTokenHandler.BindingReason, empty.EndReason);
    }

    [Fact]
    public async Task Remote_control_is_refused_for_the_watchdog_and_on_platforms_without_it()
    {
        var (endpoint, technicianId) = await ScopeAsync();
        var (_, wrongService) = await SignAsync(await CreateParticipantAsync(endpoint, technicianId, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Watchdog, windowsSessionId: 0));
        Assert.Equal(RemoteSessionTokenHandler.KindReason, wrongService.EndReason);

        var (mac, macTechnician) = await ScopeAsync(agentVersion: RemoteSessionRules.MinimumLinuxAgentVersion);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == mac.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "macos"));
        }

        var (_, unsupported) = await SignAsync(await CreateParticipantAsync(mac, macTechnician, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        Assert.Equal(RemoteSessionTokenHandler.PlatformReason, unsupported.EndReason);
        Assert.Null(unsupported.TokenSignature);
    }

    [Fact]
    public async Task Remote_control_on_linux_needs_the_step_6_agent_and_shows_the_screen_only()
    {
        async Task<(Endpoint Endpoint, Guid TechnicianId)> LinuxAsync(string agentVersion)
        {
            var scope = await ScopeAsync(agentVersion: agentVersion);
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            await db.Endpoints.Where(e => e.Id == scope.Endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "linux"));
            return scope;
        }

        // An agent that serves remote control on Windows but not yet on Linux.
        var (old, oldTechnician) = await LinuxAsync(RemoteSessionRules.MinimumAgentVersion);
        var (_, tooOld) = await SignAsync(await CreateParticipantAsync(old, oldTechnician, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        Assert.Equal(RemoteSessionTokenHandler.AgentVersionReason, tooOld.EndReason);

        var (linux, technician) = await LinuxAsync(RemoteSessionRules.MinimumLinuxAgentVersion);
        var (_, otherSession) = await SignAsync(await CreateParticipantAsync(linux, technician, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 3));
        Assert.Equal(RemoteSessionTokenHandler.LinuxSessionReason, otherSession.EndReason);
        Assert.Null(otherSession.TokenSignature);

        var (request, screen) = await SignAsync(await CreateParticipantAsync(linux, technician, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.Equal(RemoteParticipantState.Signed, screen.State);
        Assert.NotNull(screen.TokenSignature);
    }

    [Fact]
    public async Task A_remote_control_token_carries_consent_and_banner_on_a_workstation_only()
    {
        void Strict(Policy p)
        {
            p.RemoteConsentRequired = true;
            p.RemoteConsentTimeoutSeconds = 45;
            p.RemoteBannerVisible = true;
            p.RemoteClipboardEnabled = true;
        }

        var (workstation, technicianId) = await ScopeAsync(endpointClass: EndpointClass.Workstation, configure: Strict);
        var (_, signed) = await SignAsync(await CreateParticipantAsync(workstation, technicianId, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        var token = RemoteSessionToken.Parser.ParseFrom(signed.TokenPayload);
        Assert.True(token.ConsentRequired);
        Assert.Equal(45u, token.ConsentTimeoutSeconds);
        Assert.True(token.BannerVisible);
        Assert.True(token.ClipboardEnabled);

        // A server never asks and shows no banner, whatever the policy says; the clipboard switch applies to every endpoint.
        var (server, serverTechnician) = await ScopeAsync(endpointClass: EndpointClass.Server, configure: Strict);
        var (_, serverSigned) = await SignAsync(await CreateParticipantAsync(server, serverTechnician, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        var serverToken = RemoteSessionToken.Parser.ParseFrom(serverSigned.TokenPayload);
        Assert.False(serverToken.ConsentRequired);
        Assert.False(serverToken.BannerVisible);
        Assert.True(serverToken.ClipboardEnabled);

        var (noClipboard, noClipboardTechnician) = await ScopeAsync(endpointClass: EndpointClass.Workstation, configure: p => p.RemoteClipboardEnabled = false);
        var (_, noClipboardSigned) = await SignAsync(await CreateParticipantAsync(noClipboard, noClipboardTechnician, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        var noClipboardToken = RemoteSessionToken.Parser.ParseFrom(noClipboardSigned.TokenPayload);
        Assert.False(noClipboardToken.ClipboardEnabled);
        Assert.False(noClipboardToken.ConsentRequired);
        Assert.True(noClipboardToken.BannerVisible);
    }

    [Fact]
    public async Task The_texts_of_the_consent_prompt_travel_only_when_the_prompt_is_shown_and_never_beyond_their_limits()
    {
        void Dutch(Policy p)
        {
            p.RemoteConsentRequired = true;
            p.RemoteConsentTitle = "Verzoek tot overname";
            p.RemoteConsentMessage = "wil uw computer bekijken en bedienen.\nStaat u dit toe?";
            p.RemoteConsentAllowLabel = "Toestaan";
            p.RemoteConsentDenyLabel = "Weigeren";
        }

        var (workstation, technicianId) = await ScopeAsync(endpointClass: EndpointClass.Workstation, configure: Dutch);
        var (_, signed) = await SignAsync(await CreateParticipantAsync(workstation, technicianId, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        var token = RemoteSessionToken.Parser.ParseFrom(signed.TokenPayload);
        Assert.Equal("Verzoek tot overname", token.ConsentTitle);
        Assert.Equal("wil uw computer bekijken en bedienen.\nStaat u dit toe?", token.ConsentMessage);
        Assert.Equal("Toestaan", token.ConsentAllowLabel);
        Assert.Equal("Weigeren", token.ConsentDenyLabel);

        // A server never asks, so it gets no texts either.
        var (server, serverTechnician) = await ScopeAsync(endpointClass: EndpointClass.Server, configure: Dutch);
        var (_, serverSigned) = await SignAsync(await CreateParticipantAsync(server, serverTechnician, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        var serverToken = RemoteSessionToken.Parser.ParseFrom(serverSigned.TokenPayload);
        Assert.Equal(string.Empty, serverToken.ConsentTitle);
        Assert.Equal(string.Empty, serverToken.ConsentMessage);
    }

    [Fact]
    public async Task Remote_control_is_refused_for_an_agent_that_would_ignore_consent_and_banner()
    {
        var (endpoint, technicianId) = await ScopeAsync(endpointClass: EndpointClass.Workstation, agentVersion: "0.3.0-alpha.6");
        var (request, refused) = await SignAsync(await CreateParticipantAsync(endpoint, technicianId, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));

        Assert.Equal(SigningRequestState.Refused, request.State);
        Assert.Equal(RemoteSessionTokenHandler.AgentVersionReason, refused.EndReason);
        Assert.Null(refused.TokenSignature);
    }

    [Fact]
    public async Task Refused_when_the_groups_of_the_user_do_not_give_the_endpoint_or_web_revoked_the_participant()
    {
        var (endpoint, technicianId) = await ScopeAsync();
        var outsider = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, allClients: false);

        var (_, refused) = await SignAsync(await CreateParticipantAsync(endpoint, outsider.Id));
        Assert.Equal(RemoteParticipantState.Refused, refused.State);
        Assert.Equal(RemoteSessionTokenHandler.AccessReason, refused.EndReason);

        await _fixture.Database.CreateGroupAsync(outsider.Id, endpointId: endpoint.Id);
        var (_, signed) = await SignAsync(await CreateParticipantAsync(endpoint, outsider.Id));
        Assert.Equal(RemoteParticipantState.Signed, signed.State);

        // A participant web marked as revoked (the user left a group meanwhile) is never signed.
        var revoked = await CreateParticipantAsync(endpoint, technicianId);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.RemoteSessionParticipants.Where(p => p.Id == revoked.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.RevokedAt, _fixture.Now));
        }

        var (_, refusedRevoked) = await SignAsync(revoked);
        Assert.Equal(RemoteSessionTokenHandler.AccessReason, refusedRevoked.EndReason);
    }

    [Fact]
    public async Task A_custom_role_gets_a_token_only_for_the_kind_of_session_it_may_open()
    {
        // Remote control and remote background are separate permissions (0.6.0), checked again by the signer.
        var (endpoint, _) = await ScopeAsync();
        var controlOnly = await _fixture.Database.CreateUserAsync(await _fixture.Database.CreateRoleAsync(
            Core.Domain.Permissions.ClientsView, Core.Domain.Permissions.RemoteControl));

        var (_, background) = await SignAsync(await CreateParticipantAsync(endpoint, controlOnly.Id));
        Assert.Equal(RemoteParticipantState.Refused, background.State);
        Assert.Equal(RemoteSessionTokenHandler.UserReason, background.EndReason);

        var (_, control) = await SignAsync(await CreateParticipantAsync(endpoint, controlOnly.Id, kind: RemoteSessionKind.RemoteControl,
            component: AgentComponent.Agent, windowsSessionId: 0));
        Assert.Equal(RemoteParticipantState.Signed, control.State);
    }

    [Fact]
    public async Task The_proxmox_web_interface_is_signed_for_the_agent_of_a_proxmox_host_only()
    {
        var (proxmox, technicianId) = await ScopeAsync(agentVersion: RemoteSessionRules.MinimumProxmoxAgentVersion);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == proxmox.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, "Proxmox VE 8.4.1 (Debian GNU/Linux 12)"));
        }

        // Without a valid certificate there is no key to name.
        var (_, noKey) = await SignAsync(await CreateParticipantAsync(proxmox, technicianId, kind: RemoteSessionKind.ProxmoxWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.CertificateReason, noKey.EndReason);
        await AddCertificateAsync(proxmox, 'a');
        await AddCertificateAsync(proxmox, 'b', issuedDaysAgo: 80);
        await AddCertificateAsync(proxmox, 'c', revoked: true);
        await AddCertificateAsync(proxmox, 'd', issuedDaysAgo: 91);
        await AddCertificateAsync(proxmox, 'e', component: AgentComponent.Watchdog);

        var (request, signed) = await SignAsync(await CreateParticipantAsync(proxmox, technicianId, kind: RemoteSessionKind.ProxmoxWeb,
            component: AgentComponent.Agent));
        Assert.Equal(SigningRequestState.Completed, request.State);
        var token = RemoteSessionToken.Parser.ParseFrom(signed.TokenPayload);
        // The keys of the valid certificates of the agent, and the name and user Fleeto Connect shows.
        Assert.Equal([new string('a', 64), new string('b', 64)], token.CertificateKeyFingerprints.Select(f => Convert.ToHexStringLower(f.Span)));
        Assert.Equal(("SRV-REMOTE", "Tess Tech", technicianId.ToString("D")), (token.EndpointHostname, token.TechnicianName, token.TechnicianId));
        Assert.Equal((Protocol.Agent.V1.RemoteSessionKind.ProxmoxWeb, Component.Agent), (token.Kind, token.Component));

        // Served by the agent only.
        var (_, watchdog) = await SignAsync(await CreateParticipantAsync(proxmox, technicianId, kind: RemoteSessionKind.ProxmoxWeb,
            component: AgentComponent.Watchdog));
        Assert.Equal(RemoteSessionTokenHandler.KindReason, watchdog.EndReason);

        // Not a Proxmox VE host.
        var (debian, debianTechnician) = await ScopeAsync(agentVersion: RemoteSessionRules.MinimumProxmoxAgentVersion);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == debian.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, "Debian GNU/Linux 12"));
        }

        var (_, notProxmox) = await SignAsync(await CreateParticipantAsync(debian, debianTechnician, kind: RemoteSessionKind.ProxmoxWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.ProxmoxReason, notProxmox.EndReason);

        // An agent that does not serve it yet.
        var (old, oldTechnician) = await ScopeAsync(agentVersion: "0.8.0-alpha.5");
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == old.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, "Proxmox VE 8.4.1 (Debian GNU/Linux 12)"));
        }

        var (_, oldAgent) = await SignAsync(await CreateParticipantAsync(old, oldTechnician, kind: RemoteSessionKind.ProxmoxWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.ProxmoxAgentReason, oldAgent.EndReason);

        // A role with remote background but without the Proxmox web interface.
        var role = await _fixture.Database.CreateRoleAsync(Permissions.ClientsView, Permissions.RemoteBackground);
        var background = await _fixture.Database.CreateUserAsync(role);
        var (_, noPermission) = await SignAsync(await CreateParticipantAsync(proxmox, background.Id, kind: RemoteSessionKind.ProxmoxWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.UserReason, noPermission.EndReason);
    }

    private async Task<(Endpoint Endpoint, Guid TechnicianId)> NasAsync(string osName, string agentVersion)
    {
        var (endpoint, technicianId) = await ScopeAsync(agentVersion: agentVersion);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, osName));
        await AddCertificateAsync(endpoint, 'a');
        return (endpoint, technicianId);
    }

    private async Task AddCertificateAsync(Endpoint endpoint, char key, AgentComponent component = AgentComponent.Agent, int issuedDaysAgo = 0, bool revoked = false)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        db.AgentCertificates.Add(new AgentCertificate
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Fingerprint = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            PublicKeyFingerprint = new string(key, 64), SerialNumber = "1", Role = component, IssuedAt = _fixture.Now.AddDays(-issuedDaysAgo),
            ExpiresAt = _fixture.Now.AddDays(90 - issuedDaysAgo), RevokedAt = revoked ? _fixture.Now : null
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_synology_web_interface_is_signed_for_the_agent_of_a_synology_nas_only()
    {
        var (nas, technicianId) = await NasAsync("Synology DSM 7.1.1-42962 Update 8", RemoteSessionRules.MinimumSynologyAgentVersion);
        var (request, signed) = await SignAsync(await CreateParticipantAsync(nas, technicianId, kind: RemoteSessionKind.SynologyWeb,
            component: AgentComponent.Agent));
        Assert.Equal(SigningRequestState.Completed, request.State);
        var token = RemoteSessionToken.Parser.ParseFrom(signed.TokenPayload);
        Assert.Equal((Protocol.Agent.V1.RemoteSessionKind.SynologyWeb, Component.Agent), (token.Kind, token.Component));

        // Served by the agent only.
        var (_, watchdog) = await SignAsync(await CreateParticipantAsync(nas, technicianId, kind: RemoteSessionKind.SynologyWeb,
            component: AgentComponent.Watchdog));
        Assert.Equal(RemoteSessionTokenHandler.KindReason, watchdog.EndReason);

        // Not a Synology NAS, here a Proxmox VE host: each web interface only where it belongs.
        var (proxmox, proxmoxTechnician) = await NasAsync("Proxmox VE 8.4.1 (Debian GNU/Linux 12)", RemoteSessionRules.MinimumSynologyAgentVersion);
        var (_, notSynology) = await SignAsync(await CreateParticipantAsync(proxmox, proxmoxTechnician, kind: RemoteSessionKind.SynologyWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.SynologyReason, notSynology.EndReason);
        var (_, proxmoxOnNas) = await SignAsync(await CreateParticipantAsync(nas, technicianId, kind: RemoteSessionKind.ProxmoxWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.ProxmoxReason, proxmoxOnNas.EndReason);

        // An agent that does not serve it yet.
        var (old, oldTechnician) = await NasAsync("Synology DSM 7.1.1-42962 Update 8", "0.8.0-alpha.8");
        var (_, oldAgent) = await SignAsync(await CreateParticipantAsync(old, oldTechnician, kind: RemoteSessionKind.SynologyWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.SynologyAgentReason, oldAgent.EndReason);

        // A role with the Proxmox web interface but without the Synology one.
        var role = await _fixture.Database.CreateRoleAsync(Permissions.ClientsView, Permissions.RemoteProxmox);
        var proxmoxOnly = await _fixture.Database.CreateUserAsync(role);
        var (_, noPermission) = await SignAsync(await CreateParticipantAsync(nas, proxmoxOnly.Id, kind: RemoteSessionKind.SynologyWeb,
            component: AgentComponent.Agent));
        Assert.Equal(RemoteSessionTokenHandler.UserReason, noPermission.EndReason);
    }
}

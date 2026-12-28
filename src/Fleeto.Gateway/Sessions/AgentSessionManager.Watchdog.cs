using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Gateway.Data;
using Fleeto.Gateway.Signing;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol.Agent.V1;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Npgsql;

namespace Fleeto.Gateway.Sessions;

/// <summary>Watchdog sessions, service and update reports, watchdog certificates and update offers (0.2.1).</summary>
public sealed partial class AgentSessionManager
{
    /// <summary>
    /// Accepts a watchdog session: resolves a duplicate identity like an agent session, marks the watchdog online and offers the current
    /// release. A watchdog never gets configurations, jobs, check run or inventory requests.
    /// </summary>
    private async Task<bool> OpenWatchdogAsync(AgentSession session, Hello hello, CancellationToken cancellationToken)
    {
        if (hello.Component != Component.Watchdog)
        {
            session.Close(DisconnectCode.ProtocolError, "A watchdog certificate may only open a watchdog session.");
            return false;
        }

        var endpointId = session.EndpointId;
        var probeTimeout = TimeSpan.FromSeconds(_options.DuplicateProbeSeconds);
        while (true)
        {
            _watchdogs.TryGetValue(endpointId, out var existing);
            if (existing is not null)
            {
                if (await existing.ProbeAsync(probeTimeout, cancellationToken))
                {
                    await RefuseDuplicateAsync(session, existing, cancellationToken);
                    return false;
                }

                existing.Abort("Replaced by a new watchdog connection with the same identity.");
            }

            var stripe = Stripe(endpointId);
            await stripe.WaitAsync(cancellationToken);
            try
            {
                var registered = existing is null
                    ? _watchdogs.TryAdd(endpointId, session)
                    : _watchdogs.TryUpdate(endpointId, session, existing) || _watchdogs.TryAdd(endpointId, session);
                if (!registered)
                {
                    continue;
                }

                var now = _time.GetUtcNow().UtcDateTime;
                WatchdogSessionStart? start;
                try
                {
                    start = await _store.OpenWatchdogSessionAsync(endpointId, hello.AgentVersion, now, cancellationToken);
                }
                catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
                {
                    _watchdogs.TryRemove(KeyValuePair.Create(endpointId, session));
                    _logger.LogWarning(ex, "Endpoint {EndpointId}: could not open the watchdog session because the database is unavailable", endpointId);
                    session.Close(DisconnectCode.ServerShutdown, "The gateway cannot reach its database. Reconnect later.");
                    return false;
                }

                if (start is null)
                {
                    _watchdogs.TryRemove(KeyValuePair.Create(endpointId, session));
                    session.Close(DisconnectCode.Revoked, RevokedReason);
                    return false;
                }

                _pendingOffline.TryRemove((endpointId, AgentComponent.Watchdog), out _);
                session.ClientId = start.ClientId;
                session.Tier = start.Tier;
                session.Ring = start.Ring;
                session.MarkReceived(now);
                _metrics.ConnectionAccepted();
                session.Send(new ServerMessage
                {
                    HelloAck = new HelloAck
                    {
                        EndpointId = endpointId.ToString("D"),
                        ServerTime = Timestamp.FromDateTime(now),
                        HeartbeatIntervalSeconds = (uint)_options.HeartbeatIntervalSeconds
                    }
                });
                SendOffer(session, force: true);
                _logger.LogDebug("Endpoint {EndpointId}: watchdog {Version} connected from {RemoteAddress}", endpointId, hello.AgentVersion, session.RemoteAddress);
                break;
            }
            finally
            {
                stripe.Release();
            }
        }

        await PublishAsync(NotificationChannels.EndpointStatus, endpointId);
        try
        {
            // A recovery of the agent (0.9.0) waits for the watchdog like other jobs wait for the agent.
            await DeliverJobsAsync([endpointId], cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            // The periodic catch-up delivers it later.
            _logger.LogWarning(ex, "Endpoint {EndpointId}: could not read pending jobs for the watchdog", endpointId);
        }

        return true;
    }

    private async Task CloseWatchdogAsync(AgentSession session)
    {
        var endpointId = session.EndpointId;
        var stripe = Stripe(endpointId);
        await stripe.WaitAsync();
        var removed = false;
        try
        {
            if (!_watchdogs.TryRemove(KeyValuePair.Create(endpointId, session)))
            {
                return;
            }

            removed = true;
            try
            {
                await _store.MarkWatchdogOfflineAsync(endpointId, session.LastSeen, _time.GetUtcNow().UtcDateTime, CancellationToken.None);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                _pendingOffline[(endpointId, AgentComponent.Watchdog)] = new PendingOffline(session.LastSeen, string.Empty);
                _logger.LogWarning(ex, "Endpoint {EndpointId}: could not record that the watchdog disconnected; trying again with the next pass", endpointId);
            }
        }
        finally
        {
            stripe.Release();
        }

        if (removed)
        {
            _logger.LogDebug("Endpoint {EndpointId}: watchdog disconnected: {Reason}", endpointId, session.CloseReason);
            await PublishAsync(NotificationChannels.EndpointStatus, endpointId);
        }
    }

    /// <summary>
    /// A watchdog session handles heartbeats (with the state of the agent service), Pong, its own certificate renewal, update reports and
    /// the messages of a recovery of the agent (0.9.0), stored only for a job of that type. Everything else is ignored: a watchdog
    /// certificate can never deliver check results, inventory or the output of any other job.
    /// </summary>
    private async Task HandleWatchdogAsync(AgentSession session, AgentMessage message, CancellationToken cancellationToken)
    {
        switch (message.BodyCase)
        {
            case AgentMessage.BodyOneofCase.Heartbeat:
                await SavePeerStatusAsync(session, message.Heartbeat, cancellationToken);
                break;
            case AgentMessage.BodyOneofCase.Pong:
                session.OnPong(message.Pong.Nonce);
                break;
            case AgentMessage.BodyOneofCase.RenewCertificate:
                StartRenewal(session, message.RenewCertificate);
                break;
            case AgentMessage.BodyOneofCase.UpdateStatus:
                await SaveUpdateStatusAsync(session, message.UpdateStatus, cancellationToken);
                break;
            case AgentMessage.BodyOneofCase.RemoteSessionRefused:
                RaiseRemoteSessionRefused(session, message.RemoteSessionRefused);
                break;
            case AgentMessage.BodyOneofCase.RemoteSessionAction:
                await RecordRemoteActionAsync(session, message.RemoteSessionAction, cancellationToken);
                break;
            case AgentMessage.BodyOneofCase.JobStarted:
                await JobStartedAsync(session, message.JobStarted, cancellationToken);
                break;
            case AgentMessage.BodyOneofCase.JobOutput:
                await JobOutputAsync(session, message.JobOutput, cancellationToken);
                break;
            case AgentMessage.BodyOneofCase.JobCompletion:
                await JobCompletionAsync(session, message.JobCompletion, cancellationToken);
                break;
            case AgentMessage.BodyOneofCase.Hello:
                session.Close(DisconnectCode.ProtocolError, "Hello may only be sent once per connection.");
                break;
            default:
                _logger.LogWarning("Endpoint {EndpointId}: the watchdog sent a {Message} message, which only the agent may send; ignored",
                    session.EndpointId, message.BodyCase);
                break;
        }
    }

    /// <summary>A service refused a remote session offer (0.3.0); the relay tells the waiting browser why.</summary>
    public event Action<AgentSession, RemoteSessionRefused>? RemoteSessionRefused;

    private void RaiseRemoteSessionRefused(AgentSession session, RemoteSessionRefused refused)
    {
        try
        {
            RemoteSessionRefused?.Invoke(session, refused);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Endpoint {EndpointId}: handling a refused remote session failed", session.EndpointId);
        }
    }

    /// <summary>
    /// Records an action a technician took in a remote session, as the endpoint reports it: files, services and processes in remote background
    /// (0.3.0 step 2, over the watchdog session), clipboard file transfers and the consent answer in remote control (step 4, over the agent session).
    /// </summary>
    private async Task RecordRemoteActionAsync(AgentSession session, RemoteSessionActionReport report, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(report.ParticipantId, out var participantId) || string.IsNullOrEmpty(report.Action))
        {
            return;
        }

        if (!_remoteActionLimit.TryTake(session.EndpointId, 1))
        {
            await ReportStorageLimitAsync(session, _remoteActionLimit, "remote session actions", _options.MaxRemoteActionsPerEndpointPerDay, cancellationToken);
            return;
        }

        try
        {
            var time = report.Time?.ToDateTime() ?? _time.GetUtcNow().UtcDateTime;
            var recorded = await _store.RecordRemoteActionAsync(session.EndpointId, participantId, report.Action, report.Target, report.Detail, time,
                _time.GetUtcNow().UtcDateTime, cancellationToken);
            if (!recorded)
            {
                _remoteActionLimit.Return(session.EndpointId, 1);
                _logger.LogWarning("Endpoint {EndpointId}: a remote session action was reported for an unknown participant {ParticipantId}",
                    session.EndpointId, participantId);
            }
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            // An audit entry that could not be written is lost; the action itself already happened on the endpoint.
            _logger.LogWarning(ex, "Endpoint {EndpointId}: could not record a remote session action", session.EndpointId);
        }
    }

    /// <summary>Stores the state of the other service as this one reports it, only when it changed on this connection.</summary>
    private async Task SavePeerStatusAsync(AgentSession session, Heartbeat heartbeat, CancellationToken cancellationToken)
    {
        if (heartbeat.Peer is not { } peer || peer.State == ServiceState.Unspecified)
        {
            return;
        }

        var key = $"{peer.Version}\n{peer.State}\n{peer.Detail}";
        if (key == session.LastPeerStatus)
        {
            return;
        }

        var component = session.IsWatchdog ? AgentComponent.Agent : AgentComponent.Watchdog;
        try
        {
            await _store.SavePeerStatusAsync(session.EndpointId, session.ClientId, component, peer, _time.GetUtcNow().UtcDateTime, cancellationToken);
            session.LastPeerStatus = key;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            // Sent again with the next heartbeat that differs, or stored on the next connection.
            _logger.LogWarning(ex, "Endpoint {EndpointId}: could not store the reported state of the {Component} service", session.EndpointId, component);
            return;
        }

        _logger.LogInformation("Endpoint {EndpointId}: the {Reporter} reports the {Component} service as {State}", session.EndpointId, session.Component,
            component, peer.State);
        await PublishAsync(NotificationChannels.EndpointStatus, session.EndpointId);
    }

    /// <summary>Stores the signed-in users an agent reports (0.2.2). The agent sends the list only when it changed.</summary>
    private async Task SaveSignedInUsersAsync(AgentSession session, Heartbeat heartbeat, CancellationToken cancellationToken)
    {
        if (heartbeat.SignedInUsers is not { } users)
        {
            return;
        }

        try
        {
            await _store.SaveSignedInUsersAsync(session.EndpointId, users, _time.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            // The list is personal data and only a convenience for the run window: a lost report is replaced by the next change.
            _logger.LogWarning(ex, "Endpoint {EndpointId}: could not store the signed-in users", session.EndpointId);
            return;
        }

        _logger.LogDebug("Endpoint {EndpointId}: {Count} signed-in users", session.EndpointId, users.Users.Count);
    }

    private async Task SaveUpdateStatusAsync(AgentSession session, UpdateStatus status, CancellationToken cancellationToken)
    {
        var component = status.Component switch
        {
            Component.Agent => (AgentComponent?)AgentComponent.Agent,
            Component.Watchdog => AgentComponent.Watchdog,
            _ => null
        };
        if (status.State == UpdateState.Waiting && component is not null)
        {
            await SaveUpdateWaitAsync(session, component.Value, status, cancellationToken);
            return;
        }

        var state = GatewayStore.MapUpdateState(status.State);
        if (state is null || component is null)
        {
            return;
        }

        try
        {
            await _store.SaveUpdateStatusAsync(session.EndpointId, session.ClientId, component.Value, status.Version, state.Value, status.Detail,
                _time.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            _logger.LogWarning(ex, "Endpoint {EndpointId}: could not store an update report", session.EndpointId);
            return;
        }

        var level = state is ComponentUpdateState.Failed or ComponentUpdateState.RolledBack ? LogLevel.Warning : LogLevel.Information;
        _logger.Log(level, "Endpoint {EndpointId}: {Component} {Version}: {State} {Detail}", session.EndpointId, component, DbText.Clean(status.Version, 50),
            state, DbText.Clean(status.Detail, 500));
        await PublishAsync(NotificationChannels.EndpointStatus, session.EndpointId);
    }

    private async Task SaveUpdateWaitAsync(AgentSession session, AgentComponent component, UpdateStatus status, CancellationToken cancellationToken)
    {
        if (GatewayStore.MapUpdateWait(status.WaitReason) is not { } reason)
        {
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        // At most 30 days, so a wrong duration cannot overflow or promise a time far away.
        DateTime? until = status.WaitSeconds > 0 ? now.AddSeconds(Math.Min(status.WaitSeconds, (uint)TimeSpan.FromDays(30).TotalSeconds)) : null;
        try
        {
            await _store.SaveUpdateWaitAsync(session.EndpointId, session.ClientId, component, status.Version, reason, until, now, cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            _logger.LogWarning(ex, "Endpoint {EndpointId}: could not store an update wait", session.EndpointId);
            return;
        }

        _logger.LogInformation("Endpoint {EndpointId}: {Component} {Version}: waiting ({Reason}) until {Until}", session.EndpointId, component,
            DbText.Clean(status.Version, 50), reason, until);
        await PublishAsync(NotificationChannels.EndpointStatus, session.EndpointId);
    }

    private void StartWatchdogCertificate(AgentSession session, WatchdogCertificateRequest request)
    {
        if (!session.TryBeginWatchdogCertificate())
        {
            session.Send(WatchdogCertificateError("A watchdog certificate request for this endpoint is already in progress.", temporary: true));
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                session.Send(await IssueWatchdogCertificateAsync(session, request, session.Closed));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Endpoint {EndpointId}: watchdog certificate request failed", session.EndpointId);
                session.Send(WatchdogCertificateError("The watchdog certificate could not be issued right now. The agent retries later.", temporary: true));
            }
            finally
            {
                session.EndWatchdogCertificate();
            }
        });
    }

    /// <summary>An ECDSA P-256 signature in DER is at most 72 bytes; this leaves room for a larger key later.</summary>
    private const int MaxAgentSignatureBytes = 256;

    /// <summary>
    /// Issues a certificate for the watchdog of the session's endpoint. Only an agent session may ask, and the watchdog key must differ from
    /// the key of the agent certificate this connection authenticated with; the signer checks the rest again.
    /// </summary>
    internal async Task<ServerMessage> IssueWatchdogCertificateAsync(AgentSession session, WatchdogCertificateRequest request, CancellationToken cancellationToken)
    {
        if (session.IsWatchdog)
        {
            return WatchdogCertificateError("Only the agent can request a watchdog certificate.");
        }

        // The signer refuses these too; a request it would refuse is never stored.
        if (request.CsrDer.Length > InputText.MaxCsrBytes || request.AgentSignature.Length > MaxAgentSignatureBytes)
        {
            return WatchdogCertificateError($"The watchdog certificate request is too large. The certificate signing request may be at most {InputText.MaxCsrBytes / 1024} KB.");
        }

        var csrDer = request.CsrDer.ToByteArray();

        string csrKey;
        try
        {
            csrKey = InternalCertificateAuthority.CsrPublicKeyFingerprint(csrDer);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            return WatchdogCertificateError("The certificate signing request is invalid. It must be an ECDSA P-256 request signed with the watchdog key.");
        }

        if (SecureCompare.HexEquals(csrKey, session.Identity.PublicKeyFingerprint))
        {
            return WatchdogCertificateError("The watchdog needs its own key, not the key of the agent.");
        }

        if (!_watchdogCertificateLimit.TryTake(session.EndpointId, 1))
        {
            if (_watchdogCertificateLimit.FirstReport(session.EndpointId))
            {
                _logger.LogWarning("Endpoint {EndpointId}: more than {Limit} watchdog certificate requests in an hour; the rest is refused",
                    session.EndpointId, _options.MaxCertificateRequestsPerEndpointPerHour);
            }

            return WatchdogCertificateError("This endpoint asked for too many watchdog certificates. The agent retries later.", temporary: true);
        }

        // The signer checks the agent's signature against the key of this connection's agent certificate, which the gateway passes on as the
        // agent sent it (0.3.0 step 7): the gateway alone can never obtain a watchdog certificate.
        var payload = new WatchdogCertificateRequest
        {
            CsrDer = request.CsrDer, AgentSignature = request.AgentSignature, AgentPublicKey = ByteString.CopyFrom(session.CertificatePublicKey)
        }.ToByteArray();
        var outcome = await _signing.RequestAsync(SigningRequestKind.WatchdogCertificate, session.ClientId, session.EndpointId, payload, "gateway",
            cancellationToken);
        switch (outcome.State)
        {
            case SigningOutcomeState.Completed when outcome.Result is not null:
                _allowList.AddIssued(outcome.Result, session.EndpointId, AgentComponent.Watchdog);
                _logger.LogInformation("Endpoint {EndpointId}: watchdog certificate issued", session.EndpointId);
                return new ServerMessage { WatchdogCertificate = new WatchdogCertificateResponse { CertificateDer = ByteString.CopyFrom(outcome.Result) } };
            case SigningOutcomeState.Refused:
                _logger.LogWarning("Endpoint {EndpointId}: watchdog certificate refused: {Reason}", session.EndpointId, outcome.RefusalReason);
                return WatchdogCertificateError(outcome.RefusalReason ?? "The watchdog certificate was refused.");
            default:
                return WatchdogCertificateError("The watchdog certificate could not be issued right now. The agent retries later.", temporary: true);
        }
    }

    /// <summary>A refusal, or with <paramref name="temporary"/> a failure that passes on its own, which the agent retries within minutes.</summary>
    private static ServerMessage WatchdogCertificateError(string error, bool temporary = false) =>
        new() { WatchdogCertificate = new WatchdogCertificateResponse { Error = error, Temporary = temporary } };

    /// <summary>
    /// Sends the current release when it was not sent on this connection yet, or when whether the endpoint's ring may install it changed.
    /// The receiver verifies the release signature and decides; this only follows the update rings and the controls of web.
    /// </summary>
    internal void SendOffer(AgentSession session, bool force)
    {
        var release = _releases?.Current;
        if (release is null || session.IsClosing)
        {
            return;
        }

        var allowed = release.IsAllowed(session.Ring, _time.GetUtcNow().UtcDateTime);
        var paused = release.Control.PausedAt is not null;
        // A user rolled this release out again to the endpoint (0.9.0): the installers act on the id once, also outside the ring. Not while
        // the release is paused: older installers know only the id. It goes along again once the release is resumed.
        var retryId = !paused && _updateRetries.TryGetValue(session.EndpointId, out var retry) && retry.Version == release.Version ? retry.Id.ToString("D") : string.Empty;
        if (!force && session.LastOffer is { } last && last.Version == release.Version && last.Allowed == allowed && last.Paused == paused &&
            last.RetryId == retryId)
        {
            return;
        }

        session.LastOffer = (release.Version, allowed, paused, retryId);
        session.Send(new ServerMessage
        {
            UpdateOffer = new UpdateOffer
            {
                Manifest = ByteString.CopyFrom(release.Manifest),
                Signature = ByteString.CopyFrom(release.Signature),
                UpdateAllowed = allowed,
                RetryId = retryId,
                Paused = paused
            }
        });
    }

    /// <summary>
    /// Reads the retries of agent updates that are still valid (0.9.0) and offers the release again to the live sessions whose retry
    /// changed. There are few at a time, so the gateway keeps them all and an offer never waits for the database.
    /// </summary>
    internal async Task RefreshUpdateRetriesAsync(CancellationToken cancellationToken)
    {
        var current = await _store.ReadUpdateRetriesAsync(_time.GetUtcNow().UtcDateTime, cancellationToken);
        var changed = new HashSet<Guid>();
        foreach (var (endpointId, retry) in current)
        {
            if (!_updateRetries.TryGetValue(endpointId, out var known) || known != retry)
            {
                _updateRetries[endpointId] = retry;
                changed.Add(endpointId);
            }
        }

        foreach (var endpointId in _updateRetries.Keys)
        {
            if (!current.ContainsKey(endpointId) && _updateRetries.TryRemove(endpointId, out _))
            {
                changed.Add(endpointId);
            }
        }

        foreach (var endpointId in changed)
        {
            if (_sessions.TryGetValue(endpointId, out var agent))
            {
                SendOffer(agent, force: false);
            }

            if (_watchdogs.TryGetValue(endpointId, out var watchdog))
            {
                SendOffer(watchdog, force: false);
            }
        }
    }

    private async Task OnUpdateRetriesAsync(string payload, CancellationToken cancellationToken) => await RefreshUpdateRetriesAsync(cancellationToken);

    /// <summary>Re-evaluates the offer of every live session: after a release loads, a control changes or a ring delay passes.</summary>
    internal void EvaluateOffers()
    {
        foreach (var session in _sessions.Values.Concat(_watchdogs.Values))
        {
            SendOffer(session, force: false);
        }
    }
}

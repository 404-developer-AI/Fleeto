using System.Globalization;
using System.Net;
using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Notifications;

namespace Fleeto.Infrastructure.Email;

/// <summary>Subject, HTML body and plain-text alternative of one email.</summary>
public sealed record EmailContent(string Subject, string HtmlBody, string TextBody);

/// <summary>
/// A script run on many endpoints, as reported to the admins (0.2.1). <paramref name="Hostnames"/> holds the first host names only; the
/// rest is counted. Host names and the user name come from agents and users: untrusted, like every value in an email.
/// </summary>
public sealed record ScriptRunEmailModel(
    string InitiatedByName,
    string ScriptName,
    int ScriptVersionNumber,
    int EndpointCount,
    int SkippedCount,
    IReadOnlyList<string> Hostnames,
    DateTime StartedAt,
    int Threshold);

/// <summary>Values shown in alert emails. Every string may come from an agent or a user: treat all of it as untrusted.</summary>
public sealed record AlertEmailModel(
    string Title,
    string Severity,
    string Hostname,
    string ClientName,
    string SiteName,
    DateTime OpenedAt,
    string Detail,
    string EndpointUrl,
    string? ResolvedReason = null,
    DateTime? ResolvedAt = null);

/// <summary>
/// Email bodies sent by Fleeto (branding §9: sender name Fleeto, no subject prefixes, card layout, plain-text
/// alternative always; §8: calm, no exclamation marks, cause and next step). Everything that comes from an agent or a
/// user (host names, client names, titles, error text, addresses) is HTML-encoded before it reaches the markup: a host
/// name is reported by the agent and must never be able to inject markup or a link into a mail sent in our name.
/// Subjects are stripped of line breaks and control characters, and a name is one line in the plain text too, so it never looks like a
/// line Fleeto wrote.
/// </summary>
public static class EmailTemplates
{
    public const string SenderName = "Fleeto";

    private const string BrandColor = "#0F766E";
    private const string TextColor = "#1C1917";
    private const string MutedColor = "#78716C";
    private const string BorderColor = "#E7E5E4";
    private const string CriticalColor = "#DC2626";
    private const string WarningColor = "#B45309";

    public static EmailContent AlertOpened(AlertEmailModel alert)
    {
        alert = OneLineEach(alert);
        var html = Layout($"""
            <p style="margin:0 0 8px">{SeverityChip(alert.Severity)}</p>
            <p style="margin:0 0 16px;font-size:17px;font-weight:600">{Enc(alert.Title)}</p>
            {AlertFacts(alert)}
            {DetailBlock(alert.Detail)}
            {Button(alert.EndpointUrl, "Open the endpoint")}
            """);

        var text = $"""
            {alert.Severity} alert

            {alert.Title}

            {AlertFactsText(alert)}{DetailText(alert.Detail)}
            Open the endpoint: {alert.EndpointUrl}
            """;

        return new EmailContent(Subject(alert.Title), html, Footer(text));
    }

    public static EmailContent AlertEscalated(AlertEmailModel alert)
    {
        alert = OneLineEach(alert);
        var html = Layout($"""
            <p style="margin:0 0 8px">{SeverityChip(alert.Severity)}</p>
            <p style="margin:0 0 16px">This alert is now {Enc(alert.Severity.ToLowerInvariant())}.</p>
            <p style="margin:0 0 16px;font-size:17px;font-weight:600">{Enc(alert.Title)}</p>
            {AlertFacts(alert)}
            {DetailBlock(alert.Detail)}
            {Button(alert.EndpointUrl, "Open the endpoint")}
            """);

        var text = $"""
            This alert is now {alert.Severity.ToLowerInvariant()}.

            {alert.Title}

            {AlertFactsText(alert)}{DetailText(alert.Detail)}
            Open the endpoint: {alert.EndpointUrl}
            """;

        return new EmailContent(Subject($"Now {alert.Severity.ToLowerInvariant()}: {alert.Title}"), html, Footer(text));
    }

    /// <summary>The hold on an alert ended while the alert is still unresolved.</summary>
    public static EmailContent AlertHoldEnded(AlertEmailModel alert)
    {
        alert = OneLineEach(alert);
        var html = Layout($"""
            <p style="margin:0 0 8px">{SeverityChip(alert.Severity)}</p>
            <p style="margin:0 0 16px">The hold on this alert has ended and the alert is still open.</p>
            <p style="margin:0 0 16px;font-size:17px;font-weight:600">{Enc(alert.Title)}</p>
            {AlertFacts(alert)}
            {DetailBlock(alert.Detail)}
            {Button(alert.EndpointUrl, "Open the endpoint")}
            """);

        var text = $"""
            The hold on this alert has ended and the alert is still open.

            {alert.Title}

            {AlertFactsText(alert)}{DetailText(alert.Detail)}
            Open the endpoint: {alert.EndpointUrl}
            """;

        return new EmailContent(Subject($"Still open after hold: {alert.Title}"), html, Footer(text));
    }

    /// <summary>
    /// A problem of the VPS or the instance opened, got worse or was resolved (instance health, 0.6.0). Title and detail are
    /// written by Fleeto from sizes and counts, never from agent or user data, and are encoded all the same.
    /// </summary>
    public static EmailContent InstanceHealth(string instanceFqdn, NotificationEvent notificationEvent, string severity, string title, string detail,
        string healthUrl)
    {
        var (lead, subject) = notificationEvent switch
        {
            NotificationEvent.Resolved => ($"This problem of {instanceFqdn} is resolved.", $"Resolved: {title}"),
            NotificationEvent.Escalated => ($"This problem of {instanceFqdn} is now {severity.ToLowerInvariant()}.", $"Now {severity.ToLowerInvariant()}: {title}"),
            _ => ($"Instance health of {instanceFqdn} needs attention.", title)
        };
        var chip = notificationEvent == NotificationEvent.Resolved
            ? $"""<span style="display:inline-block;padding:2px 10px;border-radius:12px;background:#F0FDFA;color:{BrandColor};font-size:13px;font-weight:600">Resolved</span>"""
            : SeverityChip(severity);
        var shownDetail = notificationEvent == NotificationEvent.Resolved ? string.Empty : detail;
        var html = Layout($"""
            <p style="margin:0 0 8px">{chip}</p>
            <p style="margin:0 0 16px">{Enc(lead)}</p>
            <p style="margin:0 0 16px;font-size:17px;font-weight:600">{Enc(title)}</p>
            {DetailBlock(shownDetail)}
            {Button(healthUrl, "Open instance health")}
            """);

        var text = $"""
            {lead}

            {title}

            {DetailText(shownDetail)}
            Open instance health: {healthUrl}
            """;

        return new EmailContent(Subject(subject), html, Footer(text));
    }

    /// <summary>
    /// The end-of-life report of a scheduled run (0.8.0): per client its counts and the endpoints at or near end of life, at most
    /// <see cref="EndOfLifeNotice.MaxEndpoints"/>. Host and OS names come from agents and are encoded.
    /// </summary>
    /// <summary>Endpoints that enrolled with a deployment token and wait for approval (0.9.0).</summary>
    public static EmailContent PendingApprovals(string instanceFqdn, PendingApprovalNotice notice, string approvalsUrl)
    {
        var lead = $"Endpoints enrolled on {instanceFqdn} with a deployment token. They do nothing but report their inventory until somebody " +
                   "with Approve endpoints approves them; check the serial number and the model, and reject what you do not recognise.";
        var rows = new StringBuilder();
        var text = new StringBuilder();
        foreach (var endpoint in notice.Endpoints.Take(PendingApprovalNotice.MaxListed))
        {
            var client = $"[{endpoint.ClientCode}] {endpoint.ClientName}";
            rows.Append($"""<tr><td style="padding:2px 12px 2px 0">{Enc(endpoint.Hostname)}</td><td style="padding:2px 12px 2px 0">{Enc(client)}</td><td style="padding:2px 0">{Enc(endpoint.SiteName)}</td></tr>""");
            text.Append($"  {MessageLines.OneLine(endpoint.Hostname)}  {MessageLines.OneLine(client)}  {MessageLines.OneLine(endpoint.SiteName)}\n");
        }

        var more = string.Empty;
        if (notice.Endpoints.Count > PendingApprovalNotice.MaxListed)
        {
            more = $"And {notice.Endpoints.Count - PendingApprovalNotice.MaxListed} more.";
            text.Append(more).Append('\n');
        }

        var body = Layout($"""
            <p style="margin:0 0 16px">{Enc(lead)}</p>
            <p style="margin:0 0 8px;font-size:17px;font-weight:600">{Enc(notice.Headline)}</p>
            <table role="presentation" cellpadding="0" cellspacing="0" style="margin:0 0 8px;font-size:13px">{rows}</table>
            {(more.Length > 0 ? $"""<p style="margin:8px 0 16px;color:{MutedColor}">{Enc(more)}</p>""" : string.Empty)}
            {Button(approvalsUrl, "Open approvals")}
            """);
        var plain = $"""
            {lead}

            {MessageLines.OneLine(notice.Headline)}

            {text}
            Open approvals: {approvalsUrl}
            """;
        return new EmailContent(Subject(notice.Headline), body, Footer(plain));
    }

    public static EmailContent EndOfLifeReport(string instanceFqdn, EndOfLifeNotice notice, string reportUrl)
    {
        var day = notice.Day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        var lead = $"The end-of-life report of {instanceFqdn} of {day}: endpoints whose operating system no longer gets security updates, " +
                   $"or will not within {notice.PeriodMonths} months.";
        var html = new StringBuilder();
        var text = new StringBuilder();
        var listed = 0;
        foreach (var client in notice.Clients)
        {
            var counts = EndOfLifeCounts(client);
            html.Append($"""<p style="margin:16px 0 4px;font-weight:600">[{Enc(client.ClientCode)}] {Enc(client.ClientName)}</p>""")
                .Append($"""<p style="margin:0 0 8px;color:{MutedColor};font-size:13px">{Enc(counts)}</p>""");
            text.Append($"[{client.ClientCode}] {MessageLines.OneLine(client.ClientName)}\n{counts}\n");
            var rows = new StringBuilder();
            foreach (var endpoint in client.Endpoints)
            {
                if (listed >= EndOfLifeNotice.MaxEndpoints)
                {
                    break;
                }

                listed++;
                var state = EndOfLifeState(endpoint);
                rows.Append($"""<tr><td style="padding:2px 12px 2px 0">{Enc(endpoint.Hostname)}</td><td style="padding:2px 12px 2px 0">{Enc(endpoint.OsName)}</td><td style="padding:2px 0">{Enc(state)}</td></tr>""");
                text.Append($"  {MessageLines.OneLine(endpoint.Hostname)}  {MessageLines.OneLine(endpoint.OsName)}  {state}\n");
            }

            if (rows.Length > 0)
            {
                html.Append($"""<table role="presentation" cellpadding="0" cellspacing="0" style="margin:0 0 8px;font-size:13px">{rows}</table>""");
            }

            text.Append('\n');
        }

        var total = notice.Clients.Sum(c => c.Endpoints.Count);
        if (total > listed)
        {
            var more = $"And {total - listed} more endpoints: the tab End of life and the PDF of each client list them all.";
            html.Append($"""<p style="margin:8px 0 16px;color:{MutedColor}">{Enc(more)}</p>""");
            text.Append(more).Append('\n');
        }

        var body = Layout($"""
            <p style="margin:0 0 16px">{Enc(lead)}</p>
            <p style="margin:0 0 8px;font-size:17px;font-weight:600">{Enc(notice.Headline)}</p>
            {html}
            {Button(reportUrl, "Open the report")}
            """);
        var plain = $"""
            {lead}

            {notice.Headline}

            {text}
            Open the report: {reportUrl}
            """;
        return new EmailContent(Subject($"End-of-life report: {notice.Headline}"), body, Footer(plain));
    }

    private static string EndOfLifeCounts(EndOfLifeNoticeClient client) =>
        $"{client.EndOfLife} at end of life, {client.EndingSoon} ending soon, {client.Extended} on a paid extension, {client.NotRecognised} not recognised";

    /// <summary>The state of one endpoint in a message: "End of life since 2025-10-14", "Ends 2027-06-01".</summary>
    public static string EndOfLifeState(EndOfLifeNoticeEndpoint endpoint)
    {
        var date = endpoint.EndOfLifeOn is { } on ? on.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        return endpoint.Status switch
        {
            EndOfLifeStatus.EndOfLife => date is null ? "End of life" : $"End of life since {date}",
            EndOfLifeStatus.EndingSoon => $"Ends {date}",
            EndOfLifeStatus.Extended => "Paid extension",
            EndOfLifeStatus.NoDate => "No end of life announced",
            EndOfLifeStatus.NotRecognised => "Not recognised",
            _ => "Supported"
        };
    }

    /// <summary>A security incident of the instance (0.7.0): an attack, a sign-in from a new network, a privilege change.</summary>
    public static EmailContent SecurityIncident(string instanceFqdn, NotificationEvent notificationEvent, string severity, string title, string detail,
        string securityUrl)
    {
        var (lead, subject) = notificationEvent switch
        {
            NotificationEvent.Resolved => ($"This security incident of {instanceFqdn} is resolved.", $"Resolved: {title}"),
            NotificationEvent.Escalated => ($"This security incident of {instanceFqdn} is now {severity.ToLowerInvariant()}.", $"Now {severity.ToLowerInvariant()}: {title}"),
            _ => ($"The security monitor of {instanceFqdn} found something.", title)
        };
        var chip = notificationEvent == NotificationEvent.Resolved
            ? $"""<span style="display:inline-block;padding:2px 10px;border-radius:12px;background:#F0FDFA;color:{BrandColor};font-size:13px;font-weight:600">Resolved</span>"""
            : SeverityChip(severity);
        var shownDetail = notificationEvent == NotificationEvent.Resolved ? string.Empty : detail;
        var html = Layout($"""
            <p style="margin:0 0 8px">{chip}</p>
            <p style="margin:0 0 16px">{Enc(lead)}</p>
            <p style="margin:0 0 16px;font-size:17px;font-weight:600">{Enc(title)}</p>
            {DetailBlock(shownDetail)}
            {Button(securityUrl, "Open security")}
            """);

        var text = $"""
            {lead}

            {title}

            {DetailText(shownDetail)}
            Open security: {securityUrl}
            """;

        return new EmailContent(Subject(subject), html, Footer(text));
    }

    public static EmailContent AlertResolved(AlertEmailModel alert)
    {
        alert = OneLineEach(alert);
        var reason = string.IsNullOrWhiteSpace(alert.ResolvedReason) ? "The alert was resolved." : alert.ResolvedReason;
        var resolvedAt = alert.ResolvedAt is null ? string.Empty : $"<br>Resolved: {Enc(Utc(alert.ResolvedAt.Value))}";
        var resolvedAtText = alert.ResolvedAt is null ? string.Empty : $"\nResolved:  {Utc(alert.ResolvedAt.Value)}";

        var html = Layout($"""
            <p style="margin:0 0 8px"><span style="display:inline-block;padding:2px 10px;border-radius:12px;background:#F0FDFA;color:{BrandColor};font-size:13px;font-weight:600">Resolved</span></p>
            <p style="margin:0 0 16px;font-size:17px;font-weight:600">{Enc(alert.Title)}</p>
            <p style="margin:0 0 16px">{Enc(reason)}</p>
            <p style="margin:0 0 24px;color:{MutedColor}">
              Endpoint: {Enc(alert.Hostname)}<br>
              Client: {Enc(alert.ClientName)}<br>
              Site: {Enc(alert.SiteName)}<br>
              Opened: {Enc(Utc(alert.OpenedAt))}{resolvedAt}
            </p>
            {Button(alert.EndpointUrl, "Open the endpoint")}
            """);

        var text = $"""
            Resolved

            {alert.Title}

            {reason}

            Endpoint:  {alert.Hostname}
            Client:    {alert.ClientName}
            Site:      {alert.SiteName}
            Opened:    {Utc(alert.OpenedAt)}{resolvedAtText}

            Open the endpoint: {alert.EndpointUrl}
            """;

        return new EmailContent(Subject($"Resolved: {alert.Title}"), html, Footer(text));
    }

    public static EmailContent LicenseExpiringSoon(string instanceFqdn, DateTime expiresAt, string licensingUrl)
    {
        var html = Layout($"""
            <p style="margin:0 0 16px">The Fleeto license of <strong>{Enc(instanceFqdn)}</strong> expires on {Enc(Date(expiresAt))}.</p>
            <p style="margin:0 0 24px">Load a renewed license in Settings, Licensing before that date. After expiry a grace period of 14 days starts; when it ends, every managed endpoint behaves as agent-only until a new license is loaded. Nothing is deleted.</p>
            {Button(licensingUrl, "Open licensing")}
            """);

        var text = $"""
            The Fleeto license of {instanceFqdn} expires on {Date(expiresAt)}.

            Load a renewed license in Settings, Licensing before that date. After expiry a grace period of 14 days starts; when it ends, every managed endpoint behaves as agent-only until a new license is loaded. Nothing is deleted.

            Open licensing: {licensingUrl}
            """;

        return new EmailContent(Subject($"The Fleeto license of {instanceFqdn} expires on {Date(expiresAt)}"), html, Footer(text));
    }

    public static EmailContent LicenseGracePeriod(string instanceFqdn, DateTime expiredAt, DateTime graceEndsAt, string licensingUrl)
    {
        var html = Layout($"""
            <p style="margin:0 0 16px">The Fleeto license of <strong>{Enc(instanceFqdn)}</strong> expired on {Enc(Date(expiredAt))}. Everything keeps working until {Enc(Date(graceEndsAt))}.</p>
            <p style="margin:0 0 24px">Load a new license in Settings, Licensing before the grace period ends. After that date every managed endpoint behaves as agent-only: no checks, alerts or configuration changes. Nothing is deleted.</p>
            {Button(licensingUrl, "Open licensing")}
            """);

        var text = $"""
            The Fleeto license of {instanceFqdn} expired on {Date(expiredAt)}. Everything keeps working until {Date(graceEndsAt)}.

            Load a new license in Settings, Licensing before the grace period ends. After that date every managed endpoint behaves as agent-only: no checks, alerts or configuration changes. Nothing is deleted.

            Open licensing: {licensingUrl}
            """;

        return new EmailContent(Subject($"The Fleeto license of {instanceFqdn} has expired, grace period ends on {Date(graceEndsAt)}"), html, Footer(text));
    }

    public static EmailContent LicenseExpired(string instanceFqdn, DateTime graceEndedAt, string licensingUrl)
    {
        var html = Layout($"""
            <p style="margin:0 0 16px">The grace period of the Fleeto license of <strong>{Enc(instanceFqdn)}</strong> ended on {Enc(Date(graceEndedAt))}.</p>
            <p style="margin:0 0 24px">Every managed endpoint now behaves as agent-only: checks, alerts and configuration changes are paused. Nothing is deleted. Load a new license in Settings, Licensing to restore managed behaviour.</p>
            {Button(licensingUrl, "Open licensing")}
            """);

        var text = $"""
            The grace period of the Fleeto license of {instanceFqdn} ended on {Date(graceEndedAt)}.

            Every managed endpoint now behaves as agent-only: checks, alerts and configuration changes are paused. Nothing is deleted. Load a new license in Settings, Licensing to restore managed behaviour.

            Open licensing: {licensingUrl}
            """;

        return new EmailContent(Subject($"The Fleeto license of {instanceFqdn} has expired"), html, Footer(text));
    }

    public static EmailContent BackupFailed(string instanceFqdn, DateTime startedAt, string error, string backupsUrl)
    {
        var html = Layout($"""
            <p style="margin:0 0 16px">The backup of <strong>{Enc(instanceFqdn)}</strong> that started at {Enc(Utc(startedAt))} failed.</p>
            <p style="margin:0 0 24px;padding:12px 16px;background:#FEF2F2;border:1px solid #FECACA;border-radius:8px;color:#B91C1C">{EncBlock(error)}</p>
            <p style="margin:0 0 24px">Check the destination and the backup public key in Settings, Backups, then start a backup from that page. The next nightly backup runs on schedule.</p>
            {Button(backupsUrl, "Open backups")}
            """);

        var text = $"""
            The backup of {instanceFqdn} that started at {Utc(startedAt)} failed.

            Error: {error}

            Check the destination and the backup public key in Settings, Backups, then start a backup from that page. The next nightly backup runs on schedule.

            Open backups: {backupsUrl}
            """;

        return new EmailContent(Subject($"The backup of {instanceFqdn} failed"), html, Footer(text));
    }

    /// <summary>A stored credential reaches its end date within 30 days.</summary>
    public static EmailContent CredentialExpiring(string instanceFqdn, string name, DateTime expiresAt, string stopsWorking, string nextStep, string settingsUrl)
    {
        var html = Layout($"""
            <p style="margin:0 0 16px">{Enc(name)} of <strong>{Enc(instanceFqdn)}</strong> expires on {Enc(Date(expiresAt))}.</p>
            <p style="margin:0 0 24px">After that date {Enc(stopsWorking)} stops. {Enc(nextStep)}</p>
            {Button(settingsUrl, "Open settings")}
            """);

        var text = $"""
            {name} of {instanceFqdn} expires on {Date(expiresAt)}.

            After that date {stopsWorking} stops. {nextStep}

            Open settings: {settingsUrl}
            """;

        return new EmailContent(Subject($"{name} of {instanceFqdn} expires on {Date(expiresAt)}"), html, Footer(text));
    }

    /// <summary>A stored credential has expired.</summary>
    public static EmailContent CredentialExpired(string instanceFqdn, string name, DateTime expiredAt, string stopsWorking, string nextStep,
        string settingsUrl, bool fallbackInUse)
    {
        var consequence = fallbackInUse
            ? $"{Capitalize(stopsWorking)} has stopped; email now goes through SMTP until the credential is renewed."
            : $"{Capitalize(stopsWorking)} has stopped.";
        var html = Layout($"""
            <p style="margin:0 0 16px">{Enc(name)} of <strong>{Enc(instanceFqdn)}</strong> expired on {Enc(Date(expiredAt))}.</p>
            <p style="margin:0 0 24px">{Enc(consequence)} {Enc(nextStep)}</p>
            {Button(settingsUrl, "Open settings")}
            """);

        var text = $"""
            {name} of {instanceFqdn} expired on {Date(expiredAt)}.

            {consequence} {nextStep}

            Open settings: {settingsUrl}
            """;

        return new EmailContent(Subject($"{name} of {instanceFqdn} has expired"), html, Footer(text));
    }

    /// <summary>At most this many alerts are listed in a digest email; the rest is counted.</summary>
    public const int DigestMaxLines = 100;

    /// <summary>
    /// Alert notifications combined during a flood (0.6.0): grouped by client and site, newest first within each, each with
    /// what happened, the endpoint and a link. Everything after <see cref="DigestMaxLines"/> is counted, not listed: with <paramref name="total"/> the lines are a selection of that many.
    /// </summary>
    public static EmailContent AlertDigest(string instanceFqdn, IReadOnlyList<Notifications.DigestLine> lines, string alertsUrl, int? total = null)
    {
        var count = total ?? lines.Count;
        var shown = lines.OrderByDescending(l => l.At).Take(DigestMaxLines).ToList();
        var more = count - shown.Count;
        var html = new StringBuilder();
        var text = new StringBuilder();
        foreach (var client in shown.GroupBy(l => (l.ClientCode, l.ClientName)).OrderBy(g => g.Key.ClientCode, StringComparer.Ordinal))
        {
            foreach (var site in client.GroupBy(l => l.SiteName).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                html.Append($"""<p style="margin:16px 0 4px;font-weight:600">{Enc(client.Key.ClientName)} ({Enc(client.Key.ClientCode)}) · {Enc(site.Key)}</p>""");
                html.Append($"""<table role="presentation" cellpadding="0" cellspacing="0" width="100%" style="border-top:1px solid {BorderColor}">""");
                text.Append('\n').Append(MessageLines.OneLine(client.Key.ClientName)).Append(" (").Append(client.Key.ClientCode).Append(") - ")
                    .Append(MessageLines.OneLine(site.Key)).Append('\n');
                foreach (var line in site)
                {
                    var state = line.Event == NotificationEvent.Resolved ? "Resolved" : line.Severity.ToString();
                    html.Append($"""
                        <tr><td style="padding:8px 0;border-bottom:1px solid {BorderColor}">
                          <span style="color:{DigestColor(line)};font-size:13px;font-weight:600">{Enc(state)}</span>
                          <a href="{Enc(line.EndpointUrl)}" style="color:{TextColor};text-decoration:none">{Enc(line.Headline)}</a><br>
                          <span style="color:{MutedColor};font-size:13px">{Enc(line.Hostname)} · {Enc(Utc(line.At))}</span>
                        </td></tr>
                        """);
                    text.Append("- [").Append(state).Append("] ").Append(MessageLines.OneLine(line.Headline)).Append(" (").Append(MessageLines.OneLine(line.Hostname)).Append(", ")
                        .Append(Utc(line.At)).Append(")\n  ").Append(line.EndpointUrl).Append('\n');
                }

                html.Append("</table>");
            }
        }

        var moreHtml = more > 0 ? $"""<p style="margin:16px 0 0">And {more} more. The alerts page lists them all.</p>""" : string.Empty;
        var moreText = more > 0 ? $"\nAnd {more} more. The alerts page lists them all.\n" : string.Empty;
        var body = Layout($"""
            <p style="margin:0 0 8px">{count} alert notifications from {Enc(instanceFqdn)} are combined in this email, because
            more arrived in a short time than Fleeto sends one by one. More of them follow as one email every
            {(int)Notifications.NotificationDigest.Window.TotalMinutes} minutes for as long as it lasts.</p>
            {html}
            {moreHtml}
            <div style="height:24px"></div>
            {Button(alertsUrl, "Open the alerts")}
            """);
        var plain = $"""
            {count} alert notifications from {instanceFqdn} are combined in this email, because more arrived in a short time
            than Fleeto sends one by one. More of them follow as one email every {(int)Notifications.NotificationDigest.Window.TotalMinutes} minutes for as long as it lasts.
            {text}{moreText}
            Open the alerts: {alertsUrl}
            """;

        return new EmailContent(Subject($"{count} alert notifications from {instanceFqdn}"), body, Footer(plain));
    }

    private static string DigestColor(Notifications.DigestLine line) => line.Event == NotificationEvent.Resolved
        ? BrandColor
        : line.Severity == AlertSeverity.Critical ? CriticalColor : WarningColor;

    private static string Capitalize(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    /// <summary>
    /// A technician started a script on more endpoints than the instance allows without telling the admins (0.2.1). It reports what ran
    /// where; it is never a request for approval, because the jobs are already signed and on their way.
    /// </summary>
    public static EmailContent ScriptRunOnManyEndpoints(string instanceFqdn, ScriptRunEmailModel run, string auditLogUrl)
    {
        var hosts = run.Hostnames.Count == 0 ? string.Empty : string.Join(", ", run.Hostnames.Select(h => MessageLines.OneLine(h)));
        var more = run.EndpointCount - run.Hostnames.Count;
        var hostLine = more > 0 ? $"{hosts} and {more} more" : hosts;
        var skipped = run.SkippedCount == 0 ? string.Empty : $" {run.SkippedCount} endpoint(s) were skipped and got no job.";

        var html = Layout($"""
            <p style="margin:0 0 16px"><strong>{Enc(run.InitiatedByName)}</strong> started the script <strong>{Enc(run.ScriptName)}</strong>
            (version {run.ScriptVersionNumber}) on <strong>{run.EndpointCount}</strong> endpoints of {Enc(instanceFqdn)} at {Enc(Utc(run.StartedAt))}.</p>
            <p style="margin:0 0 24px">{Enc(hostLine)}.{Enc(skipped)}</p>
            <p style="margin:0 0 24px">You get this email because the instance notifies every admin above {run.Threshold} endpoints.
            The result of each job is on the endpoint, on the Jobs tab.</p>
            {Button(auditLogUrl, "Open the audit log")}
            """);

        var text = $"""
            {run.InitiatedByName} started the script {run.ScriptName} (version {run.ScriptVersionNumber}) on {run.EndpointCount} endpoints
            of {instanceFqdn} at {Utc(run.StartedAt)}.

            {hostLine}.{skipped}

            You get this email because the instance notifies every admin above {run.Threshold} endpoints. The result of each job is on the
            endpoint, on the Jobs tab.

            Open the audit log: {auditLogUrl}
            """;

        return new EmailContent(Subject($"{run.InitiatedByName} ran {run.ScriptName} on {run.EndpointCount} endpoints of {instanceFqdn}"),
            html, Footer(text));
    }

    /// <summary>A short message to confirm that email delivery works. Public so the web can reuse the same text.</summary>
    public static EmailContent TestEmail(string instanceFqdn)
    {
        var html = Layout($"""
            <p style="margin:0 0 16px">This is a test email from the Fleeto instance <strong>{Enc(instanceFqdn)}</strong>.</p>
            <p style="margin:0">Email delivery works. Alert notifications and license messages will reach this address.</p>
            """);

        var text = $"""
            This is a test email from the Fleeto instance {instanceFqdn}.

            Email delivery works. Alert notifications and license messages will reach this address.
            """;

        return new EmailContent(Subject($"Test email from Fleeto on {instanceFqdn}"), html, Footer(text));
    }

    /// <summary>One line, no control characters, at most 250 characters: safe as a mail header value.</summary>
    public static string Subject(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        var subject = builder.ToString().Trim();
        return subject.Length <= 250 ? SafeText.Cut(subject, 250) : SafeText.Cut(subject, 247) + "...";
    }

    private static string AlertFacts(AlertEmailModel alert) => $"""
        <p style="margin:0 0 16px;color:{MutedColor}">
          Endpoint: {Enc(alert.Hostname)}<br>
          Client: {Enc(alert.ClientName)}<br>
          Site: {Enc(alert.SiteName)}<br>
          Opened: {Enc(Utc(alert.OpenedAt))}
        </p>
        """;

    private static string AlertFactsText(AlertEmailModel alert) => $"""
        Endpoint:  {alert.Hostname}
        Client:    {alert.ClientName}
        Site:      {alert.SiteName}
        Opened:    {Utc(alert.OpenedAt)}

        """;

    private static string DetailBlock(string detail) => string.IsNullOrWhiteSpace(detail)
        ? string.Empty
        : $"""<p style="margin:0 0 24px;padding:12px 16px;background:#FAFAF9;border:1px solid {BorderColor};border-radius:8px">{EncBlock(detail)}</p>""";

    private static string DetailText(string detail) => string.IsNullOrWhiteSpace(detail)
        ? string.Empty
        // Indented, so a line in it never looks like one of the facts above it.
        : $"Detail: {detail.ReplaceLineEndings("\n").Replace("\n", "\n        ")}\n";

    private static AlertEmailModel OneLineEach(AlertEmailModel alert) => alert with
    {
        Title = MessageLines.OneLine(alert.Title),
        Hostname = MessageLines.OneLine(alert.Hostname),
        ClientName = MessageLines.OneLine(alert.ClientName),
        SiteName = MessageLines.OneLine(alert.SiteName)
    };

    private static string SeverityChip(string severity)
    {
        var critical = string.Equals(severity, "Critical", StringComparison.OrdinalIgnoreCase);
        var color = critical ? CriticalColor : WarningColor;
        var background = critical ? "#FEF2F2" : "#FFFBEB";
        return $"""<span style="display:inline-block;padding:2px 10px;border-radius:12px;background:{background};color:{color};font-size:13px;font-weight:600">{Enc(severity)}</span>""";
    }

    private static string Enc(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    /// <summary>Encodes free text and keeps its line breaks readable.</summary>
    private static string EncBlock(string? value) => Enc(value).Replace("\r", string.Empty).Replace("\n", "<br>");

    /// <summary>Invariant formatting: the same email looks the same whichever server sends it.</summary>
    private static string Utc(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    private static string Date(DateTime value) => value.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    private static string Button(string link, string label)
    {
        // Links are built from the instance base URL; encode anyway so an odd URL cannot break out of the attribute.
        var safeLink = Enc(link);
        return $"""
            <table role="presentation" cellpadding="0" cellspacing="0" style="margin:0 0 8px">
              <tr><td style="border-radius:8px;background:{BrandColor}">
                <a href="{safeLink}" style="display:inline-block;padding:12px 24px;color:#ffffff;text-decoration:none;font-weight:600;font-size:15px">{Enc(label)}</a>
              </td></tr>
            </table>
            """;
    }

    private static string Footer(string text) => text.TrimEnd() + "\n\nThis is an automated message from Fleeto. Replies are not monitored.\n";

    private static string Layout(string bodyHtml) => $"""
        <!doctype html>
        <html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"></head>
        <body style="margin:0;padding:24px;background:#FAFAF9;font-family:-apple-system,Segoe UI,Roboto,Helvetica,Arial,sans-serif;color:{TextColor};font-size:15px;line-height:1.6">
          <table role="presentation" cellpadding="0" cellspacing="0" width="100%" style="max-width:560px;margin:0 auto;background:#ffffff;border:1px solid {BorderColor};border-radius:12px">
            <tr><td style="padding:32px">
              <p style="margin:0 0 24px;font-size:18px;font-weight:600;color:{BrandColor}">{SenderName}</p>
              {bodyHtml}
            </td></tr>
          </table>
          <p style="max-width:560px;margin:16px auto 0;color:{MutedColor};font-size:12px;text-align:center">
            This is an automated message from Fleeto. Replies are not monitored.
          </p>
        </body></html>
        """;
}

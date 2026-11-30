namespace Fleeto.Core.Domain;

/// <summary>One endpoint in a notification that endpoints wait for approval (0.9.0, deployment tokens).</summary>
public sealed record PendingApprovalItem(Guid EndpointId, string Hostname, string ClientCode, string ClientName, string SiteName, DateTime EnrolledAt);

/// <summary>
/// What a notification channel hears when endpoints of the clients it routes enrolled with a deployment token and wait for approval
/// (0.9.0): one message per pass of the workers, never one per endpoint.
/// </summary>
public sealed record PendingApprovalNotice(IReadOnlyList<PendingApprovalItem> Endpoints)
{
    /// <summary>At most this many endpoints are listed in one message; the rest is counted.</summary>
    public const int MaxListed = 30;

    public string Headline => Endpoints.Count == 1
        ? $"{Endpoints[0].Hostname} waits for approval"
        : $"{Endpoints.Count} endpoints wait for approval";
}

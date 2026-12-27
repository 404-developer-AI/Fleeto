using Fleeto.Gateway.Tls;
using Fleeto.Protocol;

namespace Fleeto.Gateway;

/// <summary>
/// Gateway settings from the <c>Gateway</c> configuration section. Kestrel endpoints are built from these values in
/// code, so <c>ASPNETCORE_URLS</c> has no effect on where the gateway listens.
/// </summary>
public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    /// <summary>Address both listeners bind to. <c>0.0.0.0</c> in the container, <c>127.0.0.1</c> locally.</summary>
    public string ListenAddress { get; set; } = "0.0.0.0";

    /// <summary>HTTPS port for enrollment and the mTLS WebSocket (8443 in the container, 7200 locally).</summary>
    public int AgentPort { get; set; } = 8443;

    /// <summary>Plain HTTP port for <c>/health</c> (8081 in the container, 5201 locally).</summary>
    public int HealthPort { get; set; } = 8081;

    /// <summary>
    /// Plain HTTP port for the browser side of the remote session relay (0.3.0; 8082 in the container, 5202 locally). The host proxy
    /// terminates TLS for the instance FQDN and passes <c>/relay/</c> here; what flows through is end-to-end encrypted.
    /// </summary>
    public int RelayPort { get; set; } = 8082;

    /// <summary>Remote session relays the gateway runs at the same time.</summary>
    public int MaxRelays { get; set; } = 2000;

    /// <summary>Remote session relays one browser address (an IPv6 address with its /64) may open per minute.</summary>
    public int RelayConnectsPerMinutePerAddress { get; set; } = 30;

    /// <summary>Relay connections that may wait at the same time for the message with their token, of all browsers together.</summary>
    public int MaxRelaysWaiting { get; set; } = 1000;

    /// <summary>The same for one IPv4 address or IPv6 /48.</summary>
    public int MaxRelaysWaitingPerLine { get; set; } = 100;

    /// <summary>How long a requester waits for fleeto-signer.</summary>
    public int SigningTimeoutSeconds { get; set; } = 30;

    /// <summary>Enrollment requests allowed per remote address (an IPv6 address with its /64) per minute.</summary>
    public int EnrollmentsPerMinutePerAddress { get; set; } = 20;

    /// <summary>
    /// Enrollments with one enrollment token per minute, whatever their addresses. Well under what fleeto-signer handles a minute for the
    /// whole instance, so a leaked token never keeps the other sites from enrolling.
    /// </summary>
    public int EnrollmentsPerMinutePerToken { get; set; } = 120;

    /// <summary>
    /// Connections on the agent port without a client certificate (enrollment, recovery, the CA) that may be open at the same time, of all
    /// callers together. A certificate that is not on the allow list (revoked, expired, of a deleted endpoint) counts as none. Agents with
    /// a valid certificate never count here, so this never keeps an agent out.
    /// </summary>
    public int MaxConnectionsWithoutCertificate { get; set; } = 1000;

    /// <summary>The same for one IPv4 address or IPv6 /48.</summary>
    public int MaxConnectionsWithoutCertificatePerLine { get; set; } = 50;

    /// <summary>
    /// How long such a connection may take new requests. The one that is running is finished; an enrollment waits up to
    /// <see cref="SigningTimeoutSeconds"/> for its answer.
    /// </summary>
    public int SecondsWithoutCertificate { get; set; } = 30;

    /// <summary>
    /// Connections one endpoint may have open at the same time with its valid certificates: agent, watchdog, remote sessions and
    /// downloads together. Far above what an endpoint needs.
    /// </summary>
    public int MaxConnectionsPerEndpoint { get; set; } = 100;

    /// <summary>
    /// What one endpoint may have stored in a day of check results, in bytes. More is acknowledged and not stored, and
    /// recorded once. An agent keeps at most 256 MiB of results during an outage, so a full backlog and a normal day fit together.
    /// </summary>
    public long MaxStoredBytesPerEndpointPerDay { get; set; } = 512L * 1024 * 1024;

    /// <summary>Remote session actions one endpoint may have recorded in a day; more are not stored, and that is recorded once.</summary>
    public int MaxRemoteActionsPerEndpointPerDay { get; set; } = 100_000;

    /// <summary>
    /// Connect, disconnect and duplicate identity events one endpoint may have recorded in a day. The online state is written always; only
    /// the event rows stop.
    /// </summary>
    public int MaxConnectionEventsPerEndpointPerDay { get; set; } = 2000;

    /// <summary>
    /// Requests for a new certificate one endpoint may make in an hour: renewals of its agent and watchdog together, and first certificates
    /// for its watchdog. A certificate is renewed about once in two months, and the agent waits an hour after a renewal that failed.
    /// </summary>
    public int MaxCertificateRequestsPerEndpointPerHour { get; set; } = 10;

    /// <summary>Heartbeat interval announced in HelloAck until a signed configuration says otherwise.</summary>
    public int HeartbeatIntervalSeconds { get; set; } = ProtocolLimits.DefaultHeartbeatSeconds;

    /// <summary>Time the agent has to send Hello after the WebSocket opens.</summary>
    public int HelloTimeoutSeconds { get; set; } = 10;

    /// <summary>Time a live session has to answer a Ping when a second connection claims the same identity.</summary>
    public int DuplicateProbeSeconds { get; set; } = 5;

    /// <summary>Messages queued for one agent before the gateway gives up on it (the agent is not reading).</summary>
    public int SendQueueCapacity { get; set; } = 256;

    /// <summary>
    /// Directory with the signed release manifest (manifest.json and manifest.json.sig) of the release the instance runs, placed by
    /// install.sh (0.2.1). Relative paths are relative to the application directory.
    /// </summary>
    public string ReleaseDirectory { get; set; } = "/app/release";

    /// <summary>Directory with the agent binaries of the image, laid out as in the manifest (windows-amd64/fleeto-agent.exe).</summary>
    public string AgentBinariesDirectory { get; set; } = "/app/agent";

    /// <summary>Agent binary downloads served at the same time; more get 503 with Retry-After.</summary>
    public int MaxConcurrentDownloads { get; set; } = 20;

    /// <summary>Downloads one endpoint may have running at the same time: its agent and its watchdog.</summary>
    public int MaxConcurrentDownloadsPerEndpoint { get; set; } = 2;

    /// <summary>After this time a download is ended, whatever was sent, so a slow reader never keeps a place.</summary>
    public int MaxDownloadMinutes { get; set; } = 30;

    /// <summary>PROXY protocol v2 from the host proxy on the agent port, so the gateway sees agent addresses.</summary>
    public ProxyProtocolOptions ProxyProtocol { get; set; } = new();

    public TimeSpan SigningTimeout => TimeSpan.FromSeconds(SigningTimeoutSeconds);
}

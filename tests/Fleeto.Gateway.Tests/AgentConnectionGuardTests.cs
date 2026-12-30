using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Fleeto.Core.Entities;
using Fleeto.Gateway.Tls;
using Fleeto.Infrastructure.Security;
using Fleeto.Testing;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// The security monitor on the agent port (0.7.0): an address an admin blocked is dropped before TLS, an automatically blocked
/// one is not (an endpoint with a valid certificate may share it), and a connection that never completes its TLS handshake
/// counts as a signal while one that does counts nothing. Enrollment, recovery and the CA refuse any block.
/// </summary>
public sealed class AgentConnectionGuardTests
{
    private static (AgentConnectionGuard Guard, SecuritySignalRecorder Signals) NewGuard(GatewayOptions? settings = null)
    {
        var list = new IpBlockList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<IpBlockList>.Instance);
        list.Load([("81.2.69.1/32", IpBlockSource.Manual, null), ("81.2.69.2/32", IpBlockSource.Automatic, null)], []);
        var signals = new SecuritySignalRecorder("gateway", new FakeTimeProvider(DateTimeOffset.UtcNow));
        var options = Options.Create(settings ?? new GatewayOptions());
        var proxy = new ProxyProtocolMiddleware(options, NullLogger<ProxyProtocolMiddleware>.Instance);
        return (new AgentConnectionGuard(list, signals, proxy, options,
            new CertificateAllowList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<CertificateAllowList>.Instance)), signals);
    }

    private static DefaultConnectionContext Connection(string address) =>
        new() { RemoteEndPoint = new IPEndPoint(IPAddress.Parse(address), 50000) };

    [Fact]
    public async Task A_manually_blocked_address_is_dropped_before_tls()
    {
        var (guard, signals) = NewGuard();
        var reached = false;
        await guard.OnConnectionAsync(Connection("81.2.69.1"), _ =>
        {
            reached = true;
            return Task.CompletedTask;
        });

        Assert.False(reached);
        Assert.Equal(1, signals.Current()[(SecuritySignalKind.Blocked, "81.2.69.1/32", null)]);
    }

    [Fact]
    public async Task An_automatically_blocked_address_reaches_tls_and_a_completed_handshake_counts_nothing()
    {
        var (guard, signals) = NewGuard();
        var reached = false;
        await guard.OnConnectionAsync(Connection("81.2.69.2"), connection =>
        {
            reached = true;
            return guard.OnSecuredAsync(connection, _ => Task.CompletedTask);
        });

        Assert.True(reached);
        Assert.Empty(signals.Current());
        Assert.True(guard.IsBlocked(IPAddress.Parse("81.2.69.2")));
        Assert.False(guard.IsBlocked(IPAddress.Parse("81.2.69.3")));
    }

    [Fact]
    public async Task A_handshake_that_never_completes_counts_as_a_signal()
    {
        var (guard, signals) = NewGuard();
        await guard.OnConnectionAsync(Connection("81.2.69.9"), _ => Task.CompletedTask);
        Assert.Equal(1, signals.Current()[(SecuritySignalKind.TlsHandshakeFailed, "81.2.69.9/32", null)]);
    }

    [Fact]
    public async Task Connections_without_a_certificate_have_a_limit_per_line_and_in_total()
    {
        var (guard, _) = NewGuard(new GatewayOptions { MaxConnectionsWithoutCertificatePerLine = 2, MaxConnectionsWithoutCertificate = 3 });
        var hold = new TaskCompletionSource();
        var reached = 0;
        Task Open(string address, X509Certificate2? certificate = null)
        {
            var connection = Connection(address);
            connection.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature { ClientCertificate = certificate });
            return guard.OnConnectionAsync(connection, c => guard.OnSecuredAsync(c, _ =>
            {
                reached++;
                return hold.Task;
            }));
        }

        // One line, whatever /64 it uses, gets two.
        var open = new List<Task> { Open("2001:db8:1:1::1"), Open("2001:db8:1:2::1"), Open("2001:db8:1:3::1") };
        Assert.Equal(2, reached);
        Assert.True(open[2].IsCompleted);

        // Three in total.
        open.AddRange([Open("81.2.69.10"), Open("81.2.69.11")]);
        Assert.Equal(3, reached);

        // While the list of certificates is not loaded yet, a certificate is not held against its caller; EndpointLimitTests has the rest.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        open.Add(Open("2001:db8:1:1::1", certificate));
        Assert.Equal(4, reached);

        hold.SetResult();
        await Task.WhenAll(open);
        await Open("2001:db8:1:1::1");
        Assert.Equal(5, reached);
    }
}

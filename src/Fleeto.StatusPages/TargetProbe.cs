using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Fleeto.StatusPages;

public enum ProbeOutcome
{
    Up,
    Down,

    /// <summary>The target leads to an address that may not be measured, or this host cannot ping. Nothing was sent, and it says nothing about the service.</summary>
    Refused,
}

/// <summary>What one measurement gives: never a header or a body.</summary>
public sealed record ProbeResult(ProbeOutcome Outcome, int? StatusCode = null, int? ResponseMilliseconds = null, DateTime? CertificateExpiresAt = null);

/// <summary>
/// Measures a target from outside, for the workers and for the status host. A target is an address a user typed, so it must not become a way
/// into the network of the one that measures: every address is judged after DNS, on the connection itself, and again on every redirect. That
/// also covers a name that resolves to another address the next time.
/// </summary>
public sealed class TargetProbe
{
    public const int MaxRedirects = 3;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly Func<IPAddress, bool> _allowed;
    private readonly string _userAgent;
    private readonly TimeSpan _timeout;

    /// <param name="allowed">Whether an address may be measured: public ones only, and never the measuring host itself.</param>
    /// <param name="userAgent">Fixed and documented, so a client can allow it in its firewall.</param>
    /// <param name="timeout">For the whole measurement, redirects included.</param>
    public TargetProbe(Func<IPAddress, bool> allowed, string userAgent, TimeSpan? timeout = null)
    {
        _allowed = allowed;
        _userAgent = userAgent;
        _timeout = timeout ?? Timeout;
    }

    /// <summary>Throws only when <paramref name="cancellationToken"/> is cancelled; a target that does not answer is down.</summary>
    public async Task<ProbeResult> MeasureAsync(MeasuringTarget target, CancellationToken cancellationToken)
    {
        if (!StatusMessageRules.IsTarget(target))
        {
            return new ProbeResult(ProbeOutcome.Refused);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            return target.Kind switch
            {
                TargetKind.Http => await HttpAsync(new Uri(target.Address), limit.Token),
                TargetKind.Tcp => await TcpAsync(target.Address, target.Port!.Value, limit.Token),
                _ => await PingAsync(target.Address, limit.Token),
            };
        }
        catch (Exception ex) when (Find<RefusedAddressException>(ex) is not null)
        {
            return new ProbeResult(ProbeOutcome.Refused);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is OperationCanceledException or HttpRequestException or SocketException or IOException or PingException)
        {
            return new ProbeResult(ProbeOutcome.Down);
        }
    }

    private async Task<ProbeResult> HttpAsync(Uri address, CancellationToken cancellationToken)
    {
        DateTime? expires = null;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseHeadersLength = 64,
            ConnectCallback = async (context, token) =>
                new NetworkStream(await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token), ownsSocket: true),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (certificate is X509Certificate2 leaf)
                    {
                        expires = leaf.NotAfter.ToUniversalTime();
                    }

                    return errors == SslPolicyErrors.None;
                },
            },
        };
        using var client = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var watch = Stopwatch.StartNew();
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
            {
                return new ProbeResult(status < 400 ? ProbeOutcome.Up : ProbeOutcome.Down, status, (int)watch.ElapsedMilliseconds, expires);
            }

            // The site chooses the Location, so it can be one that does not combine into an address.
            if (redirects == MaxRedirects || !Uri.TryCreate(address, location, out var next))
            {
                return new ProbeResult(ProbeOutcome.Down, status, (int)watch.ElapsedMilliseconds, expires);
            }

            if (!StatusMessageRules.IsTarget(new MeasuringTarget { Id = Guid.Empty, Kind = TargetKind.Http, Address = next.AbsoluteUri }))
            {
                return new ProbeResult(ProbeOutcome.Refused);
            }

            address = next;
        }
    }

    private async Task<ProbeResult> TcpAsync(string host, int port, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        using var socket = await ConnectAsync(host, port, cancellationToken);
        return new ProbeResult(ProbeOutcome.Up, ResponseMilliseconds: (int)watch.ElapsedMilliseconds);
    }

    private async Task<ProbeResult> PingAsync(string host, CancellationToken cancellationToken)
    {
        // The address that was judged is the one that is pinged: never the name again.
        var address = (await ResolveAsync(host, cancellationToken)).OrderBy(a => a.AddressFamily).First();
        if (OperatingSystem.IsLinux())
        {
            return await EchoAsync(address, cancellationToken);
        }

        using var ping = new Ping();
        var reply = await ping.SendPingAsync(address, _timeout, cancellationToken: cancellationToken);
        return reply.Status == IPStatus.Success
            ? new ProbeResult(ProbeOutcome.Up, ResponseMilliseconds: (int)reply.RoundtripTime)
            : new ProbeResult(ProbeOutcome.Down);
    }

    /// <summary>
    /// One echo over a datagram socket, which Linux allows without privileges (net.ipv4.ping_group_range, on in a container). .NET itself
    /// needs a raw socket or the ping command, and a container without privileges has neither. The kernel fills in the identifier and
    /// the checksum, and delivers only answers to this socket.
    /// </summary>
    private static async Task<ProbeResult> EchoAsync(IPAddress address, CancellationToken cancellationToken)
    {
        var version6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        Socket socket;
        try
        {
            socket = new Socket(address.AddressFamily, SocketType.Dgram, version6 ? ProtocolType.IcmpV6 : ProtocolType.Icmp);
        }
        catch (SocketException)
        {
            // This host may not ping: that is not a service that is down.
            return new ProbeResult(ProbeOutcome.Refused);
        }

        using (socket)
        {
            var sequence = (byte)Random.Shared.Next(1, 256);
            byte[] echo = [(byte)(version6 ? 128 : 8), 0, 0, 0, 0, 0, 0, sequence, .. "status monitor"u8];
            await socket.ConnectAsync(new IPEndPoint(address, 0), cancellationToken);
            var watch = Stopwatch.StartNew();
            await socket.SendAsync(echo, cancellationToken);
            var answer = new byte[256];
            while (true)
            {
                var length = await socket.ReceiveAsync(answer, cancellationToken);
                if (length >= 8 && answer[0] == (version6 ? 129 : 0) && answer[7] == sequence)
                {
                    return new ProbeResult(ProbeOutcome.Up, ResponseMilliseconds: (int)watch.ElapsedMilliseconds);
                }
            }
        }
    }

    private async Task<Socket> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        var addresses = await ResolveAsync(host, cancellationToken);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The addresses that may be measured. A name that also resolves to others is measured on the allowed ones only.</summary>
    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        var allowed = addresses.Where(_allowed).ToArray();
        return allowed.Length > 0 ? allowed
            : addresses.Length == 0 ? throw new SocketException((int)SocketError.HostNotFound)
            : throw new RefusedAddressException();
    }

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is T found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class RefusedAddressException() : Exception("The address may not be measured.");
}

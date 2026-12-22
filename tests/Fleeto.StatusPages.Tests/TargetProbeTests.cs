using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Fleeto.StatusPages.Tests;

/// <summary>Against a small server on the loopback address, which only these tests allow.</summary>
public class TargetProbeTests
{
    private static readonly TargetProbe Loopback = new(IPAddress.IsLoopback, "status-test/1", TimeSpan.FromSeconds(5));

    private static MeasuringTarget Http(string address) => new() { Id = Guid.NewGuid(), Kind = TargetKind.Http, Address = address };

    private static MeasuringTarget Tcp(string host, int port) => new() { Id = Guid.NewGuid(), Kind = TargetKind.Tcp, Address = host, Port = port };

    /// <summary>Answers every request with what <paramref name="answer"/> gives for its path, and counts the connections.</summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _connections;

        public Server(Func<string, string> answer)
        {
            _listener.Start();
            _loop = RunAsync(answer);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public string LastRequest { get; private set; } = "";

        private async Task RunAsync(Func<string, string> answer)
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        continue;
                    }

                    LastRequest = Encoding.ASCII.GetString(buffer, 0, read);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(answer(LastRequest.Split(' ')[1])), _stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
            {
                // The test ended.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }

    private static string Answer(int status, string headers = "") => $"HTTP/1.1 {status} X\r\n{headers}Content-Length: 0\r\nConnection: close\r\n\r\n";

    [Theory]
    [InlineData(200, ProbeOutcome.Up)]
    [InlineData(404, ProbeOutcome.Down)]
    [InlineData(503, ProbeOutcome.Down)]
    public async Task A_web_site_is_judged_by_its_status_code(int status, ProbeOutcome expected)
    {
        await using var server = new Server(_ => Answer(status));
        var result = await Loopback.MeasureAsync(Http($"http://127.0.0.1:{server.Port}/"), CancellationToken.None);
        Assert.Equal((expected, status), (result.Outcome, result.StatusCode));
        Assert.NotNull(result.ResponseMilliseconds);
        Assert.Contains("User-Agent: status-test/1", server.LastRequest);
    }

    [Fact]
    public async Task At_most_three_redirects_are_followed()
    {
        await using var server = new Server(path => path == "/0" ? Answer(200) : Answer(302, $"Location: /{int.Parse(path[1..]) - 1}\r\n"));
        Assert.Equal(ProbeOutcome.Up, (await Loopback.MeasureAsync(Http($"http://127.0.0.1:{server.Port}/3"), CancellationToken.None)).Outcome);
        Assert.Equal(ProbeOutcome.Down, (await Loopback.MeasureAsync(Http($"http://127.0.0.1:{server.Port}/4"), CancellationToken.None)).Outcome);
    }

    [Theory]
    [InlineData("http://10.0.0.1/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("file:///etc/passwd")]
    public async Task A_redirect_to_an_address_that_is_not_allowed_is_refused(string location)
    {
        await using var server = new Server(_ => Answer(302, $"Location: {location}\r\n"));
        var result = await Loopback.MeasureAsync(Http($"http://127.0.0.1:{server.Port}/"), CancellationToken.None);
        Assert.Equal(new ProbeResult(ProbeOutcome.Refused), result);
    }

    [Theory]
    [InlineData("//a:99999/")]
    [InlineData("//[/")]
    [InlineData("//:80/")]
    public async Task A_redirect_to_an_address_that_cannot_be_read_is_down(string location)
    {
        await using var server = new Server(_ => Answer(302, $"Location: {location}\r\n"));
        var result = await Loopback.MeasureAsync(Http($"http://127.0.0.1:{server.Port}/"), CancellationToken.None);
        Assert.Equal(ProbeOutcome.Down, result.Outcome);
    }

    [Fact]
    public async Task Nothing_is_sent_to_an_address_that_is_not_allowed()
    {
        await using var server = new Server(_ => Answer(200));
        var nothing = new TargetProbe(_ => false, "status-test/1", TimeSpan.FromSeconds(5));
        foreach (var host in new[] { "127.0.0.1", "localhost" })
        {
            Assert.Equal(ProbeOutcome.Refused, (await nothing.MeasureAsync(Http($"http://{host}:{server.Port}/"), CancellationToken.None)).Outcome);
        }

        Assert.Equal(ProbeOutcome.Refused, (await nothing.MeasureAsync(Tcp("127.0.0.1", server.Port), CancellationToken.None)).Outcome);
        Assert.Equal(0, server.Connections);
    }

    [Fact]
    public async Task A_port_is_up_while_something_listens_on_it()
    {
        int port;
        await using (var server = new Server(_ => Answer(200)))
        {
            port = server.Port;
            Assert.Equal(ProbeOutcome.Up, (await Loopback.MeasureAsync(Tcp("127.0.0.1", port), CancellationToken.None)).Outcome);
        }

        Assert.Equal(ProbeOutcome.Down, (await Loopback.MeasureAsync(Tcp("127.0.0.1", port), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task A_line_is_pinged_without_privileges_and_never_called_down_where_pinging_is_not_allowed()
    {
        var result = await Loopback.MeasureAsync(new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "127.0.0.1" }, CancellationToken.None);
        Assert.NotEqual(ProbeOutcome.Down, result.Outcome);
    }

    [Fact]
    public async Task A_web_site_that_never_answers_is_down_and_a_stop_is_not_a_measurement()
    {
        // Accepts connections in its backlog and never answers.
        using var silent = new Socket(SocketType.Stream, ProtocolType.Tcp);
        silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        silent.Listen(5);
        var target = Http($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndPoint!).Port}/");

        var impatient = new TargetProbe(IPAddress.IsLoopback, "status-test/1", TimeSpan.FromMilliseconds(300));
        Assert.Equal(new ProbeResult(ProbeOutcome.Down), await impatient.MeasureAsync(target, CancellationToken.None));

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Loopback.MeasureAsync(target, stop.Token));
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Fleeto.StatusPages;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Fleeto.LoadTest;

/// <summary>
/// A rush of visitors on the status host (0.9.0, MD-Files/STATUS-PAGES.md): starts one of its own in a temporary folder, fills a page with as
/// many components, days and events as a large client has, and lets visitors with an address of their own open it while new snapshots keep
/// arriving. Usage: <c>Fleeto.LoadTest status-host --dll &lt;path of status-host.dll&gt; [--connections 200] [--seconds 30]</c>.
/// </summary>
internal static class StatusHostScenario
{
    private const string Fqdn = "status.example.net";
    private const string Domain = "uptime.example.be";
    private const string PagePath = "client-abcdefghijklmnopqrstuvwxyz";

    public static async Task<int> RunAsync(string[] args)
    {
        var dll = Option(args, "--dll") ?? throw new ArgumentException("--dll is required: the path of a Release build of status-host.dll.");
        var connections = int.Parse(Option(args, "--connections") ?? "200", CultureInfo.InvariantCulture);
        var seconds = int.Parse(Option(args, "--seconds") ?? "30", CultureInfo.InvariantCulture);
        var folder = Directory.CreateTempSubdirectory("status-host-load-").FullName;
        var port = FreePort();
        var instance = Guid.NewGuid();
        var key = new Ed25519PrivateKeyParameters(new SecureRandom());
        var instances = Directory.CreateDirectory(Path.Combine(folder, "instances")).FullName;
        await File.WriteAllTextAsync(Path.Combine(instances, $"{instance:D}.json"), JsonSerializer.Serialize(new
        {
            instanceId = instance, publicKey = Convert.ToBase64String(key.GeneratePublicKey().GetEncoded()), domains = new[] { Domain }
        }));

        var start = new ProcessStartInfo("dotnet", [dll]) { UseShellExecute = false, RedirectStandardOutput = true };
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        start.Environment["StatusHost__Fqdn"] = Fqdn;
        start.Environment["StatusHost__InstancesPath"] = instances;
        start.Environment["StatusHost__DataPath"] = Path.Combine(folder, "data");
        // The visitors come through a proxy on this computer, each with an address of its own, as behind Caddy.
        start.Environment["StatusHost__TrustedProxy"] = "127.0.0.1";
        using var host = Process.Start(start)!;
        host.OutputDataReceived += (_, _) => { };
        host.BeginOutputReadLine();
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = connections + 1, UseProxy = false, UseCookies = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30)
            };
            await WaitAsync(http, host);
            await SendAsync(http, instance, key.GetEncoded(), 0);

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var samples = new List<double>[connections];
            var failures = 0;
            long bytes = 0;
            var snapshots = 0;
            var visitors = Enumerable.Range(0, connections).Select(i => Task.Run(async () =>
            {
                var mine = samples[i] = [];
                for (var n = 0; !stop.IsCancellationRequested; n++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, "/" + PagePath) { Headers = { Host = Domain } };
                    var address = (i * 100_000) + (n / 2);
                    request.Headers.Add("X-Forwarded-For", $"{20 + ((address >> 24) & 63)}.{(address >> 16) & 255}.{(address >> 8) & 255}.{address & 255}");
                    var watch = Stopwatch.GetTimestamp();
                    try
                    {
                        using var response = await http.SendAsync(request);
                        var body = await response.Content.ReadAsByteArrayAsync();
                        if (response.StatusCode != HttpStatusCode.OK || body.Length == 0)
                        {
                            Interlocked.Increment(ref failures);
                        }

                        Interlocked.Add(ref bytes, body.Length);
                        mine.Add(Stopwatch.GetElapsedTime(watch).TotalMilliseconds);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            })).ToList();
            while (!stop.IsCancellationRequested)
            {
                await SendAsync(http, instance, key.GetEncoded(), ++snapshots);
                await Task.Delay(TimeSpan.FromSeconds(5), stop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
            }

            await Task.WhenAll(visitors);
            host.Refresh();
            var all = samples.SelectMany(s => s).Order().ToArray();
            string At(double part) => all.Length == 0 ? "-" : all[(int)((all.Length - 1) * part)].ToString("F1", CultureInfo.InvariantCulture);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{all.Length} pages in {seconds} s over {connections} connections ({all.Length / seconds} a second, {bytes / Math.Max(1, all.Length) / 1024} KB each), {snapshots} snapshots meanwhile"));
            Console.WriteLine($"ms: p50 {At(0.5)}, p95 {At(0.95)}, p99 {At(0.99)}, max {At(1)}; failed {failures}; memory of the status host {host.WorkingSet64 / 1024 / 1024} MB");
            return failures == 0 && all.Length > 0 ? 0 : 1;
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill();
                await host.WaitForExitAsync();
            }

            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task SendAsync(HttpClient http, Guid instance, byte[] key, int round)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var (content, hash) = StatusProtocol.Pack(new PageContent
        {
            Language = PageLanguage.Dutch,
            TimeZone = "Europe/Brussels",
            Title = $"Services {round}",
            Look = new PageLook { Name = "Example", Accent = "#0f766e" },
            Components = [.. Enumerable.Range(0, StatusProtocol.MaxComponents).Select(i => new PageComponent
            {
                Id = Guid.NewGuid(), Name = $"Component {i}", Status = i == round % 50 ? ComponentStatus.Down : ComponentStatus.Working, UptimePercent = 99.95m,
                Days = [.. Enumerable.Range(0, StatusProtocol.MaxDays).Select(d => new ComponentDay { Day = today.AddDays(d - StatusProtocol.MaxDays + 1), Working = 86_000, Down = 400 })]
            })]
        });
        var body = StatusProtocol.Serialize(new StatusMessage
        {
            Format = StatusProtocol.Format, InstanceId = instance, SentAt = DateTime.UtcNow, Kind = StatusMessageKind.Snapshot,
            Pages = [new PageEntry { Id = instance, Host = Domain, Path = PagePath, Hash = hash, Content = content }]
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, StatusProtocol.MessagePath) { Content = new ByteArrayContent(body), Headers = { Host = Fqdn } };
        request.Headers.Add(StatusProtocol.InstanceHeader, instance.ToString());
        request.Headers.Add(StatusProtocol.SignatureHeader, Convert.ToBase64String(StatusProtocol.Sign(key, body)));
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"The status host refused a snapshot: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }

    private static async Task WaitAsync(HttpClient http, Process host)
    {
        for (var i = 0; i < 100 && !host.HasExited; i++)
        {
            try
            {
                if ((await http.GetAsync("/health")).IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(200);
        }

        throw new InvalidOperationException("The status host did not start.");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string? Option(string[] args, string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
}

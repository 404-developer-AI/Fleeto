using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Components;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;
/// <summary>
/// An anonymous caller cannot make web hold a large body: the pages of Fleeto on a real Kestrel, because the test server does not
/// enforce the limits of a request.
/// </summary>
public sealed class WebRequestLimitsTests : IAsyncLifetime
{
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            WebRequestLimits.Configure(options);
        });
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthorization();
        _app.UseAntiforgery();
        _app.MapRazorComponents<App>().AddInteractiveServerRenderMode().WithCircuitMessageLimit();
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    /// <summary>Posts a form to the sign-in page, keeps the last byte back and returns the status line, or null while web waits for more.</summary>
    private async Task<string?> PostUnfinishedAsync(int length, bool chunked)
    {
        var port = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var size = chunked ? "Transfer-Encoding: chunked" : $"Content-Length: {length}";
        var sent = new string('a', length - 1);
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("POST /account/login HTTP/1.1\r\nHost: localhost\r\n" +
                $"Content-Type: application/x-www-form-urlencoded\r\n{size}\r\n\r\n{(chunked ? $"{length:x}\r\n" : "")}{sent}"));
        }
        catch (IOException)
        {
            // Refused and closed while the form was still being sent.
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var buffer = new byte[1024];
        try
        {
            var read = await stream.ReadAsync(buffer, limit.Token);
            return Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException)
        {
            return "closed";
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_large_form_is_refused_without_waiting_for_the_rest_of_it(bool chunked)
    {
        // Control: web waits for the rest of a form of an ordinary size.
        Assert.Null(await PostUnfinishedAsync(2_000, chunked));

        var answer = await PostUnfinishedAsync(1_000_000, chunked);
        Assert.NotNull(answer);
        Assert.True(answer == "closed" || answer.StartsWith("HTTP/1.1 4", StringComparison.Ordinal), answer);
    }

    [Fact]
    public void The_connection_of_a_page_still_takes_a_message_of_its_own_limit()
    {
        // Without WebSockets a browser posts its messages, a script of 256 KB included.
        var circuit = _app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.Trim('/') == "_blazor").ToList();
        Assert.NotEmpty(circuit);
        Assert.All(circuit, e => Assert.Equal(CircuitLimits.MaxReceiveMessageBytes, e.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize));
    }
}

using System.Net;
using System.Net.Http.Headers;
using Fleeto.StatusPages;

namespace Fleeto.Workers.StatusPages;

/// <summary>The status host did not accept a message or could not be reached. The text says what to do and holds nothing secret.</summary>
/// <param name="message">The text for instance health.</param>
/// <param name="inner">What went wrong underneath.</param>
/// <param name="answer">What the status host answered, or null when there was no answer.</param>
public sealed class StatusHostException(string message, Exception? inner = null, HttpStatusCode? answer = null) : Exception(message, inner)
{
    public HttpStatusCode? Answer { get; } = answer;
}

/// <summary>Sends one signed message to the status host and reads its answer, which is untrusted input (STATUS-PAGES.md §3).</summary>
public sealed class StatusHostClient : IDisposable
{
    private readonly HttpClient _http;

    public StatusHostClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    /// <exception cref="StatusHostException">With a text for instance health.</exception>
    public async Task<StatusAnswer> SendAsync(string fqdn, StatusMessage message, byte[] privateKey, CancellationToken cancellationToken)
    {
        var body = StatusProtocol.Serialize(message with { Recipient = fqdn });
        using var request = new HttpRequestMessage(HttpMethod.Post, new UriBuilder(Uri.UriSchemeHttps, fqdn) { Path = StatusProtocol.MessagePath }.Uri)
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add(StatusProtocol.InstanceHeader, message.InstanceId.ToString());
        request.Headers.Add(StatusProtocol.SignatureHeader, Convert.ToBase64String(StatusProtocol.Sign(privateKey, body)));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new StatusHostException(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => "The status host does not know this instance. Link the instance with the line on the status host settings.",
                    HttpStatusCode.Unauthorized => "The status host refused the signature. Link the instance again with the line on the status host settings.",
                    HttpStatusCode.BadRequest => "The status host refused the message. Check that the domain is linked and that both clocks are right.",
                    HttpStatusCode.RequestEntityTooLarge => "The status pages take more room than the status host has for this instance. Use a smaller logo, or take pages offline that nobody uses.",
                    _ => $"The status host answered {(int)response.StatusCode}. Fleeto keeps trying."
                }, answer: response.StatusCode);
            }

            return StatusProtocol.Deserialize<StatusAnswer>(await ReadAsync(response, cancellationToken))
                ?? throw new StatusHostException("The answer of the status host cannot be read. Check its version.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new StatusHostException("The status host cannot be reached. Fleeto keeps trying.", ex);
        }
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // The timeout of the client does not cover a body that is read afterwards.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, limit.Token)) > 0)
        {
            if (buffer.Length + read > StatusProtocol.MaxAnswerBytes)
            {
                throw new StatusHostException("The answer of the status host is too large. Check its version.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    public void Dispose() => _http.Dispose();
}

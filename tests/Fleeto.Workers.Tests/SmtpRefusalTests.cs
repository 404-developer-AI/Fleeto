using System.Net;
using System.Net.Sockets;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Settings;
using Fleeto.Workers.Email;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// What the answer of a mail server means: only a definite refusal of the recipient ends an email. A refused sender is about the settings and
/// every email, so it is tried again and pauses delivery, and a busy mailbox is tried again without holding up the others.
/// </summary>
public sealed class SmtpRefusalTests
{
    [Theory]
    [InlineData("550 5.7.1 sender not allowed", null, false, false, "refused the sender")]
    [InlineData("553 5.7.1 sender not owned by user", null, false, false, "refused the sender")]
    [InlineData("451 4.3.0 try later", null, false, false, "refused the sender")]
    [InlineData(null, "550 5.1.1 no such user", true, false, "refused the recipient")]
    [InlineData(null, "553 5.1.3 bad address", true, false, "refused the recipient")]
    [InlineData(null, "450 4.2.0 greylisted", false, true, "at the moment")]
    [InlineData(null, "452 4.2.2 mailbox full", false, true, "at the moment")]
    [InlineData(null, "421 4.7.0 closing", false, false, null)]
    public async Task Only_a_definite_refusal_of_the_recipient_is_permanent(string? mail, string? rcpt, bool permanent, bool recipientOnly, string? text)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeAsync(listener, mail ?? "250 ok", rcpt ?? "250 ok");
        var settings = new SmtpSettings
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Security = SmtpSecurity.None, FromName = "Fleeto",
            FromAddress = "fleeto@example.com"
        };

        await using (var session = new SmtpEmailSession(settings, TimeSpan.FromSeconds(10), NullLogger.Instance))
        {
            var failure = await Assert.ThrowsAsync<EmailDeliveryException>(() => session.SendAsync(
                new OutboxEmail { Id = Guid.NewGuid(), ToAddress = "ops@example.com", Subject = "s", HtmlBody = "<p>x</p>", TextBody = "x" }, CancellationToken.None));
            Assert.Equal((permanent, recipientOnly), (failure.IsPermanent, failure.RecipientOnly));
            Assert.Contains(text ?? string.Empty, failure.Message);
        }

        listener.Stop();
        await server;
    }

    [Theory]
    [InlineData("554 5.6.0 message content rejected", true, false)]
    [InlineData("552 5.3.4 message too big", true, false)]
    [InlineData("550 5.7.1 sending quota exceeded", false, true)]
    [InlineData("554 transaction failed", false, true)]
    public async Task A_refusal_after_the_message_is_about_its_content_only_when_the_server_says_so(string answer, bool content, bool suspected)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeAsync(listener, "250 ok", "250 ok", answer);
        var settings = new SmtpSettings
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Security = SmtpSecurity.None, FromName = "Fleeto",
            FromAddress = "fleeto@example.com"
        };
        await using (var session = new SmtpEmailSession(settings, TimeSpan.FromSeconds(10), NullLogger.Instance))
        {
            var failure = await Assert.ThrowsAsync<EmailDeliveryException>(() => session.SendAsync(
                new OutboxEmail { Id = Guid.NewGuid(), ToAddress = "ops@example.com", Subject = "s", HtmlBody = "<p>x</p>", TextBody = "x" }, CancellationToken.None));
            Assert.Equal((content, suspected), (failure.ContentRefused, failure.ContentSuspected));
            Assert.Equal(content, failure.IsPermanent);
        }

        listener.Stop();
        await server;
    }

    private static async Task ServeAsync(TcpListener listener, string mail, string rcpt, string data = "250 ok")
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 test");
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line == "DATA")
                {
                    await writer.WriteLineAsync("354 go on");
                    while (await reader.ReadLineAsync() is { } text && text != ".")
                    {
                    }

                    await writer.WriteLineAsync(data);
                    continue;
                }

                await writer.WriteLineAsync(line.Split(' ', ':')[0].ToUpperInvariant() switch
                {
                    "MAIL" => mail,
                    "RCPT" => rcpt,
                    "QUIT" => "221 bye",
                    _ => "250 ok"
                });
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
        }
    }
}

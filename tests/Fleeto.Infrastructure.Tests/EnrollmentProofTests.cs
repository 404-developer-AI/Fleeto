using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Fleeto.Testing;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Tests;

/// <summary>The second format of enrollment tokens, and the end of the first one for deployment tokens.</summary>
public sealed class EnrollmentProofTests
{
    /// <summary>The same values are in request_test.go of the agent, so both sides provably derive the same key and sign the same bytes.</summary>
    [Fact]
    public void The_key_of_a_token_and_the_enrollment_message_are_those_of_the_agent()
    {
        var publicKey = Convert.FromHexString("70819caea76ddff5e6d19a230e6eb6fbcb79697e662567b0e3eebb4d26a2d21a");
        const string token = "fet2_0123456789abcdef0123456789abcdef_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8"; // gitleaks:allow (test value, never a real token)
        var request = EnrollmentTokens.Sign(token, new Protocol.Agent.V1.EnrollSignedRequest { Hostname = "WS-1" });
        Assert.True(Ed25519.Verify(publicKey, SignatureContexts.EnrollRequest, request.SignedRequest.ToByteArray(), request.TokenSignature.ToByteArray()));

        var at = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc).AddTicks(1234567));
        var message = InternalCertificateAuthority.EnrollmentMessage(Guid.Parse("6f1d3c1e-5a4b-4f7e-9a31-2b8f0c1d2e3f"),
            Guid.Parse("0b6a4e2c-1d3f-4a5b-8c7d-9e0f1a2b3c4d"), "certificate"u8.ToArray(), at, 42);
        Assert.Equal(
            "666c6565746f2d656e726f6c6c6d656e742d76310036663164336331652d356134622d346637652d396133312d326238663063316432653366003062" +
            "3661346532632d316433662d346135622d386337642d3965306631613262336334640003d66dd08835c1ca3f128cceacd1f31ac94163096b20f445ae" +
            "84285bc0832d72000000006b2f902000000000075bccbc000000000000002a", Convert.ToHexStringLower(message));
    }

    [Fact]
    public async Task Deployment_tokens_of_the_first_format_get_30_days_once_and_the_others_keep_their_expiry()
    {
        await using var database = await TestDatabase.CreateAsync("enrollment_proof");
        var client = await database.CreateClientAsync();
        var site = await database.CreateSiteAsync(client.Id);
        var old = (await database.CreateDeploymentTokenAsync(site, firstFormat: true)).Row.Id;
        var year = (await database.CreateDeploymentTokenAsync(site, lifetime: EndpointApprovalRules.DeploymentLifetime, firstFormat: true)).Row.Id;
        var soon = (await database.CreateDeploymentTokenAsync(site, lifetime: TimeSpan.FromDays(2), firstFormat: true)).Row.Id;
        var current = (await database.CreateDeploymentTokenAsync(site)).Row.Id;
        await using var db = database.DbFactory.CreateSystem();
        async Task<DateTime?> ExpiresAsync(Guid id) => (await db.EnrollmentTokens.AsNoTracking().SingleAsync(t => t.Id == id)).ExpiresAt;
        var soonBefore = await ExpiresAsync(soon);
        var now = new DateTime(2027, 1, 5, 8, 0, 0, DateTimeKind.Utc);

        await InstanceInitializer.LimitFirstFormatTokensAsync(db, now, CancellationToken.None);
        await InstanceInitializer.LimitFirstFormatTokensAsync(db, now.AddDays(10), CancellationToken.None);

        Assert.Equal(now.AddDays(30), await ExpiresAsync(old));
        Assert.Equal(now.AddDays(30), await ExpiresAsync(year));
        Assert.Equal(soonBefore, await ExpiresAsync(soon));
        Assert.Null(await ExpiresAsync(current));
    }
}

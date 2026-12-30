using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Fleeto.Gateway.Tls;

namespace Fleeto.Gateway.Tests;

/// <summary>When the gateway asks for a new server certificate, also after its clock was set.</summary>
public sealed class ServerCertificateTests
{
    [Fact]
    public void A_certificate_is_replaced_in_time_and_as_soon_as_the_clock_says_that_it_is_not_valid()
    {
        var issued = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        using var certificate = Create(issued);

        Assert.True(GatewayCertificateProvider.NeedsNew(null, issued));
        Assert.False(GatewayCertificateProvider.NeedsNew(certificate, issued));
        Assert.False(GatewayCertificateProvider.NeedsNew(certificate, issued.AddHours(11)));
        Assert.True(GatewayCertificateProvider.NeedsNew(certificate, issued.AddHours(12)));
        Assert.True(GatewayCertificateProvider.NeedsNew(certificate, issued.AddDays(2)));

        // The clock ran ahead when it was issued and is right again: agents refuse a certificate that is not valid yet.
        Assert.True(GatewayCertificateProvider.NeedsNew(certificate, issued.AddHours(-1)));
        Assert.True(GatewayCertificateProvider.NeedsNew(certificate, issued.AddDays(-30)));
    }

    private static ServerCertificate Create(DateTime issued)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var certificate = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256).CreateSelfSigned(issued.AddMinutes(-5), issued.AddHours(24));
        return new ServerCertificate(certificate, key, SslStreamCertificateContext.Create(certificate, null, offline: true), issued.AddMinutes(-5),
            issued.AddHours(24), issued);
    }
}

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Fleeto.StatusPages;

/// <summary>
/// How the certificate of a web site or receiver somebody else chose is judged. A certificate can name addresses where its issuer and its
/// revocation list are, and the system would request them itself, past the rule on which addresses may be connected to. So nothing is
/// requested: a server has to send its intermediate certificates along, as every browser expects.
/// </summary>
public static class OutboundCertificates
{
    public static SslClientAuthenticationOptions Options(RemoteCertificateValidationCallback? validate = null) => new()
    {
        CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        RemoteCertificateValidationCallback = validate
    };
}

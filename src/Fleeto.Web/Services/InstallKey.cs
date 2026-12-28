using System.Security.Cryptography;
using Fleeto.Infrastructure.Licensing;

namespace Fleeto.Web.Services;

/// <summary>
/// The public half of the install key (RSA 3072): install commands and Intune packages carry it, and start the agent they downloaded only
/// when the release manifest that lists its SHA-256 has a signature of this key (PKCS#1 v1.5 with SHA-256, <c>manifest.json.installsig</c>).
/// Not the ed25519 release key, because neither Windows PowerShell 5.1 nor an older openssl can check that one.
/// </summary>
public sealed class InstallKey
{
    public const int KeyBits = 3072;

    private InstallKey(byte[] modulus, byte[] publicKeyInfo)
    {
        ModulusHex = Convert.ToHexStringLower(modulus);
        PublicKeyInfo = Convert.ToBase64String(publicKeyInfo);
    }

    /// <summary>The modulus in hexadecimal. The exponent is always 65537.</summary>
    public string ModulusHex { get; }

    /// <summary>Base64 of the DER SubjectPublicKeyInfo.</summary>
    public string PublicKeyInfo { get; }

    /// <summary>The key compiled into this build, or null in a build without one. Throws <see cref="FormatException"/> for an unusable key.</summary>
    public static InstallKey? OfThisBuild() => Parse(TrustedKeys.InstallKey);

    /// <summary>Reads a key; null only when there is none. A value that is no RSA 3072 key with exponent 65537 throws.</summary>
    public static InstallKey? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            var der = Convert.FromBase64String(value.Trim());
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(der, out var read);
            var parameters = rsa.ExportParameters(false);
            if (read == der.Length && rsa.KeySize == KeyBits && parameters.Exponent is [1, 0, 1])
            {
                return new InstallKey(parameters.Modulus!, der);
            }
        }
        catch (CryptographicException ex)
        {
            throw new FormatException("The install key is not a public key.", ex);
        }

        throw new FormatException($"The install key is not an RSA key of {KeyBits} bits with exponent 65537.");
    }
}

using System.Security.Cryptography;
using System.Text;

namespace Fleeto.Infrastructure.Security;

/// <summary>
/// The key of fleeto-web (0.9.1), mounted in that container alone. It seals what proves the second factor of a user: the key of the
/// authenticator app and the recovery codes. The workers hold the root key and can read a backup of the whole database, so a data key
/// under the root key would not keep these from them.
/// </summary>
public sealed class WebKey
{
    /// <summary>Starts every value sealed with this key, which tells it apart from one sealed or hashed before 0.9.1.</summary>
    public const string Prefix = "w1:";

    private readonly byte[] _key;

    public WebKey(byte[] key)
    {
        if (key.Length != AesGcmBox.KeySize)
        {
            throw new ArgumentException("The web key must be 32 bytes.", nameof(key));
        }

        _key = key;
    }

    public static bool IsSealed(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Encrypts a value; <paramref name="context"/> binds it to its row, e.g. "RecoveryCodes|&lt;user id&gt;".</summary>
    public string Seal(string plaintext, string context) =>
        Prefix + Convert.ToBase64String(AesGcmBox.Seal(_key, Encoding.UTF8.GetBytes(plaintext), AssociatedData(context)));

    public string Open(string value, string context) => IsSealed(value)
        ? Encoding.UTF8.GetString(AesGcmBox.Open(_key, Convert.FromBase64String(value[Prefix.Length..]), AssociatedData(context)))
        : throw new CryptographicException("The value is not sealed with the web key.");

    private static byte[] AssociatedData(string context) => Encoding.UTF8.GetBytes("fleeto-web|" + context);
}

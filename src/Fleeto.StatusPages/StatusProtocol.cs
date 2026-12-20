using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Fleeto.StatusPages;

/// <summary>Constants and limits of the format. A limit is part of the format: both sides refuse what exceeds it.</summary>
public static class StatusProtocol
{
    public const int Format = 1;

    /// <summary>
    /// The version of the status host that belongs to this build: that of Fleeto.StatusHost.csproj (a test keeps them equal). Fleeto says
    /// when a status host is older.
    /// </summary>
    public const string HostVersion = "0.1.2";
    public const string MessagePath = "/v1/messages";
    public const string InstanceHeader = "X-Status-Instance";
    public const string SignatureHeader = "X-Status-Signature";
    public const string SignatureContext = "fleeto-status-message-v1";

    public const int MaxMessageBytes = 16 * 1024 * 1024;
    public const int MaxAnswerBytes = 8 * 1024 * 1024;
    public const int MaxPages = 2000;
    public const int MaxContentCharacters = 1024 * 1024;
    public const int MaxComponents = 50;
    public const int MaxDays = 90;
    public const int MaxEvents = 200;
    public const int MaxTextsPerEvent = 50;
    public const int MaxTargets = 200;
    public const int MaxMeasurements = 20_000;
    public const int MaxTitle = 120;
    public const int MaxName = 80;
    public const int MaxText = 2000;
    /// <summary>The logo travels with the content of every page, so it is small.</summary>
    public const int MaxLogoBytes = 48 * 1024;

    public static readonly TimeSpan MaxClockDifference = TimeSpan.FromMinutes(5);

    /// <summary>An announced update that lasts longer is an outage of the monitoring.</summary>
    public static readonly TimeSpan MaxAnnouncedUpdate = TimeSpan.FromHours(2);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    /// <summary>Null when the bytes are not valid JSON of this type. Unknown fields are ignored on purpose.</summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(utf8, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The content as it travels, with its hash.</summary>
    public static (string Content, string Hash) Pack(PageContent content)
    {
        var bytes = Serialize(content);
        return (Encoding.UTF8.GetString(bytes), Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    public static string HashOf(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public static byte[] Sign(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> body)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(privateKey.ToArray()));
        var message = WithContext(body);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> body, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64)
        {
            return false;
        }

        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey.ToArray()));
            var message = WithContext(body);
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // The same construction as Fleeto.Infrastructure.Security.Ed25519: context || 0x00 || payload.
    private static byte[] WithContext(ReadOnlySpan<byte> body)
    {
        var context = Encoding.ASCII.GetBytes(SignatureContext);
        var message = new byte[context.Length + 1 + body.Length];
        context.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(context.Length + 1));
        return message;
    }
}

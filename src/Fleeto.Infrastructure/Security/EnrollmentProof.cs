using System.Security.Cryptography;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Protocol;
using Fleeto.Protocol.Agent.V1;
using Google.Protobuf;

namespace Fleeto.Infrastructure.Security;

/// <summary>
/// Enrollment tokens of the second format, <c>fet2_&lt;id&gt;_&lt;secret&gt;</c>. The secret is the seed of an ed25519 key pair of which the
/// instance stores the public key. The agent signs what it asks for (its certificate signing request and what it says about the endpoint)
/// and sends the id of the token with the signature, never the token: the gateway, which reads every enrollment, can neither use the token
/// nor put another key in the request.
/// </summary>
public static class EnrollmentTokens
{
    private const string KeyContext = "fleeto-enrollment-key-v1";

    /// <summary>A new token with what is stored of it.</summary>
    public static (string Token, Guid Id, string SecretHash, byte[] PublicKey) Create()
    {
        var (token, id, hash) = OpaqueTokens.Create(OpaqueTokens.SignedEnrollmentPrefix);
        return (token, id, hash, Ed25519.PublicKeyFromPrivate(PrivateKey(token)));
    }

    /// <summary>What the agent does with a token; used by the load test and the tests.</summary>
    public static EnrollRequest Sign(string token, EnrollSignedRequest request)
    {
        request.TokenId = token.Split('_', 3)[1];
        var payload = request.ToByteArray();
        return new EnrollRequest
        {
            SignedRequest = ByteString.CopyFrom(payload),
            TokenSignature = ByteString.CopyFrom(Ed25519.Sign(PrivateKey(token), SignatureContexts.EnrollRequest, payload))
        };
    }

    private static byte[] PrivateKey(string token)
    {
        if (!OpaqueTokens.TryParse(token, OpaqueTokens.SignedEnrollmentPrefix, out _, out _))
        {
            throw new ArgumentException("The token is not an enrollment token of the second format.", nameof(token));
        }

        var context = Encoding.ASCII.GetBytes(KeyContext);
        var secret = System.Buffers.Text.Base64Url.DecodeFromChars(token.Trim().Split('_', 3)[2]);
        return SHA256.HashData([.. context, 0, .. secret]);
    }
}

/// <summary>
/// An enrollment request as the gateway and fleeto-signer read it, in either format. Nothing in it counts before <see cref="Proves"/>.
/// </summary>
public sealed class EnrollmentAttempt
{
    private readonly string? _secretHash;
    private readonly byte[] _signedRequest = [];
    private readonly byte[] _signature = [];

    private EnrollmentAttempt(Guid tokenId, string secretHash, EnrollRequest request)
    {
        TokenId = tokenId;
        _secretHash = secretHash;
        CsrDer = request.CsrDer.ToByteArray();
        Hostname = request.Hostname;
        Os = request.Os ?? new OsInfo();
        AgentVersion = request.AgentVersion;
    }

    private EnrollmentAttempt(Guid tokenId, EnrollRequest request, EnrollSignedRequest signed)
    {
        TokenId = tokenId;
        _signedRequest = request.SignedRequest.ToByteArray();
        _signature = request.TokenSignature.ToByteArray();
        CsrDer = signed.CsrDer.ToByteArray();
        Hostname = signed.Hostname;
        Os = signed.Os ?? new OsInfo();
        AgentVersion = signed.AgentVersion;
    }

    public Guid TokenId { get; }
    public byte[] CsrDer { get; }
    public string Hostname { get; }
    public OsInfo Os { get; }
    public string AgentVersion { get; }

    /// <summary>The agent signed the request and kept the token to itself.</summary>
    public bool IsSigned => _secretHash is null;

    /// <summary>Reads a request; null when it holds no token id in either format, or something of both.</summary>
    public static EnrollmentAttempt? Read(EnrollRequest request)
    {
        if (request.SignedRequest.IsEmpty)
        {
            return request.TokenSignature.IsEmpty && OpaqueTokens.TryParse(request.Token, OpaqueTokens.EnrollmentPrefix, out var id, out var hash)
                ? new EnrollmentAttempt(id, hash, request)
                : null;
        }

        if (request.Token.Length > 0 || !request.CsrDer.IsEmpty || request.TokenSignature.Length != Ed25519.SignatureSize)
        {
            return null;
        }

        try
        {
            var signed = EnrollSignedRequest.Parser.ParseFrom(request.SignedRequest);
            return Guid.TryParseExact(signed.TokenId, "N", out var id) ? new EnrollmentAttempt(id, request, signed) : null;
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether whoever made this request holds the token. A token with a public key takes only a signed request, so nobody can fall back to
    /// the first format. Without a token the same work is done, so the time of the answer does not say whether the id exists.
    /// </summary>
    public bool Proves(EnrollmentToken? token)
    {
        if (_secretHash is not null)
        {
            var matches = SecureCompare.HexEquals(token?.TokenHash ?? new string('0', _secretHash.Length), _secretHash);
            return matches && token is { PublicKey: null };
        }

        var verified = Ed25519.Verify(token?.PublicKey ?? UnknownKey, SignatureContexts.EnrollRequest, _signedRequest, _signature);
        return verified && token is { PublicKey: not null };
    }

    private static readonly byte[] UnknownKey = Ed25519.GenerateKeyPair().PublicKey;
}

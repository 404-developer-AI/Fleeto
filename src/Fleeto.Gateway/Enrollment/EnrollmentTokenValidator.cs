using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Security;
using Npgsql;

namespace Fleeto.Gateway.Enrollment;

/// <summary>An enrollment token that can be used now.</summary>
/// <param name="MaxPending">Set for a deployment token: how many endpoints may wait for approval at the same time.</param>
public sealed record UsableEnrollmentToken(Guid Id, Guid ClientId, int? MaxPending);

/// <summary>
/// Pre-check of an enrollment token before a signing request is written. The signer checks the token again (and marks
/// it used); this check keeps junk out of the signer queue. Every failure looks the same to the caller.
/// </summary>
public sealed class EnrollmentTokenValidator
{
    // Compared against when the token id is unknown, so a miss costs about the same as a wrong secret.
    private static readonly string DummyHash = new('0', 64);

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _time;

    public EnrollmentTokenValidator(NpgsqlDataSource dataSource, TimeProvider time)
    {
        _dataSource = dataSource;
        _time = time;
    }

    /// <summary>Returns the token when it is usable, otherwise null.</summary>
    public async Task<UsableEnrollmentToken?> ValidateAsync(string? token, CancellationToken cancellationToken)
    {
        if (!OpaqueTokens.TryParse(token, OpaqueTokens.EnrollmentPrefix, out var id, out var secretHash))
        {
            return null;
        }

        await using var command = _dataSource.CreateCommand("""
            SELECT "ClientId", "TokenHash", "ExpiresAt", "MaxUses", "UseCount", "RevokedAt", "Kind", "MaxPending" FROM "EnrollmentTokens" WHERE "Id" = $1
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            SecureCompare.HexEquals(secretHash, DummyHash);
            return null;
        }

        var row = new EnrollmentToken
        {
            Id = id,
            ClientId = reader.GetGuid(0),
            TokenHash = reader.GetString(1),
            // Null for a deployment token without expiry (0.9.0).
            ExpiresAt = reader.IsDBNull(2) ? null : reader.GetDateTime(2),
            MaxUses = reader.IsDBNull(3) ? null : reader.GetInt32(3),
            UseCount = reader.GetInt32(4),
            RevokedAt = reader.IsDBNull(5) ? null : reader.GetDateTime(5)
        };

        var hashMatches = SecureCompare.HexEquals(secretHash, row.TokenHash);
        if (!hashMatches || !row.IsUsable(_time.GetUtcNow().UtcDateTime))
        {
            return null;
        }

        int? maxPending = reader.GetString(6) == nameof(EnrollmentTokenKind.Deployment)
            ? reader.IsDBNull(7) ? EndpointApprovalRules.DefaultMaxPending : reader.GetInt32(7)
            : null;
        return new UsableEnrollmentToken(id, row.ClientId, maxPending);
    }

    /// <summary>
    /// Whether another endpoint may wait for approval for this token. The signer decides it again under the lock of the token; this keeps
    /// requests it would refuse, and the audit entry of each, out of the database.
    /// </summary>
    public async Task<bool> HasRoomAsync(UsableEnrollmentToken token, CancellationToken cancellationToken)
    {
        if (token.MaxPending is not { } maxPending)
        {
            return true;
        }

        await using var command = _dataSource.CreateCommand("""
            SELECT count(*) FROM "Endpoints" WHERE "EnrolledWithTokenId" = $1 AND "ApprovalState" = 'Pending'
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = token.Id });
        return (long)(await command.ExecuteScalarAsync(cancellationToken))! < maxPending;
    }
}

using System.Security.Cryptography;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.StatusPages;

/// <summary>
/// The key that signs the messages to the status host (0.9.0, STATUS-PAGES.md §1). Made once, when a status host is set. A key that does not
/// open is an error and never replaced: the status host knows the public key of the existing one.
/// </summary>
public sealed class StatusKeyStore
{
    /// <summary>"FlStatus" in ASCII: two passes never make two keys.</summary>
    private const long CreationLockKey = 0x466C537461747573;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly TimeProvider _time;

    public StatusKeyStore(IFleetoDbContextFactory dbFactory, ISecretProtector protector, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _time = time;
    }

    /// <summary>The private key. The caller clears it after use.</summary>
    public async Task<byte[]> OpenAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({CreationLockKey})", cancellationToken);
        var keys = await db.StatusSigningKeys.AsNoTracking().ToListAsync(cancellationToken);
        if (keys.Count > 0)
        {
            var active = keys.Where(k => k.RetiredAt is null).ToList();
            if (active.Count != 1)
            {
                throw new CryptographicException($"{active.Count} status keys are active; exactly one is expected.");
            }

            var opened = _protector.Unprotect(SecretPurposes.StatusKey, active[0].EncryptedPrivateKey, Associated(active[0].Id));
            if (!Ed25519.PublicKeyFromPrivate(opened).AsSpan().SequenceEqual(active[0].PublicKey))
            {
                CryptographicOperations.ZeroMemory(opened);
                throw new CryptographicException($"The private key of status key {active[0].Id} does not belong to its public key.");
            }

            return opened;
        }

        var privateKey = Create(db, _time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return privateKey;
    }

    /// <summary>
    /// Makes a new key and retires the one there is. The status host hears about it when it refuses the new key
    /// (<see cref="StatusPublishService"/>), so it does not matter whether it can be reached now.
    /// </summary>
    public async Task RenewAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({CreationLockKey})", cancellationToken);
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var key in await db.StatusSigningKeys.Where(k => k.RetiredAt == null).ToListAsync(cancellationToken))
        {
            key.RetiredAt = now;
            db.AuditEntries.Add(Entry(AuditActions.StatusKeyRetired, key.Id, now));
        }

        // Before the new one: at most one key is active.
        await db.SaveChangesAsync(cancellationToken);
        CryptographicOperations.ZeroMemory(Create(db, now));
        if (await db.Settings.SingleOrDefaultAsync(s => s.Key == SettingKeys.StatusKeyRenewalAskedAt, cancellationToken) is { } asked)
        {
            (asked.Value, asked.UpdatedAt) = (string.Empty, now);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>The key before the active one, to announce the active one with, or null when there is none. The caller clears it after use.</summary>
    public async Task<(byte[] PrivateKey, byte[] NextPublicKey)?> OpenPreviousAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var keys = await db.StatusSigningKeys.AsNoTracking().ToListAsync(cancellationToken);
        return keys.SingleOrDefault(k => k.RetiredAt is null) is { } active && keys.Where(k => k.RetiredAt is not null).MaxBy(k => k.RetiredAt) is { } previous
            ? (_protector.Unprotect(SecretPurposes.StatusKey, previous.EncryptedPrivateKey, Associated(previous.Id)), active.PublicKey)
            : null;
    }

    private byte[] Create(FleetoDbContext db, DateTime now)
    {
        var (privateKey, publicKey) = Ed25519.GenerateKeyPair();
        var id = KeyIds.For(publicKey);
        db.StatusSigningKeys.Add(new StatusSigningKey
        {
            Id = id,
            PublicKey = publicKey,
            EncryptedPrivateKey = _protector.Protect(SecretPurposes.StatusKey, privateKey, Associated(id)),
            CreatedAt = now
        });
        db.AuditEntries.Add(Entry(AuditActions.StatusKeyCreated, id, now));
        return privateKey;
    }

    private static AuditEntry Entry(string action, string id, DateTime now) => AuditLog.ToEntry(new AuditRecord(action, "StatusSigningKey", id, null,
        AuditActorType.System, "fleeto-workers", "fleeto-workers", new { KeyId = id }), now);

    private static string Associated(string id) => "StatusSigningKeys|" + id;
}

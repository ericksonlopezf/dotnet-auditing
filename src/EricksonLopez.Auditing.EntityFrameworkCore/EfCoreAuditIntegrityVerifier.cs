// Copyright © Erickson Lopez. MIT License.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace EricksonLopez.Auditing.EntityFrameworkCore;

/// <summary>Provides cryptographic HMAC chain verification for audit records stored via Entity Framework Core.</summary>
public sealed class EfCoreAuditIntegrityVerifier : IAuditIntegrityVerifier
{
    private readonly IDbContextFactory<AuditDbContext> _contextFactory;
    private readonly HmacAuditIntegrityService _hmac;

    /// <summary>Initializes a new instance of the <see cref="EfCoreAuditIntegrityVerifier"/> class.</summary>
    /// <param name="contextFactory">The database context factory used to create <see cref="AuditDbContext"/> instances.</param>
    /// <param name="hmac">The HMAC integrity service used to evaluate record hashes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="contextFactory"/> or <paramref name="hmac"/> is <see langword="null"/>.</exception>
    public EfCoreAuditIntegrityVerifier(
        IDbContextFactory<AuditDbContext> contextFactory,
        HmacAuditIntegrityService hmac)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _hmac = hmac ?? throw new ArgumentNullException(nameof(hmac));
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or white-space.</exception>
    public async ValueTask<AuditIntegrityVerificationResult> VerifyChainAsync(
        string tenantId,
        DateTimeOffset from,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var fromUtc = from.ToUniversalTime();
        var untilUtc = until.ToUniversalTime();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        string? expectedPreviousHash = null;
        if (fromUtc > DateTimeOffset.MinValue)
        {
            expectedPreviousHash = await context.AuditRecords
                .AsNoTracking()
                .Where(e => e.TenantId == tenantId && e.OccurredAt < fromUtc)
                .OrderByDescending(e => e.OccurredAt)
                .ThenByDescending(e => e.Id)
                .Select(e => e.IntegrityHash)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var query = context.AuditRecords
            .AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.OccurredAt >= fromUtc && e.OccurredAt <= untilUtc)
            .OrderBy(e => e.OccurredAt)
            .ThenBy(e => e.Id);

        int count = 0;

        await foreach (var entity in query.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            count++;

            var record = EfCoreAuditStore.ToRecord(entity);

            if (!string.Equals(entity.PreviousHash, expectedPreviousHash, StringComparison.Ordinal))
            {
                return new AuditIntegrityVerificationResult(
                    IsValid: false,
                    VerifiedCount: count,
                    FirstFailedRecordId: record.Id,
                    FailureReason: "Chain break: previous_hash does not match predecessor's integrity_hash.");
            }

            if (!_hmac.Verify(record))
            {
                return new AuditIntegrityVerificationResult(
                    IsValid: false,
                    VerifiedCount: count,
                    FirstFailedRecordId: record.Id,
                    FailureReason: "Integrity hash mismatch: record content has been tampered with.");
            }

            expectedPreviousHash = entity.IntegrityHash;
        }

        return new AuditIntegrityVerificationResult(IsValid: true, VerifiedCount: count);
    }
}

// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;

namespace EricksonLopez.Auditing.MongoDb;

/// <summary>Provides cryptographic HMAC chain verification for audit records stored in MongoDB.</summary>
public sealed class MongoAuditIntegrityVerifier : IAuditIntegrityVerifier
{
    private readonly IMongoCollection<MongoAuditRecordDocument> _collection;
    private readonly HmacAuditIntegrityService _hmac;

    /// <summary>Initializes a new instance of the <see cref="MongoAuditIntegrityVerifier"/> class with a MongoDB collection.</summary>
    /// <param name="collection">The MongoDB collection storing audit records.</param>
    /// <param name="hmac">The HMAC integrity service used to evaluate record hashes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="collection"/> or <paramref name="hmac"/> is <see langword="null"/>.</exception>
    public MongoAuditIntegrityVerifier(
        IMongoCollection<MongoAuditRecordDocument> collection,
        HmacAuditIntegrityService hmac)
    {
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _hmac = hmac ?? throw new ArgumentNullException(nameof(hmac));
    }

    /// <summary>Initializes a new instance of the <see cref="MongoAuditIntegrityVerifier"/> class with a database and options.</summary>
    /// <param name="database">The MongoDB database hosting the audit collection.</param>
    /// <param name="options">The configuration options for the MongoDB audit store.</param>
    /// <param name="hmac">The HMAC integrity service used to evaluate record hashes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="database"/>, <paramref name="options"/>, or <paramref name="hmac"/> is <see langword="null"/>.</exception>
    public MongoAuditIntegrityVerifier(
        IMongoDatabase database,
        MongoAuditStoreOptions options,
        HmacAuditIntegrityService hmac)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(options);
        _hmac = hmac ?? throw new ArgumentNullException(nameof(hmac));

        _collection = database.GetCollection<MongoAuditRecordDocument>(options.CollectionName);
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
        var fromMsFloor = new DateTime((fromUtc.Ticks / TimeSpan.TicksPerMillisecond) * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        var untilMsCeil = new DateTime(((untilUtc.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond) * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

        var filterBuilder = Builders<MongoAuditRecordDocument>.Filter;

        string? expectedPreviousHash = null;
        if (fromUtc > DateTimeOffset.MinValue)
        {
            var predecessorFilter = filterBuilder.And(
                filterBuilder.Eq(x => x.TenantId, tenantId),
                filterBuilder.Lte(x => x.OccurredAt, fromMsFloor));

            using var predCursor = await _collection.FindAsync(
                predecessorFilter,
                new FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>
                {
                    Sort = Builders<MongoAuditRecordDocument>.Sort
                        .Descending(x => x.OccurredAt)
                        .Descending(x => x.OccurredAtTicks)
                        .Descending(x => x.Id),
                    BatchSize = 16
                },
                cancellationToken).ConfigureAwait(false);

            var foundPredecessor = false;
            while (!foundPredecessor && await predCursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var doc in predCursor.Current)
                {
                    var docTime = MongoAuditStore.ExtractOccurredAt(doc);
                    if (docTime < fromUtc)
                    {
                        expectedPreviousHash = doc.IntegrityHash;
                        foundPredecessor = true;
                        break;
                    }
                }
            }
        }

        var windowFilter = filterBuilder.And(
            filterBuilder.Eq(x => x.TenantId, tenantId),
            filterBuilder.Gte(x => x.OccurredAt, fromMsFloor),
            filterBuilder.Lte(x => x.OccurredAt, untilMsCeil));

        using var cursor = await _collection.FindAsync(
            windowFilter,
            new FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>
            {
                Sort = Builders<MongoAuditRecordDocument>.Sort
                    .Ascending(x => x.OccurredAt)
                    .Ascending(x => x.OccurredAtTicks)
                    .Ascending(x => x.Id),
                BatchSize = 256
            },
            cancellationToken).ConfigureAwait(false);

        int count = 0;

        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var doc in cursor.Current)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var record = MongoAuditStore.ToRecord(doc);
                if (record.OccurredAt < fromUtc || record.OccurredAt > untilUtc)
                {
                    continue;
                }

                count++;

                if (!string.Equals(doc.PreviousHash, expectedPreviousHash, StringComparison.Ordinal))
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

                expectedPreviousHash = doc.IntegrityHash;
            }
        }

        return new AuditIntegrityVerificationResult(IsValid: true, VerifiedCount: count);
    }
}

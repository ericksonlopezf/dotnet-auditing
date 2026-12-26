// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EricksonLopez.Auditing.MongoDb;

/// <summary>Provides a MongoDB persistence store for immutable audit records.</summary>
public sealed class MongoAuditStore : IAuditStore, IDisposable
{
    private readonly IMongoCollection<MongoAuditRecordDocument> _collection;
    private readonly IMongoCollection<MongoAuditRecordDocument> _writeCollection;
    private readonly IMongoDatabase? _database;
    private readonly MongoAuditStoreOptions _options;
    private readonly IAuditSensitivityPipeline? _sensitivityPipeline;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private volatile bool _indexesEnsured;

    /// <summary>Initializes a new instance of the <see cref="MongoAuditStore"/> class with a MongoDB collection.</summary>
    /// <param name="collection">The MongoDB collection used to persist audit records.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="collection"/> is <see langword="null"/>.</exception>
    public MongoAuditStore(
        IMongoCollection<MongoAuditRecordDocument> collection,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
    {
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _writeCollection = _collection.Settings is not null
            ? (_collection.WithWriteConcern(WriteConcern.WMajority) ?? _collection)
            : _collection;
        _options = new MongoAuditStoreOptions { AutoCreateIndexes = false };
        _sensitivityPipeline = sensitivityPipeline;
    }

    /// <summary>Initializes a new instance of the <see cref="MongoAuditStore"/> class with a database and configuration options.</summary>
    /// <param name="database">The MongoDB database hosting the audit collection.</param>
    /// <param name="options">The configuration options for the MongoDB audit store.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public MongoAuditStore(
        IMongoDatabase database,
        MongoAuditStoreOptions options,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(options);

        _database = database;
        _options = options;
        _collection = database.GetCollection<MongoAuditRecordDocument>(options.CollectionName);
        _writeCollection = _collection.Settings is not null
            ? (_collection.WithWriteConcern(WriteConcern.WMajority) ?? _collection)
            : _collection;
        _sensitivityPipeline = sensitivityPipeline;
    }

    /// <summary>Initializes a new instance of the <see cref="MongoAuditStore"/> class using a <see cref="MongoAuditDatabaseProvider"/> for dependency injection.</summary>
    /// <param name="databaseProvider">The database provider resolving the target <see cref="IMongoDatabase"/>.</param>
    /// <param name="serviceProvider">The application service provider passed to <paramref name="databaseProvider"/>.</param>
    /// <param name="options">The configuration options for the MongoDB audit store.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="databaseProvider"/>, <paramref name="serviceProvider"/>, or <paramref name="options"/> is <see langword="null"/>.</exception>
    [ActivatorUtilitiesConstructor]
    public MongoAuditStore(
        MongoAuditDatabaseProvider databaseProvider,
        IServiceProvider serviceProvider,
        MongoAuditStoreOptions options,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
        : this(
            (databaseProvider ?? throw new ArgumentNullException(nameof(databaseProvider)))
                .GetDatabase(serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider))),
            options,
            sensitivityPipeline)
    {
    }

    /// <summary>
    /// Releases the internal synchronization lock used during index initialization.
    /// </summary>
    public void Dispose() => _indexLock.Dispose();

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="record"/> has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException">The serialized BSON document exceeds <see cref="MongoAuditStoreOptions.MaxDocumentBytes"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateTenantId(record.Context.TenantId, nameof(record));

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        await EnsureIndexesCreatedAsync(cancellationToken).ConfigureAwait(false);

        var doc = ToDocument(record);
        ValidateBsonSize(doc);

        await _writeCollection.InsertOneAsync(doc, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or any element in <paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="records"/> contains entries belonging to different tenants, or a serialized BSON document exceeds <see cref="MongoAuditStoreOptions.MaxDocumentBytes"/>.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
            return;

        for (int i = 0; i < records.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(records[i]);
            ValidateTenantId(records[i].Context.TenantId, nameof(records));
        }

        if (_sensitivityPipeline is not null)
        {
            var sanitized = new List<AuditRecord>(records.Count);
            for (int i = 0; i < records.Count; i++)
            {
                sanitized.Add(await _sensitivityPipeline.SanitizeAsync(records[i], cancellationToken).ConfigureAwait(false));
            }
            records = sanitized;
        }

        var tenantId = records[0].Context.TenantId.Value;
        for (int i = 1; i < records.Count; i++)
        {
            if (!string.Equals(records[i].Context.TenantId.Value, tenantId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "All records in a batch must belong to the same tenant. " +
                    "Split cross-tenant records into separate batch operations.");
            }
        }

        await EnsureIndexesCreatedAsync(cancellationToken).ConfigureAwait(false);

        var docs = new List<MongoAuditRecordDocument>(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            var doc = ToDocument(records[i]);
            ValidateBsonSize(doc);
            docs.Add(doc);
        }

        if (_options.UseTransactionsForBatches && _database?.Client is { } client)
        {
            IClientSessionHandle? session = null;
            try
            {
                session = await client.StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                session = null;
            }
            catch (MongoClientException)
            {
                session = null;
            }

            if (session is not null)
            {
                using (session)
                {
                    try
                    {
                        session.StartTransaction();
                        await _writeCollection.InsertManyAsync(session, docs, cancellationToken: cancellationToken).ConfigureAwait(false);
                        await session.CommitTransactionAsync(cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (NotSupportedException)
                    {
                        // Standalone MongoDB deployment does not support multi-document transactions.
                    }
                    catch (MongoCommandException ex) when (ex.Code == 20 || ex.Message.Contains("Transaction numbers", StringComparison.OrdinalIgnoreCase))
                    {
                        // IllegalOperation (20): Transactions only supported on replica sets / sharded clusters.
                    }
                }
            }
        }

        await _writeCollection.InsertManyAsync(docs, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AuditQuery.PageSize"/> is less than <c>1</c> or greater than <c>1000</c>.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="AuditQuery.TenantId"/> is invalid, <see cref="AuditQuery.From"/> is later than <see cref="AuditQuery.To"/>,
    /// or <see cref="AuditQuery.ContinuationToken"/> is malformed.
    /// </exception>
    public async ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateTenantId(query.TenantId, nameof(query));

        if (query.PageSize is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "PageSize must be between 1 and 1000.");
        }

        if (query.From.HasValue && query.To.HasValue && query.From.Value > query.To.Value)
        {
            throw new ArgumentException("Query From timestamp cannot be later than To timestamp.", nameof(query));
        }

        DateTimeOffset cursorDate = default;
        Guid cursorId = default;
        var hasCursor = false;
        if (query.ContinuationToken is not null)
        {
            if (!AuditCursorToken.TryParse(query.ContinuationToken, out cursorDate, out cursorId))
            {
                throw new ArgumentException("ContinuationToken is invalid or malformed.", nameof(query));
            }
            hasCursor = true;
        }

        await EnsureIndexesCreatedAsync(cancellationToken).ConfigureAwait(false);

        var builder = Builders<MongoAuditRecordDocument>.Filter;
        var filter = builder.Eq(x => x.TenantId, query.TenantId.Value);

        if (!string.IsNullOrWhiteSpace(query.ActorId))
            filter &= builder.Eq(x => x.ActorId, query.ActorId);

        if (!string.IsNullOrWhiteSpace(query.ActionCode))
            filter &= builder.Eq(x => x.ActionCode, query.ActionCode);

        if (!string.IsNullOrWhiteSpace(query.ResourceType))
            filter &= builder.Eq(x => x.ResourceType, query.ResourceType);

        if (!string.IsNullOrWhiteSpace(query.ResourceId))
            filter &= builder.Eq(x => x.ResourceId, query.ResourceId);

        if (query.Outcome.HasValue)
            filter &= builder.Eq(x => x.Outcome, (byte)query.Outcome.Value);

        if (query.From.HasValue)
            filter &= builder.Gte(x => x.OccurredAt, query.From.Value.UtcDateTime);

        if (query.To.HasValue)
            filter &= builder.Lte(x => x.OccurredAt, query.To.Value.UtcDateTime);

        if (!string.IsNullOrWhiteSpace(query.CorrelationId))
            filter &= builder.Eq(x => x.CorrelationId, query.CorrelationId);

        if (query.ExecutionPlane.HasValue)
            filter &= builder.Eq(x => x.ExecutionPlane, (byte)query.ExecutionPlane.Value);

        if (!string.IsNullOrWhiteSpace(query.OrganizationId))
            filter &= builder.Eq(x => x.OrganizationId, query.OrganizationId);

        if (!string.IsNullOrWhiteSpace(query.ImpersonatorId))
            filter &= builder.Eq(x => x.ImpersonatorId, query.ImpersonatorId);

        if (query.SecurityClassification.HasValue)
            filter &= builder.Eq(x => x.SecurityClassification, (byte)query.SecurityClassification.Value);

        long? totalCount = query.IncludeTotalCount
            ? await _collection.CountDocumentsAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false)
            : null;

        if (hasCursor)
        {
            var cursorUtc = cursorDate.UtcDateTime;
            var cursorTicks = cursorUtc.Ticks;
            var cursorMsFloor = new DateTime((cursorTicks / TimeSpan.TicksPerMillisecond) * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

            var keysetFilter = query.SortDirection == AuditSortDirection.Descending
                ? builder.Or(
                    builder.Lt(x => x.OccurredAt, cursorMsFloor),
                    builder.And(
                        builder.Eq(x => x.OccurredAt, cursorMsFloor),
                        builder.Or(
                            builder.Lt(x => x.OccurredAtTicks, cursorTicks),
                            builder.And(
                                builder.Eq(x => x.OccurredAtTicks, cursorTicks),
                                builder.Lt(x => x.Id, cursorId)
                            )
                        )
                    )
                )
                : builder.Or(
                    builder.Gt(x => x.OccurredAt, cursorMsFloor),
                    builder.And(
                        builder.Eq(x => x.OccurredAt, cursorMsFloor),
                        builder.Or(
                            builder.Gt(x => x.OccurredAtTicks, cursorTicks),
                            builder.And(
                                builder.Eq(x => x.OccurredAtTicks, cursorTicks),
                                builder.Gt(x => x.Id, cursorId)
                            )
                        )
                    )
                );
            filter &= keysetFilter;
        }

        var pageSize = query.PageSize;

        var findFluent = _collection.Find(filter);
        var sortedFluent = query.SortDirection == AuditSortDirection.Descending
            ? findFluent.SortByDescending(x => x.OccurredAt).ThenByDescending(x => x.OccurredAtTicks).ThenByDescending(x => x.Id)
            : findFluent.SortBy(x => x.OccurredAt).ThenBy(x => x.OccurredAtTicks).ThenBy(x => x.Id);

        var docs = await sortedFluent
            .Limit(pageSize + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var hasMore = docs.Count > pageSize;
        var pageDocs = docs.Take(pageSize).ToList();
        var nextCursor = hasMore ? AuditCursorToken.Create(ExtractOccurredAt(pageDocs[^1]), pageDocs[^1].Id) : null;

        var records = pageDocs.Select(ToRecord).ToList();
        return new AuditQueryResult(records, nextCursor, hasMore, totalCount);
    }

    private async Task EnsureIndexesCreatedAsync(CancellationToken cancellationToken)
    {
        if (!_options.AutoCreateIndexes || _indexesEnsured || _collection.Indexes is null)
        {
            return;
        }

        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_indexesEnsured)
            {
                return;
            }

            var indexBuilder = Builders<MongoAuditRecordDocument>.IndexKeys;
            var filterBuilder = Builders<MongoAuditRecordDocument>.Filter;

            var models = new List<CreateIndexModel<MongoAuditRecordDocument>>
            {
                new(
                    indexBuilder
                        .Ascending(x => x.TenantId)
                        .Ascending(x => x.OccurredAt)
                        .Ascending(x => x.OccurredAtTicks)
                        .Ascending(x => x.Id),
                    new CreateIndexOptions { Name = "ix_audit_tenant_occurred_id" }),
                new(
                    indexBuilder
                        .Ascending(x => x.TenantId)
                        .Ascending(x => x.PreviousHash),
                    new CreateIndexOptions<MongoAuditRecordDocument>
                    {
                        Name = "ix_audit_chain_nonnull_unique",
                        Unique = true,
                        PartialFilterExpression = filterBuilder.Type(x => x.PreviousHash, BsonType.String)
                    }),
                new(
                    indexBuilder
                        .Ascending(x => x.TenantId)
                        .Ascending(x => x.CorrelationId),
                    new CreateIndexOptions { Name = "ix_audit_tenant_correlation" }),
                new(
                    indexBuilder
                        .Ascending(x => x.TenantId)
                        .Ascending(x => x.OrganizationId)
                        .Ascending(x => x.OccurredAt),
                    new CreateIndexOptions { Name = "ix_audit_tenant_org_occurred" }),
                new(
                    indexBuilder
                        .Ascending(x => x.TenantId)
                        .Ascending(x => x.SecurityClassification)
                        .Ascending(x => x.OccurredAt),
                    new CreateIndexOptions { Name = "ix_audit_tenant_class_occurred" })
            };

            await _collection.Indexes.CreateManyAsync(models, cancellationToken).ConfigureAwait(false);
            _indexesEnsured = true;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private void ValidateBsonSize(MongoAuditRecordDocument doc)
    {
        if (_options.MaxDocumentBytes <= 0)
        {
            return;
        }

        var serializedBytes = doc.ToBson();
        if (serializedBytes.Length > _options.MaxDocumentBytes)
        {
            throw new InvalidOperationException(
                $"Audit record '{doc.Id}' exceeds the MongoDB maximum document size limit ({serializedBytes.Length} > {_options.MaxDocumentBytes} bytes).");
        }
    }

    private static void ValidateTenantId(TenantId tenantId, string paramName)
    {
        if (!tenantId.IsValid)
        {
            throw new ArgumentException("TenantId must be a non-empty valid tenant identifier.", paramName);
        }
    }

    internal static DateTimeOffset ExtractOccurredAt(MongoAuditRecordDocument doc) =>
        doc.OccurredAtTicks > 0
            ? new DateTimeOffset(doc.OccurredAtTicks, TimeSpan.Zero)
            : new DateTimeOffset(DateTime.SpecifyKind(doc.OccurredAt, DateTimeKind.Utc), TimeSpan.Zero);

    internal static MongoAuditRecordDocument ToDocument(AuditRecord record)
    {
        List<MongoAuditChangeDocument>? changes = null;
        if (record.Changes is { Count: > 0 })
        {
            changes = record.Changes.Select(c => new MongoAuditChangeDocument
            {
                Field = c.Field,
                OldValue = c.OldValue,
                NewValue = c.NewValue,
                IsRedacted = c.IsRedacted
            }).ToList();
        }

        Dictionary<string, string>? metadata = null;
        if (record.Context.Metadata is { Count: > 0 })
        {
            metadata = new Dictionary<string, string>(record.Context.Metadata, StringComparer.Ordinal);
        }

        var utcOccurredAt = record.OccurredAt.UtcDateTime;

        return new MongoAuditRecordDocument
        {
            Id = record.Id,
            OccurredAt = utcOccurredAt,
            OccurredAtTicks = utcOccurredAt.Ticks,
            TenantId = record.Context.TenantId.Value,
            Source = record.Context.Source,
            ActorType = (byte)record.Actor.Type,
            ActorId = record.Actor.Id,
            ActorName = record.Actor.DisplayName,
            ActionCode = record.Action.Code,
            ResourceType = record.Resource.Type,
            ResourceId = record.Resource.Id,
            AggregateType = record.Resource.AggregateType,
            AggregateId = record.Resource.AggregateId,
            Outcome = (byte)record.Outcome,
            ErrorCode = record.ErrorCode,
            CorrelationId = record.Context.CorrelationId,
            CausationId = record.Context.CausationId,
            RequestId = record.Context.RequestId,
            IpAddress = record.Context.IpAddress,
            UserAgent = record.Context.UserAgent,
            IdempotencyKey = record.Context.IdempotencyKey,
            Changes = changes,
            IntegrityHash = record.IntegrityHash,
            PreviousHash = record.PreviousHash,
            KeyId = record.KeyId,
            ExecutionPlane = (byte)record.Context.ExecutionPlane,
            OrganizationId = record.Context.OrganizationId,
            SecurityClassification = (byte)record.SecurityClassification,
            ImpersonatorType = record.Impersonation is { } imp ? (byte?)imp.ImpersonatorType : null,
            ImpersonatorId = record.Impersonation?.ImpersonatorId,
            ImpersonatorName = record.Impersonation?.ImpersonatorDisplayName,
            ImpersonationJustification = record.Impersonation?.Justification,
            ImpersonationTicket = record.Impersonation?.TicketReference,
            ImpersonationSessionId = record.Impersonation?.SessionId,
            Metadata = metadata
        };
    }

    internal static AuditRecord ToRecord(MongoAuditRecordDocument doc)
    {
        List<AuditChange>? changes = null;
        if (doc.Changes is { Count: > 0 })
        {
            changes = doc.Changes.Select(c => new AuditChange(c.Field, c.OldValue, c.NewValue, c.IsRedacted)).ToList();
        }

        AuditImpersonation? impersonation = null;
        if (!string.IsNullOrWhiteSpace(doc.ImpersonatorId) && !string.IsNullOrWhiteSpace(doc.ImpersonationJustification))
        {
            var impType = doc.ImpersonatorType.HasValue ? (AuditActorType)doc.ImpersonatorType.Value : AuditActorType.User;
            impersonation = new AuditImpersonation(
                ImpersonatorId: doc.ImpersonatorId,
                Justification: doc.ImpersonationJustification,
                TicketReference: doc.ImpersonationTicket,
                SessionId: doc.ImpersonationSessionId,
                ImpersonatorType: impType,
                ImpersonatorDisplayName: doc.ImpersonatorName);
        }

        return new AuditRecord
        {
            Id = doc.Id,
            OccurredAt = ExtractOccurredAt(doc),
            Actor = new AuditActor((AuditActorType)doc.ActorType, doc.ActorId, doc.ActorName),
            Action = new AuditAction(doc.ActionCode),
            Resource = new AuditResource(doc.ResourceType, doc.ResourceId, doc.AggregateType, doc.AggregateId),
            Outcome = (AuditOutcome)doc.Outcome,
            Context = new AuditContext(
                doc.TenantId,
                doc.Source,
                doc.CorrelationId,
                doc.CausationId,
                doc.RequestId,
                doc.IpAddress,
                doc.UserAgent,
                doc.IdempotencyKey,
                doc.Metadata)
            {
                ExecutionPlane = (AuditExecutionPlane)doc.ExecutionPlane,
                OrganizationId = doc.OrganizationId
            },
            Changes = changes,
            ErrorCode = doc.ErrorCode,
            IntegrityHash = doc.IntegrityHash,
            PreviousHash = doc.PreviousHash,
            KeyId = doc.KeyId,
            Impersonation = impersonation,
            SecurityClassification = (AuditSecurityClassification)doc.SecurityClassification
        };
    }
}

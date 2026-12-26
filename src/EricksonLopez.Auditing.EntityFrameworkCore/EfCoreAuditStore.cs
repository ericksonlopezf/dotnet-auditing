// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace EricksonLopez.Auditing.EntityFrameworkCore;

/// <summary>Provides an Entity Framework Core persistence store for immutable audit records.</summary>
public sealed class EfCoreAuditStore : IAuditStore
{
    private readonly IDbContextFactory<AuditDbContext> _contextFactory;
    private readonly IAuditSensitivityPipeline? _sensitivityPipeline;

    /// <summary>Initializes a new instance of the <see cref="EfCoreAuditStore"/> class.</summary>
    /// <param name="contextFactory">The database context factory used to create <see cref="AuditDbContext"/> instances.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="contextFactory"/> is <see langword="null"/>.</exception>
    public EfCoreAuditStore(
        IDbContextFactory<AuditDbContext> contextFactory,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _sensitivityPipeline = sensitivityPipeline;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="record"/> has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateTenantId(record.Context.TenantId, nameof(record));

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = ToEntity(record);
        context.AuditRecords.Add(entity);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or any element in <paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="records"/> contains entries belonging to different tenants.</exception>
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

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entities = records.Select(ToEntity).ToList();

        if (context.Database.IsRelational())
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            context.AuditRecords.AddRange(entities);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        context.AuditRecords.AddRange(entities);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var tenantValue = query.TenantId.Value;
        var dbQuery = context.AuditRecords.AsNoTracking()
            .Where(e => e.TenantId == tenantValue);

        if (!string.IsNullOrWhiteSpace(query.ActorId))
            dbQuery = dbQuery.Where(e => e.ActorId == query.ActorId);

        if (!string.IsNullOrWhiteSpace(query.ActionCode))
            dbQuery = dbQuery.Where(e => e.ActionCode == query.ActionCode);

        if (!string.IsNullOrWhiteSpace(query.ResourceType))
            dbQuery = dbQuery.Where(e => e.ResourceType == query.ResourceType);

        if (!string.IsNullOrWhiteSpace(query.ResourceId))
            dbQuery = dbQuery.Where(e => e.ResourceId == query.ResourceId);

        if (query.Outcome.HasValue)
        {
            var outcomeVal = (byte)query.Outcome.Value;
            dbQuery = dbQuery.Where(e => e.Outcome == outcomeVal);
        }

        if (query.From.HasValue)
        {
            var fromUtc = query.From.Value.ToUniversalTime();
            dbQuery = dbQuery.Where(e => e.OccurredAt >= fromUtc);
        }

        if (query.To.HasValue)
        {
            var toUtc = query.To.Value.ToUniversalTime();
            dbQuery = dbQuery.Where(e => e.OccurredAt <= toUtc);
        }

        if (!string.IsNullOrWhiteSpace(query.CorrelationId))
            dbQuery = dbQuery.Where(e => e.CorrelationId == query.CorrelationId);

        if (query.ExecutionPlane.HasValue)
        {
            var planeVal = (byte)query.ExecutionPlane.Value;
            dbQuery = dbQuery.Where(e => e.ExecutionPlane == planeVal);
        }

        if (!string.IsNullOrWhiteSpace(query.OrganizationId))
            dbQuery = dbQuery.Where(e => e.OrganizationId == query.OrganizationId);

        if (!string.IsNullOrWhiteSpace(query.ImpersonatorId))
            dbQuery = dbQuery.Where(e => e.ImpersonatorId == query.ImpersonatorId);

        if (query.SecurityClassification.HasValue)
        {
            var classVal = (byte)query.SecurityClassification.Value;
            dbQuery = dbQuery.Where(e => e.SecurityClassification == classVal);
        }

        long? totalCount = query.IncludeTotalCount
            ? await dbQuery.LongCountAsync(cancellationToken).ConfigureAwait(false)
            : null;

        if (hasCursor)
        {
            var cursorUtc = cursorDate.ToUniversalTime();
            dbQuery = query.SortDirection == AuditSortDirection.Descending
                ? dbQuery.Where(e => e.OccurredAt < cursorUtc || (e.OccurredAt == cursorUtc && e.Id < cursorId))
                : dbQuery.Where(e => e.OccurredAt > cursorUtc || (e.OccurredAt == cursorUtc && e.Id > cursorId));
        }

        var pageSize = query.PageSize;
        var orderedQuery = query.SortDirection == AuditSortDirection.Descending
            ? dbQuery.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id)
            : dbQuery.OrderBy(e => e.OccurredAt).ThenBy(e => e.Id);

        var entities = await orderedQuery
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var hasMore = entities.Count > pageSize;
        var pageEntities = entities.Take(pageSize).ToList();
        var nextCursor = hasMore ? AuditCursorToken.Create(pageEntities[^1].OccurredAt, pageEntities[^1].Id) : null;

        var records = pageEntities.Select(ToRecord).ToList();
        return new AuditQueryResult(records, nextCursor, hasMore, totalCount);
    }

    internal static AuditRecordEntity ToEntity(AuditRecord record)
    {
        string? changesJson = null;
        if (record.Changes is { Count: > 0 })
        {
            var dtos = record.Changes.Select(c => new AuditChangeDto(c.Field, c.OldValue, c.NewValue, c.IsRedacted)).ToList();
            changesJson = JsonSerializer.Serialize(dtos, EfCoreAuditJsonContext.Default.ListAuditChangeDto);
        }

        string? metadataJson = null;
        if (record.Context.Metadata is { Count: > 0 })
        {
            var dict = new Dictionary<string, string>(record.Context.Metadata.Count, StringComparer.Ordinal);
            foreach (var kvp in record.Context.Metadata)
            {
                dict[kvp.Key] = kvp.Value;
            }
            metadataJson = JsonSerializer.Serialize(dict, EfCoreAuditJsonContext.Default.DictionaryStringString);
        }

        return new AuditRecordEntity
        {
            Id = record.Id,
            OccurredAt = record.OccurredAt.ToUniversalTime(),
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
            ChangesJson = changesJson,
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
            MetadataJson = metadataJson
        };
    }

    internal static AuditRecord ToRecord(AuditRecordEntity entity)
    {
        List<AuditChange>? changes = null;
        if (!string.IsNullOrWhiteSpace(entity.ChangesJson))
        {
            var dtos = JsonSerializer.Deserialize(entity.ChangesJson, EfCoreAuditJsonContext.Default.ListAuditChangeDto);
            if (dtos is { Count: > 0 })
            {
                changes = dtos.Select(d => new AuditChange(d.Field, d.OldValue, d.NewValue, d.IsRedacted)).ToList();
            }
        }

        Dictionary<string, string>? metadata = null;
        if (!string.IsNullOrWhiteSpace(entity.MetadataJson))
        {
            var dict = JsonSerializer.Deserialize(entity.MetadataJson, EfCoreAuditJsonContext.Default.DictionaryStringString);
            if (dict is { Count: > 0 })
            {
                metadata = dict;
            }
        }

        AuditImpersonation? impersonation = null;
        if (!string.IsNullOrWhiteSpace(entity.ImpersonatorId) && !string.IsNullOrWhiteSpace(entity.ImpersonationJustification))
        {
            var impType = entity.ImpersonatorType.HasValue ? (AuditActorType)entity.ImpersonatorType.Value : AuditActorType.User;
            impersonation = new AuditImpersonation(
                ImpersonatorId: entity.ImpersonatorId,
                Justification: entity.ImpersonationJustification,
                TicketReference: entity.ImpersonationTicket,
                SessionId: entity.ImpersonationSessionId,
                ImpersonatorType: impType,
                ImpersonatorDisplayName: entity.ImpersonatorName);
        }

        return new AuditRecord
        {
            Id = entity.Id,
            OccurredAt = entity.OccurredAt.ToUniversalTime(),
            Actor = new AuditActor((AuditActorType)entity.ActorType, entity.ActorId, entity.ActorName),
            Action = new AuditAction(entity.ActionCode),
            Resource = new AuditResource(entity.ResourceType, entity.ResourceId, entity.AggregateType, entity.AggregateId),
            Outcome = (AuditOutcome)entity.Outcome,
            Context = new AuditContext(
                entity.TenantId,
                entity.Source,
                entity.CorrelationId,
                entity.CausationId,
                entity.RequestId,
                entity.IpAddress,
                entity.UserAgent,
                entity.IdempotencyKey,
                metadata)
            {
                ExecutionPlane = (AuditExecutionPlane)entity.ExecutionPlane,
                OrganizationId = entity.OrganizationId
            },
            Changes = changes,
            ErrorCode = entity.ErrorCode,
            IntegrityHash = entity.IntegrityHash,
            PreviousHash = entity.PreviousHash,
            KeyId = entity.KeyId,
            Impersonation = impersonation,
            SecurityClassification = (AuditSecurityClassification)entity.SecurityClassification
        };
    }

    private static void ValidateTenantId(TenantId tenantId, string paramName)
    {
        if (!tenantId.IsValid)
        {
            throw new ArgumentException("TenantId must be a non-empty valid tenant identifier.", paramName);
        }
    }
}

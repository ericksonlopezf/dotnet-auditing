// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Testing;

/// <summary>Provides an in-memory, thread-safe persistence store for testing audit operations.</summary>
/// <remarks>This store is intended for test environments only and does not persist data across process restarts.</remarks>
public sealed class InMemoryAuditStore : IAuditStore, IAuditChainHeadProvider
{
    private const int _maxPageSize = 1000;
    private readonly ConcurrentQueue<AuditRecord> _records = new();

    /// <inheritdoc/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? latestHash = null;
        foreach (var record in _records)
        {
            if (record.Context.TenantId == tenantId.Value)
            {
                latestHash = record.IntegrityHash;
            }
        }
        return ValueTask.FromResult(latestHash);
    }

    /// <summary>Gets a snapshot of all audit records persisted in this store, in insertion order.</summary>
    public IReadOnlyList<AuditRecord> Records
    {
        get
        {
            var snapshot = _records.ToArray();
            return snapshot;
        }
    }

    /// <summary>Retrieves all persisted audit records belonging to the specified tenant.</summary>
    /// <param name="tenantId">The tenant identifier to filter by.</param>
    /// <returns>A read-only list of matching audit records in insertion order.</returns>
    public IReadOnlyList<AuditRecord> ForTenant(string tenantId) =>
        _records.Where(r => r.Context.TenantId == tenantId).ToList();

    /// <summary>Retrieves all persisted audit records associated with the specified actor.</summary>
    /// <param name="actorId">The actor identifier to filter by.</param>
    /// <returns>A read-only list of matching audit records in insertion order.</returns>
    public IReadOnlyList<AuditRecord> ForActor(string actorId) =>
        _records.Where(r => r.Actor.Id == actorId).ToList();

    /// <summary>Retrieves all persisted audit records executed within the specified security execution plane.</summary>
    /// <param name="plane">The security execution plane to filter by.</param>
    /// <returns>A read-only list of matching audit records in insertion order.</returns>
    public IReadOnlyList<AuditRecord> ForPlane(AuditExecutionPlane plane) =>
        _records.Where(r => r.Context.ExecutionPlane == plane).ToList();

    /// <summary>Retrieves all persisted audit records executed under delegated impersonation by the specified operator.</summary>
    /// <param name="impersonatorId">The impersonating operator identifier to filter by.</param>
    /// <returns>A read-only list of matching audit records in insertion order.</returns>
    public IReadOnlyList<AuditRecord> ForImpersonator(string impersonatorId) =>
        _records.Where(r => r.Impersonation?.ImpersonatorId == impersonatorId).ToList();

    /// <summary>Gets the total count of persisted audit records.</summary>
    public int Count => _records.Count;

    /// <summary>Removes all persisted audit records from the store.</summary>
    public void Clear()
    {
        _records.Clear();
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="record"/> has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!record.Context.TenantId.IsValid)
        {
            throw new ArgumentException("AuditRecord.Context.TenantId cannot be default or whitespace.", nameof(record));
        }

        cancellationToken.ThrowIfCancellationRequested();
        _records.Enqueue(record);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or any element in <paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    public ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            ArgumentNullException.ThrowIfNull(record);
            if (!record.Context.TenantId.IsValid)
            {
                throw new ArgumentException("AuditRecord.Context.TenantId cannot be default or whitespace.", nameof(records));
            }
        }

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _records.Enqueue(record);
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AuditQuery.PageSize"/> is less than <c>1</c> or greater than <c>1000</c>.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="AuditQuery.TenantId"/> is invalid, <see cref="AuditQuery.From"/> is later than <see cref="AuditQuery.To"/>,
    /// or <see cref="AuditQuery.ContinuationToken"/> is malformed.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    public ValueTask<AuditQueryResult> QueryAsync(
        AuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.TenantId.IsValid)
        {
            throw new ArgumentException("Query TenantId cannot be default or whitespace.", nameof(query));
        }

        if (query.PageSize <= 0 || query.PageSize > _maxPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(query), query.PageSize, $"PageSize must be between 1 and {_maxPageSize}.");
        }

        if (query.From.HasValue && query.To.HasValue && query.From.Value > query.To.Value)
        {
            throw new ArgumentException("Query From timestamp cannot be later than To timestamp.", nameof(query));
        }

        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset cursorDate = default;
        Guid cursorId = Guid.Empty;
        bool hasCursor = false;
        if (query.ContinuationToken is not null)
        {
            if (!AuditCursorToken.TryParse(query.ContinuationToken, out cursorDate, out cursorId))
            {
                throw new ArgumentException("Invalid continuation token.", nameof(query));
            }
            hasCursor = true;
        }

        IEnumerable<AuditRecord> filtered = _records
            .Where(r => r.Context.TenantId == query.TenantId.Value)
            .Where(r => query.ActorId is null || r.Actor.Id == query.ActorId)
            .Where(r => query.ActionCode is null || r.Action.Code == query.ActionCode)
            .Where(r => query.ResourceType is null || r.Resource.Type == query.ResourceType)
            .Where(r => query.ResourceId is null || r.Resource.Id == query.ResourceId)
            .Where(r => query.Outcome is null || r.Outcome == query.Outcome)
            .Where(r => query.From is null || r.OccurredAt >= query.From.Value)
            .Where(r => query.To is null || r.OccurredAt <= query.To.Value)
            .Where(r => query.CorrelationId is null || r.Context.CorrelationId == query.CorrelationId)
            .Where(r => query.ExecutionPlane is null || r.Context.ExecutionPlane == query.ExecutionPlane)
            .Where(r => query.OrganizationId is null || r.Context.OrganizationId == query.OrganizationId)
            .Where(r => query.ImpersonatorId is null || r.Impersonation?.ImpersonatorId == query.ImpersonatorId)
            .Where(r => query.SecurityClassification is null || r.SecurityClassification == query.SecurityClassification);

        long? totalCount = query.IncludeTotalCount ? filtered.LongCount() : null;

        filtered = query.SortDirection == AuditSortDirection.Descending
            ? filtered.OrderByDescending(r => r.OccurredAt.UtcTicks).ThenByDescending(r => r.Id)
            : filtered.OrderBy(r => r.OccurredAt.UtcTicks).ThenBy(r => r.Id);

        if (hasCursor)
        {
            var cursorTicks = cursorDate.UtcTicks;
            filtered = query.SortDirection == AuditSortDirection.Descending
                ? filtered.Where(r => r.OccurredAt.UtcTicks < cursorTicks || (r.OccurredAt.UtcTicks == cursorTicks && r.Id < cursorId))
                : filtered.Where(r => r.OccurredAt.UtcTicks > cursorTicks || (r.OccurredAt.UtcTicks == cursorTicks && r.Id > cursorId));
        }

        var page = filtered.Take(query.PageSize + 1).ToList();
        var hasMore = page.Count > query.PageSize;

        if (hasMore) page.RemoveAt(page.Count - 1);

        var nextCursor = hasMore ? AuditCursorToken.Create(page[^1].OccurredAt, page[^1].Id) : null;
        return ValueTask.FromResult(new AuditQueryResult(page, nextCursor, hasMore, totalCount));
    }
}

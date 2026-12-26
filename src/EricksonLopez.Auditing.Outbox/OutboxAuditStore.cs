// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;

namespace EricksonLopez.Auditing.Outbox;

/// <summary>
/// Provides an audit store decorator that writes audit records to a transactional outbox rather than directly to the audit tables,
/// ensuring atomic commits alongside business data while supporting <see cref="IAuditChainHeadProvider"/> for HMAC chain continuity.
/// </summary>
public sealed class OutboxAuditStore : IAuditStore, IAuditChainHeadProvider
{
    private sealed class TransactionStagingState
    {
        public readonly ConcurrentDictionary<string, string?> PendingHashesByTenant = new(StringComparer.Ordinal);
        public int CompletionHookRegistered;
    }

    private readonly IOutboxMessageService _outbox;
    private readonly IAuditRecordReader? _reader;
    private readonly ConcurrentDictionary<string, string?> _latestHashesByTenant = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<Transaction, TransactionStagingState> _pendingTxStates = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxAuditStore"/> class without an audit reader,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="outbox">The outbox message service.</param>
    /// <exception cref="ArgumentNullException"><paramref name="outbox"/> is <see langword="null"/>.</exception>
    public OutboxAuditStore(IOutboxMessageService outbox)
        : this(outbox, reader: null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OutboxAuditStore"/> class.</summary>
    /// <param name="outbox">The outbox message service.</param>
    /// <param name="reader">The optional read store used to serve <see cref="QueryAsync"/> requests and initial chain head lookups.</param>
    /// <exception cref="ArgumentNullException"><paramref name="outbox"/> is <see langword="null"/>.</exception>
    public OutboxAuditStore(IOutboxMessageService outbox, IAuditRecordReader? reader = null)
    {
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _reader = reader;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var payload = JsonSerializer.Serialize(record, OutboxJsonContext.Default.AuditRecord);
        await _outbox.AppendMessageAsync("AuditRecordCreated", payload, cancellationToken).ConfigureAwait(false);

        var tenantKey = record.Context.TenantId.Value ?? string.Empty;
        PublishTentativeOrCommittedHead(tenantKey, record.IntegrityHash);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        var payload = JsonSerializer.Serialize(records, OutboxJsonContext.Default.IReadOnlyListAuditRecord);
        await _outbox.AppendMessageAsync("AuditRecordBatchCreated", payload, cancellationToken).ConfigureAwait(false);

        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            var tenantKey = r.Context.TenantId.Value ?? string.Empty;
            PublishTentativeOrCommittedHead(tenantKey, r.IntegrityHash);
        }
    }

    /// <inheritdoc />
    public async ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        var tenantKey = tenantId.Value ?? string.Empty;

        var ambientTx = Transaction.Current;
        if (ambientTx is not null &&
            _pendingTxStates.TryGetValue(ambientTx, out var txState) &&
            txState.PendingHashesByTenant.TryGetValue(tenantKey, out var pendingHash))
        {
            return pendingHash;
        }

        if (_latestHashesByTenant.TryGetValue(tenantKey, out var cachedHash))
        {
            return cachedHash;
        }

        if (_reader is not null)
        {
            var query = new AuditQuery { TenantId = tenantId, PageSize = 1, SortDirection = AuditSortDirection.Descending };
            var result = await _reader.QueryAsync(query, cancellationToken).ConfigureAwait(false);
            var persistedHash = result.Records.Count > 0 ? result.Records[0].IntegrityHash : null;
            _latestHashesByTenant.TryAdd(tenantKey, persistedHash);
            return persistedHash;
        }

        return null;
    }

    /// <summary>
    /// Invalidates the cached integrity chain head for the specified tenant (for example, after an explicit database transaction rollback).
    /// </summary>
    /// <param name="tenantId">The tenant identifier whose cached chain head should be cleared.</param>
    public void InvalidateTenantChainHead(TenantId tenantId)
    {
        var tenantKey = tenantId.Value ?? string.Empty;
        _latestHashesByTenant.TryRemove(tenantKey, out _);
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Querying the audit store is not supported through the outbox decorator when no <see cref="IAuditRecordReader"/> is configured.</exception>
    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        if (_reader is not null)
        {
            return _reader.QueryAsync(query, cancellationToken);
        }

        throw new NotSupportedException("Querying the audit store is not supported through the Outbox decorator. Resolve a direct IAuditStore implementation for queries.");
    }

    private void PublishTentativeOrCommittedHead(string tenantKey, string? integrityHash)
    {
        var ambientTx = Transaction.Current;
        if (ambientTx is null)
        {
            _latestHashesByTenant[tenantKey] = integrityHash;
            return;
        }

        var txState = _pendingTxStates.GetOrCreateValue(ambientTx);
        txState.PendingHashesByTenant[tenantKey] = integrityHash;

        if (Interlocked.Exchange(ref txState.CompletionHookRegistered, 1) == 0)
        {
            ambientTx.TransactionCompleted += (_, args) =>
            {
                if (args.Transaction?.TransactionInformation.Status == TransactionStatus.Committed)
                {
                    foreach (var kvp in txState.PendingHashesByTenant)
                    {
                        _latestHashesByTenant[kvp.Key] = kvp.Value;
                    }
                }
            };
        }
    }
}

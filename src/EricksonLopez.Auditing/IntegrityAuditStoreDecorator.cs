// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing.Threading;
using Polly;
using Polly.Retry;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides cryptographic HMAC-SHA256 integrity chaining for an <see cref="IAuditStore"/>
/// before records are persisted to the underlying store.
/// </summary>
public sealed class IntegrityAuditStoreDecorator :
    ITransactionalAuditStore,
    IAuditChainHeadProvider,
    ITransactionalAuditChainHeadProvider,
    IAuditStoreDecorator,
    IAsyncDisposable,
    IDisposable
{
    private readonly IAuditStore _innerStore;
    private readonly HmacAuditIntegrityService _integrityService;
    private readonly KeyedSemaphoreSlim _keyedLocks;
    private readonly IAuditSensitivityPipeline? _sensitivityPipeline;
    private readonly ConditionalWeakTable<IDbTransaction, ConcurrentDictionary<string, string?>> _txChainHeads = new();

    private static readonly ResiliencePipeline _retryPipeline = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            ShouldHandle = new PredicateBuilder().Handle<Exception>(static ex => ex is not OperationCanceledException),
            Delay = TimeSpan.FromMilliseconds(50),
            MaxRetryAttempts = 5,
            BackoffType = DelayBackoffType.Exponential,
            // Stryker disable once Boolean : Equivalent mutation - retry jitter timing is non-deterministic in unit tests
            UseJitter = true
        })
        .Build();

    /// <summary>
    /// Initializes a new instance of the <see cref="IntegrityAuditStoreDecorator"/> class with default locking,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="innerStore">The underlying audit store where records are persisted.</param>
    /// <param name="integrityService">The service used to compute HMAC integrity hashes.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="innerStore"/> or <paramref name="integrityService"/> is <see langword="null"/>.
    /// </exception>
    public IntegrityAuditStoreDecorator(
        IAuditStore innerStore,
        HmacAuditIntegrityService integrityService)
        : this(innerStore, integrityService, keyedLocks: null, sensitivityPipeline: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IntegrityAuditStoreDecorator"/> class.
    /// </summary>
    /// <param name="innerStore">The underlying audit store where records are persisted.</param>
    /// <param name="integrityService">The service used to compute HMAC integrity hashes.</param>
    /// <param name="keyedLocks">Optional keyed concurrency lock primitive for per-tenant serialization.</param>
    /// <param name="sensitivityPipeline">Optional sensitivity pipeline executed prior to HMAC calculation.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="innerStore"/> or <paramref name="integrityService"/> is <see langword="null"/>.
    /// </exception>
    public IntegrityAuditStoreDecorator(
        IAuditStore innerStore,
        HmacAuditIntegrityService integrityService,
        KeyedSemaphoreSlim? keyedLocks = null,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
    {
        _innerStore = innerStore ?? throw new ArgumentNullException(nameof(innerStore));
        _integrityService = integrityService ?? throw new ArgumentNullException(nameof(integrityService));
        _keyedLocks = keyedLocks ?? new KeyedSemaphoreSlim();
        _sensitivityPipeline = sensitivityPipeline;
    }

    IAuditStore IAuditStoreDecorator.InnerStore => _innerStore;

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        var tenantKey = record.Context.TenantId.Value;
        using (await _keyedLocks.LockAsync(tenantKey, cancellationToken).ConfigureAwait(false))
        {
            int attempt = 0;
            await _retryPipeline.ExecuteAsync(async ct =>
            {
                if (attempt > 0 && await IsRecordAlreadyPersistedAsync(record, ct).ConfigureAwait(false))
                {
                    return;
                }

                attempt++;
                var previousHash = await ResolvePreviousHashAsync(record.Context.TenantId, ct).ConfigureAwait(false);
                var secureRecord = SealRecord(record, previousHash);
                await _innerStore.AppendAsync(secureRecord, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The inner store does not implement <see cref="ITransactionalAuditStore"/>.</exception>
    public async ValueTask AppendAsync(
        AuditRecord record,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(connection);

        if (_innerStore is not ITransactionalAuditStore txStore)
        {
            throw new NotSupportedException($"Inner store '{_innerStore.GetType().Name}' does not implement {nameof(ITransactionalAuditStore)}.");
        }

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        var tenantKey = record.Context.TenantId.Value;
        using (await _keyedLocks.LockAsync(tenantKey, cancellationToken).ConfigureAwait(false))
        {
            var previousHash = await ResolveTransactionalPreviousHashAsync(
                record.Context.TenantId,
                connection,
                transaction,
                cancellationToken).ConfigureAwait(false);

            var secureRecord = SealRecord(record, previousHash);
            await txStore.AppendAsync(secureRecord, connection, transaction, cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                var txHeads = _txChainHeads.GetOrCreateValue(transaction);
                txHeads[tenantKey] = secureRecord.IntegrityHash;
            }
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0) return;

        if (HasSingleTenant(records))
        {
            await AppendSingleTenantBatchAsync(records[0].Context.TenantId, records, cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var tenantGroup in records.GroupBy(r => r.Context.TenantId))
        {
            var tenantRecords = tenantGroup.ToList();
            await AppendSingleTenantBatchAsync(tenantGroup.Key, tenantRecords, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask AppendSingleTenantBatchAsync(
        TenantId tenantId,
        IReadOnlyList<AuditRecord> tenantRecords,
        CancellationToken cancellationToken)
    {
        var tenantKey = tenantId.Value;
        using (await _keyedLocks.LockAsync(tenantKey, cancellationToken).ConfigureAwait(false))
        {
            int attempt = 0;
            await _retryPipeline.ExecuteAsync(async ct =>
            {
                if (attempt > 0 && await AreAllRecordsPersistedAsync(tenantRecords, ct).ConfigureAwait(false))
                {
                    return;
                }

                attempt++;
                var previousHash = await ResolvePreviousHashAsync(tenantId, ct).ConfigureAwait(false);
                var secureRecords = new List<AuditRecord>(tenantRecords.Count);

                for (int i = 0; i < tenantRecords.Count; i++)
                {
                    var record = _sensitivityPipeline is not null
                        ? await _sensitivityPipeline.SanitizeAsync(tenantRecords[i], ct).ConfigureAwait(false)
                        : tenantRecords[i];

                    var secureRecord = SealRecord(record, previousHash);
                    secureRecords.Add(secureRecord);
                    previousHash = secureRecord.IntegrityHash;
                }

                await _innerStore.AppendBatchAsync(secureRecords, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The inner store does not implement <see cref="ITransactionalAuditStore"/>.</exception>
    public async ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(connection);
        if (records.Count == 0) return;

        if (_innerStore is not ITransactionalAuditStore txStore)
        {
            throw new NotSupportedException($"Inner store '{_innerStore.GetType().Name}' does not implement {nameof(ITransactionalAuditStore)}.");
        }

        if (HasSingleTenant(records))
        {
            await AppendTransactionalSingleTenantBatchAsync(
                txStore,
                records[0].Context.TenantId,
                records,
                connection,
                transaction,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var tenantGroup in records.GroupBy(r => r.Context.TenantId))
        {
            var tenantRecords = tenantGroup.ToList();
            await AppendTransactionalSingleTenantBatchAsync(
                txStore,
                tenantGroup.Key,
                tenantRecords,
                connection,
                transaction,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask AppendTransactionalSingleTenantBatchAsync(
        ITransactionalAuditStore txStore,
        TenantId tenantId,
        IReadOnlyList<AuditRecord> tenantRecords,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var tenantKey = tenantId.Value;
        using (await _keyedLocks.LockAsync(tenantKey, cancellationToken).ConfigureAwait(false))
        {
            var previousHash = await ResolveTransactionalPreviousHashAsync(
                tenantId,
                connection,
                transaction,
                cancellationToken).ConfigureAwait(false);

            var secureRecords = new List<AuditRecord>(tenantRecords.Count);
            for (int i = 0; i < tenantRecords.Count; i++)
            {
                var record = _sensitivityPipeline is not null
                    ? await _sensitivityPipeline.SanitizeAsync(tenantRecords[i], cancellationToken).ConfigureAwait(false)
                    : tenantRecords[i];

                var secureRecord = SealRecord(record, previousHash);
                secureRecords.Add(secureRecord);
                previousHash = secureRecord.IntegrityHash;
            }

            await txStore.AppendBatchAsync(secureRecords, connection, transaction, cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                var txHeads = _txChainHeads.GetOrCreateValue(transaction);
                txHeads[tenantKey] = previousHash;
            }
        }
    }

    private static bool HasSingleTenant(IReadOnlyList<AuditRecord> records)
    {
        var firstTenant = records[0].Context.TenantId;
        for (int i = 1; i < records.Count; i++)
        {
            if (records[i].Context.TenantId != firstTenant)
            {
                return false;
            }
        }
        // Stryker disable once Boolean : Equivalent mutation - GroupBy path produces identical single-tenant batches
        return true;
    }

    private AuditRecord SealRecord(AuditRecord record, string? previousHash)
    {
        var effectiveRecord = record;
        if (string.IsNullOrWhiteSpace(effectiveRecord.KeyId))
        {
            var activeKeyId = _integrityService.KeyProvider.GetCurrentKeyId(effectiveRecord.Context.TenantId);
            if (!string.IsNullOrWhiteSpace(activeKeyId))
            {
                effectiveRecord = effectiveRecord with { KeyId = activeKeyId };
            }
        }

        var integrityHash = _integrityService.ComputeHash(effectiveRecord, previousHash);
        return effectiveRecord with
        {
            PreviousHash = previousHash,
            IntegrityHash = integrityHash
        };
    }

    private async ValueTask<string?> ResolvePreviousHashAsync(TenantId tenantId, CancellationToken cancellationToken)
    {
        if (_innerStore is IAuditChainHeadProvider headProvider)
        {
            return await headProvider.GetLatestIntegrityHashAsync(tenantId, cancellationToken).ConfigureAwait(false);
        }

        var query = new AuditQuery { TenantId = tenantId, PageSize = 1, SortDirection = AuditSortDirection.Descending };
        var queryResult = await _innerStore.QueryAsync(query, cancellationToken).ConfigureAwait(false);
        return queryResult.Records.Count > 0 ? queryResult.Records[0].IntegrityHash : null;
    }

    private async ValueTask<string?> ResolveTransactionalPreviousHashAsync(
        TenantId tenantId,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var tenantKey = tenantId.Value;
        if (transaction is not null &&
            _txChainHeads.TryGetValue(transaction, out var txHeads) &&
            txHeads.TryGetValue(tenantKey, out var cachedHash))
        {
            return cachedHash;
        }

        if (_innerStore is ITransactionalAuditChainHeadProvider txHeadProvider)
        {
            return await txHeadProvider.GetLatestIntegrityHashAsync(tenantId, connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        return await ResolvePreviousHashAsync(tenantId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> IsRecordAlreadyPersistedAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        try
        {
            var query = new AuditQuery
            {
                TenantId = record.Context.TenantId,
                From = record.OccurredAt,
                To = record.OccurredAt,
                PageSize = 50,
                SortDirection = AuditSortDirection.Descending
            };
            var result = await _innerStore.QueryAsync(query, cancellationToken).ConfigureAwait(false);
            foreach (var persisted in result.Records)
            {
                if (persisted.Id == record.Id)
                {
                    return true;
                }
            }
        }
        catch (NotSupportedException)
        {
            // Write-only inner store (e.g. Outbox without reader)
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Fall through to retry attempt
        }

        return false;
    }

    private async ValueTask<bool> AreAllRecordsPersistedAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken)
    {
        for (int i = 0; i < records.Count; i++)
        {
            if (!await IsRecordAlreadyPersistedAsync(records[i], cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        return ResolvePreviousHashAsync(tenantId, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask<string?> GetLatestIntegrityHashAsync(
        TenantId tenantId,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        return ResolveTransactionalPreviousHashAsync(tenantId, connection, transaction, cancellationToken);
    }

    /// <summary>
    /// Asynchronously disposes the internal keyed locks and the underlying inner audit store.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        _keyedLocks.Dispose();
        if (_innerStore is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (_innerStore is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <summary>
    /// Disposes the internal keyed locks and the underlying inner audit store if it implements <see cref="IDisposable"/>.
    /// </summary>
    public void Dispose()
    {
        _keyedLocks.Dispose();
        if (_innerStore is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <inheritdoc/>
    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        return _innerStore.QueryAsync(query, cancellationToken);
    }
}

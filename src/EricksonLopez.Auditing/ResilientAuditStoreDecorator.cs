// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides failure resilience policies (<see cref="AuditFailureBehavior"/>) and critical action protection
/// for an underlying <see cref="IAuditStore"/>.
/// </summary>
public sealed partial class ResilientAuditStoreDecorator :
    ITransactionalAuditStore,
    IAuditChainHeadProvider,
    ITransactionalAuditChainHeadProvider,
    IAuditStoreDecorator,
    IAsyncDisposable,
    IDisposable
{
    private readonly IAuditStore _innerStore;
    private readonly AuditConfiguration _configuration;
    private readonly ILogger<ResilientAuditStoreDecorator>? _logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Failed to persist audit record {RecordId} for tenant {TenantId}. Action: {ActionCode}. Failure behavior policy: {Policy}")]
    private static partial void LogAppendWarning(ILogger logger, Exception ex, Guid recordId, string tenantId, string actionCode, AuditFailureBehavior policy);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Failed to persist batch of {Count} audit records for tenant {TenantId}. Failure behavior policy: {Policy}")]
    private static partial void LogAppendBatchWarning(ILogger logger, Exception ex, int count, string tenantId, AuditFailureBehavior policy);

    /// <summary>Initializes a new instance of the <see cref="ResilientAuditStoreDecorator"/> class.</summary>
    /// <param name="innerStore">The underlying audit store to decorate.</param>
    /// <param name="configuration">The audit configuration defining failure behaviors.</param>
    /// <param name="logger">Optional logger for diagnostic warnings when operating in FailOpen mode.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerStore"/> or <paramref name="configuration"/> is <see langword="null"/>.</exception>
    public ResilientAuditStoreDecorator(
        IAuditStore innerStore,
        AuditConfiguration configuration,
        ILogger<ResilientAuditStoreDecorator>? logger = null)
    {
        _innerStore = innerStore ?? throw new ArgumentNullException(nameof(innerStore));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger;
    }

    IAuditStore IAuditStoreDecorator.InnerStore => _innerStore;

    [JsonSerializable(typeof(AuditRecord))]
    [JsonSerializable(typeof(IReadOnlyList<AuditRecord>))]
    [JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    [JsonSerializable(typeof(System.Collections.Immutable.ImmutableDictionary<string, string>))]
    private sealed partial class ResilientAuditStoreJsonContext : JsonSerializerContext
    {
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            if (IsMandatoryFailClosedRecord(record) && TryFindBufferedDecorator(_innerStore, out var buffered))
            {
                await buffered!.AppendBypassingBufferAsync(record, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _innerStore.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            if (_logger is not null)
            {
                LogAppendWarning(_logger, ex, record.Id, record.Context.TenantId, record.Action.Code, _configuration.DefaultFailureBehavior);
            }

            if (ShouldPropagate(record))
            {
                throw;
            }

            if (_configuration.DefaultFailureBehavior == AuditFailureBehavior.Deferred)
            {
                await EnqueueDeferredAsync(record).ConfigureAwait(false);
            }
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

        try
        {
            await txStore.AppendAsync(record, connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            if (_logger is not null)
            {
                LogAppendWarning(_logger, ex, record.Id, record.Context.TenantId, record.Action.Code, _configuration.DefaultFailureBehavior);
            }

            if (ShouldPropagate(record))
            {
                throw;
            }

            if (_configuration.DefaultFailureBehavior == AuditFailureBehavior.Deferred)
            {
                await EnqueueDeferredAsync(record).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        if (records.Count == 0)
            return;

        try
        {
            if (ContainsMandatoryFailClosedRecord(records) && TryFindBufferedDecorator(_innerStore, out var buffered))
            {
                foreach (var record in records)
                {
                    await buffered!.AppendBypassingBufferAsync(record, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await _innerStore.AppendBatchAsync(records, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            if (_logger is not null)
            {
                LogAppendBatchWarning(_logger, ex, records.Count, records[0].Context.TenantId, _configuration.DefaultFailureBehavior);
            }

            if (ShouldPropagateBatch(records))
            {
                throw;
            }

            if (_configuration.DefaultFailureBehavior == AuditFailureBehavior.Deferred)
            {
                await EnqueueDeferredBatchAsync(records).ConfigureAwait(false);
            }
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

        if (records.Count == 0)
            return;

        if (_innerStore is not ITransactionalAuditStore txStore)
        {
            throw new NotSupportedException($"Inner store '{_innerStore.GetType().Name}' does not implement {nameof(ITransactionalAuditStore)}.");
        }

        try
        {
            await txStore.AppendBatchAsync(records, connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            if (_logger is not null)
            {
                LogAppendBatchWarning(_logger, ex, records.Count, records[0].Context.TenantId, _configuration.DefaultFailureBehavior);
            }

            if (ShouldPropagateBatch(records))
            {
                throw;
            }

            if (_configuration.DefaultFailureBehavior == AuditFailureBehavior.Deferred)
            {
                await EnqueueDeferredBatchAsync(records).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        return _innerStore.QueryAsync(query, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        if (_innerStore is IAuditChainHeadProvider headProvider)
        {
            return await headProvider.GetLatestIntegrityHashAsync(tenantId, cancellationToken).ConfigureAwait(false);
        }

        var query = new AuditQuery { TenantId = tenantId, PageSize = 1, SortDirection = AuditSortDirection.Descending };
        var result = await _innerStore.QueryAsync(query, cancellationToken).ConfigureAwait(false);
        return result.Records.Count > 0 ? result.Records[0].IntegrityHash : null;
    }

    /// <inheritdoc/>
    public ValueTask<string?> GetLatestIntegrityHashAsync(
        TenantId tenantId,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        if (_innerStore is ITransactionalAuditChainHeadProvider txHeadProvider)
        {
            return txHeadProvider.GetLatestIntegrityHashAsync(tenantId, connection, transaction, cancellationToken);
        }

        return GetLatestIntegrityHashAsync(tenantId, cancellationToken);
    }

    /// <summary>
    /// Asynchronously disposes the underlying inner audit store if it implements <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/>.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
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
    /// Disposes the underlying inner audit store if it implements <see cref="IDisposable"/>.
    /// </summary>
    public void Dispose()
    {
        if (_innerStore is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static bool TryFindBufferedDecorator(IAuditStore store, out BufferedAuditStoreDecorator? buffered)
    {
        var current = store;
        while (current is not null)
        {
            if (current is BufferedAuditStoreDecorator b)
            {
                buffered = b;
                return true;
            }

            if (current is IAuditStoreDecorator decorator)
            {
                current = decorator.InnerStore;
            }
            else
            {
                break;
            }
        }

        buffered = null;
        return false;
    }

    private static async Task EnqueueDeferredAsync(AuditRecord record)
    {
        try
        {
            var dlqPath = Path.Combine(Path.GetTempPath(), $"audit-deferred-{record.Id:N}.json");
            var json = JsonSerializer.Serialize(record, ResilientAuditStoreJsonContext.Default.AuditRecord);
            await File.WriteAllTextAsync(dlqPath, json).ConfigureAwait(false);
            // Stryker disable once all : Best-effort OS-specific ACL hardening varies across Windows and Linux CI hosts
            BufferedAuditStoreDecorator.TryRestrictFilePermissions(dlqPath);
        }
        catch
        {
            // Suppress fallback errors to preserve resilience contract
        }
    }

    private static async Task EnqueueDeferredBatchAsync(IReadOnlyList<AuditRecord> records)
    {
        try
        {
            var dlqPath = Path.Combine(Path.GetTempPath(), $"audit-deferred-batch-{Guid.NewGuid():N}.json");
            var json = JsonSerializer.Serialize(records, ResilientAuditStoreJsonContext.Default.IReadOnlyListAuditRecord);
            await File.WriteAllTextAsync(dlqPath, json).ConfigureAwait(false);
            // Stryker disable once all : Best-effort OS-specific ACL hardening varies across Windows and Linux CI hosts
            BufferedAuditStoreDecorator.TryRestrictFilePermissions(dlqPath);
        }
        catch
        {
            // Suppress fallback errors to preserve resilience contract
        }
    }

    private bool ShouldPropagate(AuditRecord record)
    {
        if (IsMandatoryFailClosedRecord(record))
        {
            return true;
        }

        return _configuration.DefaultFailureBehavior == AuditFailureBehavior.FailClosed;
    }

    private bool ShouldPropagateBatch(IReadOnlyList<AuditRecord> records)
    {
        return ContainsMandatoryFailClosedRecord(records)
            || _configuration.DefaultFailureBehavior == AuditFailureBehavior.FailClosed;
    }

    private bool ContainsMandatoryFailClosedRecord(IReadOnlyList<AuditRecord> records)
    {
        for (int i = 0; i < records.Count; i++)
        {
            if (IsMandatoryFailClosedRecord(records[i]))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsMandatoryFailClosedRecord(AuditRecord record)
    {
        if (record.SecurityClassification is AuditSecurityClassification.Genesis or AuditSecurityClassification.BreakGlass)
        {
            return true;
        }

        if (record.Context.ExecutionPlane == AuditExecutionPlane.Bootstrap)
        {
            return true;
        }

        if (_configuration.FailClosedOnImpersonation && record.Impersonation is not null)
        {
            return true;
        }

        return _configuration.CriticalActionCodes.Contains(record.Action.Code);
    }
}

// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides pre-persistence sensitivity sanitization (denylist stripping, redaction, truncation, and field encryption)
/// for an <see cref="IAuditStore"/> so that downstream decorators (such as HMAC integrity signing and channel buffering)
/// operate exclusively on sanitized records.
/// </summary>
public sealed class SensitivityAuditStoreDecorator :
    ITransactionalAuditStore,
    IAuditChainHeadProvider,
    ITransactionalAuditChainHeadProvider,
    IAuditStoreDecorator,
    IAsyncDisposable,
    IDisposable
{
    private readonly IAuditStore _innerStore;
    private readonly IAuditSensitivityPipeline _sensitivityPipeline;

    /// <summary>
    /// Initializes a new instance of the <see cref="SensitivityAuditStoreDecorator"/> class.
    /// </summary>
    /// <param name="innerStore">The inner audit store to receive sanitized records.</param>
    /// <param name="sensitivityPipeline">The sensitivity pipeline used to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerStore"/> or <paramref name="sensitivityPipeline"/> is <see langword="null"/>.</exception>
    public SensitivityAuditStoreDecorator(
        IAuditStore innerStore,
        IAuditSensitivityPipeline sensitivityPipeline)
    {
        _innerStore = innerStore ?? throw new ArgumentNullException(nameof(innerStore));
        _sensitivityPipeline = sensitivityPipeline ?? throw new ArgumentNullException(nameof(sensitivityPipeline));
    }

    IAuditStore IAuditStoreDecorator.InnerStore => _innerStore;

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var sanitized = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        await _innerStore.AppendAsync(sanitized, cancellationToken).ConfigureAwait(false);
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

        var sanitized = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        await txStore.AppendAsync(sanitized, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0) return;

        var sanitizedRecords = await SanitizeBatchAsync(records, cancellationToken).ConfigureAwait(false);
        await _innerStore.AppendBatchAsync(sanitizedRecords, cancellationToken).ConfigureAwait(false);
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

        var sanitizedRecords = await SanitizeBatchAsync(records, cancellationToken).ConfigureAwait(false);
        await txStore.AppendBatchAsync(sanitizedRecords, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<List<AuditRecord>> SanitizeBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken)
    {
        var sanitizedRecords = new List<AuditRecord>(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            var sanitized = await _sensitivityPipeline.SanitizeAsync(records[i], cancellationToken).ConfigureAwait(false);
            sanitizedRecords.Add(sanitized);
        }

        return sanitizedRecords;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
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
}

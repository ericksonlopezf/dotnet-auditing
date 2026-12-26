// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Outbox;

/// <summary>
/// Background processor that polls an <see cref="IOutboxMessageStore"/>, deserializes staged audit records,
/// and dispatches them idempotently to a target <see cref="IAuditRecordWriter"/> / <see cref="IAuditStore"/>.
/// </summary>
public sealed class OutboxBackgroundProcessor : IAsyncDisposable, IDisposable
{
    private const int _maxRecentIdCacheSize = 4096;

    private readonly IOutboxMessageStore _outboxStore;
    private readonly IAuditRecordWriter _targetWriter;
    private readonly IAuditRecordReader? _reader;
    private readonly int _batchSize;
    private readonly TimeSpan _pollInterval;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<Guid> _dispatchedIds = new();
    private readonly Queue<Guid> _dispatchedOrder = new();
    private readonly Lock _dedupLock = new();
    private Task? _workerTask;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="OutboxBackgroundProcessor"/> class.</summary>
    /// <param name="outboxStore">The outbox store containing pending audit messages.</param>
    /// <param name="targetWriter">The target audit store writer to receive deserialized audit records.</param>
    /// <param name="batchSize">The maximum number of outbox messages processed per polling cycle.</param>
    /// <param name="pollInterval">The interval between polling cycles when the outbox is idle (defaults to 250 milliseconds when <see langword="null"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="outboxStore"/> or <paramref name="targetWriter"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is less than or equal to zero.</exception>
    public OutboxBackgroundProcessor(
        IOutboxMessageStore outboxStore,
        IAuditRecordWriter targetWriter,
        int batchSize,
        TimeSpan? pollInterval)
        : this(outboxStore, targetWriter, batchSize, pollInterval, reader: null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OutboxBackgroundProcessor"/> class.</summary>
    /// <param name="outboxStore">The outbox store containing pending audit messages.</param>
    /// <param name="targetWriter">The target audit store writer to receive deserialized audit records.</param>
    /// <param name="batchSize">The maximum number of outbox messages processed per polling cycle. The default value is <c>100</c>.</param>
    /// <param name="pollInterval">The interval between polling cycles when the outbox is idle (defaults to 250 milliseconds when <see langword="null"/>).</param>
    /// <param name="reader">The optional audit reader used to verify idempotent replay across process restarts.</param>
    /// <exception cref="ArgumentNullException"><paramref name="outboxStore"/> or <paramref name="targetWriter"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is less than or equal to zero.</exception>
    public OutboxBackgroundProcessor(
        IOutboxMessageStore outboxStore,
        IAuditRecordWriter targetWriter,
        int batchSize = 100,
        TimeSpan? pollInterval = null,
        IAuditRecordReader? reader = null)
    {
        _outboxStore = outboxStore ?? throw new ArgumentNullException(nameof(outboxStore));
        _targetWriter = targetWriter ?? throw new ArgumentNullException(nameof(targetWriter));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        _batchSize = batchSize;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
        _reader = reader ?? targetWriter as IAuditRecordReader;
    }

    /// <summary>Starts the background polling loop.</summary>
    public void Start()
    {
        if (_workerTask is not null) return;
        _workerTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    /// <summary>Stops the background polling loop and waits for any in-flight batch to finish.</summary>
    /// <param name="cancellationToken">A token to cancel waiting for shutdown.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous shutdown operation.</returns>
    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_workerTask is not null)
        {
            try
            {
                await _workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown
            }
        }
    }

    /// <summary>Processes a single batch of pending outbox messages immediately.</summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the number of outbox messages successfully processed.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    public async ValueTask<int> ProcessPendingBatchAsync(CancellationToken cancellationToken = default)
    {
        var pending = await _outboxStore.FetchPendingAsync(_batchSize, cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return 0;
        }

        int processedCount = 0;
        foreach (var message in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (string.Equals(message.EventType, "AuditRecordCreated", StringComparison.Ordinal))
                {
                    var record = JsonSerializer.Deserialize(message.Payload, OutboxJsonContext.Default.AuditRecord);
                    if (record is not null)
                    {
                        await DispatchSingleIdempotentAsync(record, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (string.Equals(message.EventType, "AuditRecordBatchCreated", StringComparison.Ordinal))
                {
                    var records = JsonSerializer.Deserialize(message.Payload, OutboxJsonContext.Default.IReadOnlyListAuditRecord);
                    if (records is { Count: > 0 })
                    {
                        await DispatchBatchIdempotentAsync(records, cancellationToken).ConfigureAwait(false);
                    }
                }

                await _outboxStore.MarkProcessedAsync(message.Id, cancellationToken).ConfigureAwait(false);
                processedCount++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                try
                {
                    await _outboxStore.MarkFailedAsync(message.Id, ex.Message, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Do not abort remaining messages or terminate the relay loop if MarkFailedAsync transiently fails.
                }
            }
        }

        return processedCount;
    }

    private async ValueTask DispatchSingleIdempotentAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        if (await IsAlreadyPersistedAsync(record, cancellationToken).ConfigureAwait(false))
        {
            TrackDispatched(record.Id);
            return;
        }

        try
        {
            await _targetWriter.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            TrackDispatched(record.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            if (await IsPersistedInStoreAsync(record, cancellationToken).ConfigureAwait(false))
            {
                TrackDispatched(record.Id);
                return;
            }

            throw;
        }
    }

    private async ValueTask DispatchBatchIdempotentAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken)
    {
        var pendingRecords = new List<AuditRecord>(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (!await IsAlreadyPersistedAsync(r, cancellationToken).ConfigureAwait(false))
            {
                pendingRecords.Add(r);
            }
        }

        if (pendingRecords.Count == 0)
        {
            return;
        }

        try
        {
            await _targetWriter.AppendBatchAsync(pendingRecords, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < pendingRecords.Count; i++)
            {
                TrackDispatched(pendingRecords[i].Id);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            bool allPersisted = true;
            for (int i = 0; i < pendingRecords.Count; i++)
            {
                if (!await IsPersistedInStoreAsync(pendingRecords[i], cancellationToken).ConfigureAwait(false))
                {
                    allPersisted = false;
                    break;
                }
            }

            if (allPersisted)
            {
                for (int i = 0; i < pendingRecords.Count; i++)
                {
                    TrackDispatched(pendingRecords[i].Id);
                }
                return;
            }

            throw;
        }
    }

    private async ValueTask<bool> IsAlreadyPersistedAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        lock (_dedupLock)
        {
            if (_dispatchedIds.Contains(record.Id))
            {
                return true;
            }
        }

        return await IsPersistedInStoreAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> IsPersistedInStoreAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        if (_reader is null || string.IsNullOrWhiteSpace(record.Context.TenantId.Value))
        {
            return false;
        }

        try
        {
            var query = new AuditQuery
            {
                TenantId = record.Context.TenantId,
                From = record.OccurredAt,
                To = record.OccurredAt,
                PageSize = 100
            };
            var result = await _reader.QueryAsync(query, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < result.Records.Count; i++)
            {
                if (result.Records[i].Id == record.Id)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Fall back to writer attempt if reader probe fails transiently
        }

        return false;
    }

    private void TrackDispatched(Guid id)
    {
        lock (_dedupLock)
        {
            if (!_dispatchedIds.Add(id))
            {
                return;
            }

            _dispatchedOrder.Enqueue(id);
            while (_dispatchedOrder.Count > _maxRecentIdCacheSize)
            {
                var evicted = _dispatchedOrder.Dequeue();
                _dispatchedIds.Remove(evicted);
            }
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var count = await ProcessPendingBatchAsync(cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                try
                {
                    await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Asynchronously stops the background polling loop and disposes the internal cancellation token source.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    /// <summary>
    /// Signals cancellation to the background polling loop and disposes the internal cancellation token source.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _cts.Dispose();
    }
}

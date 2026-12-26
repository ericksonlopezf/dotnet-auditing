// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Outbox;

/// <summary>Provides a thread-safe in-memory implementation of <see cref="IOutboxMessageStore"/>.</summary>
public sealed class InMemoryOutboxMessageStore : IOutboxMessageStore
{
    private readonly ConcurrentDictionary<Guid, OutboxAuditMessage> _pending = new();
    private readonly ConcurrentDictionary<Guid, OutboxAuditMessage> _processed = new();

    /// <summary>Gets the count of pending outbox messages awaiting relay.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>Gets the count of successfully processed outbox messages.</summary>
    public int ProcessedCount => _processed.Count;

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="eventType"/> or <paramref name="payload"/> is <see langword="null"/> or white-space.</exception>
    public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);

        var msg = new OutboxAuditMessage(Guid.NewGuid(), eventType, payload, DateTimeOffset.UtcNow);
        _pending[msg.Id] = msg;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is less than or equal to zero.</exception>
    public ValueTask<IReadOnlyList<OutboxAuditMessage>> FetchPendingAsync(int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var items = _pending.Values
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Take(batchSize)
            .ToList();

        return ValueTask.FromResult<IReadOnlyList<OutboxAuditMessage>>(items);
    }

    /// <inheritdoc />
    public ValueTask MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        if (_pending.TryRemove(messageId, out var msg))
        {
            _processed[messageId] = msg;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask MarkFailedAsync(Guid messageId, string errorMessage, CancellationToken cancellationToken = default)
    {
        if (_pending.TryGetValue(messageId, out var existing))
        {
            _pending[messageId] = existing with
            {
                RetryCount = existing.RetryCount + 1,
                LastError = errorMessage
            };
        }
        return ValueTask.CompletedTask;
    }
}

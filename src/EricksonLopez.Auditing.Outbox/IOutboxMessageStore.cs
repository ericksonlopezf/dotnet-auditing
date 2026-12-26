// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Outbox;

/// <summary>Defines a contract for storing, dequeuing, and acknowledging transactional outbox audit messages.</summary>
public interface IOutboxMessageStore : IOutboxMessageService
{
    /// <summary>Fetches up to <paramref name="batchSize"/> pending outbox messages ordered chronologically.</summary>
    /// <param name="batchSize">The maximum number of pending messages to fetch.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains a read-only list of pending <see cref="OutboxAuditMessage"/> items.
    /// </returns>
    ValueTask<IReadOnlyList<OutboxAuditMessage>> FetchPendingAsync(int batchSize, CancellationToken cancellationToken = default);

    /// <summary>Marks the specified outbox message as successfully dispatched and processed.</summary>
    /// <param name="messageId">The identifier of the processed outbox message.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) mark-processed operation.</returns>
    ValueTask MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>Records a failed delivery attempt for the specified outbox message.</summary>
    /// <param name="messageId">The identifier of the failed outbox message.</param>
    /// <param name="errorMessage">The error message describing the failure.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) mark-failed operation.</returns>
    ValueTask MarkFailedAsync(Guid messageId, string errorMessage, CancellationToken cancellationToken = default);
}

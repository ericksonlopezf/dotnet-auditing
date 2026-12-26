// Copyright © Erickson Lopez. MIT License.
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines the write-only persistence contract for appending immutable audit records (Interface Segregation Principle).
/// </summary>
public interface IAuditRecordWriter
{
    /// <summary>Appends a single audit record to the persistent store.</summary>
    /// <param name="record">The audit record to persist.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) append operation.</returns>
    ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default);

    /// <summary>Appends a collection of audit records to the persistent store in a single batch operation.</summary>
    /// <param name="records">The collection of audit records to persist.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) batch append operation.</returns>
    ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        CancellationToken cancellationToken = default);
}

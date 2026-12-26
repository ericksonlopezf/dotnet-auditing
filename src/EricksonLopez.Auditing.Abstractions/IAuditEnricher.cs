// Copyright © Erickson Lopez. MIT License.
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines a pipeline enricher capable of augmenting or transforming an <see cref="AuditRecord"/> before persistence.
/// </summary>
public interface IAuditEnricher
{
    /// <summary>
    /// Enriches the specified <paramref name="record"/> with ambient, environmental, or domain-specific attributes.
    /// </summary>
    /// <param name="record">The audit record to enrich.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the enriched <see cref="AuditRecord"/>.
    /// </returns>
    ValueTask<AuditRecord> EnrichAsync(AuditRecord record, CancellationToken cancellationToken = default);
}

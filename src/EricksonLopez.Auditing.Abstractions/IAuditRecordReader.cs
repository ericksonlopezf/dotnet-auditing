// Copyright © Erickson Lopez. MIT License.
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines the read-only persistence contract for querying and streaming immutable audit records (Interface Segregation Principle).
/// </summary>
public interface IAuditRecordReader
{
    /// <summary>Queries persisted audit records using the specified filter and pagination parameters.</summary>
    /// <param name="query">The query parameters and pagination options.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the paginated query results.
    /// </returns>
    ValueTask<AuditQueryResult> QueryAsync(
        AuditQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>Streams all persisted audit records matching the specified filter, automatically handling pagination.</summary>
    /// <param name="query">The query parameters. Pagination parameters are overridden internally.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>An async-enumerable sequence of matching audit records.</returns>
    async IAsyncEnumerable<AuditRecord> StreamAsync(
        AuditQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var currentQuery = query;
        while (!cancellationToken.IsCancellationRequested)
        {
            // Stryker disable once all : Equivalent mutation - ConfigureAwait boolean does not affect stream execution
            var result = await QueryAsync(currentQuery, cancellationToken).ConfigureAwait(false);

            foreach (var record in result.Records)
            {
                yield return record;
            }

            if (string.IsNullOrEmpty(result.NextPageToken))
            {
                break;
            }

            currentQuery = currentQuery with { ContinuationToken = result.NextPageToken };
        }
    }
}

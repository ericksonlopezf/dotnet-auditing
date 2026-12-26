// Copyright © Erickson Lopez. MIT License.
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides direct lookup of the latest cryptographic integrity hash for a given tenant without requiring full <see cref="IAuditRecordReader.QueryAsync"/> support.
/// </summary>
public interface IAuditChainHeadProvider
{
    /// <summary>
    /// Retrieves the <see cref="AuditRecord.IntegrityHash"/> of the most recently appended audit record for <paramref name="tenantId"/>,
    /// or <see langword="null"/> if no record exists yet.
    /// </summary>
    /// <param name="tenantId">The tenant identifier whose chain head is requested.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the latest integrity hash string, or <see langword="null"/> for a genesis record.
    /// </returns>
    ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default);
}

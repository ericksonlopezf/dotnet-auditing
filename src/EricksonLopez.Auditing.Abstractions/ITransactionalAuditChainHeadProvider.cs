// Copyright © Erickson Lopez. MIT License.
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines a transaction-enlisted provider for looking up the latest cryptographic integrity hash for a given tenant
/// using a caller-owned database connection and optional active transaction.
/// </summary>
public interface ITransactionalAuditChainHeadProvider
{
    /// <summary>
    /// Retrieves the <see cref="AuditRecord.IntegrityHash"/> of the most recently appended audit record for <paramref name="tenantId"/>
    /// within the specified <paramref name="connection"/> and <paramref name="transaction"/>, or <see langword="null"/> if no record exists yet.
    /// </summary>
    /// <param name="tenantId">The tenant identifier whose chain head is requested.</param>
    /// <param name="connection">The caller-managed database connection.</param>
    /// <param name="transaction">The optional active database transaction to query within.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the latest integrity hash string, or <see langword="null"/> for a genesis record.
    /// </returns>
    ValueTask<string?> GetLatestIntegrityHashAsync(
        TenantId tenantId,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default);
}

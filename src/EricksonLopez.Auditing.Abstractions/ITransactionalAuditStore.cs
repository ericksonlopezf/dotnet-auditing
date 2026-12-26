// Copyright © Erickson Lopez. MIT License.
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Extends <see cref="IAuditStore"/> with explicit ADO.NET connection and transaction enlistment so forensic security audit records commit or roll back atomically within an active Unit of Work transaction.
/// </summary>
public interface ITransactionalAuditStore : IAuditStore
{
    /// <summary>
    /// Appends a single immutable audit record using the caller-owned database connection and optional active transaction.
    /// </summary>
    /// <param name="record">The immutable audit record to persist.</param>
    /// <param name="connection">The caller-managed database connection.</param>
    /// <param name="transaction">The optional active database transaction to enlist into.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) append operation.</returns>
    ValueTask AppendAsync(
        AuditRecord record,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends an ordered batch of immutable audit records using the caller-owned database connection and optional active transaction.
    /// </summary>
    /// <param name="records">The ordered collection of audit records to persist.</param>
    /// <param name="connection">The caller-managed database connection.</param>
    /// <param name="transaction">The optional active database transaction to enlist into.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) batch append operation.</returns>
    ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default);
}

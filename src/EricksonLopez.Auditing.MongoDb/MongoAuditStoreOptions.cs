// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Auditing.MongoDb;

/// <summary>Represents configuration options for <see cref="MongoAuditStore"/>.</summary>
public sealed class MongoAuditStoreOptions
{
    /// <summary>Gets or sets the MongoDB collection name for storing audit records.</summary>
    /// <value>The target MongoDB collection name. The default value is <c>audit_records</c>.</value>
    public string CollectionName { get; set; } = "audit_records";

    /// <summary>Gets or sets the MongoDB database name hosting the audit records collection.</summary>
    /// <value>The target MongoDB database name. The default value is <c>AuditingDb</c>.</value>
    public string DatabaseName { get; set; } = "AuditingDb";

    /// <summary>
    /// Gets or sets a value indicating whether required compound, chain-uniqueness, and security query indexes are created idempotently on first use.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to create indexes idempotently on first write or query; otherwise, <see langword="false"/>.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool AutoCreateIndexes { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="MongoAuditStore.AppendBatchAsync"/> attempts to use multi-document MongoDB transactions on replica sets and sharded clusters, falling back to ordered bulk inserts on standalone servers.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to use multi-document transactions for batches when supported; otherwise, <see langword="false"/>.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool UseTransactionsForBatches { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum allowed serialized BSON document size in bytes before rejecting a write locally.
    /// </summary>
    /// <value>
    /// A positive integer specifying the maximum BSON payload size in bytes, or zero/negative to disable the local check.
    /// The default value is <c>16777216</c> bytes (16 MiB).
    /// </value>
    public int MaxDocumentBytes { get; set; } = 16 * 1024 * 1024;
}

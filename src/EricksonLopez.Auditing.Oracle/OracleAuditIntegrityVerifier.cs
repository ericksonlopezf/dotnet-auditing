// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace EricksonLopez.Auditing.Oracle;

/// <summary>Provides cryptographic HMAC chain verification for audit records stored in Oracle Database.</summary>
public sealed class OracleAuditIntegrityVerifier : IAuditIntegrityVerifier
{
    private readonly OracleAuditStoreOptions _options;
    private readonly HmacAuditIntegrityService _hmac;

    /// <summary>Initializes a new instance of the <see cref="OracleAuditIntegrityVerifier"/> class.</summary>
    /// <param name="options">The Oracle audit store configuration options.</param>
    /// <param name="hmac">The HMAC integrity service used to evaluate record hashes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="hmac"/> is <see langword="null"/>.</exception>
    public OracleAuditIntegrityVerifier(
        OracleAuditStoreOptions options,
        HmacAuditIntegrityService hmac)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _hmac = hmac ?? throw new ArgumentNullException(nameof(hmac));
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or empty.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Schema and table names are validated SQL identifiers configured via options.")]
    public async ValueTask<AuditIntegrityVerificationResult> VerifyChainAsync(
        string tenantId,
        DateTimeOffset from,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);

        using var connection = _options.ConnectionFactory();
        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        try
        {
            var sessionCmd = new CommandDefinition(
                "BEGIN DBMS_SESSION.SET_IDENTIFIER(:TenantId); END;",
                new { TenantId = tenantId },
                cancellationToken: cancellationToken);
            await connection.ExecuteAsync(sessionCmd).ConfigureAwait(false);

            var tableRef = string.IsNullOrEmpty(_options.Schema)
                ? _options.Table
                : $"{_options.Schema}.{_options.Table}";

            string? expectedPreviousHash = null;
            if (from > DateTimeOffset.MinValue)
            {
                var predecessorSql = $"""
                    SELECT "INTEGRITY_HASH"
                    FROM {tableRef}
                    WHERE "TENANT_ID" = :TenantId
                      AND "OCCURRED_AT" < :StartDate
                    ORDER BY "OCCURRED_AT" DESC, "ID" DESC
                    FETCH FIRST 1 ROWS ONLY
                    """;
                var predecessorCmd = new CommandDefinition(
                    predecessorSql,
                    new { TenantId = tenantId, StartDate = from.ToUniversalTime() },
                    cancellationToken: cancellationToken);
                expectedPreviousHash = OracleAuditStore.DecodeEmptyString(
                    await connection.ExecuteScalarAsync<string?>(predecessorCmd).ConfigureAwait(false));
            }

            var extendedProjection = _options.IncludeExtendedSecurityColumns
                ? ", " + """
                       "KEY_ID",
                       "EXECUTION_PLANE", "ORGANIZATION_ID", "SECURITY_CLASSIFICATION",
                       "IMPERSONATOR_TYPE", "IMPERSONATOR_ID", "IMPERSONATOR_NAME",
                       "IMPERSONATION_JUSTIFICATION", "IMPERSONATION_TICKET", "IMPERSONATION_SESSION_ID",
                       "METADATA_JSON"
                  """
                : string.Empty;

            var sql = $"""
                SELECT "ID", "OCCURRED_AT", "TENANT_ID", "SOURCE",
                       "ACTOR_TYPE", "ACTOR_ID", "ACTOR_NAME",
                       "ACTION_CODE",
                       "RESOURCE_TYPE", "RESOURCE_ID", "AGGREGATE_TYPE", "AGGREGATE_ID",
                       "OUTCOME", "ERROR_CODE",
                       "CORRELATION_ID", "CAUSATION_ID", "REQUEST_ID", "IP_ADDRESS", "USER_AGENT", "IDEMPOTENCY_KEY",
                       "CHANGES" AS "CHANGES_JSON",
                       "INTEGRITY_HASH", "PREVIOUS_HASH"{extendedProjection}
                FROM {tableRef}
                WHERE "TENANT_ID" = :TenantId
                  AND "OCCURRED_AT" >= :StartDate
                  AND "OCCURRED_AT" <= :EndDate
                ORDER BY "OCCURRED_AT" ASC, "ID" ASC
                """;

            var queryParams = new
            {
                TenantId = tenantId,
                StartDate = from.ToUniversalTime(),
                EndDate = until.ToUniversalTime()
            };

            int count = 0;

            await foreach (var row in StreamRowsAsync(connection, sql, queryParams, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                count++;

                var changes = DeserializeChanges(row.CHANGES_JSON);
                var metadata = DeserializeMetadata(row.METADATA_JSON);

                AuditImpersonation? impersonation = null;
                if (!string.IsNullOrWhiteSpace(row.IMPERSONATOR_ID) && !string.IsNullOrWhiteSpace(row.IMPERSONATION_JUSTIFICATION))
                {
                    var impType = row.IMPERSONATOR_TYPE.HasValue ? (AuditActorType)row.IMPERSONATOR_TYPE.Value : AuditActorType.User;
                    impersonation = new AuditImpersonation(
                        ImpersonatorId: row.IMPERSONATOR_ID,
                        Justification: row.IMPERSONATION_JUSTIFICATION,
                        TicketReference: OracleAuditStore.DecodeEmptyString(row.IMPERSONATION_TICKET),
                        SessionId: OracleAuditStore.DecodeEmptyString(row.IMPERSONATION_SESSION_ID),
                        ImpersonatorType: impType,
                        ImpersonatorDisplayName: OracleAuditStore.DecodeEmptyString(row.IMPERSONATOR_NAME));
                }

                var previousHash = OracleAuditStore.DecodeEmptyString(row.PREVIOUS_HASH);
                var integrityHash = OracleAuditStore.DecodeEmptyString(row.INTEGRITY_HASH);

                var record = new AuditRecord
                {
                    Id = Guid.Parse(row.ID),
                    OccurredAt = row.OCCURRED_AT.ToUniversalTime(),
                    Actor = new AuditActor((AuditActorType)row.ACTOR_TYPE, row.ACTOR_ID, OracleAuditStore.DecodeEmptyString(row.ACTOR_NAME)),
                    Action = new AuditAction(row.ACTION_CODE),
                    Resource = new AuditResource(
                        row.RESOURCE_TYPE,
                        row.RESOURCE_ID,
                        OracleAuditStore.DecodeEmptyString(row.AGGREGATE_TYPE),
                        OracleAuditStore.DecodeEmptyString(row.AGGREGATE_ID)),
                    Outcome = (AuditOutcome)row.OUTCOME,
                    ErrorCode = OracleAuditStore.DecodeEmptyString(row.ERROR_CODE),
                    Context = new AuditContext(
                        TenantId: row.TENANT_ID,
                        Source: row.SOURCE,
                        CorrelationId: OracleAuditStore.DecodeEmptyString(row.CORRELATION_ID),
                        CausationId: OracleAuditStore.DecodeEmptyString(row.CAUSATION_ID),
                        RequestId: OracleAuditStore.DecodeEmptyString(row.REQUEST_ID),
                        IpAddress: OracleAuditStore.DecodeEmptyString(row.IP_ADDRESS),
                        UserAgent: OracleAuditStore.DecodeEmptyString(row.USER_AGENT),
                        IdempotencyKey: OracleAuditStore.DecodeEmptyString(row.IDEMPOTENCY_KEY),
                        Metadata: metadata)
                    {
                        ExecutionPlane = (AuditExecutionPlane)row.EXECUTION_PLANE,
                        OrganizationId = OracleAuditStore.DecodeEmptyString(row.ORGANIZATION_ID)
                    },
                    Changes = changes,
                    IntegrityHash = integrityHash,
                    PreviousHash = previousHash,
                    KeyId = OracleAuditStore.DecodeEmptyString(row.KEY_ID),
                    Impersonation = impersonation,
                    SecurityClassification = (AuditSecurityClassification)row.SECURITY_CLASSIFICATION
                };

                if (!string.Equals(previousHash, expectedPreviousHash, StringComparison.Ordinal))
                {
                    return new AuditIntegrityVerificationResult(
                        IsValid: false,
                        VerifiedCount: count,
                        FirstFailedRecordId: record.Id,
                        FailureReason: "Chain break: previous_hash does not match predecessor's integrity_hash.");
                }

                if (!_hmac.Verify(record))
                {
                    return new AuditIntegrityVerificationResult(
                        IsValid: false,
                        VerifiedCount: count,
                        FirstFailedRecordId: record.Id,
                        FailureReason: "Integrity hash mismatch: record content has been tampered with.");
                }

                expectedPreviousHash = integrityHash;
            }

            return new AuditIntegrityVerificationResult(IsValid: true, VerifiedCount: count);
        }
        finally
        {
            await ClearSessionContextSafelyAsync(connection).ConfigureAwait(false);
        }
    }

    private static async Task OpenConnectionAsync(IDbConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
        {
            if (connection is DbConnection dbConn)
            {
                await dbConn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                connection.Open();
            }
        }
    }

    private static async Task ClearSessionContextSafelyAsync(IDbConnection connection)
    {
        if (connection.State != ConnectionState.Open) return;

        try
        {
            var clearCmd = new CommandDefinition(
                "BEGIN DBMS_SESSION.CLEAR_IDENTIFIER(); END;",
                cancellationToken: default);
            await connection.ExecuteAsync(clearCmd).ConfigureAwait(false);
        }
        catch (DbException)
        {
            // Swallow transient cleanup error so any primary SQL exception is never masked.
        }
        catch (InvalidOperationException)
        {
            // Connection may already be closing or faulted.
        }
    }

    private static async IAsyncEnumerable<IntegrityRow> StreamRowsAsync(
        IDbConnection connection,
        string sql,
        object param,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (connection is DbConnection dbConn)
        {
            await foreach (var row in dbConn.QueryUnbufferedAsync<IntegrityRow>(sql, param).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return row;
            }
            yield break;
        }

        foreach (var row in connection.Query<IntegrityRow>(
            new CommandDefinition(sql, param, flags: CommandFlags.None, cancellationToken: cancellationToken)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return row;
        }
    }

    private static AuditChange[]? DeserializeChanges(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;

        var dtos = System.Text.Json.JsonSerializer.Deserialize(json, AuditJsonContext.Default.ListAuditChangeDto);
        if (dtos is null || dtos.Count == 0) return null;

        var result = new AuditChange[dtos.Count];
        for (int i = 0; i < dtos.Count; i++)
        {
            var d = dtos[i];
            result[i] = new AuditChange(d.Field, d.OldValue, d.NewValue, d.IsRedacted);
        }

        return result;
    }

    private static Dictionary<string, string>? DeserializeMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var dict = System.Text.Json.JsonSerializer.Deserialize(json, AuditJsonContext.Default.DictionaryStringString);
        return dict is null || dict.Count == 0 ? null : dict;
    }

    [SuppressMessage("Minor Code Smell", "S3459:Unassigned auto-property", Justification = "Instantiated and mapped dynamically by Dapper.")]
    [SuppressMessage("Major Code Smell", "S1144:Unused private types or members", Justification = "Instantiated and mapped dynamically by Dapper.")]
    private sealed class IntegrityRow
    {
        public string ID { get; set; } = null!;
        public DateTimeOffset OCCURRED_AT { get; set; }
        public string TENANT_ID { get; set; } = null!;
        public string SOURCE { get; set; } = null!;
        public byte ACTOR_TYPE { get; set; }
        public string ACTOR_ID { get; set; } = null!;
        public string? ACTOR_NAME { get; set; }
        public string ACTION_CODE { get; set; } = null!;
        public string RESOURCE_TYPE { get; set; } = null!;
        public string RESOURCE_ID { get; set; } = null!;
        public string? AGGREGATE_TYPE { get; set; }
        public string? AGGREGATE_ID { get; set; }
        public byte OUTCOME { get; set; }
        public string? ERROR_CODE { get; set; }
        public string? CORRELATION_ID { get; set; }
        public string? CAUSATION_ID { get; set; }
        public string? REQUEST_ID { get; set; }
        public string? IP_ADDRESS { get; set; }
        public string? USER_AGENT { get; set; }
        public string? IDEMPOTENCY_KEY { get; set; }
        public string? CHANGES_JSON { get; set; }
        public string? INTEGRITY_HASH { get; set; }
        public string? PREVIOUS_HASH { get; set; }
        public string? KEY_ID { get; set; }
        public byte EXECUTION_PLANE { get; set; }
        public string? ORGANIZATION_ID { get; set; }
        public byte SECURITY_CLASSIFICATION { get; set; }
        public byte? IMPERSONATOR_TYPE { get; set; }
        public string? IMPERSONATOR_ID { get; set; }
        public string? IMPERSONATOR_NAME { get; set; }
        public string? IMPERSONATION_JUSTIFICATION { get; set; }
        public string? IMPERSONATION_TICKET { get; set; }
        public string? IMPERSONATION_SESSION_ID { get; set; }
        public string? METADATA_JSON { get; set; }
    }
}

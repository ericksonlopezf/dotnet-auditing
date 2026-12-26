// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace EricksonLopez.Auditing.SqlServer;

/// <summary>Provides cryptographic HMAC chain verification for audit records stored in SQL Server.</summary>
public sealed class SqlServerAuditIntegrityVerifier : IAuditIntegrityVerifier
{
    private readonly SqlServerAuditStoreOptions _options;
    private readonly HmacAuditIntegrityService _hmac;

    /// <summary>Initializes a new instance of the <see cref="SqlServerAuditIntegrityVerifier"/> class.</summary>
    /// <param name="options">The SQL Server audit store configuration options.</param>
    /// <param name="hmac">The HMAC integrity service used to evaluate record hashes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="hmac"/> is <see langword="null"/>.</exception>
    public SqlServerAuditIntegrityVerifier(
        SqlServerAuditStoreOptions options,
        HmacAuditIntegrityService hmac)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _hmac = hmac ?? throw new ArgumentNullException(nameof(hmac));
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or empty.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Schema and table names are configured identifiers that cannot be parameterized in SQL.")]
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
            var rlsCmd = new CommandDefinition(
                "EXEC sp_set_session_context @key=N'TenantId', @value=@TenantId, @read_only=0;",
                new { TenantId = tenantId },
                cancellationToken: cancellationToken);
            await connection.ExecuteAsync(rlsCmd).ConfigureAwait(false);

            string? expectedPreviousHash = null;
            if (from > DateTimeOffset.MinValue)
            {
                var predecessorSql = $"""
                    SELECT TOP 1 [integrity_hash]
                    FROM [{_options.Schema}].[{_options.Table}]
                    WHERE [tenant_id] = @TenantId
                      AND [occurred_at] < @From
                    ORDER BY [occurred_at] DESC, UPPER(CONVERT(CHAR(36), [id])) DESC;
                    """;
                var predecessorCmd = new CommandDefinition(
                    predecessorSql,
                    new { TenantId = tenantId, From = from.ToUniversalTime() },
                    cancellationToken: cancellationToken);
                expectedPreviousHash = await connection.ExecuteScalarAsync<string?>(predecessorCmd).ConfigureAwait(false);
            }

            var extendedProjection = _options.IncludeExtendedSecurityColumns
                ? ", " + """
                       [execution_plane] AS [ExecutionPlane], [organization_id] AS [OrganizationId], [security_classification] AS [SecurityClassification],
                       [impersonator_type] AS [ImpersonatorType], [impersonator_id] AS [ImpersonatorId], [impersonator_name] AS [ImpersonatorName],
                       [impersonation_justification] AS [ImpersonationJustification], [impersonation_ticket] AS [ImpersonationTicket], [impersonation_session_id] AS [ImpersonationSessionId],
                       [metadata] AS [MetadataJson], [key_id] AS [KeyId]
                  """
                : string.Empty;

            var sql = $"""
                SELECT [id] AS [Id], [occurred_at] AS [OccurredAt], [tenant_id] AS [TenantId], [source] AS [Source],
                       [actor_type] AS [ActorType], [actor_id] AS [ActorId], [actor_name] AS [ActorName],
                       [action_code] AS [ActionCode],
                       [resource_type] AS [ResourceType], [resource_id] AS [ResourceId], [aggregate_type] AS [AggregateType], [aggregate_id] AS [AggregateId],
                       [outcome] AS [Outcome], [error_code] AS [ErrorCode],
                       [correlation_id] AS [CorrelationId], [causation_id] AS [CausationId], [request_id] AS [RequestId], [ip_address] AS [IpAddress], [user_agent] AS [UserAgent],
                       [idempotency_key] AS [IdempotencyKey],
                       [changes] AS [ChangesJson],
                       [integrity_hash] AS [IntegrityHash], [previous_hash] AS [PreviousHash]{extendedProjection}
                FROM [{_options.Schema}].[{_options.Table}]
                WHERE [tenant_id] = @TenantId
                  AND [occurred_at] >= @From
                  AND [occurred_at] <= @To
                ORDER BY [occurred_at] ASC, UPPER(CONVERT(CHAR(36), [id])) ASC;
                """;

            var queryParams = new
            {
                TenantId = tenantId,
                From = from.ToUniversalTime(),
                To = until.ToUniversalTime()
            };

            int count = 0;

            await foreach (var row in StreamRowsAsync(connection, sql, queryParams, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                count++;

                var changes = ParseChanges(row.ChangesJson);
                var metadata = ParseMetadata(row.MetadataJson);
                AuditImpersonation? impersonation = null;
                if (!string.IsNullOrWhiteSpace(row.ImpersonatorId) && !string.IsNullOrWhiteSpace(row.ImpersonationJustification))
                {
                    var impType = row.ImpersonatorType.HasValue ? (AuditActorType)row.ImpersonatorType.Value : AuditActorType.User;
                    impersonation = new AuditImpersonation(
                        ImpersonatorId: row.ImpersonatorId,
                        Justification: row.ImpersonationJustification,
                        TicketReference: row.ImpersonationTicket,
                        SessionId: row.ImpersonationSessionId,
                        ImpersonatorType: impType,
                        ImpersonatorDisplayName: row.ImpersonatorName);
                }

                var record = new AuditRecord
                {
                    Id = row.Id,
                    OccurredAt = row.OccurredAt,
                    Actor = new AuditActor((AuditActorType)row.ActorType, row.ActorId, row.ActorName),
                    Action = new AuditAction(row.ActionCode),
                    Resource = new AuditResource(row.ResourceType, row.ResourceId, row.AggregateType, row.AggregateId),
                    Outcome = (AuditOutcome)row.Outcome,
                    ErrorCode = row.ErrorCode,
                    Changes = changes,
                    Context = new AuditContext(
                        TenantId: row.TenantId,
                        Source: row.Source,
                        CorrelationId: row.CorrelationId,
                        CausationId: row.CausationId,
                        RequestId: row.RequestId,
                        IpAddress: row.IpAddress,
                        UserAgent: row.UserAgent,
                        IdempotencyKey: row.IdempotencyKey,
                        Metadata: metadata)
                    {
                        ExecutionPlane = (AuditExecutionPlane)row.ExecutionPlane,
                        OrganizationId = row.OrganizationId
                    },
                    IntegrityHash = row.IntegrityHash,
                    PreviousHash = row.PreviousHash,
                    KeyId = row.KeyId,
                    Impersonation = impersonation,
                    SecurityClassification = (AuditSecurityClassification)row.SecurityClassification
                };

                if (!string.Equals(row.PreviousHash, expectedPreviousHash, StringComparison.Ordinal))
                {
                    return new AuditIntegrityVerificationResult(
                        IsValid: false,
                        VerifiedCount: count,
                        FirstFailedRecordId: row.Id,
                        FailureReason: "Chain break: previous_hash does not match predecessor's integrity_hash.");
                }

                if (!_hmac.Verify(record))
                {
                    return new AuditIntegrityVerificationResult(
                        IsValid: false,
                        VerifiedCount: count,
                        FirstFailedRecordId: row.Id,
                        FailureReason: "Integrity hash mismatch: record content has been tampered with.");
                }

                expectedPreviousHash = row.IntegrityHash;
            }

            return new AuditIntegrityVerificationResult(IsValid: true, VerifiedCount: count);
        }
        finally
        {
            await ClearRlsContextAsync(connection).ConfigureAwait(false);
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

    private static Dictionary<string, string>? ParseMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        var dict = JsonSerializer.Deserialize(json, AuditJsonContext.Default.DictionaryStringString);
        return dict is { Count: > 0 } ? dict : null;
    }

    private static List<AuditChange>? ParseChanges(string? changesJson)
    {
        if (string.IsNullOrWhiteSpace(changesJson))
            return null;

        var dtos = JsonSerializer.Deserialize(changesJson, AuditJsonContext.Default.ListAuditChangeDto);
        if (dtos is not { Count: > 0 })
            return null;

        var list = new List<AuditChange>(dtos.Count);
        for (int i = 0; i < dtos.Count; i++)
        {
            var d = dtos[i];
            list.Add(new AuditChange(d.Field, d.OldValue, d.NewValue, d.IsRedacted));
        }

        return list;
    }

    private static async Task ClearRlsContextAsync(IDbConnection connection)
    {
        try
        {
            if (connection.State != ConnectionState.Open) return;

            var cmd = new CommandDefinition(
                "EXEC sp_set_session_context @key=N'TenantId', @value=NULL;",
                cancellationToken: default);
            await connection.ExecuteAsync(cmd).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort session cleanup must never mask a primary SQL exception.
        }
    }

    private static async Task OpenConnectionAsync(IDbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is DbConnection dbConn)
        {
            if (dbConn.State != ConnectionState.Open)
                await dbConn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }
    }

    [SuppressMessage("Minor Code Smell", "S3459:Unassigned auto-property", Justification = "Instantiated and mapped dynamically by Dapper.")]
    [SuppressMessage("Major Code Smell", "S1144:Unused private types or members", Justification = "Instantiated and mapped dynamically by Dapper.")]
    private sealed class IntegrityRow
    {
        public Guid Id { get; set; }
        public DateTimeOffset OccurredAt { get; set; }
        public string TenantId { get; set; } = null!;
        public string Source { get; set; } = null!;
        public byte ActorType { get; set; }
        public string ActorId { get; set; } = null!;
        public string? ActorName { get; set; }
        public string ActionCode { get; set; } = null!;
        public string ResourceType { get; set; } = null!;
        public string ResourceId { get; set; } = null!;
        public string? AggregateType { get; set; }
        public string? AggregateId { get; set; }
        public byte Outcome { get; set; }
        public string? ErrorCode { get; set; }
        public string? CorrelationId { get; set; }
        public string? CausationId { get; set; }
        public string? RequestId { get; set; }
        public string? IpAddress { get; set; }
        public string? UserAgent { get; set; }
        public string? IdempotencyKey { get; set; }
        public byte ExecutionPlane { get; set; }
        public string? OrganizationId { get; set; }
        public byte SecurityClassification { get; set; }
        public byte? ImpersonatorType { get; set; }
        public string? ImpersonatorId { get; set; }
        public string? ImpersonatorName { get; set; }
        public string? ImpersonationJustification { get; set; }
        public string? ImpersonationTicket { get; set; }
        public string? ImpersonationSessionId { get; set; }
        public string? MetadataJson { get; set; }
        public string? ChangesJson { get; set; }
        public string? IntegrityHash { get; set; }
        public string? PreviousHash { get; set; }
        public string? KeyId { get; set; }
    }
}

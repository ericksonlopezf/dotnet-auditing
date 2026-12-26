// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace EricksonLopez.Auditing.Oracle;

/// <summary>Provides an Oracle Database persistence store for immutable audit records using Dapper.</summary>
[SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Schema and table names are validated SQL identifiers configured via options.")]
public sealed class OracleAuditStore : ITransactionalAuditStore
{
    private const string _emptyStringSentinel = "\u001E__AUDIT_EMPTY__";
    private readonly OracleAuditStoreOptions _options;
    private readonly IAuditSensitivityPipeline? _sensitivityPipeline;
    private readonly string _qualifiedTable;

    /// <summary>Initializes a new instance of the <see cref="OracleAuditStore"/> class.</summary>
    /// <param name="options">The Oracle audit store configuration options.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public OracleAuditStore(
        OracleAuditStoreOptions options,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sensitivityPipeline = sensitivityPipeline;
        _qualifiedTable = string.IsNullOrEmpty(options.Schema)
            ? options.Table
            : $"{options.Schema}.{options.Table}";
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="record"/> has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateTenantId(record.Context.TenantId, nameof(record));

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        using var connection = _options.ConnectionFactory();
        try
        {
            await SetSessionContextAsync(connection, record.Context.TenantId.Value, cancellationToken).ConfigureAwait(false);

            var cmd = new CommandDefinition(BuildInsertSql(), ToParameters(record), cancellationToken: cancellationToken);
            await connection.ExecuteAsync(cmd).ConfigureAwait(false);
        }
        finally
        {
            await ClearSessionContextSafelyAsync(connection).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="record"/> has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    public async ValueTask AppendAsync(
        AuditRecord record,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(connection);
        ValidateTenantId(record.Context.TenantId, nameof(record));

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        if (transaction is null)
        {
            using var localTx = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
            try
            {
                await SetSessionContextAsync(connection, localTx, record.Context.TenantId.Value, cancellationToken).ConfigureAwait(false);
                var cmd = new CommandDefinition(BuildInsertSql(), ToParameters(record), transaction: localTx, cancellationToken: cancellationToken);
                await connection.ExecuteAsync(cmd).ConfigureAwait(false);
                CommitTransaction(localTx);
            }
            finally
            {
                await ClearSessionContextSafelyAsync(connection).ConfigureAwait(false);
            }
            return;
        }

        var savedTenant = await SaveSessionContextAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            await SetSessionContextAsync(connection, transaction, record.Context.TenantId.Value, cancellationToken).ConfigureAwait(false);
            var cmd = new CommandDefinition(BuildInsertSql(), ToParameters(record), transaction: transaction, cancellationToken: cancellationToken);
            await connection.ExecuteAsync(cmd).ConfigureAwait(false);
        }
        finally
        {
            await RestoreSessionContextSafelyAsync(connection, transaction, savedTenant).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or any element in <paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="records"/> contains entries belonging to different tenants.</exception>
    public async ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0) return;

        records = await SanitizeAndValidateBatchAsync(records, cancellationToken).ConfigureAwait(false);
        var tenantId = records[0].Context.TenantId.Value;

        using var connection = _options.ConnectionFactory();
        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
            await SetSessionContextAsync(connection, transaction, tenantId, cancellationToken).ConfigureAwait(false);

            var insertSql = BuildInsertSql();
            var cmd = new CommandDefinition(insertSql, records.Select(ToParameters), transaction: transaction, cancellationToken: cancellationToken);
            await connection.ExecuteAsync(cmd).ConfigureAwait(false);
            CommitTransaction(transaction);
        }
        finally
        {
            await ClearSessionContextSafelyAsync(connection).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/>, any element in <paramref name="records"/>, or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="records"/> contains entries belonging to different tenants.</exception>
    public async ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(connection);
        if (records.Count == 0) return;

        records = await SanitizeAndValidateBatchAsync(records, cancellationToken).ConfigureAwait(false);
        var tenantId = records[0].Context.TenantId.Value;

        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        if (transaction is null)
        {
            using var localTx = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
            try
            {
                await SetSessionContextAsync(connection, localTx, tenantId, cancellationToken).ConfigureAwait(false);
                var cmd = new CommandDefinition(BuildInsertSql(), records.Select(ToParameters), transaction: localTx, cancellationToken: cancellationToken);
                await connection.ExecuteAsync(cmd).ConfigureAwait(false);
                CommitTransaction(localTx);
            }
            finally
            {
                await ClearSessionContextSafelyAsync(connection).ConfigureAwait(false);
            }
            return;
        }

        var savedTenant = await SaveSessionContextAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            await SetSessionContextAsync(connection, transaction, tenantId, cancellationToken).ConfigureAwait(false);
            var cmd = new CommandDefinition(BuildInsertSql(), records.Select(ToParameters), transaction: transaction, cancellationToken: cancellationToken);
            await connection.ExecuteAsync(cmd).ConfigureAwait(false);
        }
        finally
        {
            await RestoreSessionContextSafelyAsync(connection, transaction, savedTenant).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AuditQuery.PageSize"/> is less than <c>1</c> or greater than <c>1000</c>.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="AuditQuery.TenantId"/> is invalid, <see cref="AuditQuery.From"/> is later than <see cref="AuditQuery.To"/>,
    /// or <see cref="AuditQuery.ContinuationToken"/> is invalid or malformed.
    /// </exception>
    public async ValueTask<AuditQueryResult> QueryAsync(
        AuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateTenantId(query.TenantId, nameof(query));

        if (query.PageSize is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(query),
                "PageSize must be between 1 and 1000.");
        }

        if (query.From.HasValue && query.To.HasValue && query.From.Value > query.To.Value)
        {
            throw new ArgumentException("Query From timestamp cannot be later than To timestamp.", nameof(query));
        }

        DateTimeOffset cursorDate = default;
        Guid cursorId = default;
        var hasCursor = false;
        if (query.ContinuationToken is not null)
        {
            if (!AuditCursorToken.TryParse(query.ContinuationToken, out cursorDate, out cursorId))
            {
                throw new ArgumentException("ContinuationToken is invalid or malformed.", nameof(query));
            }
            hasCursor = true;
        }

        using var connection = _options.ConnectionFactory();
        try
        {
            await SetSessionContextAsync(connection, query.TenantId.Value, cancellationToken).ConfigureAwait(false);

            var (sql, countSql, parameters) = BuildQuerySql(query, hasCursor, cursorDate, cursorId);

            long? totalCount = null;
            if (query.IncludeTotalCount)
            {
                var countCmd = new CommandDefinition(countSql, parameters, cancellationToken: cancellationToken);
                totalCount = await connection.ExecuteScalarAsync<long>(countCmd).ConfigureAwait(false);
            }

            var cmd = new CommandDefinition(sql, parameters, cancellationToken: cancellationToken);
            var rows = await connection.QueryAsync<AuditRecordRow>(cmd).ConfigureAwait(false);

            var list = rows.ToList();
            var hasMore = list.Count > query.PageSize;
            if (hasMore) list.RemoveAt(list.Count - 1);

            var records = list.Select(MapRow).ToList();
            var nextCursor = hasMore ? AuditCursorToken.Create(records[^1].OccurredAt, records[^1].Id) : null;

            return new AuditQueryResult(records, nextCursor, hasMore, totalCount);
        }
        finally
        {
            await ClearSessionContextSafelyAsync(connection).ConfigureAwait(false);
        }
    }

    // Session context & validation

    private async ValueTask<IReadOnlyList<AuditRecord>> SanitizeAndValidateBatchAsync(
        IReadOnlyList<AuditRecord> records,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < records.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(records[i]);
            ValidateTenantId(records[i].Context.TenantId, nameof(records));
        }

        if (_sensitivityPipeline is not null)
        {
            var sanitized = new List<AuditRecord>(records.Count);
            for (int i = 0; i < records.Count; i++)
            {
                sanitized.Add(await _sensitivityPipeline.SanitizeAsync(records[i], cancellationToken).ConfigureAwait(false));
            }
            records = sanitized;
        }

        var tenantId = records[0].Context.TenantId.Value;
        for (int i = 1; i < records.Count; i++)
        {
            if (!string.Equals(records[i].Context.TenantId.Value, tenantId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "All records in a batch must belong to the same tenant. " +
                    "Split cross-tenant records into separate batch operations.");
            }
        }

        return records;
    }

    private static void ValidateTenantId(TenantId tenantId, string paramName)
    {
        if (!tenantId.IsValid)
        {
            throw new ArgumentException("TenantId must be a non-empty valid tenant identifier.", paramName);
        }
    }

    private static Task SetSessionContextAsync(IDbConnection connection, string tenantId, CancellationToken cancellationToken) =>
        SetSessionContextAsync(connection, null, tenantId, cancellationToken);

    private static async Task SetSessionContextAsync(IDbConnection connection, IDbTransaction? transaction, string tenantId, CancellationToken cancellationToken)
    {
        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        var cmd = new CommandDefinition(
            "BEGIN DBMS_SESSION.SET_IDENTIFIER(:TenantId); END;",
            new { TenantId = tenantId },
            transaction: transaction,
            cancellationToken: cancellationToken);
        await connection.ExecuteAsync(cmd).ConfigureAwait(false);
    }

    private static async Task<string?> SaveSessionContextAsync(IDbConnection connection, IDbTransaction transaction, CancellationToken cancellationToken)
    {
        var cmd = new CommandDefinition(
            "SELECT SYS_CONTEXT('USERENV', 'CLIENT_IDENTIFIER') FROM DUAL",
            transaction: transaction,
            cancellationToken: cancellationToken);
        return await connection.ExecuteScalarAsync<string?>(cmd).ConfigureAwait(false);
    }

    private static async Task ClearSessionContextSafelyAsync(IDbConnection connection)
    {
        if (connection.State != ConnectionState.Open) return;

        try
        {
            var cmd = new CommandDefinition(
                "BEGIN DBMS_SESSION.CLEAR_IDENTIFIER(); END;",
                cancellationToken: default);
            await connection.ExecuteAsync(cmd).ConfigureAwait(false);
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

    private static async Task RestoreSessionContextSafelyAsync(IDbConnection connection, IDbTransaction transaction, string? savedTenant)
    {
        if (connection.State != ConnectionState.Open) return;

        try
        {
            if (string.IsNullOrEmpty(savedTenant))
            {
                await ClearSessionContextSafelyAsync(connection).ConfigureAwait(false);
            }
            else
            {
                var cmd = new CommandDefinition(
                    "BEGIN DBMS_SESSION.SET_IDENTIFIER(:TenantId); END;",
                    new { TenantId = savedTenant },
                    transaction: transaction,
                    cancellationToken: default);
                await connection.ExecuteAsync(cmd).ConfigureAwait(false);
            }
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

    private static async Task<IDbTransaction> BeginTransactionAsync(IDbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is DbConnection dbConn)
        {
            return await dbConn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        }

        return connection.BeginTransaction();
    }

    private static void CommitTransaction(IDbTransaction transaction)
    {
        transaction.Commit();
    }

    // SQL construction

    private string BuildInsertSql()
    {
        if (!_options.IncludeExtendedSecurityColumns)
        {
            return $"""
                INSERT INTO {_qualifiedTable} (
                    "ID", "OCCURRED_AT", "TENANT_ID", "SOURCE",
                    "ACTOR_TYPE", "ACTOR_ID", "ACTOR_NAME",
                    "ACTION_CODE",
                    "RESOURCE_TYPE", "RESOURCE_ID", "AGGREGATE_TYPE", "AGGREGATE_ID",
                    "OUTCOME", "ERROR_CODE",
                    "CORRELATION_ID", "CAUSATION_ID", "REQUEST_ID", "IP_ADDRESS", "USER_AGENT", "IDEMPOTENCY_KEY",
                    "CHANGES",
                    "INTEGRITY_HASH", "PREVIOUS_HASH"
                ) VALUES (
                    :Id, :OccurredAt, :TenantId, :Source,
                    :ActorType, :ActorId, :ActorName,
                    :ActionCode,
                    :ResourceType, :ResourceId, :AggregateType, :AggregateId,
                    :Outcome, :ErrorCode,
                    :CorrelationId, :CausationId, :RequestId, :IpAddress, :UserAgent, :IdempotencyKey,
                    :Changes,
                    :IntegrityHash, :PreviousHash
                )
                """;
        }

        return $"""
            INSERT INTO {_qualifiedTable} (
                "ID", "OCCURRED_AT", "TENANT_ID", "SOURCE",
                "ACTOR_TYPE", "ACTOR_ID", "ACTOR_NAME",
                "ACTION_CODE",
                "RESOURCE_TYPE", "RESOURCE_ID", "AGGREGATE_TYPE", "AGGREGATE_ID",
                "OUTCOME", "ERROR_CODE",
                "CORRELATION_ID", "CAUSATION_ID", "REQUEST_ID", "IP_ADDRESS", "USER_AGENT", "IDEMPOTENCY_KEY",
                "CHANGES",
                "INTEGRITY_HASH", "PREVIOUS_HASH", "KEY_ID",
                "EXECUTION_PLANE", "ORGANIZATION_ID", "SECURITY_CLASSIFICATION",
                "IMPERSONATOR_TYPE", "IMPERSONATOR_ID", "IMPERSONATOR_NAME",
                "IMPERSONATION_JUSTIFICATION", "IMPERSONATION_TICKET", "IMPERSONATION_SESSION_ID",
                "METADATA_JSON"
            ) VALUES (
                :Id, :OccurredAt, :TenantId, :Source,
                :ActorType, :ActorId, :ActorName,
                :ActionCode,
                :ResourceType, :ResourceId, :AggregateType, :AggregateId,
                :Outcome, :ErrorCode,
                :CorrelationId, :CausationId, :RequestId, :IpAddress, :UserAgent, :IdempotencyKey,
                :Changes,
                :IntegrityHash, :PreviousHash, :KeyId,
                :ExecutionPlane, :OrganizationId, :SecurityClassification,
                :ImpersonatorType, :ImpersonatorId, :ImpersonatorName,
                :ImpersonationJustification, :ImpersonationTicket, :ImpersonationSessionId,
                :MetadataJson
            )
            """;
    }

    private (string Sql, string CountSql, DynamicParameters Parameters) BuildQuerySql(
        AuditQuery query,
        bool hasCursor,
        DateTimeOffset cursorDate,
        Guid cursorId)
    {
        var where = new List<string>
        {
            "\"TENANT_ID\" = :TenantId",
            "\"OCCURRED_AT\" >= :StartDate"
        };

        var p = new DynamicParameters();
        p.Add("TenantId", query.TenantId.Value);
        p.Add("StartDate", (query.From ?? DateTimeOffset.UnixEpoch).ToUniversalTime());

        if (query.To.HasValue) { where.Add("\"OCCURRED_AT\" <= :EndDate"); p.Add("EndDate", query.To.Value.ToUniversalTime()); }
        if (query.ActorId is not null) { where.Add("\"ACTOR_ID\" = :ActorId"); p.Add("ActorId", query.ActorId); }
        if (query.ActionCode is not null) { where.Add("\"ACTION_CODE\" = :ActionCode"); p.Add("ActionCode", query.ActionCode); }
        if (query.ResourceType is not null) { where.Add("\"RESOURCE_TYPE\" = :ResourceType"); p.Add("ResourceType", query.ResourceType); }
        if (query.ResourceId is not null) { where.Add("\"RESOURCE_ID\" = :ResourceId"); p.Add("ResourceId", query.ResourceId); }
        if (query.Outcome.HasValue) { where.Add("\"OUTCOME\" = :Outcome"); p.Add("Outcome", (byte)query.Outcome.Value); }
        if (query.CorrelationId is not null) { where.Add("\"CORRELATION_ID\" = :CorrelationId"); p.Add("CorrelationId", query.CorrelationId); }

        if (_options.IncludeExtendedSecurityColumns)
        {
            if (query.ExecutionPlane.HasValue) { where.Add("\"EXECUTION_PLANE\" = :ExecutionPlane"); p.Add("ExecutionPlane", (byte)query.ExecutionPlane.Value); }
            if (query.OrganizationId is not null) { where.Add("\"ORGANIZATION_ID\" = :OrganizationId"); p.Add("OrganizationId", query.OrganizationId); }
            if (query.ImpersonatorId is not null) { where.Add("\"IMPERSONATOR_ID\" = :ImpersonatorId"); p.Add("ImpersonatorId", query.ImpersonatorId); }
            if (query.SecurityClassification.HasValue) { where.Add("\"SECURITY_CLASSIFICATION\" = :SecurityClassification"); p.Add("SecurityClassification", (byte)query.SecurityClassification.Value); }
        }

        var countSql = $"SELECT COUNT(*) FROM {_qualifiedTable} WHERE {string.Join(" AND ", where)}";

        if (hasCursor)
        {
            var cmpOp = query.SortDirection == AuditSortDirection.Descending ? "<" : ">";
            where.Add($"""
                ("OCCURRED_AT" {cmpOp} FROM_TZ(TO_TIMESTAMP(:CursorDate, 'YYYY-MM-DD HH24:MI:SS.FF7'), 'UTC')
                 OR ("OCCURRED_AT" = FROM_TZ(TO_TIMESTAMP(:CursorDate, 'YYYY-MM-DD HH24:MI:SS.FF7'), 'UTC') AND "ID" {cmpOp} :CursorId))
                """);
            p.Add("CursorDate", cursorDate.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
            p.Add("CursorId", cursorId.ToString("D"));
        }

        var sortDir = query.SortDirection == AuditSortDirection.Descending ? "DESC" : "ASC";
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
            FROM {_qualifiedTable}
            WHERE {string.Join(" AND ", where)}
            ORDER BY "OCCURRED_AT" {sortDir}, "ID" {sortDir}
            FETCH FIRST {query.PageSize + 1} ROWS ONLY
            """;

        return (sql, countSql, p);
    }

    // Mapping

    private DynamicParameters ToParameters(AuditRecord record)
    {
        var p = new DynamicParameters();
        p.Add("Id", record.Id.ToString("D"));
        p.Add("OccurredAt", record.OccurredAt.ToUniversalTime());
        p.Add("TenantId", record.Context.TenantId.Value);
        p.Add("Source", record.Context.Source);
        p.Add("ActorType", (byte)record.Actor.Type);
        p.Add("ActorId", record.Actor.Id);
        p.Add("ActorName", EncodeEmptyString(record.Actor.DisplayName));
        p.Add("ActionCode", record.Action.Code);
        p.Add("ResourceType", record.Resource.Type);
        p.Add("ResourceId", record.Resource.Id);
        p.Add("AggregateType", EncodeEmptyString(record.Resource.AggregateType));
        p.Add("AggregateId", EncodeEmptyString(record.Resource.AggregateId));
        p.Add("Outcome", (byte)record.Outcome);
        p.Add("ErrorCode", EncodeEmptyString(record.ErrorCode));
        p.Add("CorrelationId", EncodeEmptyString(record.Context.CorrelationId));
        p.Add("CausationId", EncodeEmptyString(record.Context.CausationId));
        p.Add("RequestId", EncodeEmptyString(record.Context.RequestId));
        p.Add("IpAddress", EncodeEmptyString(record.Context.IpAddress));
        p.Add("UserAgent", EncodeEmptyString(record.Context.UserAgent));
        p.Add("IdempotencyKey", EncodeEmptyString(record.Context.IdempotencyKey));
        p.Add("Changes", SerializeChanges(record.Changes));
        p.Add("IntegrityHash", EncodeEmptyString(record.IntegrityHash));
        p.Add("PreviousHash", EncodeEmptyString(record.PreviousHash));

        if (_options.IncludeExtendedSecurityColumns)
        {
            p.Add("KeyId", EncodeEmptyString(record.KeyId));
            p.Add("ExecutionPlane", (byte)record.Context.ExecutionPlane);
            p.Add("OrganizationId", EncodeEmptyString(record.Context.OrganizationId));
            p.Add("SecurityClassification", (byte)record.SecurityClassification);
            p.Add("ImpersonatorType", record.Impersonation is not null ? (byte?)record.Impersonation.ImpersonatorType : null);
            p.Add("ImpersonatorId", record.Impersonation?.ImpersonatorId);
            p.Add("ImpersonatorName", EncodeEmptyString(record.Impersonation?.ImpersonatorDisplayName));
            p.Add("ImpersonationJustification", record.Impersonation?.Justification);
            p.Add("ImpersonationTicket", EncodeEmptyString(record.Impersonation?.TicketReference));
            p.Add("ImpersonationSessionId", EncodeEmptyString(record.Impersonation?.SessionId));
            p.Add("MetadataJson", SerializeMetadata(record.Context.Metadata));
        }

        return p;
    }

    internal static string? EncodeEmptyString(string? value) =>
        value is not null && value.Length == 0 ? _emptyStringSentinel : value;

    internal static string? DecodeEmptyString(string? value) =>
        string.Equals(value, _emptyStringSentinel, StringComparison.Ordinal) ? string.Empty : value;

    private static string? SerializeChanges(IReadOnlyList<AuditChange>? changes)
    {
        if (changes is null || changes.Count == 0) return null;

        var dtos = new List<AuditChangeDto>(changes.Count);
        foreach (var c in changes)
        {
            dtos.Add(new AuditChangeDto(c.Field, c.OldValue, c.NewValue, c.IsRedacted));
        }

        return JsonSerializer.Serialize(dtos, AuditJsonContext.Default.ListAuditChangeDto);
    }

    private static string? SerializeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return null;

        var dict = metadata as Dictionary<string, string> ?? new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        return JsonSerializer.Serialize(dict, AuditJsonContext.Default.DictionaryStringString);
    }

    private static AuditRecord MapRow(AuditRecordRow row)
    {
        var changes = DeserializeChanges(row.CHANGES_JSON);
        var metadata = DeserializeMetadata(row.METADATA_JSON);

        AuditImpersonation? impersonation = null;
        if (!string.IsNullOrWhiteSpace(row.IMPERSONATOR_ID) && !string.IsNullOrWhiteSpace(row.IMPERSONATION_JUSTIFICATION))
        {
            var impType = row.IMPERSONATOR_TYPE.HasValue ? (AuditActorType)row.IMPERSONATOR_TYPE.Value : AuditActorType.User;
            impersonation = new AuditImpersonation(
                ImpersonatorId: row.IMPERSONATOR_ID,
                Justification: row.IMPERSONATION_JUSTIFICATION,
                TicketReference: DecodeEmptyString(row.IMPERSONATION_TICKET),
                SessionId: DecodeEmptyString(row.IMPERSONATION_SESSION_ID),
                ImpersonatorType: impType,
                ImpersonatorDisplayName: DecodeEmptyString(row.IMPERSONATOR_NAME));
        }

        return new AuditRecord
        {
            Id = Guid.Parse(row.ID),
            OccurredAt = row.OCCURRED_AT.ToUniversalTime(),
            Actor = new AuditActor((AuditActorType)row.ACTOR_TYPE, row.ACTOR_ID, DecodeEmptyString(row.ACTOR_NAME)),
            Action = new AuditAction(row.ACTION_CODE),
            Resource = new AuditResource(row.RESOURCE_TYPE, row.RESOURCE_ID, DecodeEmptyString(row.AGGREGATE_TYPE), DecodeEmptyString(row.AGGREGATE_ID)),
            Outcome = (AuditOutcome)row.OUTCOME,
            ErrorCode = DecodeEmptyString(row.ERROR_CODE),
            Context = new AuditContext(
                TenantId: row.TENANT_ID,
                Source: row.SOURCE,
                CorrelationId: DecodeEmptyString(row.CORRELATION_ID),
                CausationId: DecodeEmptyString(row.CAUSATION_ID),
                RequestId: DecodeEmptyString(row.REQUEST_ID),
                IpAddress: DecodeEmptyString(row.IP_ADDRESS),
                UserAgent: DecodeEmptyString(row.USER_AGENT),
                IdempotencyKey: DecodeEmptyString(row.IDEMPOTENCY_KEY),
                Metadata: metadata)
            {
                ExecutionPlane = (AuditExecutionPlane)row.EXECUTION_PLANE,
                OrganizationId = DecodeEmptyString(row.ORGANIZATION_ID)
            },
            Changes = changes,
            IntegrityHash = DecodeEmptyString(row.INTEGRITY_HASH),
            PreviousHash = DecodeEmptyString(row.PREVIOUS_HASH),
            KeyId = DecodeEmptyString(row.KEY_ID),
            Impersonation = impersonation,
            SecurityClassification = (AuditSecurityClassification)row.SECURITY_CLASSIFICATION
        };
    }

    private static AuditChange[]? DeserializeChanges(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;

        var dtos = JsonSerializer.Deserialize(json, AuditJsonContext.Default.ListAuditChangeDto);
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

        var dict = JsonSerializer.Deserialize(json, AuditJsonContext.Default.DictionaryStringString);
        return dict is null || dict.Count == 0 ? null : dict;
    }

    // Internal row DTO

    [SuppressMessage("Minor Code Smell", "S3459:Unassigned auto-property", Justification = "Instantiated and mapped dynamically by Dapper.")]
    [SuppressMessage("Major Code Smell", "S1144:Unused private types or members", Justification = "Instantiated and mapped dynamically by Dapper.")]
    private sealed class AuditRecordRow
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

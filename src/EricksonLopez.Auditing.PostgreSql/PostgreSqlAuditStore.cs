// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>Provides a PostgreSQL persistence store for immutable audit records using Dapper, transaction-scoped RLS isolation, and Unit of Work enlistment.</summary>
public sealed class PostgreSqlAuditStore : ITransactionalAuditStore
{
    private readonly PostgreSqlAuditStoreOptions _options;
    private readonly IAuditSensitivityPipeline? _sensitivityPipeline;
    private readonly PostgreSqlAuditLogWriter _batchWriter;
    private readonly string _qualifiedTable;

    /// <summary>Initializes a new instance of the <see cref="PostgreSqlAuditStore"/> class.</summary>
    /// <param name="options">The PostgreSQL audit store configuration options.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public PostgreSqlAuditStore(
        PostgreSqlAuditStoreOptions options,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
        : this(options, sensitivityPipeline, timeProvider: null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="PostgreSqlAuditStore"/> class.</summary>
    /// <param name="options">The PostgreSQL audit store configuration options.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <param name="timeProvider">The optional time provider used for batch write telemetry.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public PostgreSqlAuditStore(
        PostgreSqlAuditStoreOptions options,
        IAuditSensitivityPipeline? sensitivityPipeline,
        TimeProvider? timeProvider)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sensitivityPipeline = sensitivityPipeline;
        _batchWriter = new PostgreSqlAuditLogWriter(options, timeProvider);
        _qualifiedTable = $"{options.Schema}.{options.Table}";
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
        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        await SetRlsContextAsync(
            connection,
            transaction,
            record.Context.TenantId.Value,
            record.Context.ExecutionPlane,
            record.Context.OrganizationId,
            cancellationToken).ConfigureAwait(false);

        var cmd = new CommandDefinition(BuildInsertSql(), ToParameters(record), transaction: transaction, cancellationToken: cancellationToken);
        await connection.ExecuteAsync(cmd).ConfigureAwait(false);
        CommitTransaction(transaction);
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
            await SetRlsContextAsync(
                connection,
                localTx,
                record.Context.TenantId.Value,
                record.Context.ExecutionPlane,
                record.Context.OrganizationId,
                cancellationToken).ConfigureAwait(false);

            var localCmd = new CommandDefinition(BuildInsertSql(), ToParameters(record), transaction: localTx, cancellationToken: cancellationToken);
            await connection.ExecuteAsync(localCmd).ConfigureAwait(false);
            CommitTransaction(localTx);
            return;
        }

        var savedGucs = await SaveRlsContextAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            await SetRlsContextAsync(
                connection,
                transaction,
                record.Context.TenantId.Value,
                record.Context.ExecutionPlane,
                record.Context.OrganizationId,
                cancellationToken).ConfigureAwait(false);

            var enlistedCmd = new CommandDefinition(BuildInsertSql(), ToParameters(record), transaction: transaction, cancellationToken: cancellationToken);
            await connection.ExecuteAsync(enlistedCmd).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await RestoreRlsContextAsync(connection, transaction, savedGucs, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort RLS restoration must never mask a primary SQL exception.
            }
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

        records = await SanitizeAndValidateHomogeneousBatchAsync(records, cancellationToken).ConfigureAwait(false);
        var firstContext = records[0].Context;

        using var connection = _options.ConnectionFactory();
        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        await SetRlsContextAsync(
            connection,
            transaction,
            firstContext.TenantId.Value,
            firstContext.ExecutionPlane,
            firstContext.OrganizationId,
            cancellationToken).ConfigureAwait(false);

        await _batchWriter.WriteBatchAsync(records, connection, transaction, cancellationToken).ConfigureAwait(false);
        CommitTransaction(transaction);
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

        records = await SanitizeAndValidateHomogeneousBatchAsync(records, cancellationToken).ConfigureAwait(false);
        var firstContext = records[0].Context;

        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        if (transaction is null)
        {
            using var localTx = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
            await SetRlsContextAsync(
                connection,
                localTx,
                firstContext.TenantId.Value,
                firstContext.ExecutionPlane,
                firstContext.OrganizationId,
                cancellationToken).ConfigureAwait(false);

            await _batchWriter.WriteBatchAsync(records, connection, localTx, cancellationToken).ConfigureAwait(false);
            CommitTransaction(localTx);
            return;
        }

        var savedGucs = await SaveRlsContextAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            await SetRlsContextAsync(
                connection,
                transaction,
                firstContext.TenantId.Value,
                firstContext.ExecutionPlane,
                firstContext.OrganizationId,
                cancellationToken).ConfigureAwait(false);

            await _batchWriter.WriteBatchAsync(records, connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await RestoreRlsContextAsync(connection, transaction, savedGucs, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort RLS restoration must never mask a primary SQL exception.
            }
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

        if (query.ContinuationToken is not null && !AuditCursorToken.TryParse(query.ContinuationToken, out _, out _))
        {
            throw new ArgumentException("Invalid continuation token.", nameof(query));
        }

        using var connection = _options.ConnectionFactory();
        await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        await SetRlsContextAsync(
            connection,
            transaction,
            query.TenantId.Value,
            query.ExecutionPlane ?? AuditExecutionPlane.Unspecified,
            query.OrganizationId,
            cancellationToken).ConfigureAwait(false);

        var (sql, countSql, parameters) = BuildQuerySql(query);

        long? totalCount = null;
        if (query.IncludeTotalCount)
        {
            var countCmd = new CommandDefinition(countSql, parameters, transaction: transaction, cancellationToken: cancellationToken);
            totalCount = await connection.ExecuteScalarAsync<long>(countCmd).ConfigureAwait(false);
        }

        // Fetch PageSize + 1 to detect next page
        var cmd = new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: cancellationToken);
        var rows = await connection.QueryAsync<AuditRecordRow>(cmd).ConfigureAwait(false);
        CommitTransaction(transaction);

        var list = rows.ToList();
        var hasMore = list.Count > query.PageSize;
        if (hasMore) list.RemoveAt(list.Count - 1);

        var records = list.Select(MapRow).ToList();
        var nextCursor = hasMore ? AuditCursorToken.Create(records[^1].OccurredAt, records[^1].Id) : null;

        return new AuditQueryResult(records, nextCursor, hasMore, totalCount);
    }

    private async ValueTask<IReadOnlyList<AuditRecord>> SanitizeAndValidateHomogeneousBatchAsync(
        IReadOnlyList<AuditRecord> records,
        CancellationToken cancellationToken)
    {
        if (_sensitivityPipeline is not null)
        {
            var sanitized = new List<AuditRecord>(records.Count);
            for (int i = 0; i < records.Count; i++)
            {
                sanitized.Add(await _sensitivityPipeline.SanitizeAsync(records[i], cancellationToken).ConfigureAwait(false));
            }
            records = sanitized;
        }

        var tenantId = records[0].Context.TenantId;
        ValidateTenantId(tenantId, nameof(records));
        for (int i = 1; i < records.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(records[i], nameof(records));
            ValidateTenantId(records[i].Context.TenantId, nameof(records));
            if (records[i].Context.TenantId != tenantId)
            {
                throw new InvalidOperationException(
                    "All records in a batch must belong to the same tenant. " +
                    "Split cross-tenant records into separate batch operations.");
            }
        }

        return records;
    }

    // RLS context

    private async Task SetRlsContextAsync(
        IDbConnection connection,
        IDbTransaction transaction,
        string tenantId,
        AuditExecutionPlane executionPlane,
        string? organizationId,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IncludeExtendedSecurityColumns)
        {
            var cmd = new CommandDefinition(
                "SELECT set_config('audit.tenant_id', @TenantId, true);",
                new { TenantId = tenantId },
                transaction: transaction,
                cancellationToken: cancellationToken);
            await connection.ExecuteAsync(cmd).ConfigureAwait(false);
            return;
        }

        var extendedCmd = new CommandDefinition(
            """
            SELECT
                set_config('audit.tenant_id', @TenantId, true),
                set_config('audit.execution_plane', @ExecutionPlane, true),
                set_config('audit.organization_id', @OrganizationId, true);
            """,
            new
            {
                TenantId = tenantId,
                ExecutionPlane = executionPlane.ToWireCode(),
                OrganizationId = organizationId ?? string.Empty
            },
            transaction: transaction,
            cancellationToken: cancellationToken);
        await connection.ExecuteAsync(extendedCmd).ConfigureAwait(false);
    }

    private async Task<SavedGucRow?> SaveRlsContextAsync(
        IDbConnection connection,
        IDbTransaction transaction,
        CancellationToken cancellationToken)
    {
        var sql = _options.IncludeExtendedSecurityColumns
            ? """
              SELECT
                  COALESCE(current_setting('audit.tenant_id', true), '') AS "TenantId",
                  COALESCE(current_setting('audit.execution_plane', true), '') AS "ExecutionPlane",
                  COALESCE(current_setting('audit.organization_id', true), '') AS "OrganizationId";
              """
            : """
              SELECT
                  COALESCE(current_setting('audit.tenant_id', true), '') AS "TenantId";
              """;

        var cmd = new CommandDefinition(sql, transaction: transaction, cancellationToken: cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<SavedGucRow>(cmd).ConfigureAwait(false);
    }

    private async Task RestoreRlsContextAsync(
        IDbConnection connection,
        IDbTransaction transaction,
        SavedGucRow? saved,
        CancellationToken cancellationToken)
    {
        if (saved is null)
        {
            return;
        }

        if (!_options.IncludeExtendedSecurityColumns)
        {
            var restoreCmd = new CommandDefinition(
                "SELECT set_config('audit.tenant_id', @TenantId, true);",
                new { TenantId = saved.TenantId ?? string.Empty },
                transaction: transaction,
                cancellationToken: cancellationToken);
            await connection.ExecuteAsync(restoreCmd).ConfigureAwait(false);
            return;
        }

        var restoreExtendedCmd = new CommandDefinition(
            """
            SELECT
                set_config('audit.tenant_id', @TenantId, true),
                set_config('audit.execution_plane', @ExecutionPlane, true),
                set_config('audit.organization_id', @OrganizationId, true);
            """,
            new
            {
                TenantId = saved.TenantId ?? string.Empty,
                ExecutionPlane = saved.ExecutionPlane ?? string.Empty,
                OrganizationId = saved.OrganizationId ?? string.Empty
            },
            transaction: transaction,
            cancellationToken: cancellationToken);
        await connection.ExecuteAsync(restoreExtendedCmd).ConfigureAwait(false);
    }

    private static async Task OpenConnectionAsync(IDbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is System.Data.Common.DbConnection dbConn)
        {
            if (dbConn.State != ConnectionState.Open)
                await dbConn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }
    }

    private static async Task<IDbTransaction> BeginTransactionAsync(IDbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is System.Data.Common.DbConnection dbConn)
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
        if (_options.IncludeExtendedSecurityColumns)
        {
            return $"""
                INSERT INTO {_qualifiedTable} (
                    id, occurred_at, tenant_id, source,
                    actor_type, actor_id, actor_name,
                    action_code,
                    resource_type, resource_id, aggregate_type, aggregate_id,
                    outcome, error_code,
                    correlation_id, causation_id, request_id, ip_address, user_agent, idempotency_key,
                    execution_plane, organization_id, security_classification,
                    impersonator_type, impersonator_id, impersonator_name,
                    impersonation_justification, impersonation_ticket, impersonation_session_id,
                    metadata, changes,
                    integrity_hash, previous_hash, key_id
                ) VALUES (
                    @Id, @OccurredAt, @TenantId, @Source,
                    @ActorType, @ActorId, @ActorName,
                    @ActionCode,
                    @ResourceType, @ResourceId, @AggregateType, @AggregateId,
                    @Outcome, @ErrorCode,
                    @CorrelationId, @CausationId, @RequestId, @IpAddress, @UserAgent, @IdempotencyKey,
                    @ExecutionPlane, @OrganizationId, @SecurityClassification,
                    @ImpersonatorType, @ImpersonatorId, @ImpersonatorName,
                    @ImpersonationJustification, @ImpersonationTicket, @ImpersonationSessionId,
                    @Metadata::jsonb, @Changes::jsonb,
                    @IntegrityHash, @PreviousHash, @KeyId
                )
                """;
        }

        return $"""
            INSERT INTO {_qualifiedTable} (
                id, occurred_at, tenant_id, source,
                actor_type, actor_id, actor_name,
                action_code,
                resource_type, resource_id, aggregate_type, aggregate_id,
                outcome, error_code,
                correlation_id, causation_id, request_id, ip_address, user_agent, idempotency_key,
                changes,
                integrity_hash, previous_hash
            ) VALUES (
                @Id, @OccurredAt, @TenantId, @Source,
                @ActorType, @ActorId, @ActorName,
                @ActionCode,
                @ResourceType, @ResourceId, @AggregateType, @AggregateId,
                @Outcome, @ErrorCode,
                @CorrelationId, @CausationId, @RequestId, @IpAddress, @UserAgent, @IdempotencyKey,
                @Changes::jsonb,
                @IntegrityHash, @PreviousHash
            )
            """;
    }

    private (string Sql, string CountSql, DynamicParameters Parameters) BuildQuerySql(AuditQuery query)
    {
        var where = new List<string>
        {
            "tenant_id = @TenantId",
            "occurred_at >= @MinDate"
        };

        var p = new DynamicParameters();
        p.Add("TenantId", query.TenantId.Value);
        p.Add("MinDate", query.From?.UtcDateTime ?? DateTime.UnixEpoch);

        if (query.To.HasValue) { where.Add("occurred_at <= @MaxDate"); p.Add("MaxDate", query.To.Value.UtcDateTime); }
        if (query.ActorId is not null) { where.Add("actor_id = @ActorId"); p.Add("ActorId", query.ActorId); }
        if (query.ActionCode is not null) { where.Add("action_code = @ActionCode"); p.Add("ActionCode", query.ActionCode); }
        if (query.ResourceType is not null) { where.Add("resource_type = @ResourceType"); p.Add("ResourceType", query.ResourceType); }
        if (query.ResourceId is not null) { where.Add("resource_id = @ResourceId"); p.Add("ResourceId", query.ResourceId); }
        if (query.Outcome.HasValue) { where.Add("outcome = @Outcome"); p.Add("Outcome", (byte)query.Outcome.Value); }
        if (query.CorrelationId is not null) { where.Add("correlation_id = @CorrelationId"); p.Add("CorrelationId", query.CorrelationId); }
        if (query.ExecutionPlane.HasValue) { where.Add("execution_plane = @ExecutionPlane"); p.Add("ExecutionPlane", (byte)query.ExecutionPlane.Value); }
        if (query.OrganizationId is not null) { where.Add("organization_id = @OrganizationId"); p.Add("OrganizationId", query.OrganizationId); }
        if (query.ImpersonatorId is not null) { where.Add("impersonator_id = @ImpersonatorId"); p.Add("ImpersonatorId", query.ImpersonatorId); }
        if (query.SecurityClassification.HasValue) { where.Add("security_classification = @SecurityClassification"); p.Add("SecurityClassification", (byte)query.SecurityClassification.Value); }

        var countSql = $"SELECT COUNT(*) FROM {_qualifiedTable} WHERE {string.Join(" AND ", where)}";

        if (AuditCursorToken.TryParse(query.ContinuationToken, out var cursorDate, out var cursorId))
        {
            var cmpOp = query.SortDirection == AuditSortDirection.Descending ? "<" : ">";
            where.Add($"""
                (occurred_at, id) {cmpOp} (@CursorDate, @CursorId)
                """);
            p.Add("CursorDate", cursorDate);
            p.Add("CursorId", cursorId);
        }

        var sortDir = query.SortDirection == AuditSortDirection.Descending ? "DESC" : "ASC";
        var extendedProjection = _options.IncludeExtendedSecurityColumns
            ? ", " + """
                   execution_plane AS "ExecutionPlane", organization_id AS "OrganizationId", security_classification AS "SecurityClassification",
                   impersonator_type AS "ImpersonatorType", impersonator_id AS "ImpersonatorId", impersonator_name AS "ImpersonatorName",
                   impersonation_justification AS "ImpersonationJustification", impersonation_ticket AS "ImpersonationTicket", impersonation_session_id AS "ImpersonationSessionId",
                   metadata::text AS "MetadataJson", key_id AS "KeyId"
              """
            : string.Empty;

        var sql = $"""
            SELECT id AS "Id", occurred_at AS "OccurredAt", tenant_id AS "TenantId", source AS "Source",
                   actor_type AS "ActorType", actor_id AS "ActorId", actor_name AS "ActorName",
                   action_code AS "ActionCode",
                   resource_type AS "ResourceType", resource_id AS "ResourceId", aggregate_type AS "AggregateType", aggregate_id AS "AggregateId",
                   outcome AS "Outcome", error_code AS "ErrorCode",
                   correlation_id AS "CorrelationId", causation_id AS "CausationId", request_id AS "RequestId", ip_address::text AS "IpAddress", user_agent AS "UserAgent", idempotency_key AS "IdempotencyKey",
                   changes::text AS "ChangesJson",
                   integrity_hash AS "IntegrityHash", previous_hash AS "PreviousHash"{extendedProjection}
            FROM {_qualifiedTable}
            WHERE {string.Join(" AND ", where)}
            ORDER BY occurred_at {sortDir}, id {sortDir}
            LIMIT {query.PageSize + 1}
            """;

        return (sql, countSql, p);
    }

    // Mapping

    private DynamicParameters ToParameters(AuditRecord record)
    {
        var p = new DynamicParameters();
        p.Add("Id", record.Id);
        p.Add("OccurredAt", record.OccurredAt);
        p.Add("TenantId", StripNullBytes(record.Context.TenantId.Value));
        p.Add("Source", StripNullBytes(record.Context.Source));
        p.Add("ActorType", (byte)record.Actor.Type);
        p.Add("ActorId", StripNullBytes(record.Actor.Id));
        p.Add("ActorName", StripNullBytes(record.Actor.DisplayName));
        p.Add("ActionCode", StripNullBytes(record.Action.Code));
        p.Add("ResourceType", StripNullBytes(record.Resource.Type));
        p.Add("ResourceId", StripNullBytes(record.Resource.Id));
        p.Add("AggregateType", StripNullBytes(record.Resource.AggregateType));
        p.Add("AggregateId", StripNullBytes(record.Resource.AggregateId));
        p.Add("Outcome", (byte)record.Outcome);
        p.Add("ErrorCode", StripNullBytes(record.ErrorCode));
        p.Add("CorrelationId", StripNullBytes(record.Context.CorrelationId));
        p.Add("CausationId", StripNullBytes(record.Context.CausationId));
        p.Add("RequestId", StripNullBytes(record.Context.RequestId));
        p.Add("IpAddress", StripNullBytes(record.Context.IpAddress));
        p.Add("UserAgent", StripNullBytes(record.Context.UserAgent));
        p.Add("IdempotencyKey", StripNullBytes(record.Context.IdempotencyKey));
        p.Add("Changes", StripNullBytes(SerializeChanges(record.Changes)));
        p.Add("IntegrityHash", StripNullBytes(record.IntegrityHash));
        p.Add("PreviousHash", StripNullBytes(record.PreviousHash));

        if (_options.IncludeExtendedSecurityColumns)
        {
            p.Add("ExecutionPlane", (byte)record.Context.ExecutionPlane);
            p.Add("OrganizationId", StripNullBytes(record.Context.OrganizationId));
            p.Add("SecurityClassification", (byte)record.SecurityClassification);
            p.Add("ImpersonatorType", record.Impersonation is { } imp ? (byte?)imp.ImpersonatorType : null);
            p.Add("ImpersonatorId", StripNullBytes(record.Impersonation?.ImpersonatorId));
            p.Add("ImpersonatorName", StripNullBytes(record.Impersonation?.ImpersonatorDisplayName));
            p.Add("ImpersonationJustification", StripNullBytes(record.Impersonation?.Justification));
            p.Add("ImpersonationTicket", StripNullBytes(record.Impersonation?.TicketReference));
            p.Add("ImpersonationSessionId", StripNullBytes(record.Impersonation?.SessionId));
            p.Add("Metadata", StripNullBytes(SerializeMetadata(record.Context.Metadata)));
            p.Add("KeyId", StripNullBytes(record.KeyId));
        }

        return p;
    }

    private static string? StripNullBytes(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOf('\0') < 0)
        {
            return value;
        }

        return value.Replace("\0", string.Empty, StringComparison.Ordinal);
    }

    private static void ValidateTenantId(TenantId tenantId, string paramName)
    {
        if (!tenantId.IsValid)
        {
            throw new ArgumentException("TenantId cannot be default or whitespace.", paramName);
        }
    }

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

        var dict = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var kvp in metadata)
        {
            dict[kvp.Key] = kvp.Value;
        }

        return JsonSerializer.Serialize(dict, AuditJsonContext.Default.DictionaryStringString);
    }

    private static Dictionary<string, string>? DeserializeMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var dict = JsonSerializer.Deserialize(json, AuditJsonContext.Default.DictionaryStringString);
        return dict is { Count: > 0 } ? dict : null;
    }

    private static AuditRecord MapRow(AuditRecordRow row)
    {
        var changes = DeserializeChanges(row.ChangesJson);
        var metadata = DeserializeMetadata(row.MetadataJson);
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

        return new AuditRecord
        {
            Id = row.Id,
            OccurredAt = row.OccurredAt,
            Actor = new AuditActor((AuditActorType)row.ActorType, row.ActorId, row.ActorName),
            Action = new AuditAction(row.ActionCode),
            Resource = new AuditResource(row.ResourceType, row.ResourceId, row.AggregateType, row.AggregateId),
            Outcome = (AuditOutcome)row.Outcome,
            ErrorCode = row.ErrorCode,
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
            Changes = changes,
            IntegrityHash = row.IntegrityHash,
            PreviousHash = row.PreviousHash,
            KeyId = row.KeyId,
            Impersonation = impersonation,
            SecurityClassification = (AuditSecurityClassification)row.SecurityClassification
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

    // Internal row DTOs

    [SuppressMessage("Minor Code Smell", "S3459:Unassigned auto-property", Justification = "Instantiated and mapped dynamically by Dapper.")]
    [SuppressMessage("Major Code Smell", "S1144:Unused private types or members", Justification = "Instantiated and mapped dynamically by Dapper.")]
    private sealed class SavedGucRow
    {
        public string? TenantId { get; set; }
        public string? ExecutionPlane { get; set; }
        public string? OrganizationId { get; set; }
    }

    [SuppressMessage("Minor Code Smell", "S3459:Unassigned auto-property", Justification = "Instantiated and mapped dynamically by Dapper.")]
    [SuppressMessage("Major Code Smell", "S1144:Unused private types or members", Justification = "Instantiated and mapped dynamically by Dapper.")]
    private sealed class AuditRecordRow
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

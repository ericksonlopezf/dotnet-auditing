// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace EricksonLopez.Auditing.Dapper;

/// <summary>Provides a database-agnostic audit store implementation using Dapper and standard ANSI SQL with transactional Unit of Work enlistment support.</summary>
public sealed class DapperAuditStore : ITransactionalAuditStore
{
    private readonly DapperAuditStoreOptions _options;
    private readonly IAuditSensitivityPipeline? _sensitivityPipeline;
    private readonly string _table;

    /// <summary>Initializes a new instance of the <see cref="DapperAuditStore"/> class.</summary>
    /// <param name="options">The configuration options for the Dapper audit store.</param>
    /// <param name="sensitivityPipeline">The optional sensitivity pipeline to sanitize records before persistence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public DapperAuditStore(
        DapperAuditStoreOptions options,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sensitivityPipeline = sensitivityPipeline;
        _table = options.Table;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="record"/> has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Table name is a sanitized configuration identifier that cannot be parameterized in SQL.")]
    public async ValueTask AppendAsync(
        AuditRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateTenantId(record.Context.TenantId, nameof(record));

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        using var connection = _options.ConnectionFactory();
        await AppendCoreAsync(record, connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="record"/> has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Table name is a sanitized configuration identifier that cannot be parameterized in SQL.")]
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

        await AppendCoreAsync(record, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or any element in <paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="records"/> contains entries belonging to different tenants.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Table name is a sanitized configuration identifier that cannot be parameterized in SQL.")]
    public async ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        if (records.Count == 0)
        {
            return;
        }

        records = await SanitizeAndValidateBatchAsync(records, cancellationToken).ConfigureAwait(false);

        using var connection = _options.ConnectionFactory();
        await EnsureOpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        using var tx = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        await ExecuteBatchInsertAsync(records, connection, tx, cancellationToken).ConfigureAwait(false);
        tx.Commit();
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/>, any element in <paramref name="records"/>, or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or white-space <see cref="AuditContext.TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="records"/> contains entries belonging to different tenants.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Table name is a sanitized configuration identifier that cannot be parameterized in SQL.")]
    public async ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(connection);

        if (records.Count == 0)
        {
            return;
        }

        records = await SanitizeAndValidateBatchAsync(records, cancellationToken).ConfigureAwait(false);

        await EnsureOpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        if (transaction is null)
        {
            using var localTx = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
            await ExecuteBatchInsertAsync(records, connection, localTx, cancellationToken).ConfigureAwait(false);
            localTx.Commit();
            return;
        }

        await ExecuteBatchInsertAsync(records, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AuditQuery.PageSize"/> is less than <c>1</c> or greater than <c>1000</c>.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="AuditQuery.TenantId"/> is invalid, <see cref="AuditQuery.From"/> is later than <see cref="AuditQuery.To"/>,
    /// or <see cref="AuditQuery.ContinuationToken"/> is malformed.
    /// </exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Table name is a sanitized configuration identifier that cannot be parameterized in SQL.")]
    public async ValueTask<AuditQueryResult> QueryAsync(
        AuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.TenantId.IsValid)
        {
            throw new ArgumentException("TenantId must be a non-empty valid tenant identifier.", nameof(query));
        }

        if (query.PageSize is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "PageSize must be between 1 and 1000.");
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
        await EnsureOpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        var conditions = new List<string> { "tenant_id = @TenantId" };
        var dynamicParams = new DynamicParameters();
        dynamicParams.Add("TenantId", query.TenantId.Value);

        if (!string.IsNullOrWhiteSpace(query.ActorId))
        {
            conditions.Add("actor_id = @ActorId");
            dynamicParams.Add("ActorId", query.ActorId);
        }

        if (!string.IsNullOrWhiteSpace(query.ActionCode))
        {
            conditions.Add("action_code = @ActionCode");
            dynamicParams.Add("ActionCode", query.ActionCode);
        }

        if (!string.IsNullOrWhiteSpace(query.ResourceType))
        {
            conditions.Add("resource_type = @ResourceType");
            dynamicParams.Add("ResourceType", query.ResourceType);
        }

        if (!string.IsNullOrWhiteSpace(query.ResourceId))
        {
            conditions.Add("resource_id = @ResourceId");
            dynamicParams.Add("ResourceId", query.ResourceId);
        }

        if (query.Outcome.HasValue)
        {
            conditions.Add("outcome = @Outcome");
            dynamicParams.Add("Outcome", (byte)query.Outcome.Value);
        }

        if (query.From.HasValue)
        {
            conditions.Add("occurred_at >= @From");
            dynamicParams.Add("From", query.From.Value);
        }

        if (query.To.HasValue)
        {
            conditions.Add("occurred_at <= @To");
            dynamicParams.Add("To", query.To.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.CorrelationId))
        {
            conditions.Add("correlation_id = @CorrelationId");
            dynamicParams.Add("CorrelationId", query.CorrelationId);
        }

        if (query.ExecutionPlane.HasValue)
        {
            conditions.Add("execution_plane = @ExecutionPlane");
            dynamicParams.Add("ExecutionPlane", (byte)query.ExecutionPlane.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.OrganizationId))
        {
            conditions.Add("organization_id = @OrganizationId");
            dynamicParams.Add("OrganizationId", query.OrganizationId);
        }

        if (!string.IsNullOrWhiteSpace(query.ImpersonatorId))
        {
            conditions.Add("impersonator_id = @ImpersonatorId");
            dynamicParams.Add("ImpersonatorId", query.ImpersonatorId);
        }

        if (query.SecurityClassification.HasValue)
        {
            conditions.Add("security_classification = @SecurityClassification");
            dynamicParams.Add("SecurityClassification", (byte)query.SecurityClassification.Value);
        }

        long? totalCount = null;
        if (query.IncludeTotalCount)
        {
            var countWhere = string.Join(" AND ", conditions);
            var countSql = $"SELECT COUNT(*) FROM {_table} WHERE {countWhere};";
            totalCount = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    countSql,
                    dynamicParams,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        if (hasCursor)
        {
            var cmpOp = query.SortDirection == AuditSortDirection.Descending ? "<" : ">";
            conditions.Add($"(occurred_at {cmpOp} @CursorDate OR (occurred_at = @CursorDate AND id {cmpOp} @CursorId))");
            dynamicParams.Add("CursorDate", cursorDate);
            dynamicParams.Add("CursorId", cursorId);
        }

        var whereClause = string.Join(" AND ", conditions);
        var pageSize = query.PageSize;
        dynamicParams.Add("Limit", pageSize + 1);

        var orderClause = query.SortDirection == AuditSortDirection.Descending
            ? "ORDER BY occurred_at DESC, id DESC"
            : "ORDER BY occurred_at ASC, id ASC";

        var limitClause = _options.Dialect == DapperSqlDialect.AnsiFetchFirst
            ? "FETCH FIRST @Limit ROWS ONLY;"
            : "LIMIT @Limit;";

        var selectProjection = BuildSelectProjection();
        var sql = $@"
            SELECT
                {selectProjection}
            FROM {_table}
            WHERE {whereClause}
            {orderClause}
            {limitClause}";

        var rows = (await connection.QueryAsync<AuditRecordRow>(
            new CommandDefinition(
                sql,
                dynamicParams,
                cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();

        var hasMore = rows.Count > pageSize;
        var pageRows = rows.Take(pageSize).ToList();
        var nextCursor = hasMore
            ? AuditCursorToken.Create(pageRows[^1].OccurredAt, pageRows[^1].Id)
            : null;

        var records = pageRows.Select(MapRow).ToList();
        return new AuditQueryResult(records, nextCursor, hasMore, totalCount);
    }

    /// <summary>Retrieves a single audit record by its unique identifier and tenant scope.</summary>
    /// <param name="id">The unique identifier of the audit record to retrieve.</param>
    /// <param name="tenantId">The tenant identifier scoping the lookup.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the matching <see cref="AuditRecord"/>, or <see langword="null"/> if not found.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or white-space.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Table name is a sanitized configuration identifier that cannot be parameterized in SQL.")]
    public async ValueTask<AuditRecord?> GetByIdAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        using var connection = _options.ConnectionFactory();
        await EnsureOpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        var selectProjection = BuildSelectProjection();
        var singleLimit = _options.Dialect == DapperSqlDialect.AnsiFetchFirst
            ? "FETCH FIRST 1 ROWS ONLY;"
            : "LIMIT 1;";

        var sql = $@"
            SELECT
                {selectProjection}
            FROM {_table}
            WHERE id = @Id AND tenant_id = @TenantId
            {singleLimit}";

        var row = await connection.QuerySingleOrDefaultAsync<AuditRecordRow>(
            new CommandDefinition(
                sql,
                new { Id = id, TenantId = tenantId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return row is null ? null : MapRow(row);
    }

    private async Task AppendCoreAsync(
        AuditRecord record,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await EnsureOpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        var sql = BuildInsertSql();
        var parameters = ToParameters(record);
        await connection.ExecuteAsync(new CommandDefinition(
            sql,
            parameters,
            transaction: transaction,
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private async Task ExecuteBatchInsertAsync(
        IReadOnlyList<AuditRecord> records,
        IDbConnection connection,
        IDbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var sql = BuildInsertSql();
        var batchParameters = new DynamicParameters[records.Count];
        for (int i = 0; i < records.Count; i++)
        {
            batchParameters[i] = ToParameters(records[i]);
        }

        await connection.ExecuteAsync(new CommandDefinition(
            sql,
            batchParameters,
            transaction: transaction,
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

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

    private string BuildInsertSql()
    {
        if (_options.IncludeExtendedSecurityColumns)
        {
            return $@"
            INSERT INTO {_table} (
                id, occurred_at, tenant_id, source,
                actor_type, actor_id, actor_name, action_code,
                resource_type, resource_id, aggregate_type, aggregate_id,
                outcome, error_code,
                correlation_id, causation_id, request_id, ip_address, user_agent, idempotency_key,
                execution_plane, organization_id, security_classification,
                impersonator_type, impersonator_id, impersonator_name,
                impersonation_justification, impersonation_ticket, impersonation_session_id,
                metadata_json, changes_json, integrity_hash, previous_hash, key_id
            ) VALUES (
                @Id, @OccurredAt, @TenantId, @Source,
                @ActorType, @ActorId, @ActorName, @ActionCode,
                @ResourceType, @ResourceId, @AggregateType, @AggregateId,
                @Outcome, @ErrorCode,
                @CorrelationId, @CausationId, @RequestId, @IpAddress, @UserAgent, @IdempotencyKey,
                @ExecutionPlane, @OrganizationId, @SecurityClassification,
                @ImpersonatorType, @ImpersonatorId, @ImpersonatorName,
                @ImpersonationJustification, @ImpersonationTicket, @ImpersonationSessionId,
                @MetadataJson, @Changes, @IntegrityHash, @PreviousHash, @KeyId
            );";
        }

        return $@"
            INSERT INTO {_table} (
                id, occurred_at, tenant_id, source,
                actor_type, actor_id, actor_name, action_code,
                resource_type, resource_id, aggregate_type, aggregate_id,
                outcome, error_code,
                correlation_id, causation_id, request_id, ip_address, user_agent,
                changes_json, integrity_hash, previous_hash
            ) VALUES (
                @Id, @OccurredAt, @TenantId, @Source,
                @ActorType, @ActorId, @ActorName, @ActionCode,
                @ResourceType, @ResourceId, @AggregateType, @AggregateId,
                @Outcome, @ErrorCode,
                @CorrelationId, @CausationId, @RequestId, @IpAddress, @UserAgent,
                @Changes, @IntegrityHash, @PreviousHash
            );";
    }

    private string BuildSelectProjection()
    {
        const string baseProjection = """
            id, occurred_at AS OccurredAt, tenant_id AS TenantId, source,
            actor_type AS ActorType, actor_id AS ActorId, actor_name AS ActorName,
            action_code AS ActionCode,
            resource_type AS ResourceType, resource_id AS ResourceId,
            aggregate_type AS AggregateType, aggregate_id AS AggregateId,
            outcome, error_code AS ErrorCode,
            correlation_id AS CorrelationId, causation_id AS CausationId,
            request_id AS RequestId, ip_address AS IpAddress, user_agent AS UserAgent,
            changes_json AS ChangesJson, integrity_hash AS IntegrityHash, previous_hash AS PreviousHash
            """;

        if (!_options.IncludeExtendedSecurityColumns)
        {
            return baseProjection;
        }

        return baseProjection + ", " + """
            idempotency_key AS IdempotencyKey,
            execution_plane AS ExecutionPlane,
            organization_id AS OrganizationId,
            security_classification AS SecurityClassification,
            impersonator_type AS ImpersonatorType,
            impersonator_id AS ImpersonatorId,
            impersonator_name AS ImpersonatorName,
            impersonation_justification AS ImpersonationJustification,
            impersonation_ticket AS ImpersonationTicket,
            impersonation_session_id AS ImpersonationSessionId,
            metadata_json AS MetadataJson,
            key_id AS KeyId
            """;
    }

    private static async Task EnsureOpenConnectionAsync(IDbConnection connection, CancellationToken cancellationToken)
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

    private DynamicParameters ToParameters(AuditRecord record)
    {
        var p = new DynamicParameters();
        p.Add("Id", record.Id);
        p.Add("OccurredAt", record.OccurredAt);
        p.Add("TenantId", record.Context.TenantId.Value);
        p.Add("Source", record.Context.Source);
        p.Add("ActorType", (byte)record.Actor.Type);
        p.Add("ActorId", record.Actor.Id);
        p.Add("ActorName", record.Actor.DisplayName);
        p.Add("ActionCode", record.Action.Code);
        p.Add("ResourceType", record.Resource.Type);
        p.Add("ResourceId", record.Resource.Id);
        p.Add("AggregateType", record.Resource.AggregateType);
        p.Add("AggregateId", record.Resource.AggregateId);
        p.Add("Outcome", (byte)record.Outcome);
        p.Add("ErrorCode", record.ErrorCode);
        p.Add("CorrelationId", record.Context.CorrelationId);
        p.Add("CausationId", record.Context.CausationId);
        p.Add("RequestId", record.Context.RequestId);
        p.Add("IpAddress", record.Context.IpAddress);
        p.Add("UserAgent", record.Context.UserAgent);
        p.Add("Changes", SerializeChanges(record.Changes));
        p.Add("IntegrityHash", record.IntegrityHash);
        p.Add("PreviousHash", record.PreviousHash);

        if (_options.IncludeExtendedSecurityColumns)
        {
            p.Add("IdempotencyKey", record.Context.IdempotencyKey);
            p.Add("ExecutionPlane", (byte)record.Context.ExecutionPlane);
            p.Add("OrganizationId", record.Context.OrganizationId);
            p.Add("SecurityClassification", (byte)record.SecurityClassification);
            p.Add("ImpersonatorType", record.Impersonation is { } imp ? (byte?)imp.ImpersonatorType : null);
            p.Add("ImpersonatorId", record.Impersonation?.ImpersonatorId);
            p.Add("ImpersonatorName", record.Impersonation?.ImpersonatorDisplayName);
            p.Add("ImpersonationJustification", record.Impersonation?.Justification);
            p.Add("ImpersonationTicket", record.Impersonation?.TicketReference);
            p.Add("ImpersonationSessionId", record.Impersonation?.SessionId);
            p.Add("MetadataJson", SerializeMetadata(record.Context.Metadata));
            p.Add("KeyId", record.KeyId);
        }

        return p;
    }

    private static string? SerializeChanges(IReadOnlyList<AuditChange>? changes)
    {
        if (changes is null || changes.Count == 0) return null;

        var dtos = new List<AuditChangeDto>(changes.Count);
        foreach (var c in changes)
        {
            dtos.Add(new AuditChangeDto(c.Field, c.OldValue, c.NewValue, c.IsRedacted));
        }

        return JsonSerializer.Serialize(dtos, DapperAuditJsonContext.Default.ListAuditChangeDto);
    }

    private static string? SerializeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return null;

        var dict = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var kvp in metadata)
        {
            dict[kvp.Key] = kvp.Value;
        }

        return JsonSerializer.Serialize(dict, DapperAuditJsonContext.Default.DictionaryStringString);
    }

    private static Dictionary<string, string>? DeserializeMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var dict = JsonSerializer.Deserialize(json, DapperAuditJsonContext.Default.DictionaryStringString);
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
            Actor = new AuditActor((AuditActorType)row.ActorType, row.ActorId!, row.ActorName),
            Action = new AuditAction(row.ActionCode!),
            Resource = new AuditResource(row.ResourceType!, row.ResourceId!, row.AggregateType, row.AggregateId),
            Outcome = (AuditOutcome)row.Outcome,
            ErrorCode = row.ErrorCode,
            Context = new AuditContext(
                TenantId: row.TenantId!,
                Source: row.Source!,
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

        var dtos = JsonSerializer.Deserialize(json, DapperAuditJsonContext.Default.ListAuditChangeDto);
        if (dtos is null || dtos.Count == 0) return null;

        var result = new AuditChange[dtos.Count];
        for (int i = 0; i < dtos.Count; i++)
        {
            var d = dtos[i];
            result[i] = new AuditChange(d.Field, d.OldValue, d.NewValue, d.IsRedacted);
        }

        return result;
    }

    [SuppressMessage("Minor Code Smell", "S3459:Unassigned auto-property", Justification = "Instantiated and mapped dynamically by Dapper.")]
    [SuppressMessage("Major Code Smell", "S1144:Unused private types or members", Justification = "Instantiated and mapped dynamically by Dapper.")]
    private sealed class AuditRecordRow
    {
        public Guid Id { get; set; }
        public DateTimeOffset OccurredAt { get; set; }
        public string? TenantId { get; set; }
        public string? Source { get; set; }
        public byte ActorType { get; set; }
        public string? ActorId { get; set; }
        public string? ActorName { get; set; }
        public string? ActionCode { get; set; }
        public string? ResourceType { get; set; }
        public string? ResourceId { get; set; }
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

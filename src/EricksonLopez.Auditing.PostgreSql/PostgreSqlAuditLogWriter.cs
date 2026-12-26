// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>
/// High-throughput typed PostgreSQL <c>UNNEST</c> batch writer for immutable audit records,
/// enforcing tenant-scoped RLS <c>set_config(..., true)</c> and zero-reflection JSONB serialization.
/// </summary>
public sealed class PostgreSqlAuditLogWriter
{
    private readonly PostgreSqlAuditStoreOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _qualifiedTable;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlAuditLogWriter"/> class.
    /// </summary>
    /// <param name="options">The PostgreSQL audit store configuration options.</param>
    /// <param name="timeProvider">The optional time provider used for batch write telemetry.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public PostgreSqlAuditLogWriter(
        PostgreSqlAuditStoreOptions options,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _qualifiedTable = $"{options.Schema}.{options.Table}";
    }

    /// <summary>
    /// Persists a homogeneous-tenant batch of audit records using a single typed PostgreSQL <c>UNNEST</c> statement
    /// inside a transaction-scoped RLS session.
    /// </summary>
    /// <param name="records">The homogeneous-tenant audit records to persist.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous batch write operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or any element is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or whitespace <see cref="TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException">Records in <paramref name="records"/> belong to multiple tenants.</exception>
    public async ValueTask WriteBatchAsync(
        IReadOnlyList<AuditRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        ValidateHomogeneousBatch(records);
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

        await WriteBatchAsync(records, connection, transaction, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
    }

    /// <summary>
    /// Persists a homogeneous-tenant batch of audit records on an already open connection and transaction
    /// using a single typed PostgreSQL <c>UNNEST</c> statement.
    /// </summary>
    /// <param name="records">The homogeneous-tenant audit records to persist.</param>
    /// <param name="connection">An open database connection.</param>
    /// <param name="transaction">The active transaction scoping PostgreSQL RLS session state, if any.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous batch write operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="records"/>, any element in <paramref name="records"/>, or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any record has a default or whitespace <see cref="TenantId"/>.</exception>
    /// <exception cref="InvalidOperationException">Records in <paramref name="records"/> belong to multiple tenants.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    [SuppressMessage("Security", "S2077:Use a parameterized query instead of string formatting.", Justification = "Schema and table names are validated SQL identifiers configured via options.")]
    public async ValueTask WriteBatchAsync(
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

        ValidateHomogeneousBatch(records);
        cancellationToken.ThrowIfCancellationRequested();

        var startTimestamp = _timeProvider.GetTimestamp();
        int count = records.Count;
        bool includeExtended = _options.IncludeExtendedSecurityColumns;

        var ids = new Guid[count];
        var occurredAts = new DateTimeOffset[count];
        var tenantIds = new string[count];
        var sources = new string[count];
        var actorTypes = new short[count];
        var actorIds = new string[count];
        var actorNames = new string?[count];
        var actionCodes = new string[count];
        var resourceTypes = new string[count];
        var resourceIds = new string[count];
        var aggregateTypes = new string?[count];
        var aggregateIds = new string?[count];
        var outcomes = new short[count];
        var errorCodes = new string?[count];
        var correlationIds = new string?[count];
        var causationIds = new string?[count];
        var requestIds = new string?[count];
        var ipAddresses = new string?[count];
        var userAgents = new string?[count];
        var idempotencyKeys = new string?[count];
        var changesJsons = new string?[count];
        var integrityHashes = new string?[count];
        var previousHashes = new string?[count];

        short[] executionPlanes = [];
        string?[] organizationIds = [];
        short[] securityClassifications = [];
        short?[] impersonatorTypes = [];
        string?[] impersonatorIds = [];
        string?[] impersonatorNames = [];
        string?[] impersonationJustifications = [];
        string?[] impersonationTickets = [];
        string?[] impersonationSessionIds = [];
        string?[] metadataJsons = [];
        string?[] keyIds = [];

        if (includeExtended)
        {
            executionPlanes = new short[count];
            organizationIds = new string?[count];
            securityClassifications = new short[count];
            impersonatorTypes = new short?[count];
            impersonatorIds = new string?[count];
            impersonatorNames = new string?[count];
            impersonationJustifications = new string?[count];
            impersonationTickets = new string?[count];
            impersonationSessionIds = new string?[count];
            metadataJsons = new string?[count];
            keyIds = new string?[count];
        }

        for (int i = 0; i < count; i++)
        {
            var record = records[i];
            ids[i] = record.Id;
            occurredAts[i] = record.OccurredAt.ToUniversalTime();
            tenantIds[i] = StripNullBytesRequired(record.Context.TenantId.Value);
            sources[i] = StripNullBytesRequired(record.Context.Source);
            actorTypes[i] = (short)(byte)record.Actor.Type;
            actorIds[i] = StripNullBytesRequired(record.Actor.Id);
            actorNames[i] = StripNullBytes(record.Actor.DisplayName);
            actionCodes[i] = StripNullBytesRequired(record.Action.Code);
            resourceTypes[i] = StripNullBytesRequired(record.Resource.Type);
            resourceIds[i] = StripNullBytesRequired(record.Resource.Id);
            aggregateTypes[i] = StripNullBytes(record.Resource.AggregateType);
            aggregateIds[i] = StripNullBytes(record.Resource.AggregateId);
            outcomes[i] = (short)(byte)record.Outcome;
            errorCodes[i] = StripNullBytes(record.ErrorCode);
            correlationIds[i] = StripNullBytes(record.Context.CorrelationId);
            causationIds[i] = StripNullBytes(record.Context.CausationId);
            requestIds[i] = StripNullBytes(record.Context.RequestId);
            ipAddresses[i] = StripNullBytes(record.Context.IpAddress);
            userAgents[i] = StripNullBytes(record.Context.UserAgent);
            idempotencyKeys[i] = StripNullBytes(record.Context.IdempotencyKey);
            changesJsons[i] = StripNullBytes(SerializeChanges(record.Changes));
            integrityHashes[i] = StripNullBytes(record.IntegrityHash);
            previousHashes[i] = StripNullBytes(record.PreviousHash);

            if (includeExtended)
            {
                executionPlanes[i] = (short)(byte)record.Context.ExecutionPlane;
                organizationIds[i] = StripNullBytes(record.Context.OrganizationId);
                securityClassifications[i] = (short)(byte)record.SecurityClassification;
                impersonatorTypes[i] = record.Impersonation is { } imp ? (short)(byte)imp.ImpersonatorType : null;
                impersonatorIds[i] = StripNullBytes(record.Impersonation?.ImpersonatorId);
                impersonatorNames[i] = StripNullBytes(record.Impersonation?.ImpersonatorDisplayName);
                impersonationJustifications[i] = StripNullBytes(record.Impersonation?.Justification);
                impersonationTickets[i] = StripNullBytes(record.Impersonation?.TicketReference);
                impersonationSessionIds[i] = StripNullBytes(record.Impersonation?.SessionId);
                metadataJsons[i] = StripNullBytes(SerializeMetadata(record.Context.Metadata));
                keyIds[i] = StripNullBytes(record.KeyId);
            }
        }

        string sql = BuildUnnestInsertSql(includeExtended);

        if (connection is NpgsqlConnection npgsqlConnection)
        {
            await using var npgsqlCommand = npgsqlConnection.CreateCommand();
            npgsqlCommand.CommandText = sql;
            npgsqlCommand.Transaction = transaction as NpgsqlTransaction;

            AddNpgsqlParameters(
                npgsqlCommand,
                includeExtended,
                ids,
                occurredAts,
                tenantIds,
                sources,
                actorTypes,
                actorIds,
                actorNames,
                actionCodes,
                resourceTypes,
                resourceIds,
                aggregateTypes,
                aggregateIds,
                outcomes,
                errorCodes,
                correlationIds,
                causationIds,
                requestIds,
                ipAddresses,
                userAgents,
                idempotencyKeys,
                changesJsons,
                integrityHashes,
                previousHashes,
                executionPlanes,
                organizationIds,
                securityClassifications,
                impersonatorTypes,
                impersonatorIds,
                impersonatorNames,
                impersonationJustifications,
                impersonationTickets,
                impersonationSessionIds,
                metadataJsons,
                keyIds);

            await npgsqlCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;

            AddGenericParameters(
                command,
                includeExtended,
                ids,
                occurredAts,
                tenantIds,
                sources,
                actorTypes,
                actorIds,
                actorNames,
                actionCodes,
                resourceTypes,
                resourceIds,
                aggregateTypes,
                aggregateIds,
                outcomes,
                errorCodes,
                correlationIds,
                causationIds,
                requestIds,
                ipAddresses,
                userAgents,
                idempotencyKeys,
                changesJsons,
                integrityHashes,
                previousHashes,
                executionPlanes,
                organizationIds,
                securityClassifications,
                impersonatorTypes,
                impersonatorIds,
                impersonatorNames,
                impersonationJustifications,
                impersonationTickets,
                impersonationSessionIds,
                metadataJsons,
                keyIds);

            if (command is DbCommand dbCommand)
            {
                await dbCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                command.ExecuteNonQuery();
            }
        }

        if (Activity.Current is { } activity)
        {
            var elapsed = _timeProvider.GetElapsedTime(startTimestamp);
            activity.SetTag("db.audit.batch_size", count);
            activity.SetTag("db.audit.batch_duration_ms", elapsed.TotalMilliseconds);
        }
    }

    internal string BuildUnnestInsertSql(bool includeExtended)
    {
        if (includeExtended)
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
                )
                SELECT
                    u.id, u.occurred_at, u.tenant_id, u.source,
                    u.actor_type, u.actor_id, u.actor_name,
                    u.action_code,
                    u.resource_type, u.resource_id, u.aggregate_type, u.aggregate_id,
                    u.outcome, u.error_code,
                    u.correlation_id, u.causation_id, u.request_id, u.ip_address, u.user_agent, u.idempotency_key,
                    u.execution_plane, u.organization_id, u.security_classification,
                    u.impersonator_type, u.impersonator_id, u.impersonator_name,
                    u.impersonation_justification, u.impersonation_ticket, u.impersonation_session_id,
                    u.metadata, u.changes,
                    u.integrity_hash, u.previous_hash, u.key_id
                FROM UNNEST(
                    @Ids::uuid[], @OccurredAts::timestamptz[], @TenantIds::text[], @Sources::text[],
                    @ActorTypes::smallint[], @ActorIds::text[], @ActorNames::text[],
                    @ActionCodes::text[],
                    @ResourceTypes::text[], @ResourceIds::text[], @AggregateTypes::text[], @AggregateIds::text[],
                    @Outcomes::smallint[], @ErrorCodes::text[],
                    @CorrelationIds::text[], @CausationIds::text[], @RequestIds::text[], @IpAddresses::varchar[], @UserAgents::text[], @IdempotencyKeys::text[],
                    @ExecutionPlanes::smallint[], @OrganizationIds::text[], @SecurityClassifications::smallint[],
                    @ImpersonatorTypes::smallint[], @ImpersonatorIds::text[], @ImpersonatorNames::text[],
                    @ImpersonationJustifications::text[], @ImpersonationTickets::text[], @ImpersonationSessionIds::text[],
                    @MetadataJsons::jsonb[], @ChangesJsons::jsonb[],
                    @IntegrityHashes::text[], @PreviousHashes::text[], @KeyIds::text[]
                ) AS u(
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
                );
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
            )
            SELECT
                u.id, u.occurred_at, u.tenant_id, u.source,
                u.actor_type, u.actor_id, u.actor_name,
                u.action_code,
                u.resource_type, u.resource_id, u.aggregate_type, u.aggregate_id,
                u.outcome, u.error_code,
                u.correlation_id, u.causation_id, u.request_id, u.ip_address, u.user_agent, u.idempotency_key,
                u.changes,
                u.integrity_hash, u.previous_hash
            FROM UNNEST(
                @Ids::uuid[], @OccurredAts::timestamptz[], @TenantIds::text[], @Sources::text[],
                @ActorTypes::smallint[], @ActorIds::text[], @ActorNames::text[],
                @ActionCodes::text[],
                @ResourceTypes::text[], @ResourceIds::text[], @AggregateTypes::text[], @AggregateIds::text[],
                @Outcomes::smallint[], @ErrorCodes::text[],
                @CorrelationIds::text[], @CausationIds::text[], @RequestIds::text[], @IpAddresses::varchar[], @UserAgents::text[], @IdempotencyKeys::text[],
                @ChangesJsons::jsonb[],
                @IntegrityHashes::text[], @PreviousHashes::text[]
            ) AS u(
                id, occurred_at, tenant_id, source,
                actor_type, actor_id, actor_name,
                action_code,
                resource_type, resource_id, aggregate_type, aggregate_id,
                outcome, error_code,
                correlation_id, causation_id, request_id, ip_address, user_agent, idempotency_key,
                changes,
                integrity_hash, previous_hash
            );
            """;
    }

    internal static string? StripNullBytes(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOf('\0') < 0)
        {
            return value;
        }

        return value.Replace("\0", string.Empty, StringComparison.Ordinal);
    }

    private static string StripNullBytesRequired(string value)
    {
        return value.IndexOf('\0') < 0
            ? value
            : value.Replace("\0", string.Empty, StringComparison.Ordinal);
    }

    internal static string? SerializeChanges(IReadOnlyList<AuditChange>? changes)
    {
        if (changes is null || changes.Count == 0)
        {
            return null;
        }

        var dtos = new List<AuditChangeDto>(changes.Count);
        foreach (var c in changes)
        {
            dtos.Add(new AuditChangeDto(c.Field, c.OldValue, c.NewValue, c.IsRedacted));
        }

        return JsonSerializer.Serialize(dtos, AuditJsonContext.Default.ListAuditChangeDto);
    }

    internal static string? SerializeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        var dict = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var kvp in metadata)
        {
            dict[kvp.Key] = kvp.Value;
        }

        return JsonSerializer.Serialize(dict, AuditJsonContext.Default.DictionaryStringString);
    }

    private static void ValidateHomogeneousBatch(IReadOnlyList<AuditRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records[0], nameof(records));
        var tenantId = records[0].Context.TenantId;
        if (!tenantId.IsValid)
        {
            throw new ArgumentException("TenantId cannot be default or whitespace.", nameof(records));
        }

        for (int i = 1; i < records.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(records[i], nameof(records));
            if (!records[i].Context.TenantId.IsValid)
            {
                throw new ArgumentException("TenantId cannot be default or whitespace.", nameof(records));
            }

            if (records[i].Context.TenantId != tenantId)
            {
                throw new InvalidOperationException(
                    "All records in a batch must belong to the same tenant. " +
                    "Split cross-tenant records into separate batch operations.");
            }
        }
    }

    private async Task SetRlsContextAsync(
        IDbConnection connection,
        IDbTransaction transaction,
        string tenantId,
        AuditExecutionPlane executionPlane,
        string? organizationId,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        if (!_options.IncludeExtendedSecurityColumns)
        {
            cmd.CommandText = "SELECT set_config('audit.tenant_id', @TenantId, true);";
            AddGenericParameter(cmd, "TenantId", tenantId);
        }
        else
        {
            cmd.CommandText = """
                SELECT
                    set_config('audit.tenant_id', @TenantId, true),
                    set_config('audit.execution_plane', @ExecutionPlane, true),
                    set_config('audit.organization_id', @OrganizationId, true);
                """;
            AddGenericParameter(cmd, "TenantId", tenantId);
            AddGenericParameter(cmd, "ExecutionPlane", executionPlane.ToWireCode());
            AddGenericParameter(cmd, "OrganizationId", organizationId ?? string.Empty);
        }

        if (cmd is DbCommand dbCmd)
        {
            await dbCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            cmd.ExecuteNonQuery();
        }
    }

    private static async Task OpenConnectionAsync(IDbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is DbConnection dbConn)
        {
            if (dbConn.State != ConnectionState.Open)
            {
                await dbConn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else if (connection.State != ConnectionState.Open)
        {
            connection.Open();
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

    internal static void AddNpgsqlParameters(
        NpgsqlCommand command,
        bool includeExtended,
        Guid[] ids,
        DateTimeOffset[] occurredAts,
        string[] tenantIds,
        string[] sources,
        short[] actorTypes,
        string[] actorIds,
        string?[] actorNames,
        string[] actionCodes,
        string[] resourceTypes,
        string[] resourceIds,
        string?[] aggregateTypes,
        string?[] aggregateIds,
        short[] outcomes,
        string?[] errorCodes,
        string?[] correlationIds,
        string?[] causationIds,
        string?[] requestIds,
        string?[] ipAddresses,
        string?[] userAgents,
        string?[] idempotencyKeys,
        string?[] changesJsons,
        string?[] integrityHashes,
        string?[] previousHashes,
        short[]? executionPlanes,
        string?[]? organizationIds,
        short[]? securityClassifications,
        short?[]? impersonatorTypes,
        string?[]? impersonatorIds,
        string?[]? impersonatorNames,
        string?[]? impersonationJustifications,
        string?[]? impersonationTickets,
        string?[]? impersonationSessionIds,
        string?[]? metadataJsons,
        string?[]? keyIds)
    {
        command.Parameters.Add(new NpgsqlParameter("Ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids });
        command.Parameters.Add(new NpgsqlParameter("OccurredAts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = occurredAts });
        command.Parameters.Add(new NpgsqlParameter("TenantIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = tenantIds });
        command.Parameters.Add(new NpgsqlParameter("Sources", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = sources });
        command.Parameters.Add(new NpgsqlParameter("ActorTypes", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = actorTypes });
        command.Parameters.Add(new NpgsqlParameter("ActorIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = actorIds });
        command.Parameters.Add(new NpgsqlParameter("ActorNames", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = actorNames });
        command.Parameters.Add(new NpgsqlParameter("ActionCodes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = actionCodes });
        command.Parameters.Add(new NpgsqlParameter("ResourceTypes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = resourceTypes });
        command.Parameters.Add(new NpgsqlParameter("ResourceIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = resourceIds });
        command.Parameters.Add(new NpgsqlParameter("AggregateTypes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = aggregateTypes });
        command.Parameters.Add(new NpgsqlParameter("AggregateIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = aggregateIds });
        command.Parameters.Add(new NpgsqlParameter("Outcomes", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = outcomes });
        command.Parameters.Add(new NpgsqlParameter("ErrorCodes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = errorCodes });
        command.Parameters.Add(new NpgsqlParameter("CorrelationIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = correlationIds });
        command.Parameters.Add(new NpgsqlParameter("CausationIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = causationIds });
        command.Parameters.Add(new NpgsqlParameter("RequestIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = requestIds });
        command.Parameters.Add(new NpgsqlParameter("IpAddresses", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = ipAddresses });
        command.Parameters.Add(new NpgsqlParameter("UserAgents", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = userAgents });
        command.Parameters.Add(new NpgsqlParameter("IdempotencyKeys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = idempotencyKeys });
        command.Parameters.Add(new NpgsqlParameter("ChangesJsons", NpgsqlDbType.Array | NpgsqlDbType.Jsonb) { Value = changesJsons });
        command.Parameters.Add(new NpgsqlParameter("IntegrityHashes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = integrityHashes });
        command.Parameters.Add(new NpgsqlParameter("PreviousHashes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = previousHashes });

        if (!includeExtended)
        {
            return;
        }

        command.Parameters.Add(new NpgsqlParameter("ExecutionPlanes", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = executionPlanes! });
        command.Parameters.Add(new NpgsqlParameter("OrganizationIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = organizationIds! });
        command.Parameters.Add(new NpgsqlParameter("SecurityClassifications", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = securityClassifications! });
        command.Parameters.Add(new NpgsqlParameter("ImpersonatorTypes", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = impersonatorTypes! });
        command.Parameters.Add(new NpgsqlParameter("ImpersonatorIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = impersonatorIds! });
        command.Parameters.Add(new NpgsqlParameter("ImpersonatorNames", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = impersonatorNames! });
        command.Parameters.Add(new NpgsqlParameter("ImpersonationJustifications", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = impersonationJustifications! });
        command.Parameters.Add(new NpgsqlParameter("ImpersonationTickets", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = impersonationTickets! });
        command.Parameters.Add(new NpgsqlParameter("ImpersonationSessionIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = impersonationSessionIds! });
        command.Parameters.Add(new NpgsqlParameter("MetadataJsons", NpgsqlDbType.Array | NpgsqlDbType.Jsonb) { Value = metadataJsons! });
        command.Parameters.Add(new NpgsqlParameter("KeyIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = keyIds! });
    }

    private static void AddGenericParameters(
        IDbCommand command,
        bool includeExtended,
        Guid[] ids,
        DateTimeOffset[] occurredAts,
        string[] tenantIds,
        string[] sources,
        short[] actorTypes,
        string[] actorIds,
        string?[] actorNames,
        string[] actionCodes,
        string[] resourceTypes,
        string[] resourceIds,
        string?[] aggregateTypes,
        string?[] aggregateIds,
        short[] outcomes,
        string?[] errorCodes,
        string?[] correlationIds,
        string?[] causationIds,
        string?[] requestIds,
        string?[] ipAddresses,
        string?[] userAgents,
        string?[] idempotencyKeys,
        string?[] changesJsons,
        string?[] integrityHashes,
        string?[] previousHashes,
        short[]? executionPlanes,
        string?[]? organizationIds,
        short[]? securityClassifications,
        short?[]? impersonatorTypes,
        string?[]? impersonatorIds,
        string?[]? impersonatorNames,
        string?[]? impersonationJustifications,
        string?[]? impersonationTickets,
        string?[]? impersonationSessionIds,
        string?[]? metadataJsons,
        string?[]? keyIds)
    {
        AddGenericParameter(command, "Ids", ids);
        AddGenericParameter(command, "OccurredAts", occurredAts);
        AddGenericParameter(command, "TenantIds", tenantIds);
        AddGenericParameter(command, "Sources", sources);
        AddGenericParameter(command, "ActorTypes", actorTypes);
        AddGenericParameter(command, "ActorIds", actorIds);
        AddGenericParameter(command, "ActorNames", actorNames);
        AddGenericParameter(command, "ActionCodes", actionCodes);
        AddGenericParameter(command, "ResourceTypes", resourceTypes);
        AddGenericParameter(command, "ResourceIds", resourceIds);
        AddGenericParameter(command, "AggregateTypes", aggregateTypes);
        AddGenericParameter(command, "AggregateIds", aggregateIds);
        AddGenericParameter(command, "Outcomes", outcomes);
        AddGenericParameter(command, "ErrorCodes", errorCodes);
        AddGenericParameter(command, "CorrelationIds", correlationIds);
        AddGenericParameter(command, "CausationIds", causationIds);
        AddGenericParameter(command, "RequestIds", requestIds);
        AddGenericParameter(command, "IpAddresses", ipAddresses);
        AddGenericParameter(command, "UserAgents", userAgents);
        AddGenericParameter(command, "IdempotencyKeys", idempotencyKeys);
        AddGenericParameter(command, "ChangesJsons", changesJsons);
        AddGenericParameter(command, "IntegrityHashes", integrityHashes);
        AddGenericParameter(command, "PreviousHashes", previousHashes);

        if (!includeExtended)
        {
            return;
        }

        AddGenericParameter(command, "ExecutionPlanes", executionPlanes!);
        AddGenericParameter(command, "OrganizationIds", organizationIds!);
        AddGenericParameter(command, "SecurityClassifications", securityClassifications!);
        AddGenericParameter(command, "ImpersonatorTypes", impersonatorTypes!);
        AddGenericParameter(command, "ImpersonatorIds", impersonatorIds!);
        AddGenericParameter(command, "ImpersonatorNames", impersonatorNames!);
        AddGenericParameter(command, "ImpersonationJustifications", impersonationJustifications!);
        AddGenericParameter(command, "ImpersonationTickets", impersonationTickets!);
        AddGenericParameter(command, "ImpersonationSessionIds", impersonationSessionIds!);
        AddGenericParameter(command, "MetadataJsons", metadataJsons!);
        AddGenericParameter(command, "KeyIds", keyIds!);
    }

    private static void AddGenericParameter(IDbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}

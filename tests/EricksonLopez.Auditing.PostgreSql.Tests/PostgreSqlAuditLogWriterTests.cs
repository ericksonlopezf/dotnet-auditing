// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace EricksonLopez.Auditing.PostgreSql.Tests;

public sealed class PostgreSqlAuditLogWriterTests
{
    [Fact]
    public void Constructor_NullOptions_ThrowsArgumentNullException()
    {
        Action act = () => _ = new PostgreSqlAuditLogWriter(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("options");
    }

    [Fact]
    public async Task WriteBatchAsync_NullArguments_ThrowArgumentNullException()
    {
        var conn = new FakeDbConnection();
        var writer = new PostgreSqlAuditLogWriter(new PostgreSqlAuditAuditOptionsWrapper().Options);

        await ((Func<Task>)(async () => await writer.WriteBatchAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await writer.WriteBatchAsync(null!, conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await writer.WriteBatchAsync(Array.Empty<AuditRecord>(), null!))).Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task WriteBatchAsync_EmptyBatch_ReturnsWithoutOpeningConnectionOrExecuting()
    {
        var factoryCalls = 0;
        var conn = new FakeDbConnection();
        var writer = new PostgreSqlAuditLogWriter(new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () =>
            {
                factoryCalls++;
                return conn;
            }
        });

        await writer.WriteBatchAsync(Array.Empty<AuditRecord>());
        await writer.WriteBatchAsync(Array.Empty<AuditRecord>(), conn);

        factoryCalls.Should().Be(0);
        conn.ExecutedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task WriteBatchAsync_InvalidOrHeterogeneousRecords_ThrowExpectedExceptions()
    {
        var conn = new FakeDbConnection();
        var writer = new PostgreSqlAuditLogWriter(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => conn });

        var invalidContext = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var badTenantRecord = AuditRecordBuilder.BuildDefault("t1") with { Context = invalidContext };
        var validT1 = AuditRecordBuilder.BuildDefault("t1");
        var validT2 = AuditRecordBuilder.BuildDefault("t2");

        await ((Func<Task>)(async () => await writer.WriteBatchAsync(new AuditRecord[] { null! }))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await writer.WriteBatchAsync(new AuditRecord[] { validT1, null! }))).Should().ThrowAsync<ArgumentNullException>();

        var exFirst = await ((Func<Task>)(async () => await writer.WriteBatchAsync(new[] { badTenantRecord }))).Should().ThrowAsync<ArgumentException>();
        exFirst.Which.Message.Should().Contain("TenantId cannot be default or whitespace.");

        var exSecond = await ((Func<Task>)(async () => await writer.WriteBatchAsync(new[] { validT1, badTenantRecord }))).Should().ThrowAsync<ArgumentException>();
        exSecond.Which.Message.Should().Contain("TenantId cannot be default or whitespace.");

        var exMixed = await ((Func<Task>)(async () => await writer.WriteBatchAsync(new[] { validT1, validT2 }))).Should().ThrowAsync<InvalidOperationException>();
        exMixed.Which.Message.Should().Contain("same tenant").And.Contain("Split cross-tenant records into separate batch operations.");

        await ((Func<Task>)(async () => await writer.WriteBatchAsync(new AuditRecord[] { null! }, conn))).Should().ThrowAsync<ArgumentNullException>();
        var exDirectBad = await ((Func<Task>)(async () => await writer.WriteBatchAsync(new[] { badTenantRecord }, conn))).Should().ThrowAsync<ArgumentException>();
        exDirectBad.Which.Message.Should().Contain("TenantId cannot be default or whitespace.");
        var exDirectMixed = await ((Func<Task>)(async () => await writer.WriteBatchAsync(new[] { validT1, validT2 }, conn))).Should().ThrowAsync<InvalidOperationException>();
        exDirectMixed.Which.Message.Should().Contain("same tenant").And.Contain("Split cross-tenant records into separate batch operations.");
        conn.ExecutedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task WriteBatchAsync_ExtendedSecurityColumnsTrue_ExecutesUnnestWithAllTypedArraysAndRls()
    {
        var conn = new FakeDbConnection { EnforceAsyncTransaction = true };
        var fakeTime = new FixedTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var writer = new PostgreSqlAuditLogWriter(
            new PostgreSqlAuditStoreOptions
            {
                ConnectionFactory = () => conn,
                Schema = "sec_schema",
                Table = "sec_records",
                IncludeExtendedSecurityColumns = true
            },
            fakeTime);

        var occurred1 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(-4));
        var occurred2 = new DateTimeOffset(2026, 12, 1, 10, 1, 0, TimeSpan.Zero);

        var r1 = (AuditRecordBuilder.Create()
            .WithOccurredAt(occurred1)
            .WithTenant("t-\0unnest")
            .WithSource("\0SrcOne")
            .WithActor(AuditActorType.User, "u\0-1", "User\0One")
            .WithAction(AuditAction.Update)
            .WithResource("Order\0", "ord\0-1", "Agg\0", "agg\0-1")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("ERR\0")
            .WithCorrelationId("corr\0")
            .WithCausationId("caus\0")
            .WithRequestId("req\0")
            .WithIpAddress("10.0.0.1")
            .WithUserAgent("UA\0")
            .WithIdempotencyKey("idem\0")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org\0-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("imp\0-1", "Support\0", "TKT\0", "SESS\0", AuditActorType.Service, "Imp\0Name"))
            .WithMetadata("env", "prod")
            .AddChange("Field", "Old\0", "New\0")
            .Build()) with
        {
            KeyId = "k\0-1",
            IntegrityHash = "hash\0-1",
            PreviousHash = "prev\0-0"
        };

        var r2 = AuditRecordBuilder.Create()
            .WithOccurredAt(occurred2)
            .WithTenant("t-\0unnest")
            .WithSource("SrcTwo")
            .WithActor(AuditActorType.SystemProcess, "sys", null)
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "d-2")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId(null)
            .Build();

        using var activitySource = new ActivitySource("EricksonLopez.Auditing.PostgreSql.Tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = activitySource.StartActivity("unnest-batch");

        await writer.WriteBatchAsync(new[] { r1, r2 });

        conn.CreatedTransactions.Should().ContainSingle(t => t.Committed);
        conn.ExecutedCommands.Should().HaveCount(2);

        var rlsCmd = conn.ExecutedCommands[0];
        rlsCmd.CommandText.Should().Contain("set_config('audit.tenant_id'");
        rlsCmd.CommandText.Should().Contain("set_config('audit.execution_plane'");
        rlsCmd.CommandText.Should().Contain("set_config('audit.organization_id'");
        rlsCmd.Parameters["TenantId"].Value.Should().Be("t-\0unnest");
        rlsCmd.Parameters["ExecutionPlane"].Value.Should().Be(AuditExecutionPlane.Control.ToWireCode());
        rlsCmd.Parameters["OrganizationId"].Value.Should().Be("org\0-1");

        var insertCmd = conn.ExecutedCommands[1];
        insertCmd.CommandText.Should().Contain("INSERT INTO sec_schema.sec_records");
        insertCmd.CommandText.Should().Contain("FROM UNNEST(");
        insertCmd.CommandText.Should().Contain("@MetadataJsons::jsonb[], @ChangesJsons::jsonb[]");

        ((Guid[])insertCmd.Parameters["Ids"].Value!).Should().Equal(r1.Id, r2.Id);
        ((DateTimeOffset[])insertCmd.Parameters["OccurredAts"].Value!).Should().Equal(occurred1.ToUniversalTime(), occurred2.ToUniversalTime());
        ((string[])insertCmd.Parameters["TenantIds"].Value!).Should().Equal("t-unnest", "t-unnest");
        ((string[])insertCmd.Parameters["Sources"].Value!).Should().Equal("SrcOne", "SrcTwo");
        ReferenceEquals(((string[])insertCmd.Parameters["Sources"].Value!)[1], r2.Context.Source).Should().BeTrue();
        ((short[])insertCmd.Parameters["ActorTypes"].Value!).Should().Equal((short)AuditActorType.User, (short)AuditActorType.SystemProcess);
        ((string[])insertCmd.Parameters["ActorIds"].Value!).Should().Equal("u-1", "sys");
        ((string?[])insertCmd.Parameters["ActorNames"].Value!).Should().Equal("UserOne", null);
        ((string[])insertCmd.Parameters["ActionCodes"].Value!).Should().Equal(AuditAction.Update.Code, AuditAction.Read.Code);
        ((string[])insertCmd.Parameters["ResourceTypes"].Value!).Should().Equal("Order", "Doc");
        ((string[])insertCmd.Parameters["ResourceIds"].Value!).Should().Equal("ord-1", "d-2");
        ((string?[])insertCmd.Parameters["AggregateTypes"].Value!).Should().Equal("Agg", null);
        ((string?[])insertCmd.Parameters["AggregateIds"].Value!).Should().Equal("agg-1", null);
        ((short[])insertCmd.Parameters["Outcomes"].Value!).Should().Equal((short)AuditOutcome.Failure, (short)AuditOutcome.Success);
        ((string?[])insertCmd.Parameters["ErrorCodes"].Value!).Should().Equal("ERR", null);
        ((string?[])insertCmd.Parameters["CorrelationIds"].Value!).Should().Equal("corr", r2.Context.CorrelationId);
        ((string?[])insertCmd.Parameters["CausationIds"].Value!).Should().Equal("caus", null);
        ((string?[])insertCmd.Parameters["RequestIds"].Value!).Should().Equal("req", null);
        ((string?[])insertCmd.Parameters["IpAddresses"].Value!).Should().Equal("10.0.0.1", null);
        ((string?[])insertCmd.Parameters["UserAgents"].Value!).Should().Equal("UA", null);
        ((string?[])insertCmd.Parameters["IdempotencyKeys"].Value!).Should().Equal("idem", null);
        ((string?[])insertCmd.Parameters["IntegrityHashes"].Value!).Should().Equal("hash-1", null);
        ((string?[])insertCmd.Parameters["PreviousHashes"].Value!).Should().Equal("prev-0", null);
        ((short[])insertCmd.Parameters["ExecutionPlanes"].Value!).Should().Equal((short)AuditExecutionPlane.Control, (short)AuditExecutionPlane.Control);
        ((string?[])insertCmd.Parameters["OrganizationIds"].Value!).Should().Equal("org-1", null);
        ((short[])insertCmd.Parameters["SecurityClassifications"].Value!).Should().Equal((short)AuditSecurityClassification.PrivilegedControl, (short)AuditSecurityClassification.Standard);
        ((short?[])insertCmd.Parameters["ImpersonatorTypes"].Value!).Should().Equal((short)AuditActorType.Service, null);
        ((string?[])insertCmd.Parameters["ImpersonatorIds"].Value!).Should().Equal("imp-1", null);
        ((string?[])insertCmd.Parameters["ImpersonatorNames"].Value!).Should().Equal("ImpName", null);
        ((string?[])insertCmd.Parameters["ImpersonationJustifications"].Value!).Should().Equal("Support", null);
        ((string?[])insertCmd.Parameters["ImpersonationTickets"].Value!).Should().Equal("TKT", null);
        ((string?[])insertCmd.Parameters["ImpersonationSessionIds"].Value!).Should().Equal("SESS", null);
        ((string?[])insertCmd.Parameters["KeyIds"].Value!).Should().Equal("k-1", null);
        ((string?[])insertCmd.Parameters["ChangesJsons"].Value!)[0].Should().Contain("Old").And.NotContain("\0");
        ((string?[])insertCmd.Parameters["ChangesJsons"].Value!)[1].Should().BeNull();
        ((string?[])insertCmd.Parameters["MetadataJsons"].Value!)[0].Should().Contain("\"env\":\"prod\"");
        ((string?[])insertCmd.Parameters["MetadataJsons"].Value!)[1].Should().BeNull();

        activity?.GetTagItem("db.audit.batch_size").Should().Be(2);
        ((double)activity!.GetTagItem("db.audit.batch_duration_ms")!).Should().Be(1000.0);
    }

    [Fact]
    public async Task WriteBatchAsync_ExtendedSecurityColumnsFalse_OmitsExtendedColumnsAndUsesTenantOnlyRls()
    {
        var conn = new FakeDbConnection();
        var writer = new PostgreSqlAuditLogWriter(new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = false
        });

        var r1 = AuditRecordBuilder.BuildDefault("t-base");
        await writer.WriteBatchAsync(new[] { r1 });

        conn.ExecutedCommands.Should().HaveCount(2);
        conn.ExecutedCommands[0].CommandText.Should().Be("SELECT set_config('audit.tenant_id', @TenantId, true);");
        conn.ExecutedCommands[0].Parameters["TenantId"].Value.Should().Be("t-base");
        var insertCmd = conn.ExecutedCommands[1];
        insertCmd.CommandText.Should().Contain("FROM UNNEST(");
        insertCmd.CommandText.Should().NotContain("execution_plane");
        insertCmd.Parameters.Contains("ExecutionPlanes").Should().BeFalse();
        insertCmd.Parameters.Contains("MetadataJsons").Should().BeFalse();
        insertCmd.Parameters.Contains("KeyIds").Should().BeFalse();
    }

    [Fact]
    public async Task WriteBatchAsync_NonDbConnectionAndCancelledToken_BehaveCorrectly()
    {
        var inner = new FakeDbConnection();
        var nonDb = new NonDbConnectionStub(inner, ConnectionState.Closed);
        var writer = new PostgreSqlAuditLogWriter(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => nonDb });

        var r1 = AuditRecordBuilder.BuildDefault("t-nondb");
        await writer.WriteBatchAsync(new[] { r1 });

        nonDb.OpenCount.Should().Be(1);
        inner.ExecutedCommands.Should().HaveCount(2);
        inner.ExecutedCommands[0].Parameters["OrganizationId"].Value.Should().Be(string.Empty);

        var freshConn = new FakeDbConnection();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await ((Func<Task>)(async () => await writer.WriteBatchAsync(new[] { r1 }, freshConn, null, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
        freshConn.ExecutedCommands.Should().BeEmpty();

        await using var closedNpgsql = new NpgsqlConnection("Host=127.0.0.1;Port=1;Database=audit;Username=u;Password=p");
        await ((Func<Task>)(async () => await writer.WriteBatchAsync(new[] { r1 }, closedNpgsql)))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void StripNullBytes_LeadingNullAndEmpty_BehaveCorrectly()
    {
        PostgreSqlAuditLogWriter.StripNullBytes("\0leading\0").Should().Be("leading");
        PostgreSqlAuditLogWriter.StripNullBytes(string.Empty).Should().BeEmpty();
        PostgreSqlAuditLogWriter.StripNullBytes(null).Should().BeNull();
    }

    [Fact]
    public void AddNpgsqlParameters_TypedArrays_SetsExpectedNpgsqlDbTypes()
    {
        var ids = new[] { Guid.NewGuid() };
        var occurredAts = new[] { DateTimeOffset.UtcNow };
        var tenantIds = new[] { "t1" };
        var sources = new[] { "src" };
        var actorTypes = new short[] { 1 };
        var actorIds = new[] { "a1" };
        var actorNames = new string?[] { "A" };
        var actionCodes = new[] { "Create" };
        var resourceTypes = new[] { "Doc" };
        var resourceIds = new[] { "1" };
        var aggregateTypes = new string?[] { "Agg" };
        var aggregateIds = new string?[] { "agg1" };
        var outcomes = new short[] { 0 };
        var errorCodes = new string?[] { "E1" };
        var correlationIds = new string?[] { "c1" };
        var causationIds = new string?[] { "c2" };
        var requestIds = new string?[] { "r1" };
        var ipAddresses = new string?[] { "127.0.0.1" };
        var userAgents = new string?[] { "UA" };
        var idempotencyKeys = new string?[] { "idem" };
        var changesJsons = new string?[] { "[]" };
        var integrityHashes = new string?[] { "h1" };
        var previousHashes = new string?[] { "h0" };
        var executionPlanes = new short[] { 1 };
        var organizationIds = new string?[] { "org" };
        var securityClassifications = new short[] { 2 };
        var impersonatorTypes = new short?[] { 1 };
        var impersonatorIds = new string?[] { "imp" };
        var impersonatorNames = new string?[] { "Imp" };
        var impersonationJustifications = new string?[] { "Just" };
        var impersonationTickets = new string?[] { "Tkt" };
        var impersonationSessionIds = new string?[] { "Sess" };
        var metadataJsons = new string?[] { "{}" };
        var keyIds = new string?[] { "k1" };

        using var cmd = new NpgsqlCommand();
        PostgreSqlAuditLogWriter.AddNpgsqlParameters(
            cmd,
            includeExtended: true,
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

        cmd.Parameters.Count.Should().Be(34);
        AssertNpgsqlParam(cmd, "Ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        AssertNpgsqlParam(cmd, "OccurredAts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, occurredAts);
        AssertNpgsqlParam(cmd, "TenantIds", NpgsqlDbType.Array | NpgsqlDbType.Text, tenantIds);
        AssertNpgsqlParam(cmd, "Sources", NpgsqlDbType.Array | NpgsqlDbType.Text, sources);
        AssertNpgsqlParam(cmd, "ActorTypes", NpgsqlDbType.Array | NpgsqlDbType.Smallint, actorTypes);
        AssertNpgsqlParam(cmd, "ActorIds", NpgsqlDbType.Array | NpgsqlDbType.Text, actorIds);
        AssertNpgsqlParam(cmd, "ActorNames", NpgsqlDbType.Array | NpgsqlDbType.Text, actorNames);
        AssertNpgsqlParam(cmd, "ActionCodes", NpgsqlDbType.Array | NpgsqlDbType.Text, actionCodes);
        AssertNpgsqlParam(cmd, "ResourceTypes", NpgsqlDbType.Array | NpgsqlDbType.Text, resourceTypes);
        AssertNpgsqlParam(cmd, "ResourceIds", NpgsqlDbType.Array | NpgsqlDbType.Text, resourceIds);
        AssertNpgsqlParam(cmd, "AggregateTypes", NpgsqlDbType.Array | NpgsqlDbType.Text, aggregateTypes);
        AssertNpgsqlParam(cmd, "AggregateIds", NpgsqlDbType.Array | NpgsqlDbType.Text, aggregateIds);
        AssertNpgsqlParam(cmd, "Outcomes", NpgsqlDbType.Array | NpgsqlDbType.Smallint, outcomes);
        AssertNpgsqlParam(cmd, "ErrorCodes", NpgsqlDbType.Array | NpgsqlDbType.Text, errorCodes);
        AssertNpgsqlParam(cmd, "CorrelationIds", NpgsqlDbType.Array | NpgsqlDbType.Text, correlationIds);
        AssertNpgsqlParam(cmd, "CausationIds", NpgsqlDbType.Array | NpgsqlDbType.Text, causationIds);
        AssertNpgsqlParam(cmd, "RequestIds", NpgsqlDbType.Array | NpgsqlDbType.Text, requestIds);
        AssertNpgsqlParam(cmd, "IpAddresses", NpgsqlDbType.Array | NpgsqlDbType.Varchar, ipAddresses);
        AssertNpgsqlParam(cmd, "UserAgents", NpgsqlDbType.Array | NpgsqlDbType.Text, userAgents);
        AssertNpgsqlParam(cmd, "IdempotencyKeys", NpgsqlDbType.Array | NpgsqlDbType.Text, idempotencyKeys);
        AssertNpgsqlParam(cmd, "ChangesJsons", NpgsqlDbType.Array | NpgsqlDbType.Jsonb, changesJsons);
        AssertNpgsqlParam(cmd, "IntegrityHashes", NpgsqlDbType.Array | NpgsqlDbType.Text, integrityHashes);
        AssertNpgsqlParam(cmd, "PreviousHashes", NpgsqlDbType.Array | NpgsqlDbType.Text, previousHashes);
        AssertNpgsqlParam(cmd, "ExecutionPlanes", NpgsqlDbType.Array | NpgsqlDbType.Smallint, executionPlanes);
        AssertNpgsqlParam(cmd, "OrganizationIds", NpgsqlDbType.Array | NpgsqlDbType.Text, organizationIds);
        AssertNpgsqlParam(cmd, "SecurityClassifications", NpgsqlDbType.Array | NpgsqlDbType.Smallint, securityClassifications);
        AssertNpgsqlParam(cmd, "ImpersonatorTypes", NpgsqlDbType.Array | NpgsqlDbType.Smallint, impersonatorTypes);
        AssertNpgsqlParam(cmd, "ImpersonatorIds", NpgsqlDbType.Array | NpgsqlDbType.Text, impersonatorIds);
        AssertNpgsqlParam(cmd, "ImpersonatorNames", NpgsqlDbType.Array | NpgsqlDbType.Text, impersonatorNames);
        AssertNpgsqlParam(cmd, "ImpersonationJustifications", NpgsqlDbType.Array | NpgsqlDbType.Text, impersonationJustifications);
        AssertNpgsqlParam(cmd, "ImpersonationTickets", NpgsqlDbType.Array | NpgsqlDbType.Text, impersonationTickets);
        AssertNpgsqlParam(cmd, "ImpersonationSessionIds", NpgsqlDbType.Array | NpgsqlDbType.Text, impersonationSessionIds);
        AssertNpgsqlParam(cmd, "MetadataJsons", NpgsqlDbType.Array | NpgsqlDbType.Jsonb, metadataJsons);
        AssertNpgsqlParam(cmd, "KeyIds", NpgsqlDbType.Array | NpgsqlDbType.Text, keyIds);

        using var baseCmd = new NpgsqlCommand();
        PostgreSqlAuditLogWriter.AddNpgsqlParameters(
            baseCmd,
            includeExtended: false,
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
            Array.Empty<short>(),
            Array.Empty<string?>(),
            Array.Empty<short>(),
            Array.Empty<short?>(),
            Array.Empty<string?>(),
            Array.Empty<string?>(),
            Array.Empty<string?>(),
            Array.Empty<string?>(),
            Array.Empty<string?>(),
            Array.Empty<string?>(),
            Array.Empty<string?>());

        baseCmd.Parameters.Count.Should().Be(23);
    }

    private static void AssertNpgsqlParam(NpgsqlCommand cmd, string name, NpgsqlDbType expectedType, object expectedValue)
    {
        cmd.Parameters.Contains(name).Should().BeTrue();
        var param = cmd.Parameters[name];
        param.NpgsqlDbType.Should().Be(expectedType);
        param.Value.Should().BeSameAs(expectedValue);
    }

    [Fact]
    public void UsePostgreSql_RegistersPostgreSqlAuditLogWriterInDi()
    {
        var services = new ServiceCollection();
        services.AddAuditing().UsePostgreSql(o => o.ConnectionFactory = () => new FakeDbConnection());

        using var sp = services.BuildServiceProvider();
        sp.GetService<PostgreSqlAuditLogWriter>().Should().NotBeNull();
    }

    private sealed class PostgreSqlAuditAuditOptionsWrapper
    {
        public PostgreSqlAuditStoreOptions Options { get; } = new()
        {
            ConnectionFactory = () => new FakeDbConnection()
        };
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private long _tick = 1_000_000;
        public override DateTimeOffset GetUtcNow() => now;
        public override long GetTimestamp()
        {
            _tick += TimestampFrequency;
            return _tick;
        }
    }

    private sealed class NonDbConnectionStub(FakeDbConnection inner, ConnectionState initialState) : IDbConnection
    {
        private ConnectionState _state = initialState;
        public int OpenCount { get; private set; }
        [AllowNull]
        public string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value ?? string.Empty; }
        public int ConnectionTimeout => inner.ConnectionTimeout;
        public string Database => inner.Database;
        public ConnectionState State => _state;
        public IDbTransaction BeginTransaction() => inner.BeginTransaction();
        public IDbTransaction BeginTransaction(IsolationLevel il) => inner.BeginTransaction(il);
        public void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public void Close() { _state = ConnectionState.Closed; inner.Close(); }
        public IDbCommand CreateCommand() => new NonDbCommandStub(inner.CreateCommand());
        public void Dispose() => inner.Dispose();
        public void Open() { OpenCount++; _state = ConnectionState.Open; inner.Open(); }
    }

    private sealed class NonDbCommandStub(IDbCommand inner) : IDbCommand
    {
        [AllowNull]
        public string CommandText { get => inner.CommandText; set => inner.CommandText = value ?? string.Empty; }
        public int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public IDbConnection? Connection { get => inner.Connection; set => inner.Connection = value; }
        public IDataParameterCollection Parameters => inner.Parameters;
        public IDbTransaction? Transaction { get => inner.Transaction; set => inner.Transaction = value; }
        public UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
        public void Cancel() => inner.Cancel();
        public IDbDataParameter CreateParameter() => inner.CreateParameter();
        public void Dispose() => inner.Dispose();
        public int ExecuteNonQuery() => inner.ExecuteNonQuery();
        public IDataReader ExecuteReader() => inner.ExecuteReader();
        public IDataReader ExecuteReader(CommandBehavior behavior) => inner.ExecuteReader(behavior);
        public object? ExecuteScalar() => inner.ExecuteScalar();
        public void Prepare() => inner.Prepare();
    }
}

// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.PostgreSql.Tests;

/// <summary>
/// Targeted unit tests covering guard clauses, boundary conditions, RLS restoration,
/// non-DbConnection paths, extended security options, and streaming verification edge cases.
/// </summary>
public sealed class PostgreSqlMutationTests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    [Fact]
    public void Extensions_HandlesNullOrNoOpUseStoreImplementationsAndReturnsBuilder()
    {
        var servicesNull = new ServiceCollection();
        servicesNull.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesNull.AddSingleton(_hmac);
        var builderReturningNull = new StubAuditBuilder(servicesNull, returnSelf: false);

        var res1 = builderReturningNull.UsePostgreSql(o => o.ConnectionFactory = () => new FakeDbConnection());
        res1.Should().BeSameAs(builderReturningNull);
        using var sp1 = servicesNull.BuildServiceProvider();
        sp1.GetRequiredService<IAuditStore>().Should().BeOfType<PostgreSqlAuditStore>();
        sp1.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<ITransactionalAuditStore>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<PostgreSqlAuditIntegrityVerifier>();

        var servicesNoReg = new ServiceCollection();
        servicesNoReg.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesNoReg.AddSingleton(_hmac);
        var builderReturningSelf = new StubAuditBuilder(servicesNoReg, returnSelf: true);

        var res2 = builderReturningSelf.UsePostgreSql(o => o.ConnectionFactory = () => new FakeDbConnection());
        res2.Should().BeSameAs(builderReturningSelf);
        using var sp2 = servicesNoReg.BuildServiceProvider();
        sp2.GetRequiredService<IAuditStore>().Should().BeOfType<PostgreSqlAuditStore>();
    }

    [Fact]
    public async Task Store_ValidationGuardsAndBoundaryConditions()
    {
        var conn = new FakeDbConnection();
        var store = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => conn });

        await ((Func<Task>)(async () => await store.AppendAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendAsync(null!, conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendAsync(AuditRecordBuilder.BuildDefault(), null!))).Should().ThrowAsync<ArgumentNullException>();

        var invalidContext = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var defaultTenantRecord = AuditRecordBuilder.BuildDefault() with { Context = invalidContext };
        await ((Func<Task>)(async () => await store.AppendAsync(defaultTenantRecord))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.AppendAsync(defaultTenantRecord, conn))).Should().ThrowAsync<ArgumentException>();

        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!, conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([], null!))).Should().ThrowAsync<ArgumentNullException>();

        // Empty batch returns early without creating a connection or executing commands
        await store.AppendBatchAsync([]);
        await store.AppendBatchAsync([], conn);
        conn.ExecutedCommands.Should().BeEmpty();

        // Batch element null and default tenant validation
        var validRec = AuditRecordBuilder.BuildDefault("tenant-batch");
        await ((Func<Task>)(async () => await store.AppendBatchAsync([validRec, null!]))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([validRec, defaultTenantRecord]))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([validRec, null!], conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([validRec, defaultTenantRecord], conn))).Should().ThrowAsync<ArgumentException>();

        var crossTenant = AuditRecordBuilder.BuildDefault("tenant-other");
        await ((Func<Task>)(async () => await store.AppendBatchAsync([validRec, crossTenant]))).Should().ThrowAsync<InvalidOperationException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([validRec, crossTenant], conn))).Should().ThrowAsync<InvalidOperationException>();

        // Query guards
        await ((Func<Task>)(async () => await store.QueryAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = default }))).Should().ThrowAsync<ArgumentException>();

        // From == To is valid boundary
        var ts = DateTimeOffset.UtcNow;
        var eqRes = await store.QueryAsync(new AuditQuery { TenantId = "tenant-eq", From = ts, To = ts });
        eqRes.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task Store_TransactionalAndSensitivityPipeline_SaveRestoreAndCleanupResilience()
    {
        var conn = new FakeDbConnection();
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        var store = new PostgreSqlAuditStore(
            new PostgreSqlAuditStoreOptions { ConnectionFactory = () => conn },
            pipeline);

        var rec = AuditRecordBuilder.Create()
            .WithTenant("tenant-tx")
            .WithAction(AuditAction.Update)
            .WithResource("User", "u-1")
            .AddChange("Email", "a\0@b.com", "c\0@d.com")
            .Build();

        // 1. Transactional AppendAsync with null transaction opens local tx & commits
        await store.AppendAsync(rec, conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle(t => t.Committed);
        var localInsert = conn.ExecutedCommands.Last(c => c.CommandText.Contains("INSERT INTO audit.records"));
        localInsert.Parameters["Changes"].Value!.ToString().Should().NotContain("\0");

        // 2. Transactional AppendBatchAsync with null transaction
        await store.AppendBatchAsync([rec], conn, transaction: null);
        conn.CreatedTransactions.Count.Should().Be(2);

        // 3. Enlisted tx saves and restores non-empty prior GUCs
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "ExecutionPlane", "OrganizationId"],
            [["outer-tenant", "CONTROL", "outer-org"]]));
        using var outerTx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, outerTx);

        var restoreCmd = conn.ExecutedCommands.Last(c => c.CommandText.Contains("set_config('audit.tenant_id'"));
        restoreCmd.Parameters["TenantId"].Value.Should().Be("outer-tenant");
        restoreCmd.Parameters["ExecutionPlane"].Value.Should().Be("CONTROL");
        restoreCmd.Parameters["OrganizationId"].Value.Should().Be("outer-org");

        // 4. Enlisted batch with null saved row skips restore cleanly
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "ExecutionPlane", "OrganizationId"], []));
        await store.AppendBatchAsync([rec], conn, outerTx);
        conn.ExecutedCommands.Count(c => c.CommandText.Contains("set_config")).Should().Be(1);

        // 5. Primary SQL exception is NOT masked when RestoreRlsContextAsync throws in finally (single + batch)
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "ExecutionPlane", "OrganizationId"],
            [["outer-tenant", "DATA", "org-1"]]));
        conn.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("INSERT INTO audit.records"))
                return new FakeDbException("primary-insert-failure");
            if (cmd.CommandText.Contains("set_config") && cmd.Parameters["TenantId"].Value?.ToString() == "outer-tenant")
                return new FakeDbException("cleanup-restore-failure");
            return null;
        };

        var exSingle = await ((Func<Task>)(async () => await store.AppendAsync(rec, conn, outerTx)))
            .Should().ThrowAsync<FakeDbException>();
        exSingle.Which.Message.Should().Be("primary-insert-failure");

        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "ExecutionPlane", "OrganizationId"],
            [["outer-tenant", "DATA", "org-1"]]));
        var exBatch = await ((Func<Task>)(async () => await store.AppendBatchAsync([rec], conn, outerTx)))
            .Should().ThrowAsync<FakeDbException>();
        exBatch.Which.Message.Should().Be("primary-insert-failure");
        conn.OnCommandExecute = null;
    }

    [Fact]
    public async Task Store_IncludeExtendedSecurityColumnsFalse_OmitsExtendedColumnsAndUsesTenantOnlyRls()
    {
        var conn = new FakeDbConnection();
        var store = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = false
        });

        var rec = AuditRecordBuilder.Create()
            .WithTenant("tenant-legacy")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "d-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-ignored")
            .WithSecurityClassification(AuditSecurityClassification.BreakGlass)
            .Build() with
        { KeyId = "k-1" };

        await store.AppendAsync(rec);
        var setRls = conn.ExecutedCommands.First();
        setRls.CommandText.Should().NotContain("audit.execution_plane");
        var insertCmd = conn.ExecutedCommands.Last();
        insertCmd.CommandText.Should().NotContain("execution_plane");
        insertCmd.Parameters.Contains("KeyId").Should().BeFalse();

        // Enlisted save/restore without extended columns
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(["TenantId"], [["prior-t"]]));
        using var tx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, tx);
        var restoreCmd = conn.ExecutedCommands.Last();
        restoreCmd.CommandText.Should().Be("SELECT set_config('audit.tenant_id', @TenantId, true);");
        restoreCmd.Parameters["TenantId"].Value.Should().Be("prior-t");

        // QueryAsync without extended columns
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, []));
        await store.QueryAsync(new AuditQuery { TenantId = "tenant-legacy" });
        var selectCmd = conn.ExecutedCommands.Last();
        selectCmd.CommandText.Should().NotContain("execution_plane AS \"ExecutionPlane\"");
    }

    [Fact]
    public async Task Store_QueryFilters_DescendingPagination_TotalCount_StripNullAtIndexZero_And_MapEdgeCases()
    {
        var conn = new FakeDbConnection();
        var store = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => conn });

        var rec = (AuditRecordBuilder.Create()
            .WithTenant("\0leading-null-tenant")
            .WithSource("\0src")
            .WithActor(AuditActorType.Service, "\0actor-1", "\0Actor Name")
            .WithAction(AuditAction.Create)
            .WithResource("Order", "\0ord-1", "\0Agg", "\0agg-1")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("\0ERR01")
            .WithCorrelationId("\0corr-1")
            .WithCausationId("\0caus-1")
            .WithRequestId("\0req-1")
            .WithIpAddress("10.0.0.1")
            .WithUserAgent("\0ua")
            .WithMetadata("k", "\0v")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("\0org-1")
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .WithImpersonation(new AuditImpersonation("\0imp-1", "\0Ticket justification", "\0TKT-1", "\0sess-1", AuditActorType.Service, "\0Imp Name"))
            .WithActor(AuditActorType.User, "\0actor-1", "\0Actor Name")
            .AddChange("Field", "\0old", "\0new")
            .Build()) with
        {
            KeyId = "\0key-1",
            Context = new AuditContext(
                TenantId: "\0leading-null-tenant",
                Source: "\0src",
                CorrelationId: "\0corr-1",
                CausationId: "\0caus-1",
                RequestId: "\0req-1",
                IpAddress: "10.0.0.1",
                UserAgent: "\0ua",
                IdempotencyKey: "\0idem-1",
                Metadata: new Dictionary<string, string> { ["k"] = "\0v" })
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "\0org-1"
            }
        };

        await store.AppendAsync(rec);
        var insertCmd = conn.ExecutedCommands.Last(c => c.CommandText.Contains("INSERT INTO audit.records"));
        insertCmd.Parameters["TenantId"].Value.Should().Be("leading-null-tenant");
        insertCmd.Parameters["Source"].Value.Should().Be("src");
        insertCmd.Parameters["ActorId"].Value.Should().Be("actor-1");
        insertCmd.Parameters["ActorName"].Value.Should().Be("Actor Name");
        insertCmd.Parameters["ResourceId"].Value.Should().Be("ord-1");
        insertCmd.Parameters["AggregateType"].Value.Should().Be("Agg");
        insertCmd.Parameters["AggregateId"].Value.Should().Be("agg-1");
        insertCmd.Parameters["ErrorCode"].Value.Should().Be("ERR01");
        insertCmd.Parameters["CorrelationId"].Value.Should().Be("corr-1");
        insertCmd.Parameters["CausationId"].Value.Should().Be("caus-1");
        insertCmd.Parameters["RequestId"].Value.Should().Be("req-1");
        insertCmd.Parameters["UserAgent"].Value.Should().Be("ua");
        insertCmd.Parameters["IdempotencyKey"].Value.Should().Be("idem-1");
        insertCmd.Parameters["OrganizationId"].Value.Should().Be("org-1");
        insertCmd.Parameters["ImpersonatorType"].Value.Should().Be((byte)AuditActorType.Service);
        insertCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-1");
        insertCmd.Parameters["ImpersonatorName"].Value.Should().Be("Imp Name");
        insertCmd.Parameters["ImpersonationJustification"].Value.Should().Be("Ticket justification");
        insertCmd.Parameters["ImpersonationTicket"].Value.Should().Be("TKT-1");
        insertCmd.Parameters["ImpersonationSessionId"].Value.Should().Be("sess-1");
        insertCmd.Parameters["Metadata"].Value!.ToString().Should().Be("{\"k\":\"\\u0000v\"}");
        insertCmd.Parameters["KeyId"].Value.Should().Be("key-1");

        // QueryAsync with ALL filters, Descending sort, ContinuationToken, and IncludeTotalCount = true
        var from = DateTimeOffset.UtcNow.AddHours(-2);
        var to = DateTimeOffset.UtcNow;
        var cursorTs = DateTimeOffset.UtcNow.AddMinutes(-1);
        var cursorId = Guid.NewGuid();
        var returnedRecord = AuditRecordBuilder.BuildDefault("t-query");

        conn.ScalarResults.Enqueue(42L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(returnedRecord));

        var queryResult = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-query",
            From = from,
            To = to,
            ActorId = "a1",
            ActionCode = "UPDATE",
            ResourceType = "Doc",
            ResourceId = "r1",
            Outcome = AuditOutcome.Success,
            CorrelationId = "c1",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-1",
            ImpersonatorId = "imp-1",
            SecurityClassification = AuditSecurityClassification.BreakGlass,
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = AuditCursorToken.Create(cursorTs, cursorId),
            IncludeTotalCount = true,
            PageSize = 5
        });

        queryResult.TotalCount.Should().Be(42L);
        queryResult.HasMore.Should().BeFalse();
        queryResult.NextPageToken.Should().BeNull();
        queryResult.Records.Should().HaveCount(1);

        var countCmd = conn.ExecutedCommands.Single(c => c.CommandText.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));
        countCmd.CommandText.Should().Contain("execution_plane = @ExecutionPlane");
        countCmd.CommandText.Should().Contain("organization_id = @OrganizationId");
        countCmd.CommandText.Should().Contain("impersonator_id = @ImpersonatorId");
        countCmd.CommandText.Should().Contain("security_classification = @SecurityClassification");
        countCmd.CommandText.Should().Contain("occurred_at <= @MaxDate");

        var selectCmd = conn.ExecutedCommands.Last();
        selectCmd.CommandText.Should().Contain("(occurred_at, id) < (@CursorDate, @CursorId)");
        selectCmd.CommandText.Should().Contain("ORDER BY occurred_at DESC, id DESC");
        selectCmd.CommandText.Should().Contain("LIMIT 6");
        selectCmd.Parameters["OrganizationId"].Value.Should().Be("org-1");
        selectCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-1");
        selectCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        selectCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.BreakGlass);

        // MapRow edge cases: empty metadata "{}" -> null, ImpersonatorId only -> null Impersonation, ImpersonatorType null -> User
        var edgeRowPartial = new object?[]
        {
            Guid.NewGuid(), DateTimeOffset.UtcNow.UtcDateTime, "t-map", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-only", null, "   ", null, null, "{}", "[]", null, null
        };
        var edgeRowDefaultImpType = new object?[]
        {
            Guid.NewGuid(), DateTimeOffset.UtcNow.UtcDateTime, "t-map", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-2", null, "valid reason", null, null, null, null, null, null
        };
        var edgeRowServiceImp = new object?[]
        {
            Guid.NewGuid(), DateTimeOffset.UtcNow.UtcDateTime, "t-map", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            (byte)AuditActorType.Service, "imp-svc", null, "service reason", null, null, "null", null, null, null
        };
        var edgeRowJustOnly = new object?[]
        {
            Guid.NewGuid(), DateTimeOffset.UtcNow.UtcDateTime, "t-map", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "   ", null, "just-only", null, null, "   ", null, null, null
        };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [edgeRowPartial, edgeRowDefaultImpType, edgeRowServiceImp, edgeRowJustOnly]));

        var edgeResult = await store.QueryAsync(new AuditQuery { TenantId = "t-map" });
        edgeResult.Records.Should().HaveCount(4);
        edgeResult.Records[0].Context.Metadata.Should().BeNull();
        edgeResult.Records[0].Impersonation.Should().BeNull();
        edgeResult.Records[0].Changes.Should().BeNull();
        edgeResult.Records[1].Impersonation.Should().NotBeNull();
        edgeResult.Records[1].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.User);
        edgeResult.Records[2].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);
        edgeResult.Records[2].Context.Metadata.Should().BeNull();
        edgeResult.Records[3].Impersonation.Should().BeNull();
        edgeResult.Records[3].Context.Metadata.Should().BeNull();
    }

    [Fact]
    public async Task Store_And_Verifier_NonDbConnectionPaths_OpenClosedAndStreamingFallback()
    {
        var innerClosed = new FakeDbConnection();
        var nonDbClosed = new NonDbConnectionWrapper(innerClosed, ConnectionState.Closed);

        var store = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => nonDbClosed });
        var rec = AuditRecordBuilder.BuildDefault("t-nondb");
        var hash = _hmac.ComputeHash(rec, null);
        var signed = rec with { IntegrityHash = hash, PreviousHash = null };

        await store.AppendAsync(signed);
        nonDbClosed.OpenCalls.Should().Be(1);

        var innerOpen = new FakeDbConnection();
        innerOpen.Open();
        var nonDbOpen = new NonDbConnectionWrapper(innerOpen, ConnectionState.Open);
        nonDbOpen.EnqueueReader(_ => FakeDbDataReaderFactory.Create(signed));

        var verifier = new PostgreSqlAuditIntegrityVerifier(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => nonDbOpen }, _hmac);
        var verifyRes = await verifier.VerifyChainAsync("t-nondb", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        verifyRes.IsValid.Should().BeTrue();
        verifyRes.VerifiedCount.Should().Be(1);
        nonDbOpen.OpenCalls.Should().Be(0);
        innerOpen.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("occurred_at < @From"));
    }

    [Fact]
    public async Task Verifier_FullFields_IncludeExtendedFalse_And_EdgeCaseMetadataImpersonationChanges()
    {
        var conn = new FakeDbConnection();
        var fullRecord = (AuditRecordBuilder.Create()
            .WithTenant("t-ver")
            .WithSource("api")
            .WithActor(AuditActorType.User, "usr-1", "User One")
            .WithAction(AuditAction.Update)
            .WithResource("Customer", "c-1", "Account", "a-1")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("E123")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-9")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Support case", "SUP-42", "sess-9", AuditActorType.User, "Admin"))
            .AddChange("Email", "[REDACTED]", "[REDACTED]", isRedacted: true)
            .Build()) with
        {
            Context = new AuditContext(
                "t-ver", "api", "corr", "caus", "req", "192.168.1.50", "Mozilla/5.0", "idem-9",
                new Dictionary<string, string> { ["env"] = "prod" })
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-9"
            }
        };

        var signed = fullRecord with { IntegrityHash = _hmac.ComputeHash(fullRecord, null), PreviousHash = null };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signed));

        var verifier = new PostgreSqlAuditIntegrityVerifier(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => conn }, _hmac);
        var resFull = await verifier.VerifyChainAsync("t-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resFull.IsValid.Should().BeTrue();
        resFull.VerifiedCount.Should().Be(1);

        // IncludeExtendedSecurityColumns = false omits extended projection
        var legacyConn = new FakeDbConnection();
        var legacyBase = AuditRecordBuilder.Create()
            .WithTenant("t-leg")
            .WithAction(AuditAction.Create)
            .WithResource("Item", "i-1")
            .Build();
        var legacySigned = legacyBase with { IntegrityHash = _hmac.ComputeHash(legacyBase, null), PreviousHash = null };
        legacyConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.StandardColumns,
            [[
                legacySigned.Id, legacySigned.OccurredAt.UtcDateTime, "t-leg", legacySigned.Context.Source,
                (byte)legacySigned.Actor.Type, legacySigned.Actor.Id, legacySigned.Actor.DisplayName,
                legacySigned.Action.Code, legacySigned.Resource.Type, legacySigned.Resource.Id, legacySigned.Resource.AggregateType, legacySigned.Resource.AggregateId,
                (byte)legacySigned.Outcome, legacySigned.ErrorCode, legacySigned.Context.CorrelationId, legacySigned.Context.CausationId,
                legacySigned.Context.RequestId, legacySigned.Context.IpAddress, legacySigned.Context.UserAgent,
                null, legacySigned.IntegrityHash, null
            ]]));

        var legacyVerifier = new PostgreSqlAuditIntegrityVerifier(new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => legacyConn,
            IncludeExtendedSecurityColumns = false
        }, _hmac);

        var resLegacy = await legacyVerifier.VerifyChainAsync("t-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resLegacy.IsValid.Should().BeTrue();
        legacyConn.ExecutedCommands.Last().CommandText.Should().NotContain("execution_plane AS \"ExecutionPlane\"");

        // Verifier metadata "{}" and ImpersonatorType null fallback
        var baseImp = AuditRecordBuilder.Create()
            .WithTenant("t-imp")
            .WithActor(AuditActorType.User, "usr-imp", "User Imp")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "d-1")
            .WithImpersonation(new AuditImpersonation("imp-id", "Audit check", ImpersonatorType: AuditActorType.User))
            .Build();
        var signedImp = baseImp with { IntegrityHash = _hmac.ComputeHash(baseImp, null), PreviousHash = null };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [[
                signedImp.Id, signedImp.OccurredAt.UtcDateTime, "t-imp", signedImp.Context.Source,
                (byte)signedImp.Actor.Type, signedImp.Actor.Id, signedImp.Actor.DisplayName,
                signedImp.Action.Code, signedImp.Resource.Type, signedImp.Resource.Id, signedImp.Resource.AggregateType, signedImp.Resource.AggregateId,
                (byte)signedImp.Outcome, signedImp.ErrorCode, signedImp.Context.CorrelationId, signedImp.Context.CausationId,
                signedImp.Context.RequestId, signedImp.Context.IpAddress, signedImp.Context.UserAgent,
                signedImp.Context.IdempotencyKey, signedImp.KeyId, (byte)signedImp.Context.ExecutionPlane, signedImp.Context.OrganizationId, (byte)signedImp.SecurityClassification,
                (byte)signedImp.Impersonation!.ImpersonatorType, signedImp.Impersonation.ImpersonatorId, signedImp.Impersonation.ImpersonatorDisplayName,
                signedImp.Impersonation.Justification, signedImp.Impersonation.TicketReference, signedImp.Impersonation.SessionId, "{}", "", signedImp.IntegrityHash, null
            ]]));

        var resImp = await verifier.VerifyChainAsync("t-imp", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resImp.FailureReason.Should().BeNull();
        resImp.IsValid.Should().BeTrue();

        // Additional edge rows & closed NonDbConnection on verifier + cancellation on NonDbConnection
        conn.ExecutedCommands.Clear();
        var txCallsBefore = conn.BeginTransactionAsyncCalls;
        var store = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => conn });
        await store.QueryAsync(new AuditQuery { TenantId = "t-only-from", From = DateTimeOffset.UtcNow.AddDays(-1), To = null });
        await store.QueryAsync(new AuditQuery { TenantId = "t-only-to", From = null, To = DateTimeOffset.UtcNow });
        conn.BeginTransactionAsyncCalls.Should().BeGreaterThan(txCallsBefore);
        conn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("@CursorDate"));

        var closedVerifierInner = new FakeDbConnection();
        var nonDbClosedVer = new NonDbConnectionWrapper(closedVerifierInner, ConnectionState.Closed);
        nonDbClosedVer.EnqueueReader(_ => FakeDbDataReaderFactory.Create(signedImp));
        var closedVer = new PostgreSqlAuditIntegrityVerifier(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => nonDbClosedVer }, _hmac);
        var closedVerRes = await closedVer.VerifyChainAsync("t-imp", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        closedVerRes.IsValid.Should().BeTrue();
        nonDbClosedVer.OpenCalls.Should().Be(1);

        using var nonDbCts = new CancellationTokenSource();
        var openInnerCts = new FakeDbConnection();
        openInnerCts.Open();
        var nonDbCtsConn = new NonDbConnectionWrapper(openInnerCts, ConnectionState.Open);
        nonDbCtsConn.EnqueueReader(_ =>
        {
            nonDbCts.Cancel();
            return FakeDbDataReaderFactory.Create(signedImp);
        });
        var nonDbVerCts = new PostgreSqlAuditIntegrityVerifier(new PostgreSqlAuditStoreOptions { ConnectionFactory = () => nonDbCtsConn }, _hmac);
        await ((Func<Task>)(async () => await nonDbVerCts.VerifyChainAsync("t-imp", DateTimeOffset.MinValue, DateTimeOffset.UtcNow, nonDbCts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class StubAuditBuilder(IServiceCollection services, bool returnSelf) : IAuditBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore =>
            returnSelf ? this : null!;
    }

    private sealed class NonDbConnectionWrapper(FakeDbConnection inner, ConnectionState initialState) : IDbConnection
    {
        private ConnectionState _state = initialState;

        public int OpenCalls { get; private set; }

        [AllowNull]
        public string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value ?? string.Empty;
        }

        public int ConnectionTimeout => inner.ConnectionTimeout;
        public string Database => inner.Database;
        public ConnectionState State => _state;

        public void EnqueueReader(Func<IDbCommand, FakeDbDataReader> factory) =>
            inner.ReaderQueues.Enqueue(cmd => factory(cmd));

        public IDbTransaction BeginTransaction() => inner.BeginTransaction();
        public IDbTransaction BeginTransaction(IsolationLevel il) => inner.BeginTransaction(il);
        public void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public void Close()
        {
            _state = ConnectionState.Closed;
            inner.Close();
        }
        public IDbCommand CreateCommand() => inner.CreateCommand();
        public void Dispose() => inner.Dispose();
        public void Open()
        {
            OpenCalls++;
            _state = ConnectionState.Open;
            inner.Open();
        }
    }
}

// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.MySql;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.MySql.Tests;

public sealed class MySqlMutationKillersRound2Tests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    /// <summary>
    /// Verifies <see cref="MySqlAuditExtensions.UseMySql"/> checks index-0 registrations,
    /// avoids matching non-store factory descriptors, and remains idempotent across duplicate calls.
    /// </summary>
    [Fact]
    public void Extensions_HasStoreRegistration_HandlesIndexZeroFactoryAndDuplicateCalls()
    {
        // 1. IAuditStore at index 0 with ImplementationType == MySqlAuditStore must NOT be duplicated.
        var servicesAtZero = new ServiceCollection();
        var builderAtZero = new RegisteringStubAuditBuilder(servicesAtZero, registerFactory: false);
        builderAtZero.UseMySql(o => o.ConnectionFactory = () => new FakeDbConnection());

        servicesAtZero.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // 2. Non-IAuditStore descriptor with ImplementationFactory != null must NOT fool HasStoreRegistration.
        var servicesWithOtherFactory = new ServiceCollection();
        servicesWithOtherFactory.AddSingleton<IAuditIntegrityProvider>(_ => new TestAuditIntegrityProvider());
        var noOpBuilder = new NoOpUseStoreBuilder(servicesWithOtherFactory);
        noOpBuilder.UseMySql(o => o.ConnectionFactory = () => new FakeDbConnection());

        servicesWithOtherFactory.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);
        using var spOther = servicesWithOtherFactory.BuildServiceProvider();
        spOther.GetRequiredService<IAuditStore>().Should().BeOfType<MySqlAuditStore>();

        // 3. IAuditStore registered via ImplementationFactory is preserved without adding a duplicate.
        var servicesFactoryStore = new ServiceCollection();
        var builderFactory = new RegisteringStubAuditBuilder(servicesFactoryStore, registerFactory: true);
        builderFactory.UseMySql(o => o.ConnectionFactory = () => new FakeDbConnection());
        servicesFactoryStore.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // 4. Calling UseMySql twice on AddAuditing() preserves a single effective store chain.
        var servicesTwice = new ServiceCollection();
        servicesTwice.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesTwice.AddSingleton(_hmac);
        var auditBuilder = servicesTwice.AddAuditing();
        auditBuilder.UseMySql(o => o.ConnectionFactory = () => new FakeDbConnection());
        auditBuilder.UseMySql(o => o.ConnectionFactory = () => new FakeDbConnection());
        using var spTwice = servicesTwice.BuildServiceProvider();
        spTwice.GetRequiredService<IAuditStore>().Should().BeOfType<MySqlAuditStore>();
        spTwice.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<MySqlAuditIntegrityVerifier>();
    }

    /// <summary>
    /// Verifies transaction commits, session context SQL strings, batch validation without pipeline,
    /// and exact exception messages in <see cref="MySqlAuditStore"/>.
    /// </summary>
    [Fact]
    public async Task Store_Transactions_BatchValidation_SessionSql_And_ExceptionMessages()
    {
        var conn = new FakeDbConnection();
        var storeNoPipeline = new MySqlAuditStore(new MySqlAuditStoreOptions { ConnectionFactory = () => conn });

        var rec = AuditRecordBuilder.BuildDefault("t-tx");
        var invalidCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var invalidTenantRec = rec with { Context = invalidCtx };

        // Single-record batch with invalid tenant kills ValidateTenantId(records[0])
        var invalidFirstEx = await ((Func<Task>)(async () => await storeNoPipeline.AppendBatchAsync([invalidTenantRec])))
            .Should().ThrowAsync<ArgumentException>();
        invalidFirstEx.Which.Message.Should().StartWith("TenantId cannot be default or whitespace.");

        // Null element at index 1 without sensitivity pipeline
        await ((Func<Task>)(async () => await storeNoPipeline.AppendBatchAsync([rec, null!])))
            .Should().ThrowAsync<ArgumentNullException>();

        // Null element at index 1 with a non-throwing stub pipeline
        var stubPipeline = new PassthroughStubPipeline();
        var storeWithStubPipeline = new MySqlAuditStore(
            new MySqlAuditStoreOptions { ConnectionFactory = () => conn },
            stubPipeline);
        await ((Func<Task>)(async () => await storeWithStubPipeline.AppendBatchAsync([rec, null!])))
            .Should().ThrowAsync<ArgumentNullException>();
        stubPipeline.SeenNull.Should().BeFalse();

        // AppendAsync(record, conn, transaction: null) commits local transaction
        conn.CreatedTransactions.Clear();
        conn.ExecutedCommands.Clear();
        await storeNoPipeline.AppendAsync(rec, conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle().Which.Committed.Should().BeTrue();
        conn.ExecutedCommands[^1].CommandText.Should().Be("SET @audit_tenant_id = NULL;");

        // AppendBatchAsync(records) commits transaction
        conn.CreatedTransactions.Clear();
        conn.ExecutedCommands.Clear();
        await storeNoPipeline.AppendBatchAsync([rec]);
        conn.CreatedTransactions.Should().ContainSingle().Which.Committed.Should().BeTrue();
        conn.ExecutedCommands[^1].CommandText.Should().Be("SET @audit_tenant_id = NULL;");

        // AppendBatchAsync(records, conn, transaction: null) commits local transaction
        conn.CreatedTransactions.Clear();
        conn.ExecutedCommands.Clear();
        await storeNoPipeline.AppendBatchAsync([rec], conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle().Which.Committed.Should().BeTrue();
        conn.ExecutedCommands[^1].CommandText.Should().Be("SET @audit_tenant_id = NULL;");

        // Enlisted transaction executes SaveSessionContextAsync and RestoreSessionContextAsync exact SQL
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("saved-mysql-tenant");
        using var outerTx = (FakeDbTransaction)conn.BeginTransaction();
        await storeNoPipeline.AppendAsync(rec, conn, outerTx);
        outerTx.Committed.Should().BeFalse();
        conn.ExecutedCommands[0].CommandText.Should().Be("SELECT @audit_tenant_id;");
        conn.ExecutedCommands[^1].CommandText.Should().Be("SET @audit_tenant_id = @TenantId;");
        conn.ExecutedCommands[^1].Parameters["TenantId"].Value.Should().Be("saved-mysql-tenant");

        // Exact QueryAsync exception messages
        var fromGreaterEx = await ((Func<Task>)(async () => await storeNoPipeline.QueryAsync(new AuditQuery
        {
            TenantId = "t-tx",
            From = DateTimeOffset.UtcNow,
            To = DateTimeOffset.UtcNow.AddMinutes(-5)
        }))).Should().ThrowAsync<ArgumentException>();
        fromGreaterEx.Which.Message.Should().StartWith("Query From timestamp cannot be later than To timestamp.");

        var badCursorEx = await ((Func<Task>)(async () => await storeNoPipeline.QueryAsync(new AuditQuery
        {
            TenantId = "t-tx",
            ContinuationToken = "not-valid"
        }))).Should().ThrowAsync<ArgumentException>();
        badCursorEx.Which.Message.Should().StartWith("Invalid continuation token.");
    }

    /// <summary>
    /// Verifies <see cref="MySqlAuditStore"/> does not execute cleanup commands when the connection is already closed.
    /// </summary>
    [Fact]
    public async Task Store_ClosedConnectionCleanupGuards_SkipCreateCommandWhenClosed()
    {
        var inner = new FakeDbConnection();
        var tracking = new TrackingClosedConnection(inner);
        var store = new MySqlAuditStore(new MySqlAuditStoreOptions { ConnectionFactory = () => tracking });
        var rec = AuditRecordBuilder.BuildDefault("t-closed");

        // 1. ClearSessionContextAsync when connection becomes closed during failed insert
        inner.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("INSERT INTO `audit_records`", StringComparison.Ordinal))
            {
                tracking.Close();
                return new FakeDbException("insert-failed");
            }
            return null;
        };

        await ((Func<Task>)(async () => await store.AppendAsync(rec))).Should().ThrowAsync<FakeDbException>();
        tracking.CreateCommandWhenClosedCalls.Should().Be(0);

        // 2. RestoreSessionContextAsync when connection becomes closed during failed enlisted insert
        tracking.Open();
        using var tx = tracking.BeginTransaction();
        inner.ScalarResults.Enqueue("saved-tenant");
        await ((Func<Task>)(async () => await store.AppendAsync(rec, tracking, tx))).Should().ThrowAsync<FakeDbException>();
        tracking.CreateCommandWhenClosedCalls.Should().Be(0);
    }

    /// <summary>
    /// Verifies all 28+ command parameters, ascending/descending query SQL, extended security filters,
    /// legacy schema projection, and non-User impersonator type mapping in <see cref="MySqlAuditStore"/>.
    /// </summary>
    [Fact]
    public async Task Store_AllParameters_AscendingQuery_Filters_LegacyProjection_And_ImpersonatorMapping()
    {
        var conn = new FakeDbConnection();
        var options = new MySqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var store = new MySqlAuditStore(options);

        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var metadata = new Dictionary<string, string>
        {
            ["env"] = "prod",
            ["zone"] = "eu-west-1"
        };
        var fullRecord = new AuditRecord
        {
            Id = id,
            OccurredAt = now,
            Actor = new AuditActor(AuditActorType.Service, "svc-1", "Order Service"),
            Action = new AuditAction("ProcessPayment"),
            Resource = new AuditResource("Invoice", "inv-1", "Account", "acct-9"),
            Outcome = AuditOutcome.Failure,
            ErrorCode = "ERR_502",
            Context = new AuditContext(
                TenantId: "t-full",
                Source: "BillingApi",
                CorrelationId: "corr-99",
                CausationId: "caus-88",
                RequestId: "req-77",
                IpAddress: "192.0.2.1",
                UserAgent: "Agent/2.0",
                IdempotencyKey: "idem-55",
                Metadata: metadata)
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-42"
            },
            Changes = [new AuditChange("Status", "Open", "Failed", false)],
            IntegrityHash = "hash-abc",
            PreviousHash = "hash-prev",
            KeyId = "key-v3",
            Impersonation = new AuditImpersonation(
                ImpersonatorId: "imp-svc-1",
                Justification: "Automated incident recovery",
                TicketReference: "INC-900",
                SessionId: "sess-900",
                ImpersonatorType: AuditActorType.Service,
                ImpersonatorDisplayName: "Recovery Bot"),
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        };

        await store.AppendAsync(fullRecord);
        var insertCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("INSERT INTO `audit_records`", StringComparison.Ordinal));
        insertCmd.Parameters["Id"].Value.Should().Be(id.ToString("D"));
        insertCmd.Parameters["OccurredAt"].Value.Should().Be(now.UtcDateTime);
        insertCmd.Parameters["TenantId"].Value.Should().Be("t-full");
        insertCmd.Parameters["Source"].Value.Should().Be("BillingApi");
        insertCmd.Parameters["ActorType"].Value.Should().Be((byte)AuditActorType.Service);
        insertCmd.Parameters["ActorId"].Value.Should().Be("svc-1");
        insertCmd.Parameters["ActorName"].Value.Should().Be("Order Service");
        insertCmd.Parameters["ActionCode"].Value.Should().Be("ProcessPayment");
        insertCmd.Parameters["ResourceType"].Value.Should().Be("Invoice");
        insertCmd.Parameters["ResourceId"].Value.Should().Be("inv-1");
        insertCmd.Parameters["AggregateType"].Value.Should().Be("Account");
        insertCmd.Parameters["AggregateId"].Value.Should().Be("acct-9");
        insertCmd.Parameters["Outcome"].Value.Should().Be((byte)AuditOutcome.Failure);
        insertCmd.Parameters["ErrorCode"].Value.Should().Be("ERR_502");
        insertCmd.Parameters["CorrelationId"].Value.Should().Be("corr-99");
        insertCmd.Parameters["CausationId"].Value.Should().Be("caus-88");
        insertCmd.Parameters["RequestId"].Value.Should().Be("req-77");
        insertCmd.Parameters["IpAddress"].Value.Should().Be("192.0.2.1");
        insertCmd.Parameters["UserAgent"].Value.Should().Be("Agent/2.0");
        insertCmd.Parameters["IdempotencyKey"].Value.Should().Be("idem-55");
        insertCmd.Parameters["IntegrityHash"].Value.Should().Be("hash-abc");
        insertCmd.Parameters["PreviousHash"].Value.Should().Be("hash-prev");
        insertCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        insertCmd.Parameters["OrganizationId"].Value.Should().Be("org-42");
        insertCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);
        insertCmd.Parameters["ImpersonatorType"].Value.Should().Be((byte)AuditActorType.Service);
        insertCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-svc-1");
        insertCmd.Parameters["ImpersonatorName"].Value.Should().Be("Recovery Bot");
        insertCmd.Parameters["ImpersonationJustification"].Value.Should().Be("Automated incident recovery");
        insertCmd.Parameters["ImpersonationTicket"].Value.Should().Be("INC-900");
        insertCmd.Parameters["ImpersonationSessionId"].Value.Should().Be("sess-900");
        using var metadataDoc = JsonDocument.Parse((string)insertCmd.Parameters["Metadata"].Value!);
        metadataDoc.RootElement.EnumerateObject().Count().Should().Be(2);
        metadataDoc.RootElement.GetProperty("env").GetString().Should().Be("prod");
        metadataDoc.RootElement.GetProperty("zone").GetString().Should().Be("eu-west-1");
        insertCmd.Parameters["KeyId"].Value.Should().Be("key-v3");

        // Null impersonation sets ImpersonatorType parameter to DBNull.Value
        conn.ExecutedCommands.Clear();
        await store.AppendAsync(AuditRecordBuilder.BuildDefault("t-null-imp"));
        var nullImpInsert = conn.ExecutedCommands.Single(c => c.CommandText.Contains("INSERT INTO `audit_records`", StringComparison.Ordinal));
        nullImpInsert.Parameters["ImpersonatorType"].Value.Should().Be(DBNull.Value);

        // Ascending query with all filters + cursor + IncludeTotalCount
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue(5L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create([fullRecord], isStringId: true, isStringDate: false));

        var cursorTs = now.AddMinutes(-10);
        var cursorId = Guid.NewGuid();
        var ascResult = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-full",
            From = now.AddHours(-1),
            To = now,
            ActorId = "svc-1",
            ActionCode = "ProcessPayment",
            ResourceType = "Invoice",
            ResourceId = "inv-1",
            Outcome = AuditOutcome.Failure,
            CorrelationId = "corr-99",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-42",
            ImpersonatorId = "imp-svc-1",
            SecurityClassification = AuditSecurityClassification.PrivilegedControl,
            SortDirection = AuditSortDirection.Ascending,
            ContinuationToken = AuditCursorToken.Create(cursorTs, cursorId),
            IncludeTotalCount = true,
            PageSize = 10
        });

        ascResult.Records.Should().ContainSingle();
        ascResult.Records[0].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);
        ascResult.Records[0].Context.Metadata!["zone"].Should().Be("eu-west-1");

        var countCmd = conn.ExecutedCommands.Single(c => c.CommandText.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));
        countCmd.CommandText.Should().Contain("`tenant_id` = @TenantId AND `occurred_at` >= @MinDate AND `occurred_at` <= @MaxDate");
        countCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        countCmd.Parameters["OrganizationId"].Value.Should().Be("org-42");
        countCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-svc-1");
        countCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);

        var selectCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("LIMIT 11", StringComparison.Ordinal));
        selectCmd.CommandText.Should().Contain("ORDER BY `occurred_at` ASC, `id` ASC");
        selectCmd.CommandText.Should().Contain("`previous_hash` AS PreviousHash, ");
        selectCmd.CommandText.Should().Contain("`execution_plane` AS ExecutionPlane");
        selectCmd.CommandText.Should().Contain("`metadata` AS MetadataJson");
        selectCmd.CommandText.Should().Contain("`key_id` AS KeyId");
        selectCmd.CommandText.Should().Contain("occurred_at > @CursorDate");
        selectCmd.CommandText.Should().Contain("id > @CursorId");

        // Legacy IncludeExtendedSecurityColumns = false omits extended projection and Stryker sentinel
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, []));
        await store.QueryAsync(new AuditQuery { TenantId = "t-full" });
        var legacySelect = conn.ExecutedCommands.Single(c => c.CommandText.Contains("FROM `audit_records`", StringComparison.Ordinal));
        var normalizedLegacy = Regex.Replace(legacySelect.CommandText, @"\s+", " ");
        normalizedLegacy.Should().Contain("`previous_hash` AS PreviousHash FROM `audit_records`");
        legacySelect.CommandText.Should().NotContain("Stryker");
    }

    /// <summary>
    /// Verifies <see cref="MySqlAuditIntegrityVerifier"/> predecessor SQL, extended vs legacy projection,
    /// impersonation validation, whitespace metadata handling, non-DbConnection count, and row-level cancellation.
    /// </summary>
    [Fact]
    public async Task Verifier_PredecessorSql_Projections_Impersonation_Metadata_NonDbCount_And_Cancellation()
    {
        var conn = new FakeDbConnection();
        var options = new MySqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var verifier = new MySqlAuditIntegrityVerifier(options, _hmac);

        // 1. Predecessor SQL when from > DateTimeOffset.MinValue + Service impersonation + whitespace metadata
        var from = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);
        var until = from.AddHours(1);

        var recSvcImp = AuditRecordBuilder.Create()
            .WithOccurredAt(from.AddMinutes(5))
            .WithTenant("t-ver")
            .WithActor(AuditActorType.User, "u-1", "User One")
            .WithAction(AuditAction.Update)
            .WithResource("Doc", "d-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("imp-svc", "Support", "TKT-1", "S-1", AuditActorType.Service, "Svc"))
            .Build();
        var signedSvcImp = recSvcImp with
        {
            PreviousHash = "pred-hash-1",
            IntegrityHash = _hmac.ComputeHash(recSvcImp, "pred-hash-1")
        };

        var recPartialImp = AuditRecordBuilder.Create()
            .WithOccurredAt(from.AddMinutes(10))
            .WithTenant("t-ver")
            .WithActor(AuditActorType.User, "u-2", "User Two")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "d-2")
            .Build();
        var signedPartialImp = recPartialImp with
        {
            PreviousHash = signedSvcImp.IntegrityHash,
            IntegrityHash = _hmac.ComputeHash(recPartialImp, signedSvcImp.IntegrityHash)
        };

        var recNullImpType = AuditRecordBuilder.Create()
            .WithOccurredAt(from.AddMinutes(15))
            .WithTenant("t-ver")
            .WithActor(AuditActorType.User, "u-3", "User Three")
            .WithAction(AuditAction.Delete)
            .WithResource("Doc", "d-3")
            .WithImpersonation(new AuditImpersonation("imp-u", "Audit review", null, null, AuditActorType.User, null))
            .Build();
        var signedNullImpType = recNullImpType with
        {
            PreviousHash = signedPartialImp.IntegrityHash,
            IntegrityHash = _hmac.ComputeHash(recNullImpType, signedPartialImp.IntegrityHash)
        };

        conn.ScalarResults.Enqueue("pred-hash-1");
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [
                [
                    signedSvcImp.Id.ToString("D"), signedSvcImp.OccurredAt.UtcDateTime, "t-ver", signedSvcImp.Context.Source,
                    (byte)signedSvcImp.Actor.Type, signedSvcImp.Actor.Id, signedSvcImp.Actor.DisplayName,
                    signedSvcImp.Action.Code, signedSvcImp.Resource.Type, signedSvcImp.Resource.Id, null, null,
                    (byte)signedSvcImp.Outcome, null, null, null, null, null, null,
                    null, null, (byte)AuditExecutionPlane.Control, "org-1", (byte)AuditSecurityClassification.PrivilegedControl,
                    (byte)AuditActorType.Service, "imp-svc", "Svc", "Support", "TKT-1", "S-1", "   ", null,
                    signedSvcImp.IntegrityHash, signedSvcImp.PreviousHash
                ],
                [
                    signedPartialImp.Id.ToString("D"), signedPartialImp.OccurredAt.UtcDateTime, "t-ver", signedPartialImp.Context.Source,
                    (byte)signedPartialImp.Actor.Type, signedPartialImp.Actor.Id, signedPartialImp.Actor.DisplayName,
                    signedPartialImp.Action.Code, signedPartialImp.Resource.Type, signedPartialImp.Resource.Id, null, null,
                    (byte)signedPartialImp.Outcome, null, null, null, null, null, null,
                    null, null, (byte)AuditExecutionPlane.Unspecified, null, (byte)AuditSecurityClassification.Standard,
                    null, "imp-only", null, "   ", null, null, "   ", null,
                    signedPartialImp.IntegrityHash, signedPartialImp.PreviousHash
                ],
                [
                    signedNullImpType.Id.ToString("D"), signedNullImpType.OccurredAt.UtcDateTime, "t-ver", signedNullImpType.Context.Source,
                    (byte)signedNullImpType.Actor.Type, signedNullImpType.Actor.Id, signedNullImpType.Actor.DisplayName,
                    signedNullImpType.Action.Code, signedNullImpType.Resource.Type, signedNullImpType.Resource.Id, null, null,
                    (byte)signedNullImpType.Outcome, null, null, null, null, null, null,
                    null, null, (byte)AuditExecutionPlane.Unspecified, null, (byte)AuditSecurityClassification.PrivilegedControl,
                    null, "imp-u", null, "Audit review", null, null, null, null,
                    signedNullImpType.IntegrityHash, signedNullImpType.PreviousHash
                ]
            ]));

        var res = await verifier.VerifyChainAsync("t-ver", from, until);
        res.IsValid.Should().BeTrue();
        res.VerifiedCount.Should().Be(3);

        var predCmd = conn.ExecutedCommands[0];
        predCmd.CommandText.Should().Contain("SELECT `integrity_hash`");
        predCmd.CommandText.Should().Contain("FROM `audit_records`");
        predCmd.CommandText.Should().Contain("`tenant_id` = @TenantId");
        predCmd.CommandText.Should().Contain("`occurred_at` < @From");
        predCmd.CommandText.Should().Contain("ORDER BY `occurred_at` DESC, `id` DESC");
        predCmd.CommandText.Should().Contain("LIMIT 1;");
        predCmd.Parameters["TenantId"].Value.Should().Be("t-ver");
        predCmd.Parameters["From"].Value.Should().Be(from.UtcDateTime);

        var verCmd = conn.ExecutedCommands[1];
        verCmd.CommandText.Should().Contain("`previous_hash` AS PreviousHash, ");
        verCmd.CommandText.Should().Contain("`execution_plane` AS ExecutionPlane");
        verCmd.CommandText.Should().Contain("`metadata` AS MetadataJson");
        verCmd.CommandText.Should().Contain("`key_id` AS KeyId");

        // 2. IncludeExtendedSecurityColumns = false omits extended projection and Stryker sentinel
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, []));
        var legRes = await verifier.VerifyChainAsync("t-ver", DateTimeOffset.MinValue, until);
        legRes.IsValid.Should().BeTrue();
        var legCmd = conn.ExecutedCommands.Single();
        Regex.Replace(legCmd.CommandText, @"\s+", " ").Should().Contain("`previous_hash` AS PreviousHash FROM `audit_records`");
        legCmd.CommandText.Should().NotContain("Stryker");

        // 3. NonDbConnectionWrapper asserts VerifiedCount == 1 (kills yield return row; -> ;)
        options.IncludeExtendedSecurityColumns = true;
        var nonDbInner = new FakeDbConnection();
        var nonDbConn = new TrackingClosedConnection(nonDbInner);
        nonDbConn.Open();
        options.ConnectionFactory = () => nonDbConn;

        var singleRec = AuditRecordBuilder.BuildDefault("t-nondb");
        var signedSingle = singleRec with { IntegrityHash = _hmac.ComputeHash(singleRec, null), PreviousHash = null };
        nonDbInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create([signedSingle], isStringId: true, isStringDate: false));

        var nonDbRes = await verifier.VerifyChainAsync("t-nondb", DateTimeOffset.MinValue, until);
        nonDbRes.IsValid.Should().BeTrue();
        nonDbRes.VerifiedCount.Should().Be(1);

        // 4. DbConnection cancellation inside row mapping kills line 101 ThrowIfCancellationRequested()
        var dbConn = new FakeDbConnection();
        options.ConnectionFactory = () => dbConn;
        using var cts = new CancellationTokenSource();
        var tampered = singleRec with { IntegrityHash = "TAMPERED", PreviousHash = null };
        var innerReader = FakeDbDataReaderFactory.Create([tampered], isStringId: true, isStringDate: false);
        dbConn.ReaderQueues.Enqueue(_ => new CancellingOnGetValueReader(innerReader, cts));

        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-nondb", DateTimeOffset.MinValue, until, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class PassthroughStubPipeline : IAuditSensitivityPipeline
    {
        public bool SeenNull { get; private set; }

        public ValueTask<AuditRecord> SanitizeAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (record is null)
            {
                SeenNull = true;
                throw new InvalidOperationException("Pipeline received null record.");
            }
            return ValueTask.FromResult(record);
        }

        public ValueTask<IReadOnlyList<AuditChange>?> ApplyAsync(
            IReadOnlyList<AuditChange>? changes,
            string tenantId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(changes);
    }

    private sealed class RegisteringStubAuditBuilder(IServiceCollection services, bool registerFactory) : IAuditBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore
        {
            if (registerFactory)
            {
                Services.AddSingleton<IAuditStore>(sp => ActivatorUtilities.CreateInstance<TStore>(sp));
            }
            else
            {
                Services.AddSingleton<IAuditStore, TStore>();
            }
            return this;
        }
    }

    private sealed class NoOpUseStoreBuilder(IServiceCollection services) : IAuditBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => this;
    }

    private sealed class TrackingClosedConnection(FakeDbConnection inner) : IDbConnection
    {
        public int CreateCommandWhenClosedCalls { get; private set; }

        [AllowNull]
        public string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value ?? string.Empty;
        }

        public int ConnectionTimeout => inner.ConnectionTimeout;
        public string Database => inner.Database;
        public ConnectionState State => inner.State;

        public IDbTransaction BeginTransaction() => inner.BeginTransaction();
        public IDbTransaction BeginTransaction(IsolationLevel il) => inner.BeginTransaction(il);
        public void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public void Close() => inner.Close();

        public IDbCommand CreateCommand()
        {
            if (inner.State != ConnectionState.Open)
            {
                CreateCommandWhenClosedCalls++;
            }
            return inner.CreateCommand();
        }

        public void Dispose() => inner.Dispose();
        public void Open() => inner.Open();
    }

    private sealed class CancellingOnGetValueReader(DbDataReader inner, CancellationTokenSource cts) : DbDataReader
    {
        public override int FieldCount => inner.FieldCount;
        public override bool HasRows => inner.HasRows;
        public override bool IsClosed => inner.IsClosed;
        public override int RecordsAffected => inner.RecordsAffected;
        public override int Depth => inner.Depth;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));

        public override bool Read() => inner.Read();

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public override string GetName(int ordinal) => inner.GetName(ordinal);
        public override int GetOrdinal(string name) => inner.GetOrdinal(name);

        public override object GetValue(int ordinal)
        {
            if (ordinal == inner.FieldCount - 1)
            {
                cts.Cancel();
            }
            return inner.GetValue(ordinal);
        }

        public override int GetValues(object[] values) => inner.GetValues(values);
        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);

        [UnconditionalSuppressMessage("Trimming", "IL2073", Justification = "Forwards test reader field type.")]
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
        public override System.Collections.IEnumerator GetEnumerator() => inner.GetEnumerator();
        public override bool NextResult() => inner.NextResult();
        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
        public override char GetChar(int ordinal) => inner.GetChar(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
        public override string GetString(int ordinal) => inner.GetString(ordinal);
    }
}

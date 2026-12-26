// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Oracle;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.Oracle.Tests;

public sealed class OracleMutationKillersRound2Tests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    /// <summary>
    /// Verifies <see cref="OracleAuditExtensions.UseOracle"/> enforces null guards and replaces any pre-existing
    /// <see cref="IAuditRecordWriter"/> registration with the configured <see cref="IAuditStore"/>.
    /// </summary>
    [Fact]
    public void Extensions_UseOracle_NullGuards_And_ReplacesPreExistingWriter()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton(_hmac);

        var dummyWriter = new DummyAuditRecordWriter();
        services.AddSingleton<IAuditRecordWriter>(dummyWriter);

        var builder = services.AddAuditing();
        Assert.Throws<ArgumentNullException>(() => OracleAuditExtensions.UseOracle(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => builder.UseOracle(null!));

        builder.UseOracle(o => o.ConnectionFactory = () => new FakeDbConnection());

        using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        var writer = sp.GetRequiredService<IAuditRecordWriter>();
        writer.Should().BeSameAs(store);
        writer.Should().NotBeSameAs(dummyWriter);
    }

    /// <summary>
    /// Verifies local vs enlisted transaction branching, commit calls, session context SQL,
    /// boundary date equality, and exact exception messages in <see cref="OracleAuditStore"/>.
    /// </summary>
    [Fact]
    public async Task Store_Transactions_EnlistedBatchBranch_SessionSql_And_ExceptionMessages()
    {
        var conn = new FakeDbConnection();
        var store = new OracleAuditStore(new OracleAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Schema = "AUDIT_USER",
            Table = "AUDIT_RECORDS"
        });
        var rec = AuditRecordBuilder.BuildDefault("t-ora-tx");

        // 1. AppendAsync(record, conn, transaction: null) commits local tx
        await store.AppendAsync(rec, conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle().Which.Committed.Should().BeTrue();

        // 2. AppendBatchAsync(records) commits tx
        conn.CreatedTransactions.Clear();
        await store.AppendBatchAsync([rec]);
        conn.CreatedTransactions.Should().ContainSingle().Which.Committed.Should().BeTrue();

        // 3. AppendBatchAsync(records, conn, transaction: null) commits local tx
        conn.CreatedTransactions.Clear();
        await store.AppendBatchAsync([rec], conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle().Which.Committed.Should().BeTrue();

        // 4. AppendBatchAsync(records, conn, outerTx) must NOT create local tx, must save & restore exact SQL
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("saved-oracle-tenant");
        using var outerTx = (FakeDbTransaction)conn.BeginTransaction();
        var txCountBefore = conn.CreatedTransactions.Count;

        await store.AppendBatchAsync([rec], conn, outerTx);

        conn.CreatedTransactions.Count.Should().Be(txCountBefore);
        outerTx.Committed.Should().BeFalse();
        conn.ExecutedCommands[0].CommandText.Should().Be("SELECT SYS_CONTEXT('USERENV', 'CLIENT_IDENTIFIER') FROM DUAL");
        conn.ExecutedCommands[^1].CommandText.Should().Be("BEGIN DBMS_SESSION.SET_IDENTIFIER(:TenantId); END;");
        conn.ExecutedCommands[^1].Parameters["TenantId"].Value.Should().Be("saved-oracle-tenant");

        // 5. QueryAsync From == To boundary must NOT throw
        var ts = DateTimeOffset.UtcNow;
        var eqRes = await store.QueryAsync(new AuditQuery { TenantId = "t-ora-tx", From = ts, To = ts });
        eqRes.Records.Should().BeEmpty();

        // 6. Exact exception messages
        var fromGtEx = await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ora-tx",
            From = ts,
            To = ts.AddMinutes(-1)
        }))).Should().ThrowAsync<ArgumentException>();
        fromGtEx.Which.Message.Should().StartWith("Query From timestamp cannot be later than To timestamp.");

        var badTokenEx = await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ora-tx",
            ContinuationToken = "malformed"
        }))).Should().ThrowAsync<ArgumentException>();
        badTokenEx.Which.Message.Should().StartWith("ContinuationToken is invalid or malformed.");

        var invalidCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var badTenantRec = rec with { Context = invalidCtx };
        var tenantEx = await ((Func<Task>)(async () => await store.AppendAsync(badTenantRec)))
            .Should().ThrowAsync<ArgumentException>();
        tenantEx.Which.Message.Should().StartWith("TenantId must be a non-empty valid tenant identifier.");
    }

    /// <summary>
    /// Verifies <see cref="OracleAuditStore"/> and <see cref="OracleAuditIntegrityVerifier"/>
    /// do not issue cleanup commands when the connection is already closed.
    /// </summary>
    [Fact]
    public async Task Store_And_Verifier_ClosedConnectionCleanupGuards_SkipCreateCommandWhenClosed()
    {
        var inner = new FakeDbConnection();
        var tracking = new TrackingClosedConnection(inner);
        var store = new OracleAuditStore(new OracleAuditStoreOptions { ConnectionFactory = () => tracking });
        var verifier = new OracleAuditIntegrityVerifier(new OracleAuditStoreOptions { ConnectionFactory = () => tracking }, _hmac);
        var rec = AuditRecordBuilder.BuildDefault("t-ora-closed");

        // 1. Store ClearSessionContextSafelyAsync
        inner.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("INSERT INTO", StringComparison.Ordinal))
            {
                tracking.Close();
                return new FakeDbException("insert-failed");
            }
            return null;
        };
        await ((Func<Task>)(async () => await store.AppendAsync(rec))).Should().ThrowAsync<FakeDbException>();
        tracking.CreateCommandWhenClosedCalls.Should().Be(0);

        // 2. Store RestoreSessionContextSafelyAsync
        tracking.Open();
        using var tx = tracking.BeginTransaction();
        inner.ScalarResults.Enqueue("saved-ora");
        await ((Func<Task>)(async () => await store.AppendAsync(rec, tracking, tx))).Should().ThrowAsync<FakeDbException>();
        tracking.CreateCommandWhenClosedCalls.Should().Be(0);

        // 3. Verifier ClearSessionContextSafelyAsync
        tracking.Open();
        inner.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("FROM AUDIT_USER.AUDIT_RECORDS", StringComparison.Ordinal))
            {
                tracking.Close();
                return new FakeDbException("select-failed");
            }
            return null;
        };
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-ora-closed", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<FakeDbException>();
        tracking.CreateCommandWhenClosedCalls.Should().Be(0);
    }

    /// <summary>
    /// Verifies all extended command parameters, empty-string sentinel encoding, query filter parameters,
    /// ascending vs descending cursor operators, legacy projection, and impersonator type mapping in <see cref="OracleAuditStore"/>.
    /// </summary>
    [Fact]
    public async Task Store_Parameters_Filters_AscendingAndDescendingCursor_LegacyProjection_And_ImpersonatorType()
    {
        var conn = new FakeDbConnection();
        var options = new OracleAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Schema = "AUDIT_USER",
            Table = "AUDIT_RECORDS",
            IncludeExtendedSecurityColumns = true
        };
        var store = new OracleAuditStore(options);

        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["env"] = "prod"
        };
        var fullRecord = new AuditRecord
        {
            Id = id,
            OccurredAt = now,
            Actor = new AuditActor(AuditActorType.Service, "svc-1", "Billing Worker"),
            Action = new AuditAction("CreateInvoice"),
            Resource = new AuditResource("Invoice", "inv-1", "Account", "acct-1"),
            Outcome = AuditOutcome.Failure,
            ErrorCode = "ERR_ORA",
            Context = new AuditContext(
                TenantId: "t-ora-full",
                Source: "BillingSvc",
                CorrelationId: "corr-1",
                CausationId: "caus-1",
                RequestId: "req-1",
                IpAddress: "10.1.2.3",
                UserAgent: "Worker/1.0",
                IdempotencyKey: "idem-1",
                Metadata: metadata)
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-1"
            },
            Changes = [new AuditChange("Amount", "10", "20", false)],
            IntegrityHash = "hash-1",
            PreviousHash = "hash-0",
            KeyId = "key-v2",
            Impersonation = new AuditImpersonation(
                ImpersonatorId: "imp-svc",
                Justification: "Scheduled reconciliation",
                TicketReference: "TKT-1",
                SessionId: "sess-1",
                ImpersonatorType: AuditActorType.Service,
                ImpersonatorDisplayName: string.Empty),
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        };

        await store.AppendAsync(fullRecord);
        const string sentinel = "\u001E__AUDIT_EMPTY__";
        var insertCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("INSERT INTO AUDIT_USER.AUDIT_RECORDS", StringComparison.Ordinal));
        insertCmd.Parameters["KeyId"].Value.Should().Be("key-v2");
        insertCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        insertCmd.Parameters["OrganizationId"].Value.Should().Be("org-1");
        insertCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);
        insertCmd.Parameters["ImpersonatorType"].Value.Should().Be((byte)AuditActorType.Service);
        insertCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-svc");
        insertCmd.Parameters["ImpersonatorName"].Value.Should().Be(sentinel);
        insertCmd.Parameters["ImpersonationJustification"].Value.Should().Be("Scheduled reconciliation");
        insertCmd.Parameters["ImpersonationTicket"].Value.Should().Be("TKT-1");
        insertCmd.Parameters["ImpersonationSessionId"].Value.Should().Be("sess-1");
        insertCmd.Parameters["MetadataJson"].Value.Should().Be("{\"env\":\"prod\"}");

        // Null impersonation sets ImpersonatorType parameter to DBNull.Value
        conn.ExecutedCommands.Clear();
        await store.AppendAsync(AuditRecordBuilder.BuildDefault("t-ora-null-imp"));
        var nullImpInsert = conn.ExecutedCommands.Single(c => c.CommandText.Contains("INSERT INTO AUDIT_USER.AUDIT_RECORDS", StringComparison.Ordinal));
        nullImpInsert.Parameters["ImpersonatorType"].Value.Should().Be(DBNull.Value);

        // Descending query with all filters + cursor + IncludeTotalCount
        var cursorTs = now.AddMinutes(-5);
        var cursorId = Guid.NewGuid();
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue(9L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateOracle(fullRecord));

        var descRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ora-full",
            From = now.AddHours(-1),
            To = now,
            ActorId = "svc-1",
            ActionCode = "CreateInvoice",
            ResourceType = "Invoice",
            ResourceId = "inv-1",
            Outcome = AuditOutcome.Failure,
            CorrelationId = "corr-1",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-1",
            ImpersonatorId = "imp-svc",
            SecurityClassification = AuditSecurityClassification.PrivilegedControl,
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = AuditCursorToken.Create(cursorTs, cursorId),
            IncludeTotalCount = true,
            PageSize = 5
        });

        descRes.Records.Should().ContainSingle();
        descRes.Records[0].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);

        var countCmd = conn.ExecutedCommands.Single(c => c.CommandText.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));
        countCmd.CommandText.Should().Contain("\"TENANT_ID\" = :TenantId AND \"OCCURRED_AT\" >= :StartDate AND \"OCCURRED_AT\" <= :EndDate");
        countCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        countCmd.Parameters["OrganizationId"].Value.Should().Be("org-1");
        countCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-svc");
        countCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);

        var descSelect = conn.ExecutedCommands.Single(c => c.CommandText.Contains("FETCH FIRST 6 ROWS ONLY", StringComparison.Ordinal));
        descSelect.CommandText.Should().Contain("\"OCCURRED_AT\" < FROM_TZ(");
        descSelect.CommandText.Should().Contain("\"ID\" < :CursorId");
        descSelect.CommandText.Should().Contain("ORDER BY \"OCCURRED_AT\" DESC, \"ID\" DESC");
        descSelect.CommandText.Should().Contain("\"PREVIOUS_HASH\", ");
        descSelect.CommandText.Should().Contain("\"KEY_ID\"");
        descSelect.CommandText.Should().Contain("\"METADATA_JSON\"");

        // Ascending query with cursor and null ImpersonatorType fallback row
        conn.ExecutedCommands.Clear();
        var nullImpTypeRow = new object?[]
        {
            Guid.NewGuid().ToString("D"), now.UtcDateTime, "t-ora-full", "BillingSvc", (byte)AuditActorType.User, "u-1", null,
            "Read", "Doc", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-user", null, "Audit", null, null, null, null, null, null
        };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.ExtendedOracleColumns, [nullImpTypeRow]));

        var ascRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ora-full",
            SortDirection = AuditSortDirection.Ascending,
            ContinuationToken = AuditCursorToken.Create(cursorTs, cursorId),
            PageSize = 5
        });
        ascRes.Records.Should().ContainSingle();
        ascRes.Records[0].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.User);

        var ascSelect = conn.ExecutedCommands.Single(c => c.CommandText.Contains("FETCH FIRST 6 ROWS ONLY", StringComparison.Ordinal));
        ascSelect.CommandText.Should().Contain("\"OCCURRED_AT\" > FROM_TZ(");
        ascSelect.CommandText.Should().Contain("\"ID\" > :CursorId");
        ascSelect.CommandText.Should().Contain("ORDER BY \"OCCURRED_AT\" ASC, \"ID\" ASC");

        // Legacy IncludeExtendedSecurityColumns = false omits extended projection and Stryker sentinel
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.OracleColumns, []));
        await store.QueryAsync(new AuditQuery { TenantId = "t-ora-full" });
        var legacySelect = conn.ExecutedCommands.Single(c => c.CommandText.Contains("FROM AUDIT_USER.AUDIT_RECORDS", StringComparison.Ordinal));
        Regex.Replace(legacySelect.CommandText, @"\s+", " ").Should().Contain("\"PREVIOUS_HASH\" FROM AUDIT_USER.AUDIT_RECORDS");
        legacySelect.CommandText.Should().NotContain("Stryker");
    }

    /// <summary>
    /// Verifies <see cref="OracleAuditIntegrityVerifier"/> boundary conditions, predecessor SQL,
    /// extended vs legacy projection, impersonation validation, whitespace metadata, and non-DbConnection count.
    /// </summary>
    [Fact]
    public async Task Verifier_Boundary_PredecessorSql_Projections_Impersonation_Metadata_And_NonDbCount()
    {
        var conn = new FakeDbConnection();
        var options = new OracleAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Schema = "AUDIT_USER",
            Table = "AUDIT_RECORDS",
            IncludeExtendedSecurityColumns = true
        };
        var verifier = new OracleAuditIntegrityVerifier(options, _hmac);

        // 1. from == DateTimeOffset.MinValue must NOT run predecessor query
        var genesis = AuditRecordBuilder.BuildDefault("t-ora-v");
        var signedGenesis = genesis with { IntegrityHash = _hmac.ComputeHash(genesis, null), PreviousHash = null };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateOracle(signedGenesis));

        var minRes = await verifier.VerifyChainAsync("t-ora-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        minRes.IsValid.Should().BeTrue();
        minRes.VerifiedCount.Should().Be(1);
        conn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("\"OCCURRED_AT\" < :StartDate", StringComparison.Ordinal));

        // 2. from > DateTimeOffset.MinValue executes predecessor SQL + Service impersonation + whitespace metadata + partial impersonation
        var from = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);
        var until = from.AddHours(1);

        var recSvcImp = AuditRecordBuilder.Create()
            .WithOccurredAt(from.AddMinutes(5))
            .WithTenant("t-ora-v")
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
            PreviousHash = "pred-hash-ora",
            IntegrityHash = _hmac.ComputeHash(recSvcImp, "pred-hash-ora")
        };

        var recPartialImp = AuditRecordBuilder.Create()
            .WithOccurredAt(from.AddMinutes(10))
            .WithTenant("t-ora-v")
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
            .WithTenant("t-ora-v")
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

        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("pred-hash-ora");
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedOracleColumns,
            [
                [
                    signedSvcImp.Id.ToString("D"), signedSvcImp.OccurredAt, "t-ora-v", signedSvcImp.Context.Source,
                    (byte)signedSvcImp.Actor.Type, signedSvcImp.Actor.Id, signedSvcImp.Actor.DisplayName,
                    signedSvcImp.Action.Code, signedSvcImp.Resource.Type, signedSvcImp.Resource.Id, null, null,
                    (byte)signedSvcImp.Outcome, null, null, null, null, null, null,
                    null, null, (byte)AuditExecutionPlane.Control, "org-1", (byte)AuditSecurityClassification.PrivilegedControl,
                    (byte)AuditActorType.Service, "imp-svc", "Svc", "Support", "TKT-1", "S-1", "   ", null,
                    signedSvcImp.IntegrityHash, signedSvcImp.PreviousHash
                ],
                [
                    signedPartialImp.Id.ToString("D"), signedPartialImp.OccurredAt, "t-ora-v", signedPartialImp.Context.Source,
                    (byte)signedPartialImp.Actor.Type, signedPartialImp.Actor.Id, signedPartialImp.Actor.DisplayName,
                    signedPartialImp.Action.Code, signedPartialImp.Resource.Type, signedPartialImp.Resource.Id, null, null,
                    (byte)signedPartialImp.Outcome, null, null, null, null, null, null,
                    null, null, (byte)AuditExecutionPlane.Unspecified, null, (byte)AuditSecurityClassification.Standard,
                    null, "imp-only", null, "   ", null, null, "   ", null,
                    signedPartialImp.IntegrityHash, signedPartialImp.PreviousHash
                ],
                [
                    signedNullImpType.Id.ToString("D"), signedNullImpType.OccurredAt, "t-ora-v", signedNullImpType.Context.Source,
                    (byte)signedNullImpType.Actor.Type, signedNullImpType.Actor.Id, signedNullImpType.Actor.DisplayName,
                    signedNullImpType.Action.Code, signedNullImpType.Resource.Type, signedNullImpType.Resource.Id, null, null,
                    (byte)signedNullImpType.Outcome, null, null, null, null, null, null,
                    null, null, (byte)AuditExecutionPlane.Unspecified, null, (byte)AuditSecurityClassification.PrivilegedControl,
                    null, "imp-u", null, "Audit review", null, null, null, null,
                    signedNullImpType.IntegrityHash, signedNullImpType.PreviousHash
                ]
            ]));

        var subRes = await verifier.VerifyChainAsync("t-ora-v", from, until);
        subRes.IsValid.Should().BeTrue();
        subRes.VerifiedCount.Should().Be(3);

        var predCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("FETCH FIRST 1 ROWS ONLY", StringComparison.Ordinal));
        predCmd.CommandText.Should().Contain("SELECT \"INTEGRITY_HASH\"");
        predCmd.CommandText.Should().Contain("FROM AUDIT_USER.AUDIT_RECORDS");
        predCmd.CommandText.Should().Contain("\"TENANT_ID\" = :TenantId");
        predCmd.CommandText.Should().Contain("\"OCCURRED_AT\" < :StartDate");
        predCmd.CommandText.Should().Contain("ORDER BY \"OCCURRED_AT\" DESC, \"ID\" DESC");
        predCmd.Parameters["TenantId"].Value.Should().Be("t-ora-v");
        predCmd.Parameters["StartDate"].Value.Should().Be(from.ToUniversalTime());

        var selectCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("ORDER BY \"OCCURRED_AT\" ASC, \"ID\" ASC", StringComparison.Ordinal));
        selectCmd.CommandText.Should().Contain("\"PREVIOUS_HASH\", ");
        selectCmd.CommandText.Should().Contain("\"KEY_ID\"");
        selectCmd.CommandText.Should().Contain("\"METADATA_JSON\"");

        // 3. IncludeExtendedSecurityColumns = false omits extended projection and Stryker sentinel
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.OracleColumns, []));
        var legRes = await verifier.VerifyChainAsync("t-ora-v", DateTimeOffset.MinValue, until);
        legRes.IsValid.Should().BeTrue();
        var legCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("FROM AUDIT_USER.AUDIT_RECORDS", StringComparison.Ordinal));
        Regex.Replace(legCmd.CommandText, @"\s+", " ").Should().Contain("\"PREVIOUS_HASH\" FROM AUDIT_USER.AUDIT_RECORDS");
        legCmd.CommandText.Should().NotContain("Stryker");

        // 4. NonDbConnectionWrapper asserts VerifiedCount == 1 (kills yield return row; -> ;)
        options.IncludeExtendedSecurityColumns = true;
        var nonDbInner = new FakeDbConnection();
        var nonDbConn = new TrackingClosedConnection(nonDbInner);
        nonDbConn.Open();
        options.ConnectionFactory = () => nonDbConn;
        nonDbInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateOracle(signedGenesis));

        var nonDbRes = await verifier.VerifyChainAsync("t-ora-v", DateTimeOffset.MinValue, until);
        nonDbRes.IsValid.Should().BeTrue();
        nonDbRes.VerifiedCount.Should().Be(1);

        // 5. DbConnection cancellation inside row mapping
        var dbConn = new FakeDbConnection();
        options.ConnectionFactory = () => dbConn;
        using var cts = new CancellationTokenSource();
        var tampered = genesis with { IntegrityHash = "TAMPERED", PreviousHash = null };
        var innerReader = FakeDbDataReaderFactory.CreateOracle(tampered);
        dbConn.ReaderQueues.Enqueue(_ => new CancellingOnGetValueReader(innerReader, cts));

        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-ora-v", DateTimeOffset.MinValue, until, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class DummyAuditRecordWriter : IAuditRecordWriter
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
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

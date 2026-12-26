// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Sqlite;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.Sqlite.Tests;

public sealed class SqliteMutationKillersRound2Tests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    /// <summary>
    /// Verifies <see cref="SqliteAuditExtensions.UseSqlite"/> DI registration idempotency
    /// and all branches of <c>HasStoreRegistration</c>.
    /// </summary>
    [Fact]
    public void Extensions_UseSqlite_RepeatedCalls_And_HasStoreRegistrationBranches()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton(_hmac);
        var builder = services.AddAuditing();

        builder.UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection())
               .UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection());

        using (var sp = services.BuildServiceProvider())
        {
            sp.GetRequiredService<IAuditStore>().Should().BeOfType<SqliteAuditStore>();
            sp.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<SqliteAuditIntegrityVerifier>();
        }

        // Case 1: SqliteAuditStore registered at index 0 -> skips duplicate.
        var atZeroServices = new ServiceCollection();
        atZeroServices.AddSingleton<IAuditStore, SqliteAuditStore>();
        atZeroServices.AddSingleton(_hmac);
        var atZeroBuilder = new StubAuditBuilder(atZeroServices, returnSelf: true);
        atZeroBuilder.UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection());
        atZeroServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // Case 2: IAuditStore registered via ImplementationFactory at index 0 -> skips duplicate.
        var factoryAtZeroServices = new ServiceCollection();
        factoryAtZeroServices.AddSingleton<IAuditStore>(sp => new SqliteAuditStore(sp.GetRequiredService<SqliteAuditStoreOptions>()));
        factoryAtZeroServices.AddSingleton(_hmac);
        var factoryAtZeroBuilder = new StubAuditBuilder(factoryAtZeroServices, returnSelf: true);
        factoryAtZeroBuilder.UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection());
        factoryAtZeroServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // Case 3: Non-IAuditStore service with ImplementationFactory must NOT satisfy HasStoreRegistration.
        var unrelatedFactoryServices = new ServiceCollection();
        unrelatedFactoryServices.AddSingleton<string>(_ => "unrelated");
        unrelatedFactoryServices.AddSingleton(_hmac);
        var unrelatedBuilder = new StubAuditBuilder(unrelatedFactoryServices, returnSelf: true);
        unrelatedBuilder.UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection());
        unrelatedFactoryServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // Case 4: Different IAuditStore ImplementationType (and null ImplementationFactory) must still register SqliteAuditStore.
        var otherStoreServices = new ServiceCollection();
        otherStoreServices.AddSingleton<IAuditStore, OtherDummyAuditStore>();
        otherStoreServices.AddSingleton(_hmac);
        var otherStoreBuilder = new StubAuditBuilder(otherStoreServices, returnSelf: true);
        otherStoreBuilder.UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection());
        otherStoreServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(2);
        using var spOther = otherStoreServices.BuildServiceProvider();
        spOther.GetRequiredService<IAuditStore>().Should().BeOfType<SqliteAuditStore>();
    }

    /// <summary>
    /// Verifies <see cref="SqliteAuditIntegrityVerifier"/> predecessor SQL, extended projection SQL,
    /// legacy SQL, impersonation branches, and whitespace metadata handling.
    /// </summary>
    [Fact]
    public async Task Verifier_SqlText_Predecessor_LegacySql_ImpersonationBranches_And_WhitespaceMetadata()
    {
        var conn = new FakeDbConnection();
        var options = new SqliteAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var verifier = new SqliteAuditIntegrityVerifier(options, _hmac);

        var impService = new AuditImpersonation(
            ImpersonatorId: "svc-imp-1",
            Justification: "Scheduled rotation",
            TicketReference: "TKT-300",
            SessionId: "SESS-300",
            ImpersonatorType: AuditActorType.Service,
            ImpersonatorDisplayName: "Rotation Bot");

        var recService = (AuditRecordBuilder.Create()
            .WithTenant("t-ver-ext")
            .WithSource("ControlApi")
            .WithActor(AuditActorType.User, "usr-target", "Target User")
            .WithAction(AuditAction.Update)
            .WithResource("Policy", "pol-1", "Tenant", "t-ver-ext")
            .WithOutcome(AuditOutcome.Success)
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-300")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(impService)
            .WithMetadata("env", "prod")
            .Build()) with
        {
            KeyId = "key-v2",
            PreviousHash = "prior-hash"
        };
        var signedService = recService with { IntegrityHash = _hmac.ComputeHash(recService, "prior-hash") };

        conn.ScalarResults.Enqueue("prior-hash");
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(new[] { signedService }, isStringId: true, isStringDate: true));

        var from = DateTimeOffset.UtcNow.AddHours(-1);
        var until = DateTimeOffset.UtcNow;
        var resExt = await verifier.VerifyChainAsync("t-ver-ext", from, until);

        resExt.IsValid.Should().BeTrue();
        resExt.VerifiedCount.Should().Be(1);

        var predCmd = conn.ExecutedCommands[0];
        predCmd.CommandText.Should().Contain("SELECT integrity_hash");
        predCmd.CommandText.Should().Contain("FROM audit_records");
        predCmd.CommandText.Should().Contain("WHERE tenant_id = @TenantId");
        predCmd.CommandText.Should().Contain("AND occurred_at < @From");
        predCmd.CommandText.Should().Contain("ORDER BY occurred_at DESC, id DESC");
        predCmd.CommandText.Should().Contain("LIMIT 1;");

        var queryCmd = conn.ExecutedCommands[1];
        queryCmd.CommandText.Should().Contain("SELECT id AS Id");
        queryCmd.CommandText.Should().Contain("previous_hash AS PreviousHash,");
        queryCmd.CommandText.Should().Contain("execution_plane AS ExecutionPlane");
        queryCmd.CommandText.Should().Contain("organization_id AS OrganizationId");
        queryCmd.CommandText.Should().Contain("security_classification AS SecurityClassification");
        queryCmd.CommandText.Should().Contain("impersonator_type AS ImpersonatorType");
        queryCmd.CommandText.Should().Contain("impersonator_id AS ImpersonatorId");
        queryCmd.CommandText.Should().Contain("impersonator_name AS ImpersonatorName");
        queryCmd.CommandText.Should().Contain("impersonation_justification AS ImpersonationJustification");
        queryCmd.CommandText.Should().Contain("impersonation_ticket AS ImpersonationTicket");
        queryCmd.CommandText.Should().Contain("impersonation_session_id AS ImpersonationSessionId");
        queryCmd.CommandText.Should().Contain("metadata AS MetadataJson");
        queryCmd.CommandText.Should().Contain("key_id AS KeyId");
        queryCmd.CommandText.Should().Contain("ORDER BY occurred_at ASC, id ASC;");

        // Edge rows: null ImpersonatorType defaults to User; partial impersonation becomes null; whitespace MetadataJson ("   ") becomes null.
        var recDefaultImp = AuditRecordBuilder.Create()
            .WithTenant("t-ver-edge")
            .WithActor(AuditActorType.User, "u1")
            .WithImpersonation(new AuditImpersonation("imp-u", "Audit review", null, null, AuditActorType.User, null))
            .Build();
        var signedDefaultImp = recDefaultImp with { IntegrityHash = _hmac.ComputeHash(recDefaultImp, null), PreviousHash = null };

        var recNoImp1 = AuditRecordBuilder.Create().WithTenant("t-ver-edge").WithActor(AuditActorType.User, "u2").Build();
        var signedNoImp1 = recNoImp1 with { IntegrityHash = _hmac.ComputeHash(recNoImp1, signedDefaultImp.IntegrityHash), PreviousHash = signedDefaultImp.IntegrityHash };

        var recNoImp2 = AuditRecordBuilder.Create().WithTenant("t-ver-edge").WithActor(AuditActorType.User, "u3").Build();
        var signedNoImp2 = recNoImp2 with { IntegrityHash = _hmac.ComputeHash(recNoImp2, signedNoImp1.IntegrityHash), PreviousHash = signedNoImp1.IntegrityHash };

        var rows = new List<object?[]>
        {
            new object?[]
            {
                signedDefaultImp.Id.ToString("D"), signedDefaultImp.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                "t-ver-edge", signedDefaultImp.Context.Source,
                (byte)signedDefaultImp.Actor.Type, signedDefaultImp.Actor.Id, signedDefaultImp.Actor.DisplayName,
                signedDefaultImp.Action.Code, signedDefaultImp.Resource.Type, signedDefaultImp.Resource.Id, null, null,
                (byte)signedDefaultImp.Outcome, null, null, null, null, null, null, null, null,
                (byte)signedDefaultImp.Context.ExecutionPlane, signedDefaultImp.Context.OrganizationId, (byte)signedDefaultImp.SecurityClassification,
                null, "imp-u", null, "Audit review", null, null,
                "   ", null, signedDefaultImp.IntegrityHash, signedDefaultImp.PreviousHash
            },
            new object?[]
            {
                signedNoImp1.Id.ToString("D"), signedNoImp1.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                "t-ver-edge", signedNoImp1.Context.Source,
                (byte)signedNoImp1.Actor.Type, signedNoImp1.Actor.Id, signedNoImp1.Actor.DisplayName,
                signedNoImp1.Action.Code, signedNoImp1.Resource.Type, signedNoImp1.Resource.Id, null, null,
                (byte)signedNoImp1.Outcome, null, null, null, null, null, null, null, null,
                (byte)signedNoImp1.Context.ExecutionPlane, signedNoImp1.Context.OrganizationId, (byte)signedNoImp1.SecurityClassification,
                null, "imp-only", null, "   ", null, null,
                "{}", "[]", signedNoImp1.IntegrityHash, signedNoImp1.PreviousHash
            },
            new object?[]
            {
                signedNoImp2.Id.ToString("D"), signedNoImp2.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                "t-ver-edge", signedNoImp2.Context.Source,
                (byte)signedNoImp2.Actor.Type, signedNoImp2.Actor.Id, signedNoImp2.Actor.DisplayName,
                signedNoImp2.Action.Code, signedNoImp2.Resource.Type, signedNoImp2.Resource.Id, null, null,
                (byte)signedNoImp2.Outcome, null, null, null, null, null, null, null, null,
                (byte)signedNoImp2.Context.ExecutionPlane, signedNoImp2.Context.OrganizationId, (byte)signedNoImp2.SecurityClassification,
                null, null, null, "justification-only", null, null,
                null, null, signedNoImp2.IntegrityHash, signedNoImp2.PreviousHash
            }
        };

        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.ExtendedStandardColumns, rows));
        var resEdge = await verifier.VerifyChainAsync("t-ver-edge", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resEdge.IsValid.Should().BeTrue();
        resEdge.VerifiedCount.Should().Be(3);

        // Legacy IncludeExtendedSecurityColumns = false omits extended projection without "Stryker was here!".
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, new List<object?[]>()));
        var resLegacy = await verifier.VerifyChainAsync("t-ver-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resLegacy.IsValid.Should().BeTrue();

        var legacyCmd = conn.ExecutedCommands.Single();
        legacyCmd.CommandText.Should().MatchRegex(@"previous_hash AS PreviousHash\s+FROM");
        legacyCmd.CommandText.Should().NotContain("Stryker");
        legacyCmd.CommandText.Should().NotContain("execution_plane");
    }

    /// <summary>
    /// Verifies <see cref="SqliteAuditIntegrityVerifier"/> <c>OpenConnectionAsync</c> state checks
    /// and non-<see cref="System.Data.Common.DbConnection"/> streaming yield counts and tampering detection.
    /// </summary>
    [Fact]
    public async Task Verifier_OpenConnectionStateGuards_And_NonDbConnectionStreamingCounts()
    {
        // Already open DbConnection must NOT call OpenAsync again (OpenCount remains 1).
        var openDbConn = new FakeDbConnection();
        openDbConn.Open();
        openDbConn.OpenCount.Should().Be(1);
        var verifierOpen = new SqliteAuditIntegrityVerifier(new SqliteAuditStoreOptions { ConnectionFactory = () => openDbConn }, _hmac);
        openDbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(Array.Empty<AuditRecord>(), isStringId: true, isStringDate: true));
        await verifierOpen.VerifyChainAsync("t-open", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        openDbConn.OpenCount.Should().Be(1);

        // Closed DbConnection with EnforceOpenOnCreateCommand must call OpenAsync before executing commands.
        var closedDbConn = new FakeDbConnection { EnforceOpenOnCreateCommand = true };
        var verifierClosed = new SqliteAuditIntegrityVerifier(new SqliteAuditStoreOptions { ConnectionFactory = () => closedDbConn }, _hmac);
        closedDbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(Array.Empty<AuditRecord>(), isStringId: true, isStringDate: true));
        await verifierClosed.VerifyChainAsync("t-closed", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        closedDbConn.OpenCount.Should().Be(1);

        // Closed NonDbConnection with from > DateTimeOffset.MinValue (2 commands): OpenConnectionAsync opens once (OpenCalls == 1, CloseCalls == 0)
        // and yields both rows accurately.
        var nonDbInner = new FakeDbConnection();
        var nonDbWrapper = new TrackingNonDbConnection(nonDbInner, ConnectionState.Closed);
        var verifierNonDb = new SqliteAuditIntegrityVerifier(new SqliteAuditStoreOptions { ConnectionFactory = () => nonDbWrapper }, _hmac);

        var r1 = AuditRecordBuilder.BuildDefault("t-nondb", resourceId: "1");
        var h1 = _hmac.ComputeHash(r1, null);
        var s1 = r1 with { IntegrityHash = h1, PreviousHash = null };

        var r2 = AuditRecordBuilder.BuildDefault("t-nondb", resourceId: "2");
        var h2 = _hmac.ComputeHash(r2, h1);
        var s2 = r2 with { IntegrityHash = h2, PreviousHash = h1 };

        nonDbInner.ScalarResults.Enqueue(null);
        nonDbInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(new[] { s1, s2 }, isStringId: true, isStringDate: true));
        var nonDbRes = await verifierNonDb.VerifyChainAsync("t-nondb", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow);
        nonDbRes.IsValid.Should().BeTrue();
        nonDbRes.VerifiedCount.Should().Be(2);
        nonDbWrapper.OpenCalls.Should().Be(1);
        nonDbWrapper.CloseCalls.Should().Be(0);

        // Tampered record on NonDbConnection path returns invalid with VerifiedCount == 1.
        nonDbInner.Open();
        nonDbWrapper = new TrackingNonDbConnection(nonDbInner, ConnectionState.Open);
        verifierNonDb = new SqliteAuditIntegrityVerifier(new SqliteAuditStoreOptions { ConnectionFactory = () => nonDbWrapper }, _hmac);
        var tampered = s1 with { Action = AuditAction.Delete };
        nonDbInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(new[] { tampered }, isStringId: true, isStringDate: true));
        var tamperRes = await verifierNonDb.VerifyChainAsync("t-nondb", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        tamperRes.IsValid.Should().BeFalse();
        tamperRes.VerifiedCount.Should().Be(1);
        tamperRes.FirstFailedRecordId.Should().Be(tampered.Id);
    }

    /// <summary>
    /// Verifies <see cref="SqliteAuditStore"/> <c>transaction is null</c> vs <c>not null</c> branches
    /// and local transaction commits for single and batch appends.
    /// </summary>
    [Fact]
    public async Task Store_TransactionalBranches_NullVsEnlisted_And_CommitAssertions()
    {
        var conn = new FakeDbConnection();
        var store = new SqliteAuditStore(new SqliteAuditStoreOptions { ConnectionFactory = () => conn });
        var rec = AuditRecordBuilder.BuildDefault("t-tx");

        // 1. AppendAsync(rec, conn, transaction: null) -> creates and commits localTx, command enlisted in localTx.
        await store.AppendAsync(rec, conn, transaction: null);
        conn.CreatedTransactions.Should().HaveCount(1);
        conn.CreatedTransactions[0].Committed.Should().BeTrue();
        conn.ExecutedCommands[^1].Transaction.Should().BeSameAs(conn.CreatedTransactions[0]);

        // 2. AppendAsync(rec, conn, outerTx) -> does NOT create a new transaction and does NOT commit outerTx.
        conn.CreatedTransactions.Clear();
        conn.ExecutedCommands.Clear();
        using var outerTx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, outerTx);
        conn.CreatedTransactions.Should().HaveCount(1);
        ((FakeDbTransaction)outerTx).Committed.Should().BeFalse();
        conn.ExecutedCommands[^1].Transaction.Should().BeSameAs(outerTx);

        // 3. AppendBatchAsync([rec]) -> creates and commits transaction.
        conn.CreatedTransactions.Clear();
        await store.AppendBatchAsync(new[] { rec });
        conn.CreatedTransactions.Should().HaveCount(1);
        conn.CreatedTransactions[0].Committed.Should().BeTrue();

        // 4. AppendBatchAsync([rec], conn, transaction: null) -> creates and commits localTx.
        conn.CreatedTransactions.Clear();
        conn.ExecutedCommands.Clear();
        await store.AppendBatchAsync(new[] { rec }, conn, transaction: null);
        conn.CreatedTransactions.Should().HaveCount(1);
        conn.CreatedTransactions[0].Committed.Should().BeTrue();
        conn.ExecutedCommands[^1].Transaction.Should().BeSameAs(conn.CreatedTransactions[0]);

        // 5. AppendBatchAsync([rec], conn, outerTx2) -> uses outerTx2 without committing or creating a new tx.
        conn.CreatedTransactions.Clear();
        conn.ExecutedCommands.Clear();
        using var outerTx2 = conn.BeginTransaction();
        await store.AppendBatchAsync(new[] { rec }, conn, outerTx2);
        conn.CreatedTransactions.Should().HaveCount(1);
        ((FakeDbTransaction)outerTx2).Committed.Should().BeFalse();
        conn.ExecutedCommands[^1].Transaction.Should().BeSameAs(outerTx2);
    }

    /// <summary>
    /// Verifies <see cref="SqliteAuditStore"/> argument validation exception messages and
    /// <c>SanitizeAndValidateBatchAsync</c> null/tenant guards with and without a sensitivity pipeline.
    /// </summary>
    [Fact]
    public async Task Store_ValidationGuards_ExactMessages_And_BatchValidationBranches()
    {
        var conn = new FakeDbConnection();
        var storeNoPipeline = new SqliteAuditStore(new SqliteAuditStoreOptions { ConnectionFactory = () => conn });

        var fromAfterTo = await ((Func<Task>)(async () => await storeNoPipeline.QueryAsync(new AuditQuery
        {
            TenantId = "t-val",
            From = DateTimeOffset.UtcNow,
            To = DateTimeOffset.UtcNow.AddMinutes(-5)
        }))).Should().ThrowAsync<ArgumentException>();
        fromAfterTo.Which.Message.Should().StartWith("Query From timestamp cannot be later than To timestamp.");
        fromAfterTo.Which.ParamName.Should().Be("query");

        var badCursor = await ((Func<Task>)(async () => await storeNoPipeline.QueryAsync(new AuditQuery
        {
            TenantId = "t-val",
            ContinuationToken = "not-a-valid-cursor"
        }))).Should().ThrowAsync<ArgumentException>();
        badCursor.Which.Message.Should().StartWith("Invalid continuation token.");
        badCursor.Which.ParamName.Should().Be("query");

        var invalidCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var invalidTenantRecord = AuditRecordBuilder.BuildDefault("t-val") with { Context = invalidCtx };

        var badTenantAppend = await ((Func<Task>)(async () => await storeNoPipeline.AppendAsync(invalidTenantRecord)))
            .Should().ThrowAsync<ArgumentException>();
        badTenantAppend.Which.Message.Should().StartWith("TenantId cannot be default or whitespace.");

        // Without pipeline: invalid tenant at index 0 throws ArgumentException.
        var badBatchFirstTenant = await ((Func<Task>)(async () => await storeNoPipeline.AppendBatchAsync(new[] { invalidTenantRecord })))
            .Should().ThrowAsync<ArgumentException>();
        badBatchFirstTenant.Which.Message.Should().StartWith("TenantId cannot be default or whitespace.");

        // Without pipeline: null element at index 1 throws ArgumentNullException.
        var validRec = AuditRecordBuilder.BuildDefault("t-val");
        var nullAtOne = await ((Func<Task>)(async () => await storeNoPipeline.AppendBatchAsync(new AuditRecord[] { validRec, null! })))
            .Should().ThrowAsync<ArgumentNullException>();
        nullAtOne.Which.ParamName.Should().Be("records");

        // With pass-through pipeline: null element at index 0 throws ArgumentNullException.
        var storeWithPipeline = new SqliteAuditStore(
            new SqliteAuditStoreOptions { ConnectionFactory = () => conn },
            new PassThroughSensitivityPipeline());
        var nullAtZeroWithPipeline = await ((Func<Task>)(async () => await storeWithPipeline.AppendBatchAsync(new AuditRecord[] { null! })))
            .Should().ThrowAsync<ArgumentNullException>();
        nullAtZeroWithPipeline.Which.ParamName.Should().Be("records");
    }

    /// <summary>
    /// Verifies <see cref="SqliteAuditStore.AppendAsync"/> binds all 34 parameters (including
    /// <c>IdempotencyKey</c>, extended security, impersonation, and metadata JSON) and legacy insert SQL.
    /// </summary>
    [Fact]
    public async Task Store_AppendAsync_BindsAll34Parameters_MetadataJson_And_LegacyInsertSql()
    {
        var conn = new FakeDbConnection();
        var options = new SqliteAuditStoreOptions { ConnectionFactory = () => conn };
        var store = new SqliteAuditStore(options);

        var id = Guid.NewGuid();
        var occurredAt = DateTimeOffset.UtcNow;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "prod",
            ["region"] = "eu-west-1"
        };
        var impersonation = new AuditImpersonation(
            ImpersonatorId: "imp-svc-1",
            Justification: "Emergency support",
            TicketReference: "TKT-888",
            SessionId: "SESS-888",
            ImpersonatorType: AuditActorType.Service,
            ImpersonatorDisplayName: "Support Service");

        var fullRecord = new AuditRecord
        {
            Id = id,
            OccurredAt = occurredAt,
            Actor = new AuditActor(AuditActorType.User, "usr-888", "Target Name"),
            Action = new AuditAction("Policy.Update"),
            Resource = new AuditResource("Policy", "pol-888", "Account", "acct-888"),
            Outcome = AuditOutcome.Failure,
            ErrorCode = "ERR_888",
            Changes = new[] { new AuditChange("Tier", "Free", "Enterprise", false) },
            Context = new AuditContext(
                TenantId: "tenant-all",
                Source: "PolicyService",
                CorrelationId: "corr-888",
                CausationId: "caus-888",
                RequestId: "req-888",
                IpAddress: "10.20.30.40",
                UserAgent: "Agent/8.0",
                IdempotencyKey: "idem-888",
                Metadata: metadata)
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-888"
            },
            IntegrityHash = "ih-888",
            PreviousHash = "ph-888",
            KeyId = "key-888",
            Impersonation = impersonation,
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        };

        await store.AppendAsync(fullRecord);

        var insertCmd = conn.ExecutedCommands.Single();
        insertCmd.Parameters["Id"].Value.Should().Be(id.ToString());
        insertCmd.Parameters["OccurredAt"].Value.Should().Be(occurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        insertCmd.Parameters["TenantId"].Value.Should().Be("tenant-all");
        insertCmd.Parameters["Source"].Value.Should().Be("PolicyService");
        insertCmd.Parameters["ActorType"].Value.Should().Be((byte)AuditActorType.User);
        insertCmd.Parameters["ActorId"].Value.Should().Be("usr-888");
        insertCmd.Parameters["ActorName"].Value.Should().Be("Target Name");
        insertCmd.Parameters["ActionCode"].Value.Should().Be("Policy.Update");
        insertCmd.Parameters["ResourceType"].Value.Should().Be("Policy");
        insertCmd.Parameters["ResourceId"].Value.Should().Be("pol-888");
        insertCmd.Parameters["AggregateType"].Value.Should().Be("Account");
        insertCmd.Parameters["AggregateId"].Value.Should().Be("acct-888");
        insertCmd.Parameters["Outcome"].Value.Should().Be((byte)AuditOutcome.Failure);
        insertCmd.Parameters["ErrorCode"].Value.Should().Be("ERR_888");
        insertCmd.Parameters["CorrelationId"].Value.Should().Be("corr-888");
        insertCmd.Parameters["CausationId"].Value.Should().Be("caus-888");
        insertCmd.Parameters["RequestId"].Value.Should().Be("req-888");
        insertCmd.Parameters["IpAddress"].Value.Should().Be("10.20.30.40");
        insertCmd.Parameters["UserAgent"].Value.Should().Be("Agent/8.0");
        insertCmd.Parameters["IdempotencyKey"].Value.Should().Be("idem-888");
        insertCmd.Parameters["IntegrityHash"].Value.Should().Be("ih-888");
        insertCmd.Parameters["PreviousHash"].Value.Should().Be("ph-888");

        insertCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        insertCmd.Parameters["OrganizationId"].Value.Should().Be("org-888");
        insertCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);
        insertCmd.Parameters["ImpersonatorType"].Value.Should().Be((byte)AuditActorType.Service);
        insertCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-svc-1");
        insertCmd.Parameters["ImpersonatorName"].Value.Should().Be("Support Service");
        insertCmd.Parameters["ImpersonationJustification"].Value.Should().Be("Emergency support");
        insertCmd.Parameters["ImpersonationTicket"].Value.Should().Be("TKT-888");
        insertCmd.Parameters["ImpersonationSessionId"].Value.Should().Be("SESS-888");
        insertCmd.Parameters["KeyId"].Value.Should().Be("key-888");

        var metaJson = insertCmd.Parameters["Metadata"].Value.Should().BeOfType<string>().Subject;
        using var doc = JsonDocument.Parse(metaJson);
        doc.RootElement.GetProperty("env").GetString().Should().Be("prod");
        doc.RootElement.GetProperty("region").GetString().Should().Be("eu-west-1");

        // Null impersonation sets ImpersonatorType parameter to DBNull.Value.
        conn.ExecutedCommands.Clear();
        await store.AppendAsync(AuditRecordBuilder.BuildDefault("tenant-plain"));
        conn.ExecutedCommands.Single().Parameters["ImpersonatorType"].Value.Should().Be(DBNull.Value);

        // Legacy IncludeExtendedSecurityColumns = false emits complete v2.0 INSERT SQL.
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        await store.AppendAsync(AuditRecordBuilder.BuildDefault("tenant-leg"));
        var legInsert = conn.ExecutedCommands.Single();
        legInsert.CommandText.Should().Contain("INSERT INTO audit_records (");
        legInsert.CommandText.Should().Contain("integrity_hash, previous_hash");
        legInsert.CommandText.Should().NotContain("execution_plane");
    }

    /// <summary>
    /// Verifies <see cref="SqliteAuditStore.QueryAsync"/> ascending sort SQL, extended filter parameter
    /// values, <c>COUNT(*)</c> <c>AND</c> joins, full row reconstruction, whitespace metadata, and legacy projection.
    /// </summary>
    [Fact]
    public async Task Store_QueryAsync_Ascending_ExtendedParameters_FullRowReconstruction_And_LegacyProjection()
    {
        var conn = new FakeDbConnection();
        var options = new SqliteAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var store = new SqliteAuditStore(options);

        var rowId = Guid.NewGuid();
        var rowTime = DateTimeOffset.UtcNow;
        var fullRowRecord = new AuditRecord
        {
            Id = rowId,
            OccurredAt = rowTime,
            Actor = new AuditActor(AuditActorType.User, "u-row", "Row User"),
            Action = new AuditAction("Doc.Export"),
            Resource = new AuditResource("Document", "doc-row", "Folder", "fld-row"),
            Outcome = AuditOutcome.Failure,
            ErrorCode = "ERR_ROW",
            Changes = new[] { new AuditChange("State", "Draft", "Exported", false) },
            Context = new AuditContext(
                TenantId: "t-query-full",
                Source: "ExportSvc",
                CorrelationId: "corr-row",
                CausationId: "caus-row",
                RequestId: "req-row",
                IpAddress: "172.16.0.5",
                UserAgent: "Exporter/1.2",
                IdempotencyKey: "idem-row",
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["env"] = "prod" })
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-row"
            },
            IntegrityHash = "hash-row",
            PreviousHash = "prev-row",
            KeyId = "key-row",
            Impersonation = new AuditImpersonation(
                ImpersonatorId: "imp-svc",
                Justification: "Ops audit",
                TicketReference: "TKT-ROW",
                SessionId: "SESS-ROW",
                ImpersonatorType: AuditActorType.Service,
                ImpersonatorDisplayName: "Ops Bot"),
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        };

        conn.ScalarResults.Enqueue(1L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(new[] { fullRowRecord }, isStringId: true, isStringDate: true));

        var result = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-query-full",
            From = rowTime.AddHours(-1),
            To = rowTime.AddHours(1),
            ActorId = "u-row",
            ActionCode = "Doc.Export",
            ResourceType = "Document",
            ResourceId = "doc-row",
            Outcome = AuditOutcome.Failure,
            CorrelationId = "corr-row",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-row",
            ImpersonatorId = "imp-svc",
            SecurityClassification = AuditSecurityClassification.PrivilegedControl,
            SortDirection = AuditSortDirection.Ascending,
            IncludeTotalCount = true,
            PageSize = 10
        });

        result.TotalCount.Should().Be(1L);
        result.Records.Should().HaveCount(1);

        var countCmd = conn.ExecutedCommands[0];
        countCmd.CommandText.Should().Contain("tenant_id = @TenantId AND occurred_at >= @MinDate AND ");
        countCmd.CommandText.Should().Contain(" AND execution_plane = @ExecutionPlane AND organization_id = @OrganizationId AND impersonator_id = @ImpersonatorId AND security_classification = @SecurityClassification");

        var selectCmd = conn.ExecutedCommands[1];
        selectCmd.CommandText.Should().Contain("previous_hash AS PreviousHash,");
        selectCmd.CommandText.Should().Contain("execution_plane AS ExecutionPlane");
        selectCmd.CommandText.Should().Contain("key_id AS KeyId");
        selectCmd.CommandText.Should().Contain("ORDER BY occurred_at ASC, id ASC");
        selectCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        selectCmd.Parameters["OrganizationId"].Value.Should().Be("org-row");
        selectCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-svc");
        selectCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);

        var mapped = result.Records[0];
        mapped.Id.Should().Be(rowId);
        mapped.Context.TenantId.Value.Should().Be("t-query-full");
        mapped.Context.Source.Should().Be("ExportSvc");
        mapped.Context.CorrelationId.Should().Be("corr-row");
        mapped.Context.CausationId.Should().Be("caus-row");
        mapped.Context.RequestId.Should().Be("req-row");
        mapped.Context.IpAddress.Should().Be("172.16.0.5");
        mapped.Context.UserAgent.Should().Be("Exporter/1.2");
        mapped.Context.IdempotencyKey.Should().Be("idem-row");
        mapped.Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Control);
        mapped.Context.OrganizationId.Should().Be("org-row");
        mapped.Context.Metadata.Should().NotBeNull();
        mapped.Context.Metadata!["env"].Should().Be("prod");
        mapped.SecurityClassification.Should().Be(AuditSecurityClassification.PrivilegedControl);
        mapped.KeyId.Should().Be("key-row");
        mapped.Impersonation.Should().NotBeNull();
        mapped.Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);
        mapped.Impersonation.ImpersonatorId.Should().Be("imp-svc");
        mapped.Impersonation.ImpersonatorDisplayName.Should().Be("Ops Bot");
        mapped.Impersonation.Justification.Should().Be("Ops audit");
        mapped.Impersonation.TicketReference.Should().Be("TKT-ROW");
        mapped.Impersonation.SessionId.Should().Be("SESS-ROW");
        mapped.Resource.AggregateType.Should().Be("Folder");
        mapped.Resource.AggregateId.Should().Be("fld-row");
        mapped.ErrorCode.Should().Be("ERR_ROW");

        // Whitespace MetadataJson ("   ") deserializes to null.
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            new List<object?[]>
            {
                new object?[]
                {
                    Guid.NewGuid().ToString("D"), DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    "t-ws", "Src", (byte)1, "a1", null,
                    "READ", "Doc", "1", null, null, (byte)1, null, null, null, null, null, null, null, null,
                    (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
                    null, null, null, null, null, null, "   ", null, null, null
                }
            }));
        var wsRes = await store.QueryAsync(new AuditQuery { TenantId = "t-ws" });
        wsRes.Records[0].Context.Metadata.Should().BeNull();

        // Legacy IncludeExtendedSecurityColumns = false omits extended projection without "Stryker was here!".
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, new List<object?[]>()));
        await store.QueryAsync(new AuditQuery { TenantId = "t-leg" });
        var legSelect = conn.ExecutedCommands.Single();
        legSelect.CommandText.Should().MatchRegex(@"previous_hash AS PreviousHash\s+FROM");
        legSelect.CommandText.Should().NotContain("Stryker");
    }

    /// <summary>
    /// End-to-end verification against a real in-memory <see cref="SqliteConnection"/> database
    /// exercising real SQL execution, transactional commit/rollback, keyset pagination, extended filters,
    /// and chain verification with predecessor lookup.
    /// </summary>
    [Fact]
    public async Task RealInMemorySqlite_StoreAndVerifier_EndToEnd()
    {
        var dbName = "AuditRound2_" + Guid.NewGuid().ToString("N");
        var connectionString = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();

        using (var initCmd = keepAlive.CreateCommand())
        {
            initCmd.CommandText = """
                CREATE TABLE audit_records (
                    id TEXT NOT NULL,
                    occurred_at TEXT NOT NULL,
                    tenant_id TEXT NOT NULL,
                    source TEXT NOT NULL,
                    actor_type INTEGER NOT NULL,
                    actor_id TEXT NOT NULL,
                    actor_name TEXT NULL,
                    action_code TEXT NOT NULL,
                    resource_type TEXT NOT NULL,
                    resource_id TEXT NOT NULL,
                    aggregate_type TEXT NULL,
                    aggregate_id TEXT NULL,
                    outcome INTEGER NOT NULL,
                    error_code TEXT NULL,
                    correlation_id TEXT NULL,
                    causation_id TEXT NULL,
                    request_id TEXT NULL,
                    ip_address TEXT NULL,
                    user_agent TEXT NULL,
                    idempotency_key TEXT NULL,
                    execution_plane INTEGER NOT NULL DEFAULT 0,
                    organization_id TEXT NULL,
                    security_classification INTEGER NOT NULL DEFAULT 0,
                    impersonator_type INTEGER NULL,
                    impersonator_id TEXT NULL,
                    impersonator_name TEXT NULL,
                    impersonation_justification TEXT NULL,
                    impersonation_ticket TEXT NULL,
                    impersonation_session_id TEXT NULL,
                    metadata TEXT NULL,
                    changes TEXT NULL,
                    integrity_hash TEXT NULL,
                    previous_hash TEXT NULL,
                    key_id TEXT NULL,
                    PRIMARY KEY (occurred_at ASC, id ASC)
                );
                """;
            await initCmd.ExecuteNonQueryAsync();
        }

        var options = new SqliteAuditStoreOptions
        {
            ConnectionFactory = () => new SqliteConnection(connectionString)
        };
        var store = new SqliteAuditStore(options);
        var verifier = new SqliteAuditIntegrityVerifier(options, _hmac);

        var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var r1Base = AuditRecordBuilder.Create()
            .WithTenant("t-real")
            .WithOccurredAt(t0)
            .WithActor(AuditActorType.User, "u1", "Alice")
            .WithAction(AuditAction.Create)
            .WithResource("Order", "o-1", "Acct", "a-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-real")
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .WithImpersonation(new AuditImpersonation("imp-real", "Support case", "TKT-1", "S-1", AuditActorType.Service, "Svc"))
            .WithMetadata("trace", "t1")
            .AddChange("Status", "New", "Open")
            .Build() with
        { KeyId = "k1" };
        var r1 = r1Base with { IntegrityHash = _hmac.ComputeHash(r1Base, null), PreviousHash = null };

        var r2Base = AuditRecordBuilder.Create()
            .WithTenant("t-real")
            .WithOccurredAt(t0.AddMinutes(1))
            .WithActor(AuditActorType.User, "u1", "Alice")
            .WithAction(AuditAction.Update)
            .WithResource("Order", "o-2")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-real")
            .Build();
        var r2 = r2Base with { IntegrityHash = _hmac.ComputeHash(r2Base, r1.IntegrityHash), PreviousHash = r1.IntegrityHash };

        await store.AppendAsync(r1);

        // Enlisted transaction rollback must NOT persist the record.
        using (var txConn = new SqliteConnection(connectionString))
        {
            await txConn.OpenAsync();
            using var rollbackTx = txConn.BeginTransaction();
            var rolledBackRec = AuditRecordBuilder.BuildDefault("t-real", resourceId: "rolled-back");
            await store.AppendAsync(rolledBackRec, txConn, rollbackTx);
            rollbackTx.Rollback();
        }

        // Enlisted transaction commit via AppendBatchAsync persists r2.
        using (var txConn2 = new SqliteConnection(connectionString))
        {
            await txConn2.OpenAsync();
            using var commitTx = txConn2.BeginTransaction();
            await store.AppendBatchAsync(new[] { r2 }, txConn2, commitTx);
            commitTx.Commit();
        }

        // Query ASC with extended filters and pagination.
        var page1 = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-real",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-real",
            SortDirection = AuditSortDirection.Ascending,
            IncludeTotalCount = true,
            PageSize = 1
        });
        page1.TotalCount.Should().Be(2);
        page1.HasMore.Should().BeTrue();
        page1.Records[0].Id.Should().Be(r1.Id);
        page1.Records[0].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);
        page1.Records[0].Context.Metadata!["trace"].Should().Be("t1");

        var page2 = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-real",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-real",
            SortDirection = AuditSortDirection.Ascending,
            ContinuationToken = page1.NextPageToken,
            PageSize = 1
        });
        page2.HasMore.Should().BeFalse();
        page2.Records[0].Id.Should().Be(r2.Id);

        // Query DESC returns r2 first.
        var descPage = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-real",
            SortDirection = AuditSortDirection.Descending,
            PageSize = 2
        });
        descPage.Records.Select(x => x.Id).Should().ContainInOrder(r2.Id, r1.Id);

        // Verify full chain and sub-window with predecessor lookup.
        var fullVerify = await verifier.VerifyChainAsync("t-real", DateTimeOffset.MinValue, t0.AddMinutes(5));
        fullVerify.IsValid.Should().BeTrue();
        fullVerify.VerifiedCount.Should().Be(2);

        var subVerify = await verifier.VerifyChainAsync("t-real", t0.AddSeconds(30), t0.AddMinutes(5));
        subVerify.IsValid.Should().BeTrue();
        subVerify.VerifiedCount.Should().Be(1);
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

    private sealed class OtherDummyAuditStore : IAuditStore
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false, null));
    }

    private sealed class PassThroughSensitivityPipeline : IAuditSensitivityPipeline
    {
        public ValueTask<AuditRecord> SanitizeAsync(AuditRecord record, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(record);

        public ValueTask<IReadOnlyList<AuditChange>?> ApplyAsync(IReadOnlyList<AuditChange>? changes, string tenantId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(changes);
    }

    private sealed class TrackingNonDbConnection(FakeDbConnection inner, ConnectionState initialState) : IDbConnection
    {
        private ConnectionState _state = initialState;

        public int OpenCalls { get; private set; }
        public int CloseCalls { get; private set; }

        [AllowNull]
        public string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value ?? string.Empty;
        }

        public int ConnectionTimeout => inner.ConnectionTimeout;
        public string Database => inner.Database;
        public ConnectionState State => _state;

        public IDbTransaction BeginTransaction() => inner.BeginTransaction();
        public IDbTransaction BeginTransaction(IsolationLevel il) => inner.BeginTransaction(il);
        public void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public void Close()
        {
            CloseCalls++;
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

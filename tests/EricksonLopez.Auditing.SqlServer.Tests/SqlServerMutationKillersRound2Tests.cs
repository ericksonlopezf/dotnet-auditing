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
using EricksonLopez.Auditing.SqlServer;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.SqlServer.Tests;

public sealed class SqlServerMutationKillersRound2Tests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    /// <summary>
    /// Verifies <see cref="SqlServerAuditExtensions.UseSqlServer"/> DI registration idempotency
    /// and all branches of <c>HasStoreRegistration</c>.
    /// </summary>
    [Fact]
    public void Extensions_UseSqlServer_RepeatedCalls_And_HasStoreRegistrationBranches()
    {
        // Calling UseSqlServer twice on AddAuditing() remains valid and resolves SQL Server services.
        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton(_hmac);
        var builder = services.AddAuditing();

        builder.UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection())
               .UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection());

        using (var sp = services.BuildServiceProvider())
        {
            sp.GetRequiredService<IAuditStore>().Should().BeOfType<SqlServerAuditStore>();
            sp.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<SqlServerAuditIntegrityVerifier>();
        }

        // Case 1: SqlServerAuditStore registered at index 0 -> HasStoreRegistration finds index 0 and skips duplicate.
        var atZeroServices = new ServiceCollection();
        atZeroServices.AddSingleton<IAuditStore, SqlServerAuditStore>();
        atZeroServices.AddSingleton(_hmac);
        var atZeroBuilder = new StubAuditBuilder(atZeroServices, returnSelf: true);
        atZeroBuilder.UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection());
        atZeroServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // Case 2: IAuditStore registered via ImplementationFactory at index 0 -> skips duplicate.
        var factoryAtZeroServices = new ServiceCollection();
        factoryAtZeroServices.AddSingleton<IAuditStore>(sp => new SqlServerAuditStore(sp.GetRequiredService<SqlServerAuditStoreOptions>()));
        factoryAtZeroServices.AddSingleton(_hmac);
        var factoryAtZeroBuilder = new StubAuditBuilder(factoryAtZeroServices, returnSelf: true);
        factoryAtZeroBuilder.UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection());
        factoryAtZeroServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // Case 3: Non-IAuditStore service with ImplementationFactory must NOT satisfy HasStoreRegistration.
        var unrelatedFactoryServices = new ServiceCollection();
        unrelatedFactoryServices.AddSingleton<string>(_ => "unrelated");
        unrelatedFactoryServices.AddSingleton(_hmac);
        var unrelatedBuilder = new StubAuditBuilder(unrelatedFactoryServices, returnSelf: true);
        unrelatedBuilder.UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection());
        unrelatedFactoryServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // Case 4: Different IAuditStore ImplementationType (and null ImplementationFactory) must still register SqlServerAuditStore.
        var otherStoreServices = new ServiceCollection();
        otherStoreServices.AddSingleton<IAuditStore, OtherDummyAuditStore>();
        otherStoreServices.AddSingleton(_hmac);
        var otherStoreBuilder = new StubAuditBuilder(otherStoreServices, returnSelf: true);
        otherStoreBuilder.UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection());
        otherStoreServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(2);
        using var spOther = otherStoreServices.BuildServiceProvider();
        spOther.GetRequiredService<IAuditStore>().Should().BeOfType<SqlServerAuditStore>();
    }

    /// <summary>
    /// Verifies <see cref="SqlServerAuditIntegrityVerifier"/> extended projection SQL, legacy SQL,
    /// predecessor queries, impersonation branches, and whitespace metadata handling.
    /// </summary>
    [Fact]
    public async Task Verifier_ExtendedSql_LegacySql_ImpersonationBranches_And_WhitespaceMetadata()
    {
        var conn = new FakeDbConnection();
        var options = new SqlServerAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var verifier = new SqlServerAuditIntegrityVerifier(options, _hmac);

        // 1. Impersonation with non-User ImpersonatorType (Service), full fields, and predecessor lookup.
        var impService = new AuditImpersonation(
            ImpersonatorId: "svc-imp-1",
            Justification: "Automated key rotation",
            TicketReference: "TKT-900",
            SessionId: "SESS-900",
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
            .WithOrganizationId("org-900")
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
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signedService));

        var from = DateTimeOffset.UtcNow.AddHours(-1);
        var until = DateTimeOffset.UtcNow;
        var resExt = await verifier.VerifyChainAsync("t-ver-ext", from, until);

        resExt.IsValid.Should().BeTrue();
        resExt.VerifiedCount.Should().Be(1);

        var predCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("SELECT TOP 1 [integrity_hash]"));
        predCmd.CommandText.Should().Contain("[occurred_at] < @From");

        var queryCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("SELECT [id] AS [Id]"));
        queryCmd.CommandText.Should().Contain("[previous_hash] AS [PreviousHash],");
        queryCmd.CommandText.Should().Contain("[execution_plane] AS [ExecutionPlane]");
        queryCmd.CommandText.Should().Contain("[organization_id] AS [OrganizationId]");
        queryCmd.CommandText.Should().Contain("[security_classification] AS [SecurityClassification]");
        queryCmd.CommandText.Should().Contain("[impersonator_type] AS [ImpersonatorType]");
        queryCmd.CommandText.Should().Contain("[impersonator_id] AS [ImpersonatorId]");
        queryCmd.CommandText.Should().Contain("[impersonator_name] AS [ImpersonatorName]");
        queryCmd.CommandText.Should().Contain("[impersonation_justification] AS [ImpersonationJustification]");
        queryCmd.CommandText.Should().Contain("[impersonation_ticket] AS [ImpersonationTicket]");
        queryCmd.CommandText.Should().Contain("[impersonation_session_id] AS [ImpersonationSessionId]");
        queryCmd.CommandText.Should().Contain("[metadata] AS [MetadataJson]");
        queryCmd.CommandText.Should().Contain("[key_id] AS [KeyId]");

        // 2. Row with null ImpersonatorType defaults to AuditActorType.User; partial impersonation rows become null;
        //    whitespace MetadataJson ("   ") parses to null.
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
                signedDefaultImp.Id, signedDefaultImp.OccurredAt.UtcDateTime, "t-ver-edge", signedDefaultImp.Context.Source,
                (byte)signedDefaultImp.Actor.Type, signedDefaultImp.Actor.Id, signedDefaultImp.Actor.DisplayName,
                signedDefaultImp.Action.Code, signedDefaultImp.Resource.Type, signedDefaultImp.Resource.Id, null, null,
                (byte)signedDefaultImp.Outcome, null, null, null, null, null, null, null, null,
                (byte)signedDefaultImp.Context.ExecutionPlane, signedDefaultImp.Context.OrganizationId, (byte)signedDefaultImp.SecurityClassification,
                null, "imp-u", null, "Audit review", null, null,
                "   ", null, signedDefaultImp.IntegrityHash, signedDefaultImp.PreviousHash
            },
            new object?[]
            {
                signedNoImp1.Id, signedNoImp1.OccurredAt.UtcDateTime, "t-ver-edge", signedNoImp1.Context.Source,
                (byte)signedNoImp1.Actor.Type, signedNoImp1.Actor.Id, signedNoImp1.Actor.DisplayName,
                signedNoImp1.Action.Code, signedNoImp1.Resource.Type, signedNoImp1.Resource.Id, null, null,
                (byte)signedNoImp1.Outcome, null, null, null, null, null, null, null, null,
                (byte)signedNoImp1.Context.ExecutionPlane, signedNoImp1.Context.OrganizationId, (byte)signedNoImp1.SecurityClassification,
                null, "imp-only", null, "   ", null, null,
                "{}", "[]", signedNoImp1.IntegrityHash, signedNoImp1.PreviousHash
            },
            new object?[]
            {
                signedNoImp2.Id, signedNoImp2.OccurredAt.UtcDateTime, "t-ver-edge", signedNoImp2.Context.Source,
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

        // 3. IncludeExtendedSecurityColumns = false omits extended columns cleanly without "Stryker was here!".
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, new List<object?[]>()));
        var resLegacy = await verifier.VerifyChainAsync("t-ver-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resLegacy.IsValid.Should().BeTrue();

        var legacyCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("SELECT [id] AS [Id]"));
        legacyCmd.CommandText.Should().MatchRegex(@"\[previous_hash\] AS \[PreviousHash\]\s+FROM");
        legacyCmd.CommandText.Should().NotContain("Stryker");
        legacyCmd.CommandText.Should().NotContain("[execution_plane]");
    }

    /// <summary>
    /// Verifies <see cref="SqlServerAuditIntegrityVerifier"/> non-<see cref="System.Data.Common.DbConnection"/>
    /// row streaming counts, tampering detection, and closed-connection <c>ClearRlsContextAsync</c> guard.
    /// </summary>
    [Fact]
    public async Task Verifier_NonDbConnection_StreamingYieldCount_And_ClosedClearRlsGuard()
    {
        var inner = new FakeDbConnection();
        inner.Open();
        var wrapper = new TrackingNonDbConnection(inner, ConnectionState.Open);
        var verifier = new SqlServerAuditIntegrityVerifier(new SqlServerAuditStoreOptions { ConnectionFactory = () => wrapper }, _hmac);

        var r1 = AuditRecordBuilder.BuildDefault("t-nondb-ver", resourceId: "1");
        var h1 = _hmac.ComputeHash(r1, null);
        var s1 = r1 with { IntegrityHash = h1, PreviousHash = null };

        var r2 = AuditRecordBuilder.BuildDefault("t-nondb-ver", resourceId: "2");
        var h2 = _hmac.ComputeHash(r2, h1);
        var s2 = r2 with { IntegrityHash = h2, PreviousHash = h1 };

        inner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(s1, s2));
        var validRes = await verifier.VerifyChainAsync("t-nondb-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        validRes.IsValid.Should().BeTrue();
        validRes.VerifiedCount.Should().Be(2);

        // Tampered record on NonDbConnection path returns invalid with count == 1.
        var tampered = s1 with { Action = AuditAction.Delete };
        inner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(tampered));
        var tamperRes = await verifier.VerifyChainAsync("t-nondb-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        tamperRes.IsValid.Should().BeFalse();
        tamperRes.VerifiedCount.Should().Be(1);
        tamperRes.FirstFailedRecordId.Should().Be(tampered.Id);

        // Closed connection when entering finally ClearRlsContextAsync must return early without CreateCommand().
        var closeInner = new FakeDbConnection();
        closeInner.Open();
        var closeWrapper = new TrackingNonDbConnection(closeInner, ConnectionState.Open);
        closeInner.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("FROM [audit].[records]"))
            {
                closeWrapper.Close();
                return new FakeDbException("query-failed");
            }
            return null;
        };

        var closeVerifier = new SqlServerAuditIntegrityVerifier(new SqlServerAuditStoreOptions { ConnectionFactory = () => closeWrapper }, _hmac);
        var ex = await ((Func<Task>)(async () => await closeVerifier.VerifyChainAsync("t-close", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<FakeDbException>();
        ex.Which.Message.Should().Be("query-failed");
        closeWrapper.ClosedCreateCommandCalls.Should().Be(0);
    }

    /// <summary>
    /// Verifies <see cref="SqlServerAuditStore"/> transaction commits, session context save/restore SQL,
    /// and closed-connection guards in <c>RestoreRlsContextAsync</c> and <c>ClearRlsContextAsync</c>.
    /// </summary>
    [Fact]
    public async Task Store_TransactionCommits_SessionContextSql_And_ClosedCleanupGuards()
    {
        var conn = new FakeDbConnection();
        var store = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => conn });
        var rec = AuditRecordBuilder.BuildDefault("t-tx");

        // Local transaction on AppendAsync(rec, conn, transaction: null) is committed.
        await store.AppendAsync(rec, conn, transaction: null);
        conn.CreatedTransactions.Should().HaveCount(1);
        conn.CreatedTransactions[0].Committed.Should().BeTrue();

        // Transaction on AppendBatchAsync([rec]) is committed.
        conn.CreatedTransactions.Clear();
        await store.AppendBatchAsync(new[] { rec });
        conn.CreatedTransactions.Should().HaveCount(1);
        conn.CreatedTransactions[0].Committed.Should().BeTrue();

        // Local transaction on AppendBatchAsync([rec], conn, transaction: null) is committed.
        conn.CreatedTransactions.Clear();
        await store.AppendBatchAsync(new[] { rec }, conn, transaction: null);
        conn.CreatedTransactions.Should().HaveCount(1);
        conn.CreatedTransactions[0].Committed.Should().BeTrue();

        // Enlisted transaction saves and restores SESSION_CONTEXT with exact SQL.
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("saved-tenant-1");
        using var outerTx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, outerTx);
        ((FakeDbTransaction)outerTx).Committed.Should().BeFalse();
        conn.ExecutedCommands.Should().Contain(c => c.CommandText.Contains("SELECT CAST(SESSION_CONTEXT(N'TenantId') AS NVARCHAR(128));"));
        var restoreCmd = conn.ExecutedCommands[^1];
        restoreCmd.CommandText.Should().Contain("EXEC sp_set_session_context @key=N'TenantId', @value=@TenantId, @read_only=0;");
        restoreCmd.Parameters["TenantId"].Value.Should().Be("saved-tenant-1");

        // Closed connection when ClearRlsContextAsync runs must not call CreateCommand().
        var clearInner = new FakeDbConnection();
        clearInner.Open();
        var clearWrapper = new TrackingNonDbConnection(clearInner, ConnectionState.Open);
        clearInner.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("INSERT INTO [audit].[records]"))
            {
                clearWrapper.Close();
                return new FakeDbException("append-failed");
            }
            return null;
        };
        var clearStore = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => clearWrapper });
        var clearEx = await ((Func<Task>)(async () => await clearStore.AppendAsync(rec)))
            .Should().ThrowAsync<FakeDbException>();
        clearEx.Which.Message.Should().Be("append-failed");
        clearWrapper.ClosedCreateCommandCalls.Should().Be(0);

        // Closed connection when RestoreRlsContextAsync runs must not call CreateCommand().
        var restoreInner = new FakeDbConnection();
        restoreInner.Open();
        restoreInner.ScalarResults.Enqueue("prev-t");
        var restoreWrapper = new TrackingNonDbConnection(restoreInner, ConnectionState.Open);
        using var enlistedTx = restoreWrapper.BeginTransaction();
        restoreInner.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("INSERT INTO [audit].[records]"))
            {
                restoreWrapper.Close();
                return new FakeDbException("enlisted-failed");
            }
            return null;
        };
        var restoreStore = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => restoreWrapper });
        var restoreEx = await ((Func<Task>)(async () => await restoreStore.AppendAsync(rec, restoreWrapper, enlistedTx)))
            .Should().ThrowAsync<FakeDbException>();
        restoreEx.Which.Message.Should().Be("enlisted-failed");
        restoreWrapper.ClosedCreateCommandCalls.Should().Be(0);
    }

    /// <summary>
    /// Verifies <see cref="SqlServerAuditStore"/> argument validation exception messages and
    /// <c>SanitizeAndValidateBatchAsync</c> null/tenant guards with and without a sensitivity pipeline.
    /// </summary>
    [Fact]
    public async Task Store_ValidationGuards_ExactMessages_And_BatchValidationBranches()
    {
        var conn = new FakeDbConnection();
        var storeNoPipeline = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => conn });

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

        // Without pipeline: null element at index 1 throws ArgumentNullException (not NullReferenceException).
        var validRec = AuditRecordBuilder.BuildDefault("t-val");
        var nullAtOne = await ((Func<Task>)(async () => await storeNoPipeline.AppendBatchAsync(new AuditRecord[] { validRec, null! })))
            .Should().ThrowAsync<ArgumentNullException>();
        nullAtOne.Which.ParamName.Should().Be("records");

        // With pass-through pipeline (does not validate null itself): null element at index 0 throws ArgumentNullException.
        var storeWithPipeline = new SqlServerAuditStore(
            new SqlServerAuditStoreOptions { ConnectionFactory = () => conn },
            new PassThroughSensitivityPipeline());
        var nullAtZeroWithPipeline = await ((Func<Task>)(async () => await storeWithPipeline.AppendBatchAsync(new AuditRecord[] { null! })))
            .Should().ThrowAsync<ArgumentNullException>();
        nullAtZeroWithPipeline.Which.ParamName.Should().Be("records");
    }

    /// <summary>
    /// Verifies <see cref="SqlServerAuditStore.AppendAsync"/> binds all 34 parameters (including all
    /// extended security, impersonation, and metadata parameters) with exact names and values.
    /// </summary>
    [Fact]
    public async Task Store_AppendAsync_BindsAll34ParametersAndMetadataJson()
    {
        var conn = new FakeDbConnection();
        var store = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => conn });

        var id = Guid.NewGuid();
        var occurredAt = DateTimeOffset.UtcNow;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "prod",
            ["region"] = "us-east-1"
        };
        var impersonation = new AuditImpersonation(
            ImpersonatorId: "imp-svc-1",
            Justification: "Emergency support",
            TicketReference: "TKT-777",
            SessionId: "SESS-777",
            ImpersonatorType: AuditActorType.Service,
            ImpersonatorDisplayName: "Support Service");

        var fullRecord = new AuditRecord
        {
            Id = id,
            OccurredAt = occurredAt,
            Actor = new AuditActor(AuditActorType.User, "usr-777", "Target Name"),
            Action = new AuditAction("Policy.Update"),
            Resource = new AuditResource("Policy", "pol-777", "Account", "acct-777"),
            Outcome = AuditOutcome.Failure,
            ErrorCode = "ERR_777",
            Changes = new[] { new AuditChange("Tier", "Free", "Enterprise", false) },
            Context = new AuditContext(
                TenantId: "tenant-all",
                Source: "PolicyService",
                CorrelationId: "corr-777",
                CausationId: "caus-777",
                RequestId: "req-777",
                IpAddress: "10.20.30.40",
                UserAgent: "Agent/7.0",
                IdempotencyKey: "idem-777",
                Metadata: metadata)
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-777"
            },
            IntegrityHash = "ih-777",
            PreviousHash = "ph-777",
            KeyId = "key-777",
            Impersonation = impersonation,
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        };

        await store.AppendAsync(fullRecord);

        var insertCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("INSERT INTO [audit].[records]"));
        insertCmd.Parameters["Id"].Value.Should().Be(id);
        insertCmd.Parameters["OccurredAt"].Value.Should().Be(occurredAt);
        insertCmd.Parameters["TenantId"].Value.Should().Be("tenant-all");
        insertCmd.Parameters["Source"].Value.Should().Be("PolicyService");
        insertCmd.Parameters["ActorType"].Value.Should().Be((byte)AuditActorType.User);
        insertCmd.Parameters["ActorId"].Value.Should().Be("usr-777");
        insertCmd.Parameters["ActorName"].Value.Should().Be("Target Name");
        insertCmd.Parameters["ActionCode"].Value.Should().Be("Policy.Update");
        insertCmd.Parameters["ResourceType"].Value.Should().Be("Policy");
        insertCmd.Parameters["ResourceId"].Value.Should().Be("pol-777");
        insertCmd.Parameters["AggregateType"].Value.Should().Be("Account");
        insertCmd.Parameters["AggregateId"].Value.Should().Be("acct-777");
        insertCmd.Parameters["Outcome"].Value.Should().Be((byte)AuditOutcome.Failure);
        insertCmd.Parameters["ErrorCode"].Value.Should().Be("ERR_777");
        insertCmd.Parameters["CorrelationId"].Value.Should().Be("corr-777");
        insertCmd.Parameters["CausationId"].Value.Should().Be("caus-777");
        insertCmd.Parameters["RequestId"].Value.Should().Be("req-777");
        insertCmd.Parameters["IpAddress"].Value.Should().Be("10.20.30.40");
        insertCmd.Parameters["UserAgent"].Value.Should().Be("Agent/7.0");
        insertCmd.Parameters["IdempotencyKey"].Value.Should().Be("idem-777");
        insertCmd.Parameters["IntegrityHash"].Value.Should().Be("ih-777");
        insertCmd.Parameters["PreviousHash"].Value.Should().Be("ph-777");

        insertCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        insertCmd.Parameters["OrganizationId"].Value.Should().Be("org-777");
        insertCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);
        insertCmd.Parameters["ImpersonatorType"].Value.Should().Be((byte)AuditActorType.Service);
        insertCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-svc-1");
        insertCmd.Parameters["ImpersonatorName"].Value.Should().Be("Support Service");
        insertCmd.Parameters["ImpersonationJustification"].Value.Should().Be("Emergency support");
        insertCmd.Parameters["ImpersonationTicket"].Value.Should().Be("TKT-777");
        insertCmd.Parameters["ImpersonationSessionId"].Value.Should().Be("SESS-777");
        insertCmd.Parameters["KeyId"].Value.Should().Be("key-777");

        var metaJson = insertCmd.Parameters["Metadata"].Value.Should().BeOfType<string>().Subject;
        using var doc = JsonDocument.Parse(metaJson);
        doc.RootElement.GetProperty("env").GetString().Should().Be("prod");
        doc.RootElement.GetProperty("region").GetString().Should().Be("us-east-1");

        // Null impersonation sets ImpersonatorType parameter to DBNull.Value.
        conn.ExecutedCommands.Clear();
        var plainRecord = AuditRecordBuilder.BuildDefault("tenant-plain");
        await store.AppendAsync(plainRecord);
        var plainInsert = conn.ExecutedCommands.Single(c => c.CommandText.Contains("INSERT INTO [audit].[records]"));
        plainInsert.Parameters["ImpersonatorType"].Value.Should().Be(DBNull.Value);
    }

    /// <summary>
    /// Verifies <see cref="SqlServerAuditStore.QueryAsync"/> ascending sort SQL, extended filter parameter
    /// values, <c>COUNT(*)</c> <c>AND</c> joins, full row reconstruction, whitespace metadata, and legacy projection.
    /// </summary>
    [Fact]
    public async Task Store_QueryAsync_Ascending_ExtendedParameters_FullRowReconstruction_And_LegacyProjection()
    {
        var conn = new FakeDbConnection();
        var options = new SqlServerAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var store = new SqlServerAuditStore(options);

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
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(fullRowRecord));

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

        var countCmd = conn.ExecutedCommands.Single(c => c.CommandText.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));
        countCmd.CommandText.Should().Contain("[tenant_id] = @TenantId AND [occurred_at] >= @MinDate AND ");
        countCmd.CommandText.Should().Contain(" AND [execution_plane] = @ExecutionPlane AND [organization_id] = @OrganizationId AND [impersonator_id] = @ImpersonatorId AND [security_classification] = @SecurityClassification");

        var selectCmd = conn.ExecutedCommands.Single(c => c.CommandText.Contains("OFFSET 0 ROWS"));
        selectCmd.CommandText.Should().Contain("[previous_hash] AS [PreviousHash],");
        selectCmd.CommandText.Should().Contain("[execution_plane] AS [ExecutionPlane]");
        selectCmd.CommandText.Should().Contain("[key_id] AS [KeyId]");
        selectCmd.CommandText.Should().Contain("ORDER BY [occurred_at] ASC, UPPER(CONVERT(CHAR(36), [id])) ASC");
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
                    Guid.NewGuid(), DateTimeOffset.UtcNow.UtcDateTime, "t-ws", "Src", (byte)1, "a1", null,
                    "READ", "Doc", "1", null, null, (byte)1, null, null, null, null, null, null, null, null,
                    (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
                    null, null, null, null, null, null, "   ", null, null, null
                }
            }));
        var wsRes = await store.QueryAsync(new AuditQuery { TenantId = "t-ws" });
        wsRes.Records[0].Context.Metadata.Should().BeNull();

        // Legacy IncludeExtendedSecurityColumns = false omits extended projection cleanly without "Stryker was here!".
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, new List<object?[]>()));
        await store.QueryAsync(new AuditQuery { TenantId = "t-leg" });
        var legSelect = conn.ExecutedCommands.Single(c => c.CommandText.Contains("OFFSET 0 ROWS"));
        legSelect.CommandText.Should().MatchRegex(@"\[previous_hash\] AS \[PreviousHash\]\s+FROM");
        legSelect.CommandText.Should().NotContain("Stryker");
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

        public int ClosedCreateCommandCalls { get; private set; }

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
            _state = ConnectionState.Closed;
            inner.Close();
        }
        public IDbCommand CreateCommand()
        {
            if (_state != ConnectionState.Open)
            {
                ClosedCreateCommandCalls++;
            }
            return inner.CreateCommand();
        }
        public void Dispose() => inner.Dispose();
        public void Open()
        {
            _state = ConnectionState.Open;
            inner.Open();
        }
    }
}

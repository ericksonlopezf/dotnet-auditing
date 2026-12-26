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
using EricksonLopez.Auditing.SqlServer;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.SqlServer.Tests;

/// <summary>
/// Targeted unit tests covering SQL Server extensions, RLS session restoration,
/// legacy schema toggles, non-DbConnection fallbacks, and streaming integrity verification.
/// </summary>
public sealed class SqlServerMutationTests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    [Fact]
    public void Extensions_And_Options_HandleStubBuilderDefaultsAndRegistrations()
    {
        var opts = new SqlServerAuditStoreOptions();
        opts.Schema.Should().Be("audit");
        opts.Table.Should().Be("records");
        opts.IncludeExtendedSecurityColumns.Should().BeTrue();

        var servicesNull = new ServiceCollection();
        servicesNull.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesNull.AddSingleton(_hmac);
        var nullBuilder = new StubAuditBuilder(servicesNull, returnSelf: false);
        nullBuilder.UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection()).Should().BeSameAs(nullBuilder);
        using var sp1 = servicesNull.BuildServiceProvider();
        sp1.GetRequiredService<IAuditStore>().Should().BeOfType<SqlServerAuditStore>();
        sp1.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<ITransactionalAuditStore>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<SqlServerAuditIntegrityVerifier>();

        var servicesNoReg = new ServiceCollection();
        servicesNoReg.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesNoReg.AddSingleton(_hmac);
        var noRegBuilder = new StubAuditBuilder(servicesNoReg, returnSelf: true);
        noRegBuilder.UseSqlServer(o => o.ConnectionFactory = () => new FakeDbConnection()).Should().BeSameAs(noRegBuilder);
        using var sp2 = servicesNoReg.BuildServiceProvider();
        sp2.GetRequiredService<IAuditStore>().Should().BeOfType<SqlServerAuditStore>();
    }

    [Fact]
    public async Task Store_ValidationGuards_SensitivityPipeline_And_SessionContextCleanupResilience()
    {
        var conn = new FakeDbConnection();
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        var store = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => conn }, pipeline);

        await ((Func<Task>)(async () => await store.AppendAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendAsync(null!, conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendAsync(AuditRecordBuilder.BuildDefault(), null!))).Should().ThrowAsync<ArgumentNullException>();

        var invalidCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var defaultTenant = AuditRecordBuilder.BuildDefault() with { Context = invalidCtx };
        await ((Func<Task>)(async () => await store.AppendAsync(defaultTenant))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.AppendAsync(defaultTenant, conn))).Should().ThrowAsync<ArgumentException>();

        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!, conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([], null!))).Should().ThrowAsync<ArgumentNullException>();

        await store.AppendBatchAsync([]);
        await store.AppendBatchAsync([], conn);
        conn.ExecutedCommands.Should().BeEmpty();

        var rec = AuditRecordBuilder.Create()
            .WithTenant("t-sql")
            .WithAction(AuditAction.Update)
            .WithResource("Doc", "1")
            .AddChange("Email", "a\0@b.com", "c\0@d.com")
            .Build();

        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, null!]))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, defaultTenant]))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, AuditRecordBuilder.BuildDefault("other")]))).Should().ThrowAsync<InvalidOperationException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, null!], conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, defaultTenant], conn))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, AuditRecordBuilder.BuildDefault("other")], conn))).Should().ThrowAsync<InvalidOperationException>();

        // AppendAsync + AppendBatchAsync with null tx and sensitivity pipeline
        await store.AppendAsync(rec);
        await store.AppendAsync(rec, conn, transaction: null);
        await store.AppendBatchAsync([rec]);
        await store.AppendBatchAsync([rec], conn, transaction: null);

        conn.ExecutedCommands.Count(c => c.CommandText.Contains("INSERT INTO [audit].[records]")).Should().Be(4);
        foreach (var cmd in conn.ExecutedCommands.Where(c => c.CommandText.Contains("INSERT INTO [audit].[records]")))
        {
            cmd.Parameters["Changes"].Value!.ToString().Should().NotContain("\0");
        }

        // Enlisted tx saves and restores non-null prior TenantId
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("outer-tenant");
        using var outerTx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, outerTx);
        conn.ExecutedCommands.Last().Parameters["TenantId"].Value.Should().Be("outer-tenant");

        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("outer-tenant-batch");
        await store.AppendBatchAsync([rec], conn, outerTx);
        conn.ExecutedCommands.Last().Parameters["TenantId"].Value.Should().Be("outer-tenant-batch");

        // Primary exception is NOT masked when ClearRlsContextAsync or RestoreRlsContextAsync fails in finally
        conn.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("INSERT INTO [audit].[records]"))
                return new FakeDbException("primary-sql-error");
            if (cmd.CommandText.Contains("@value=NULL") || (cmd.Parameters.Contains("TenantId") && cmd.Parameters["TenantId"].Value?.ToString() == "outer-fail"))
                return new FakeDbException("cleanup-sql-error");
            return null;
        };

        var ex1 = await ((Func<Task>)(async () => await store.AppendAsync(rec))).Should().ThrowAsync<FakeDbException>();
        ex1.Which.Message.Should().Be("primary-sql-error");

        conn.ScalarResults.Enqueue("outer-fail");
        var ex2 = await ((Func<Task>)(async () => await store.AppendAsync(rec, conn, outerTx))).Should().ThrowAsync<FakeDbException>();
        ex2.Which.Message.Should().Be("primary-sql-error");

        conn.ScalarResults.Enqueue("outer-fail");
        var ex3 = await ((Func<Task>)(async () => await store.AppendBatchAsync([rec], conn, outerTx))).Should().ThrowAsync<FakeDbException>();
        ex3.Which.Message.Should().Be("primary-sql-error");
        conn.OnCommandExecute = null;
    }

    [Fact]
    public async Task Store_QueryFilters_LegacySchema_DescendingPagination_TotalCount_And_MapEdgeCases()
    {
        var conn = new FakeDbConnection();
        var options = new SqlServerAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var store = new SqlServerAuditStore(options);

        await ((Func<Task>)(async () => await store.QueryAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = default }))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 0 }))).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1001 }))).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", From = DateTimeOffset.UtcNow, To = DateTimeOffset.UtcNow.AddMinutes(-1) }))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", ContinuationToken = "bad" }))).Should().ThrowAsync<ArgumentException>();

        var ts = DateTimeOffset.UtcNow;
        await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1, From = ts, To = ts });
        await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1000 });

        // Full filters + Descending + ContinuationToken + IncludeTotalCount
        conn.ExecutedCommands.Clear();
        var r1 = AuditRecordBuilder.BuildDefault("t-q");
        var r2 = AuditRecordBuilder.BuildDefault("t-q");
        conn.ScalarResults.Enqueue(99L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(r1, r2));

        var cursorTs = DateTimeOffset.UtcNow.AddMinutes(-2);
        var cursorId = Guid.NewGuid();
        var qRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-q",
            ActorId = "a1",
            ActionCode = "CREATE",
            ResourceType = "Doc",
            ResourceId = "1",
            Outcome = AuditOutcome.Failure,
            From = ts.AddHours(-1),
            To = ts,
            CorrelationId = "c1",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-1",
            ImpersonatorId = "imp-1",
            SecurityClassification = AuditSecurityClassification.BreakGlass,
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = AuditCursorToken.Create(cursorTs, cursorId),
            IncludeTotalCount = true,
            PageSize = 1
        });

        qRes.TotalCount.Should().Be(99L);
        qRes.HasMore.Should().BeTrue();
        qRes.NextPageToken.Should().Be(AuditCursorToken.Create(r1.OccurredAt, r1.Id));

        var countCmd = conn.ExecutedCommands.Single(c => c.CommandText.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));
        countCmd.CommandText.Should().Contain("[execution_plane] = @ExecutionPlane");
        countCmd.CommandText.Should().Contain("[organization_id] = @OrganizationId");
        countCmd.CommandText.Should().Contain("[impersonator_id] = @ImpersonatorId");
        countCmd.CommandText.Should().Contain("[security_classification] = @SecurityClassification");
        countCmd.CommandText.Should().Contain("[occurred_at] <= @MaxDate");

        var selectCmd = conn.ExecutedCommands.First(c => c.CommandText.Contains("OFFSET 0 ROWS"));
        selectCmd.CommandText.Should().Contain("UPPER(CONVERT(CHAR(36), [id])) < UPPER(CONVERT(CHAR(36), @CursorId))");
        selectCmd.CommandText.Should().Contain("ORDER BY [occurred_at] DESC, UPPER(CONVERT(CHAR(36), [id])) DESC");
        selectCmd.CommandText.Should().Contain("FETCH NEXT 2 ROWS ONLY");

        // MapRow edge cases
        var rowPartial = new object?[]
        {
            Guid.NewGuid(), DateTimeOffset.UtcNow.UtcDateTime, "t-m", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-only", null, "   ", null, null, "{}", "[]", null, null
        };
        var rowDefaultImpType = new object?[]
        {
            Guid.NewGuid(), DateTimeOffset.UtcNow.UtcDateTime, "t-m", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-2", null, "Audit review", null, null, null, null, null, null
        };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [rowPartial, rowDefaultImpType]));

        var edgeRes = await store.QueryAsync(new AuditQuery { TenantId = "t-m" });
        edgeRes.Records[0].Context.Metadata.Should().BeNull();
        edgeRes.Records[0].Impersonation.Should().BeNull();
        edgeRes.Records[0].Changes.Should().BeNull();
        edgeRes.Records[1].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.User);

        // Legacy IncludeExtendedSecurityColumns = false omits extended columns & filters
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        await store.AppendAsync(r1);
        var legInsert = conn.ExecutedCommands.First(c => c.CommandText.Contains("INSERT INTO [audit].[records]"));
        legInsert.CommandText.Should().NotContain("[execution_plane]");
        legInsert.Parameters.Contains("KeyId").Should().BeFalse();

        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, []));
        await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-leg",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-ignored",
            ImpersonatorId = "imp-ignored",
            SecurityClassification = AuditSecurityClassification.BreakGlass
        });
        var legSelect = conn.ExecutedCommands.First(c => c.CommandText.Contains("OFFSET 0 ROWS"));
        legSelect.CommandText.Should().NotContain("[execution_plane]");
        legSelect.CommandText.Should().NotContain("[organization_id]");
    }

    [Fact]
    public async Task Verifier_FullFields_Legacy_CleanupFailure_And_NonDbConnectionPaths()
    {
        var conn = new FakeDbConnection();
        var opts = new SqlServerAuditStoreOptions { ConnectionFactory = () => conn };
        var verifier = new SqlServerAuditIntegrityVerifier(opts, _hmac);

        var fullRec = (AuditRecordBuilder.Create()
            .WithTenant("t-v")
            .WithSource("api")
            .WithActor(AuditActorType.User, "usr-1", "User One")
            .WithAction(AuditAction.Update)
            .WithResource("Customer", "c-1", "Acct", "a-1")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("ERR")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-1")
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .WithImpersonation(new AuditImpersonation("imp-1", "Case", "TKT-1", "S-1", AuditActorType.User, "Imp"))
            .AddChange("Email", "a", "b")
            .AddRedactedChange("Secret")
            .Build()) with
        {
            KeyId = "v1",
            Context = new AuditContext("t-v", "api", "c", "ca", "r", "127.0.0.1", "ua", "idem-1", new Dictionary<string, string> { ["k"] = "v" })
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-1"
            }
        };
        var signedFull = fullRec with { IntegrityHash = _hmac.ComputeHash(fullRec, null), PreviousHash = null };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signedFull));

        var resFull = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resFull.IsValid.Should().BeTrue();
        resFull.VerifiedCount.Should().Be(1);
        conn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("[occurred_at] < @From"));
        conn.ExecutedCommands.Last().CommandText.Should().Contain("@value=NULL");

        // Primary exception in verifier is NOT masked when ClearRlsContextAsync throws
        conn.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("FROM [audit].[records]"))
                return new FakeDbException("verifier-query-failed");
            if (cmd.CommandText.Contains("@value=NULL"))
                return new FakeDbException("verifier-cleanup-failed");
            return null;
        };
        var vEx = await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<FakeDbException>();
        vEx.Which.Message.Should().Be("verifier-query-failed");
        conn.OnCommandExecute = null;

        // IncludeExtendedSecurityColumns = false
        opts.IncludeExtendedSecurityColumns = false;
        var baseRec = AuditRecordBuilder.BuildDefault("t-leg");
        var signedBase = baseRec with { IntegrityHash = _hmac.ComputeHash(baseRec, null), PreviousHash = null };
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.StandardColumns,
            [[
                signedBase.Id, signedBase.OccurredAt.UtcDateTime, "t-leg", signedBase.Context.Source,
                (byte)signedBase.Actor.Type, signedBase.Actor.Id, signedBase.Actor.DisplayName,
                signedBase.Action.Code, signedBase.Resource.Type, signedBase.Resource.Id, null, null,
                (byte)signedBase.Outcome, null, null, null, null, null, null,
                "[]", signedBase.IntegrityHash, null
            ]]));
        var legRes = await verifier.VerifyChainAsync("t-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        legRes.IsValid.Should().BeTrue();
        conn.ExecutedCommands.Should().Contain(c => c.CommandText.Contains("FROM [audit].[records]") && !c.CommandText.Contains("[execution_plane]"));

        // NonDbConnectionWrapper closed/open path for store and verifier
        var closedInner = new FakeDbConnection();
        var nonDbClosed = new NonDbConnectionWrapper(closedInner, ConnectionState.Closed);
        var nonDbStore = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => nonDbClosed });
        await nonDbStore.AppendAsync(signedBase);
        nonDbClosed.OpenCalls.Should().Be(1);

        var openInner = new FakeDbConnection();
        openInner.Open();
        var nonDbOpen = new NonDbConnectionWrapper(openInner, ConnectionState.Open);
        opts.IncludeExtendedSecurityColumns = true;
        opts.ConnectionFactory = () => nonDbOpen;
        openInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signedFull));
        var nonDbRes = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        nonDbRes.IsValid.Should().BeTrue();
        nonDbOpen.OpenCalls.Should().Be(0);

        // Closed NonDbConnection on verifier + From/To single-bound queries + BeginTransactionAsync tracking
        var closedVerInner = new FakeDbConnection();
        var nonDbClosedVer = new NonDbConnectionWrapper(closedVerInner, ConnectionState.Closed);
        opts.ConnectionFactory = () => nonDbClosedVer;
        closedVerInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signedFull));
        var closedVerRes = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        closedVerRes.IsValid.Should().BeTrue();
        nonDbClosedVer.OpenCalls.Should().Be(1);

        var dbConn = new FakeDbConnection();
        var dbStore = new SqlServerAuditStore(new SqlServerAuditStoreOptions { ConnectionFactory = () => dbConn });
        await dbStore.QueryAsync(new AuditQuery { TenantId = "t-f", From = DateTimeOffset.UtcNow.AddDays(-1), To = null });
        await dbStore.QueryAsync(new AuditQuery { TenantId = "t-t", From = null, To = DateTimeOffset.UtcNow });
        dbConn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("@CursorDate"));
        await dbStore.AppendBatchAsync([signedFull]);
        dbConn.BeginTransactionAsyncCalls.Should().BeGreaterThan(0);

        using var cts = new CancellationTokenSource();
        opts.ConnectionFactory = () => nonDbOpen;
        openInner.ReaderQueues.Enqueue(_ =>
        {
            cts.Cancel();
            return FakeDbDataReaderFactory.Create(signedFull);
        });
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow, cts.Token)))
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

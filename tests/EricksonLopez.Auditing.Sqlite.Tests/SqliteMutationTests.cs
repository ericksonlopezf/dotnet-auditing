// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Sqlite;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.Sqlite.Tests;

/// <summary>
/// Targeted unit tests covering SQLite extensions, UTC ISO-8601 normalization,
/// legacy schema toggles, non-DbConnection fallbacks, and streaming integrity verification.
/// </summary>
public sealed class SqliteMutationTests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    [Fact]
    public void Extensions_And_Options_HandleStubBuilderDefaultsAndRegistrations()
    {
        var opts = new SqliteAuditStoreOptions();
        opts.Table.Should().Be("audit_records");
        opts.IncludeExtendedSecurityColumns.Should().BeTrue();

        var servicesNull = new ServiceCollection();
        servicesNull.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesNull.AddSingleton(_hmac);
        var nullBuilder = new StubAuditBuilder(servicesNull, returnSelf: false);
        nullBuilder.UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection()).Should().BeSameAs(nullBuilder);
        using var sp1 = servicesNull.BuildServiceProvider();
        sp1.GetRequiredService<IAuditStore>().Should().BeOfType<SqliteAuditStore>();
        sp1.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<ITransactionalAuditStore>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<SqliteAuditIntegrityVerifier>();

        var servicesNoReg = new ServiceCollection();
        servicesNoReg.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesNoReg.AddSingleton(_hmac);
        var noRegBuilder = new StubAuditBuilder(servicesNoReg, returnSelf: true);
        noRegBuilder.UseSqlite(o => o.ConnectionFactory = () => new FakeDbConnection()).Should().BeSameAs(noRegBuilder);
        using var sp2 = servicesNoReg.BuildServiceProvider();
        sp2.GetRequiredService<IAuditStore>().Should().BeOfType<SqliteAuditStore>();
    }

    [Fact]
    public async Task Store_ValidationGuards_SensitivityPipeline_UtcNormalization_And_TransactionalOverloads()
    {
        var conn = new FakeDbConnection();
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        var store = new SqliteAuditStore(new SqliteAuditStoreOptions { ConnectionFactory = () => conn }, pipeline);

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

        var localOffset = new DateTimeOffset(2026, 5, 1, 14, 30, 0, TimeSpan.FromHours(5.5));
        var rec = AuditRecordBuilder.Create()
            .WithTenant("t-sqlite")
            .WithOccurredAt(localOffset)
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

        await store.AppendAsync(rec);
        await store.AppendAsync(rec, conn, transaction: null);
        using var tx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, tx);
        await store.AppendBatchAsync([rec]);
        await store.AppendBatchAsync([rec], conn, transaction: null);
        await store.AppendBatchAsync([rec], conn, tx);

        conn.ExecutedCommands.Count(c => c.CommandText.Contains("INSERT INTO audit_records")).Should().Be(6);
        foreach (var cmd in conn.ExecutedCommands)
        {
            cmd.Parameters["Changes"].Value!.ToString().Should().NotContain("\0");
            cmd.Parameters["OccurredAt"].Value.Should().Be(localOffset.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters["Id"].Value.Should().Be(rec.Id.ToString());
        }
    }

    [Fact]
    public async Task Store_QueryFilters_LegacySchema_DescendingPagination_TotalCount_And_MapEdgeCases()
    {
        var conn = new FakeDbConnection();
        var options = new SqliteAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var store = new SqliteAuditStore(options);

        await ((Func<Task>)(async () => await store.QueryAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = default }))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 0 }))).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1001 }))).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", From = DateTimeOffset.UtcNow, To = DateTimeOffset.UtcNow.AddMinutes(-1) }))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", ContinuationToken = "bad" }))).Should().ThrowAsync<ArgumentException>();

        var offsetTs = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.FromHours(-4));
        await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1, From = offsetTs, To = offsetTs });
        await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1000 });

        // Full filters + Descending + ContinuationToken + IncludeTotalCount + non-UTC normalization
        conn.ExecutedCommands.Clear();
        var r1 = AuditRecordBuilder.BuildDefault("t-q");
        var r2 = AuditRecordBuilder.BuildDefault("t-q");
        conn.ScalarResults.Enqueue(11L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create([r1, r2], isStringId: true, isStringDate: true));

        var cursorTs = new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.FromHours(2));
        var cursorId = Guid.NewGuid();
        var qRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-q",
            ActorId = "a1",
            ActionCode = "CREATE",
            ResourceType = "Doc",
            ResourceId = "1",
            Outcome = AuditOutcome.Failure,
            From = offsetTs.AddHours(-1),
            To = offsetTs,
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

        qRes.TotalCount.Should().Be(11L);
        qRes.HasMore.Should().BeTrue();
        qRes.NextPageToken.Should().Be(AuditCursorToken.Create(r1.OccurredAt, r1.Id));

        var countCmd = conn.ExecutedCommands[0];
        countCmd.CommandText.Should().Contain("execution_plane = @ExecutionPlane");
        countCmd.CommandText.Should().Contain("organization_id = @OrganizationId");
        countCmd.CommandText.Should().Contain("impersonator_id = @ImpersonatorId");
        countCmd.CommandText.Should().Contain("security_classification = @SecurityClassification");
        countCmd.CommandText.Should().Contain("occurred_at <= @MaxDate");

        var selectCmd = conn.ExecutedCommands[1];
        selectCmd.Parameters["MinDate"].Value.Should().Be(offsetTs.AddHours(-1).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        selectCmd.Parameters["MaxDate"].Value.Should().Be(offsetTs.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        selectCmd.Parameters["CursorDate"].Value.Should().Be(cursorTs.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        selectCmd.CommandText.Should().Contain("occurred_at < @CursorDate");
        selectCmd.CommandText.Should().Contain("ORDER BY occurred_at DESC, id DESC");
        selectCmd.CommandText.Should().Contain("LIMIT 2");

        // MapRow edge cases
        var rowPartial = new object?[]
        {
            Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), "t-m", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-only", null, "   ", null, null, "{}", "[]", null, null
        };
        var rowDefaultImpType = new object?[]
        {
            Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), "t-m", "src", (byte)AuditActorType.User, "act", null,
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
        var legInsert = conn.ExecutedCommands.Single();
        legInsert.CommandText.Should().NotContain("execution_plane");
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
        var legSelect = conn.ExecutedCommands.Single();
        legSelect.CommandText.Should().NotContain("execution_plane");
        legSelect.CommandText.Should().NotContain("organization_id");
    }

    [Fact]
    public async Task Verifier_FullFields_Legacy_UtcNormalization_And_NonDbConnectionPaths()
    {
        var conn = new FakeDbConnection();
        var opts = new SqliteAuditStoreOptions { ConnectionFactory = () => conn };
        var verifier = new SqliteAuditIntegrityVerifier(opts, _hmac);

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
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create([signedFull], isStringId: true, isStringDate: true));

        var offsetUntil = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3));
        var resFull = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, offsetUntil);
        resFull.IsValid.Should().BeTrue();
        resFull.VerifiedCount.Should().Be(1);
        conn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("occurred_at < @From"));
        conn.ExecutedCommands.Single().Parameters["To"].Value.Should().Be(offsetUntil.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

        // IncludeExtendedSecurityColumns = false
        opts.IncludeExtendedSecurityColumns = false;
        var baseRec = AuditRecordBuilder.BuildDefault("t-leg");
        var signedBase = baseRec with { IntegrityHash = _hmac.ComputeHash(baseRec, null), PreviousHash = null };
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.StandardColumns,
            [[
                signedBase.Id.ToString(), signedBase.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), "t-leg", signedBase.Context.Source,
                (byte)signedBase.Actor.Type, signedBase.Actor.Id, signedBase.Actor.DisplayName,
                signedBase.Action.Code, signedBase.Resource.Type, signedBase.Resource.Id, null, null,
                (byte)signedBase.Outcome, null, null, null, null, null, null,
                "[]", signedBase.IntegrityHash, null
            ]]));
        var legRes = await verifier.VerifyChainAsync("t-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        legRes.IsValid.Should().BeTrue();
        conn.ExecutedCommands.Single().CommandText.Should().NotContain("execution_plane");

        // NonDbConnectionWrapper closed/open path for store and verifier
        var closedInner = new FakeDbConnection();
        var nonDbClosed = new NonDbConnectionWrapper(closedInner, ConnectionState.Closed);
        var nonDbStore = new SqliteAuditStore(new SqliteAuditStoreOptions { ConnectionFactory = () => nonDbClosed });
        await nonDbStore.AppendAsync(signedBase, nonDbClosed);
        nonDbClosed.OpenCalls.Should().Be(1);

        var openInner = new FakeDbConnection();
        openInner.Open();
        var nonDbOpen = new NonDbConnectionWrapper(openInner, ConnectionState.Open);
        opts.IncludeExtendedSecurityColumns = true;
        opts.ConnectionFactory = () => nonDbOpen;
        openInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create([signedFull], isStringId: true, isStringDate: true));
        var nonDbRes = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        nonDbRes.IsValid.Should().BeTrue();
        nonDbOpen.OpenCalls.Should().Be(0);

        var closedVerInner = new FakeDbConnection();
        var nonDbClosedVer = new NonDbConnectionWrapper(closedVerInner, ConnectionState.Closed);
        opts.ConnectionFactory = () => nonDbClosedVer;
        closedVerInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create([signedFull], isStringId: true, isStringDate: true));
        (await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)).IsValid.Should().BeTrue();
        nonDbClosedVer.OpenCalls.Should().Be(1);

        var dbConn = new FakeDbConnection();
        var dbStore = new SqliteAuditStore(new SqliteAuditStoreOptions { ConnectionFactory = () => dbConn });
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
            return FakeDbDataReaderFactory.Create([signedFull], isStringId: true, isStringDate: true);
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

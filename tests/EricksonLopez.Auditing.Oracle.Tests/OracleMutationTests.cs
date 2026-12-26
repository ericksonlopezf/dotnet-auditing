// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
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

/// <summary>
/// Targeted unit tests covering Oracle extensions, DBMS_SESSION restoration,
/// empty-string sentinel fidelity, legacy schema toggles, and non-DbConnection fallbacks.
/// </summary>
public sealed class OracleMutationTests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    [Fact]
    public void Extensions_And_Options_ValidateGuardsDefaultsAndRegistrations()
    {
        var opts = new OracleAuditStoreOptions();
        opts.Table.Should().Be("AUDIT_RECORDS");
        opts.IncludeExtendedSecurityColumns.Should().BeTrue();

        var services = new ServiceCollection();
        var builder = services.AddAuditing();
        Assert.Throws<ArgumentNullException>(() => OracleAuditExtensions.UseOracle(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => builder.UseOracle(null!));

        builder.UseOracle(o => o.ConnectionFactory = () => new FakeDbConnection()).Should().BeSameAs(builder);
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton(_hmac);

        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IAuditStore>().Should().BeOfType<OracleAuditStore>();
        sp.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp.GetRequiredService<IAuditStore>());
        sp.GetRequiredService<ITransactionalAuditStore>().Should().BeSameAs(sp.GetRequiredService<IAuditStore>());
        sp.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<OracleAuditIntegrityVerifier>();
    }

    [Fact]
    public async Task Store_ValidationGuards_SensitivityPipeline_And_SessionContextCleanupResilience()
    {
        var conn = new FakeDbConnection();
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        var store = new OracleAuditStore(
            new OracleAuditStoreOptions { ConnectionFactory = () => conn, Schema = string.Empty },
            pipeline);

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
            .WithTenant("t-ora")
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

        // Local tx + schema=null unqualified table + Dictionary<string, string> metadata branch
        var dictRec = rec with
        {
            Context = new AuditContext("t-ora", "src", Metadata: new Dictionary<string, string> { ["k"] = "v" })
        };
        await store.AppendAsync(dictRec);
        await store.AppendAsync(dictRec, conn, transaction: null);
        await store.AppendBatchAsync([dictRec]);
        await store.AppendBatchAsync([dictRec], conn, transaction: null);
        conn.ExecutedCommands.Count(c => c.CommandText.Contains("INSERT INTO AUDIT_RECORDS")).Should().Be(4);

        // Enlisted tx: restores non-empty prior CLIENT_IDENTIFIER, and clears when prior is null
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("outer-ora");
        using var outerTx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, outerTx);
        conn.ExecutedCommands.Last().Parameters["TenantId"].Value.Should().Be("outer-ora");

        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue(null);
        await store.AppendBatchAsync([rec], conn, outerTx);
        conn.ExecutedCommands.Last().CommandText.Should().Contain("CLEAR_IDENTIFIER");

        // Primary DbException escapes even when cleanup throws DbException or InvalidOperationException
        conn.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("INSERT INTO AUDIT_RECORDS"))
                return new FakeDbException("primary-ora-error");
            if (cmd.CommandText.Contains("CLEAR_IDENTIFIER"))
                return new FakeDbException("cleanup-ora-db-error");
            if (cmd.Parameters.Contains("TenantId") && cmd.Parameters["TenantId"].Value?.ToString() == "outer-fail")
                return new InvalidOperationException("cleanup-ora-invalidop");
            return null;
        };

        var ex1 = await ((Func<Task>)(async () => await store.AppendAsync(rec))).Should().ThrowAsync<FakeDbException>();
        ex1.Which.Message.Should().Be("primary-ora-error");

        conn.ScalarResults.Enqueue("outer-fail");
        var ex2 = await ((Func<Task>)(async () => await store.AppendAsync(rec, conn, outerTx))).Should().ThrowAsync<FakeDbException>();
        ex2.Which.Message.Should().Be("primary-ora-error");

        conn.ScalarResults.Enqueue("outer-fail");
        var ex3 = await ((Func<Task>)(async () => await store.AppendBatchAsync([rec], conn, outerTx))).Should().ThrowAsync<FakeDbException>();
        ex3.Which.Message.Should().Be("primary-ora-error");
        conn.OnCommandExecute = null;
    }

    [Fact]
    public async Task Store_EmptyStringSentinel_QueryFilters_LegacySchema_DescendingPagination_And_MapEdgeCases()
    {
        var conn = new FakeDbConnection();
        var options = new OracleAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Schema = "AUDIT",
            IncludeExtendedSecurityColumns = true
        };
        var store = new OracleAuditStore(options);

        await ((Func<Task>)(async () => await store.QueryAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = default }))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 0 }))).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1001 }))).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", From = DateTimeOffset.UtcNow, To = DateTimeOffset.UtcNow.AddMinutes(-1) }))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", ContinuationToken = "bad" }))).Should().ThrowAsync<ArgumentException>();

        // Empty-string encoding on ToParameters
        var emptyRec = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.User, "u-1", null),
            Action = AuditAction.Read,
            Resource = new AuditResource("Doc", "1"),
            Outcome = AuditOutcome.Success,
            ErrorCode = "",
            Context = new AuditContext("t-empty", "src", "", "", "", "", "", "")
            {
                ExecutionPlane = AuditExecutionPlane.Tenant,
                OrganizationId = ""
            },
            KeyId = "",
            PreviousHash = "",
            IntegrityHash = "",
            Impersonation = new AuditImpersonation("imp-1", "Support")
        };
        await store.AppendAsync(emptyRec);
        var ins = conn.ExecutedCommands.First(c => c.CommandText.Contains("INSERT INTO AUDIT.AUDIT_RECORDS"));
        const string sentinel = "\u001E__AUDIT_EMPTY__";
        ins.Parameters["ActorName"].Value.Should().Be(DBNull.Value);
        ins.Parameters["AggregateType"].Value.Should().Be(DBNull.Value);
        ins.Parameters["AggregateId"].Value.Should().Be(DBNull.Value);
        ins.Parameters["ErrorCode"].Value.Should().Be(sentinel);
        ins.Parameters["CorrelationId"].Value.Should().Be(sentinel);
        ins.Parameters["CausationId"].Value.Should().Be(sentinel);
        ins.Parameters["RequestId"].Value.Should().Be(sentinel);
        ins.Parameters["IpAddress"].Value.Should().Be(sentinel);
        ins.Parameters["UserAgent"].Value.Should().Be(sentinel);
        ins.Parameters["IdempotencyKey"].Value.Should().Be(sentinel);
        ins.Parameters["OrganizationId"].Value.Should().Be(sentinel);
        ins.Parameters["KeyId"].Value.Should().Be(sentinel);
        ins.Parameters["PreviousHash"].Value.Should().Be(sentinel);
        ins.Parameters["IntegrityHash"].Value.Should().Be(sentinel);

        // Full filters + Descending + ContinuationToken + IncludeTotalCount
        conn.ExecutedCommands.Clear();
        var ts = DateTimeOffset.UtcNow;
        var r1 = AuditRecordBuilder.BuildDefault("t-q");
        var r2 = AuditRecordBuilder.BuildDefault("t-q");
        conn.ScalarResults.Enqueue(33L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateOracle(r1, r2));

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

        qRes.TotalCount.Should().Be(33L);
        qRes.HasMore.Should().BeTrue();
        qRes.NextPageToken.Should().Be(AuditCursorToken.Create(r1.OccurredAt, r1.Id));

        var countCmd = conn.ExecutedCommands.Single(c => c.CommandText.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));
        countCmd.CommandText.Should().Contain("\"EXECUTION_PLANE\" = :ExecutionPlane");
        countCmd.CommandText.Should().Contain("\"ORGANIZATION_ID\" = :OrganizationId");
        countCmd.CommandText.Should().Contain("\"IMPERSONATOR_ID\" = :ImpersonatorId");
        countCmd.CommandText.Should().Contain("\"SECURITY_CLASSIFICATION\" = :SecurityClassification");

        var selectCmd = conn.ExecutedCommands.First(c => c.CommandText.Contains("FETCH FIRST 2 ROWS ONLY"));
        selectCmd.CommandText.Should().Contain("ORDER BY \"OCCURRED_AT\" DESC, \"ID\" DESC");
        selectCmd.Parameters["CursorId"].Value.Should().Be(cursorId.ToString("D"));

        // MapRow edge cases: sentinel decodes to "", "{}" metadata -> null, ImpersonatorId only -> null
        var sentinelRow = new object?[]
        {
            Guid.NewGuid().ToString("D"), DateTimeOffset.UtcNow, "t-m", "src", (byte)AuditActorType.User, "act", null,
            "READ", "Res", "1", null, null, (byte)AuditOutcome.Success, sentinel, sentinel, sentinel, sentinel, sentinel, sentinel,
            sentinel, sentinel, (byte)AuditExecutionPlane.Tenant, sentinel, (byte)AuditSecurityClassification.Standard,
            null, "imp-only", null, "   ", null, null, "{}", "[]", null, sentinel
        };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedOracleColumns,
            [sentinelRow]));

        var mapped = (await store.QueryAsync(new AuditQuery { TenantId = "t-m" })).Records.Single();
        mapped.ErrorCode.Should().Be(string.Empty);
        mapped.Context.CorrelationId.Should().Be(string.Empty);
        mapped.Context.OrganizationId.Should().Be(string.Empty);
        mapped.Context.Metadata.Should().BeNull();
        mapped.Impersonation.Should().BeNull();
        mapped.Changes.Should().BeNull();

        // Legacy IncludeExtendedSecurityColumns = false
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        await store.AppendAsync(r1);
        var legInsert = conn.ExecutedCommands.First(c => c.CommandText.Contains("INSERT INTO AUDIT.AUDIT_RECORDS"));
        legInsert.CommandText.Should().NotContain("\"EXECUTION_PLANE\"");
        legInsert.Parameters.Contains("KeyId").Should().BeFalse();

        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.OracleColumns, []));
        await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-leg",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-ignored",
            ImpersonatorId = "imp-ignored",
            SecurityClassification = AuditSecurityClassification.BreakGlass
        });
        var legSelect = conn.ExecutedCommands.First(c => c.CommandText.Contains("FROM AUDIT.AUDIT_RECORDS"));
        legSelect.CommandText.Should().NotContain("\"EXECUTION_PLANE\"");
    }

    [Fact]
    public async Task Verifier_SentinelDecoding_FullFields_Legacy_CleanupFailure_And_NonDbConnectionPaths()
    {
        var conn = new FakeDbConnection();
        var opts = new OracleAuditStoreOptions { ConnectionFactory = () => conn, Schema = string.Empty };
        var verifier = new OracleAuditIntegrityVerifier(opts, _hmac);

        // Signed record with empty string fields round-trips via sentinel decoding & passes HMAC
        var emptyFieldRec = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.User, "u-1", null),
            Action = AuditAction.Update,
            Resource = new AuditResource("Order", "o-1"),
            Outcome = AuditOutcome.Failure,
            ErrorCode = "",
            Context = new AuditContext("t-v", "api", "", "", "", "", "", "", new Dictionary<string, string> { ["env"] = "prod" })
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = ""
            },
            Changes = [new AuditChange("Field", "a", "b"), AuditChange.Redacted("Secret")],
            KeyId = "v1",
            Impersonation = new AuditImpersonation("imp-1", "Case", "TKT-1", "S-1", AuditActorType.User, null),
            SecurityClassification = AuditSecurityClassification.SecuritySensitive
        };
        var signed = emptyFieldRec with { IntegrityHash = _hmac.ComputeHash(emptyFieldRec, null), PreviousHash = null };
        const string sentinel = "\u001E__AUDIT_EMPTY__";
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedOracleColumns,
            [[
                signed.Id.ToString("D"), signed.OccurredAt, "t-v", "api",
                (byte)signed.Actor.Type, signed.Actor.Id, null,
                signed.Action.Code, signed.Resource.Type, signed.Resource.Id, null, null,
                (byte)signed.Outcome, sentinel, sentinel, sentinel, sentinel, sentinel, sentinel,
                sentinel, "v1", (byte)signed.Context.ExecutionPlane, sentinel, (byte)signed.SecurityClassification,
                (byte)AuditActorType.User, "imp-1", null, "Case", "TKT-1", "S-1",
                "{\"env\":\"prod\"}",
                "[{\"field\":\"Field\",\"oldValue\":\"a\",\"newValue\":\"b\",\"isRedacted\":false},{\"field\":\"Secret\",\"oldValue\":null,\"newValue\":null,\"isRedacted\":true}]",
                signed.IntegrityHash, null
            ]]));

        var resFull = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resFull.FailureReason.Should().BeNull();
        resFull.IsValid.Should().BeTrue();
        resFull.VerifiedCount.Should().Be(1);
        conn.ExecutedCommands.Last().CommandText.Should().Contain("CLEAR_IDENTIFIER");

        // Primary verifier exception is NOT masked when ClearSessionContextSafelyAsync throws DbException
        conn.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("FROM AUDIT_RECORDS"))
                return new FakeDbException("ora-verifier-query-failed");
            if (cmd.CommandText.Contains("CLEAR_IDENTIFIER"))
                return new FakeDbException("ora-verifier-cleanup-failed");
            return null;
        };
        var vEx = await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<FakeDbException>();
        vEx.Which.Message.Should().Be("ora-verifier-query-failed");
        conn.OnCommandExecute = null;

        // IncludeExtendedSecurityColumns = false
        opts.IncludeExtendedSecurityColumns = false;
        opts.Schema = "AUDIT";
        var baseRec = AuditRecordBuilder.BuildDefault("t-leg");
        var signedBase = baseRec with { IntegrityHash = _hmac.ComputeHash(baseRec, null), PreviousHash = null };
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.OracleColumns,
            [[
                signedBase.Id.ToString("D"), signedBase.OccurredAt, "t-leg", signedBase.Context.Source,
                (byte)signedBase.Actor.Type, signedBase.Actor.Id, signedBase.Actor.DisplayName,
                signedBase.Action.Code, signedBase.Resource.Type, signedBase.Resource.Id, null, null,
                (byte)signedBase.Outcome, null, null, null, null, null, null,
                "[]", signedBase.IntegrityHash, null
            ]]));
        var legRes = await verifier.VerifyChainAsync("t-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        legRes.IsValid.Should().BeTrue();
        conn.ExecutedCommands.Should().Contain(c => c.CommandText.Contains("FROM AUDIT.AUDIT_RECORDS") && !c.CommandText.Contains("\"EXECUTION_PLANE\""));

        // NonDbConnectionWrapper closed/open path for store and verifier
        var closedInner = new FakeDbConnection();
        var nonDbClosed = new NonDbConnectionWrapper(closedInner, ConnectionState.Closed);
        var nonDbStore = new OracleAuditStore(new OracleAuditStoreOptions { ConnectionFactory = () => nonDbClosed });
        await nonDbStore.AppendAsync(signedBase, nonDbClosed);
        nonDbClosed.OpenCalls.Should().Be(1);

        var openInner = new FakeDbConnection();
        openInner.Open();
        var nonDbOpen = new NonDbConnectionWrapper(openInner, ConnectionState.Open);
        opts.IncludeExtendedSecurityColumns = true;
        opts.Schema = string.Empty;
        opts.ConnectionFactory = () => nonDbOpen;
        openInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateOracle(baseRec with { IntegrityHash = signedBase.IntegrityHash, PreviousHash = null }));
        var nonDbRes = await verifier.VerifyChainAsync("t-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        nonDbRes.IsValid.Should().BeTrue();
        conn.ExecutedCommands.Count.Should().BeGreaterThan(0);
        nonDbOpen.OpenCalls.Should().Be(0);

        var closedVerInner = new FakeDbConnection();
        var nonDbClosedVer = new NonDbConnectionWrapper(closedVerInner, ConnectionState.Closed);
        opts.ConnectionFactory = () => nonDbClosedVer;
        closedVerInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateOracle(baseRec with { IntegrityHash = signedBase.IntegrityHash, PreviousHash = null }));
        (await verifier.VerifyChainAsync("t-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)).IsValid.Should().BeTrue();
        nonDbClosedVer.OpenCalls.Should().Be(1);

        var dbConn = new FakeDbConnection();
        var dbStore = new OracleAuditStore(new OracleAuditStoreOptions { ConnectionFactory = () => dbConn });
        await dbStore.QueryAsync(new AuditQuery { TenantId = "t-f", From = DateTimeOffset.UtcNow.AddDays(-1), To = null });
        await dbStore.QueryAsync(new AuditQuery { TenantId = "t-t", From = null, To = DateTimeOffset.UtcNow });
        dbConn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains(":CursorDate"));
        await dbStore.AppendBatchAsync([signedBase]);
        dbConn.BeginTransactionAsyncCalls.Should().BeGreaterThan(0);

        using var cts = new CancellationTokenSource();
        opts.ConnectionFactory = () => nonDbOpen;
        openInner.ReaderQueues.Enqueue(_ =>
        {
            cts.Cancel();
            return FakeDbDataReaderFactory.CreateOracle(baseRec with { IntegrityHash = signedBase.IntegrityHash, PreviousHash = null });
        });
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-leg", DateTimeOffset.MinValue, DateTimeOffset.UtcNow, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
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

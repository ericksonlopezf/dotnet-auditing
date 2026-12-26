// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Dapper;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Xunit;

namespace EricksonLopez.Auditing.Dapper.Tests;

public sealed class DapperMutationKillersRound2Tests
{
    private readonly HmacAuditIntegrityService _hmac = new(
        new TestAuditIntegrityProvider(),
        new HmacSha256AuditHashAlgorithm());

    /// <summary>
    /// Verifies extended projection SQL, empty metadata handling, single-execution yield break,
    /// in-loop cancellation, and non-DbConnection open/row behavior in <see cref="DapperAuditIntegrityVerifier"/>.
    /// </summary>
    [Fact]
    public async Task Verifier_ExtendedSql_EmptyMetadata_YieldBreak_InLoopCancellation_And_NonDbConnection()
    {
        var conn = new FakeDbConnection();
        var options = new DapperAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var verifier = new DapperAuditIntegrityVerifier(options, _hmac);

        var rec = (AuditRecordBuilder.Create()
            .WithTenant("t-r2-ver")
            .WithSource("svc")
            .WithActor(AuditActorType.User, "u1", "User 1")
            .WithAction(AuditAction.Update)
            .WithResource("Doc", "d1", "Folder", "f1")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("E-42")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-42")
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .WithImpersonation(new AuditImpersonation("imp-1", "Audit check", "TKT-1", "S-1", AuditActorType.Service, "Imp Svc"))
            .Build()) with
        {
            KeyId = "v1",
            Context = new AuditContext("t-r2-ver", "svc", "c-1", "ca-1", "r-1", "10.0.0.2", "Agent/2", "idem-2")
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-42"
            }
        };
        var signed = rec with { IntegrityHash = _hmac.ComputeHash(rec, null), PreviousHash = null };

        // 1. Extended projection SQL & single-query execution (kills conditional/string projection & yield break mutants)
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signed));
        var extRes = await verifier.VerifyChainAsync("t-r2-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        extRes.IsValid.Should().BeTrue();
        extRes.VerifiedCount.Should().Be(1);
        conn.ExecutedCommands.Should().ContainSingle();
        var normalizedSql = Regex.Replace(conn.ExecutedCommands[0].CommandText, "\\s+", " ");
        normalizedSql.Should().Contain("previous_hash AS PreviousHash, idempotency_key AS IdempotencyKey");
        normalizedSql.Should().Contain("key_id AS KeyId");

        // 2. MetadataJson = "" (empty string) must return null without calling JsonSerializer.Deserialize("")
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [
                [
                    signed.Id, signed.OccurredAt.UtcDateTime, "t-r2-ver", signed.Context.Source,
                    (byte)signed.Actor.Type, signed.Actor.Id, signed.Actor.DisplayName,
                    signed.Action.Code, signed.Resource.Type, signed.Resource.Id,
                    signed.Resource.AggregateType, signed.Resource.AggregateId,
                    (byte)signed.Outcome, signed.ErrorCode,
                    signed.Context.CorrelationId, signed.Context.CausationId,
                    signed.Context.RequestId, signed.Context.IpAddress, signed.Context.UserAgent,
                    signed.Context.IdempotencyKey, signed.KeyId,
                    (byte)signed.Context.ExecutionPlane, signed.Context.OrganizationId, (byte)signed.SecurityClassification,
                    (byte)AuditActorType.Service, "imp-1", "Imp Svc",
                    "Audit check", "TKT-1", "S-1",
                    "", null, signed.IntegrityHash, null
                ]
            ]));
        var emptyMetaRes = await verifier.VerifyChainAsync("t-r2-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        emptyMetaRes.IsValid.Should().BeTrue();
        emptyMetaRes.VerifiedCount.Should().Be(1);

        // 3. Cancellation triggered during row Read() hits ThrowIfCancellationRequested inside await foreach loop
        using var inLoopCts = new CancellationTokenSource();
        conn.ReaderQueues.Enqueue(_ => new CancellingOnReadDbDataReader(
            FakeDbDataReaderFactory.Create(signed),
            inLoopCts));
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync(
            "t-r2-ver",
            DateTimeOffset.MinValue,
            DateTimeOffset.UtcNow,
            inLoopCts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();

        // 4. Non-DbConnection closed -> opened by verifier before Dapper Query (CloseCalls == 0, VerifiedCount == 1)
        var nonDbInner = new FakeDbConnection();
        var nonDbConn = new TrackingNonDbConnection(nonDbInner, ConnectionState.Closed);
        options.ConnectionFactory = () => nonDbConn;
        nonDbInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signed));
        var nonDbRes = await verifier.VerifyChainAsync("t-r2-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        nonDbRes.IsValid.Should().BeTrue();
        nonDbRes.VerifiedCount.Should().Be(1);
        nonDbConn.OpenCalls.Should().Be(1);
        nonDbConn.CloseCalls.Should().Be(0);
    }

    /// <summary>
    /// Verifies extended SELECT SQL projection and all extended parameter bindings on <see cref="DapperAuditStore"/>.
    /// </summary>
    [Fact]
    public async Task Store_ExtendedSelectSql_And_AllExtendedParameterBindings()
    {
        var conn = new FakeDbConnection();
        var options = new DapperAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Dialect = DapperSqlDialect.StandardLimit,
            IncludeExtendedSecurityColumns = true
        };
        var store = new DapperAuditStore(options);

        var rec = (AuditRecordBuilder.Create()
            .WithTenant("t-r2-store")
            .WithSource("OrderSvc")
            .WithActor(AuditActorType.User, "actor-r2", "Actor R2")
            .WithAction(AuditAction.Update)
            .WithResource("Order", "ord-r2", "Customer", "cust-r2")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("ERR-R2")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-r2")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("imp-r2", "Maint", "TKT-R2", "sess-r2", AuditActorType.Service, "Imp Service"))
            .Build()) with
        {
            KeyId = "key-r2",
            Context = new AuditContext(
                "t-r2-store",
                "OrderSvc",
                "corr-r2",
                "caus-r2",
                "req-r2",
                "10.1.2.3",
                "Agent/R2",
                "idem-r2",
                new Dictionary<string, string> { ["env"] = "prod" })
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-r2"
            }
        };

        await store.AppendAsync(rec);
        await store.AppendBatchAsync([rec]);

        conn.ExecutedCommands.Should().HaveCount(2);
        foreach (var insertCmd in conn.ExecutedCommands)
        {
            insertCmd.Parameters["IdempotencyKey"].Value.Should().Be("idem-r2");
            insertCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
            insertCmd.Parameters["OrganizationId"].Value.Should().Be("org-r2");
            insertCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);
            insertCmd.Parameters["ImpersonatorType"].Value.Should().Be((byte)AuditActorType.Service);
            insertCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-r2");
            insertCmd.Parameters["ImpersonatorName"].Value.Should().Be("Imp Service");
            insertCmd.Parameters["ImpersonationJustification"].Value.Should().Be("Maint");
            insertCmd.Parameters["ImpersonationTicket"].Value.Should().Be("TKT-R2");
            insertCmd.Parameters["ImpersonationSessionId"].Value.Should().Be("sess-r2");
            insertCmd.Parameters["MetadataJson"].Value!.ToString().Should().Contain("\"env\":\"prod\"");
            insertCmd.Parameters["KeyId"].Value.Should().Be("key-r2");
        }

        // Record without impersonation binds null for ImpersonatorType and ImpersonatorName
        conn.ExecutedCommands.Clear();
        var plain = AuditRecordBuilder.BuildDefault("t-r2-store");
        await store.AppendAsync(plain);
        var plainCmd = conn.ExecutedCommands[0];
        var impTypeVal = plainCmd.Parameters["ImpersonatorType"].Value;
        (impTypeVal is null || impTypeVal == DBNull.Value).Should().BeTrue();
        var impNameVal = plainCmd.Parameters["ImpersonatorName"].Value;
        (impNameVal is null || impNameVal == DBNull.Value).Should().BeTrue();

        // Extended SELECT projection for QueryAsync and GetByIdAsync
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(rec));
        await store.QueryAsync(new AuditQuery { TenantId = "t-r2-store" });
        var querySql = Regex.Replace(conn.ExecutedCommands[0].CommandText, "\\s+", " ");
        querySql.Should().Contain("previous_hash AS PreviousHash, idempotency_key AS IdempotencyKey");
        querySql.Should().Contain("key_id AS KeyId");

        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(rec));
        await store.GetByIdAsync(rec.Id, "t-r2-store");
        var getByIdSql = Regex.Replace(conn.ExecutedCommands[0].CommandText, "\\s+", " ");
        getByIdSql.Should().Contain("previous_hash AS PreviousHash, idempotency_key AS IdempotencyKey");
        getByIdSql.Should().Contain("key_id AS KeyId");
    }

    private sealed class CancellingOnReadDbDataReader(DbDataReader inner, CancellationTokenSource cts) : DbDataReader
    {
        public override int FieldCount => inner.FieldCount;
        public override bool HasRows => inner.HasRows;
        public override bool IsClosed => inner.IsClosed;
        public override int RecordsAffected => inner.RecordsAffected;
        public override int Depth => inner.Depth;
        public override object this[int ordinal] => inner[ordinal];
        public override object this[string name] => inner[name];

        public override bool Read()
        {
            var hasRow = inner.Read();
            if (hasRow)
            {
                cts.Cancel();
            }
            return hasRow;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());
        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
        public override char GetChar(int ordinal) => inner.GetChar(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
        public override System.Collections.IEnumerator GetEnumerator() => inner.GetEnumerator();

        [UnconditionalSuppressMessage("Trimming", "IL2073", Justification = "Forwards test reader field type.")]
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
        public override string GetName(int ordinal) => inner.GetName(ordinal);
        public override int GetOrdinal(string name) => inner.GetOrdinal(name);
        public override string GetString(int ordinal) => inner.GetString(ordinal);
        public override object GetValue(int ordinal) => inner.GetValue(ordinal);
        public override int GetValues(object[] values) => inner.GetValues(values);
        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
        public override bool NextResult() => inner.NextResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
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

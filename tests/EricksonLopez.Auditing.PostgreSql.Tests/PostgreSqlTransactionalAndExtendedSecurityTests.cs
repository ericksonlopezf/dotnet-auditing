// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Xunit;

namespace EricksonLopez.Auditing.PostgreSql.Tests;

public sealed class PostgreSqlTransactionalAndExtendedSecurityTests
{
    private static readonly string[] ExtendedPostgresColumns = new[]
    {
        "Id", "OccurredAt", "TenantId", "Source", "ActorType", "ActorId", "ActorName",
        "ActionCode", "ResourceType", "ResourceId", "AggregateType", "AggregateId",
        "Outcome", "ErrorCode", "CorrelationId", "CausationId", "RequestId", "IpAddress", "UserAgent", "IdempotencyKey",
        "ChangesJson", "IntegrityHash", "PreviousHash",
        "ExecutionPlane", "OrganizationId", "SecurityClassification",
        "ImpersonatorType", "ImpersonatorId", "ImpersonatorName",
        "ImpersonationJustification", "ImpersonationTicket", "ImpersonationSessionId", "MetadataJson"
    };

    private static readonly string[] ExtendedVerifierColumns = new[]
    {
        "Id", "OccurredAt", "TenantId", "Source", "ActorType", "ActorId", "ActorName",
        "ActionCode", "ResourceType", "ResourceId", "AggregateType", "AggregateId",
        "Outcome", "ErrorCode", "CorrelationId", "CausationId", "RequestId", "IpAddress", "UserAgent",
        "ChangesJson", "IntegrityHash", "PreviousHash",
        "IdempotencyKey", "ExecutionPlane", "OrganizationId", "SecurityClassification",
        "ImpersonatorType", "ImpersonatorId", "ImpersonatorName",
        "ImpersonationJustification", "ImpersonationTicket", "ImpersonationSessionId"
    };

    private static readonly string[] ExtendedGucColumns = new[] { "TenantId", "ExecutionPlane", "OrganizationId" };
    private static readonly string[] BaseGucColumns = new[] { "TenantId" };

    private readonly HmacAuditIntegrityService _hmac = new(
        new TestAuditIntegrityProvider(),
        new HmacSha256AuditHashAlgorithm());

    [Fact]
    public async Task AppendAsync_EnlistedInActiveUnitOfWorkTransaction_SavesSetsAndRestoresRlsGucsWithoutCommittingCallerTx()
    {
        var uowConn = new FakeDbConnection();
        uowConn.Open();
        using var uowTx = uowConn.BeginTransaction();

        var sut = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => throw new InvalidOperationException("Factory must not be called when connection is enlisted."),
            IncludeExtendedSecurityColumns = true
        });

        // Enqueue saved GUC row representing caller's active TENANT transaction context before control-plane audit insert
        uowConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ExtendedGucColumns,
            new List<object?[]> { new object?[] { "caller-tenant-original", "TENANT", "caller-company-original" } }));

        var record = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithTenant("target-tenant-99")
            .WithSource("SupportImpersonationHandler")
            .WithActor(AuditActorType.User, "target-user-1")
            .WithAction(AuditAction.ImpersonationStarted)
            .WithResource("ImpersonationSession", "imp-99")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("target-company-99")
            .WithSupportImpersonation("support-op-1", "SUP-990", "Customer ticket troubleshooting", "imp-99")
            .WithMetadata("Ticket", "SUP-990")
            .Build();

        await sut.AppendAsync(record, uowConn, uowTx);

        // 1: Save GUC, 2: Set GUC, 3: INSERT, 4: Restore GUC
        uowConn.ExecutedCommands.Should().HaveCount(4);
        uowConn.ExecutedCommands[0].CommandText.Should().Contain("current_setting('audit.tenant_id', true)");

        uowConn.ExecutedCommands[1].CommandText.Should().Contain("set_config('audit.execution_plane'");
        uowConn.ExecutedCommands[1].Parameters["TenantId"].Value.Should().Be("target-tenant-99");
        uowConn.ExecutedCommands[1].Parameters["ExecutionPlane"].Value.Should().Be("CONTROL");
        uowConn.ExecutedCommands[1].Parameters["OrganizationId"].Value.Should().Be("target-company-99");

        uowConn.ExecutedCommands[2].CommandText.Should().Contain("INSERT INTO audit.records");
        uowConn.ExecutedCommands[2].Parameters["ImpersonatorId"].Value.Should().Be("support-op-1");

        uowConn.ExecutedCommands[3].Parameters["TenantId"].Value.Should().Be("caller-tenant-original");
        uowConn.ExecutedCommands[3].Parameters["ExecutionPlane"].Value.Should().Be("TENANT");
        uowConn.ExecutedCommands[3].Parameters["OrganizationId"].Value.Should().Be("caller-company-original");

        ((FakeDbTransaction)uowTx).Committed.Should().BeFalse();
    }

    [Fact]
    public async Task AppendAsync_And_AppendBatchAsync_WithConnectionOnlyOrBaselineTransaction_HandlesLocalAndSavedGucs()
    {
        var conn = new FakeDbConnection();
        var sut = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = false
        });

        var r1 = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithTenant("t-local")
            .WithActor(AuditActorType.User, "u1")
            .WithAction(AuditAction.Create)
            .WithResource("Order", "1")
            .Build();

        // Enlist connection with null transaction -> creates and commits local transaction
        await sut.AppendAsync(r1, conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle();
        conn.CreatedTransactions[0].Committed.Should().BeTrue();

        await sut.AppendBatchAsync(new[] { r1 }, conn, transaction: null);
        conn.CreatedTransactions.Should().HaveCount(2);
        conn.CreatedTransactions[1].Committed.Should().BeTrue();

        // Enlist batch with active transaction under baseline schema -> saves & restores audit.tenant_id
        using var activeTx = conn.BeginTransaction();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            BaseGucColumns,
            new List<object?[]> { new object?[] { "prev-tenant" } }));

        await sut.AppendBatchAsync(new[] { r1 }, conn, activeTx);
        ((FakeDbTransaction)activeTx).Committed.Should().BeFalse();
        conn.ExecutedCommands[^1].Parameters["TenantId"].Value.Should().Be("prev-tenant");

        await sut.AppendBatchAsync(Array.Empty<AuditRecord>(), conn, activeTx);

        Func<Task> nullRec = async () => await sut.AppendAsync(null!, conn, activeTx);
        await nullRec.Should().ThrowAsync<ArgumentNullException>();
        Func<Task> nullConn = async () => await sut.AppendAsync(r1, null!, activeTx);
        await nullConn.Should().ThrowAsync<ArgumentNullException>();
        Func<Task> nullBatch = async () => await sut.AppendBatchAsync(null!, conn, activeTx);
        await nullBatch.Should().ThrowAsync<ArgumentNullException>();
        Func<Task> nullBatchConn = async () => await sut.AppendBatchAsync(new[] { r1 }, null!, activeTx);
        await nullBatchConn.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ExtendedSecuritySchema_QueryAndVerifyChain_DetectsTamperingOnGenesisAndImpersonationFields()
    {
        var conn = new FakeDbConnection();
        var options = new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var store = new PostgreSqlAuditStore(options);
        var verifier = new PostgreSqlAuditIntegrityVerifier(options, _hmac);

        var now = DateTimeOffset.FromUnixTimeMilliseconds(1760000000000);
        var record = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithId(Guid.Parse("99999999-9999-7999-8999-999999999999"))
            .WithOccurredAt(now)
            .WithTenant("control-plane")
            .WithSource("BootstrapHandler")
            .WithActor(AuditActorType.User, "genesis-root", "System Genesis")
            .WithAction(AuditAction.GenesisBootstrap)
            .WithResource("User", "genesis-root")
            .WithIdempotencyKey("idem-genesis")
            .WithOrganizationId("org-platform")
            .AsGenesisActivity(AuditExecutionPlane.Bootstrap)
            .WithMetadata("Stage", "InitialSeed")
            .Build();

        var validHash = _hmac.ComputeHash(record, null);
        var signedRecord = record with { IntegrityHash = validHash };

        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ExtendedPostgresColumns,
            new List<object?[]>
            {
                new object?[]
                {
                    signedRecord.Id, now.UtcDateTime, "control-plane", "BootstrapHandler",
                    (byte)AuditActorType.User, "genesis-root", "System Genesis",
                    "GenesisBootstrap", "User", "genesis-root", null, null,
                    (byte)AuditOutcome.Success, null, null, null, null, null, null, "idem-genesis",
                    null, validHash, null,
                    (byte)AuditExecutionPlane.Bootstrap, "org-platform", (byte)AuditSecurityClassification.Genesis,
                    null, null, null, null, null, null, "{\"Stage\":\"InitialSeed\"}"
                }
            }));

        var queryRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "control-plane",
            ExecutionPlane = AuditExecutionPlane.Bootstrap,
            OrganizationId = "org-platform",
            SecurityClassification = AuditSecurityClassification.Genesis
        });

        queryRes.Records.Should().ContainSingle();
        queryRes.Records[0].SecurityClassification.Should().Be(AuditSecurityClassification.Genesis);
        queryRes.Records[0].Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Bootstrap);
        queryRes.Records[0].Context.Metadata!["Stage"].Should().Be("InitialSeed");

        // Verify valid chain with extended columns
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ExtendedVerifierColumns,
            new List<object?[]>
            {
                new object?[]
                {
                    signedRecord.Id, now.UtcDateTime, "control-plane", "BootstrapHandler",
                    (byte)AuditActorType.User, "genesis-root", "System Genesis",
                    "GenesisBootstrap", "User", "genesis-root", null, null,
                    (byte)AuditOutcome.Success, null, null, null, null, null, null,
                    null, validHash, null,
                    "idem-genesis", (byte)AuditExecutionPlane.Bootstrap, "org-platform", (byte)AuditSecurityClassification.Genesis,
                    null, null, null, null, null, null
                }
            }));

        var validVerify = await verifier.VerifyChainAsync("control-plane", now.AddHours(-1), now.AddHours(1));
        validVerify.IsValid.Should().BeTrue();
        validVerify.VerifiedCount.Should().Be(1);

        // Tamper SecurityClassification in DB from Genesis -> Standard: verifier MUST catch tamper!
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ExtendedVerifierColumns,
            new List<object?[]>
            {
                new object?[]
                {
                    signedRecord.Id, now.UtcDateTime, "control-plane", "BootstrapHandler",
                    (byte)AuditActorType.User, "genesis-root", "System Genesis",
                    "GenesisBootstrap", "User", "genesis-root", null, null,
                    (byte)AuditOutcome.Success, null, null, null, null, null, null,
                    null, validHash, null,
                    "idem-genesis", (byte)AuditExecutionPlane.Bootstrap, "org-platform", (byte)AuditSecurityClassification.Standard,
                    null, null, null, null, null, null
                }
            }));

        var tamperedVerify = await verifier.VerifyChainAsync("control-plane", now.AddHours(-1), now.AddHours(1));
        tamperedVerify.IsValid.Should().BeFalse();
        tamperedVerify.FirstFailedRecordId.Should().Be(signedRecord.Id);
    }
}

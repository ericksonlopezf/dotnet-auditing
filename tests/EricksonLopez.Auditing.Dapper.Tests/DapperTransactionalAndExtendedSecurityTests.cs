// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Tests.Common;
using Xunit;

namespace EricksonLopez.Auditing.Dapper.Tests;

public sealed class DapperTransactionalAndExtendedSecurityTests
{
    private static readonly string[] ExtendedDapperColumns = new[]
    {
        "Id", "OccurredAt", "TenantId", "Source", "ActorType", "ActorId", "ActorName",
        "ActionCode", "ResourceType", "ResourceId", "AggregateType", "AggregateId",
        "Outcome", "ErrorCode", "CorrelationId", "CausationId", "RequestId", "IpAddress", "UserAgent",
        "ChangesJson", "IntegrityHash", "PreviousHash",
        "IdempotencyKey", "ExecutionPlane", "OrganizationId", "SecurityClassification",
        "ImpersonatorType", "ImpersonatorId", "ImpersonatorName",
        "ImpersonationJustification", "ImpersonationTicket", "ImpersonationSessionId", "MetadataJson"
    };

    [Fact]
    public async Task AppendAsync_And_AppendBatchAsync_WithEnlistedConnectionAndTransaction_DoNotCommitCallerTransaction()
    {
        var factoryConn = new FakeDbConnection();
        var sut = new DapperAuditStore(new DapperAuditStoreOptions
        {
            ConnectionFactory = () => factoryConn
        });

        var uowConn = new FakeDbConnection();
        uowConn.Open();
        using var uowTx = uowConn.BeginTransaction();

        var r1 = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithTenant("tenant-uow")
            .WithActor(AuditActorType.User, "u1")
            .WithAction(AuditAction.Create)
            .WithResource("Sale", "sale-1")
            .Build();

        var r2 = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithTenant("tenant-uow")
            .WithActor(AuditActorType.User, "u1")
            .WithAction(AuditAction.Update)
            .WithResource("Sale", "sale-2")
            .Build();

        await sut.AppendAsync(r1, uowConn, uowTx);
        await sut.AppendBatchAsync(new[] { r2 }, uowConn, uowTx);
        await sut.AppendBatchAsync(Array.Empty<AuditRecord>(), uowConn, uowTx);

        factoryConn.ExecutedCommands.Should().BeEmpty();
        uowConn.ExecutedCommands.Should().HaveCount(2);
        ((FakeDbTransaction)uowTx).Committed.Should().BeFalse();

        Func<Task> nullRecord = async () => await sut.AppendAsync(null!, uowConn, uowTx);
        await nullRecord.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullConn = async () => await sut.AppendAsync(r1, null!, uowTx);
        await nullConn.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullBatch = async () => await sut.AppendBatchAsync(null!, uowConn, uowTx);
        await nullBatch.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullBatchConn = async () => await sut.AppendBatchAsync(new[] { r1 }, null!, uowTx);
        await nullBatchConn.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ExtendedSecurityColumns_AppendQueryAndGetById_PersistsAndMapsAllFields()
    {
        var conn = new FakeDbConnection();
        var sut = new DapperAuditStore(new DapperAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Table = "security_audit_logs",
            IncludeExtendedSecurityColumns = true
        });

        var recordId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 11, 21, 20, 0, 0, TimeSpan.Zero);
        var record = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithId(recordId)
            .WithOccurredAt(now)
            .WithTenant("tenant-1")
            .WithSource("IdentityService")
            .WithActor(AuditActorType.User, "customer-admin", "Customer Admin")
            .WithAction(AuditAction.ImpersonationStarted)
            .WithResource("ImpersonationSession", "sess-55")
            .WithOutcome(AuditOutcome.Success)
            .WithCorrelationId("corr-55")
            .WithIdempotencyKey("idem-55")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("company-55")
            .WithSupportImpersonation("support-op-5", "SUP-55", "Authorized support intervention", "sess-55", "Support Operator")
            .WithMetadata("TicketSystem", "Helpdesk")
            .Build();

        await sut.AppendAsync(record);

        conn.ExecutedCommands.Should().ContainSingle();
        var insertCmd = conn.ExecutedCommands[0];
        insertCmd.CommandText.Should().Contain("execution_plane, organization_id, security_classification");
        insertCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        insertCmd.Parameters["OrganizationId"].Value.Should().Be("company-55");
        insertCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.PrivilegedControl);
        insertCmd.Parameters["ImpersonatorId"].Value.Should().Be("support-op-5");
        insertCmd.Parameters["ImpersonationJustification"].Value.Should().Be("Authorized support intervention");
        insertCmd.Parameters["ImpersonationTicket"].Value.Should().Be("SUP-55");
        insertCmd.Parameters["ImpersonationSessionId"].Value.Should().Be("sess-55");
        insertCmd.Parameters["MetadataJson"].Value!.ToString().Should().Contain("Helpdesk");

        var extendedRow = new List<object?[]>
        {
            new object?[]
            {
                recordId, now.UtcDateTime, "tenant-1", "IdentityService",
                (byte)AuditActorType.User, "customer-admin", "Customer Admin",
                "ImpersonationStarted", "ImpersonationSession", "sess-55", null, null,
                (byte)AuditOutcome.Success, null, "corr-55", null, null, null, null,
                null, "hash-55", null,
                "idem-55", (byte)AuditExecutionPlane.Control, "company-55", (byte)AuditSecurityClassification.PrivilegedControl,
                (byte)AuditActorType.User, "support-op-5", "Support Operator",
                "Authorized support intervention", "SUP-55", "sess-55", "{\"TicketSystem\":\"Helpdesk\"}"
            }
        };

        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(ExtendedDapperColumns, extendedRow));

        var queryResult = await sut.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-1",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "company-55",
            ImpersonatorId = "support-op-5",
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        });

        var selectCmd = conn.ExecutedCommands[1];
        selectCmd.CommandText.Should().Contain("execution_plane = @ExecutionPlane");
        selectCmd.CommandText.Should().Contain("organization_id = @OrganizationId");
        selectCmd.CommandText.Should().Contain("impersonator_id = @ImpersonatorId");
        selectCmd.CommandText.Should().Contain("security_classification = @SecurityClassification");

        queryResult.Records.Should().ContainSingle();
        var mapped = queryResult.Records[0];
        mapped.Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Control);
        mapped.Context.OrganizationId.Should().Be("company-55");
        mapped.Context.IdempotencyKey.Should().Be("idem-55");
        mapped.Context.Metadata.Should().NotBeNull();
        mapped.Context.Metadata!["TicketSystem"].Should().Be("Helpdesk");
        mapped.SecurityClassification.Should().Be(AuditSecurityClassification.PrivilegedControl);
        mapped.Impersonation.Should().NotBeNull();
        mapped.Impersonation!.ImpersonatorId.Should().Be("support-op-5");
        mapped.Impersonation.Justification.Should().Be("Authorized support intervention");
        mapped.Impersonation.TicketReference.Should().Be("SUP-55");
        mapped.Impersonation.SessionId.Should().Be("sess-55");

        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(ExtendedDapperColumns, extendedRow));
        var fetchedById = await sut.GetByIdAsync(recordId, "tenant-1");
        fetchedById.Should().NotBeNull();
        fetchedById!.Impersonation!.ImpersonatorId.Should().Be("support-op-5");
    }
}

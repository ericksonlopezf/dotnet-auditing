// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Auditing.Testing.Tests;

public sealed class InMemorySecurityAlertSinkAndStoreFiltersTests
{
    [Fact]
    public async Task InMemoryAuditSecurityAlertSink_EmitFilterAndClear_BehavesDeterministically()
    {
        var sink = new InMemoryAuditSecurityAlertSink();
        var record = AuditRecordBuilder.Create()
            .WithTenant("control-plane")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-1")
            .WithSecurityClassification(AuditSecurityClassification.Genesis)
            .WithMetadata("Reason", "EmergencyRotation")
            .Build();

        var alert = new AuditSecurityAlert(
            Guid.NewGuid(),
            AuditSecuritySeverity.Critical,
            "GENESIS_ACCOUNT_ACTIVITY",
            "Genesis action recorded.",
            record,
            DateTimeOffset.UtcNow);

        await sink.EmitAlertAsync(alert);
        sink.Count.Should().Be(1);
        sink.Alerts.Should().ContainSingle();
        sink.ForCode("GENESIS_ACCOUNT_ACTIVITY").Should().ContainSingle();
        sink.ForSeverity(AuditSecuritySeverity.Critical).Should().ContainSingle();

        Func<Task> nullEmit = async () => await sink.EmitAlertAsync(null!);
        await nullEmit.Should().ThrowAsync<ArgumentNullException>();

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Func<Task> cancelledEmit = async () => await sink.EmitAlertAsync(alert, cts.Token);
        await cancelledEmit.Should().ThrowAsync<OperationCanceledException>();

        Action invalidCode = () => _ = sink.ForCode("  ");
        invalidCode.Should().Throw<ArgumentException>();

        sink.Clear();
        sink.Count.Should().Be(0);
    }

    [Fact]
    public async Task InMemoryAuditStore_ExtendedPlaneOrganizationImpersonatorAndClassificationFilters_FilterAccurately()
    {
        var store = new InMemoryAuditStore();

        var rControl = AuditRecordBuilder.Create()
            .WithTenant("tenant-1")
            .WithActor(AuditActorType.User, "customer-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("company-a")
            .WithImpersonation(AuditImpersonation.ForSupportSession("sup-1", "SUP-1", "Support"))
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .Build();

        var rTenant = AuditRecordBuilder.Create()
            .WithTenant("tenant-1")
            .WithActor(AuditActorType.User, "customer-1")
            .WithExecutionPlane(AuditExecutionPlane.Tenant)
            .WithOrganizationId("company-b")
            .WithSecurityClassification(AuditSecurityClassification.Standard)
            .Build();

        await store.AppendBatchAsync(new[] { rControl, rTenant });

        store.ForPlane(AuditExecutionPlane.Control).Should().ContainSingle().Which.Id.Should().Be(rControl.Id);
        store.ForImpersonator("sup-1").Should().ContainSingle().Which.Id.Should().Be(rControl.Id);

        var queryRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-1",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "company-a",
            ImpersonatorId = "sup-1",
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        });

        queryRes.Records.Should().ContainSingle().Which.Id.Should().Be(rControl.Id);
    }
}

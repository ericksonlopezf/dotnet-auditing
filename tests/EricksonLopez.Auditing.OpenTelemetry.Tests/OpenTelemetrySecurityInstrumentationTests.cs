// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Auditing.OpenTelemetry.Tests;

public sealed class OpenTelemetrySecurityInstrumentationTests
{
    [Fact]
    public async Task AppendAsync_And_AppendBatchAsync_PrivilegedAndImpersonatedRecords_SetSemanticTagsAndIncrementPrivilegedMetric()
    {
        var privilegedCount = 0L;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == AuditMetrics.MeterName && inst.Name == "audit.privileged_security_records")
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, val, _, _) => privilegedCount += val);
        meterListener.Start();

        Activity? lastActivity = null;
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = act => lastActivity = act
        };
        ActivitySource.AddActivityListener(activityListener);

        var inner = new OpenTelemetryDecoratorTests.FakeAuditStore();
        var sut = new OpenTelemetryAuditStoreDecorator(inner);

        var impersonatedRecord = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.User, "tenant-usr-1"),
            Action = AuditAction.ImpersonationStarted,
            Resource = new AuditResource("ImpersonationSession", "sess-42"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("tenant-42", "SupportPortal")
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "company-42"
            },
            SecurityClassification = AuditSecurityClassification.PrivilegedControl,
            Impersonation = AuditImpersonation.ForSupportSession("sup-op-1", "SUP-42", "Authorized support", "sess-42")
        };

        await sut.AppendAsync(impersonatedRecord);

        lastActivity.Should().NotBeNull();
        lastActivity!.GetTagItem(AuditActivitySource.Tags.ExecutionPlane).Should().Be("CONTROL");
        lastActivity.GetTagItem(AuditActivitySource.Tags.OrganizationId).Should().Be("company-42");
        lastActivity.GetTagItem(AuditActivitySource.Tags.SecurityClassification).Should().Be("PrivilegedControl");
        lastActivity.GetTagItem(AuditActivitySource.Tags.ImpersonatorId).Should().Be("sup-op-1");
        lastActivity.GetTagItem(AuditActivitySource.Tags.ImpersonationTicket).Should().Be("SUP-42");
        lastActivity.GetTagItem(AuditActivitySource.Tags.ImpersonationSessionId).Should().Be("sess-42");

        var genesisRecord = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.User, "genesis"),
            Action = AuditAction.GenesisBootstrap,
            Resource = new AuditResource("User", "genesis"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("bootstrap", "Bootstrapper")
            {
                ExecutionPlane = AuditExecutionPlane.Bootstrap
            },
            SecurityClassification = AuditSecurityClassification.Genesis
        };

        var standardRecord = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.User, "u-std"),
            Action = AuditAction.Read,
            Resource = new AuditResource("Order", "ord-1"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("bootstrap", "OrderService")
        };

        await sut.AppendBatchAsync(new[] { genesisRecord, standardRecord });

        privilegedCount.Should().Be(2L);
    }
}

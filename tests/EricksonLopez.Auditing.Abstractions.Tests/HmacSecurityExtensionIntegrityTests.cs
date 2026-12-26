// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Xunit;

namespace EricksonLopez.Auditing.Abstractions.Tests;

public sealed class HmacSecurityExtensionIntegrityTests
{
    private readonly HmacAuditIntegrityService _service = new(
        new TestAuditIntegrityProvider(),
        new HmacSha256AuditHashAlgorithm());

    [Theory]
    [InlineData("ExecutionPlane")]
    [InlineData("OrganizationId")]
    [InlineData("SecurityClassification")]
    [InlineData("ImpersonatorType")]
    [InlineData("ImpersonatorId")]
    [InlineData("ImpersonatorDisplayName")]
    [InlineData("Justification")]
    [InlineData("TicketReference")]
    [InlineData("SessionId")]
    [InlineData("StripImpersonation")]
    [InlineData("StripAllExtensions")]
    public void Verify_TamperedExtendedSecurityField_ReturnsFalse(string tamperTarget)
    {
        var baseRecord = new AuditRecord
        {
            Id = Guid.Parse("77777777-7777-7777-7777-777777777777"),
            OccurredAt = DateTimeOffset.FromUnixTimeMilliseconds(1750000000000),
            Actor = new AuditActor(AuditActorType.User, "tenant-user-1", "Tenant User"),
            Action = AuditAction.Update,
            Resource = new AuditResource("Subscription", "sub-1"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("tenant-1", "SupportPortal")
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-100"
            },
            SecurityClassification = AuditSecurityClassification.PrivilegedControl,
            Impersonation = new AuditImpersonation(
                ImpersonatorId: "support-op-1",
                Justification: "Authorized tenant configuration repair",
                TicketReference: "SUP-501",
                SessionId: "sess-901",
                ImpersonatorType: AuditActorType.User,
                ImpersonatorDisplayName: "Support Engineer")
        };

        var validHash = _service.ComputeHash(baseRecord, "prev-chain-hash");
        var signedRecord = baseRecord with
        {
            PreviousHash = "prev-chain-hash",
            IntegrityHash = validHash
        };

        _service.Verify(signedRecord).Should().BeTrue();

        var tampered = tamperTarget switch
        {
            "ExecutionPlane" => signedRecord with { Context = signedRecord.Context with { ExecutionPlane = AuditExecutionPlane.Tenant } },
            "OrganizationId" => signedRecord with { Context = signedRecord.Context with { OrganizationId = "org-tampered" } },
            "SecurityClassification" => signedRecord with { SecurityClassification = AuditSecurityClassification.Standard },
            "ImpersonatorType" => signedRecord with { Impersonation = signedRecord.Impersonation! with { ImpersonatorType = AuditActorType.Service } },
            "ImpersonatorId" => signedRecord with { Impersonation = signedRecord.Impersonation! with { ImpersonatorId = "attacker-op" } },
            "ImpersonatorDisplayName" => signedRecord with { Impersonation = signedRecord.Impersonation! with { ImpersonatorDisplayName = "Spoofed Name" } },
            "Justification" => signedRecord with { Impersonation = signedRecord.Impersonation! with { Justification = "Forged justification" } },
            "TicketReference" => signedRecord with { Impersonation = signedRecord.Impersonation! with { TicketReference = "SUP-999" } },
            "SessionId" => signedRecord with { Impersonation = signedRecord.Impersonation! with { SessionId = "sess-forged" } },
            "StripImpersonation" => signedRecord with { Impersonation = null },
            "StripAllExtensions" => signedRecord with
            {
                Context = signedRecord.Context with { ExecutionPlane = AuditExecutionPlane.Unspecified, OrganizationId = null },
                SecurityClassification = AuditSecurityClassification.Standard,
                Impersonation = null
            },
            _ => throw new ArgumentOutOfRangeException(nameof(tamperTarget))
        };

        _service.Verify(tampered).Should().BeFalse();
    }

    [Fact]
    public void Verify_BaselineRecordInjectedWithPlaneOrGenesisClassification_ReturnsFalse()
    {
        var baseline = new AuditRecord
        {
            Id = Guid.Parse("88888888-8888-8888-8888-888888888888"),
            OccurredAt = DateTimeOffset.FromUnixTimeMilliseconds(1750000000000),
            Actor = new AuditActor(AuditActorType.User, "usr-1"),
            Action = AuditAction.Read,
            Resource = new AuditResource("Invoice", "inv-1"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("tenant-1", "BillingApi")
        };

        var hash = _service.ComputeHash(baseline, null);
        var signed = baseline with { IntegrityHash = hash };
        _service.Verify(signed).Should().BeTrue();

        var injectedGenesis = signed with { SecurityClassification = AuditSecurityClassification.Genesis };
        _service.Verify(injectedGenesis).Should().BeFalse();
    }
}

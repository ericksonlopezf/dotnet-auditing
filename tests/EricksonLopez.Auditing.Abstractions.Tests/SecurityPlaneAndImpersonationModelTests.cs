// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Auditing.Abstractions.Tests;

public sealed class SecurityPlaneAndImpersonationModelTests
{
    [Theory]
    [InlineData(AuditExecutionPlane.Unspecified, "UNSPECIFIED")]
    [InlineData(AuditExecutionPlane.Tenant, "TENANT")]
    [InlineData(AuditExecutionPlane.Control, "CONTROL")]
    [InlineData(AuditExecutionPlane.Service, "M2M")]
    [InlineData(AuditExecutionPlane.Bootstrap, "BOOTSTRAP")]
    public void ToWireCode_DefinedPlanes_ReturnsCanonicalWireString(AuditExecutionPlane plane, string expected)
    {
        plane.ToWireCode().Should().Be(expected);
    }

    [Fact]
    public void ToWireCode_UndefinedPlaneValue_ThrowsArgumentOutOfRangeException()
    {
        var invalid = (AuditExecutionPlane)99;
        Action act = () => _ = invalid.ToWireCode();
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("plane");
    }

    [Theory]
    [InlineData("TENANT", AuditExecutionPlane.Tenant)]
    [InlineData("tenant", AuditExecutionPlane.Tenant)]
    [InlineData("CONTROL", AuditExecutionPlane.Control)]
    [InlineData("control", AuditExecutionPlane.Control)]
    [InlineData("M2M", AuditExecutionPlane.Service)]
    [InlineData("m2m", AuditExecutionPlane.Service)]
    [InlineData("SERVICE", AuditExecutionPlane.Service)]
    [InlineData("BOOTSTRAP", AuditExecutionPlane.Bootstrap)]
    [InlineData("UNSPECIFIED", AuditExecutionPlane.Unspecified)]
    public void TryParseWireCode_ValidStrings_ReturnsTrueAndExpectedPlane(string raw, AuditExecutionPlane expected)
    {
        var ok = AuditExecutionPlaneExtensions.TryParseWireCode(raw, out var parsed);
        ok.Should().BeTrue();
        parsed.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UNKNOWN_PLANE")]
    public void TryParseWireCode_NullWhitespaceOrInvalidStrings_ReturnsFalse(string? raw)
    {
        var ok = AuditExecutionPlaneExtensions.TryParseWireCode(raw, out var parsed);
        ok.Should().BeFalse();
        parsed.Should().Be(AuditExecutionPlane.Unspecified);
    }

    [Fact]
    public void AuditImpersonation_ConstructorAndSupportFactory_TrimsAndPreservesFields()
    {
        var imp = AuditImpersonation.ForSupportSession(
            impersonatorId: "  sup-op-01  ",
            ticketReference: "  SUP-2026-9001  ",
            justification: "  Investigating customer billing discrepancy  ",
            sessionId: "  imp-sess-77  ",
            impersonatorDisplayName: "Platform Support Lead");

        imp.ImpersonatorId.Should().Be("sup-op-01");
        imp.TicketReference.Should().Be("SUP-2026-9001");
        imp.Justification.Should().Be("Investigating customer billing discrepancy");
        imp.SessionId.Should().Be("imp-sess-77");
        imp.ImpersonatorType.Should().Be(AuditActorType.User);
        imp.ImpersonatorDisplayName.Should().Be("Platform Support Lead");

        var updated = imp with
        {
            ImpersonatorId = "sup-op-02",
            Justification = "Escalated tier-3 diagnosis",
            TicketReference = "SUP-2026-9002",
            SessionId = null
        };
        updated.ImpersonatorId.Should().Be("sup-op-02");
        updated.Justification.Should().Be("Escalated tier-3 diagnosis");
        updated.TicketReference.Should().Be("SUP-2026-9002");
        updated.SessionId.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "Valid reason")]
    [InlineData("", "Valid reason")]
    [InlineData("   ", "Valid reason")]
    [InlineData("op-1", null)]
    [InlineData("op-1", "")]
    [InlineData("op-1", "   ")]
    public void AuditImpersonation_InvalidRequiredArguments_ThrowsArgumentException(string? impersonatorId, string? justification)
    {
        Action act = () => _ = new AuditImpersonation(impersonatorId!, justification!);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AuditImpersonation_WhitespaceOptionalArgumentsAndSupportFactoryGuards_ThrowArgumentException()
    {
        Action emptyTicket = () => _ = new AuditImpersonation("op-1", "Reason", TicketReference: "   ");
        emptyTicket.Should().Throw<ArgumentException>();

        Action emptySession = () => _ = new AuditImpersonation("op-1", "Reason", SessionId: "");
        emptySession.Should().Throw<ArgumentException>();

        Action supportNullTicket = () => _ = AuditImpersonation.ForSupportSession("op-1", "  ", "Reason");
        supportNullTicket.Should().Throw<ArgumentException>();

        var valid = new AuditImpersonation("op-1", "Reason");
        Action initInvalidActor = () => _ = valid with { ImpersonatorId = " " };
        initInvalidActor.Should().Throw<ArgumentException>();

        Action initInvalidReason = () => _ = valid with { Justification = "" };
        initInvalidReason.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ValidateTarget_EnforcesSelfImpersonationSystemActorAndGenesisBreakGlassCeiling()
    {
        var imp = AuditImpersonation.ForSupportSession("operator-1", "SUP-100", "Support investigation");

        Action nullActor = () => imp.ValidateTarget(null!);
        nullActor.Should().Throw<ArgumentNullException>();

        Action selfImpersonation = () => imp.ValidateTarget(new AuditActor(AuditActorType.User, "operator-1"));
        selfImpersonation.Should().Throw<InvalidOperationException>()
            .WithMessage("*Self-impersonation is prohibited*");

        Action anonymousTarget = () => imp.ValidateTarget(AuditActor.Anonymous);
        anonymousTarget.Should().Throw<InvalidOperationException>();

        Action systemTarget = () => imp.ValidateTarget(AuditActor.System);
        systemTarget.Should().Throw<InvalidOperationException>();

        var targetUser = new AuditActor(AuditActorType.User, "tenant-user-42", "Tenant Admin");

        Action genesisTarget = () => imp.ValidateTarget(targetUser, AuditSecurityClassification.Genesis);
        genesisTarget.Should().Throw<InvalidOperationException>()
            .WithMessage("*Privileged target ceiling violation*Genesis*");

        Action breakGlassTarget = () => imp.ValidateTarget(targetUser, AuditSecurityClassification.BreakGlass);
        breakGlassTarget.Should().Throw<InvalidOperationException>()
            .WithMessage("*Privileged target ceiling violation*BreakGlass*");

        Action validTarget = () => imp.ValidateTarget(targetUser, AuditSecurityClassification.PrivilegedControl);
        validTarget.Should().NotThrow();
    }

    [Fact]
    public void AuditSecurityAlert_ValidatesRequiredPropertiesAndWithMutations()
    {
        var record = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.User, "genesis-root"),
            Action = AuditAction.GenesisBootstrap,
            Resource = new AuditResource("User", "genesis-root"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext(AuditContext.BootstrapTenantId, "Bootstrapper")
            {
                ExecutionPlane = AuditExecutionPlane.Bootstrap
            },
            SecurityClassification = AuditSecurityClassification.Genesis
        };

        var alert = new AuditSecurityAlert(
            Guid.NewGuid(),
            AuditSecuritySeverity.Critical,
            "GENESIS_ACCOUNT_ACTIVITY",
            "Genesis bootstrap executed.",
            record,
            record.OccurredAt);

        alert.AlertCode.Should().Be("GENESIS_ACCOUNT_ACTIVITY");
        alert.Summary.Should().Be("Genesis bootstrap executed.");
        alert.Record.Should().Be(record);

        var updated = alert with { AlertCode = "BREAK_GLASS_ACTIVITY", Summary = "Updated summary", Record = record };
        updated.AlertCode.Should().Be("BREAK_GLASS_ACTIVITY");
        updated.Summary.Should().Be("Updated summary");

        Action badCode = () => _ = new AuditSecurityAlert(Guid.NewGuid(), AuditSecuritySeverity.High, " ", "Summary", record, DateTimeOffset.UtcNow);
        badCode.Should().Throw<ArgumentException>();

        Action badSummary = () => _ = new AuditSecurityAlert(Guid.NewGuid(), AuditSecuritySeverity.High, "CODE", "", record, DateTimeOffset.UtcNow);
        badSummary.Should().Throw<ArgumentException>();

        Action nullRecord = () => _ = new AuditSecurityAlert(Guid.NewGuid(), AuditSecuritySeverity.High, "CODE", "Summary", null!, DateTimeOffset.UtcNow);
        nullRecord.Should().Throw<ArgumentNullException>();

        Action badWithCode = () => _ = alert with { AlertCode = "" };
        badWithCode.Should().Throw<ArgumentException>();

        Action badWithSummary = () => _ = alert with { Summary = " " };
        badWithSummary.Should().Throw<ArgumentException>();

        Action badWithRecord = () => _ = alert with { Record = null! };
        badWithRecord.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AuditStamp_AuditSensitiveAttribute_SystemTimeProviderAdapter_And_SecurityActions_BehaveAsExpected()
    {
        var ts = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        var plainStamp = new AuditStamp("user-10", ts, null, AuditExecutionPlane.Tenant);
        plainStamp.IsImpersonated.Should().BeFalse();
        plainStamp.EffectiveOperatorId.Should().Be("user-10");

        var impStamp = new AuditStamp("user-10", ts, "support-99", AuditExecutionPlane.Control);
        impStamp.IsImpersonated.Should().BeTrue();
        impStamp.EffectiveOperatorId.Should().Be("support-99");

        var attr = new AuditSensitiveAttribute("MfaSecret");
        attr.Classification.Should().Be("MfaSecret");

        var defaultAttr = new AuditSensitiveAttribute();
        defaultAttr.Classification.Should().BeNull();

        var fakeTime = new DeterministicTestTimeProvider(ts);
        var adapter = new SystemTimeProviderAuditAdapter(fakeTime);
        adapter.GetUtcNow().Should().Be(ts);

        var defaultAdapter = new SystemTimeProviderAuditAdapter();
        defaultAdapter.GetUtcNow().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));

        var frozen = ts.AddHours(3);
        using (AmbientAuditTimeProvider.BeginScope(frozen))
        {
            AmbientAuditTimeProvider.TryGetAmbientTime(out var activeAmbient).Should().BeTrue();
            activeAmbient.Should().Be(frozen);
            adapter.GetUtcNow().Should().Be(frozen);
        }

        AmbientAuditTimeProvider.TryGetAmbientTime(out _).Should().BeFalse();

        AuditAction.ImpersonationStarted.Code.Should().Be("ImpersonationStarted");
        AuditAction.ImpersonationEnded.Code.Should().Be("ImpersonationEnded");
        AuditAction.BreakGlassActivated.Code.Should().Be("BreakGlassActivated");
        AuditAction.GenesisBootstrap.Code.Should().Be("GenesisBootstrap");
        AuditAction.MfaEnrolled.Code.Should().Be("MfaEnrolled");
        AuditAction.MfaDisabled.Code.Should().Be("MfaDisabled");
        AuditAction.MfaVerified.Code.Should().Be("MfaVerified");
        AuditAction.AccountLockedOut.Code.Should().Be("AccountLockedOut");
        AuditAction.SecretRotated.Code.Should().Be("SecretRotated");
        AuditAction.TokenRevoked.Code.Should().Be("TokenRevoked");
        AuditAction.PlaneSwitched.Code.Should().Be("PlaneSwitched");

        AuditContext.ControlPlaneTenantId.Value.Should().Be("control-plane");
        AuditContext.BootstrapTenantId.Value.Should().Be("bootstrap");
    }
}

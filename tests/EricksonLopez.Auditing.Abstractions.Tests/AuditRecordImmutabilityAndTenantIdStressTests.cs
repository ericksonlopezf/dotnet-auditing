// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;
using Xunit;

namespace EricksonLopez.Auditing.Abstractions.Tests;

public sealed class AuditRecordImmutabilityAndTenantIdStressTests
{
    [Fact]
    public void AuditRecord_Changes_WhenAssignedMutableList_CannotBeMutatedViaCallerOrDowncast()
    {
        var initialChange = new AuditChange("Balance", "100", "200");
        var mutableList = new List<AuditChange> { initialChange };

        var record = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = AuditActor.System,
            Action = AuditAction.Update,
            Resource = new AuditResource("Account", "acc-1"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext(new TenantId("tenant-1"), "banking-service"),
            Changes = mutableList
        };

        // Mutating the caller list must not affect record.Changes
        mutableList.Add(new AuditChange("MaliciousInjectedField", "0", "999999"));
        record.Changes.Should().ContainSingle();

        // Downcasting to IList<AuditChange> must reject mutations
        if (record.Changes is IList<AuditChange> downcasted)
        {
            Action addAct = () => downcasted.Add(new AuditChange("Injected", "0", "1"));
            addAct.Should().Throw<NotSupportedException>();

            Action clearAct = () => downcasted.Clear();
            clearAct.Should().Throw<NotSupportedException>();
        }

        record.Changes.Should().ContainSingle();
        record.Changes![0].Field.Should().Be("Balance");
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode")]
    public void AuditRecord_AuditPropertyBag_DoesNotExistInSolution()
    {
        var abstractionTypes = typeof(AuditRecord).Assembly.GetTypes();
        var matchingTypes = abstractionTypes
            .Where(t => t.Name.Contains("PropertyBag", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var recordProperties = typeof(AuditRecord).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var matchingProperties = recordProperties
            .Where(p => p.Name.Contains("PropertyBag", StringComparison.OrdinalIgnoreCase) ||
                        p.Name.Equals("Properties", StringComparison.OrdinalIgnoreCase) ||
                        p.Name.Equals("Metadata", StringComparison.OrdinalIgnoreCase))
            .ToList();

        matchingTypes.Should().BeEmpty("AuditPropertyBag is not defined anywhere in the codebase");
        matchingProperties.Should().BeEmpty("AuditRecord does not possess any extensible PropertyBag or Metadata property");
    }

    [Fact]
    public void TenantId_Default_ReportsIsValidFalseAndNonNullToString()
    {
        TenantId defaultTenant = default;

        defaultTenant.Value.Should().BeNull();
        defaultTenant.IsValid.Should().BeFalse();
        defaultTenant.ToString().Should().Be(string.Empty);

        string implicitString = defaultTenant;
        implicitString.Should().BeNull();
    }

    [Fact]
    public void TenantId_Default_PassedToAuditContext_ThrowsArgumentException()
    {
        Action act = () => _ = new AuditContext(default, "payment-gateway");
        act.Should().Throw<ArgumentException>().WithParameterName("TenantId");
    }

    [Fact]
    public void TenantId_Default_PassedToAuditContextWith_ThrowsArgumentException()
    {
        var valid = new AuditContext(new TenantId("tenant-1"), "billing-service");
        Action act = () => _ = valid with { TenantId = default };
        act.Should().Throw<ArgumentException>().WithParameterName("TenantId");
    }

    [Fact]
    public void TenantId_Default_PassedToConcurrentDictionary_ThrowsArgumentNullException()
    {
        var cache = new ConcurrentDictionary<string, byte[]>();
        TenantId defaultTenant = default;

        Action act = () => cache.TryGetValue(defaultTenant.Value, out _);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AuditAction_Default_ProducesEmptyToStringAndIsValidFalse()
    {
        AuditAction defaultAction = default;
        defaultAction.Code.Should().BeNull();
        defaultAction.IsValid.Should().BeFalse();
        defaultAction.ToString().Should().Be(string.Empty);
    }

    [Fact]
    public void AuditOutcome_Default_IsZero_UndefinedEnum_AndRejectedByAuditRecord()
    {
        AuditOutcome defaultOutcome = default;
        ((byte)defaultOutcome).Should().Be(0);
        Enum.IsDefined(defaultOutcome).Should().BeFalse();

        Action act = () => _ = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = AuditActor.System,
            Action = AuditAction.Create,
            Resource = new AuditResource("Account", "acc-1"),
            Outcome = defaultOutcome,
            Context = new AuditContext(new TenantId("tenant-1"), "auth-service")
        };

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("Outcome");
    }
}

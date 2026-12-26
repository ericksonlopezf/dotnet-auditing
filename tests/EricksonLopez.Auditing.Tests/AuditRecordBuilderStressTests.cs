// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class AuditRecordBuilderStressTests
{
    [Fact]
    public void Core_AuditRecordBuilder_AddChangePostBuild_DoesNotMutatePreviouslyBuiltRecord()
    {
        // Arrange
        var builder = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithTenant("tenant-corp")
            .WithActor(AuditActorType.User, "usr-1", "Bob")
            .WithResource("Order", "ord-100")
            .AddChange("Quantity", "1", "5");

        // Act: Build the record
        var record = builder.Build();

        record.Changes.Should().NotBeNull();
        record.Changes.Should().HaveCount(1);
        record.Changes![0].Field.Should().Be("Quantity");

        // Act 2: Modify the builder after build
        builder.AddChange("Price", "100.00", "0.00");

        // Assert: The previously built record was NOT mutated because builder freezes/snapshots its changes
        record.Changes.Should().HaveCount(1, "builder must snapshot internal changes so post-build mutations do not leak");
        record.Changes[0].Field.Should().Be("Quantity");
    }

    [Fact]
    public void Core_AuditRecordBuilder_Changes_DowncastMutation_ThrowsNotSupportedException()
    {
        // Arrange
        var record = EricksonLopez.Auditing.AuditRecordBuilder.Create()
            .WithTenant("tenant-corp")
            .AddChange("SecurityRole", "User", "Admin")
            .Build();

        // Act: Downcast IReadOnlyList<AuditChange> to IList<AuditChange>
        var downcasted = record.Changes as IList<AuditChange>;
        downcasted.Should().NotBeNull();

        // Mutating in-place throws NotSupportedException
        Action act = () => downcasted!.Clear();
        act.Should().Throw<NotSupportedException>("AuditRecord.Changes must be strictly immutable against downcasting clear");

        // Assert: Record changes remain intact
        record.Changes.Should().HaveCount(1);
    }

    [Fact]
    public void Testing_AuditRecordBuilder_AddChangePostBuild_DoesNotMutatePreviouslyBuiltRecord()
    {
        // Arrange
        var builder = EricksonLopez.Auditing.Testing.AuditRecordBuilder.Create()
            .WithTenant("tenant-test")
            .AddChange("Status", "Pending", "Approved");

        // Act: Build the record
        var record = builder.Build();

        record.Changes.Should().NotBeNull();
        record.Changes.Should().HaveCount(1);

        // Act 2: Mutate builder
        builder.AddChange("ForgedField", "Old", "Tampered");

        // Assert: Testing builder also snapshots changes
        record.Changes.Should().HaveCount(1, "testing builder must snapshot internal changes");
        record.Changes![0].Field.Should().Be("Status");
    }

    [Fact]
    public void Testing_AuditRecordBuilder_Changes_DowncastMutation_ThrowsNotSupportedException()
    {
        // Arrange
        var record = EricksonLopez.Auditing.Testing.AuditRecordBuilder.Create()
            .AddChange("Status", "Pending", "Approved")
            .Build();

        // Act: Downcast and mutate
        var downcasted = record.Changes as IList<AuditChange>;
        downcasted.Should().NotBeNull();

        Action act = () => downcasted!.Clear();
        act.Should().Throw<NotSupportedException>("Testing AuditRecord.Changes must be strictly immutable against downcast");

        // Assert: Record not mutated
        record.Changes.Should().HaveCount(1);
    }
}

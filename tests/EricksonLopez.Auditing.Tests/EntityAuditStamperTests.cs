// Copyright © Erickson Lopez. MIT License.
using System;
using AwesomeAssertions;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class EntityAuditStamperTests
{
    [Fact]
    public void Constructor_NullActorProvider_ThrowsArgumentNullException()
    {
        Action act = () => _ = new EntityAuditStamper(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("actorProvider");
    }

    [Fact]
    public void CaptureStamp_ResolvesTimeProviderContextProviderAndAmbientScopeOverrides()
    {
        var baseTime = new DateTimeOffset(2026, 11, 21, 15, 0, 0, TimeSpan.Zero);
        var timeProvider = new FixedAuditTimeProvider(baseTime);
        var actorProvider = Substitute.For<IAuditActorProvider>();
        actorProvider.GetCurrentActor().Returns(new AuditActor(AuditActorType.User, "usr-default"));

        var contextProvider = Substitute.For<IAuditContextProvider>();
        contextProvider.GetCurrentContext().Returns(new AuditContext("tenant-1", "SalesApi")
        {
            ExecutionPlane = AuditExecutionPlane.Tenant
        });

        var stamper = new EntityAuditStamper(actorProvider, timeProvider, contextProvider);

        var defaultStamp = stamper.CaptureStamp();
        defaultStamp.ActorId.Should().Be("usr-default");
        defaultStamp.Timestamp.Should().Be(baseTime);
        defaultStamp.ImpersonatorId.Should().BeNull();
        defaultStamp.ExecutionPlane.Should().Be(AuditExecutionPlane.Tenant);

        var frozenTime = baseTime.AddHours(2);
        using (AmbientAuditTimeProvider.BeginScope(frozenTime))
        using (var scope = AuditScope.Begin()
            .WithActor(new AuditActor(AuditActorType.User, "usr-scoped"))
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithImpersonation(AuditImpersonation.ForSupportSession("sup-op-7", "SUP-777", "Ticket fix")))
        {
            var scopedStamp = stamper.CaptureStamp();
            scopedStamp.ActorId.Should().Be("usr-scoped");
            scopedStamp.ImpersonatorId.Should().Be("sup-op-7");
            scopedStamp.EffectiveOperatorId.Should().Be("sup-op-7");
            scopedStamp.ExecutionPlane.Should().Be(AuditExecutionPlane.Control);
            scopedStamp.Timestamp.Should().Be(frozenTime);
        }
    }

    [Fact]
    public void AuditEntityForInsertUpdateDelete_TargetInterface_UsesEffectiveOperatorByDefaultAndSubjectWhenConfigured()
    {
        var baseTime = new DateTimeOffset(2026, 11, 21, 16, 0, 0, TimeSpan.Zero);
        var timeProvider = new FixedAuditTimeProvider(baseTime);
        var actorProvider = Substitute.For<IAuditActorProvider>();
        actorProvider.GetCurrentActor().Returns(new AuditActor(AuditActorType.User, "tenant-user-5"));

        var effectiveConfig = new AuditConfiguration
        {
            EntityActorResolution = EntityAuditActorResolution.EffectiveOperator
        };
        var effectiveStamper = new EntityAuditStamper(actorProvider, timeProvider, configuration: effectiveConfig);

        var subjectConfig = new AuditConfiguration
        {
            EntityActorResolution = EntityAuditActorResolution.SubjectActor
        };
        var subjectStamper = new EntityAuditStamper(actorProvider, timeProvider, configuration: subjectConfig);

        using (var scope = AuditScope.Begin()
            .WithImpersonation(AuditImpersonation.ForSupportSession("support-operator-1", "SUP-1", "Authorized fix")))
        {
            var entityA = new FakeAuditableTarget();
            effectiveStamper.AuditEntityForInsert(entityA);
            entityA.CreatedBy.Should().Be("support-operator-1");
            entityA.CreatedAt.Should().Be(baseTime);

            timeProvider.Advance(TimeSpan.FromMinutes(5));
            effectiveStamper.AuditEntityForUpdate(entityA);
            entityA.UpdatedBy.Should().Be("support-operator-1");
            entityA.UpdatedAt.Should().Be(baseTime.AddMinutes(5));

            timeProvider.Advance(TimeSpan.FromMinutes(5));
            effectiveStamper.AuditEntityForDelete(entityA);
            entityA.DeletedBy.Should().Be("support-operator-1");
            entityA.DeletedAt.Should().Be(baseTime.AddMinutes(10));

            var entityB = new FakeAuditableTarget();
            subjectStamper.AuditEntityForInsert(entityB);
            entityB.CreatedBy.Should().Be("tenant-user-5");
        }

        Action nullInsert = () => effectiveStamper.AuditEntityForInsert((IAuditableTarget)null!);
        nullInsert.Should().Throw<ArgumentNullException>();

        Action nullUpdate = () => effectiveStamper.AuditEntityForUpdate((IAuditableTarget)null!);
        nullUpdate.Should().Throw<ArgumentNullException>();

        Action nullDelete = () => effectiveStamper.AuditEntityForDelete((IAuditableTarget)null!);
        nullDelete.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AuditEntityForInsertUpdateDelete_GenericTargetAndPureDomainCallbacks_StampTypedActorAndValidateNulls()
    {
        var userGuid = Guid.Parse("01950000-0000-7000-8000-000000000042");
        var ts = new DateTimeOffset(2026, 11, 21, 18, 0, 0, TimeSpan.Zero);
        var timeProvider = new FixedAuditTimeProvider(ts);
        var actorProvider = Substitute.For<IAuditActorProvider>();
        actorProvider.GetCurrentActor().Returns(new AuditActor(AuditActorType.User, userGuid.ToString("D")));

        var stamper = new EntityAuditStamper(actorProvider, timeProvider);

        var typedEntity = new FakeStronglyTypedAuditableTarget();
        stamper.AuditEntityForInsert(typedEntity, Guid.Parse);
        typedEntity.CreatedBy.Should().Be(userGuid);
        typedEntity.CreatedAt.Should().Be(ts);

        stamper.AuditEntityForUpdate(typedEntity, Guid.Parse);
        typedEntity.UpdatedBy.Should().Be(userGuid);
        typedEntity.UpdatedAt.Should().Be(ts);

        stamper.AuditEntityForDelete(typedEntity, Guid.Parse);
        typedEntity.DeletedBy.Should().Be(userGuid);
        typedEntity.DeletedAt.Should().Be(ts);

        var pureEntity = new PureDomainEntitySample();
        stamper.AuditEntityForInsert(pureEntity, Guid.Parse, static (e, id, t) => e.ApplyCreated(id, t));
        pureEntity.Operation.Should().Be("Created");
        pureEntity.ActorId.Should().Be(userGuid);

        stamper.AuditEntityForUpdate(pureEntity, Guid.Parse, static (e, id, t) => e.ApplyUpdated(id, t));
        pureEntity.Operation.Should().Be("Updated");

        stamper.AuditEntityForDelete(pureEntity, Guid.Parse, static (e, id, t) => e.ApplyDeleted(id, t));
        pureEntity.Operation.Should().Be("Deleted");

        Action nullTypedInsert = () => stamper.AuditEntityForInsert<Guid>(null!, Guid.Parse);
        nullTypedInsert.Should().Throw<ArgumentNullException>();
        Action nullParserInsert = () => stamper.AuditEntityForInsert<Guid>(typedEntity, null!);
        nullParserInsert.Should().Throw<ArgumentNullException>();

        Action nullTypedUpdate = () => stamper.AuditEntityForUpdate<Guid>(null!, Guid.Parse);
        nullTypedUpdate.Should().Throw<ArgumentNullException>();
        Action nullParserUpdate = () => stamper.AuditEntityForUpdate<Guid>(typedEntity, null!);
        nullParserUpdate.Should().Throw<ArgumentNullException>();

        Action nullTypedDelete = () => stamper.AuditEntityForDelete<Guid>(null!, Guid.Parse);
        nullTypedDelete.Should().Throw<ArgumentNullException>();
        Action nullParserDelete = () => stamper.AuditEntityForDelete<Guid>(typedEntity, null!);
        nullParserDelete.Should().Throw<ArgumentNullException>();

        Action nullPureInsert = () => stamper.AuditEntityForInsert<PureDomainEntitySample, Guid>(null!, Guid.Parse, static (e, id, t) => e.ApplyCreated(id, t));
        nullPureInsert.Should().Throw<ArgumentNullException>();
        Action nullPureParser = () => stamper.AuditEntityForInsert<PureDomainEntitySample, Guid>(pureEntity, null!, static (e, id, t) => e.ApplyCreated(id, t));
        nullPureParser.Should().Throw<ArgumentNullException>();
        Action nullPureCallback = () => stamper.AuditEntityForInsert<PureDomainEntitySample, Guid>(pureEntity, Guid.Parse, null!);
        nullPureCallback.Should().Throw<ArgumentNullException>();

        Action nullPureUpdate = () => stamper.AuditEntityForUpdate<PureDomainEntitySample, Guid>(null!, Guid.Parse, static (e, id, t) => e.ApplyUpdated(id, t));
        nullPureUpdate.Should().Throw<ArgumentNullException>();
        Action nullPureUpdateParser = () => stamper.AuditEntityForUpdate<PureDomainEntitySample, Guid>(pureEntity, null!, static (e, id, t) => e.ApplyUpdated(id, t));
        nullPureUpdateParser.Should().Throw<ArgumentNullException>();
        Action nullPureUpdateCallback = () => stamper.AuditEntityForUpdate<PureDomainEntitySample, Guid>(pureEntity, Guid.Parse, null!);
        nullPureUpdateCallback.Should().Throw<ArgumentNullException>();

        Action nullPureDelete = () => stamper.AuditEntityForDelete<PureDomainEntitySample, Guid>(null!, Guid.Parse, static (e, id, t) => e.ApplyDeleted(id, t));
        nullPureDelete.Should().Throw<ArgumentNullException>();
        Action nullPureDeleteParser = () => stamper.AuditEntityForDelete<PureDomainEntitySample, Guid>(pureEntity, null!, static (e, id, t) => e.ApplyDeleted(id, t));
        nullPureDeleteParser.Should().Throw<ArgumentNullException>();
        Action nullPureDeleteCallback = () => stamper.AuditEntityForDelete<PureDomainEntitySample, Guid>(pureEntity, Guid.Parse, null!);
        nullPureDeleteCallback.Should().Throw<ArgumentNullException>();
    }
}

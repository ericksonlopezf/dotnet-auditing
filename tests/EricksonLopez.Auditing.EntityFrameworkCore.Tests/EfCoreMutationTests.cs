// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.EntityFrameworkCore;
using EricksonLopez.Auditing.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.EntityFrameworkCore.Tests;

/// <summary>
/// Targeted unit tests covering EF Core model configuration, DI registration,
/// query boundaries, sensitivity pipeline, descending keyset pagination, and integrity verification.
/// </summary>
public sealed class EfCoreMutationTests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    private static IDbContextFactory<AuditDbContext> CreateFactory(string dbName)
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<AuditDbContext>(options => options.UseInMemoryDatabase(dbName));
        var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<IDbContextFactory<AuditDbContext>>();
    }

    [Fact]
    public async Task ModelBuilderExtensions_ValidatesGuards_TableName_ColumnMaxLengths_And_Indexes()
    {
        Action nullBuilder = () => AuditDbContextModelBuilderExtensions.ApplyAuditRecordConfiguration(null!);
        nullBuilder.Should().Throw<ArgumentNullException>().WithParameterName("modelBuilder");

        var emptyMb = new ModelBuilder();
        Action nullTable = () => emptyMb.ApplyAuditRecordConfiguration(null!);
        nullTable.Should().Throw<ArgumentNullException>().WithParameterName("tableName");

        Action wsTable = () => emptyMb.ApplyAuditRecordConfiguration("   ");
        wsTable.Should().Throw<ArgumentException>().WithParameterName("tableName");

        var mb = new ModelBuilder();
        mb.ApplyAuditRecordConfiguration("custom_audit").Should().BeSameAs(mb);

        var entity = mb.Model.FindEntityType(typeof(AuditRecordEntity))!;
        entity.GetTableName().Should().Be("custom_audit");
        entity.FindProperty(nameof(AuditRecordEntity.Id))!.ValueGenerated.Should().Be(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never);
        entity.FindProperty(nameof(AuditRecordEntity.KeyId))!.GetMaxLength().Should().Be(128);
        entity.FindProperty(nameof(AuditRecordEntity.OrganizationId))!.GetMaxLength().Should().Be(128);
        entity.FindProperty(nameof(AuditRecordEntity.ImpersonatorId))!.GetMaxLength().Should().Be(128);
        entity.FindProperty(nameof(AuditRecordEntity.ImpersonatorName))!.GetMaxLength().Should().Be(256);
        entity.FindProperty(nameof(AuditRecordEntity.ImpersonationJustification))!.GetMaxLength().Should().Be(1024);
        entity.FindProperty(nameof(AuditRecordEntity.ImpersonationTicket))!.GetMaxLength().Should().Be(128);
        entity.FindProperty(nameof(AuditRecordEntity.ImpersonationSessionId))!.GetMaxLength().Should().Be(128);

        var indexes = entity.GetIndexes().Select(i => string.Join(",", i.Properties.Select(p => p.Name))).ToList();
        indexes.Should().Contain("TenantId,OrganizationId,OccurredAt");
        indexes.Should().Contain("TenantId,SecurityClassification,OccurredAt");

        // Verify ValueGeneratedNever() under real EF Core conventions (InMemory provider)
        var factory = CreateFactory(nameof(ModelBuilderExtensions_ValidatesGuards_TableName_ColumnMaxLengths_And_Indexes));
        await using var ctx = await factory.CreateDbContextAsync();
        ctx.Model.FindEntityType(typeof(AuditRecordEntity))!
            .FindProperty(nameof(AuditRecordEntity.Id))!
            .ValueGenerated.Should().Be(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never);
    }

    [Fact]
    public void Extensions_ValidateGuardsAndRegisterSingletons()
    {
        var services = new ServiceCollection();
        var builder = services.AddAuditing();

        Assert.Throws<ArgumentNullException>(() => AuditingEfCoreExtensions.UseEntityFrameworkCore(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => builder.UseEntityFrameworkCore(null!));
        Assert.Throws<ArgumentNullException>(() => AuditingEfCoreExtensions.AddEntityFrameworkCoreAuditStore(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => services.AddEntityFrameworkCoreAuditStore(null!));

        builder.UseEntityFrameworkCore(o => o.UseInMemoryDatabase("ext-use-ef")).Should().BeSameAs(builder);
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton(_hmac);

        using var sp1 = services.BuildServiceProvider();
        sp1.GetRequiredService<IAuditStore>().Should().BeOfType<EfCoreAuditStore>();
        sp1.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<EfCoreAuditIntegrityVerifier>();

        var rawServices = new ServiceCollection();
        rawServices.AddEntityFrameworkCoreAuditStore(o => o.UseInMemoryDatabase("ext-add-ef")).Should().BeSameAs(rawServices);
        rawServices.AddSingleton(_hmac);
        using var sp2 = rawServices.BuildServiceProvider();
        sp2.GetRequiredService<IAuditStore>().Should().BeOfType<EfCoreAuditStore>();
        sp2.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp2.GetRequiredService<IAuditStore>());
        sp2.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<EfCoreAuditIntegrityVerifier>();

        // Stub builder where UseStore does not register IAuditRecordWriter exercises Replace()
        var stubServices = new ServiceCollection();
        var stubBuilder = new StubAuditBuilder(stubServices);
        stubBuilder.UseEntityFrameworkCore(o => o.UseInMemoryDatabase("ext-stub-ef"));
        stubServices.AddSingleton<IAuditStore, EfCoreAuditStore>();
        stubServices.AddSingleton(_hmac);
        using var spStub = stubServices.BuildServiceProvider();
        spStub.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(spStub.GetRequiredService<IAuditStore>());
    }

    [Fact]
    public async Task Store_ValidationGuards_SensitivityPipeline_QueryBoundaries_DescendingCursor_And_MappingEdgeCases()
    {
        var factory = CreateFactory(nameof(Store_ValidationGuards_SensitivityPipeline_QueryBoundaries_DescendingCursor_And_MappingEdgeCases));
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        var store = new EfCoreAuditStore(factory, pipeline);

        await ((Func<Task>)(async () => await store.AppendAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await store.AppendBatchAsync([]);

        var invalidCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var defaultTenant = AuditRecordBuilder.BuildDefault() with { Context = invalidCtx };
        (await ((Func<Task>)(async () => await store.AppendAsync(defaultTenant))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("TenantId");
        await ((Func<Task>)(async () => await store.AppendBatchAsync([AuditRecordBuilder.BuildDefault("t1"), null!]))).Should().ThrowAsync<ArgumentNullException>();
        (await ((Func<Task>)(async () => await store.AppendBatchAsync([AuditRecordBuilder.BuildDefault("t1"), defaultTenant]))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("TenantId");
        (await ((Func<Task>)(async () => await store.AppendBatchAsync([AuditRecordBuilder.BuildDefault("t1"), AuditRecordBuilder.BuildDefault("t2")]))).Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("same tenant").And.Contain("Split cross-tenant");

        await ((Func<Task>)(async () => await store.QueryAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = default }))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("TenantId");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 0 }))).Should().ThrowAsync<ArgumentOutOfRangeException>())
            .Which.Message.Should().Contain("PageSize must be between 1 and 1000.");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1001 }))).Should().ThrowAsync<ArgumentOutOfRangeException>())
            .Which.Message.Should().Contain("PageSize must be between 1 and 1000.");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", From = DateTimeOffset.UtcNow, To = DateTimeOffset.UtcNow.AddMinutes(-1) }))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("From timestamp");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", ContinuationToken = "bad" }))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("ContinuationToken");

        var sameTs = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var idLow = Guid.Parse("01960000-0000-7000-8000-000000000001");
        var idHigh = Guid.Parse("01960000-0000-7000-8000-000000000002");

        var rLow = (AuditRecordBuilder.Create()
            .WithId(idLow)
            .WithTenant("t-ef")
            .WithOccurredAt(sameTs)
            .WithActor(AuditActorType.User, "u1", "Alice")
            .WithAction(AuditAction.Update)
            .WithResource("Order", "o1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-1")
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .WithImpersonation(new AuditImpersonation("imp-1", "Support", "T-1", "S-1", AuditActorType.Service, "Imp"))
            .AddChange("Email", "a\0@b.com", "c\0@d.com")
            .Build()) with
        { KeyId = "k-1" };

        var rHigh = AuditRecordBuilder.Create()
            .WithId(idHigh)
            .WithTenant("t-ef")
            .WithOccurredAt(sameTs)
            .WithActor(AuditActorType.User, "u1", "Alice")
            .WithAction(AuditAction.Update)
            .WithResource("Order", "o1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-2")
            .WithImpersonation(new AuditImpersonation("imp-2", "Other"))
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .Build();

        // Empty metadata persists null MetadataJson (not "{}")
        var emptyMetaRec = rHigh with
        {
            Id = Guid.NewGuid(),
            Context = new AuditContext("t-meta", "src", Metadata: ImmutableDictionary<string, string>.Empty)
        };
        await store.AppendAsync(emptyMetaRec);
        await using (var metaCtx = await factory.CreateDbContextAsync())
        {
            var savedEntity = await metaCtx.AuditRecords.SingleAsync(e => e.Id == emptyMetaRec.Id);
            savedEntity.MetadataJson.Should().BeNull();
        }

        await store.AppendAsync(rLow);
        await store.AppendBatchAsync([rHigh]);

        // PageSize = 1 & 1000, From == To, whitespace optional filters ignored, IncludeTotalCount = true vs false
        var page1Desc = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ef",
            From = sameTs,
            To = sameTs,
            OrganizationId = "  ",
            ImpersonatorId = "  ",
            IncludeTotalCount = true,
            SortDirection = AuditSortDirection.Descending,
            PageSize = 1
        });
        page1Desc.TotalCount.Should().Be(2L);
        page1Desc.HasMore.Should().BeTrue();
        page1Desc.Records.Should().ContainSingle(r => r.Id == idHigh);
        page1Desc.NextPageToken.Should().NotBeNull();

        var page2Desc = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ef",
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = page1Desc.NextPageToken,
            IncludeTotalCount = false,
            PageSize = 1000
        });
        page2Desc.TotalCount.Should().BeNull();
        page2Desc.HasMore.Should().BeFalse();
        page2Desc.NextPageToken.Should().BeNull();
        page2Desc.Records.Should().ContainSingle(r => r.Id == idLow);
        page2Desc.Records[0].Changes![0].NewValue.Should().NotContain("\0");

        // ToRecord edge cases: empty changes/metadata json, partial impersonation, null ImpersonatorType
        await using (var ctx = await factory.CreateDbContextAsync())
        {
            ctx.AuditRecords.Add(new AuditRecordEntity
            {
                Id = Guid.NewGuid(),
                OccurredAt = sameTs.AddMinutes(1),
                TenantId = "t-edge",
                Source = "svc",
                ActorType = (byte)AuditActorType.User,
                ActorId = "a1",
                ActionCode = "READ",
                ResourceType = "Doc",
                ResourceId = "1",
                Outcome = (byte)AuditOutcome.Success,
                ChangesJson = "[]",
                MetadataJson = "{}",
                ImpersonatorId = "imp-only",
                ImpersonationJustification = "   "
            });
            ctx.AuditRecords.Add(new AuditRecordEntity
            {
                Id = Guid.NewGuid(),
                OccurredAt = sameTs.AddMinutes(2),
                TenantId = "t-edge",
                Source = "svc",
                ActorType = (byte)AuditActorType.User,
                ActorId = "a1",
                ActionCode = "READ",
                ResourceType = "Doc",
                ResourceId = "2",
                Outcome = (byte)AuditOutcome.Success,
                ImpersonatorType = null,
                ImpersonatorId = "imp-2",
                ImpersonationJustification = "Valid reason"
            });
            await ctx.SaveChangesAsync();
        }

        var edgeRes = await store.QueryAsync(new AuditQuery { TenantId = "t-edge" });
        edgeRes.Records[0].Changes.Should().BeNull();
        edgeRes.Records[0].Context.Metadata.Should().BeNull();
        edgeRes.Records[0].Impersonation.Should().BeNull();
        edgeRes.Records[1].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.User);

        // Single-bound From/To and all optional populated filters
        var populatedRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ef",
            ActorId = "u1",
            ActionCode = AuditAction.Update.Code,
            ResourceType = "Order",
            ResourceId = "o1",
            Outcome = AuditOutcome.Success,
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-1",
            ImpersonatorId = "imp-1",
            SecurityClassification = AuditSecurityClassification.SecuritySensitive,
            From = sameTs,
            To = null
        });
        populatedRes.Records.Should().ContainSingle(r => r.Id == idLow);

        var toOnlyRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ef",
            From = null,
            To = sameTs
        });
        toOnlyRes.Records.Should().HaveCount(2);

        // Isolated OrganizationId & ImpersonatorId filter checks (distinguishes != "" vs !IsNullOrWhiteSpace)
        var orgOnly = await store.QueryAsync(new AuditQuery { TenantId = "t-ef", OrganizationId = "org-1" });
        orgOnly.Records.Should().ContainSingle(r => r.Id == idLow);
        orgOnly.Records[0].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);

        var impOnly = await store.QueryAsync(new AuditQuery { TenantId = "t-ef", ImpersonatorId = "imp-1" });
        impOnly.Records.Should().ContainSingle(r => r.Id == idLow);

        // Descending pagination across 3 distinct timestamps kills OrderByDescending -> OrderBy & OccurredAt < cursorUtc -> >
        var d0 = AuditRecordBuilder.Create().WithTenant("t-desc").WithOccurredAt(sameTs.AddMinutes(-10)).Build();
        var d1 = AuditRecordBuilder.Create().WithTenant("t-desc").WithOccurredAt(sameTs.AddMinutes(-5)).Build();
        var d2 = AuditRecordBuilder.Create().WithTenant("t-desc").WithOccurredAt(sameTs).Build();
        await store.AppendBatchAsync([d0, d1, d2]);

        var descP1 = await store.QueryAsync(new AuditQuery { TenantId = "t-desc", SortDirection = AuditSortDirection.Descending, PageSize = 1 });
        descP1.Records.Should().ContainSingle(r => r.Id == d2.Id);
        var descP2 = await store.QueryAsync(new AuditQuery { TenantId = "t-desc", SortDirection = AuditSortDirection.Descending, ContinuationToken = descP1.NextPageToken, PageSize = 1 });
        descP2.Records.Should().ContainSingle(r => r.Id == d1.Id);
        var descP3 = await store.QueryAsync(new AuditQuery { TenantId = "t-desc", SortDirection = AuditSortDirection.Descending, ContinuationToken = descP2.NextPageToken, PageSize = 1 });
        descP3.Records.Should().ContainSingle(r => r.Id == d0.Id);
        descP3.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Verifier_Guards_MinValue_InclusiveBounds_SameTimestampTieBreak_And_FailureModes()
    {
        Action nullFactory = () => _ = new EfCoreAuditIntegrityVerifier(null!, _hmac);
        nullFactory.Should().Throw<ArgumentNullException>().WithParameterName("contextFactory");
        Action nullHmac = () => _ = new EfCoreAuditIntegrityVerifier(CreateFactory("vh"), null!);
        nullHmac.Should().Throw<ArgumentNullException>().WithParameterName("hmac");

        var factory = CreateFactory(nameof(Verifier_Guards_MinValue_InclusiveBounds_SameTimestampTieBreak_And_FailureModes));
        var store = new EfCoreAuditStore(factory);
        var verifier = new EfCoreAuditIntegrityVerifier(factory, _hmac);

        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("  ", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<ArgumentException>();

        var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(1);
        var t2 = t0.AddMinutes(2);

        var id1 = Guid.Parse("01960000-0000-7000-8000-000000000001");
        var id2 = Guid.Parse("01960000-0000-7000-8000-000000000002");

        var r0Base = AuditRecordBuilder.Create().WithTenant("t-v").WithOccurredAt(t0).Build();
        var r0 = r0Base with { PreviousHash = null, IntegrityHash = _hmac.ComputeHash(r0Base, null) };

        var r1Base = AuditRecordBuilder.Create().WithId(id1).WithTenant("t-v").WithOccurredAt(t1).Build();
        var r1 = r1Base with { PreviousHash = r0.IntegrityHash, IntegrityHash = _hmac.ComputeHash(r1Base, r0.IntegrityHash) };

        var r2Base = AuditRecordBuilder.Create().WithId(id2).WithTenant("t-v").WithOccurredAt(t1).Build();
        var r2 = r2Base with { PreviousHash = r1.IntegrityHash, IntegrityHash = _hmac.ComputeHash(r2Base, r1.IntegrityHash) };

        var r3Base = AuditRecordBuilder.Create().WithTenant("t-v").WithOccurredAt(t2).Build();
        var r3 = r3Base with { PreviousHash = r2.IntegrityHash, IntegrityHash = _hmac.ComputeHash(r3Base, r2.IntegrityHash) };

        await store.AppendBatchAsync([r0, r1, r2, r3]);

        // MinValue verifies entire chain from genesis
        var fullRes = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, t2);
        fullRes.IsValid.Should().BeTrue();
        fullRes.VerifiedCount.Should().Be(4);

        // Exact inclusive bounds [t1, t1] verifies r1 & r2 ordered by OccurredAt then Id, chaining to r0
        var subRes = await verifier.VerifyChainAsync("t-v", t1, t1);
        subRes.IsValid.Should().BeTrue();
        subRes.VerifiedCount.Should().Be(2);

        // Chain break detection
        await store.AppendAsync(r3 with { Id = Guid.NewGuid(), OccurredAt = t2.AddMinutes(1), PreviousHash = "bad-prev" });
        var breakRes = await verifier.VerifyChainAsync("t-v", t2.AddMinutes(1), t2.AddMinutes(2));
        breakRes.IsValid.Should().BeFalse();
        breakRes.FailureReason.Should().Contain("Chain break");

        // Tamper detection
        var rTamperBase = AuditRecordBuilder.Create().WithTenant("t-tamper").WithOccurredAt(t0).Build();
        await store.AppendAsync(rTamperBase with { PreviousHash = null, IntegrityHash = "bad-hash" });
        var tamperRes = await verifier.VerifyChainAsync("t-tamper", DateTimeOffset.MinValue, t1);
        tamperRes.IsValid.Should().BeFalse();
        tamperRes.FailureReason.Should().Contain("Integrity hash mismatch");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, t2, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class StubAuditBuilder(IServiceCollection services) : IAuditBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IAuditBuilder UseActorProvider<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => this;
    }
}

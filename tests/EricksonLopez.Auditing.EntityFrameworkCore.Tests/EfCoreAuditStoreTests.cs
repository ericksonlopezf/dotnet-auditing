// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.EntityFrameworkCore;
using EricksonLopez.Auditing.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.EntityFrameworkCore.Tests;

public sealed class EfCoreAuditStoreTests
{
    private static readonly string[] _indexPropTenantOccurredId = new[] { "TenantId", "OccurredAt", "Id" };
    private static readonly string[] _indexPropTenantCorr = new[] { "TenantId", "CorrelationId" };
    private static readonly string[] _indexPropTenantResource = new[] { "TenantId", "ResourceType", "ResourceId" };

    private static IDbContextFactory<AuditDbContext> CreateFactory(string dbName)
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<AuditDbContext>(options =>
            options.UseInMemoryDatabase(dbName));
        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IDbContextFactory<AuditDbContext>>();
    }

    [Fact]
    public void Constructor_NullFactory_Throws()
    {
        Action act = () => _ = new EfCoreAuditStore(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task AppendAsync_PersistsRecord_AndQueriesBack()
    {
        var factory = CreateFactory(nameof(AppendAsync_PersistsRecord_AndQueriesBack));
        var store = new EfCoreAuditStore(factory);

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-alpha")
            .WithActor(AuditActorType.User, "usr-1", "Bob")
            .WithAction(AuditAction.Update)
            .WithResource("Invoice", "inv-500")
            .WithOutcome(AuditOutcome.Success)
            .AddChange("Status", "Draft", "Approved")
            .AddRedactedChange("SecretKey")
            .Build();

        await store.AppendAsync(record);
        var result = await store.QueryAsync(new AuditQuery { TenantId = "tenant-alpha" });

        result.Records.Should().HaveCount(1);
        var fetched = result.Records[0];
        fetched.Id.Should().Be(record.Id);
        fetched.Actor.Id.Should().Be("usr-1");
        fetched.Action.Code.Should().Be("Update");
        fetched.Resource.Type.Should().Be("Invoice");
        fetched.Changes.Should().NotBeNull();
        fetched.Changes!.Should().HaveCount(2);
        fetched.Changes[0].Field.Should().Be("Status");
        fetched.Changes[0].NewValue.Should().Be("Approved");
        fetched.Changes[1].IsRedacted.Should().BeTrue();
    }

    [Fact]
    public async Task QueryAsync_WithTenantIsolation_DoesNotReturnOtherTenantRecords()
    {
        var factory = CreateFactory(nameof(QueryAsync_WithTenantIsolation_DoesNotReturnOtherTenantRecords));
        var store = new EfCoreAuditStore(factory);

        var record1 = AuditRecordBuilder.BuildDefault(tenantId: "tenant-A", resourceId: "acc-1");
        var record2 = AuditRecordBuilder.BuildDefault(tenantId: "tenant-B", resourceId: "acc-2");

        await store.AppendAsync(record1);
        await store.AppendAsync(record2);
        var queryResultA = await store.QueryAsync(new AuditQuery { TenantId = "tenant-A" });
        var queryResultB = await store.QueryAsync(new AuditQuery { TenantId = "tenant-B" });

        queryResultA.Records.Should().HaveCount(1);
        queryResultA.Records[0].Context.TenantId.Value.Should().Be("tenant-A");

        queryResultB.Records.Should().HaveCount(1);
        queryResultB.Records[0].Context.TenantId.Value.Should().Be("tenant-B");
    }

    [Fact]
    public async Task QueryAsync_FilterByAllProperties_MatchesCorrectRecords()
    {
        var factory = CreateFactory(nameof(QueryAsync_FilterByAllProperties_MatchesCorrectRecords));
        var store = new EfCoreAuditStore(factory);

        var tenant = "tenant-filters";
        var now = DateTimeOffset.UtcNow;

        var r1 = AuditRecordBuilder.Create()
            .WithTenant(tenant)
            .WithActor(AuditActorType.User, "alice", "Alice")
            .WithAction(AuditAction.Create)
            .WithResource("Order", "ord-1")
            .WithOutcome(AuditOutcome.Success)
            .WithCorrelationId("corr-1")
            .WithOccurredAt(now.AddHours(-2))
            .Build();

        var r2 = AuditRecordBuilder.Create()
            .WithTenant(tenant)
            .WithActor(AuditActorType.User, "bob", "Bob")
            .WithAction(AuditAction.Delete)
            .WithResource("Payment", "pay-2")
            .WithOutcome(AuditOutcome.Failure)
            .WithCorrelationId("corr-2")
            .WithOccurredAt(now.AddHours(-1))
            .Build();

        await store.AppendBatchAsync(new[] { r1, r2 });

        // Filter by ActorId
        var byActor = await store.QueryAsync(new AuditQuery { TenantId = tenant, ActorId = "alice" });
        byActor.Records.Should().HaveCount(1);
        byActor.Records[0].Id.Should().Be(r1.Id);

        // Filter by ActionCode
        var byAction = await store.QueryAsync(new AuditQuery { TenantId = tenant, ActionCode = "Delete" });
        byAction.Records.Should().HaveCount(1);
        byAction.Records[0].Id.Should().Be(r2.Id);

        // Filter by ResourceType
        var byType = await store.QueryAsync(new AuditQuery { TenantId = tenant, ResourceType = "Payment" });
        byType.Records.Should().HaveCount(1);
        byType.Records[0].Id.Should().Be(r2.Id);

        // Filter by ResourceId
        var byResId = await store.QueryAsync(new AuditQuery { TenantId = tenant, ResourceId = "ord-1" });
        byResId.Records.Should().HaveCount(1);
        byResId.Records[0].Id.Should().Be(r1.Id);

        // Filter by Outcome
        var byOutcome = await store.QueryAsync(new AuditQuery { TenantId = tenant, Outcome = AuditOutcome.Failure });
        byOutcome.Records.Should().HaveCount(1);
        byOutcome.Records[0].Id.Should().Be(r2.Id);

        // Filter by CorrelationId
        var byCorr = await store.QueryAsync(new AuditQuery { TenantId = tenant, CorrelationId = "corr-1" });
        byCorr.Records.Should().HaveCount(1);
        byCorr.Records[0].Id.Should().Be(r1.Id);

        // Filter by Date Range (From & To)
        var byDate = await store.QueryAsync(new AuditQuery { TenantId = tenant, From = now.AddMinutes(-90), To = now });
        byDate.Records.Should().HaveCount(1);
        byDate.Records[0].Id.Should().Be(r2.Id);
    }

    [Fact]
    public async Task QueryAsync_KeysetPagination_PagesCorrectly()
    {
        var factory = CreateFactory(nameof(QueryAsync_KeysetPagination_PagesCorrectly));
        var store = new EfCoreAuditStore(factory);
        var tenant = "tenant-keyset";

        var baseTime = DateTimeOffset.UtcNow;
        var records = Enumerable.Range(1, 5)
            .Select(i => AuditRecordBuilder.Create()
                .WithTenant(tenant)
                .WithOccurredAt(baseTime.AddSeconds(i))
                .WithResource("Order", $"res-{i}")
                .Build())
            .ToList();

        await store.AppendBatchAsync(records);

        // Page 1
        var page1 = await store.QueryAsync(new AuditQuery { TenantId = tenant, PageSize = 2 });
        page1.Records.Should().HaveCount(2);
        page1.HasMore.Should().BeTrue();
        page1.NextPageToken.Should().NotBeNull();

        // Page 2
        var page2 = await store.QueryAsync(new AuditQuery { TenantId = tenant, PageSize = 2, ContinuationToken = page1.NextPageToken });
        page2.Records.Should().HaveCount(2);
        page2.HasMore.Should().BeTrue();
        page2.NextPageToken.Should().NotBeNull();

        // Page 3 (final)
        var page3 = await store.QueryAsync(new AuditQuery { TenantId = tenant, PageSize = 2, ContinuationToken = page2.NextPageToken });
        page3.Records.Should().HaveCount(1);
        page3.HasMore.Should().BeFalse();
        page3.NextPageToken.Should().BeNull();
    }

    [Fact]
    public async Task AppendBatchAsync_EmptyList_DoesNothing()
    {
        var factory = CreateFactory(nameof(AppendBatchAsync_EmptyList_DoesNothing));
        var store = new EfCoreAuditStore(factory);

        await store.AppendBatchAsync(Array.Empty<AuditRecord>());
        var result = await store.QueryAsync(new AuditQuery { TenantId = "any" });
        result.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task NullGuards_ThrowArgumentNullException()
    {
        var factory = CreateFactory(nameof(NullGuards_ThrowArgumentNullException));
        var store = new EfCoreAuditStore(factory);

        Func<Task> nullAppend = async () => await store.AppendAsync(null!);
        await nullAppend.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullAppendBatch = async () => await store.AppendBatchAsync(null!);
        await nullAppendBatch.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void AuditingEfCoreExtensions_AddEntityFrameworkCoreAuditStore_RegistersServices()
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkCoreAuditStore(builder =>
        {
            builder.UseInMemoryDatabase("TestDiDb");
        });

        var provider = services.BuildServiceProvider();
        provider.GetService<IDbContextFactory<AuditDbContext>>().Should().NotBeNull();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetService<IAuditStore>().Should().BeOfType<EfCoreAuditStore>();
    }

    [Fact]
    public void AuditingEfCoreExtensions_NullGuards()
    {
        IServiceCollection services = null!;
        Action act1 = () => services.AddEntityFrameworkCoreAuditStore(_ => { });
        act1.Should().Throw<ArgumentNullException>();

        var validServices = new ServiceCollection();
        Action act2 = () => validServices.AddEntityFrameworkCoreAuditStore(null!);
        act2.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AuditDbContext_ProtectedConstructor_Instantiates()
    {
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseInMemoryDatabase("InheritedDb")
            .Options;

        var context = new CustomAuditDbContext(options);
        context.Should().NotBeNull();
        context.AuditRecords.Should().NotBeNull();
    }

    [Fact]
    public async Task QueryAsync_DefaultTenantId_ThrowsArgumentException()
    {
        var factory = CreateFactory(nameof(QueryAsync_DefaultTenantId_ThrowsArgumentException));
        var store = new EfCoreAuditStore(factory);

        Func<Task> act = async () => await store.QueryAsync(new AuditQuery { TenantId = default });
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("query");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task QueryAsync_NullOrWhitespaceTenantId_Throws(string? tenantId)
    {
        var factory = CreateFactory(nameof(QueryAsync_NullOrWhitespaceTenantId_Throws));
        var store = new EfCoreAuditStore(factory);

        Func<Task> act = async () => await store.QueryAsync(new AuditQuery { TenantId = tenantId! });
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task QueryAsync_NullQuery_ThrowsArgumentNullException()
    {
        var factory = CreateFactory(nameof(QueryAsync_NullQuery_ThrowsArgumentNullException));
        var store = new EfCoreAuditStore(factory);

        Func<Task> act = async () => await store.QueryAsync(null!);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1001)]
    [InlineData(2000)]
    public async Task QueryAsync_PageSizeOutOfRange_ThrowsArgumentOutOfRangeException(int pageSize)
    {
        var factory = CreateFactory($"{nameof(QueryAsync_PageSizeOutOfRange_ThrowsArgumentOutOfRangeException)}_{pageSize}");
        var store = new EfCoreAuditStore(factory);
        Func<Task> act = async () => await store.QueryAsync(new AuditQuery { TenantId = "tenant-range", PageSize = pageSize });
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void AddEntityFrameworkCoreAuditStore_NullServices_ThrowsArgumentNullException()
    {
        Action act = () => AuditingEfCoreExtensions.AddEntityFrameworkCoreAuditStore(null!, _ => { });
        act.Should().Throw<ArgumentNullException>().WithParameterName("services");
    }

    [Fact]
    public void AddEntityFrameworkCoreAuditStore_NullConfigure_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();
        Action act = () => services.AddEntityFrameworkCoreAuditStore(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("configureDbContext");
    }

    [Fact]
    public void AddEntityFrameworkCoreAuditStore_ValidServices_RegistersDependencies()
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkCoreAuditStore(options => options.UseInMemoryDatabase("TestDiDb"));
        var provider = services.BuildServiceProvider();

        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetService<IAuditStore>();
        store.Should().NotBeNull();
        store.Should().BeOfType<EfCoreAuditStore>();
    }

    private sealed class TestAuditDbContext : AuditDbContext
    {
        public TestAuditDbContext(DbContextOptions<AuditDbContext> options) : base(options)
        {
        }

        public void CallOnModelCreating(ModelBuilder modelBuilder) => OnModelCreating(modelBuilder);
    }

    [Fact]
    public void AuditDbContext_OnModelCreating_AppliesAuditRecordConfiguration()
    {
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var ctx = new TestAuditDbContext(options);
        var modelBuilder = new ModelBuilder();
        ctx.CallOnModelCreating(modelBuilder);

        var convModel = (Microsoft.EntityFrameworkCore.Metadata.IConventionModel)modelBuilder.Model;
        var entityType = convModel.FindEntityType(typeof(AuditRecordEntity));
        entityType.Should().NotBeNull();
        entityType!.GetTableName().Should().Be("audit_records");
    }

    [Fact]
    public void AuditDbContext_ModelConfiguration_ConfiguresAllPropertiesAndIndexes()
    {
        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyAuditRecordConfiguration();

        var convModel = (Microsoft.EntityFrameworkCore.Metadata.IConventionModel)modelBuilder.Model;
        var entityType = convModel.FindEntityType(typeof(AuditRecordEntity));
        entityType.Should().NotBeNull();

        entityType!.GetTableName().Should().Be("audit_records");
        var primaryKey = entityType.FindPrimaryKey();
        primaryKey.Should().NotBeNull();
        primaryKey!.Properties.Select(p => p.Name).Should().Equal("Id");
        primaryKey.GetConfigurationSource().Should().Be(Microsoft.EntityFrameworkCore.Metadata.ConfigurationSource.Explicit);

        var tenant = entityType.FindProperty(nameof(AuditRecordEntity.TenantId));
        tenant!.GetMaxLength().Should().Be(128);
        tenant.IsNullable.Should().BeFalse();

        var occurred = entityType.FindProperty(nameof(AuditRecordEntity.OccurredAt));
        occurred.Should().NotBeNull();
        occurred!.IsNullable.Should().BeFalse();

        var source = entityType.FindProperty(nameof(AuditRecordEntity.Source));
        source!.GetMaxLength().Should().Be(256);
        source.IsNullable.Should().BeFalse();

        var action = entityType.FindProperty(nameof(AuditRecordEntity.ActionCode));
        action!.GetMaxLength().Should().Be(128);
        action.IsNullable.Should().BeFalse();

        var resType = entityType.FindProperty(nameof(AuditRecordEntity.ResourceType));
        resType!.GetMaxLength().Should().Be(256);
        resType.IsNullable.Should().BeFalse();

        var resId = entityType.FindProperty(nameof(AuditRecordEntity.ResourceId));
        resId!.GetMaxLength().Should().Be(256);
        resId.IsNullable.Should().BeFalse();

        var actorId = entityType.FindProperty(nameof(AuditRecordEntity.ActorId));
        actorId!.GetMaxLength().Should().Be(256);
        actorId.IsNullable.Should().BeFalse();

        var actorName = entityType.FindProperty(nameof(AuditRecordEntity.ActorName));
        actorName!.GetMaxLength().Should().Be(256);
        actorName.IsNullable.Should().BeTrue();

        var corr = entityType.FindProperty(nameof(AuditRecordEntity.CorrelationId));
        corr!.GetMaxLength().Should().Be(128);
        corr.IsNullable.Should().BeTrue();

        var caus = entityType.FindProperty(nameof(AuditRecordEntity.CausationId));
        caus!.GetMaxLength().Should().Be(128);
        caus.IsNullable.Should().BeTrue();

        var idemp = entityType.FindProperty(nameof(AuditRecordEntity.IdempotencyKey));
        idemp!.GetMaxLength().Should().Be(128);
        idemp.IsNullable.Should().BeTrue();

        var err = entityType.FindProperty(nameof(AuditRecordEntity.ErrorCode));
        err!.GetMaxLength().Should().Be(128);
        err.IsNullable.Should().BeTrue();

        var integrity = entityType.FindProperty(nameof(AuditRecordEntity.IntegrityHash));
        integrity!.GetMaxLength().Should().Be(256);
        integrity.IsNullable.Should().BeTrue();

        var prev = entityType.FindProperty(nameof(AuditRecordEntity.PreviousHash));
        prev!.GetMaxLength().Should().Be(256);
        prev.IsNullable.Should().BeTrue();

        var indexes = entityType.GetIndexes().ToList();
        indexes.Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(_indexPropTenantOccurredId));
        indexes.Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(_indexPropTenantCorr));
        indexes.Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(_indexPropTenantResource));
    }

    [Fact]
    public async Task AppendBatchAsync_EmptyList_ReturnsImmediatelyWithoutCallingFactory()
    {
        var store = new EfCoreAuditStore(new ThrowingDbContextFactory());
        await store.AppendBatchAsync(Array.Empty<AuditRecord>());
    }

    [Fact]
    public async Task QueryAsync_BoundaryTimestamp_MatchesExactFromAndTo()
    {
        var factory = CreateFactory(nameof(QueryAsync_BoundaryTimestamp_MatchesExactFromAndTo));
        var store = new EfCoreAuditStore(factory);
        var tenant = "tenant-bounds";

        var t1 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        var r1 = AuditRecordBuilder.Create().WithTenant(tenant).WithOccurredAt(t1).Build();
        var r2 = AuditRecordBuilder.Create().WithTenant(tenant).WithOccurredAt(t2).Build();

        await store.AppendBatchAsync(new[] { r1, r2 });

        var matchFrom = await store.QueryAsync(new AuditQuery { TenantId = tenant, From = t1, To = t1 });
        matchFrom.Records.Should().HaveCount(1);
        matchFrom.Records[0].Id.Should().Be(r1.Id);

        var matchTo = await store.QueryAsync(new AuditQuery { TenantId = tenant, From = t2, To = t2 });
        matchTo.Records.Should().HaveCount(1);
        matchTo.Records[0].Id.Should().Be(r2.Id);
    }

    [Fact]
    public async Task QueryAsync_ExactPageSizeMatchesListCount_HasMoreIsFalse()
    {
        var factory = CreateFactory(nameof(QueryAsync_ExactPageSizeMatchesListCount_HasMoreIsFalse));
        var store = new EfCoreAuditStore(factory);
        var tenant = "tenant-exact-page";

        var r1 = AuditRecordBuilder.BuildDefault(tenantId: tenant);
        var r2 = AuditRecordBuilder.BuildDefault(tenantId: tenant);
        await store.AppendBatchAsync(new[] { r1, r2 });

        var result = await store.QueryAsync(new AuditQuery { TenantId = tenant, PageSize = 2 });
        result.Records.Should().HaveCount(2);
        result.HasMore.Should().BeFalse();
        result.NextPageToken.Should().BeNull();
    }

    [Fact]
    public async Task AppendAsync_EmptyChangesList_DoesNotSerializeChangesJson()
    {
        var factory = CreateFactory(nameof(AppendAsync_EmptyChangesList_DoesNotSerializeChangesJson));
        var store = new EfCoreAuditStore(factory);
        var tenant = "tenant-empty-changes";

        var record = AuditRecordBuilder.BuildDefault(tenantId: tenant) with { Changes = Array.Empty<AuditChange>() };
        await store.AppendAsync(record);

        var result = await store.QueryAsync(new AuditQuery { TenantId = tenant });
        result.Records.Should().HaveCount(1);
        result.Records[0].Changes.Should().BeNull();

        await using var ctx = await factory.CreateDbContextAsync();
        var entity = await ctx.AuditRecords.FirstAsync(e => e.Id == record.Id);
        entity.ChangesJson.Should().BeNull();
    }

    [Fact]
    public async Task AppendAsync_WithSensitivityPipeline_SanitizesRecordBeforePersisting()
    {
        var factory = CreateFactory(nameof(AppendAsync_WithSensitivityPipeline_SanitizesRecordBeforePersisting));
        var pipeline = NSubstitute.Substitute.For<IAuditSensitivityPipeline>();
        var store = new EfCoreAuditStore(factory, pipeline);

        var original = AuditRecordBuilder.BuildDefault(tenantId: "t-ef-sens");
        var sanitized = AuditRecordBuilder.BuildDefault(tenantId: "t-ef-sens", resourceId: "SANITIZED-RES");

        pipeline.SanitizeAsync(original, Arg.Any<System.Threading.CancellationToken>()).Returns(sanitized);

        await store.AppendAsync(original);

        await pipeline.Received(1).SanitizeAsync(original, Arg.Any<System.Threading.CancellationToken>());
        var query = await store.QueryAsync(new AuditQuery { TenantId = "t-ef-sens" });
        query.Records.Should().HaveCount(1);
        query.Records[0].Resource.Id.Should().Be("SANITIZED-RES");
    }

    [Fact]
    public async Task AppendBatchAsync_WithSensitivityPipeline_SanitizesRecordsBeforePersisting()
    {
        var factory = CreateFactory(nameof(AppendBatchAsync_WithSensitivityPipeline_SanitizesRecordsBeforePersisting));
        var pipeline = NSubstitute.Substitute.For<IAuditSensitivityPipeline>();
        var store = new EfCoreAuditStore(factory, pipeline);

        var r1 = AuditRecordBuilder.BuildDefault(tenantId: "t-ef-batch", resourceId: "r1");
        var r2 = AuditRecordBuilder.BuildDefault(tenantId: "t-ef-batch", resourceId: "r2");
        var s1 = AuditRecordBuilder.BuildDefault(tenantId: "t-ef-batch", resourceId: "r1-sanitized");
        var s2 = AuditRecordBuilder.BuildDefault(tenantId: "t-ef-batch", resourceId: "r2-sanitized");

        pipeline.SanitizeAsync(r1, Arg.Any<System.Threading.CancellationToken>()).Returns(s1);
        pipeline.SanitizeAsync(r2, Arg.Any<System.Threading.CancellationToken>()).Returns(s2);

        await store.AppendBatchAsync(new[] { r1, r2 });

        await pipeline.Received(1).SanitizeAsync(r1, Arg.Any<System.Threading.CancellationToken>());
        await pipeline.Received(1).SanitizeAsync(r2, Arg.Any<System.Threading.CancellationToken>());

        var query = await store.QueryAsync(new AuditQuery { TenantId = "t-ef-batch" });
        query.Records.Should().HaveCount(2);
        query.Records.Select(r => r.Resource.Id).Should().Contain("r1-sanitized").And.Contain("r2-sanitized");
    }

    [Fact]
    public async Task QueryAsync_KeysetPagination_TieBreakingOccurredAt_OrdersByIdAscending()
    {
        var factory = CreateFactory(nameof(QueryAsync_KeysetPagination_TieBreakingOccurredAt_OrdersByIdAscending));
        var store = new EfCoreAuditStore(factory);
        var tenant = "tenant-tiebreak";

        var timestamp = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var id1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var id2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

        var r1 = AuditRecordBuilder.Create().WithId(id1).WithTenant(tenant).WithOccurredAt(timestamp).Build();
        var r2 = AuditRecordBuilder.Create().WithId(id2).WithTenant(tenant).WithOccurredAt(timestamp).Build();

        await store.AppendBatchAsync(new[] { r2, r1 }); // inserted out of order

        var result = await store.QueryAsync(new AuditQuery { TenantId = tenant, PageSize = 10 });
        result.Records.Should().HaveCount(2);
        result.Records[0].Id.Should().Be(id1); // Ordered by Id ascending, NOT descending!
        result.Records[1].Id.Should().Be(id2);

        // Continuation token with timestamp and id1: should return id2 (because id2 > id1), but NOT id1!
        var continuationToken = AuditCursorToken.Create(timestamp, id1);
        var pageAfterId1 = await store.QueryAsync(new AuditQuery { TenantId = tenant, ContinuationToken = continuationToken, PageSize = 10 });
        pageAfterId1.Records.Should().HaveCount(1);
        pageAfterId1.Records[0].Id.Should().Be(id2);
    }

    [Fact]
    public void ApplyAuditRecordConfiguration_CustomTableName_ConfiguresTable()
    {
        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyAuditRecordConfiguration("custom_audit_table");

        var entityType = modelBuilder.Model.FindEntityType(typeof(AuditRecordEntity));
        entityType.Should().NotBeNull();
        entityType!.GetTableName().Should().Be("custom_audit_table");
    }

    [Fact]
    public void ApplyAuditRecordConfiguration_DefaultTableName_ConfiguresAuditRecords()
    {
        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyAuditRecordConfiguration();

        var entityType = modelBuilder.Model.FindEntityType(typeof(AuditRecordEntity));
        entityType.Should().NotBeNull();
        entityType!.GetTableName().Should().Be("audit_records");
        entityType.FindProperty(nameof(AuditRecordEntity.Id))!.ValueGenerated.Should().Be(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never);
    }

    [Fact]
    public void Extensions_UseEntityFrameworkCore_AppliesDecoratorsAndRegistersSingletonStoreAndVerifier()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, KeyedTestAuditIntegrityProvider>();
        services.AddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
        services.AddSingleton<HmacAuditIntegrityService>();
        services.AddAuditing()
            .EnableSecurityAlerts()
            .UseEntityFrameworkCore(opt => opt.UseInMemoryDatabase(nameof(Extensions_UseEntityFrameworkCore_AppliesDecoratorsAndRegistersSingletonStoreAndVerifier)));

        using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        store.GetType().Name.Should().Contain("SecurityAlert");
        sp.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(store);
        sp.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<EfCoreAuditIntegrityVerifier>();
        services.First(d => d.ServiceType == typeof(IAuditStore)).Lifetime.Should().Be(ServiceLifetime.Singleton);
    }

    [Fact]
    public async Task AppendBatchAsync_MixedTenants_And_InvalidQueryArguments_Throw()
    {
        var factory = CreateFactory(nameof(AppendBatchAsync_MixedTenants_And_InvalidQueryArguments_Throw));
        var store = new EfCoreAuditStore(factory);

        Func<Task> mixed = async () => await store.AppendBatchAsync(new[]
        {
            AuditRecordBuilder.BuildDefault("tenant-1"),
            AuditRecordBuilder.BuildDefault("tenant-2")
        });
        await mixed.Should().ThrowAsync<InvalidOperationException>();

        Func<Task> badCursor = async () => await store.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-1",
            ContinuationToken = "invalid-token"
        });
        await badCursor.Should().ThrowAsync<ArgumentException>();

        Func<Task> badRange = async () => await store.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-1",
            From = DateTimeOffset.UtcNow,
            To = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await badRange.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Store_And_Verifier_ExtendedSecurityColumns_KeyRotation_And_TV05_Work()
    {
        var dbName = nameof(Store_And_Verifier_ExtendedSecurityColumns_KeyRotation_And_TV05_Work);
        var factory = CreateFactory(dbName);
        var store = new EfCoreAuditStore(factory);
        var hmac = new HmacAuditIntegrityService(new KeyedTestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        var verifier = new EfCoreAuditIntegrityVerifier(factory, hmac);

        var t0 = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);
        var r1Built = AuditRecordBuilder.Create()
            .WithOccurredAt(t0)
            .WithTenant("tenant-ef-sec")
            .WithActor(AuditActorType.User, "usr-1", "User 1")
            .WithAction("Update")
            .WithResource("Doc", "d-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-77")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Incident", "INC-9", "sess-1", AuditActorType.User, "Admin"))
            .WithMetadata("region", "us-east")
            .Build();
        var r1Unsigned = r1Built with { KeyId = "v1" };
        var h1 = hmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        var r2Unsigned = AuditRecordBuilder.BuildDefault("tenant-ef-sec") with
        {
            OccurredAt = t0.AddMinutes(5),
            KeyId = "v2"
        };
        var h2 = hmac.ComputeHash(r2Unsigned, h1);
        var r2 = r2Unsigned with { IntegrityHash = h2, PreviousHash = h1 };

        await store.AppendBatchAsync(new[] { r1, r2 });

        var filtered = await store.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-ef-sec",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-77",
            ImpersonatorId = "admin-1",
            SecurityClassification = AuditSecurityClassification.PrivilegedControl
        });
        filtered.Records.Should().ContainSingle();
        filtered.Records[0].KeyId.Should().Be("v1");
        filtered.Records[0].Context.Metadata!["region"].Should().Be("us-east");

        var fullVerify = await verifier.VerifyChainAsync("tenant-ef-sec", t0.AddMinutes(-1), t0.AddMinutes(10));
        fullVerify.IsValid.Should().BeTrue();
        fullVerify.VerifiedCount.Should().Be(2);

        // Partial window verifies r2 against predecessor r1
        var partialVerify = await verifier.VerifyChainAsync("tenant-ef-sec", t0.AddMinutes(1), t0.AddMinutes(10));
        partialVerify.IsValid.Should().BeTrue();
        partialVerify.VerifiedCount.Should().Be(1);

        // TV-05: broken genesis fails when single record has unexpected PreviousHash
        var brokenDb = CreateFactory($"{dbName}_broken");
        var brokenStore = new EfCoreAuditStore(brokenDb);
        var brokenVerifier = new EfCoreAuditIntegrityVerifier(brokenDb, hmac);
        var orphan = r2Unsigned with { PreviousHash = "orphan", IntegrityHash = hmac.ComputeHash(r2Unsigned, "orphan") };
        await brokenStore.AppendAsync(orphan);
        var brokenVerify = await brokenVerifier.VerifyChainAsync("tenant-ef-sec", t0, t0.AddMinutes(10));
        brokenVerify.IsValid.Should().BeFalse();
        brokenVerify.FirstFailedRecordId.Should().Be(orphan.Id);
    }

    private sealed class KeyedTestAuditIntegrityProvider : IAuditIntegrityProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => new byte[] { 2, 2, 2, 2 };

        public string? GetCurrentKeyId(TenantId tenantId) => "v2";

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId) =>
            keyId == "v2" ? new byte[] { 2, 2, 2, 2 } : new byte[] { 1, 1, 1, 1 };
    }

    private sealed class CustomAuditDbContext : AuditDbContext
    {
        public CustomAuditDbContext(DbContextOptions options) : base(options) { }
    }

    private sealed class ThrowingDbContextFactory : IDbContextFactory<AuditDbContext>
    {
        public AuditDbContext CreateDbContext() => throw new InvalidOperationException("Should not be called.");
        public Task<AuditDbContext> CreateDbContextAsync(System.Threading.CancellationToken cancellationToken = default) => throw new InvalidOperationException("Should not be called.");
    }
}





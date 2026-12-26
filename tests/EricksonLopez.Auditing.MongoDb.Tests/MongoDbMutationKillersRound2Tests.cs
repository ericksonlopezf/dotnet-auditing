// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.MongoDb;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.MongoDb.Tests;

public sealed class MongoDbMutationKillersRound2Tests
{
    private static readonly string[] ExpectedIndexNames =
    [
        "ix_audit_tenant_occurred_id",
        "ix_audit_chain_nonnull_unique",
        "ix_audit_tenant_correlation",
        "ix_audit_tenant_org_occurred",
        "ix_audit_tenant_class_occurred"
    ];

    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    static MongoDbMutationKillersRound2Tests()
    {
        BsonSerializer.TryRegisterSerializer(new MongoDB.Bson.Serialization.Serializers.GuidSerializer(GuidRepresentation.Standard));
    }

    private static BsonDocument RenderFilter(FilterDefinition<MongoAuditRecordDocument> filter)
    {
        var registry = BsonSerializer.SerializerRegistry;
        var serializer = registry.GetSerializer<MongoAuditRecordDocument>();
        return filter.Render(new RenderArgs<MongoAuditRecordDocument>(serializer, registry));
    }

    private static BsonDocument RenderSort(SortDefinition<MongoAuditRecordDocument> sort)
    {
        var registry = BsonSerializer.SerializerRegistry;
        var serializer = registry.GetSerializer<MongoAuditRecordDocument>();
        return sort.Render(new RenderArgs<MongoAuditRecordDocument>(serializer, registry));
    }

    private static IAsyncCursor<MongoAuditRecordDocument> CreateCursor(params MongoAuditRecordDocument[] docs)
    {
        var cursor = Substitute.For<IAsyncCursor<MongoAuditRecordDocument>>();
        var called = false;
        cursor.MoveNextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (called) return Task.FromResult(false);
            called = true;
            return Task.FromResult(docs.Length > 0);
        });
        cursor.Current.Returns(docs);
        return cursor;
    }

    private static MongoCommandException CreateCommandException(int code, string message)
    {
        var connId = new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));
        var cmd = new BsonDocument("insert", "audit_records");
        var result = new BsonDocument { { "ok", 0 }, { "code", code } };
        return new MongoCommandException(connId, message, cmd, result);
    }

    private static MongoAuditRecordDocument ToDoc(AuditRecord record)
    {
        var utc = record.OccurredAt.UtcDateTime;
        return new MongoAuditRecordDocument
        {
            Id = record.Id,
            OccurredAt = utc,
            OccurredAtTicks = utc.Ticks,
            TenantId = record.Context.TenantId.Value,
            Source = record.Context.Source,
            ActorType = (byte)record.Actor.Type,
            ActorId = record.Actor.Id,
            ActorName = record.Actor.DisplayName,
            ActionCode = record.Action.Code,
            ResourceType = record.Resource.Type,
            ResourceId = record.Resource.Id,
            AggregateType = record.Resource.AggregateType,
            AggregateId = record.Resource.AggregateId,
            Outcome = (byte)record.Outcome,
            ErrorCode = record.ErrorCode,
            CorrelationId = record.Context.CorrelationId,
            CausationId = record.Context.CausationId,
            RequestId = record.Context.RequestId,
            IpAddress = record.Context.IpAddress,
            UserAgent = record.Context.UserAgent,
            IdempotencyKey = record.Context.IdempotencyKey,
            IntegrityHash = record.IntegrityHash,
            PreviousHash = record.PreviousHash,
            KeyId = record.KeyId,
            ExecutionPlane = (byte)record.Context.ExecutionPlane,
            OrganizationId = record.Context.OrganizationId,
            SecurityClassification = (byte)record.SecurityClassification,
            ImpersonatorType = record.Impersonation is { } imp ? (byte?)imp.ImpersonatorType : null,
            ImpersonatorId = record.Impersonation?.ImpersonatorId,
            ImpersonatorName = record.Impersonation?.ImpersonatorDisplayName,
            ImpersonationJustification = record.Impersonation?.Justification,
            ImpersonationTicket = record.Impersonation?.TicketReference,
            ImpersonationSessionId = record.Impersonation?.SessionId
        };
    }

    /// <summary>
    /// Verifies <see cref="AuditingMongoDbExtensions"/> null guards short-circuit before configuring options,
    /// replaces pre-existing <see cref="IAuditRecordWriter"/> registrations, and registers <see cref="MongoAuditDatabaseProvider"/>.
    /// </summary>
    [Fact]
    public void Extensions_NullGuards_ReplaceWriter_And_DatabaseProvider()
    {
        var db = Substitute.For<IMongoDatabase>();
        var col = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        db.GetCollection<MongoAuditRecordDocument>(Arg.Any<string>()).Returns(col);

        // 1. UseMongoDb throws ArgumentNullException for databaseFactory BEFORE invoking configure or mutating Services
        var servicesNullFactory = new ServiceCollection();
        var builderNullFactory = servicesNullFactory.AddAuditing();
        var countBefore = servicesNullFactory.Count;
        var configureInvoked = false;

        Action actUseNull = () => builderNullFactory.UseMongoDb(null!, _ => configureInvoked = true);
        actUseNull.Should().Throw<ArgumentNullException>().WithParameterName("databaseFactory");
        configureInvoked.Should().BeFalse();
        servicesNullFactory.Count.Should().Be(countBefore);

        // 2. AddMongoDbAuditStore throws ArgumentNullException for databaseFactory BEFORE invoking configure or mutating Services
        var rawNullServices = new ServiceCollection();
        var rawConfigureInvoked = false;
        Action actAddNull = () => rawNullServices.AddMongoDbAuditStore(null!, _ => rawConfigureInvoked = true);
        actAddNull.Should().Throw<ArgumentNullException>().WithParameterName("databaseFactory");
        rawConfigureInvoked.Should().BeFalse();
        rawNullServices.Should().BeEmpty();

        // 3. UseMongoDb replaces pre-existing IAuditRecordWriter registration
        var servicesReplace = new ServiceCollection();
        servicesReplace.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        servicesReplace.AddSingleton(_hmac);
        var dummyWriter = new DummyAuditRecordWriter();
        servicesReplace.AddSingleton<IAuditRecordWriter>(dummyWriter);

        servicesReplace.AddAuditing().UseMongoDb(_ => db);
        using var spReplace = servicesReplace.BuildServiceProvider();
        var store = spReplace.GetRequiredService<IAuditStore>();
        var writer = spReplace.GetRequiredService<IAuditRecordWriter>();
        writer.Should().BeSameAs(store);
        writer.Should().NotBeSameAs(dummyWriter);

        // 4. AddMongoDbAuditStore registers MongoAuditDatabaseProvider
        var rawServices = new ServiceCollection();
        rawServices.AddSingleton(_hmac);
        rawServices.AddMongoDbAuditStore(_ => db);
        using var spRaw = rawServices.BuildServiceProvider();
        var dbProvider = spRaw.GetRequiredService<MongoAuditDatabaseProvider>();
        dbProvider.GetDatabase(spRaw).Should().BeSameAs(db);
    }

    /// <summary>
    /// Verifies WMajority write concern selection on both constructors, all 5 index names,
    /// double-checked index creation lock, lock release on failure, BSON batch size limit,
    /// empty metadata handling, cross-tenant message, and <see cref="MongoCommandException"/> fallbacks.
    /// </summary>
    [Fact]
    public async Task Store_WriteConcern_Indexes_Concurrency_Exceptions_And_Metadata()
    {
        // 1. Collection ctor uses WMajority write concern when Settings != null and WithWriteConcern returns non-null
        var rawCol = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        var rawMajorityCol = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        rawCol.Settings.Returns(new MongoCollectionSettings());
        rawCol.WithWriteConcern(WriteConcern.WMajority).Returns(rawMajorityCol);

        using var colStore = new MongoAuditStore(rawCol);
        var recWithEmptyMeta = AuditRecordBuilder.BuildDefault("t-meta") with
        {
            Context = new AuditContext("t-meta", "App", Metadata: new Dictionary<string, string>())
        };
        MongoAuditRecordDocument? capturedEmptyMetaDoc = null;
        rawMajorityCol
            .When(c => c.InsertOneAsync(Arg.Any<MongoAuditRecordDocument>(), Arg.Any<InsertOneOptions?>(), Arg.Any<CancellationToken>()))
            .Do(ci => capturedEmptyMetaDoc = ci.ArgAt<MongoAuditRecordDocument>(0));

        await colStore.AppendAsync(recWithEmptyMeta);
        await rawMajorityCol.Received(1).InsertOneAsync(Arg.Any<MongoAuditRecordDocument>(), Arg.Any<InsertOneOptions?>(), Arg.Any<CancellationToken>());
        await rawCol.DidNotReceive().InsertOneAsync(Arg.Any<MongoAuditRecordDocument>(), Arg.Any<InsertOneOptions?>(), Arg.Any<CancellationToken>());
        capturedEmptyMetaDoc!.Metadata.Should().BeNull();

        // 2. Database ctor skips WithWriteConcern when collection.Settings is null
        var dbNullSettings = Substitute.For<IMongoDatabase>();
        var colNullSettings = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        colNullSettings.Settings.Returns((MongoCollectionSettings?)null);
        dbNullSettings.GetCollection<MongoAuditRecordDocument>("audit_records").Returns(colNullSettings);

        using var dbNullStore = new MongoAuditStore(dbNullSettings, new MongoAuditStoreOptions { AutoCreateIndexes = false });
        await dbNullStore.AppendAsync(AuditRecordBuilder.BuildDefault("t-null-settings"));
        colNullSettings.DidNotReceive().WithWriteConcern(Arg.Any<WriteConcern>());
        await colNullSettings.Received(1).InsertOneAsync(Arg.Any<MongoAuditRecordDocument>(), Arg.Any<InsertOneOptions?>(), Arg.Any<CancellationToken>());

        // 3. Cross-tenant batch exception exact message + BSON size check on AppendBatchAsync
        var db = Substitute.For<IMongoDatabase>();
        var client = Substitute.For<IMongoClient>();
        var col = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        var majorityCol = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        var indexManager = Substitute.For<IMongoIndexManager<MongoAuditRecordDocument>>();
        col.Settings.Returns(new MongoCollectionSettings());
        col.WithWriteConcern(WriteConcern.WMajority).Returns(majorityCol);
        col.Indexes.Returns(indexManager);
        db.GetCollection<MongoAuditRecordDocument>("audit_records").Returns(col);
        db.Client.Returns(client);

        var opts = new MongoAuditStoreOptions { AutoCreateIndexes = true, UseTransactionsForBatches = true };
        using var store = new MongoAuditStore(db, opts);

        var crossTenantEx = await ((Func<Task>)(async () => await store.AppendBatchAsync(
        [
            AuditRecordBuilder.BuildDefault("t-a"),
            AuditRecordBuilder.BuildDefault("t-b")
        ]))).Should().ThrowAsync<InvalidOperationException>();
        crossTenantEx.Which.Message.Should().Be("All records in a batch must belong to the same tenant. Split cross-tenant records into separate batch operations.");

        // 4. First CreateManyAsync failure releases _indexLock so subsequent write succeeds
        var rec = AuditRecordBuilder.BuildDefault("t-lock");
        indexManager.CreateManyAsync(Arg.Any<IEnumerable<CreateIndexModel<MongoAuditRecordDocument>>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IEnumerable<string>>>(_ => throw new InvalidOperationException("transient-index-err"));
        await ((Func<Task>)(async () => await store.AppendAsync(rec))).Should().ThrowAsync<InvalidOperationException>();

        // 5. Concurrent calls hit double-checked lock (line 331) and create all 5 named indexes once
        var blockCreateTcs = new TaskCompletionSource<IEnumerable<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCreateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IEnumerable<CreateIndexModel<MongoAuditRecordDocument>>? capturedModels = null;
        indexManager.CreateManyAsync(
                Arg.Do<IEnumerable<CreateIndexModel<MongoAuditRecordDocument>>>(m => capturedModels = m.ToList()),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                enteredCreateTcs.TrySetResult();
                return blockCreateTcs.Task;
            });

        using var lockTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task1 = store.AppendAsync(rec, lockTimeoutCts.Token).AsTask();
        await enteredCreateTcs.Task.WaitAsync(lockTimeoutCts.Token);
        var task2 = store.AppendAsync(rec, lockTimeoutCts.Token).AsTask();

        blockCreateTcs.SetResult([]);
        await Task.WhenAll(task1, task2);

        await indexManager.Received(2).CreateManyAsync(Arg.Any<IEnumerable<CreateIndexModel<MongoAuditRecordDocument>>>(), Arg.Any<CancellationToken>());
        var indexNames = capturedModels!.Select(m => m.Options.Name).ToList();
        indexNames.Should().BeEquivalentTo(ExpectedIndexNames);
        capturedModels!.Single(m => m.Options.Name == "ix_audit_chain_nonnull_unique").Options.Unique.Should().BeTrue();

        // 6. AppendBatchAsync validates BSON document size
        opts.MaxDocumentBytes = 64;
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec])))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*maximum document size limit*");
        opts.MaxDocumentBytes = 16 * 1024 * 1024;

        // 7. MongoCommandException catch filter: Code == 20 (without message), Message contains "Transaction numbers" (Code != 20), and unrelated Code/Message
        var sessionCode20 = Substitute.For<IClientSessionHandle>();
        var sessionMsgMatch = Substitute.For<IClientSessionHandle>();
        var sessionOtherErr = Substitute.For<IClientSessionHandle>();
        client.StartSessionAsync(Arg.Any<ClientSessionOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(sessionCode20), Task.FromResult(sessionMsgMatch), Task.FromResult(sessionOtherErr));

        majorityCol.InsertManyAsync(sessionCode20, Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw CreateCommandException(20, "IllegalOperation"));
        await store.AppendBatchAsync([rec]);
        await majorityCol.Received(1).InsertManyAsync(Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>());

        majorityCol.InsertManyAsync(sessionMsgMatch, Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw CreateCommandException(99, "Transaction numbers are only allowed on a replica set member"));
        await store.AppendBatchAsync([rec]);
        await majorityCol.Received(2).InsertManyAsync(Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>());

        majorityCol.InsertManyAsync(sessionOtherErr, Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw CreateCommandException(99, "Unauthorized command"));
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec])))
            .Should().ThrowAsync<MongoCommandException>();
    }

    /// <summary>
    /// Verifies each extended query filter combines with <c>&amp;=</c>, descending keyset cursor uses <c>$lt</c>
    /// with millisecond-floor timestamps, ascending sort uses <c>ThenBy(OccurredAtTicks)</c>, and legacy <c>OccurredAtTicks == 0</c> fallback.
    /// </summary>
    [Fact]
    public async Task Store_QueryFilters_KeysetFloor_AscendingSort_And_OccurredAtFallback()
    {
        var collection = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        using var store = new MongoAuditStore(collection);

        FilterDefinition<MongoAuditRecordDocument>? capturedFilter = null;
        FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>? capturedOptions = null;

        collection.FindAsync(
                Arg.Do<FilterDefinition<MongoAuditRecordDocument>>(f => capturedFilter = f),
                Arg.Do<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(o => capturedOptions = o),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateCursor()));

        // 1. Individual &= assertions for ExecutionPlane, OrganizationId, ImpersonatorId, SecurityClassification
        await store.QueryAsync(new AuditQuery { TenantId = "t-f", ExecutionPlane = AuditExecutionPlane.Control });
        var planeDoc = RenderFilter(capturedFilter!);
        planeDoc.Contains("$or").Should().BeFalse();
        planeDoc["tenantId"].AsString.Should().Be("t-f");
        planeDoc["executionPlane"].AsInt32.Should().Be((int)AuditExecutionPlane.Control);

        await store.QueryAsync(new AuditQuery { TenantId = "t-f", OrganizationId = "org-1" });
        var orgDoc = RenderFilter(capturedFilter!);
        orgDoc.Contains("$or").Should().BeFalse();
        orgDoc["tenantId"].AsString.Should().Be("t-f");
        orgDoc["organizationId"].AsString.Should().Be("org-1");

        await store.QueryAsync(new AuditQuery { TenantId = "t-f", ImpersonatorId = "imp-1" });
        var impDoc = RenderFilter(capturedFilter!);
        impDoc.Contains("$or").Should().BeFalse();
        impDoc["tenantId"].AsString.Should().Be("t-f");
        impDoc["impersonatorId"].AsString.Should().Be("imp-1");

        await store.QueryAsync(new AuditQuery { TenantId = "t-f", SecurityClassification = AuditSecurityClassification.BreakGlass });
        var secDoc = RenderFilter(capturedFilter!);
        secDoc.Contains("$or").Should().BeFalse();
        secDoc["tenantId"].AsString.Should().Be("t-f");
        secDoc["securityClassification"].AsInt32.Should().Be((int)AuditSecurityClassification.BreakGlass);

        // 2. Descending cursor with To == null checks exact $lt (not $lte), exact cursorMsFloor, and &= (top-level tenantId)
        var cursorSubMs = new DateTimeOffset(2026, 6, 1, 10, 0, 0, 500, TimeSpan.Zero).AddTicks(4321);
        var expectedMsFloor = new DateTime(2026, 6, 1, 10, 0, 0, 500, DateTimeKind.Utc);
        var cursorId = Guid.NewGuid();
        await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-f",
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = AuditCursorToken.Create(cursorSubMs, cursorId)
        });
        var descCursorDoc = RenderFilter(capturedFilter!);
        descCursorDoc.Contains("tenantId").Should().BeTrue();
        descCursorDoc["tenantId"].AsString.Should().Be("t-f");
        var orBranches = descCursorDoc["$or"].AsBsonArray;
        var firstBranchOccurredAt = orBranches[0].AsBsonDocument["occurredAt"].AsBsonDocument;
        firstBranchOccurredAt.Contains("$lt").Should().BeTrue();
        firstBranchOccurredAt.Contains("$gt").Should().BeFalse();
        firstBranchOccurredAt["$lt"].ToUniversalTime().Should().Be(expectedMsFloor);

        // 3. Ascending sort asserts occurredAt: 1, occurredAtTicks: 1, _id: 1 AND ToRecord OccurredAtTicks == 0 fallback
        var expectedLegacyOccurredAt = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var legacyDoc = new MongoAuditRecordDocument
        {
            Id = Guid.NewGuid(),
            OccurredAt = expectedLegacyOccurredAt,
            OccurredAtTicks = 0,
            TenantId = "t-f",
            Source = "src",
            ActorType = (byte)AuditActorType.User,
            ActorId = "u1",
            ActionCode = "READ",
            ResourceType = "Doc",
            ResourceId = "1",
            Outcome = (byte)AuditOutcome.Success
        };
        collection.FindAsync(
                Arg.Do<FilterDefinition<MongoAuditRecordDocument>>(f => capturedFilter = f),
                Arg.Do<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(o => capturedOptions = o),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateCursor(legacyDoc)));

        var ascRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-f",
            SortDirection = AuditSortDirection.Ascending
        });
        var ascSortDoc = RenderSort(capturedOptions!.Sort);
        ascSortDoc["occurredAt"].AsInt32.Should().Be(1);
        ascSortDoc["occurredAtTicks"].AsInt32.Should().Be(1);
        ascSortDoc["_id"].AsInt32.Should().Be(1);
        ascRes.Records.Should().ContainSingle();
        ascRes.Records[0].OccurredAt.Should().Be(new DateTimeOffset(expectedLegacyOccurredAt, TimeSpan.Zero));
    }

    /// <summary>
    /// Verifies <see cref="MongoAuditIntegrityVerifier"/> exact millisecond floor/ceiling filter bounds,
    /// <see cref="FindOptions{TDocument, TProjection}"/> sort/batch configuration, and predecessor loop short-circuiting.
    /// </summary>
    [Fact]
    public async Task Verifier_MillisecondRounding_FindOptions_And_PredecessorShortCircuit()
    {
        var col = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        var verifier = new MongoAuditIntegrityVerifier(col, _hmac);

        var capturedFilters = new List<FilterDefinition<MongoAuditRecordDocument>>();
        var capturedOptions = new List<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>();

        var baseMs = new DateTimeOffset(2026, 6, 1, 10, 0, 0, 100, TimeSpan.Zero);
        var fromSubMs = baseMs.AddTicks(200);
        var untilExactMs = new DateTimeOffset(2026, 6, 1, 10, 0, 0, 500, TimeSpan.Zero);
        var expectedFromFloor = new DateTime(2026, 6, 1, 10, 0, 0, 100, DateTimeKind.Utc);
        var expectedUntilExact = new DateTime(2026, 6, 1, 10, 0, 0, 500, DateTimeKind.Utc);

        var predEarlierBase = AuditRecordBuilder.Create().WithTenant("t-mv").WithOccurredAt(baseMs.AddTicks(50)).Build() with
        {
            OccurredAt = baseMs.AddTicks(50)
        };
        var predEarlier = predEarlierBase with { PreviousHash = null, IntegrityHash = "earlier-hash" };

        var predLatestBase = AuditRecordBuilder.Create().WithTenant("t-mv").WithOccurredAt(baseMs.AddTicks(100)).Build() with
        {
            OccurredAt = baseMs.AddTicks(100)
        };
        var predLatest = predLatestBase with { PreviousHash = "earlier-hash", IntegrityHash = _hmac.ComputeHash(predLatestBase, "earlier-hash") };

        var winRecBase = AuditRecordBuilder.Create().WithTenant("t-mv").WithOccurredAt(fromSubMs).Build() with
        {
            OccurredAt = fromSubMs
        };
        var winRec = winRecBase with
        {
            PreviousHash = predLatest.IntegrityHash,
            IntegrityHash = _hmac.ComputeHash(winRecBase, predLatest.IntegrityHash)
        };

        // 1. Two matching predecessors in same batch tests `break;` (must keep predLatest, not overwrite with predEarlier)
        col.FindAsync(
                Arg.Do<FilterDefinition<MongoAuditRecordDocument>>(f => capturedFilters.Add(f)),
                Arg.Do<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(o => capturedOptions.Add(o)),
                Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult(CreateCursor(ToDoc(predLatest), ToDoc(predEarlier))),
                _ => Task.FromResult(CreateCursor(ToDoc(winRec))));

        var resSameBatch = await verifier.VerifyChainAsync("t-mv", fromSubMs, untilExactMs);
        resSameBatch.IsValid.Should().BeTrue();
        resSameBatch.VerifiedCount.Should().Be(1);

        // Verify exact predecessor & window filters + FindOptions
        capturedFilters.Should().HaveCount(2);
        var predFilterDoc = RenderFilter(capturedFilters[0]);
        predFilterDoc["occurredAt"].AsBsonDocument["$lte"].ToUniversalTime().Should().Be(expectedFromFloor);

        var winFilterDoc = RenderFilter(capturedFilters[1]);
        winFilterDoc["occurredAt"].AsBsonDocument["$gte"].ToUniversalTime().Should().Be(expectedFromFloor);
        winFilterDoc["occurredAt"].AsBsonDocument["$lte"].ToUniversalTime().Should().Be(expectedUntilExact);

        capturedOptions[0].BatchSize.Should().Be(16);
        var predSortDoc = RenderSort(capturedOptions[0].Sort);
        predSortDoc["occurredAt"].AsInt32.Should().Be(-1);
        predSortDoc["occurredAtTicks"].AsInt32.Should().Be(-1);
        predSortDoc["_id"].AsInt32.Should().Be(-1);

        capturedOptions[1].BatchSize.Should().Be(256);
        var winSortDoc = RenderSort(capturedOptions[1].Sort);
        winSortDoc["occurredAt"].AsInt32.Should().Be(1);
        winSortDoc["occurredAtTicks"].AsInt32.Should().Be(1);
        winSortDoc["_id"].AsInt32.Should().Be(1);

        // 2. Multi-batch predecessor cursor tests `foundPredecessor = true;` (must stop after batch 1) + sub-ms until ceiling
        var untilPlusOneTick = untilExactMs.AddTicks(1);
        var expectedUntilCeil = new DateTime(2026, 6, 1, 10, 0, 0, 501, DateTimeKind.Utc);
        var multiBatchPredCursor = Substitute.For<IAsyncCursor<MongoAuditRecordDocument>>();
        var batchIndex = 0;
        multiBatchPredCursor.MoveNextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            batchIndex++;
            return Task.FromResult(batchIndex <= 2);
        });
        multiBatchPredCursor.Current.Returns(_ => batchIndex == 1 ? [ToDoc(predLatest)] : [ToDoc(predEarlier)]);

        var col2 = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        var verifier2 = new MongoAuditIntegrityVerifier(col2, _hmac);
        var capturedFilters2 = new List<FilterDefinition<MongoAuditRecordDocument>>();
        col2.FindAsync(
                Arg.Do<FilterDefinition<MongoAuditRecordDocument>>(f => capturedFilters2.Add(f)),
                Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(),
                Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult(multiBatchPredCursor),
                _ => Task.FromResult(CreateCursor(ToDoc(winRec))));

        var resMultiBatch = await verifier2.VerifyChainAsync("t-mv", fromSubMs, untilPlusOneTick);
        resMultiBatch.IsValid.Should().BeTrue();
        await multiBatchPredCursor.Received(1).MoveNextAsync(Arg.Any<CancellationToken>());
        var ceilFilterDoc = RenderFilter(capturedFilters2[1]);
        ceilFilterDoc["occurredAt"].AsBsonDocument["$lte"].ToUniversalTime().Should().Be(expectedUntilCeil);
    }

    private sealed class DummyAuditRecordWriter : IAuditRecordWriter
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}

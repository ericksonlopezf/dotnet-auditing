// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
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
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.MongoDb.Tests;

/// <summary>
/// Targeted unit tests covering MongoDB options, DI extensions, BSON size guards,
/// index creation, replica-set transaction fallbacks, descending cursors, and integrity verification.
/// </summary>
public sealed class MongoDbMutationTests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    static MongoDbMutationTests()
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
            Changes = record.Changes?.Select(c => new MongoAuditChangeDocument
            {
                Field = c.Field,
                OldValue = c.OldValue,
                NewValue = c.NewValue,
                IsRedacted = c.IsRedacted
            }).ToList(),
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
            ImpersonationSessionId = record.Impersonation?.SessionId,
            Metadata = record.Context.Metadata?.ToDictionary(k => k.Key, v => v.Value, StringComparer.Ordinal)
        };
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

    [Fact]
    public void Options_DatabaseProvider_And_Extensions_ValidateGuardsDefaultsAndSingletons()
    {
        var opts = new MongoAuditStoreOptions();
        opts.AutoCreateIndexes.Should().BeTrue();
        opts.UseTransactionsForBatches.Should().BeTrue();
        opts.MaxDocumentBytes.Should().Be(16 * 1024 * 1024);

        Assert.Throws<ArgumentNullException>(() => new MongoAuditDatabaseProvider(null!));
        var db = Substitute.For<IMongoDatabase>();
        var col = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        db.GetCollection<MongoAuditRecordDocument>(Arg.Any<string>()).Returns(col);
        var dbProvider = new MongoAuditDatabaseProvider(_ => db);
        Assert.Throws<ArgumentNullException>(() => dbProvider.GetDatabase(null!));

        var services = new ServiceCollection();
        var builder = services.AddAuditing();
        Assert.Throws<ArgumentNullException>(() => AuditingMongoDbExtensions.UseMongoDb(null!, _ => db));
        Assert.Throws<ArgumentNullException>(() => builder.UseMongoDb(null!));
        Assert.Throws<ArgumentNullException>(() => AuditingMongoDbExtensions.AddMongoDbAuditStore(null!, _ => db));
        Assert.Throws<ArgumentNullException>(() => services.AddMongoDbAuditStore(null!));

        var configured = false;
        builder.UseMongoDb(_ => db, o => { configured = true; o.CollectionName = "custom_col"; }).Should().BeSameAs(builder);
        configured.Should().BeTrue();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton(_hmac);

        using var sp1 = services.BuildServiceProvider();
        sp1.GetRequiredService<IAuditStore>().Should().BeOfType<MongoAuditStore>();
        sp1.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp1.GetRequiredService<IAuditStore>());
        sp1.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<MongoAuditIntegrityVerifier>();

        var rawServices = new ServiceCollection();
        var configuredRaw = false;
        rawServices.AddMongoDbAuditStore(_ => db, o => { configuredRaw = true; o.AutoCreateIndexes = false; }).Should().BeSameAs(rawServices);
        configuredRaw.Should().BeTrue();
        rawServices.AddSingleton(_hmac);
        using var sp2 = rawServices.BuildServiceProvider();
        sp2.GetRequiredService<IAuditStore>().Should().BeOfType<MongoAuditStore>();
        sp2.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp2.GetRequiredService<IAuditStore>());
        sp2.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<MongoAuditIntegrityVerifier>();
    }

    [Fact]
    public async Task Store_WriteConcern_IndexCreation_BsonLimit_Sensitivity_And_Transactions()
    {
        var db = Substitute.For<IMongoDatabase>();
        var client = Substitute.For<IMongoClient>();
        var collection = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        var majorityCollection = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        var indexManager = Substitute.For<IMongoIndexManager<MongoAuditRecordDocument>>();

        collection.Settings.Returns(new MongoCollectionSettings());
        collection.WithWriteConcern(WriteConcern.WMajority).Returns(majorityCollection);
        collection.Indexes.Returns(indexManager);
        db.GetCollection<MongoAuditRecordDocument>("audit_records").Returns(collection);
        db.Client.Returns(client);

        var rec = AuditRecordBuilder.Create()
            .WithTenant("t-mongo")
            .WithAction(AuditAction.Update)
            .WithResource("Doc", "1")
            .AddChange("Email", "a\0@b.com", "c\0@d.com")
            .Build();

        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        var opts = new MongoAuditStoreOptions { AutoCreateIndexes = true, UseTransactionsForBatches = true };
        using var store = new MongoAuditStore(db, opts, pipeline);

        // Null guards & validation
        await ((Func<Task>)(async () => await store.AppendAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await store.AppendBatchAsync([]);
        var invalidCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var defaultTenant = AuditRecordBuilder.BuildDefault() with { Context = invalidCtx };
        await ((Func<Task>)(async () => await store.AppendAsync(defaultTenant))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, null!]))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, defaultTenant]))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, AuditRecordBuilder.BuildDefault("other")]))).Should().ThrowAsync<InvalidOperationException>();

        // 1. AppendAsync triggers WMajority write concern + creates 5 indexes once
        MongoAuditRecordDocument? capturedSanitizedDoc = null;
        majorityCollection
            .When(c => c.InsertOneAsync(Arg.Any<MongoAuditRecordDocument>(), Arg.Any<InsertOneOptions?>(), Arg.Any<CancellationToken>()))
            .Do(ci => capturedSanitizedDoc = ci.ArgAt<MongoAuditRecordDocument>(0));

        await store.AppendAsync(rec);
        await majorityCollection.Received(1).InsertOneAsync(
            Arg.Is<MongoAuditRecordDocument>(d => d.Changes![0].NewValue == "c@d.com"),
            Arg.Any<InsertOneOptions?>(),
            Arg.Any<CancellationToken>());
        await indexManager.Received(1).CreateManyAsync(
            Arg.Is<IEnumerable<CreateIndexModel<MongoAuditRecordDocument>>>(m =>
                m.Count() == 5 &&
                m.Any(x => x.Options.Name == "ix_audit_chain_nonnull_unique" && x.Options.Unique == true)),
            Arg.Any<CancellationToken>());

        // 2. Second write does NOT re-create indexes (_indexesEnsured) and runs replica-set transaction path
        var session = Substitute.For<IClientSessionHandle>();
        client.StartSessionAsync(Arg.Any<ClientSessionOptions?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(session));
        await store.AppendBatchAsync([rec]);
        await indexManager.Received(1).CreateManyAsync(Arg.Any<IEnumerable<CreateIndexModel<MongoAuditRecordDocument>>>(), Arg.Any<CancellationToken>());
        session.Received(1).StartTransaction(Arg.Any<TransactionOptions?>());
        await majorityCollection.Received(1).InsertManyAsync(session, Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>());
        await session.Received(1).CommitTransactionAsync(Arg.Any<CancellationToken>());

        // 3. Fallback when StartSessionAsync throws NotSupportedException or MongoClientException
        client.StartSessionAsync(Arg.Any<ClientSessionOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IClientSessionHandle>>(_ => throw new NotSupportedException("no-sessions"));
        await store.AppendBatchAsync([rec]);
        await majorityCollection.Received(1).InsertManyAsync(Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>());

        client.StartSessionAsync(Arg.Any<ClientSessionOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IClientSessionHandle>>(_ => throw new MongoClientException("client-no-tx"));
        await store.AppendBatchAsync([rec]);
        await majorityCollection.Received(2).InsertManyAsync(Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>());

        // 4. Fallback when session.StartTransaction throws NotSupportedException
        var standaloneSession = Substitute.For<IClientSessionHandle>();
        standaloneSession.When(s => s.StartTransaction(Arg.Any<TransactionOptions?>())).Throw(new NotSupportedException("standalone"));
        client.StartSessionAsync(Arg.Any<ClientSessionOptions?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(standaloneSession));
        await store.AppendBatchAsync([rec]);
        await majorityCollection.Received(3).InsertManyAsync(Arg.Any<IEnumerable<MongoAuditRecordDocument>>(), Arg.Any<InsertManyOptions?>(), Arg.Any<CancellationToken>());

        // 5. BSON size limit check: exact size passes, -1 throws, <= 0 disables check
        var exactBytes = capturedSanitizedDoc!.ToBson().Length;
        opts.MaxDocumentBytes = exactBytes;
        await store.AppendAsync(rec);
        opts.MaxDocumentBytes = exactBytes - 1;
        await ((Func<Task>)(async () => await store.AppendAsync(rec))).Should().ThrowAsync<InvalidOperationException>();
        opts.MaxDocumentBytes = 0;
        await store.AppendAsync(rec);

        // 6. Collection ctor sets AutoCreateIndexes = false and handles WithWriteConcern returning null
        var rawCol = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        rawCol.Settings.Returns(new MongoCollectionSettings());
        rawCol.WithWriteConcern(WriteConcern.WMajority).Returns((IMongoCollection<MongoAuditRecordDocument>)null!);
        var rawIdx = Substitute.For<IMongoIndexManager<MongoAuditRecordDocument>>();
        rawCol.Indexes.Returns(rawIdx);
        using var colStore = new MongoAuditStore(rawCol);
        await colStore.AppendAsync(rec);
        await rawCol.Received(1).InsertOneAsync(Arg.Any<MongoAuditRecordDocument>(), Arg.Any<InsertOneOptions?>(), Arg.Any<CancellationToken>());
        await rawIdx.DidNotReceive().CreateManyAsync(Arg.Any<IEnumerable<CreateIndexModel<MongoAuditRecordDocument>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Store_QueryBoundaries_Filters_DescendingSortAndCursor_TotalCount_And_MappingEdgeCases()
    {
        var collection = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        using var store = new MongoAuditStore(collection);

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

        FilterDefinition<MongoAuditRecordDocument>? capturedFilter = null;
        FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>? capturedOptions = null;

        var docPartial = new MongoAuditRecordDocument
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            OccurredAtTicks = 0, // tests legacy fallback when OccurredAtTicks == 0
            TenantId = "t-q",
            Source = "src",
            ActorType = (byte)AuditActorType.User,
            ActorId = "a1",
            ActionCode = "UPDATE",
            ResourceType = "Doc",
            ResourceId = "1",
            Outcome = (byte)AuditOutcome.Success,
            Changes = [],
            Metadata = new Dictionary<string, string> { ["k"] = "v" },
            ImpersonatorId = "imp-only",
            ImpersonationJustification = "   "
        };
        var docDefaultImp = new MongoAuditRecordDocument
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow.AddSeconds(-1),
            OccurredAtTicks = DateTime.UtcNow.AddSeconds(-1).Ticks,
            TenantId = "t-q",
            Source = "src",
            ActorType = (byte)AuditActorType.User,
            ActorId = "a1",
            ActionCode = "UPDATE",
            ResourceType = "Doc",
            ResourceId = "2",
            Outcome = (byte)AuditOutcome.Success,
            ImpersonatorType = null,
            ImpersonatorId = "imp-2",
            ImpersonationJustification = "Support"
        };

        collection.CountDocumentsAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<CountOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(25L));
        collection.FindAsync(
                Arg.Do<FilterDefinition<MongoAuditRecordDocument>>(f => capturedFilter = f),
                Arg.Do<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(o => capturedOptions = o),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateCursor(docPartial, docDefaultImp)));

        var ts = DateTimeOffset.UtcNow;
        var cursorTs = ts.AddMinutes(-5);
        var cursorId = Guid.NewGuid();

        var res = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-q",
            ActorId = "a1",
            ActionCode = "UPDATE",
            ResourceType = "Doc",
            ResourceId = "1",
            Outcome = AuditOutcome.Success,
            From = ts.AddHours(-1),
            To = ts,
            CorrelationId = "corr-1",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-1",
            ImpersonatorId = "imp-1",
            SecurityClassification = AuditSecurityClassification.BreakGlass,
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = AuditCursorToken.Create(cursorTs, cursorId),
            IncludeTotalCount = true,
            PageSize = 1
        });

        res.TotalCount.Should().Be(25L);
        res.HasMore.Should().BeTrue();
        res.NextPageToken.Should().NotBeNull();
        res.Records.Should().HaveCount(1);
        res.Records[0].Changes.Should().BeNull();
        res.Records[0].Impersonation.Should().BeNull();

        var filterBson = RenderFilter(capturedFilter!).ToString();
        filterBson.Should().Contain("executionPlane");
        filterBson.Should().Contain("organizationId");
        filterBson.Should().Contain("impersonatorId");
        filterBson.Should().Contain("securityClassification");
        filterBson.Should().Contain("$lt");

        var sortBson = RenderSort(capturedOptions!.Sort);
        sortBson["occurredAt"].AsInt32.Should().Be(-1);
        sortBson["occurredAtTicks"].AsInt32.Should().Be(-1);
        sortBson["_id"].AsInt32.Should().Be(-1);
        capturedOptions.Limit.Should().Be(2);

        // PageSize = 1000 & From == To & IncludeTotalCount = false & whitespace filters ignored
        var docServiceImp = new MongoAuditRecordDocument
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow.AddSeconds(-2),
            OccurredAtTicks = DateTime.UtcNow.AddSeconds(-2).Ticks,
            TenantId = "t-q",
            Source = "src",
            ActorType = (byte)AuditActorType.User,
            ActorId = "a1",
            ActionCode = "UPDATE",
            ResourceType = "Doc",
            ResourceId = "3",
            Outcome = (byte)AuditOutcome.Success,
            ImpersonatorType = (byte)AuditActorType.Service,
            ImpersonatorId = "imp-svc",
            ImpersonationJustification = "Service job",
            Metadata = new Dictionary<string, string>()
        };
        collection.FindAsync(
                Arg.Do<FilterDefinition<MongoAuditRecordDocument>>(f => capturedFilter = f),
                Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateCursor(docDefaultImp, docServiceImp)));

        var res2 = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-q",
            From = ts,
            To = ts,
            OrganizationId = "  ",
            ImpersonatorId = "  ",
            IncludeTotalCount = false,
            PageSize = 1000
        });
        res2.TotalCount.Should().BeNull();
        res2.HasMore.Should().BeFalse();
        res2.Records[0].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.User);
        res2.Records[1].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);
        var wsFilterBson = RenderFilter(capturedFilter!).ToString();
        wsFilterBson.Should().NotContain("organizationId");
        wsFilterBson.Should().NotContain("impersonatorId");

        // Single-bound From-only and To-only queries render distinct filters without $lt/$gt cursor
        await store.QueryAsync(new AuditQuery { TenantId = "t-q", From = ts, To = null });
        var fromOnlyBson = RenderFilter(capturedFilter!).ToString();
        fromOnlyBson.Should().Contain("$gte").And.NotContain("$lte").And.NotContain("occurredAtTicks");

        await store.QueryAsync(new AuditQuery { TenantId = "t-q", From = null, To = ts });
        var toOnlyBson = RenderFilter(capturedFilter!).ToString();
        toOnlyBson.Should().Contain("$lte").And.NotContain("$gte").And.NotContain("occurredAtTicks");
    }

    [Fact]
    public async Task Verifier_Guards_SubMsPredecessor_InclusiveWindow_FailureModes_And_Cancellation()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoAuditIntegrityVerifier((IMongoCollection<MongoAuditRecordDocument>)null!, _hmac));
        var col = Substitute.For<IMongoCollection<MongoAuditRecordDocument>>();
        Assert.Throws<ArgumentNullException>(() => new MongoAuditIntegrityVerifier(col, null!));
        Assert.Throws<ArgumentNullException>(() => new MongoAuditIntegrityVerifier(null!, new MongoAuditStoreOptions(), _hmac));
        var db = Substitute.For<IMongoDatabase>();
        Assert.Throws<ArgumentNullException>(() => new MongoAuditIntegrityVerifier(db, null!, _hmac));
        Assert.Throws<ArgumentNullException>(() => new MongoAuditIntegrityVerifier(db, new MongoAuditStoreOptions(), null!));

        var verifier = new MongoAuditIntegrityVerifier(col, _hmac);
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("  ", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<ArgumentException>();

        var baseMs = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var predTime = baseMs.AddTicks(100);
        var fromTime = baseMs.AddTicks(200);
        var untilTime = baseMs.AddTicks(400);

        var rPredBase = AuditRecordBuilder.Create().WithTenant("t-mv").WithOccurredAt(predTime).Build() with { OccurredAt = predTime };
        var rPred = rPredBase with { PreviousHash = null, IntegrityHash = _hmac.ComputeHash(rPredBase, null) };

        var rWin1Base = AuditRecordBuilder.Create().WithTenant("t-mv").WithOccurredAt(fromTime).Build() with { OccurredAt = fromTime };
        var rWin1 = rWin1Base with { PreviousHash = rPred.IntegrityHash, IntegrityHash = _hmac.ComputeHash(rWin1Base, rPred.IntegrityHash) };

        var rWin2Base = AuditRecordBuilder.Create().WithTenant("t-mv").WithOccurredAt(untilTime).Build() with { OccurredAt = untilTime };
        var rWin2 = rWin2Base with { PreviousHash = rWin1.IntegrityHash, IntegrityHash = _hmac.ComputeHash(rWin2Base, rWin1.IntegrityHash) };

        var rAfterBase = AuditRecordBuilder.Create().WithTenant("t-mv").WithOccurredAt(untilTime.AddTicks(100)).Build() with { OccurredAt = untilTime.AddTicks(100) };
        var rAfter = rAfterBase with { PreviousHash = rWin2.IntegrityHash, IntegrityHash = _hmac.ComputeHash(rAfterBase, rWin2.IntegrityHash) };

        // 1. MinValue skips predecessor FindAsync
        col.FindAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateCursor(ToDoc(rPred), ToDoc(rWin1))));
        var minRes = await verifier.VerifyChainAsync("t-mv", DateTimeOffset.MinValue, fromTime);
        minRes.IsValid.Should().BeTrue();
        minRes.VerifiedCount.Should().Be(2);
        await col.Received(1).FindAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(), Arg.Any<CancellationToken>());

        // 2. from > MinValue: predecessor search skips doc >= fromTime (same ms), picks rPred < fromTime; window skips out-of-range sub-ms docs
        col.ClearReceivedCalls();
        col.FindAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult(CreateCursor(ToDoc(rWin1), ToDoc(rPred))),
                _ => Task.FromResult(CreateCursor(ToDoc(rPred), ToDoc(rWin1), ToDoc(rWin2), ToDoc(rAfter))));

        var subRes = await verifier.VerifyChainAsync("t-mv", fromTime, untilTime);
        subRes.IsValid.Should().BeTrue();
        subRes.VerifiedCount.Should().Be(2);
        await col.Received(2).FindAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(), Arg.Any<CancellationToken>());

        // 3. Chain break & tamper failure reasons
        col.FindAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateCursor(ToDoc(rWin1 with { PreviousHash = "broken" }))));
        var breakRes = await verifier.VerifyChainAsync("t-mv", DateTimeOffset.MinValue, untilTime);
        breakRes.IsValid.Should().BeFalse();
        breakRes.FirstFailedRecordId.Should().Be(rWin1.Id);
        breakRes.FailureReason.Should().Contain("Chain break");

        col.FindAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateCursor(ToDoc(rPred with { IntegrityHash = "tampered" }))));
        var tamperRes = await verifier.VerifyChainAsync("t-mv", DateTimeOffset.MinValue, untilTime);
        tamperRes.IsValid.Should().BeFalse();
        tamperRes.FirstFailedRecordId.Should().Be(rPred.Id);
        tamperRes.FailureReason.Should().Contain("Integrity hash mismatch");

        // 4. Cancellation inside cursor loop
        using var cts = new CancellationTokenSource();
        var cancelCursor = Substitute.For<IAsyncCursor<MongoAuditRecordDocument>>();
        cancelCursor.MoveNextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cts.Cancel();
            return Task.FromResult(true);
        });
        cancelCursor.Current.Returns([ToDoc(rPred)]);
        col.FindAsync(Arg.Any<FilterDefinition<MongoAuditRecordDocument>>(), Arg.Any<FindOptions<MongoAuditRecordDocument, MongoAuditRecordDocument>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(cancelCursor));

        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-mv", DateTimeOffset.MinValue, untilTime, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }
}

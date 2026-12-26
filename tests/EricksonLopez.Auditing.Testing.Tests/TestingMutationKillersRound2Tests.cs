// Copyright © Erickson Lopez. MIT License.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Auditing.Testing.Tests;

public sealed class TestingMutationKillersRound2Tests
{
    /// <summary>
    /// Verifies GetLatestIntegrityHashAsync, Records, ForTenant, ForActor, Count, Clear, AppendAsync, and null/cancellation guards.
    /// </summary>
    [Fact]
    public async Task InMemoryAuditStore_HelpersIntegrityHeadAppendAndGuards_BehaveDeterministically()
    {
        var store = new InMemoryAuditStore();

        Func<Task> nullAppend = () => store.AppendAsync(null!).AsTask();
        await nullAppend.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullBatch = () => store.AppendBatchAsync(null!).AsTask();
        await nullBatch.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullQuery = () => store.QueryAsync(null!).AsTask();
        await nullQuery.Should().ThrowAsync<ArgumentNullException>();

        var r1 = AuditRecordBuilder.Create()
            .WithTenant("tenant-a")
            .WithActor(AuditActorType.User, "actor-1")
            .WithIntegrityHash("hash-a1")
            .Build();
        var r2 = AuditRecordBuilder.Create()
            .WithTenant("tenant-b")
            .WithActor(AuditActorType.User, "actor-2")
            .WithIntegrityHash("hash-b1")
            .Build();
        var r3 = AuditRecordBuilder.Create()
            .WithTenant("tenant-a")
            .WithActor(AuditActorType.User, "actor-2")
            .WithIntegrityHash("hash-a2")
            .Build();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> canceledAppend = () => store.AppendAsync(r1, cts.Token).AsTask();
        await canceledAppend.Should().ThrowAsync<OperationCanceledException>();
        store.Count.Should().Be(0);

        Func<Task> canceledBatch = () => store.AppendBatchAsync(new[] { r1 }, cts.Token).AsTask();
        await canceledBatch.Should().ThrowAsync<OperationCanceledException>();
        store.Count.Should().Be(0);

        Func<Task> canceledQuery = () => store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-a") }, cts.Token).AsTask();
        await canceledQuery.Should().ThrowAsync<OperationCanceledException>();

        await store.AppendAsync(r1);
        await store.AppendAsync(r2);
        await store.AppendAsync(r3);

        store.Count.Should().Be(3);
        store.Records.Select(r => r.Id).Should().Equal(r1.Id, r2.Id, r3.Id);

        (await store.GetLatestIntegrityHashAsync(new TenantId("tenant-a"))).Should().Be("hash-a2");
        (await store.GetLatestIntegrityHashAsync(new TenantId("tenant-b"))).Should().Be("hash-b1");
        (await store.GetLatestIntegrityHashAsync(new TenantId("tenant-missing"))).Should().BeNull();

        store.ForTenant("tenant-a").Select(r => r.Id).Should().Equal(r1.Id, r3.Id);
        store.ForActor("actor-2").Select(r => r.Id).Should().Equal(r2.Id, r3.Id);

        store.Clear();
        store.Count.Should().Be(0);
        store.Records.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies every individual query filter, null filter passthrough, date boundary exclusivity/inclusivity, and IncludeTotalCount.
    /// </summary>
    [Fact]
    public async Task InMemoryAuditStore_QueryFiltersTotalCountAndDateBounds_FilterAccurately()
    {
        var store = new InMemoryAuditStore();
        var t1 = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);
        var t3 = t1.AddMinutes(10);

        var rec1 = AuditRecordBuilder.Create()
            .WithTenant("t-filter")
            .WithActor(AuditActorType.User, "actor-a")
            .WithAction("READ")
            .WithResource("Order", "ord-1")
            .WithOutcome(AuditOutcome.Success)
            .WithOccurredAt(t1)
            .WithCorrelationId("corr-1")
            .Build();

        var rec2 = AuditRecordBuilder.Create()
            .WithTenant("t-filter")
            .WithActor(AuditActorType.User, "actor-b")
            .WithAction("UPDATE")
            .WithResource("Invoice", "inv-2")
            .WithOutcome(AuditOutcome.Failure)
            .WithOccurredAt(t2)
            .WithImpersonation(AuditImpersonation.ForSupportSession("imp-1", "TKT-1", "Support"))
            .Build();

        var rec3 = AuditRecordBuilder.Create()
            .WithTenant("t-filter")
            .WithActor(AuditActorType.User, "actor-a")
            .WithAction("DELETE")
            .WithResource("Order", "ord-3")
            .WithOutcome(AuditOutcome.Partial)
            .WithOccurredAt(t3)
            .WithCorrelationId("corr-3")
            .Build();

        await store.AppendBatchAsync(new[] { rec1, rec2, rec3 });

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", ActorId = "actor-a" }))
            .Records.Select(r => r.Id).Should().Equal(rec1.Id, rec3.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", ActionCode = "UPDATE" }))
            .Records.Select(r => r.Id).Should().Equal(rec2.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", ResourceType = "Invoice" }))
            .Records.Select(r => r.Id).Should().Equal(rec2.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", ResourceId = "ord-3" }))
            .Records.Select(r => r.Id).Should().Equal(rec3.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", Outcome = AuditOutcome.Failure }))
            .Records.Select(r => r.Id).Should().Equal(rec2.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", From = t2 }))
            .Records.Select(r => r.Id).Should().Equal(rec2.Id, rec3.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", To = t2 }))
            .Records.Select(r => r.Id).Should().Equal(rec1.Id, rec2.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", From = t2, To = t2 }))
            .Records.Select(r => r.Id).Should().Equal(rec2.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", CorrelationId = "corr-1" }))
            .Records.Select(r => r.Id).Should().Equal(rec1.Id);

        (await store.QueryAsync(new AuditQuery { TenantId = "t-filter", CorrelationId = null, ImpersonatorId = null }))
            .Records.Select(r => r.Id).Should().Equal(rec1.Id, rec2.Id, rec3.Id);

        var withCount = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-filter",
            PageSize = 1,
            IncludeTotalCount = true
        });
        withCount.TotalCount.Should().Be(3L);
        withCount.Records.Should().HaveCount(1);

        var withoutCount = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-filter",
            PageSize = 1,
            IncludeTotalCount = false
        });
        withoutCount.TotalCount.Should().BeNull();
    }

    /// <summary>
    /// Verifies Ascending/Descending sorting with equal and distinct timestamps, and cursor pagination across both directions.
    /// </summary>
    [Fact]
    public async Task InMemoryAuditStore_SortingAndCursorTieBreaking_BehaveDeterministically()
    {
        var store = new InMemoryAuditStore();
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddSeconds(1);
        var t2 = t0.AddSeconds(2);

        var idLow = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var idMid = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var idHigh = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var idHighest = Guid.Parse("00000000-0000-0000-0000-000000000009");

        var rOld = AuditRecordBuilder.Create().WithTenant("t-sort").WithId(idHighest).WithOccurredAt(t0).Build();
        var rSameHigh = AuditRecordBuilder.Create().WithTenant("t-sort").WithId(idHigh).WithOccurredAt(t1).Build();
        var rSameLow = AuditRecordBuilder.Create().WithTenant("t-sort").WithId(idLow).WithOccurredAt(t1).Build();
        var rSameMid = AuditRecordBuilder.Create().WithTenant("t-sort").WithId(idMid).WithOccurredAt(t1).Build();
        var rNewest = AuditRecordBuilder.Create().WithTenant("t-sort").WithId(idLow).WithOccurredAt(t2).Build();

        await store.AppendBatchAsync(new[] { rSameHigh, rOld, rNewest, rSameLow, rSameMid });

        // Ascending full ordering checks ThenBy(Id) tie-break on t1
        var ascAll = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-sort",
            SortDirection = AuditSortDirection.Ascending,
            PageSize = 10
        });
        ascAll.Records.Select(r => (r.OccurredAt, r.Id)).Should().Equal(
            (t0, idHighest),
            (t1, idLow),
            (t1, idMid),
            (t1, idHigh),
            (t2, idLow));

        // Ascending cursor pagination across t0 -> t1(idLow) -> t1(idMid) -> t1(idHigh) -> t2
        var a1 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Ascending, PageSize = 1 });
        a1.Records.Single().Id.Should().Be(idHighest);
        var a2 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Ascending, PageSize = 1, ContinuationToken = a1.NextPageToken });
        a2.Records.Single().Id.Should().Be(idLow);
        var a3 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Ascending, PageSize = 1, ContinuationToken = a2.NextPageToken });
        a3.Records.Single().Id.Should().Be(idMid);
        var a4 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Ascending, PageSize = 1, ContinuationToken = a3.NextPageToken });
        a4.Records.Single().Id.Should().Be(idHigh);
        var a5 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Ascending, PageSize = 1, ContinuationToken = a4.NextPageToken });
        a5.Records.Single().OccurredAt.Should().Be(t2);
        a5.HasMore.Should().BeFalse();

        // Descending pagination across distinct timestamps t2 -> t1 -> t0
        var d1 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Descending, PageSize = 1 });
        d1.Records.Single().OccurredAt.Should().Be(t2);
        var d2 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Descending, PageSize = 1, ContinuationToken = d1.NextPageToken });
        d2.Records.Single().Should().Match<AuditRecord>(r => r.OccurredAt == t1 && r.Id == idHigh);
        var d3 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Descending, PageSize = 1, ContinuationToken = d2.NextPageToken });
        d3.Records.Single().Should().Match<AuditRecord>(r => r.OccurredAt == t1 && r.Id == idMid);
        var d4 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Descending, PageSize = 1, ContinuationToken = d3.NextPageToken });
        d4.Records.Single().Should().Match<AuditRecord>(r => r.OccurredAt == t1 && r.Id == idLow);
        var d5 = await store.QueryAsync(new AuditQuery { TenantId = "t-sort", SortDirection = AuditSortDirection.Descending, PageSize = 1, ContinuationToken = d4.NextPageToken });
        d5.Records.Single().OccurredAt.Should().Be(t0);
        d5.HasMore.Should().BeFalse();
    }
}

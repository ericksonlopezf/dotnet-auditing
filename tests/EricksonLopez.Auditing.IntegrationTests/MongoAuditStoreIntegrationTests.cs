// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.MongoDb;
using EricksonLopez.Auditing.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using Testcontainers.MongoDb;
using Xunit;

namespace EricksonLopez.Auditing.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class MongoAuditStoreIntegrationTests : IAsyncLifetime, IDisposable
{
    private static readonly string[] ExpectedIndexNames =
    [
        "ix_audit_tenant_occurred_id",
        "ix_audit_chain_nonnull_unique"
    ];

    private readonly MongoDbContainer _container = new MongoDbBuilder("mongo:7.0")
        .Build();

    private IMongoDatabase _database = null!;
    private MongoAuditStore _store = null!;
    private IMongoCollection<MongoAuditRecordDocument> _collection = null!;
    private MongoAuditIntegrityVerifier _verifier = null!;
    private HmacAuditIntegrityService _hmac = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        var client = new MongoClient(_container.GetConnectionString());
        _database = client.GetDatabase("test_db");

        var options = new MongoAuditStoreOptions { CollectionName = "audit_records" };
        _collection = _database.GetCollection<MongoAuditRecordDocument>(options.CollectionName);
        _store = new MongoAuditStore(_database, options);
        _hmac = new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        _verifier = new MongoAuditIntegrityVerifier(_database, options, _hmac);
    }

    public void Dispose()
    {
        _store?.Dispose();
    }

    public async Task DisposeAsync()
    {
        _store?.Dispose();
        await _container.DisposeAsync();
    }

    [Fact(Timeout = 30000)]
    public async Task AppendAndQuery_WithFilters_ReturnsMatches()
    {
        var tenant = "tenant-mongo";
        var record1 = AuditRecordBuilder.BuildDefault(tenantId: tenant, actorId: "usr-1", resourceType: "Order", resourceId: "ord-1");
        var record2 = AuditRecordBuilder.BuildDefault(tenantId: tenant, actorId: "usr-1", resourceType: "Order", resourceId: "ord-2");
        var record3 = AuditRecordBuilder.BuildDefault(tenantId: tenant, actorId: "usr-2", resourceType: "Invoice", resourceId: "inv-1");

        await _store.AppendBatchAsync(new[] { record1, record2, record3 });

        var query = new AuditQuery
        {
            TenantId = tenant,
            ActorId = "usr-1",
            ResourceType = "Order"
        };

        var result = await _store.QueryAsync(query);

        result.Records.Should().HaveCount(2);
        result.Records.Select(r => r.Id).Should().Contain(new[] { record1.Id, record2.Id });
        result.HasMore.Should().BeFalse();
    }

    [Fact(Timeout = 30000)]
    public async Task QueryAsync_KeysetPagination_PagesCorrectly()
    {
        var tenant = "tenant-mongo-page";
        var records = new List<AuditRecord>();
        for (int i = 0; i < 5; i++)
        {
            records.Add(AuditRecordBuilder.BuildDefault(tenantId: tenant));
            await Task.Delay(1);
        }

        records = records.OrderBy(r => r.OccurredAt).ThenBy(r => r.Id).ToList();
        await _store.AppendBatchAsync(records);

        var query = new AuditQuery { TenantId = tenant, PageSize = 2 };
        var page1 = await _store.QueryAsync(query);

        page1.Records.Should().HaveCount(2);
        page1.HasMore.Should().BeTrue();
        page1.NextPageToken.Should().NotBeNull();
        AuditCursorToken.TryParse(page1.NextPageToken, out _, out var parsedId).Should().BeTrue();
        parsedId.Should().Be(records[1].Id);

        var query2 = new AuditQuery { TenantId = tenant, PageSize = 2, ContinuationToken = page1.NextPageToken };
        var page2 = await _store.QueryAsync(query2);

        page2.Records.Should().HaveCount(2);
        page2.HasMore.Should().BeTrue();
        page2.NextPageToken.Should().NotBeNull();
        AuditCursorToken.TryParse(page2.NextPageToken, out _, out parsedId).Should().BeTrue();
        parsedId.Should().Be(records[3].Id);

        var query3 = new AuditQuery { TenantId = tenant, PageSize = 2, ContinuationToken = page2.NextPageToken };
        var page3 = await _store.QueryAsync(query3);

        page3.Records.Should().HaveCount(1);
        page3.HasMore.Should().BeFalse();
        page3.NextPageToken.Should().BeNull();
    }

    [Fact(Timeout = 30000)]
    public async Task SubMsTicks_ExtendedSecurityColumns_Indexes_And_IntegrityVerification_Work()
    {
        var keyProvider = new RotationTestIntegrityProvider();
        var rotatedHmac = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var rotatedVerifier = new MongoAuditIntegrityVerifier(_collection, rotatedHmac);

        var tenant = "tenant-mongo-subms";
        var t0 = new DateTimeOffset(2026, 9, 5, 11, 22, 33, 444, TimeSpan.Zero).AddTicks(1111);
        var r1Built = AuditRecordBuilder.Create()
            .WithOccurredAt(t0)
            .WithTenant(tenant)
            .WithActor(AuditActorType.User, "u1", "User 1")
            .WithAction("Create")
            .WithResource("Doc", "d1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-mongo-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Ops", "CHG-4", "sess-8", AuditActorType.User, "Admin"))
            .WithMetadata("tier", "gold")
            .Build();
        var r1Unsigned = r1Built with { OccurredAt = t0, KeyId = "v1" };
        var h1 = rotatedHmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        // Same millisecond as r1, only 50 ticks later!
        var r2Unsigned = AuditRecordBuilder.BuildDefault(tenant) with { OccurredAt = t0.AddTicks(50), KeyId = "v2" };
        var h2 = rotatedHmac.ComputeHash(r2Unsigned, h1);
        var r2 = r2Unsigned with { IntegrityHash = h2, PreviousHash = h1 };

        await _store.AppendBatchAsync(new[] { r1, r2 });

        // Verify auto-created indexes exist
        using var idxCursor = await _collection.Indexes.ListAsync();
        var idxNames = (await idxCursor.ToListAsync()).Select(d => d["name"].AsString).ToList();
        idxNames.Should().Contain(ExpectedIndexNames);

        // Sub-ms StreamAsync across PageSize=1
        var streamed = new List<AuditRecord>();
        await foreach (var item in ((IAuditRecordReader)_store).StreamAsync(new AuditQuery { TenantId = tenant, PageSize = 1 }))
        {
            streamed.Add(item);
        }
        streamed.Should().HaveCount(2);
        streamed[0].Id.Should().Be(r1.Id);
        streamed[0].OccurredAt.Should().Be(t0);
        streamed[0].KeyId.Should().Be("v1");
        streamed[0].Context.OrganizationId.Should().Be("org-mongo-1");
        streamed[1].Id.Should().Be(r2.Id);

        // Full & partial verification with KeyId rotation
        var full = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddSeconds(-1), t0.AddSeconds(1));
        full.IsValid.Should().BeTrue();
        full.VerifiedCount.Should().Be(2);

        var partial = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddTicks(25), t0.AddSeconds(1));
        partial.IsValid.Should().BeTrue();
        partial.VerifiedCount.Should().Be(1);

        // TV-13: duplicate (tenantId, previousHash) rejected by unique partial index
        var fork = AuditRecordBuilder.BuildDefault(tenant) with { OccurredAt = t0.AddSeconds(1), PreviousHash = h1, IntegrityHash = "fork-hash" };
        Func<Task> forkAct = async () => await _store.AppendAsync(fork);
        await forkAct.Should().ThrowAsync<MongoWriteException>();

        // TV-01: direct document tamper detected by verifier
        await _collection.UpdateOneAsync(
            Builders<MongoAuditRecordDocument>.Filter.Eq(x => x.Id, r1.Id),
            Builders<MongoAuditRecordDocument>.Update.Set(x => x.ActionCode, "TAMPERED"));
        var tampered = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddSeconds(-1), t0.AddSeconds(1));
        tampered.IsValid.Should().BeFalse();
        tampered.FirstFailedRecordId.Should().Be(r1.Id);
    }

    private sealed class RotationTestIntegrityProvider : IAuditIntegrityProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => new byte[] { 20, 21, 22, 23 };

        public string? GetCurrentKeyId(TenantId tenantId) => "v2";

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId) =>
            keyId == "v1" ? new byte[] { 10, 11, 12, 13 } : new byte[] { 20, 21, 22, 23 };
    }
}

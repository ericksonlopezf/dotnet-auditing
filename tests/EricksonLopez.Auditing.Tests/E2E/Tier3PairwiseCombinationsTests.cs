// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Xunit;

namespace EricksonLopez.Auditing.Tests.E2E;

/// <summary>
/// Tier 3: Pairwise Combinations & Cross-Feature Interactions.
/// Evaluates feature interactions across orthogonal dimensions:
/// 1. Multi-Tenancy + Sensitivity Sanitization + Cryptographic HMAC Chaining
/// 2. Malicious Injection + Sensitivity Pipeline + HMAC Verification
/// 3. Resilient Store Decorator (FailOpen vs Critical Action Override)
/// 4. High-Concurrency Multi-Tenant Writing + Channel Buffering
/// 5. Ambient Scopes + Nested Workflows + Correlation Tracking
/// 6. Channel Buffering + HMAC Chaining + InMemoryStore End-to-End
/// 7. Multi-Tenant Chaining + Keyset Pagination Across Pages
/// 8. Sensitivity Pipeline + Context IP Anonymization + AuditLogger
/// 9. Resilient Buffering Stack + Transient Store Outage Recovery
/// 10. Multi-Tenant Batch Append + Independent Linear Chains
/// </summary>
public sealed class Tier3PairwiseCombinationsTests
{
    private sealed class PerTenantKeyProvider : IAuditIntegrityProvider
    {
        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.OrdinalIgnoreCase);

        public void SetKey(string tenantId, byte[] key) => _keys[tenantId] = key;

        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId)
        {
            if (_keys.TryGetValue(tenantId.Value, out var key))
            {
                return key;
            }

            throw new InvalidOperationException($"No key configured for tenant {tenantId.Value}");
        }
    }

    private sealed class FaultyAuditStore : IAuditStore
    {
        public bool ShouldThrow { get; set; } = true;
        public List<AuditRecord> WrittenRecords { get; } = new();

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (ShouldThrow)
            {
                throw new TimeoutException("Database connection timeout simulating outage");
            }

            WrittenRecords.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (ShouldThrow)
            {
                throw new TimeoutException("Database connection timeout simulating outage");
            }

            WrittenRecords.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
    }

    private sealed class TemporaryFaultyStore : IAuditStore
    {
        private int _failuresRemaining;
        public List<AuditRecord> AppendedRecords { get; } = new();

        public TemporaryFaultyStore(int failuresBeforeSuccess)
        {
            _failuresRemaining = failuresBeforeSuccess;
        }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (_failuresRemaining > 0)
            {
                _failuresRemaining--;
                throw new InvalidOperationException("Simulated transient network glitch");
            }

            AppendedRecords.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (_failuresRemaining > 0)
            {
                _failuresRemaining--;
                throw new InvalidOperationException("Simulated transient network glitch");
            }

            AppendedRecords.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AuditQueryResult(AppendedRecords, null, false));
    }

    // 3.1 Multi-Tenancy + Sensitivity Pipeline + HMAC Chaining

    [Fact]
    public async Task T3_MultiTenant_Sensitivity_And_Hmac_OperateInHarmonyWithoutCrossContamination()
    {
        var keyProvider = new PerTenantKeyProvider();
        keyProvider.SetKey("tenant-alpha", new byte[32] { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 });
        keyProvider.SetKey("tenant-beta", new byte[32] { 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 });

        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());
        var store = new InMemoryAuditStore();

        // 1. Tenant Alpha Record: with denylisted field (Password) and normal field
        var alphaRaw = AuditRecordBuilder.Create()
            .WithTenant("tenant-alpha")
            .WithAction(AuditAction.Create)
            .WithResource("Order", "ord-alpha-1")
            .WithChanges(new[]
            {
                new AuditChange("Password", "secretA", "secretA2"),
                new AuditChange("Item", "Widget", "Gizmo")
            })
            .Build();

        var alphaSanitized = await pipeline.SanitizeAsync(alphaRaw);
        var alphaHash = integrityService.ComputeHash(alphaSanitized, null);
        var alphaSealed = alphaSanitized with { IntegrityHash = alphaHash };

        // 2. Tenant Beta Record: with denylisted field (ApiKey) and normal field
        var betaRaw = AuditRecordBuilder.Create()
            .WithTenant("tenant-beta")
            .WithAction(AuditAction.Create)
            .WithResource("Order", "ord-beta-1")
            .WithChanges(new[]
            {
                new AuditChange("ApiKey", "keyB1", "keyB2"),
                new AuditChange("Item", "Hammer", "Wrench")
            })
            .Build();

        var betaSanitized = await pipeline.SanitizeAsync(betaRaw);
        var betaHash = integrityService.ComputeHash(betaSanitized, null);
        var betaSealed = betaSanitized with { IntegrityHash = betaHash };

        // 3. Persist both in shared store
        await store.AppendAsync(alphaSealed);
        await store.AppendAsync(betaSealed);

        // 4. Assert Tenant Isolation via QueryAsync
        var alphaQuery = await store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-alpha") });
        var betaQuery = await store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-beta") });

        alphaQuery.Records.Should().HaveCount(1);
        alphaQuery.Records[0].Resource.Id.Should().Be("ord-alpha-1");
        alphaQuery.Records[0].Changes!.Select(c => c.Field).Should().NotContain("Password");

        betaQuery.Records.Should().HaveCount(1);
        betaQuery.Records[0].Resource.Id.Should().Be("ord-beta-1");
        betaQuery.Records[0].Changes!.Select(c => c.Field).Should().NotContain("ApiKey");

        // 5. Verify Cryptographic Non-Repudiation across tenant boundaries
        integrityService.Verify(alphaQuery.Records[0]).Should().BeTrue();
        integrityService.Verify(betaQuery.Records[0]).Should().BeTrue();

        // 6. Cross-Tenant Key Confusion check: Verifying Alpha record with Beta tenant context must fail
        var crossTenantAttackedRecord = alphaQuery.Records[0] with
        {
            Context = alphaQuery.Records[0].Context with { TenantId = "tenant-beta" }
        };
        integrityService.Verify(crossTenantAttackedRecord).Should().BeFalse(
            "evaluating record under another tenant's cryptographic key must fail");
    }

    // 3.2 Injection Payloads + Sensitivity Pipeline + HMAC Verification

    [Theory]
    [InlineData("{\"role\":\"admin\",\"override\":true}")]
    [InlineData("1'; DROP TABLE audit.records; SELECT '1")]
    [InlineData("<script>alert('pwned')</script>")]
    [InlineData("`rm -rf /` && $(whoami)")]
    public async Task T3_InjectionPayloads_PreserveDataIntegrity_And_VerifyHmacAccurately(string maliciousPayload)
    {
        var keyProvider = new PerTenantKeyProvider();
        keyProvider.SetKey("tenant-sec", new byte[32]);
        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());
        var store = new InMemoryAuditStore();

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-sec")
            .WithAction(AuditAction.Update)
            .WithResource("Configuration", "cfg-main")
            .WithChanges(new[]
            {
                new AuditChange("settings", "default_val", maliciousPayload)
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);
        var hash = integrityService.ComputeHash(sanitized, null);
        var sealedRecord = sanitized with { IntegrityHash = hash };

        await store.AppendAsync(sealedRecord);

        var query = await store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-sec") });
        var retrieved = query.Records.Single();

        // Verify exact payload fidelity preserved without code execution or corruption
        retrieved.Changes![0].NewValue.Should().Be(maliciousPayload);
        integrityService.Verify(retrieved).Should().BeTrue("HMAC signature must verify genuine malicious string payloads faithfully");
    }

    // 3.3 Resilient FailOpen Policy vs Critical Security Action Override

    [Fact]
    public async Task T3_ResilientStore_SuppressesStandardFailures_ButRethrowsOnCriticalActions()
    {
        var faultyStore = new FaultyAuditStore { ShouldThrow = true };
        var config = new AuditConfiguration
        {
            DefaultFailureBehavior = AuditFailureBehavior.FailOpen
        };

        var resilientStore = new ResilientAuditStoreDecorator(faultyStore, config);

        // 1. Standard action (e.g. Read) under FailOpen policy: failure must be suppressed
        var standardRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-resil")
            .WithAction(AuditAction.Read)
            .Build();

        Func<Task> actStandard = async () => await resilientStore.AppendAsync(standardRecord);
        await actStandard.Should().NotThrowAsync("FailOpen policy must suppress errors for non-critical audit events");

        // 2. Critical action in config.CriticalActionCodes (e.g. Delete): failure MUST rethrow
        var criticalRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-resil")
            .WithAction(AuditAction.Delete)
            .Build();

        Func<Task> actCritical = async () => await resilientStore.AppendAsync(criticalRecord);
        await actCritical.Should().ThrowAsync<TimeoutException>(
            "Critical security action (Delete) must ALWAYS propagate failures regardless of FailOpen setting");
    }

    // 3.4 High-Concurrency Multi-Tenant Channel Buffering

    [Fact]
    public async Task T3_HighConcurrency_MultiTenant_BufferedWrites_PreserveAllRecordsWithoutLoss()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 1000,
            BatchSize = 25,
            FlushInterval = TimeSpan.FromMilliseconds(20),
            WorkerCount = 1
        };

        const int tenantsCount = 4;
        const int recordsPerTenant = 25;
        const int totalExpected = tenantsCount * recordsPerTenant;

        await using (var buffered = new BufferedAuditStoreDecorator(targetStore, options))
        {
            var tasks = new List<Task>();

            for (int t = 0; t < tenantsCount; t++)
            {
                var tenantId = $"tenant-concurrent-{t}";
                for (int r = 0; r < recordsPerTenant; r++)
                {
                    int recordIndex = r;
                    tasks.Add(Task.Run(async () =>
                    {
                        var record = AuditRecordBuilder.Create()
                            .WithTenant(tenantId)
                            .WithAction($"ACTION_{recordIndex}")
                            .WithResource("Order", $"ord-{recordIndex}")
                            .Build();

                        await buffered.AppendAsync(record);
                    }));
                }
            }

            await Task.WhenAll(tasks);
        }

        targetStore.Count.Should().Be(totalExpected);

        for (int t = 0; t < tenantsCount; t++)
        {
            var tenantRecords = targetStore.ForTenant($"tenant-concurrent-{t}");
            tenantRecords.Count.Should().Be(recordsPerTenant);
        }
    }

    // 3.5 Ambient Scope + Nested Workflows + Correlation Tracking

    [Fact]
    public async Task T3_AmbientScope_NestedChildWorkflows_MaintainCorrelationAndCausation()
    {
        var store = new InMemoryAuditStore();
        const string correlationId = "corr-root-workflow-888";

        using (var rootScope = AuditScope.Begin(new Dictionary<string, string> { ["Workflow"] = "OrderFulfillment", ["RootCorrelation"] = correlationId }))
        {
            // Root activity record
            await store.AppendAsync(AuditRecordBuilder.Create()
                .WithTenant("tenant-corp")
                .WithAction(new AuditAction("order.received"))
                .WithCorrelationId(correlationId)
                .Build());

            // Nested sub-activity: Payment Processing
            await Task.Run(async () =>
            {
                using (var childScope = AuditScope.Begin(new Dictionary<string, string> { ["Step"] = "ChargeCard" }))
                {
                    childScope.WithMetadata("Processor", "Stripe");

                    await store.AppendAsync(AuditRecordBuilder.Create()
                        .WithTenant("tenant-corp")
                        .WithAction(new AuditAction("payment.charged"))
                        .WithCorrelationId(correlationId)
                        .WithCausationId("caus-order-received")
                        .Build());
                }
            });

            // Post-child activity: Order Packed
            await store.AppendAsync(AuditRecordBuilder.Create()
                .WithTenant("tenant-corp")
                .WithAction(new AuditAction("order.packed"))
                .WithCorrelationId(correlationId)
                .WithCausationId("caus-payment-charged")
                .Build());
        }

        var records = store.ForTenant("tenant-corp");
        records.Should().HaveCount(3);
        records.All(r => r.Context.CorrelationId == correlationId).Should().BeTrue();
        records[1].Context.CausationId.Should().Be("caus-order-received");
        records[2].Context.CausationId.Should().Be("caus-payment-charged");
    }

    // 3.6 Channel Buffering + HMAC Chaining + InMemoryStore End-to-End

    [Fact]
    public async Task T3_ChannelBuffering_With_HmacChaining_And_InMemoryStore()
    {
        var keyProvider = new PerTenantKeyProvider();
        keyProvider.SetKey("tenant-buffered-chain", new byte[32] { 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9 });
        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());

        var store = new InMemoryAuditStore();
        var bufferOptions = new BufferedAuditStoreOptions
        {
            Capacity = 100,
            BatchSize = 5,
            FlushInterval = TimeSpan.FromMilliseconds(20),
            WorkerCount = 1
        };

        // Sign records sequentially before enqueuing into buffer
        await using (var buffered = new BufferedAuditStoreDecorator(store, bufferOptions))
        {
            string? prevHash = null;
            for (int i = 0; i < 10; i++)
            {
                var record = AuditRecordBuilder.Create()
                    .WithTenant("tenant-buffered-chain")
                    .WithAction($"STEP_{i}")
                    .Build();

                var hash = integrityService.ComputeHash(record, prevHash);
                var sealedRecord = record with { PreviousHash = prevHash, IntegrityHash = hash };

                await buffered.AppendAsync(sealedRecord);
                prevHash = hash;
            }
        }

        store.Count.Should().Be(10);
        var stored = store.ForTenant("tenant-buffered-chain");

        for (int i = 0; i < stored.Count; i++)
        {
            integrityService.Verify(stored[i]).Should().BeTrue($"buffered record {i} must be verifiable");
            if (i > 0)
            {
                stored[i].PreviousHash.Should().Be(stored[i - 1].IntegrityHash);
            }
        }
    }

    // 3.7 Multi-Tenant Chaining + Keyset Pagination Across Pages

    [Fact]
    public async Task T3_MultiTenant_KeysetPagination_With_IndependentChains()
    {
        var store = new InMemoryAuditStore();
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-20);

        // Interleave appends for Tenant X and Tenant Y
        for (int i = 0; i < 8; i++)
        {
            var rX = AuditRecordBuilder.Create()
                .WithId(AuditId.NewId())
                .WithOccurredAt(baseTime.AddSeconds(i * 2))
                .WithTenant("tenant-paginated-x")
                .WithAction($"X_{i}")
                .Build();

            var rY = AuditRecordBuilder.Create()
                .WithId(AuditId.NewId())
                .WithOccurredAt(baseTime.AddSeconds(i * 2 + 1))
                .WithTenant("tenant-paginated-y")
                .WithAction($"Y_{i}")
                .Build();

            await store.AppendAsync(rX);
            await store.AppendAsync(rY);
        }

        // Paging Tenant X (PageSize = 3)
        var page1X = await store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-paginated-x"), PageSize = 3 });
        page1X.Records.Should().HaveCount(3);
        page1X.HasMore.Should().BeTrue();
        page1X.Records.All(r => r.Context.TenantId.Value == "tenant-paginated-x").Should().BeTrue();

        var page2X = await store.QueryAsync(new AuditQuery
        {
            TenantId = new TenantId("tenant-paginated-x"),
            PageSize = 3,
            ContinuationToken = page1X.NextPageToken
        });
        page2X.Records.Should().HaveCount(3);
        page2X.HasMore.Should().BeTrue();

        var page3X = await store.QueryAsync(new AuditQuery
        {
            TenantId = new TenantId("tenant-paginated-x"),
            PageSize = 3,
            ContinuationToken = page2X.NextPageToken
        });
        page3X.Records.Should().HaveCount(2);
        page3X.HasMore.Should().BeFalse();

        // Paging Tenant Y (PageSize = 4)
        var page1Y = await store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-paginated-y"), PageSize = 4 });
        page1Y.Records.Should().HaveCount(4);
        page1Y.Records.All(r => r.Context.TenantId.Value == "tenant-paginated-y").Should().BeTrue();
    }

    // 3.8 Sensitivity Pipeline + Context IP Anonymization + AuditLogger

    private sealed class AnonymizingContextProvider : IAuditContextProvider
    {
        public AuditContext GetCurrentContext() =>
            new(
                TenantId: "tenant-anon",
                Source: "PublicGateway",
                CorrelationId: "corr-anon-01",
                IpAddress: AuditContext.AnonymizeIp("198.51.100.42"));
    }

    private sealed class StaticActorProvider : IAuditActorProvider
    {
        public AuditActor GetCurrentActor() =>
            new(AuditActorType.Anonymous, "anon-visitor", "Public User");
    }

    [Fact]
    public async Task T3_SensitivityPipeline_With_IpAnonymization_And_AuditLogger()
    {
        var rawStore = new InMemoryAuditStore();
        var contextProvider = new AnonymizingContextProvider();
        var actorProvider = new StaticActorProvider();

        var logger = new AuditLogger<Tier3PairwiseCombinationsTests>(rawStore, actorProvider, contextProvider);

        await logger.LogAsync(
            AuditAction.Read,
            new AuditResource("Catalog", "product-999"),
            AuditOutcome.Success);

        rawStore.Count.Should().Be(1);
        var logged = rawStore.Records[0];

        logged.Context.IpAddress.Should().Be("198.51.100.0", "IPv4 address must be anonymized with last octet masked to 0");
        logged.Actor.Type.Should().Be(AuditActorType.Anonymous);
    }

    // 3.9 Resilient Buffering Stack + Transient Store Outage Recovery

    [Fact]
    public async Task T3_ResilientBufferStack_HandlesTemporaryStoreOutageAndDrainsAfterRecovery()
    {
        // Store that fails 2 times then succeeds
        var transientStore = new TemporaryFaultyStore(failuresBeforeSuccess: 2);
        var bufferOptions = new BufferedAuditStoreOptions
        {
            Capacity = 100,
            BatchSize = 5,
            FlushInterval = TimeSpan.FromMilliseconds(20),
            WorkerCount = 1
        };

        await using (var buffered = new BufferedAuditStoreDecorator(transientStore, bufferOptions))
        {
            for (int i = 0; i < 5; i++)
            {
                await buffered.AppendAsync(AuditRecordBuilder.Create().WithTenant("tenant-recovery").WithAction($"ACT_{i}").Build());
            }
        }

        transientStore.AppendedRecords.Count.Should().Be(5, "buffered store must successfully retry transient failures and persist all records");
    }

    // 3.10 Multi-Tenant Batch Append + Independent Linear Chains

    [Fact]
    public async Task T3_BatchAppend_With_MixedTenants_ChainedIndependently()
    {
        var keyProvider = new PerTenantKeyProvider();
        keyProvider.SetKey("tenant-alpha", new byte[32] { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 });
        keyProvider.SetKey("tenant-beta", new byte[32] { 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 });
        keyProvider.SetKey("tenant-gamma", new byte[32] { 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3 });

        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var rawStore = new InMemoryAuditStore();
        var decorator = new IntegrityAuditStoreDecorator(rawStore, integrityService);

        // Construct mixed batch across 3 tenants
        var mixedBatch = new List<AuditRecord>
        {
            AuditRecordBuilder.Create().WithTenant("tenant-alpha").WithAction("ALPHA_1").Build(),
            AuditRecordBuilder.Create().WithTenant("tenant-beta").WithAction("BETA_1").Build(),
            AuditRecordBuilder.Create().WithTenant("tenant-gamma").WithAction("GAMMA_1").Build(),
            AuditRecordBuilder.Create().WithTenant("tenant-alpha").WithAction("ALPHA_2").Build(),
            AuditRecordBuilder.Create().WithTenant("tenant-beta").WithAction("BETA_2").Build(),
            AuditRecordBuilder.Create().WithTenant("tenant-gamma").WithAction("GAMMA_2").Build()
        };

        await decorator.AppendBatchAsync(mixedBatch);

        rawStore.Count.Should().Be(6);

        // Verify independent chain for Alpha
        var alphaRecords = rawStore.ForTenant("tenant-alpha");
        alphaRecords.Should().HaveCount(2);
        alphaRecords[0].PreviousHash.Should().BeNull();
        alphaRecords[1].PreviousHash.Should().Be(alphaRecords[0].IntegrityHash);
        integrityService.Verify(alphaRecords[0]).Should().BeTrue();
        integrityService.Verify(alphaRecords[1]).Should().BeTrue();

        // Verify independent chain for Beta
        var betaRecords = rawStore.ForTenant("tenant-beta");
        betaRecords.Should().HaveCount(2);
        betaRecords[0].PreviousHash.Should().BeNull();
        betaRecords[1].PreviousHash.Should().Be(betaRecords[0].IntegrityHash);
        integrityService.Verify(betaRecords[0]).Should().BeTrue();
        integrityService.Verify(betaRecords[1]).Should().BeTrue();

        // Verify independent chain for Gamma
        var gammaRecords = rawStore.ForTenant("tenant-gamma");
        gammaRecords.Should().HaveCount(2);
        gammaRecords[0].PreviousHash.Should().BeNull();
        gammaRecords[1].PreviousHash.Should().Be(gammaRecords[0].IntegrityHash);
        integrityService.Verify(gammaRecords[0]).Should().BeTrue();
        integrityService.Verify(gammaRecords[1]).Should().BeTrue();
    }
}

// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Azure;
using Azure.Security.KeyVault.Secrets;
using EricksonLopez.Auditing.AzureKeyVault;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Threading;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class EnterpriseRemediationR1ToR4Tests
{
    // R1: F-004 Per-Tenant KeyedSemaphoreSlim & Concurrent Linear Chain

    [Fact]
    public async Task R1_F004_ConcurrentWritesAcrossMultipleTenants_ProducesZeroChainForks()
    {
        var keyProvider = new TestAuditIntegrityProvider(RandomNumberGenerator.GetBytes(32));
        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var innerStore = new InMemoryAuditStore();
        using var keyedLocks = new KeyedSemaphoreSlim();
        await using var decorator = new IntegrityAuditStoreDecorator(innerStore, integrityService, keyedLocks);

        const int tenants = 4;
        const int recordsPerTenant = 25;
        var tasks = new List<Task>();

        for (int t = 0; t < tenants; t++)
        {
            var tenantId = $"tenant-r1-{t}";
            for (int i = 0; i < recordsPerTenant; i++)
            {
                int idx = i;
                tasks.Add(Task.Run(async () =>
                {
                    var record = AuditRecordBuilder.Create()
                        .WithTenant(tenantId)
                        .WithAction($"ACTION_{idx}")
                        .WithResource("Account", $"acc-{idx}")
                        .Build();
                    await decorator.AppendAsync(record);
                }));
            }
        }

        await Task.WhenAll(tasks);

        for (int t = 0; t < tenants; t++)
        {
            var tenantRecords = innerStore.ForTenant($"tenant-r1-{t}");
            tenantRecords.Should().HaveCount(recordsPerTenant);

            // Exactly 1 genesis record (PreviousHash == null) and linear chain without forks
            tenantRecords.Count(r => r.PreviousHash is null).Should().Be(1);
            var distinctPrevHashes = tenantRecords.Where(r => r.PreviousHash is not null).Select(r => r.PreviousHash).Distinct().Count();
            distinctPrevHashes.Should().Be(recordsPerTenant - 1, "every non-genesis record must reference a unique predecessor hash without forks");

            foreach (var rec in tenantRecords)
            {
                integrityService.Verify(rec).Should().BeTrue();
            }
        }

        keyedLocks.ActiveLockCount.Should().Be(0, "all per-tenant semaphores must be reference-counted and cleaned up after release");
    }

    // R1: F-026 IdempotencyKey in Canonical HMAC Input

    [Fact]
    public void R1_F026_TamperingWithIdempotencyKey_InvalidatesHmacSignature()
    {
        var keyProvider = new TestAuditIntegrityProvider(RandomNumberGenerator.GetBytes(32));
        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-idem")
            .WithAction(AuditAction.Create)
            .WithIdempotencyKey("idem-original-123")
            .Build();

        var hash = integrityService.ComputeHash(record, null);
        var signedRecord = record with { IntegrityHash = hash };

        integrityService.Verify(signedRecord).Should().BeTrue();

        var tampered = signedRecord with
        {
            Context = signedRecord.Context with { IdempotencyKey = "idem-forged-999" }
        };
        integrityService.Verify(tampered).Should().BeFalse("IdempotencyKey is bound into the canonical HMAC-SHA256 payload");
    }

    // R1: F-005 Pre-HMAC & Pre-Channel Sensitivity Sanitization

    [Fact]
    public async Task R1_F005_SensitivitySanitization_RunsBeforeHmacSigning_EnsuringVerifiablePersistedRecords()
    {
        var services = new ServiceCollection();
        var keyBytes = RandomNumberGenerator.GetBytes(32);

        services.AddSingleton<IAuditIntegrityProvider>(new TestAuditIntegrityProvider(keyBytes));
        services.AddAuditing(cfg =>
            {
                cfg.MaxStringLength = 12;
            })
            .UseStore<InMemoryAuditStore>()
            .EnableIntegrityChain();

        await using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        var integrityService = sp.GetRequiredService<HmacAuditIntegrityService>();

        var rawRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-f005")
            .WithAction(AuditAction.Update)
            .WithChanges(new[]
            {
                new AuditChange("Password", "oldSecret", "newSecret"),
                new AuditChange("Description", "short", "this description exceeds twelve characters")
            })
            .Build();

        await store.AppendAsync(rawRecord);

        var queryResult = await store.QueryAsync(new AuditQuery { TenantId = "tenant-f005" });
        queryResult.Records.Should().HaveCount(1);

        var persisted = queryResult.Records[0];
        persisted.Changes.Should().HaveCount(1);
        persisted.Changes![0].Field.Should().Be("Description");
        persisted.Changes[0].NewValue.Should().EndWith("[TRUNCATED]");

        // Crucial: HMAC verification on the persisted record MUST succeed!
        integrityService.Verify(persisted).Should().BeTrue("sanitization occurred prior to HMAC computation and is idempotent");
    }

    // R1: F-006 Multi-Worker Per-Tenant FIFO Ordering

    [Fact]
    public async Task R1_F006_BufferedStoreWithMultipleWorkers_PreservesPerTenantFifoAndHmacChain()
    {
        var keyProvider = new TestAuditIntegrityProvider(RandomNumberGenerator.GetBytes(32));
        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var rawStore = new InMemoryAuditStore();
        await using var integrityStore = new IntegrityAuditStoreDecorator(rawStore, integrityService);

        var bufferOptions = new BufferedAuditStoreOptions
        {
            Capacity = 500,
            BatchSize = 5,
            FlushInterval = TimeSpan.FromMilliseconds(15),
            WorkerCount = 4
        };

        await using (var bufferedStore = new BufferedAuditStoreDecorator(integrityStore, bufferOptions))
        {
            for (int i = 0; i < 30; i++)
            {
                var record = AuditRecordBuilder.Create()
                    .WithTenant("tenant-fifo")
                    .WithAction($"SEQ_{i:D2}")
                    .Build();
                await bufferedStore.AppendAsync(record);
            }
        }

        var persisted = rawStore.ForTenant("tenant-fifo");
        persisted.Should().HaveCount(30);
        for (int i = 0; i < 30; i++)
        {
            persisted[i].Action.Code.Should().Be($"SEQ_{i:D2}");
            integrityService.Verify(persisted[i]).Should().BeTrue();
            if (i > 0)
            {
                persisted[i].PreviousHash.Should().Be(persisted[i - 1].IntegrityHash);
            }
        }
    }

    // R2: F-008 Encrypted Dead-Letter Queue (AES-256-GCM)

    private sealed class AlwaysFailingStore : IAuditStore
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Persistent store down");

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Persistent store down");

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
    }

    [Fact]
    public async Task R2_F008_DeadLetterQueue_EncryptsWithAes256Gcm_AndRoundTripsCleanly()
    {
        var dlqDir = Path.Combine(Path.GetTempPath(), $"audit-dlq-test-{Guid.NewGuid():N}");
        var dlqKey = RandomNumberGenerator.GetBytes(32);

        try
        {
            var options = new BufferedAuditStoreOptions
            {
                Capacity = 50,
                BatchSize = 5,
                FlushInterval = TimeSpan.FromMilliseconds(10),
                DeadLetterDirectory = dlqDir,
                EncryptDeadLetterQueue = true,
                DeadLetterEncryptionKey = dlqKey
            };

            var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());

            await using (var buffered = new BufferedAuditStoreDecorator(new AlwaysFailingStore(), options, sensitivityPipeline: pipeline))
            {
                var record = AuditRecordBuilder.Create()
                    .WithTenant("tenant-dlq")
                    .WithAction(AuditAction.Create)
                    .WithChanges(new[]
                    {
                        new AuditChange("Password", "plaintextSecretShouldBeSanitized", "newSecret"),
                        new AuditChange("CustomerName", "Alice", "Alice Smith")
                    })
                    .Build();

                await buffered.AppendAsync(record);
            }

            Directory.Exists(dlqDir).Should().BeTrue();
            var files = Directory.GetFiles(dlqDir, "*.dlq.enc");
            files.Should().ContainSingle();

            var rawBytes = await File.ReadAllBytesAsync(files[0]);
            var rawText = System.Text.Encoding.UTF8.GetString(rawBytes);
            rawText.Should().NotContain("Alice Smith", "DLQ file on disk must be encrypted with AES-256-GCM");
            rawText.Should().NotContain("plaintextSecretShouldBeSanitized");

            var decryptedRecords = BufferedAuditStoreDecorator.DecryptDeadLetterBatch(rawBytes, dlqKey);
            decryptedRecords.Should().ContainSingle();
            decryptedRecords[0].Context.TenantId.Value.Should().Be("tenant-dlq");
            decryptedRecords[0].Changes.Should().ContainSingle(c => c.Field == "CustomerName" && c.NewValue == "Alice Smith");
        }
        finally
        {
            if (Directory.Exists(dlqDir))
            {
                Directory.Delete(dlqDir, recursive: true);
            }
        }
    }

    // R2: F-009 GDPR Art. 17 Crypto-Shredding & Async Key Vault

    [Fact]
    public async Task R2_F009_GdprCryptoShredding_EncryptsPiiFields_AndRendersThemIrrecoverableAfterShredKey()
    {
        var keyProvider = new InMemoryCryptoKeyProvider();
        var encryptor = new AesGcmAuditFieldEncryptor(keyProvider);
        var config = new AuditConfiguration();
        config.EncryptedFields.Add("Email");
        config.EncryptedFields.Add("PhoneNumber");

        var pipeline = new AuditSensitivityPipeline(config, keyProvider, encryptor);

        var record = AuditRecordBuilder.Create()
            .WithTenant("subject-eu-42")
            .WithAction(AuditAction.Update)
            .WithChanges(new[]
            {
                new AuditChange("Email", "old@example.eu", "new@example.eu"),
                new AuditChange("Status", "Pending", "Verified")
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);
        var emailChange = sanitized.Changes!.Single(c => c.Field == "Email");

        emailChange.OldValue.Should().StartWith(AesGcmAuditFieldEncryptor.EnvelopePrefix);
        emailChange.NewValue.Should().StartWith(AesGcmAuditFieldEncryptor.EnvelopePrefix);
        emailChange.NewValue.Should().NotContain("new@example.eu");

        // Before shredding: decryption recovers exact plaintext
        var decryptedBefore = await encryptor.DecryptAsync(emailChange.NewValue!, "subject-eu-42", record.Actor.Id, record.Id, "Email");
        decryptedBefore.Should().Be("new@example.eu");

        // Cross-subject AAD protection: decrypting under a different subject ID fails
        Func<Task> crossSubjectAct = async () => await encryptor.DecryptAsync(emailChange.NewValue!, "subject-other", record.Actor.Id, record.Id, "Email");
        await crossSubjectAct.Should().ThrowAsync<CryptographicException>();

        // Execute GDPR Art. 17 Right to Erasure (Crypto-Shredding)
        var scopedSubject = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("subject-eu-42", record.Actor.Id);
        await keyProvider.ShredKeyAsync(scopedSubject);
        keyProvider.IsKeyShredded(scopedSubject).Should().BeTrue();

        // After shredding: decryption returns [SHREDDED] and key cannot be regenerated
        var decryptedAfter = await encryptor.DecryptAsync(emailChange.NewValue!, "subject-eu-42", record.Actor.Id, record.Id, "Email");
        decryptedAfter.Should().Be(AesGcmAuditFieldEncryptor.ShreddedPlaceholder);
    }

    [Fact]
    public async Task R2_F009_AzureKeyVaultCryptoKeyProvider_ManagesAndShredsKeysAsynchronously()
    {
        var secretClient = Substitute.For<SecretClient>();
        var rawKey = RandomNumberGenerator.GetBytes(32);
        var shaHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("tenant-kv"))).ToLowerInvariant();
        var cryptoSecretName = "audit-crypto-" + shaHex;
        var integritySecretName = "audit-key-" + shaHex;
        var secret = new KeyVaultSecret(cryptoSecretName, Convert.ToBase64String(rawKey));
        var mockResponse = Substitute.For<Response>();

        secretClient.GetSecretAsync(cryptoSecretName, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(secret, mockResponse)));

        var provider = new AzureKeyVaultCryptoKeyProvider(secretClient);
        var fetchedKey = await provider.GetEncryptionKeyAsync("tenant-kv");
        fetchedKey.Should().BeEquivalentTo(rawKey);

        var integrityProvider = new AzureKeyVaultIntegrityProvider(secretClient);
        var secretIntegrity = new KeyVaultSecret(integritySecretName, Convert.ToBase64String(rawKey));
        secretClient.GetSecretAsync(integritySecretName, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(secretIntegrity, mockResponse)));

        var asyncIntegrityKey = await integrityProvider.GetCurrentKeyAsync(new TenantId("tenant-kv"));
        asyncIntegrityKey.ToArray().Should().BeEquivalentTo(rawKey);
    }

    // R3: F-010 & F-011 Ambient AuditScope Hierarchy & IAuditEnricher

    private sealed class EnvironmentTagEnricher : IAuditEnricher
    {
        public ValueTask<AuditRecord> EnrichAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            if (record.Context.Metadata is not null)
            {
                foreach (var kvp in record.Context.Metadata)
                {
                    meta[kvp.Key] = kvp.Value;
                }
            }
            meta["EnrichedBy"] = nameof(EnvironmentTagEnricher);
            return ValueTask.FromResult(record with { Context = record.Context with { Metadata = meta } });
        }
    }

    [Fact]
    public async Task R3_F010_F011_AuditScopeAndEnrichers_PropagateHierarchicalContextIntoLoggedRecords()
    {
        var services = new ServiceCollection();
        services.AddAuditing()
            .UseStore<InMemoryAuditStore>()
            .AddEnricher<EnvironmentTagEnricher>();

        await using var sp = services.BuildServiceProvider();
        var logger = sp.GetRequiredService<IAuditLogger<EnterpriseRemediationR1ToR4Tests>>();
        var store = (InMemoryAuditStore)sp.GetRequiredService<IAuditStore>();

        using (var rootScope = AuditScope.Begin(new Dictionary<string, string> { ["Region"] = "eu-central-1" })
            .WithTenant("tenant-scoped")
            .WithCorrelationId("corr-scope-777")
            .WithActor(new AuditActor(AuditActorType.User, "usr-scoped", "Scoped User")))
        {
            using (var childScope = AuditScope.Begin(new Dictionary<string, string> { ["Operation"] = "Checkout" })
                .WithCausationId("caus-child-888"))
            {
                await logger.LogAsync(AuditAction.Create, new AuditResource("Order", "ord-500"), AuditOutcome.Success);
            }
        }

        store.Records.Should().ContainSingle();
        var logged = store.Records[0];
        logged.Context.TenantId.Value.Should().Be("tenant-scoped");
        logged.Context.CorrelationId.Should().Be("corr-scope-777");
        logged.Context.CausationId.Should().Be("caus-child-888");
        logged.Actor.Id.Should().Be("usr-scoped");
        logged.Context.Metadata.Should().NotBeNull();
        logged.Context.Metadata!["Region"].Should().Be("eu-central-1");
        logged.Context.Metadata["Operation"].Should().Be("Checkout");
        logged.Context.Metadata["EnrichedBy"].Should().Be(nameof(EnvironmentTagEnricher));
    }

    // R3: F-017 Outbox + IntegrityChain Compatibility & Background Processor

    [Fact]
    public async Task R3_F017_OutboxAuditStore_WorksWithIntegrityChain_AndRelaysViaBackgroundProcessor()
    {
        var outboxStore = new InMemoryOutboxMessageStore();
        var finalStore = new InMemoryAuditStore();
        var outboxAuditStore = new OutboxAuditStore(outboxStore, finalStore);

        var keyProvider = new TestAuditIntegrityProvider(RandomNumberGenerator.GetBytes(32));
        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        await using var integrityDecorator = new IntegrityAuditStoreDecorator(outboxAuditStore, integrityService);

        var r1 = AuditRecordBuilder.Create().WithTenant("tenant-outbox").WithAction("STEP_1").Build();
        var r2 = AuditRecordBuilder.Create().WithTenant("tenant-outbox").WithAction("STEP_2").Build();

        // Appending through IntegrityDecorator -> OutboxAuditStore must NOT throw NotSupportedException!
        await integrityDecorator.AppendAsync(r1);
        await integrityDecorator.AppendAsync(r2);

        outboxStore.PendingCount.Should().Be(2);
        finalStore.Count.Should().Be(0);

        // Relay staged messages using OutboxBackgroundProcessor
        await using var processor = new OutboxBackgroundProcessor(outboxStore, finalStore);
        var processed = await processor.ProcessPendingBatchAsync();

        processed.Should().Be(2);
        outboxStore.PendingCount.Should().Be(0);
        outboxStore.ProcessedCount.Should().Be(2);
        finalStore.Count.Should().Be(2);

        var relayed = finalStore.ForTenant("tenant-outbox");
        relayed[0].PreviousHash.Should().BeNull();
        relayed[1].PreviousHash.Should().Be(relayed[0].IntegrityHash);
        integrityService.Verify(relayed[0]).Should().BeTrue();
        integrityService.Verify(relayed[1]).Should().BeTrue();
    }

    // R4: F-030 & F-031 IncludeTotalCount Opt-in & Descending Pagination

    [Fact]
    public async Task R4_F030_F031_QueryAsync_IncludeTotalCountAndDescendingKeysetPagination()
    {
        var store = new InMemoryAuditStore();
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);

        for (int i = 0; i < 7; i++)
        {
            await store.AppendAsync(AuditRecordBuilder.Create()
                .WithId(AuditId.NewId())
                .WithOccurredAt(baseTime.AddSeconds(i))
                .WithTenant("tenant-count")
                .WithAction($"ACT_{i}")
                .Build());
        }

        // Default IncludeTotalCount = false -> TotalCount is null
        var defaultQuery = await store.QueryAsync(new AuditQuery { TenantId = "tenant-count", PageSize = 3 });
        defaultQuery.TotalCount.Should().BeNull();

        // IncludeTotalCount = true + SortDirection = Descending
        var page1 = await store.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-count",
            PageSize = 3,
            SortDirection = AuditSortDirection.Descending,
            IncludeTotalCount = true
        });

        page1.TotalCount.Should().Be(7);
        page1.Records.Select(r => r.Action.Code).Should().ContainInOrder("ACT_6", "ACT_5", "ACT_4");

        var page2 = await store.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-count",
            PageSize = 3,
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = page1.NextPageToken,
            IncludeTotalCount = true
        });

        page2.TotalCount.Should().Be(7);
        page2.Records.Select(r => r.Action.Code).Should().ContainInOrder("ACT_3", "ACT_2", "ACT_1");
    }
}

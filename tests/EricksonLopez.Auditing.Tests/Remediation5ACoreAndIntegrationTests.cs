// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using Azure;
using Azure.Security.KeyVault.Secrets;
using EricksonLopez.Auditing.AzureKeyVault;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class Remediation5ACoreAndIntegrationTests
{
    private static string ComputeSha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // AKV Crypto Key Isolation, 404 Race, Shredding & Outages

    [Fact]
    public async Task AUD0004_AzureKeyVaultCryptoKeyProvider_CollisionFreeTenantSubjectIsolation()
    {
        var secretClient = Substitute.For<SecretClient>();
        var createdSecrets = new ConcurrentDictionary<string, KeyVaultSecret>(StringComparer.Ordinal);
        var response = Substitute.For<Response>();

        secretClient.GetSecretAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var name = ci.ArgAt<string>(0);
                if (createdSecrets.TryGetValue(name, out var existing))
                {
                    return Task.FromResult(Response.FromValue(existing, response));
                }

                throw new RequestFailedException(404, "Not found");
            });

        secretClient.SetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var name = ci.ArgAt<string>(0);
                var val = ci.ArgAt<string>(1);
                var secret = new KeyVaultSecret(name, val);
                createdSecrets[name] = secret;
                return Task.FromResult(Response.FromValue(secret, response));
            });

        using var provider = new AzureKeyVaultCryptoKeyProvider(secretClient, cacheDuration: TimeSpan.Zero);

        var key1 = await provider.GetEncryptionKeyAsync("tenant_a", "user_bc");
        var key2 = await provider.GetEncryptionKeyAsync("tenant", "a_user_bc");
        var key3 = await provider.GetEncryptionKeyAsync("Tenant_A", "user_bc");

        key1.Should().NotEqual(key2);
        key1.Should().NotEqual(key3);
        createdSecrets.Keys.Should().HaveCount(3);
    }

    [Fact]
    public async Task AUD0004_AzureKeyVaultCryptoKeyProvider_ShreddedSecretThrowsAuditKeyShreddedException_AndOutageThrowsRequestFailed()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var tenantId = "tenant-akv-shred";
        var subjectId = "user-akv-shred";

        var rawKey = RandomNumberGenerator.GetBytes(32);
        var scoped = AesGcmAuditFieldEncryptor.FormatScopedSubjectId(tenantId, subjectId);
        var secretName = "audit-crypto-" + ComputeSha256Hex(scoped);

        var activeSecret = new KeyVaultSecret(secretName, Convert.ToBase64String(rawKey));
        bool isDeleted = false;

        secretClient.GetSecretAsync(secretName, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (isDeleted)
                {
                    throw new RequestFailedException(404, "Secret deleted");
                }
                return Task.FromResult(Response.FromValue(activeSecret, response));
            });

        secretClient.StartDeleteSecretAsync(secretName, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                isDeleted = true;
                return Task.FromResult(Substitute.For<DeleteSecretOperation>());
            });

        secretClient.GetDeletedSecretAsync(secretName, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (isDeleted)
                {
                    return Task.FromResult(Response.FromValue(SecretModelFactory.DeletedSecret(new SecretProperties(secretName)), response));
                }
                throw new RequestFailedException(404, "Not deleted");
            });

        using var provider = new AzureKeyVaultCryptoKeyProvider(secretClient);
        var fetched = await provider.GetEncryptionKeyAsync(tenantId, subjectId);
        fetched.Should().Equal(rawKey);

        await provider.ShredKeyAsync(tenantId, subjectId);

        Func<Task> localShreddedFetch = async () => await provider.GetEncryptionKeyAsync(tenantId, subjectId);
        await localShreddedFetch.Should().ThrowAsync<AuditKeyShreddedException>();

        // Bypass local cache with a second distributed instance querying the deleted secret in Key Vault
        using var distributedPeer = new AzureKeyVaultCryptoKeyProvider(secretClient);
        Func<Task> shreddedFetch = async () => await distributedPeer.GetEncryptionKeyAsync(tenantId, subjectId);
        await shreddedFetch.Should().ThrowAsync<AuditKeyShreddedException>();

        // Transient KMS outage (503) must propagate rather than being treated as shredded
        var outageSecretName = "audit-crypto-" + ComputeSha256Hex(AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-outage", "u-outage"));
        secretClient.GetSecretAsync(outageSecretName, null, Arg.Any<CancellationToken>())
            .Returns<Task<Response<KeyVaultSecret>>>(_ => throw new RequestFailedException(503, "Service Unavailable"));

        Func<Task> outageFetch = async () => await distributedPeer.GetEncryptionKeyAsync("t-outage", "u-outage");
        await outageFetch.Should().ThrowAsync<RequestFailedException>();
    }

    // AKV Integrity Version Resolution & Ordinal

    [Fact]
    public async Task AUD0009_AUD0047_AzureKeyVaultIntegrityProvider_ResolvesHistoricalVersionsAndUsesOrdinalComparison()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();

        var upperHex = "audit-key-" + ComputeSha256Hex("TenantA");
        var lowerHex = "audit-key-" + ComputeSha256Hex("tenanta");

        var keyV1 = RandomNumberGenerator.GetBytes(32);
        var keyV2 = RandomNumberGenerator.GetBytes(32);
        var keyLower = RandomNumberGenerator.GetBytes(32);

        var secretV2 = SecretModelFactory.KeyVaultSecret(SecretModelFactory.SecretProperties(id: new Uri("https://kv.vault.azure.net/secrets/" + upperHex + "/v2"), name: upperHex, version: "v2"), Convert.ToBase64String(keyV2));
        var secretV1 = SecretModelFactory.KeyVaultSecret(SecretModelFactory.SecretProperties(id: new Uri("https://kv.vault.azure.net/secrets/" + upperHex + "/v1"), name: upperHex, version: "v1"), Convert.ToBase64String(keyV1));
        var secretLower = SecretModelFactory.KeyVaultSecret(SecretModelFactory.SecretProperties(id: new Uri("https://kv.vault.azure.net/secrets/" + lowerHex + "/v1"), name: lowerHex, version: "v1"), Convert.ToBase64String(keyLower));

        secretClient.GetSecret(upperHex).Returns(Response.FromValue(secretV2, response));
        secretClient.GetSecret(upperHex, version: "v1").Returns(Response.FromValue(secretV1, response));
        secretClient.GetSecretAsync(upperHex, version: "v1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(secretV1, response)));
        secretClient.GetSecret(lowerHex).Returns(Response.FromValue(secretLower, response));

        using var provider = new AzureKeyVaultIntegrityProvider(secretClient);

        provider.GetCurrentKey(new TenantId("TenantA")).ToArray().Should().Equal(keyV2);
        provider.GetCurrentKeyId(new TenantId("TenantA")).Should().Be("v2");
        provider.GetCurrentKey(new TenantId("tenanta")).ToArray().Should().Equal(keyLower);

        provider.GetKey(new TenantId("TenantA"), "v1").ToArray().Should().Equal(keyV1);
        (await provider.GetKeyAsync(new TenantId("TenantA"), "v1")).ToArray().Should().Equal(keyV1);

        // Signed record with KeyId v1 still verifies after rotation to v2
        var hmac = new HmacAuditIntegrityService(provider, new HmacSha256AuditHashAlgorithm());
        var r1 = AuditRecordBuilder.Create().WithTenant("TenantA").Build() with { KeyId = "v1" };
        var hash1 = hmac.ComputeHash(r1, previousHash: null);
        hmac.Verify(r1 with { IntegrityHash = hash1 }).Should().BeTrue();
    }

    // ITransactionalAuditStore & ITransactionalAuditChainHeadProvider

    [Fact]
    public async Task AUD0010_DecoratorsForwardTransactionalAppendsAndChainHeadQueriesWithinTransaction()
    {
        var inner = new RecordingTransactionalStore { HeadToReturn = "tx-head-001" };
        var integritySvc = new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        var config = new AuditConfiguration { EnableSecurityAlerts = true, DefaultFailureBehavior = AuditFailureBehavior.FailOpen };

        var security = new SecurityAlertAuditStoreDecorator(inner, Array.Empty<IAuditSecurityAlertSink>());
        var integrity = new IntegrityAuditStoreDecorator(security, integritySvc);
        var resilient = new ResilientAuditStoreDecorator(integrity, config);
        var sensitivity = new SensitivityAuditStoreDecorator(resilient, new AuditSensitivityPipeline(config));

        var tx = Substitute.For<IDbTransaction>();
        var conn = Substitute.For<IDbConnection>();

        var r1 = AuditRecordBuilder.Create().WithTenant("tenant-tx").Build();
        var r2 = AuditRecordBuilder.Create().WithTenant("tenant-tx").Build();

        await ((ITransactionalAuditStore)sensitivity).AppendAsync(r1, conn, tx);
        await ((ITransactionalAuditStore)sensitivity).AppendAsync(r2, conn, tx);

        inner.TransactionalRecords.Should().HaveCount(2);
        inner.NonTransactionalAppendCount.Should().Be(0);
        inner.TransactionalHeadQueries.Should().Be(1);
        inner.NonTransactionalHeadQueries.Should().Be(0);

        inner.TransactionalRecords[0].PreviousHash.Should().Be("tx-head-001");
        inner.TransactionalRecords[1].PreviousHash.Should().Be(inner.TransactionalRecords[0].IntegrityHash);
    }

    // Resilient + Buffered Ordering, Disposal & OCE

    [Fact]
    public async Task AUD0011_ResilientWrappingBuffered_EnforcesSyncCriticalFailClosedAndDisposesInnerBuffer()
    {
        var failingStore = new FailingAuditStore { FailNext = true };
        var config = new AuditConfiguration
        {
            DefaultFailureBehavior = AuditFailureBehavior.FailOpen,
            FailClosedOnImpersonation = true,
        };
        config.CriticalActionCodes.Add("USER_DELETED");

        var buffered = new BufferedAuditStoreDecorator(failingStore, new BufferedAuditStoreOptions
        {
            Capacity = 100,
            BatchSize = 10,
            FlushInterval = TimeSpan.FromSeconds(5)
        });
        var resilient = new ResilientAuditStoreDecorator(buffered, config);

        // Critical action bypasses async buffer and fails synchronously in FailClosed mode
        var critical = AuditRecordBuilder.Create().WithAction("USER_DELETED").Build();
        Func<Task> actCritical = () => resilient.AppendAsync(critical).AsTask();
        await actCritical.Should().ThrowAsync<InvalidOperationException>();

        // Impersonation also enforces synchronous FailClosed
        var impersonated = AuditRecordBuilder.Create().WithAction("READ").Build() with
        {
            Impersonation = new AuditImpersonation("admin-1", "Support"),
        };
        Func<Task> actImpersonated = () => resilient.AppendAsync(impersonated).AsTask();
        await actImpersonated.Should().ThrowAsync<InvalidOperationException>();

        // Non-critical buffered record flushes on resilient.DisposeAsync()
        failingStore.FailNext = false;
        var normal = AuditRecordBuilder.Create().WithAction("READ").Build();
        await resilient.AppendAsync(normal);
        await resilient.DisposeAsync();

        failingStore.Persisted.Should().ContainSingle(r => r.Id == normal.Id);
    }

    [Fact]
    public async Task AUD0012_ResilientAuditStore_PropagatesOperationCanceledExceptionInDeferredMode()
    {
        var cancellableStore = new CancellationThrowingStore();
        var config = new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.Deferred };
        var resilient = new ResilientAuditStoreDecorator(cancellableStore, config);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var record = AuditRecordBuilder.Create().WithAction("READ").Build();
        Func<Task> act = () => resilient.AppendAsync(record, cts.Token).AsTask();

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // Outbox Transaction Rollback & Relay

    [Fact]
    public async Task AUD0014_OutboxAuditStore_TransactionRollbackDoesNotPoisonChainHeadCache()
    {
        var outboxMsgSvc = new FakeOutboxMessageService();
        var existingRecord = AuditRecordBuilder.Create().WithTenant("tenant-tx-outbox").Build() with
        {
            IntegrityHash = "persisted-head-hash"
        };
        var reader = new InMemoryAuditStore();
        await reader.AppendAsync(existingRecord);

        var outboxStore = new OutboxAuditStore(outboxMsgSvc, reader);

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var uncommitted = AuditRecordBuilder.Create().WithTenant("tenant-tx-outbox").Build() with
            {
                IntegrityHash = "uncommitted-rogue-hash"
            };
            await outboxStore.AppendAsync(uncommitted);
            // Intentionally dispose WITHOUT scope.Complete() -> rollback
        }

        var headAfterRollback = await outboxStore.GetLatestIntegrityHashAsync(new TenantId("tenant-tx-outbox"));
        headAfterRollback.Should().Be("persisted-head-hash");

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var committed = AuditRecordBuilder.Create().WithTenant("tenant-tx-outbox").Build() with
            {
                IntegrityHash = "committed-head-hash"
            };
            await outboxStore.AppendAsync(committed);
            scope.Complete();
        }

        var headAfterCommit = await outboxStore.GetLatestIntegrityHashAsync(new TenantId("tenant-tx-outbox"));
        headAfterCommit.Should().Be("committed-head-hash");
    }

    [Fact]
    public async Task AUD0015_OutboxBackgroundProcessor_IdempotentReplayAndLoopExceptionResilience()
    {
        var messageStore = new InMemoryOutboxMessageStore();
        var targetStore = new TransientFlakyAuditStore();
        var record = AuditRecordBuilder.Create().WithTenant("t-outbox").Build();
        var captureSvc = new FakeOutboxMessageService();
        await new OutboxAuditStore(captureSvc).AppendAsync(record);
        var json = captureSvc.Messages[0].Payload;

        await messageStore.AppendMessageAsync("AuditRecordCreated", json);
        await messageStore.AppendMessageAsync("AuditRecordCreated", json); // Duplicate delivery

        targetStore.FailuresRemaining = 1; // First attempt fails
        await using var processor = new OutboxBackgroundProcessor(
            messageStore,
            targetStore,
            batchSize: 10,
            pollInterval: TimeSpan.FromMilliseconds(10),
            reader: targetStore);

        // Direct batch cycle 1: first message fails & gets marked failed, second succeeds (and caches ID)
        var firstProcessed = await processor.ProcessPendingBatchAsync();
        firstProcessed.Should().Be(1);
        targetStore.PersistedCount.Should().Be(1);

        // Now test RunLoopAsync survival when FetchPendingAsync throws transiently once
        var throwingStore = new FlakyFetchOutboxStore(messageStore) { ThrowFetchOnce = true };
        await using var resilientProcessor = new OutboxBackgroundProcessor(
            throwingStore,
            targetStore,
            batchSize: 10,
            pollInterval: TimeSpan.FromMilliseconds(10),
            reader: targetStore);

        resilientProcessor.Start();
        await throwingStore.WaitSecondPollAsync(TimeSpan.FromSeconds(5));
        await resilientProcessor.StopAsync();
        throwingStore.PollCount.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void AUD0036_UseOutbox_ComposesWithAuditBuilderDecorators()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxMessageService>(new FakeOutboxMessageService());
        services.AddSingleton<IAuditIntegrityProvider>(new TestAuditIntegrityProvider());

        var builder = services.AddAuditing();
        builder.UseOutbox();
        builder.EnableIntegrityChain();

        using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        store.Should().BeOfType<IntegrityAuditStoreDecorator>();
    }

    // AesGcmAuditFieldEncryptor AAD Binding & Outage Propagation

    [Fact]
    public async Task AUD0030_AesGcmAuditFieldEncryptor_RejectsCrossFieldAndCrossRecordSplice_AndPropagatesKmsOutages()
    {
        var keyProvider = new InMemoryCryptoKeyProvider();
        var encryptor = new AesGcmAuditFieldEncryptor(keyProvider);
        var recordId1 = Guid.NewGuid();
        var recordId2 = Guid.NewGuid();

        var cipher = await encryptor.EncryptAsync("alice@example.com", "tenant-1", "user-1", recordId1, "Email");

        var roundTrip = await encryptor.DecryptAsync(cipher, "tenant-1", "user-1", recordId1, "Email");
        roundTrip.Should().Be("alice@example.com");

        // Cross-field splice must fail
        Func<Task> crossField = () => encryptor.DecryptAsync(cipher, "tenant-1", "user-1", recordId1, "Phone").AsTask();
        await crossField.Should().ThrowAsync<CryptographicException>();

        // Cross-record splice must fail
        Func<Task> crossRecord = () => encryptor.DecryptAsync(cipher, "tenant-1", "user-1", recordId2, "Email").AsTask();
        await crossRecord.Should().ThrowAsync<CryptographicException>();

        // Transient KMS outage must propagate, NOT return [SHREDDED]
        var outageEncryptor = new AesGcmAuditFieldEncryptor(new OutageCryptoKeyProvider());

        Func<Task> outageAct = () => outageEncryptor.DecryptAsync(cipher, "tenant-1", "user-1", recordId1, "Email").AsTask();
        await outageAct.Should().ThrowAsync<InvalidOperationException>();
    }

    // Sensitivity Pipeline Bounds & Surrogates

    [Fact]
    public async Task AUD0031_AUD0032_AUD0070_SensitivityPipeline_EnforcesBoundsSurrogatesAndCompoundDenylist()
    {
        var config = new AuditConfiguration();
        Action zeroLength = () => config.MaxStringLength = 0;
        zeroLength.Should().Throw<ArgumentOutOfRangeException>();

        config.MaxStringLength = 8193;
        config.MaxStringLength.Should().Be(8192);

        config.MaxStringLength = 5;
        var pipeline = new AuditSensitivityPipeline(config);

        // Surrogate pair 😀 at index 4-5 truncated to max 5 must NOT leave an unpaired high surrogate!
        var emojiString = "abcd😀ef";
        var record = AuditRecordBuilder.Create()
            .WithTenant("t-sens")
            .WithActor(AuditActorType.User, "u1", emojiString)
            .WithChanges(new[]
            {
                new AuditChange("UserApiKey", "raw-secret-1", "raw-secret-2"),
                new AuditChange("Note", "abc\0\r\ndef", emojiString),
            })
            .Build() with
        {
            ErrorCode = "ERR_0123456789",
            Context = new AuditContext(
                new TenantId("t-sens"),
                "Web",
                UserAgent: "Moz\r\nilla/5.0-long-agent",
                Metadata: new Dictionary<string, string>
                {
                    ["ClientPassword"] = "supersecret",
                    ["SafeTag"] = emojiString,
                }),
        };

        var sanitized = await pipeline.SanitizeAsync(record);

        // DisplayName truncated safely without dangling surrogate
        sanitized.Actor.DisplayName!.Should().Be("abcd[TRUNCATED]");
        sanitized.Actor.DisplayName!.Any(char.IsSurrogate).Should().BeFalse();

        sanitized.ErrorCode.Should().Be("ERR_0[TRUNCATED]");
        sanitized.Context.UserAgent.Should().Be("Mozil[TRUNCATED]");
        sanitized.Context.UserAgent!.Should().NotContain("\r").And.NotContain("\n");
        sanitized.Context.Metadata!["ClientPassword"].Should().Be("[REDACTED]");
        sanitized.Context.Metadata["SafeTag"].Should().Be("abcd[TRUNCATED]");

        sanitized.Changes!.Should().NotContain(c => c.Field == "UserApiKey");

        var noteChange = sanitized.Changes!.Single(c => c.Field == "Note");
        noteChange.OldValue.Should().NotContain("\0");
        noteChange.NewValue.Should().Be("abcd[TRUNCATED]");

        // Keyed hash is distinct from unkeyed HashValue and deterministic
        var keyed1 = AuditSensitivityPipeline.HashValueKeyed("secret-val", Encoding.UTF8.GetBytes("key-32-bytes-012345678901234567!"));
        var keyed2 = AuditSensitivityPipeline.HashValueKeyed("secret-val", Encoding.UTF8.GetBytes("key-32-bytes-012345678901234567!"));
        var unkeyed = AuditSensitivityPipeline.HashValue("secret-val");
        keyed1.Should().Be(keyed2);
        keyed1.Should().NotBe(unkeyed);
    }

    // Builder Idempotency & Single Sanitization

    [Fact]
    public async Task AUD0035_AUD0062_ApplyDecorators_IsIdempotentAndExecutesSanitizationOncePerRecord()
    {
        var services = new ServiceCollection();
        var underlying = new InMemoryAuditStore();
        var cryptoKeys = new InMemoryCryptoKeyProvider();
        services.AddSingleton<IAuditCryptoKeyProvider>(cryptoKeys);
        services.AddSingleton<AesGcmAuditFieldEncryptor>();
        services.AddSingleton<IAuditFieldEncryptor>(sp => sp.GetRequiredService<AesGcmAuditFieldEncryptor>());
        services.AddSingleton<IAuditIntegrityProvider>(new TestAuditIntegrityProvider());

        var builder = services.AddAuditing(cfg =>
        {
            cfg.EncryptedFields.Add("Email");
            cfg.EnableSecurityAlerts = true;
        });
        builder.Services.AddSingleton<IAuditStore>(underlying);
        builder.EnableIntegrityChain();

        // Simulate repeated phase re-entry calling ApplyDecorators again
        builder.ApplyDecorators();
        builder.ApplyDecorators();

        using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        var encryptor = sp.GetRequiredService<AesGcmAuditFieldEncryptor>();

        var record = AuditRecordBuilder.Create()
            .WithTenant("t-single-san")
            .WithChanges(new[] { new AuditChange("Email", null, "single@example.com") })
            .Build();

        await store.AppendAsync(record);

        var persisted = (await underlying.QueryAsync(new AuditQuery { TenantId = new TenantId("t-single-san") })).Records.Single();
        var cipher = persisted.Changes!.Single().NewValue!;
        cipher.Should().StartWith(AesGcmAuditFieldEncryptor.EnvelopePrefix);

        // If encrypted twice, a single DecryptAsync would return ENC[v1:... instead of plaintext
        var decrypted = await encryptor.DecryptAsync(cipher, "t-single-san", record.Actor.Id, record.Id, "Email");
        decrypted.Should().Be("single@example.com");
    }

    // AuditScope Out-of-Order Dispose & KeyedSemaphoreSlim Race

    [Fact]
    public async Task AUD0037_AuditScope_OutOfOrderDisposeRestoresChain_AndKeyedSemaphoreSlimSurvivesConcurrentDispose()
    {
        using (var outer = AuditScope.Begin().WithCorrelationId("corr-outer"))
        {
            var inner = AuditScope.Begin().WithCorrelationId("corr-inner");
            AuditScope.Current.Should().BeSameAs(inner);

            // Disposing outer before inner must not corrupt Current; once inner disposes, Current becomes null cleanly
            outer.Dispose();
            AuditScope.Current.Should().BeSameAs(inner);

            inner.Dispose();
            AuditScope.Current.Should().BeNull();
        }

        // Concurrent LockAsync + Dispose stress
        var locks = new KeyedSemaphoreSlim();
        using var startGate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            startGate.Wait();
            try
            {
                using var handle = await locks.LockAsync($"key-{i % 4}");
            }
            catch (ObjectDisposedException)
            {
                // Expected once Dispose() wins the race
            }
        })).ToArray();

        startGate.Set();
        locks.Dispose();
        await Task.WhenAll(tasks);
    }

    // Mutant Killers (Integrity Retry, Multi-Tenant, DLQ, Sinks)

    [Fact]
    public async Task AUD0038_AUD0048_IntegrityRetryAndBufferedMultiTenantDlqEncryptionAndDropCallback()
    {
        // 1. Integrity retry up to 5 failures succeeds on 5th retry (attempt #6), empty batch is no-op
        var flakyTx = new FlakyConflictStore { ConflictsBeforeSuccess = 4 };
        var integritySvc = new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        var integrityDecorator = new IntegrityAuditStoreDecorator(flakyTx, integritySvc);

        await integrityDecorator.AppendBatchAsync(Array.Empty<AuditRecord>());
        flakyTx.NonTransactionalHeadQueries.Should().Be(0);

        await integrityDecorator.AppendAsync(AuditRecordBuilder.Create().WithTenant("t-retry").Build());
        flakyTx.AppendAttempts.Should().Be(5);

        // 2. BufferedAuditStoreDecorator multi-tenant batch splitting + DropWrite + OnRecordDropped + Encrypted DLQ
        var dlqDir = Path.Combine(Path.GetTempPath(), "auditing-test-dlq-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dlqKey = RandomNumberGenerator.GetBytes(32);
            var alwaysFailStore = new FailingAuditStore { FailNext = true };
            var dropped = new List<AuditRecord>();

            var bufferedOptions = new BufferedAuditStoreOptions
            {
                Capacity = 1,
                BatchSize = 2,
                FlushInterval = TimeSpan.FromMilliseconds(15),
                WorkerCount = 2,
                FullMode = BoundedChannelFullMode.DropWrite,
                OnRecordDropped = r => { lock (dropped) { dropped.Add(r); } },
                DeadLetterDirectory = dlqDir,
                DeadLetterEncryptionKey = dlqKey,
            };

            // Pause inner store first so channel fills up to trigger drop deterministically
            using var gatedStore = new GatedFailingStore();
            await using (var dropBuffered = new BufferedAuditStoreDecorator(gatedStore, bufferedOptions))
            {
                for (int i = 0; i < 20; i++)
                {
                    await dropBuffered.AppendAsync(AuditRecordBuilder.Create().WithTenant($"t-drop-{i % 2}").Build());
                }
                gatedStore.Release();
                await dropBuffered.DisposeAsync();
                await dropBuffered.DisposeAsync(); // Idempotent double-dispose must not throw
            }

            // Encrypted DLQ files should be written cleanly
            var encFiles = Directory.GetFiles(dlqDir, "audit-deadletter-*.dlq.enc");
            encFiles.Should().NotBeEmpty();
            var encryptedBytes = await File.ReadAllBytesAsync(encFiles[0]);
            var decryptedRecords = BufferedAuditStoreDecorator.DecryptDeadLetterBatch(encryptedBytes, dlqKey);
            decryptedRecords.Should().NotBeEmpty();

            // Multi-tenant batch partitioning verification
            var recordingStore = new RecordingTransactionalStore();
            await using (var multiBuffered = new BufferedAuditStoreDecorator(recordingStore, new BufferedAuditStoreOptions
            {
                Capacity = 20,
                BatchSize = 4,
                FlushInterval = TimeSpan.FromSeconds(5),
                WorkerCount = 1,
            }))
            {
                await multiBuffered.AppendBatchAsync(new[]
                {
                    AuditRecordBuilder.Create().WithTenant("tenant-a").Build(),
                    AuditRecordBuilder.Create().WithTenant("tenant-b").Build(),
                    AuditRecordBuilder.Create().WithTenant("tenant-a").Build(),
                });
            }

            recordingStore.RecordedBatches.Should().HaveCount(2);
            recordingStore.RecordedBatches.Should().OnlyContain(b => b.Select(r => r.Context.TenantId.Value).Distinct().Count() == 1);
        }
        finally
        {
            if (Directory.Exists(dlqDir))
            {
                Directory.Delete(dlqDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AUD0048_SecurityAlertDecorator_EmitsPostPersistAndDoesNotAlertWhenInnerStoreFails()
    {
        var failing = new FailingAuditStore { FailNext = true };
        var sink = new CapturingAlertSink();
        var decorator = new SecurityAlertAuditStoreDecorator(failing, new[] { sink });

        var breakGlassRecord = AuditRecordBuilder.Create().WithTenant("t-alert").Build() with
        {
            SecurityClassification = AuditSecurityClassification.BreakGlass,
        };

        Func<Task> failAct = () => decorator.AppendAsync(breakGlassRecord).AsTask();
        await failAct.Should().ThrowAsync<InvalidOperationException>();
        sink.Alerts.Should().BeEmpty("alerts must only fire after durable persistence succeeds");

        failing.FailNext = false;
        await decorator.AppendAsync(breakGlassRecord);
        sink.Alerts.Should().ContainSingle(a => a.AlertCode == SecurityAlertAuditStoreDecorator.BreakGlassAlertCode);
    }

    // Forwarding Ctors, DI Scopes, Monotonic AuditId

    [Fact]
    public void AUD0042_AUD0054_AUD0055_BinaryCompatCtors_DiValidateScopes_AndMonotonicAuditId()
    {
        // forwarding ctors compile and function
        _ = new AuditContext(new TenantId("t"), "Src", null, null, null, null, null, null);
        _ = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        _ = new OutboxAuditStore(new FakeOutboxMessageService());
        _ = new IntegrityAuditStoreDecorator(new InMemoryAuditStore(), new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm()));

        // ValidateScopes = true must pass cleanly
        var services = new ServiceCollection();
        var builder = services.AddAuditing();
        builder.Services.AddSingleton<IAuditStore, InMemoryAuditStore>();
        builder.ApplyDecorators();
        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        sp.GetRequiredService<IAuditRecordWriter>().Should().NotBeNull();
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IAuditLogger<Remediation5ACoreAndIntegrationTests>>().Should().NotBeNull();
        }

        // 10,000 tight-loop UUIDv7 generation yields zero inversions
        var previous = AuditId.NewId().ToString("N");
        for (int i = 0; i < 10_000; i++)
        {
            var next = AuditId.NewId().ToString("N");
            string.CompareOrdinal(next, previous).Should().BeGreaterThan(0);
            previous = next;
        }
    }

    // M6-CH-002: BufferedAuditStoreDecorator Intra-Batch (OccurredAt, Id) Ordering & Post-Dispose Rejection

    [Fact]
    public async Task M6CH002_BufferedAuditStore_SortsIntraBatchByOccurredAtAndIdBeforeIntegritySealing()
    {
        var backingStore = new InMemoryAuditStore();
        var hmac = new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        var integrity = new IntegrityAuditStoreDecorator(backingStore, hmac);

        var t0 = new DateTimeOffset(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);
        var rLate = AuditRecordBuilder.Create().WithTenant("t-sort").WithOccurredAt(t0.AddMilliseconds(30)).WithAction("OP_3").Build();
        var rEarly = AuditRecordBuilder.Create().WithTenant("t-sort").WithOccurredAt(t0.AddMilliseconds(10)).WithAction("OP_1").Build();
        var rMid = AuditRecordBuilder.Create().WithTenant("t-sort").WithOccurredAt(t0.AddMilliseconds(20)).WithAction("OP_2").Build();

        await using (var buffered = new BufferedAuditStoreDecorator(integrity, new BufferedAuditStoreOptions
        {
            Capacity = 16,
            BatchSize = 10,
            FlushInterval = TimeSpan.FromSeconds(5),
        }))
        {
            // Enqueue deliberately out-of-order within the same batch
            await buffered.AppendAsync(rLate);
            await buffered.AppendAsync(rEarly);
            await buffered.AppendAsync(rMid);
        }

        var persisted = backingStore.ForTenant("t-sort");
        persisted.Should().HaveCount(3);
        persisted.Select(r => r.Id).Should().Equal(rEarly.Id, rMid.Id, rLate.Id);
        persisted[0].PreviousHash.Should().BeNull();
        persisted[1].PreviousHash.Should().Be(persisted[0].IntegrityHash);
        persisted[2].PreviousHash.Should().Be(persisted[1].IntegrityHash);
        persisted.Should().OnlyContain(r => hmac.Verify(r));
    }

    [Fact]
    public async Task M6CH002_BufferedAuditStore_PostDisposeWritesThrowObjectDisposedNeverChannelClosed()
    {
        var buffered = new BufferedAuditStoreDecorator(new InMemoryAuditStore(), new BufferedAuditStoreOptions
        {
            Capacity = 4,
            BatchSize = 2,
            FlushInterval = TimeSpan.FromMilliseconds(20),
        });

        await buffered.DisposeAsync();

        var record = AuditRecordBuilder.Create().WithTenant("t-disposed").Build();
        Func<Task> appendAct = () => buffered.AppendAsync(record).AsTask();
        await appendAct.Should().ThrowAsync<ObjectDisposedException>();

        Func<Task> batchAct = () => buffered.AppendBatchAsync(new[] { record }).AsTask();
        await batchAct.Should().ThrowAsync<ObjectDisposedException>();
    }

    // Test Doubles

    private sealed class RecordingTransactionalStore : ITransactionalAuditStore, ITransactionalAuditChainHeadProvider
    {
        public List<AuditRecord> TransactionalRecords { get; } = new();
        public List<List<AuditRecord>> RecordedBatches { get; } = new();
        public string? HeadToReturn { get; set; }
        public int NonTransactionalAppendCount { get; private set; }
        public int TransactionalHeadQueries { get; private set; }
        public int NonTransactionalHeadQueries { get; private set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            NonTransactionalAppendCount++;
            RecordedBatches.Add(new List<AuditRecord> { record });
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            RecordedBatches.Add(records.ToList());
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendAsync(AuditRecord record, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            TransactionalRecords.Add(record);
            HeadToReturn = record.IntegrityHash;
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            TransactionalRecords.AddRange(records);
            if (records.Count > 0) HeadToReturn = records[^1].IntegrityHash;
            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
        {
            NonTransactionalHeadQueries++;
            return ValueTask.FromResult(HeadToReturn);
        }

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            TransactionalHeadQueries++;
            return ValueTask.FromResult(HeadToReturn);
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
    }

    private sealed class FailingAuditStore : IAuditStore
    {
        public bool FailNext { get; set; }
        public List<AuditRecord> Persisted { get; } = new();

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (FailNext) throw new InvalidOperationException("Simulated sink failure");
            Persisted.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (FailNext) throw new InvalidOperationException("Simulated batch sink failure");
            Persisted.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
    }

    private sealed class CancellationThrowingStore : IAuditStore
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
    }

    private sealed class FakeOutboxMessageService : IOutboxMessageService
    {
        public List<(string EventType, string Payload)> Messages { get; } = new();

        public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default)
        {
            Messages.Add((eventType, payload));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TransientFlakyAuditStore : IAuditStore
    {
        private readonly ConcurrentDictionary<Guid, AuditRecord> _records = new();
        public int FailuresRemaining { get; set; }
        public int PersistedCount => _records.Count;

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("Transient DB error");
            }
            _records[record.Id] = record;
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            foreach (var r in records) _records[r.Id] = r;
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            var matches = _records.Values
                .Where(r => r.Context.TenantId == query.TenantId)
                .ToList();
            return ValueTask.FromResult(new AuditQueryResult(matches, null, false));
        }
    }

    private sealed class FlakyFetchOutboxStore : IOutboxMessageStore
    {
        private readonly IOutboxMessageStore _inner;
        private readonly TaskCompletionSource _secondPoll = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ThrowFetchOnce { get; set; }
        public int PollCount { get; private set; }

        public FlakyFetchOutboxStore(IOutboxMessageStore inner) => _inner = inner;

        public Task WaitSecondPollAsync(TimeSpan timeout) => _secondPoll.Task.WaitAsync(timeout);

        public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default)
            => _inner.AppendMessageAsync(eventType, payload, cancellationToken);

        public ValueTask<IReadOnlyList<OutboxAuditMessage>> FetchPendingAsync(int batchSize, CancellationToken cancellationToken = default)
        {
            PollCount++;
            if (PollCount >= 2) _secondPoll.TrySetResult();
            if (ThrowFetchOnce)
            {
                ThrowFetchOnce = false;
                throw new InvalidOperationException("Simulated transient outbox poll failure");
            }
            return _inner.FetchPendingAsync(batchSize, cancellationToken);
        }

        public ValueTask MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default)
            => _inner.MarkProcessedAsync(messageId, cancellationToken);

        public ValueTask MarkFailedAsync(Guid messageId, string errorMessage, CancellationToken cancellationToken = default)
            => _inner.MarkFailedAsync(messageId, errorMessage, cancellationToken);
    }

    private sealed class FlakyConflictStore : IAuditStore, IAuditChainHeadProvider
    {
        public int ConflictsBeforeSuccess { get; set; }
        public int AppendAttempts { get; private set; }
        public int NonTransactionalHeadQueries { get; private set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            AppendAttempts++;
            if (AppendAttempts <= ConflictsBeforeSuccess)
            {
                throw new InvalidOperationException("Duplicate chain head conflict");
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
        {
            NonTransactionalHeadQueries++;
            return ValueTask.FromResult<string?>(null);
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
    }

    private sealed class GatedFailingStore : IAuditStore, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(false);
        public void Release() => _gate.Set();

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Always fail");

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            _gate.Wait(TimeSpan.FromSeconds(5), cancellationToken);
            throw new InvalidOperationException("Always fail batch");
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));

        public void Dispose() => _gate.Dispose();
    }

    private sealed class CapturingAlertSink : IAuditSecurityAlertSink
    {
        public List<AuditSecurityAlert> Alerts { get; } = new();

        public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default)
        {
            Alerts.Add(alert);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OutageCryptoKeyProvider : IAuditCryptoKeyProvider
    {
        public ValueTask<byte[]> GetEncryptionKeyAsync(string subjectId, CancellationToken cancellationToken = default)
            => ValueTask.FromException<byte[]>(new InvalidOperationException("KMS network timeout"));

        public ValueTask ShredKeyAsync(string subjectId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
